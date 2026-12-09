using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using EnvDTE90a;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using VsMcpDebugger.Options;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger.Debugging
{
    /// <summary>
    /// Everything that touches the Visual Studio debugger. All DTE access happens on the UI thread;
    /// public entry points switch there themselves, waits happen on the thread pool so the IDE never
    /// freezes while an agent waits for a breakpoint.
    /// </summary>
    internal sealed partial class DebuggerController
    {
        private readonly AsyncPackage _package;
        private readonly JoinableTaskFactory _jtf;

        private DTE2 _dte;
        private IVsSolution _solution;
        private IntPtr _mainWindow;
        private readonly int _devenvPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        // DTE event sources must be kept referenced, or the RCW is collected and events stop.
        private DebuggerEvents _debuggerEvents;
        private BuildEvents _buildEvents;
        private SolutionEvents _solutionEvents;

        // Written on the UI thread by event handlers, read by waiters on the thread pool.
        private int _stopSeq;
        private int _runSeq;
        private string _lastSessionEnd;
        private ExceptionRecord _lastException;
        private int _debuggeePid;
        private string _debuggeeName;
        private int _buildDoneSeq;
        private bool _buildInProgress;

        private readonly object _watchGate = new object();
        private readonly List<string> _watches = new List<string>();
        private string[] _lastWatchValues = new string[0];

        public DebuggerController(AsyncPackage package)
        {
            _package = package;
            _jtf = package.JoinableTaskFactory;
        }

        public EventLog Events { get; } = new EventLog();

        /// <summary>Debugger state changed (break/run/design, watches). May fire on any thread.</summary>
        public event EventHandler StateChanged;

        /// <summary>Solution / folder opened or closed.</summary>
        public event EventHandler SolutionChanged;

        public string StateSummary { get; private set; } = "Not debugging";

        public async Task InitializeAsync()
        {
            await _jtf.SwitchToMainThreadAsync();
            _dte = (DTE2)await _package.GetServiceAsync(typeof(DTE));
            _solution = (IVsSolution)await _package.GetServiceAsync(typeof(SVsSolution));
            await _jtf.SwitchToMainThreadAsync();

            _mainWindow = _dte.MainWindow.HWnd;

            _debuggerEvents = _dte.Events.DebuggerEvents;
            _debuggerEvents.OnEnterBreakMode += OnEnterBreakMode;
            _debuggerEvents.OnEnterRunMode += OnEnterRunMode;
            _debuggerEvents.OnEnterDesignMode += OnEnterDesignMode;
            _debuggerEvents.OnExceptionThrown += OnExceptionThrown;
            _debuggerEvents.OnExceptionNotHandled += OnExceptionNotHandled;

            _buildEvents = _dte.Events.BuildEvents;
            _buildEvents.OnBuildBegin += OnBuildBegin;
            _buildEvents.OnBuildDone += OnBuildDone;

            _solutionEvents = _dte.Events.SolutionEvents;
            _solutionEvents.Opened += () => SolutionChanged?.Invoke(this, EventArgs.Empty);
            _solutionEvents.AfterClosing += () => SolutionChanged?.Invoke(this, EventArgs.Empty);

            UpdateStateSummary();
        }

        private EnvDTE.Debugger Dbg
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return _dte.Debugger;
            }
        }

        internal string[] Watches
        {
            get { lock (_watchGate) { return _watches.ToArray(); } }
        }

        internal string[] LastWatchValues => _lastWatchValues;

        // ------------------------------------------------------------------ events

        private void OnEnterBreakMode(dbgEventReason reason, ref dbgExecutionAction executionAction)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            CaptureDebuggee();
            string where = "";
            try
            {
                where = DescribeFrameShort(Dbg.CurrentStackFrame);
            }
            catch
            {
            }

            Events.Add("break", ReasonText(reason) + (where.Length > 0 ? " at " + where : ""));
            Interlocked.Increment(ref _stopSeq);
            UpdateStateSummary();
            RefreshWatchSnapshot();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnEnterRunMode(dbgEventReason reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Interlocked.Increment(ref _runSeq);
            CaptureDebuggee();
            if (reason == dbgEventReason.dbgEventReasonLaunchProgram || reason == dbgEventReason.dbgEventReasonAttachProgram)
            {
                _lastException = null;
                _sessionStart.Set(SafeGet(() => GetPaneText("Debug")) ?? "");
                Events.Add("started", ReasonText(reason) + DebuggeeSuffix());
            }

            UpdateStateSummary();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnEnterDesignMode(dbgEventReason reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string debugText = SafeGet(() => GetPaneText("Debug")) ?? "";
            bool workerCrashed = debugText.IndexOf("msvsmon.exe) unexpectedly exited", _sessionStart.Resolve(debugText), StringComparison.OrdinalIgnoreCase) >= 0;
            _sessionEndBase = (workerCrashed
                ? "Debugging ABORTED: the debugger worker process (msvsmon.exe) crashed and the program was left to run to completion"
                : "Debugging ended (" + ReasonText(reason) + ")") +
                " at " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            _sessionExitKnown = false;
            _lastSessionEnd = _sessionEndBase + ".";
            Interlocked.Increment(ref _stopSeq);
            UpdateStateSummary();
            StateChanged?.Invoke(this, EventArgs.Empty);

            // The "has exited with code N" line reaches the Debug pane slightly after this event.
            _ = _jtf.RunAsync(async () =>
            {
                for (int i = 0; i < 20 && !RefreshExitCode(); i++)
                {
                    await Task.Delay(100);
                    await _jtf.SwitchToMainThreadAsync();
                }

                Events.Add("ended", _lastSessionEnd);
                UpdateStateSummary();
                StateChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private string _sessionEndBase;
        private readonly PaneCursor _sessionStart = new PaneCursor();
        private bool _sessionExitKnown;

        /// <summary>Appends the exit code to the session-end text once it is in the Debug pane.</summary>
        private bool RefreshExitCode()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_sessionExitKnown || _sessionEndBase == null)
            {
                return true;
            }

            string exit = FindExitCodeText();
            if (exit == null)
            {
                return false;
            }

            _sessionExitKnown = true;
            _lastSessionEnd = _sessionEndBase + "; " + exit + ".";
            return true;
        }

        private void OnExceptionThrown(string exceptionType, string name, int code, string description, ref dbgExceptionAction exceptionAction)
        {
            _lastException = new ExceptionRecord(exceptionType, name, code, description, unhandled: false);
            Events.Add("exception", "First-chance " + _lastException.Describe());
        }

        private void OnExceptionNotHandled(string exceptionType, string name, int code, string description, ref dbgExceptionAction exceptionAction)
        {
            _lastException = new ExceptionRecord(exceptionType, name, code, description, unhandled: true);
            Events.Add("exception", "UNHANDLED " + _lastException.Describe());
        }

        private void OnBuildBegin(vsBuildScope scope, vsBuildAction action)
        {
            _buildInProgress = true;
            Events.Add("build", "Build started (" + action.ToString().Replace("vsBuildAction", "") + ").");
        }

        private void OnBuildDone(vsBuildScope scope, vsBuildAction action)
        {
            _buildInProgress = false;
            Interlocked.Increment(ref _buildDoneSeq);
            Events.Add("build", "Build finished.");
        }

        private void CaptureDebuggee()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                foreach (EnvDTE.Process p in Dbg.DebuggedProcesses)
                {
                    _debuggeePid = p.ProcessID;
                    _debuggeeName = Path.GetFileName(p.Name);
                    break;
                }
            }
            catch
            {
            }
        }

        private string DebuggeeSuffix() =>
            _debuggeePid > 0 ? ": " + _debuggeeName + " (pid " + _debuggeePid + ")" : "";

        private void UpdateStateSummary()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                switch (Dbg.CurrentMode)
                {
                    case dbgDebugMode.dbgBreakMode:
                        StateSummary = "Break: " + ReasonText(Dbg.LastBreakReason) + " at " + DescribeFrameShort(Dbg.CurrentStackFrame);
                        break;
                    case dbgDebugMode.dbgRunMode:
                        StateSummary = "Running" + DebuggeeSuffix();
                        break;
                    default:
                        StateSummary = "Not debugging" + (_lastSessionEnd != null ? " - " + _lastSessionEnd : "");
                        break;
                }
            }
            catch (Exception ex)
            {
                StateSummary = "Unknown (" + ex.Message + ")";
            }
        }

        private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

        // ------------------------------------------------------------------ solution info

        public string SolutionPath
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    string full = _dte.Solution?.FullName;
                    if (!string.IsNullOrEmpty(full))
                    {
                        return full;
                    }
                }
                catch
                {
                }

                return SolutionDirectory;
            }
        }

        public string SolutionDirectory
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    if (_solution != null && _solution.GetSolutionInfo(out string dir, out _, out _) == 0 && !string.IsNullOrEmpty(dir))
                    {
                        return dir.TrimEnd('\\');
                    }
                }
                catch
                {
                }

                return "";
            }
        }

        public bool IsOpenFolder
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    if (_solution != null &&
                        _solution.GetProperty((int)__VSPROPID7.VSPROPID_IsInOpenFolderMode, out object v) == 0 &&
                        v is bool b)
                    {
                        return b;
                    }
                }
                catch
                {
                }

                return false;
            }
        }

        public int DevenvPid => _devenvPid;

        // ------------------------------------------------------------------ state report

        /// <summary>
        /// The report every execution tool returns: where we are, why, the source around it, and
        /// (per settings) call stack, locals, watches and new debug output.
        /// </summary>
        internal string BuildStateReport(bool full)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            McpSettings s = McpSettings.Current;
            var sb = new StringBuilder();
            EnvDTE.Debugger dbg = Dbg;
            dbgDebugMode mode = dbg.CurrentMode;

            if (mode == dbgDebugMode.dbgDesignMode)
            {
                RefreshExitCode();
                sb.AppendLine("STATE: NOT DEBUGGING (design mode).");
                if (_lastSessionEnd != null)
                {
                    sb.AppendLine(_lastSessionEnd);
                }

                if (full && s.IncludeOutputOnStop)
                {
                    AppendNewDebugOutput(sb);
                }

                return sb.ToString().TrimEnd();
            }

            if (mode == dbgDebugMode.dbgRunMode)
            {
                sb.AppendLine("STATE: RUNNING" + DebuggeeSuffix() + ".");
                if (full && s.IncludeOutputOnStop)
                {
                    AppendNewDebugOutput(sb);
                }

                return sb.ToString().TrimEnd();
            }

            dbgEventReason reason = dbg.LastBreakReason;
            sb.AppendLine("STATE: BREAK (" + ReasonText(reason) + ")" + DebuggeeSuffix());

            ReportMode report = full ? RequestedReport : ReportMode.Brief;
            StackFrame frame = dbg.CurrentStackFrame;
            var frame2 = frame as StackFrame2;
            string file = SafeGet(() => frame2?.FileName) ?? "";
            int line = (int)(SafeGet(() => frame2?.LineNumber) ?? 0);
            sb.AppendLine("Location: " + (report == ReportMode.Full ? DescribeFrame(frame) : FrameText(frame)));

            EnvDTE.Thread thread = SafeGet(() => dbg.CurrentThread);
            if (thread != null)
            {
                string threadName = SafeGet(() => thread.Name) ?? "";
                string threadText = SafeGet(() => thread.ID.ToString(CultureInfo.InvariantCulture)) + (threadName.Length > 0 ? " \"" + threadName + "\"" : "");
                string threadKey = _debuggeePid + "|" + threadText;
                if (report == ReportMode.Full || threadKey != _lastThreadKey)
                {
                    sb.AppendLine("Thread: " + threadText + (report != ReportMode.Full && _lastThreadKey != null && _lastThreadKey.StartsWith(_debuggeePid + "|", StringComparison.Ordinal) ? "   (switched thread)" : ""));
                    _lastThreadKey = threadKey;
                }
            }

            if (reason == dbgEventReason.dbgEventReasonBreakpoint)
            {
                Breakpoint bp = SafeGet(() => dbg.BreakpointLastHit);
                if (bp != null)
                {
                    string described = DescribeBreakpoint(bp);
                    sb.AppendLine("Breakpoint: " + (report == ReportMode.Full ? described : ShortenPaths(described)));
                    string dataHit = DataHitLine(bp);
                    if (dataHit != null)
                    {
                        sb.AppendLine(dataHit);
                    }
                }
            }

            if (reason == dbgEventReason.dbgEventReasonExceptionThrown || reason == dbgEventReason.dbgEventReasonExceptionNotHandled)
            {
                // DTE's exception events do not fire for every native exception; the Debug pane
                // always has the "Exception thrown at ..." line.
                string exceptionLine = FindLastExceptionLine();
                if (_lastException != null)
                {
                    sb.AppendLine("Exception: " + _lastException.Describe());
                }
                else if (exceptionLine != null)
                {
                    sb.AppendLine("Exception: " + exceptionLine);
                }

                if (reason == dbgEventReason.dbgEventReasonExceptionThrown && exceptionLine != null && exceptionLine.IndexOf("0x80000003", StringComparison.Ordinal) >= 0)
                {
                    sb.AppendLine("(0x80000003 = breakpoint instruction: __debugbreak(), DebugBreak() or a failed assert after Retry.)");
                }
            }

            if (file.Length > 0 && line > 0)
            {
                AppendSource(sb, file, line, full && report == ReportMode.Brief ? 0 : s.SourceContextLines);
            }
            else
            {
                sb.AppendLine("(No source for this frame. Use get_callstack / select_frame to move to a frame with source, or step_out.)");
            }

            if (full && report == ReportMode.Full)
            {
                // The agent sees everything now: that is the baseline for the next delta report.
                string stackKey = StackKey(thread, frame);
                _baseStackKey = s.IncludeCallStackOnStop ? stackKey : null;
                if (s.IncludeLocalsOnStop)
                {
                    AppendSmartLocals(new StringBuilder(), frame, stackKey, s.StopReportDepth, delta: false);
                }

                if (s.IncludeWatchesOnStop)
                {
                    AppendSmartWatches(new StringBuilder(), s.StopReportDepth, delta: false);
                }

                if (s.IncludeCallStackOnStop)
                {
                    AppendCallStack(sb, 6, header: "Call stack (top):");
                }

                if (s.IncludeLocalsOnStop)
                {
                    AppendLocals(sb, frame, s.StopReportDepth, filter: null);
                }

                if (s.IncludeWatchesOnStop && Watches.Length > 0)
                {
                    AppendWatches(sb, s.StopReportDepth);
                }
            }
            else if (full && report == ReportMode.Auto)
            {
                // Delta against the last report: the agent already has everything that did not change.
                string stackKey = StackKey(thread, frame);
                if (s.IncludeCallStackOnStop)
                {
                    AppendSmartCallStack(sb, thread, stackKey, delta: true);
                }

                if (s.IncludeLocalsOnStop)
                {
                    AppendSmartLocals(sb, frame, stackKey, s.StopReportDepth, delta: true);
                }

                if (s.IncludeWatchesOnStop)
                {
                    AppendSmartWatches(sb, s.StopReportDepth, delta: true);
                }
            }

            if (full && s.IncludeOutputOnStop)
            {
                AppendNewDebugOutput(sb);
            }

            return sb.ToString().TrimEnd();
        }

        private void AppendSource(StringBuilder sb, string file, int line, int context)
        {
            string[] lines = ReadSourceLines(file);
            if (lines == null)
            {
                return;
            }

            int from = Math.Max(1, line - context);
            int to = Math.Min(lines.Length, line + context);
            sb.AppendLine("Source:");
            for (int i = from; i <= to; i++)
            {
                sb.Append(i == line ? "->" : "  ")
                  .Append(i.ToString(CultureInfo.InvariantCulture).PadLeft(5))
                  .Append(" | ")
                  .AppendLine(lines[i - 1].Replace("\t", "    ").TrimEnd());
            }
        }

        private static string[] ReadSourceLines(string file)
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true))
                {
                    var lines = new List<string>();
                    string l;
                    while ((l = reader.ReadLine()) != null)
                    {
                        lines.Add(l);
                    }

                    return lines.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------------ helpers

        internal void RequireMode(dbgDebugMode required, string what)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            dbgDebugMode mode = Dbg.CurrentMode;
            if (mode == required)
            {
                return;
            }

            string now = mode == dbgDebugMode.dbgDesignMode ? "not debugging" : mode == dbgDebugMode.dbgRunMode ? "running" : "in break mode";
            string hint = required == dbgDebugMode.dbgBreakMode
                ? (mode == dbgDebugMode.dbgRunMode ? " Use debug_break to pause, or wait_for_break." : " Start with debug_start (mode=step_over breaks at the entry point).")
                : "";
            throw new ToolException(what + " requires break mode, but the debugger is " + now + "." + hint);
        }

        internal void RequireDebugging(string what)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                throw new ToolException(what + " requires an active debugging session. Start one with debug_start.");
            }
        }

        internal static T SafeGet<T>(Func<T> getter)
        {
            try
            {
                return getter();
            }
            catch
            {
                return default(T);
            }
        }

        internal static string DescribeFrame(StackFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame == null)
            {
                return "(no frame)";
            }

            var f2 = frame as StackFrame2;
            string file = SafeGet(() => f2?.FileName) ?? "";
            uint line = SafeGet(() => f2?.LineNumber) ?? 0;
            string fn = SafeGet(() => frame.FunctionName) ?? "?";
            string module = SafeGet(() => frame.Module) ?? "";
            string where = file.Length > 0 ? file + ":" + line.ToString(CultureInfo.InvariantCulture) : "[no source]";
            return where + "  in " + fn + (module.Length > 0 ? "  [" + Path.GetFileName(module) + "]" : "");
        }

        internal static string DescribeFrameShort(StackFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame == null)
            {
                return "(no frame)";
            }

            var f2 = frame as StackFrame2;
            string file = SafeGet(() => f2?.FileName) ?? "";
            uint line = SafeGet(() => f2?.LineNumber) ?? 0;
            string fn = SafeGet(() => frame.FunctionName) ?? "?";
            return (file.Length > 0 ? Path.GetFileName(file) + ":" + line.ToString(CultureInfo.InvariantCulture) + " " : "") + fn;
        }

        internal static string ReasonText(dbgEventReason reason)
        {
            switch (reason)
            {
                case dbgEventReason.dbgEventReasonBreakpoint: return "breakpoint";
                case dbgEventReason.dbgEventReasonStep: return "step complete";
                case dbgEventReason.dbgEventReasonExceptionThrown: return "exception thrown";
                case dbgEventReason.dbgEventReasonExceptionNotHandled: return "unhandled exception";
                case dbgEventReason.dbgEventReasonUserBreak: return "paused (break all)";
                case dbgEventReason.dbgEventReasonEndProgram: return "program ended";
                case dbgEventReason.dbgEventReasonStopDebugging: return "stopped by user/agent";
                case dbgEventReason.dbgEventReasonDetachProgram: return "detached";
                case dbgEventReason.dbgEventReasonLaunchProgram: return "launched";
                case dbgEventReason.dbgEventReasonAttachProgram: return "attached";
                case dbgEventReason.dbgEventReasonGo: return "go";
                case dbgEventReason.dbgEventReasonContextSwitch: return "context switch";
                case dbgEventReason.dbgEventReasonNone: return "none";
                default: return reason.ToString().Replace("dbgEventReason", "");
            }
        }

        /// <summary>
        /// Resolves an agent-supplied path: absolute, relative to the solution/folder, or a bare
        /// file name searched in open documents and then under the solution directory.
        /// </summary>
        internal string ResolveSourcePath(string file)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (string.IsNullOrWhiteSpace(file))
            {
                throw new ToolException("'file' is required.");
            }

            file = file.Trim().Trim('"').Replace('/', '\\');
            if (Path.IsPathRooted(file))
            {
                if (File.Exists(file))
                {
                    return Path.GetFullPath(file);
                }

                throw new ToolException("File not found: " + file);
            }

            string root = SolutionDirectory;
            if (root.Length > 0)
            {
                string candidate = Path.GetFullPath(Path.Combine(root, file));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            string suffix = "\\" + file;
            var openMatches = new List<string>();
            try
            {
                foreach (Document doc in _dte.Documents)
                {
                    string full = SafeGet(() => doc.FullName) ?? "";
                    if (full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !openMatches.Contains(full, StringComparer.OrdinalIgnoreCase))
                    {
                        openMatches.Add(full);
                    }
                }
            }
            catch
            {
            }

            // An open editor tab is almost certainly the file meant - but only when that is unambiguous.
            if (openMatches.Count == 1)
            {
                return openMatches[0];
            }

            if (root.Length > 0)
            {
                List<string> matches = SearchFiles(root, Path.GetFileName(file))
                    .Where(p => p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count == 1)
                {
                    return matches[0];
                }

                if (matches.Count > 1)
                {
                    throw new ToolException("'" + file + "' is ambiguous; pass an absolute path. Matches:\n  " + string.Join("\n  ", matches.Take(20)));
                }
            }

            throw new ToolException("File not found: " + file + (root.Length > 0 ? " (searched under " + root + ")" : "") + ". Pass an absolute path.");
        }

        private static IEnumerable<string> SearchFiles(string root, string name)
        {
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", "out", "bin", "obj", "node_modules", "packages", "build" };
            var stack = new Stack<string>();
            stack.Push(root);
            int visited = 0;
            while (stack.Count > 0 && visited < 5000)
            {
                string dir = stack.Pop();
                visited++;
                string[] files;
                string[] dirs;
                try
                {
                    files = Directory.GetFiles(dir, name);
                    dirs = Directory.GetDirectories(dir);
                }
                catch
                {
                    continue;
                }

                foreach (string f in files)
                {
                    yield return f;
                }

                foreach (string d in dirs)
                {
                    if (!skip.Contains(Path.GetFileName(d)))
                    {
                        stack.Push(d);
                    }
                }
            }
        }

        internal sealed class ExceptionRecord
        {
            public ExceptionRecord(string type, string name, int code, string description, bool unhandled)
            {
                Type = type;
                Name = name;
                Code = code;
                Description = description;
                Unhandled = unhandled;
            }

            public string Type { get; }
            public string Name { get; }
            public int Code { get; }
            public string Description { get; }
            public bool Unhandled { get; }

            public string Describe()
            {
                string d = (Description ?? "").Trim();
                return (Type ?? "") + ": " + (Name ?? "") +
                       (Code != 0 ? " (code 0x" + Code.ToString("X8", CultureInfo.InvariantCulture) + ")" : "") +
                       (d.Length > 0 ? " - " + d : "");
            }
        }
    }
}

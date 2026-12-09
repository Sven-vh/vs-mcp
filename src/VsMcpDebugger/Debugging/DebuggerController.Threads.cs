using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using EnvDTE90a;
using Microsoft.VisualStudio.Shell;
using VsMcpDebugger.Options;

namespace VsMcpDebugger.Debugging
{
    /// <summary>
    /// Thread / process level tools: freeze and thaw, parallel stacks, per-thread evaluation,
    /// registers, loaded modules and attachable processes.
    /// </summary>
    internal sealed partial class DebuggerController
    {
        // ------------------------------------------------------------------ thread_freeze

        internal async Task<ToolResult> FreezeThreadAsync(int threadId, bool frozen)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "thread_freeze");
            EnvDTE.Thread t = FindThread(threadId);
            string label = ThreadLabel(t);
            bool was = SafeGet(() => t.IsFrozen);
            if (was == frozen)
            {
                return ToolResult.Ok("Thread " + label + " is already " + (frozen ? "frozen" : "thawed (not frozen)") + ".\n" + FrozenSummary());
            }

            if (frozen)
            {
                t.Freeze();
            }
            else
            {
                t.Thaw();
            }

            bool now = SafeGet(() => t.IsFrozen);
            if (now != frozen)
            {
                return ToolResult.Error("Visual Studio did not " + (frozen ? "freeze" : "thaw") + " thread " + label + " (IsFrozen is still " + now + ").");
            }

            var sb = new StringBuilder();
            sb.AppendLine(frozen
                ? "Thread " + label + " frozen: it stays suspended on debug_continue / steps until thread_freeze(thread_id=" + threadId + ", frozen=false)."
                : "Thread " + label + " thawed: it runs again on the next debug_continue / step.");
            if (frozen && SafeGet(() => Dbg.CurrentThread?.ID) == threadId)
            {
                sb.AppendLine("Note: this is the current thread - stepping it cannot make progress. select_thread(...) another thread before stepping, or thaw it.");
            }

            sb.Append(FrozenSummary());
            RaiseStateChanged();
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private string FrozenSummary()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var frozenIds = new List<string>();
            int total = 0;
            foreach (EnvDTE.Thread t in Dbg.CurrentProgram.Threads)
            {
                total++;
                if (SafeGet(() => t.IsFrozen))
                {
                    frozenIds.Add(SafeGet(() => t.ID).ToString(CultureInfo.InvariantCulture));
                }
            }

            if (frozenIds.Count == 0)
            {
                return "No threads are frozen.";
            }

            return "Frozen threads (" + frozenIds.Count + " of " + total + "): " + string.Join(", ", frozenIds) +
                   (frozenIds.Count == total ? "\nWARNING: every thread is frozen; debug_continue cannot make progress. Thaw at least one." : "");
        }

        private static string ThreadLabel(EnvDTE.Thread t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string name = SafeGet(() => t.Name) ?? "";
            return SafeGet(() => t.ID).ToString(CultureInfo.InvariantCulture) + (name.Length > 0 ? " \"" + Clip(name, 40) + "\"" : "");
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 3) + "...";

        // ------------------------------------------------------------------ get_parallel_stacks

        private sealed class FrameInfo
        {
            public string Function;
            public string File;
            public uint Line;
            public string Module;

            public bool HasSource => File.Length > 0;

            public string Where => HasSource ? Path.GetFileName(File) + ":" + Line.ToString(CultureInfo.InvariantCulture) : "";
        }

        private sealed class ThreadStack
        {
            public int Id;
            public string Label;
            public bool Current;
            public List<FrameInfo> Frames;
            public bool More;
        }

        /// <summary>Reads at most <paramref name="max"/> frames (each frame costs several COM calls).</summary>
        private static List<FrameInfo> ReadFrames(EnvDTE.Thread t, int max, out bool more)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var list = new List<FrameInfo>();
            more = false;
            try
            {
                foreach (StackFrame f in t.StackFrames)
                {
                    if (list.Count >= max)
                    {
                        more = true;
                        break;
                    }

                    var f2 = f as StackFrame2;
                    list.Add(new FrameInfo
                    {
                        Function = SafeGet(() => f.FunctionName) ?? "?",
                        File = SafeGet(() => f2?.FileName) ?? "",
                        Line = SafeGet(() => f2?.LineNumber) ?? 0,
                        Module = Path.GetFileName(SafeGet(() => f.Module) ?? ""),
                    });
                }
            }
            catch
            {
            }

            return list;
        }

        internal async Task<ToolResult> GetParallelStacksAsync(int maxFrames)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "get_parallel_stacks");
            maxFrames = Math.Max(1, Math.Min(maxFrames, 100));
            const int maxThreads = 256;

            int currentId = SafeGet(() => Dbg.CurrentThread.ID);
            var stacks = new List<ThreadStack>();
            int skippedThreads = 0;
            foreach (EnvDTE.Thread t in Dbg.CurrentProgram.Threads)
            {
                if (stacks.Count >= maxThreads)
                {
                    skippedThreads++;
                    continue;
                }

                int id = SafeGet(() => t.ID);
                List<FrameInfo> frames = ReadFrames(t, maxFrames, out bool more);
                stacks.Add(new ThreadStack { Id = id, Label = ThreadLabel(t), Current = id == currentId, Frames = frames, More = more });
            }

            // Threads with the same functions top -> bottom (over the frames read) form one group.
            var groups = stacks
                .GroupBy(s => string.Join("\n", s.Frames.Select(f => f.Function)) + (s.More ? "\n..." : ""), StringComparer.Ordinal)
                .Select(g => g.ToList())
                .OrderByDescending(g => g.Count)
                .ThenBy(g => g[0].Id)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine("Parallel stacks: " + stacks.Count + " thread(s) in " + groups.Count + " group(s) with identical call stacks " +
                          "(top " + maxFrames + " frames compared; '>' = current thread):");
            int groupNo = 0;
            foreach (List<ThreadStack> g in groups)
            {
                groupNo++;
                bool hasCurrent = g.Any(s => s.Current);
                sb.AppendLine();
                sb.Append("Group ").Append(groupNo).Append(": ").Append(g.Count).Append(g.Count == 1 ? " thread" : " threads")
                  .Append(hasCurrent ? " (current)" : "").Append(": ");
                const int maxIds = 20;
                sb.Append(string.Join(", ", g.Take(maxIds).Select(s => (s.Current ? ">" : "") + s.Label)));
                if (g.Count > maxIds)
                {
                    sb.Append(", +").Append(g.Count - maxIds).Append(" more");
                }

                sb.AppendLine();
                AppendSharedStack(sb, g);
            }

            if (skippedThreads > 0)
            {
                sb.AppendLine().AppendLine("(" + skippedThreads + " more threads not read.)");
            }

            sb.AppendLine().Append("Next: select_thread(thread_id) to inspect one, get_callstack(thread_id=...) for a full stack, evaluate_all_threads(expression) to compare a value.");
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private static void AppendSharedStack(StringBuilder sb, List<ThreadStack> group)
        {
            List<FrameInfo> frames = group[0].Frames;
            if (frames.Count == 0)
            {
                sb.AppendLine("  (no call stack available)");
                return;
            }

            int i = 0;
            while (i < frames.Count)
            {
                FrameInfo f = frames[i];
                if (!f.HasSource)
                {
                    int end = i;
                    while (end + 1 < frames.Count && !frames[end + 1].HasSource)
                    {
                        end++;
                    }

                    if (end > i)
                    {
                        sb.Append("  [external code: ").Append(end - i + 1).Append(" frames] ")
                          .Append(FrameNoSource(frames[i])).Append(" .. ").AppendLine(FrameNoSource(frames[end]));
                        i = end + 1;
                        continue;
                    }

                    sb.Append("  ").AppendLine(FrameNoSource(f));
                    i++;
                    continue;
                }

                int index = i;
                bool linesDiffer = group.Skip(1).Any(s => index < s.Frames.Count && (s.Frames[index].File != f.File || s.Frames[index].Line != f.Line));
                sb.Append("  ").Append(Clip(f.Function, 140)).Append("  ").Append(f.Where)
                  .AppendLine(linesDiffer ? " (line differs per thread)" : "");
                i++;
            }

            if (group[0].More)
            {
                sb.AppendLine("  ... more frames");
            }
        }

        private static string FrameNoSource(FrameInfo f) =>
            Clip(f.Function, 100) + (f.Module.Length > 0 ? " [" + f.Module + "]" : "");

        // ------------------------------------------------------------------ evaluate_all_threads

        internal async Task<ToolResult> EvaluateAllThreadsAsync(string expression, string frameChoice)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "evaluate_all_threads");
            if (string.IsNullOrWhiteSpace(expression))
            {
                return ToolResult.Error("'expression' is required.");
            }

            bool sourceFrame = string.Equals(frameChoice, "source", StringComparison.OrdinalIgnoreCase);
            if (!sourceFrame && !string.IsNullOrEmpty(frameChoice) && !string.Equals(frameChoice, "top", StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult.Error("'frame' must be top (default) or source.");
            }

            EnvDTE.Thread original = Dbg.CurrentThread;
            int originalId = SafeGet(() => original.ID);
            int originalFrame = CurrentFrameIndex(original);
            // Per-thread and total budgets keep the call well inside the bridge's 90 s timeout.
            int timeout = Math.Min(McpSettings.Current.EvaluationTimeoutMs, 3000);
            var budget = System.Diagnostics.Stopwatch.StartNew();
            int skipped = 0;
            int maxLen = McpSettings.Current.MaxValueLength;

            var threads = new List<EnvDTE.Thread>();
            foreach (EnvDTE.Thread t in Dbg.CurrentProgram.Threads)
            {
                threads.Add(t);
            }

            var sb = new StringBuilder();
            sb.AppendLine("'" + expression + "' in the " + (sourceFrame ? "topmost frame with source" : "top frame") + " of each of " + threads.Count +
                          " thread(s) ('>' = current thread; the original thread and frame are restored):");
            int ok = 0;
            try
            {
                foreach (EnvDTE.Thread t in threads)
                {
                    if (budget.ElapsedMilliseconds > 45000)
                    {
                        skipped++;
                        continue;
                    }

                    int id = SafeGet(() => t.ID);
                    sb.Append(id == originalId ? "> " : "  ").Append(id.ToString(CultureInfo.InvariantCulture).PadRight(7));
                    try
                    {
                        Dbg.CurrentThread = t;
                        StackFrame frame = PickFrame(t, sourceFrame);
                        if (frame == null)
                        {
                            sb.AppendLine("(no stack frame)");
                            continue;
                        }

                        Dbg.CurrentStackFrame = frame;
                        sb.Append(DescribeFrameShort(frame));
                        if (SafeGet(() => t.IsFrozen))
                        {
                            sb.Append(" [frozen]");
                        }

                        Expression e = Dbg.GetExpression(expression, true, timeout);
                        string value = (SafeGet(() => e.Value) ?? "").Replace("\r", "\\r").Replace("\n", "\\n");
                        if (value.Length > maxLen)
                        {
                            value = value.Substring(0, maxLen) + "...(truncated)";
                        }

                        if (SafeGet(() => e.IsValidValue))
                        {
                            ok++;
                            sb.Append("  = ").AppendLine(value);
                        }
                        else
                        {
                            sb.Append("  error: ").AppendLine(value);
                        }
                    }
                    catch (Exception ex)
                    {
                        sb.Append("  error: ").AppendLine(ex.Message);
                    }
                }
            }
            finally
            {
                RestoreThreadAndFrame(original, originalFrame);
            }

            if (skipped > 0)
            {
                sb.AppendLine("(" + skipped + " more thread(s) skipped: time budget exceeded; use a cheaper expression.)");
            }

            if (ok == 0)
            {
                sb.Append(sourceFrame
                    ? "No thread could evaluate it."
                    : "No thread could evaluate it in its top frame. Threads waiting in system code have no user locals there: try frame=\"source\".");
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private static StackFrame PickFrame(EnvDTE.Thread t, bool sourceFrame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            StackFrame first = null;
            int n = 0;
            foreach (StackFrame f in t.StackFrames)
            {
                first = first ?? f;
                if (!sourceFrame)
                {
                    break;
                }

                string file = SafeGet(() => (f as StackFrame2)?.FileName) ?? "";
                if (file.Length > 0)
                {
                    return f;
                }

                if (++n >= 64)
                {
                    break;
                }
            }

            return first;
        }

        private void RestoreThreadAndFrame(EnvDTE.Thread thread, int frameIndex)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                Dbg.CurrentThread = thread;
                if (frameIndex >= 0)
                {
                    Dbg.CurrentStackFrame = thread.StackFrames.Item(frameIndex + 1);
                }
            }
            catch
            {
            }

            UpdateStateSummary();
        }

        // ------------------------------------------------------------------ get_registers

        private static readonly string[] X64Registers =
            { "rax", "rbx", "rcx", "rdx", "rsi", "rdi", "rbp", "rsp", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "rip", "efl" };

        private static readonly string[] X86Registers = { "eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp", "eip", "efl" };

        private static readonly Regex RegisterName = new Regex(@"^[A-Za-z][A-Za-z0-9]*$", RegexOptions.Compiled);

        internal async Task<ToolResult> GetRegistersAsync(IList<string> names)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "get_registers");
            StackFrame frame = Dbg.CurrentStackFrame;
            string language = SafeGet(() => frame?.Language) ?? "";
            if (IsManagedLanguage(language))
            {
                return ToolResult.Error("CPU registers are only available in native (C/C++) frames; the selected frame is " + language + " (" + DescribeFrameShort(frame) +
                                        "). In mixed-mode debugging, select_frame a native frame first.");
            }

            EnvDTE.Thread thread = SafeGet(() => Dbg.CurrentThread);
            int frameIndex = thread != null ? CurrentFrameIndex(thread) : -1;
            string where = "frame " + (frameIndex >= 0 ? "#" + frameIndex + " " : "") + DescribeFrameShort(frame) +
                           (frameIndex > 0 ? " (caller frame: values as unwound for this frame)" : "");

            var items = new List<string>();
            string header;
            if (names != null && names.Count > 0)
            {
                foreach (string raw in names)
                {
                    string name = (raw ?? "").Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    string value = RegisterName.IsMatch(name)
                        ? EvaluateRegister(name, out _)
                        : EvaluateRaw(name, out _);
                    items.Add(name + "=" + value);
                }

                header = "Registers at " + where + ":";
            }
            else
            {
                string[] set;
                string arch;
                EvaluateRegister("rip", out bool isX64);
                if (isX64)
                {
                    set = X64Registers;
                    arch = "x64";
                }
                else
                {
                    string eip = EvaluateRegister("eip", out bool isX86);
                    if (!isX86)
                    {
                        return ToolResult.Error("Could not read CPU registers (@rip / @eip: " + eip + ") at " + DescribeFrameShort(frame) +
                                                ". Registers need a native (C/C++) frame" + (language.Length > 0 ? "; frame language: " + language : "") +
                                                ". For other registers pass names, e.g. names=[\"pc\", \"sp\"].");
                    }

                    set = X86Registers;
                    arch = "x86";
                }

                foreach (string r in set)
                {
                    items.Add(r + "=" + EvaluateRegister(r, out _));
                }

                header = "Registers (" + arch + ") at " + where + ":";
            }

            var sb = new StringBuilder();
            sb.AppendLine(header);
            // Four per line when the values are short (plain registers), else one per line.
            bool compact = items.All(s => s.Length <= 32);
            int perLine = compact ? 4 : 1;
            int width = compact ? items.Max(s => s.Length) + 2 : 0;
            for (int i = 0; i < items.Count; i += perLine)
            {
                sb.Append("  ").AppendLine(string.Concat(items.Skip(i).Take(perLine).Select(s => s.PadRight(width))).TrimEnd());
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private static bool IsManagedLanguage(string language) =>
            language.IndexOf('#') >= 0 ||
            language.IndexOf("Basic", StringComparison.OrdinalIgnoreCase) >= 0 ||
            language.Equals("VB", StringComparison.OrdinalIgnoreCase) ||
            language.IndexOf("Managed", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Evaluates a register by name: @name,x then $name,x then @name (e.g. xmm registers).</summary>
        private string EvaluateRegister(string name, out bool ok)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string lower = name.ToLowerInvariant();
            var candidates = new List<string> { "@" + lower + ",x", "$" + lower + ",x", "@" + lower };
            if (lower == "efl" || lower == "eflags")
            {
                candidates.AddRange(new[] { "@eflags,x", "@efl,x" });
            }

            string firstError = null;
            foreach (string expr in candidates.Distinct())
            {
                string value = EvaluateRaw(expr, out ok);
                if (ok)
                {
                    return value;
                }

                firstError = firstError ?? value;
            }

            ok = false;
            return "? (" + firstError + ")";
        }

        private string EvaluateRaw(string expression, out bool ok)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression e = SafeGet(() => Dbg.GetExpression(expression, false, Math.Min(McpSettings.Current.EvaluationTimeoutMs, 3000)));
            ok = e != null && SafeGet(() => e.IsValidValue);
            string value = e == null ? "evaluation failed" : (SafeGet(() => e.Value) ?? "").Replace("\r", " ").Replace("\n", " ");
            return Clip(value, 300);
        }

        // ------------------------------------------------------------------ list_processes

        internal async Task<ToolResult> ListProcessesAsync(string filter)
        {
            await _jtf.SwitchToMainThreadAsync();
            var debugged = new HashSet<int>();
            try
            {
                foreach (EnvDTE.Process p in Dbg.DebuggedProcesses)
                {
                    debugged.Add(SafeGet(() => p.ProcessID));
                }
            }
            catch
            {
            }

            var rows = new List<(int pid, string name, string title, string mark)>();
            Dictionary<int, string> titles = NativeProcesses.MainWindowTitles();
            int total = 0;
            foreach (EnvDTE.Process p in Dbg.LocalProcesses)
            {
                total++;
                int pid = SafeGet(() => p.ProcessID);
                string name = Path.GetFileName(SafeGet(() => p.Name) ?? "");
                titles.TryGetValue(pid, out string title);
                title = title ?? "";
                if (!string.IsNullOrEmpty(filter) &&
                    name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    pid.ToString(CultureInfo.InvariantCulture) != filter.Trim())
                {
                    continue;
                }

                string mark = debugged.Contains(pid) ? "[debugging]"
                    : pid == _devenvPid ? "[this Visual Studio]"
                    : SafeGet(() => (p as Process2)?.IsBeingDebugged ?? false) ? "[debugged elsewhere]"
                    : "";
                rows.Add((pid, name, title, mark));
            }

            if (rows.Count == 0)
            {
                return ToolResult.Ok("No local process matches '" + filter + "' (" + total + " processes checked, by name, window title or pid).");
            }

            rows.Sort((a, b) =>
            {
                int c = string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : a.pid.CompareTo(b.pid);
            });

            const int cap = 100;
            var sb = new StringBuilder();
            sb.AppendLine((string.IsNullOrEmpty(filter) ? "Local processes" : "Local processes matching '" + filter + "'") +
                          " (" + rows.Count + (string.IsNullOrEmpty(filter) ? "" : " of " + total) + "): pid  name  [state]  \"main window title\"");
            foreach (var r in rows.Take(cap))
            {
                sb.Append("  ").Append(r.pid.ToString(CultureInfo.InvariantCulture).PadRight(7)).Append(r.name);
                if (r.mark.Length > 0)
                {
                    sb.Append("  ").Append(r.mark);
                }

                if (r.title.Length > 0)
                {
                    sb.Append("  \"").Append(Clip(r.title.Replace("\r", " ").Replace("\n", " "), 80)).Append('"');
                }

                sb.AppendLine();
            }

            if (rows.Count > cap)
            {
                sb.AppendLine("  ... " + (rows.Count - cap) + " more (narrow with filter)");
            }

            sb.Append("Attach with debug_attach(pid=...) (or process_name=... if unique).");
            return ToolResult.Ok(sb.ToString());
        }

        // ------------------------------------------------------------------ get_modules

        internal async Task<ToolResult> GetModulesAsync(string filter)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireDebugging("get_modules");
            int pid = SafeGet(() => Dbg.CurrentProcess?.ProcessID) ?? 0;
            string procName = Path.GetFileName(SafeGet(() => Dbg.CurrentProcess?.Name) ?? "");
            if (pid <= 0)
            {
                pid = _debuggeePid;
                procName = _debuggeeName ?? "";
            }

            if (pid <= 0)
            {
                return ToolResult.Error("No debugged process found. Start one with debug_start or debug_attach.");
            }

            List<NativeProcesses.ModuleInfo> modules;
            try
            {
                modules = NativeProcesses.Modules(pid);
            }
            catch (Exception ex)
            {
                return ToolResult.Error("Cannot list the modules of pid " + pid + ": " + ex.Message + " (remote debugging is not supported by get_modules).");
            }

            List<NativeProcesses.ModuleInfo> shown = string.IsNullOrEmpty(filter)
                ? modules
                : modules.Where(m => m.Path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            bool wide = modules.Any(m => m.Base > uint.MaxValue);
            var sb = new StringBuilder();
            sb.AppendLine("Modules of " + (procName.Length > 0 ? procName + " " : "") + "(pid " + pid + "): " + modules.Count + " loaded" +
                          (string.IsNullOrEmpty(filter) ? "" : ", " + shown.Count + " matching '" + filter + "'") +
                          " (load order; name  base  size  path):");
            const int cap = 300;
            foreach (NativeProcesses.ModuleInfo m in shown.Take(cap))
            {
                sb.Append("  ").Append(System.IO.Path.GetFileName(m.Path).PadRight(28))
                  .Append(" 0x").Append(m.Base.ToString(wide ? "X16" : "X8", CultureInfo.InvariantCulture))
                  .Append("  0x").Append(m.Size.ToString("X", CultureInfo.InvariantCulture).PadRight(8))
                  .Append(' ').Append(FormatSize(m.Size).PadLeft(8))
                  .Append("  ").AppendLine(m.Path);
            }

            if (shown.Count > cap)
            {
                sb.AppendLine("  ... " + (shown.Count - cap) + " more (narrow with filter)");
            }

            if (shown.Count == 0)
            {
                sb.AppendLine("  (none match)");
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private static string FormatSize(long bytes) =>
            bytes >= 1024 * 1024
                ? (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
                : (bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB";

        // ------------------------------------------------------------------ native helpers

        private static class NativeProcesses
        {
            internal sealed class ModuleInfo
            {
                public string Path;
                public ulong Base;
                public long Size;
            }

            /// <summary>First visible, unowned, titled top-level window per process: one EnumWindows pass.</summary>
            internal static Dictionary<int, string> MainWindowTitles()
            {
                var result = new Dictionary<int, string>();
                try
                {
                    EnumWindows((hwnd, _) =>
                    {
                        if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                        {
                            return true;
                        }

                        int len = GetWindowTextLength(hwnd);
                        if (len <= 0)
                        {
                            return true;
                        }

                        GetWindowThreadProcessId(hwnd, out uint pid);
                        if (result.ContainsKey((int)pid))
                        {
                            return true;
                        }

                        var text = new StringBuilder(Math.Min(len, 512) + 1);
                        GetWindowText(hwnd, text, text.Capacity);
                        if (text.Length > 0)
                        {
                            result[(int)pid] = text.ToString();
                        }

                        return true;
                    }, IntPtr.Zero);
                }
                catch
                {
                }

                return result;
            }

            internal static List<ModuleInfo> Modules(int pid)
            {
                IntPtr process = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
                if (process == IntPtr.Zero)
                {
                    throw new InvalidOperationException("OpenProcess failed (Win32 error " + Marshal.GetLastWin32Error() + ")");
                }

                try
                {
                    IntPtr[] handles = new IntPtr[1024];
                    int needed = 0;
                    bool ok = false;
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        ok = EnumProcessModulesEx(process, handles, handles.Length * IntPtr.Size, out needed, LIST_MODULES_ALL);
                        if (ok && needed > handles.Length * IntPtr.Size)
                        {
                            handles = new IntPtr[needed / IntPtr.Size + 64];
                            ok = false;
                            continue;
                        }

                        if (ok)
                        {
                            break;
                        }

                        // ERROR_PARTIAL_COPY while the loader is busy: retry.
                        System.Threading.Thread.Sleep(20);
                    }

                    if (!ok)
                    {
                        throw new InvalidOperationException("EnumProcessModulesEx failed (Win32 error " + Marshal.GetLastWin32Error() + ")");
                    }

                    int count = Math.Min(needed / IntPtr.Size, handles.Length);
                    var list = new List<ModuleInfo>(count);
                    var name = new StringBuilder(1024);
                    for (int i = 0; i < count; i++)
                    {
                        name.Clear();
                        if (GetModuleFileNameEx(process, handles[i], name, name.Capacity) == 0)
                        {
                            continue;
                        }

                        ulong baseAddr = (ulong)handles[i].ToInt64();
                        long size = 0;
                        if (GetModuleInformation(process, handles[i], out MODULEINFO info, Marshal.SizeOf(typeof(MODULEINFO))))
                        {
                            baseAddr = (ulong)info.lpBaseOfDll.ToInt64();
                            size = info.SizeOfImage;
                        }

                        list.Add(new ModuleInfo { Path = name.ToString(), Base = baseAddr, Size = size });
                    }

                    return list;
                }
                finally
                {
                    CloseHandle(process);
                }
            }

            private const uint GW_OWNER = 4;
            private const uint PROCESS_QUERY_INFORMATION = 0x0400;
            private const uint PROCESS_VM_READ = 0x0010;
            private const uint LIST_MODULES_ALL = 0x03;

            [StructLayout(LayoutKind.Sequential)]
            private struct MODULEINFO
            {
                public IntPtr lpBaseOfDll;
                public uint SizeOfImage;
                public IntPtr EntryPoint;
            }

            private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

            [DllImport("user32.dll")]
            private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

            [DllImport("user32.dll")]
            private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

            [DllImport("user32.dll")]
            private static extern bool IsWindowVisible(IntPtr hwnd);

            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetWindowTextLength(IntPtr hwnd);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

            [DllImport("kernel32.dll")]
            private static extern bool CloseHandle(IntPtr handle);

            [DllImport("psapi.dll", SetLastError = true)]
            private static extern bool EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, int cb, out int needed, uint filterFlag);

            [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern uint GetModuleFileNameEx(IntPtr process, IntPtr module, StringBuilder fileName, int size);

            [DllImport("psapi.dll", SetLastError = true)]
            private static extern bool GetModuleInformation(IntPtr process, IntPtr module, out MODULEINFO info, int cb);
        }
    }
}

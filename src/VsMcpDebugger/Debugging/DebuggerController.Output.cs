using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using VsMcpDebugger.Options;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        private static readonly Regex NoiseLine = new Regex(
            @"^('.*' \([^)]*\): (Loaded|Unloaded) '|The thread .* has exited with code|The thread '.*' \(0x[0-9a-f]+\) has exited)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ExitCodeLine = new Regex(
            @"The program '([^']*)' has exited with code (-?\d+) \((0x[0-9a-fA-F]+)\)",
            RegexOptions.Compiled);

        private readonly Dictionary<string, PaneCursor> _paneCursors = new Dictionary<string, PaneCursor>(StringComparer.OrdinalIgnoreCase);
        private PaneCursor _debugReportCursor = new PaneCursor();

        private static readonly Regex ExceptionLine = new Regex(
            @"^(Exception thrown at |Unhandled exception at |Exception thrown: |Unhandled exception: |A breakpoint instruction ).*",
            RegexOptions.Compiled | RegexOptions.Multiline);

        /// <summary>
        /// A read position in an output pane. Visual Studio clears the Debug pane when a session
        /// starts, so a bare offset would land mid-line in the new text; remembering the text just
        /// before the position detects that.
        /// </summary>
        internal sealed class PaneCursor
        {
            private int _pos;
            private string _before = "";

            public int Resolve(string text)
            {
                if (_pos > text.Length || (_pos > 0 && string.CompareOrdinal(text, _pos - _before.Length, _before, 0, _before.Length) != 0))
                {
                    return 0;
                }

                return _pos;
            }

            public void Set(string text)
            {
                _pos = text.Length;
                int n = Math.Min(64, text.Length);
                _before = text.Substring(text.Length - n, n);
            }
        }

        /// <summary>Last exception line of the current session in the Debug pane, or null.</summary>
        private string FindLastExceptionLine()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string text = SafeGet(() => GetPaneText("Debug"));
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            // Only the exception lines at the very end of the output belong to this break: an
            // exception stops the program immediately, so nothing else can have been written after
            // them. An older, caught exception followed by more output is not reported.
            List<string> lines = SplitLines(text.Substring(_sessionStart.Resolve(text)))
                .Where(l => !NoiseLine.IsMatch(l))
                .ToList();
            // VS may add a detail line after it ("**ptr** was nullptr."), so the exception line has to
            // be among the last three; the block runs from its first exception line to the end.
            int last = -1;
            for (int i = lines.Count - 1; i >= Math.Max(0, lines.Count - 3); i--)
            {
                if (ExceptionLine.IsMatch(lines[i]))
                {
                    last = i;
                    break;
                }
            }

            if (last < 0)
            {
                return null;
            }

            int first = last;
            while (first > 0 && ExceptionLine.IsMatch(lines[first - 1]))
            {
                first--;
            }

            var block = lines.Skip(first).Select(l => l.Replace("**", "").Trim()).Distinct();
            return string.Join(" | ", block);
        }

        internal OutputWindowPane FindPane(string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (OutputWindowPane pane in _dte.ToolWindows.OutputWindow.OutputWindowPanes)
            {
                if (string.Equals(SafeGet(() => pane.Name), name, StringComparison.OrdinalIgnoreCase))
                {
                    return pane;
                }
            }

            return null;
        }

        internal string GetPaneText(string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            OutputWindowPane pane = FindPane(name);
            if (pane == null)
            {
                return null;
            }

            TextDocument doc = pane.TextDocument;
            return doc.StartPoint.CreateEditPoint().GetText(doc.EndPoint) ?? "";
        }

        private List<string> PaneNames()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var names = new List<string>();
            foreach (OutputWindowPane pane in _dte.ToolWindows.OutputWindow.OutputWindowPanes)
            {
                names.Add(SafeGet(() => pane.Name));
            }

            return names;
        }

        internal async Task<ToolResult> GetOutputAsync(string paneName, int? tailLines, bool sinceLast, bool? filterNoise, string contains)
        {
            await _jtf.SwitchToMainThreadAsync();
            paneName = string.IsNullOrWhiteSpace(paneName) ? "Debug" : paneName.Trim();
            string text = GetPaneText(paneName);
            if (text == null)
            {
                return ToolResult.Error("No output pane named '" + paneName + "'. Available panes: " + string.Join(", ", PaneNames()) +
                                        (paneName.Equals("Debug", StringComparison.OrdinalIgnoreCase) ? " (the Debug pane appears after the first debugging session)" : ""));
            }

            int cursor = 0;
            if (!_paneCursors.TryGetValue(paneName, out PaneCursor paneCursor))
            {
                paneCursor = _paneCursors[paneName] = new PaneCursor();
            }

            if (sinceLast)
            {
                cursor = paneCursor.Resolve(text);
            }

            paneCursor.Set(text);
            string slice = text.Substring(cursor);

            bool filter = filterNoise ?? (McpSettings.Current.FilterDebugOutputNoise && paneName.Equals("Debug", StringComparison.OrdinalIgnoreCase));
            IEnumerable<string> lines = SplitLines(slice);
            if (filter)
            {
                lines = lines.Where(l => !NoiseLine.IsMatch(l));
            }

            if (!string.IsNullOrEmpty(contains))
            {
                lines = lines.Where(l => l.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            List<string> list = lines.ToList();
            int total = list.Count;
            int tail = tailLines ?? 200;
            if (tail > 0 && list.Count > tail)
            {
                list = list.Skip(list.Count - tail).ToList();
            }

            string body = string.Join("\n", list);
            int max = McpSettings.Current.MaxOutputChars;
            if (body.Length > max)
            {
                body = "...(truncated)\n" + body.Substring(body.Length - max);
            }

            string header = "Output pane '" + paneName + "'" + (sinceLast ? " (new since last read)" : "") +
                            ": " + total + " line(s)" + (total > list.Count ? ", showing last " + list.Count : "") +
                            (filter ? ", module-load/thread-exit noise hidden" : "") + ".";
            return ToolResult.Ok(header + (body.Length > 0 ? "\n" + body : "\n(empty)"));
        }

        private static IEnumerable<string> SplitLines(string text) =>
            text.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 0);

        /// <summary>Called before an action that may start a new session.</summary>
        private void MarkDebugOutputForNewSession(bool newSession)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (newSession)
            {
                _debugReportCursor.Set(SafeGet(() => GetPaneText("Debug")) ?? "");
            }
        }

        private void AppendNewDebugOutput(StringBuilder sb)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string text = SafeGet(() => GetPaneText("Debug"));
            if (text == null)
            {
                return;
            }

            string slice = text.Substring(_debugReportCursor.Resolve(text));
            _debugReportCursor.Set(text);

            IEnumerable<string> lines = SplitLines(slice);
            if (McpSettings.Current.FilterDebugOutputNoise)
            {
                lines = lines.Where(l => !NoiseLine.IsMatch(l));
            }

            List<string> list = lines.ToList();
            if (list.Count == 0)
            {
                return;
            }

            const int maxLines = 40;
            sb.AppendLine("New debug output:");
            if (list.Count > maxLines)
            {
                sb.AppendLine("  ...(" + (list.Count - maxLines) + " earlier lines; see get_output)");
                list = list.Skip(list.Count - maxLines).ToList();
            }

            foreach (string l in list)
            {
                sb.Append("  ").AppendLine(l.Length > 500 ? l.Substring(0, 500) + "..." : l);
            }
        }

        private string FindExitCodeText()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string text = SafeGet(() => GetPaneText("Debug"));
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            // Only this session's output (the pane is not always cleared between sessions).
            text = text.Substring(_sessionStart.Resolve(text));

            MatchCollection matches = ExitCodeLine.Matches(text);
            if (matches.Count == 0)
            {
                return null;
            }

            Match m = matches[matches.Count - 1];
            return "program '" + m.Groups[1].Value + "' exited with code " + m.Groups[2].Value + " (" + m.Groups[3].Value + ")";
        }

        internal async Task<ToolResult> GetErrorListAsync(int max, bool errorsOnly)
        {
            await _jtf.SwitchToMainThreadAsync();
            ErrorItems items = _dte.ToolWindows.ErrorList.ErrorItems;
            int count = items.Count;
            var sb = new StringBuilder();
            int errors = 0, warnings = 0, messages = 0, shown = 0;
            for (int i = 1; i <= count; i++)
            {
                ErrorItem item = items.Item(i);
                vsBuildErrorLevel level = SafeGet(() => item.ErrorLevel);
                string kind;
                switch (level)
                {
                    case vsBuildErrorLevel.vsBuildErrorLevelHigh: kind = "error"; errors++; break;
                    case vsBuildErrorLevel.vsBuildErrorLevelMedium: kind = "warning"; warnings++; break;
                    default: kind = "message"; messages++; break;
                }

                if ((errorsOnly && kind != "error") || shown >= max)
                {
                    continue;
                }

                shown++;
                string file = SafeGet(() => item.FileName) ?? "";
                sb.Append(kind).Append(": ");
                if (file.Length > 0)
                {
                    sb.Append(file).Append('(').Append(SafeGet(() => item.Line)).Append(',').Append(SafeGet(() => item.Column)).Append("): ");
                }

                sb.AppendLine(SafeGet(() => item.Description));
            }

            return ToolResult.Ok("Error List: " + errors + " error(s), " + warnings + " warning(s), " + messages + " message(s)" +
                                 " (includes IntelliSense entries unless the Error List filter is set to Build Only).\n" + sb.ToString().TrimEnd());
        }
    }
}

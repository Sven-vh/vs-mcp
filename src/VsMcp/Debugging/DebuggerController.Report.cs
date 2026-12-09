using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using VsMcp.Options;

namespace VsMcp.Debugging
{
    /// <summary>How much an execution tool's stop report contains.</summary>
    internal enum ReportMode
    {
        /// <summary>Delta against the last report the agent saw: changed locals/watches only, stack only when it changed.</summary>
        Auto,

        /// <summary>Everything, every time (the pre-delta behavior).</summary>
        Full,

        /// <summary>State + location + the current source line only. Does not move the delta baseline.</summary>
        Brief,
    }

    internal sealed partial class DebuggerController
    {
        // Baseline of the last report that showed locals/stack/watches: what the agent has already seen.
        private string _baseFrameKey;
        private string _baseStackKey;
        private Dictionary<string, string> _baseLocals;
        private Dictionary<string, string> _baseWatches;
        private string _lastThreadKey;

        /// <summary>Report mode for the tool call being dispatched (set by the router, Auto by default).</summary>
        internal ReportMode RequestedReport { get; set; } = ReportMode.Auto;

        internal static ReportMode ParseReportMode(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "":
                case "auto":
                case "delta":
                    return ReportMode.Auto;
                case "full":
                    return ReportMode.Full;
                case "brief":
                case "minimal":
                case "none":
                    return ReportMode.Brief;
                default:
                    throw new ToolException("'report' must be auto, full or brief.");
            }
        }

        /// <summary>Forget what the agent has seen (new session): the next report is complete.</summary>
        internal void ResetReportBaseline()
        {
            _baseFrameKey = null;
            _baseStackKey = null;
            _baseLocals = null;
            _baseWatches = null;
        }

        /// <summary>Path relative to the solution/folder when it is inside it (shorter, and accepted back by every tool).</summary>
        internal string DisplayPath(string file)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (string.IsNullOrEmpty(file))
            {
                return file ?? "";
            }

            string root = SafeGet(() => SolutionDirectory) ?? "";
            if (root.Length > 0)
            {
                string r = root.TrimEnd('\\', '/') + "\\";
                if (file.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                {
                    return file.Substring(r.Length).Replace('\\', '/');
                }
            }

            return file;
        }


        /// <summary>Strips the solution/folder prefix from every path in a text.</summary>
        internal string ShortenPaths(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string root = SafeGet(() => SolutionDirectory) ?? "";
            if (string.IsNullOrEmpty(text) || root.Length == 0)
            {
                return text;
            }

            string prefix = root.TrimEnd('\\', '/') + "\\";
            var sb = new StringBuilder(text.Length);
            int pos = 0;
            while (true)
            {
                int hit = text.IndexOf(prefix, pos, StringComparison.OrdinalIgnoreCase);
                if (hit < 0)
                {
                    sb.Append(text, pos, text.Length - pos);
                    return sb.ToString();
                }

                sb.Append(text, pos, hit - pos);
                int end = hit + prefix.Length;
                while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != ':' )
                {
                    end++;
                }

                sb.Append(text.Substring(hit + prefix.Length, end - hit - prefix.Length).Replace('\\', '/'));
                pos = end;
            }
        }

        private static readonly string[] ExternalPathMarkers =
        {
            "\\vctools\\crt\\", "\\crt\\src\\", "\\Microsoft Visual Studio\\", "\\Windows Kits\\", "\\a\\_work\\", "\\minkernel\\", "\\onecore\\",
        };

        /// <summary>Frames the agent cannot do anything with: no source, or runtime/SDK/OS sources.</summary>
        private static bool IsExternalFile(string file)
        {
            if (string.IsNullOrEmpty(file))
            {
                return true;
            }

            foreach (string marker in ExternalPathMarkers)
            {
                if (file.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private string FrameText(StackFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var f2 = frame as EnvDTE90a.StackFrame2;
            string file = SafeGet(() => f2?.FileName) ?? "";
            uint line = SafeGet(() => f2?.LineNumber) ?? 0;
            string fn = SafeGet(() => frame?.FunctionName) ?? "?";
            if (file.Length > 0)
            {
                return DisplayPath(file) + ":" + line.ToString(CultureInfo.InvariantCulture) + "  " + fn;
            }

            string module = SafeGet(() => frame?.Module) ?? "";
            return fn + (module.Length > 0 ? "  [" + Path.GetFileName(module) + "]" : "");
        }

        /// <summary>
        /// Call stack for a stop report. Auto: "unchanged" when everything below the top frame is the
        /// same as in the last report; otherwise user frames with runs of external frames collapsed.
        /// </summary>
        private void AppendSmartCallStack(StringBuilder sb, EnvDTE.Thread thread, string stackKey, bool delta)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (thread == null)
            {
                return;
            }

            if (delta && stackKey == _baseStackKey)
            {
                sb.AppendLine("Call stack: unchanged since the last report (get_callstack for all frames).");
                return;
            }

            _baseStackKey = stackKey;
            const int maxLines = 8;
            const int maxScan = 60;
            int selected = CurrentFrameIndex(thread);
            var lines = new List<string>();
            int index = 0;
            int externalStart = -1;
            int total = SafeGet(() => thread.StackFrames.Count);
            bool truncated = false;

            void FlushExternal(int end)
            {
                if (externalStart >= 0)
                {
                    int n = end - externalStart;
                    lines.Add("  " + (n == 1 ? "#" + externalStart : "#" + externalStart + "-" + (end - 1)) + "  [external code" + (n > 1 ? ", " + n + " frames" : "") + "]");
                    externalStart = -1;
                }
            }

            foreach (StackFrame f in thread.StackFrames)
            {
                if (index >= maxScan || lines.Count >= maxLines)
                {
                    truncated = true;
                    break;
                }

                var f2 = f as EnvDTE90a.StackFrame2;
                string file = SafeGet(() => f2?.FileName) ?? "";
                if (IsExternalFile(file) && index != selected && index != 0)
                {
                    if (externalStart < 0)
                    {
                        externalStart = index;
                    }
                }
                else
                {
                    FlushExternal(index);
                    lines.Add((index == selected ? "> #" : "  #") + index.ToString(CultureInfo.InvariantCulture).PadRight(3) + FrameText(f));
                }

                index++;
            }

            if (!truncated)
            {
                FlushExternal(index);
            }

            sb.AppendLine("Call stack (" + total + " frames):");
            foreach (string l in lines)
            {
                sb.AppendLine(l);
            }

            if (truncated && total > index)
            {
                sb.AppendLine("  ... " + (total - index) + " more (get_callstack)");
            }
        }

        /// <summary>Identity of the stack below the top frame plus the top function: unchanged = same frame, only the line moved.</summary>
        private string StackKey(EnvDTE.Thread thread, StackFrame top)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var sb = new StringBuilder();
            sb.Append(_debuggeePid).Append('|').Append(SafeGet(() => thread?.ID)).Append('|').Append(SafeGet(() => top?.FunctionName)).Append('|');
            StackFrames frames = SafeGet(() => thread?.StackFrames);
            if (frames == null)
            {
                return sb.ToString();
            }

            // Only frames with user source count: Visual Studio sometimes reports the runtime frames
            // as one collapsed "[External Code]" frame and sometimes one by one, which would make an
            // unchanged stack look different.
            int i = 0;
            foreach (StackFrame f in frames)
            {
                if (i > 0)
                {
                    var f2 = f as EnvDTE90a.StackFrame2;
                    string file = SafeGet(() => f2?.FileName) ?? "";
                    if (!IsExternalFile(file))
                    {
                        sb.Append(SafeGet(() => f.FunctionName)).Append('@').Append(SafeGet(() => f2?.LineNumber)).Append(';');
                    }
                }

                if (++i > 64)
                {
                    break;
                }
            }

            return sb.ToString();
        }

        /// <summary>Top-level locals and arguments, each formatted as AppendExpression does.</summary>
        private List<KeyValuePair<string, string>> CollectLocals(StackFrame frame, int depth)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Collect(Func<Expressions> source)
            {
                Expressions list = SafeGet(source);
                if (list == null)
                {
                    return;
                }

                try
                {
                    foreach (Expression e in list)
                    {
                        string name = SafeGet(() => e.Name) ?? "";
                        if (!seen.Add(name))
                        {
                            continue;
                        }

                        var one = new StringBuilder();
                        AppendExpression(one, e, depth, "  ", null);
                        result.Add(new KeyValuePair<string, string>(name, one.ToString().TrimEnd()));
                    }
                }
                catch
                {
                }
            }

            Collect(() => frame.Locals);
            Collect(() => frame.Arguments);
            return result;
        }

        private void AppendSmartLocals(StringBuilder sb, StackFrame frame, string frameKey, int depth, bool delta)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame == null)
            {
                return;
            }

            List<KeyValuePair<string, string>> locals = CollectLocals(frame, depth);
            Dictionary<string, string> previous = delta && frameKey == _baseFrameKey ? _baseLocals : null;
            _baseFrameKey = frameKey;
            _baseLocals = locals.GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.First().Value);

            if (locals.Count == 0)
            {
                sb.AppendLine("Locals: (none)");
                return;
            }

            if (previous == null)
            {
                sb.AppendLine("Locals:");
                foreach (KeyValuePair<string, string> kv in locals)
                {
                    sb.AppendLine(kv.Value);
                }

                return;
            }

            var changed = locals.Where(kv => !previous.TryGetValue(kv.Key, out string old) || old != kv.Value).ToList();
            int unchanged = locals.Count - changed.Count;
            if (changed.Count == 0)
            {
                sb.AppendLine("Locals: " + unchanged + " unchanged (get_locals for values).");
                return;
            }

            sb.AppendLine("Locals changed (" + unchanged + " unchanged, not shown):");
            foreach (KeyValuePair<string, string> kv in changed)
            {
                string old = previous.TryGetValue(kv.Key, out string o) ? o : null;
                string line = kv.Value;
                // One-line values: "  x (int) = 5   (was 4)". Multi-line (expanded) values are just shown.
                if (old != null && line.IndexOf('\n') < 0 && old.IndexOf('\n') < 0)
                {
                    int eq = old.IndexOf(" = ", StringComparison.Ordinal);
                    if (eq > 0)
                    {
                        line += "   (was " + old.Substring(eq + 3) + ")";
                    }
                }
                else if (old == null)
                {
                    line += "   (new)";
                }

                sb.AppendLine(line);
            }
        }

        private void AppendSmartWatches(StringBuilder sb, int depth, bool delta)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string[] watches = Watches;
            if (watches.Length == 0)
            {
                return;
            }

            var current = new Dictionary<string, string>(StringComparer.Ordinal);
            var lines = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < watches.Length; i++)
            {
                string w = watches[i];
                Expression e = SafeGet(() => Dbg.GetExpression(w, true, McpSettings.Current.EvaluationTimeoutMs));
                string text;
                if (e == null)
                {
                    text = "  #" + (i + 1) + " " + w + " = (evaluation failed)";
                }
                else
                {
                    var one = new StringBuilder();
                    AppendExpression(one, e, depth, "", w);
                    text = "  #" + (i + 1) + " " + one.ToString().TrimEnd().Replace("\n    ", "\n      ");
                }

                current[w] = text;
                lines.Add(new KeyValuePair<string, string>(w, text));
            }

            Dictionary<string, string> previous = delta ? _baseWatches : null;
            _baseWatches = current;
            if (previous == null)
            {
                sb.AppendLine("Watch:");
                foreach (KeyValuePair<string, string> kv in lines)
                {
                    sb.AppendLine(kv.Value);
                }

                return;
            }

            var changed = lines.Where(kv => !previous.TryGetValue(kv.Key, out string old) || old != kv.Value).ToList();
            if (changed.Count == 0)
            {
                sb.AppendLine("Watch: " + lines.Count + " unchanged.");
                return;
            }

            sb.AppendLine("Watch changed (" + (lines.Count - changed.Count) + " unchanged):");
            foreach (KeyValuePair<string, string> kv in changed)
            {
                sb.AppendLine(kv.Value);
            }
        }
    }
}

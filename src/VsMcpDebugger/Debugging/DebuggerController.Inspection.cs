using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE90a;
using Microsoft.VisualStudio.Shell;
using VsMcpDebugger.Options;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        // ------------------------------------------------------------------ call stack / frames

        internal async Task<ToolResult> GetCallStackAsync(int maxFrames, int? threadId)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "get_callstack");
            var sb = new StringBuilder();
            if (threadId.HasValue)
            {
                EnvDTE.Thread t = FindThread(threadId.Value);
                AppendCallStack(sb, maxFrames, "Call stack of thread " + t.ID + " " + t.Name + ":", t);
            }
            else
            {
                AppendCallStack(sb, maxFrames, "Call stack ('>' = selected frame; select_frame(index) to inspect another frame):");
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private void AppendCallStack(StringBuilder sb, int maxFrames, string header, EnvDTE.Thread thread = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            thread = thread ?? SafeGet(() => Dbg.CurrentThread);
            if (thread == null)
            {
                return;
            }

            bool sameThread = SafeGet(() => Dbg.CurrentThread?.ID) == SafeGet(() => thread.ID);
            int selectedIndex = sameThread ? CurrentFrameIndex(thread) : -1;
            sb.AppendLine(header);
            int index = 0;
            int total = 0;
            foreach (StackFrame f in thread.StackFrames)
            {
                total++;
                if (index >= maxFrames)
                {
                    continue;
                }

                bool selected = index == selectedIndex;
                sb.Append(selected ? "> " : "  ")
                  .Append('#').Append(index.ToString(CultureInfo.InvariantCulture).PadRight(3))
                  .AppendLine(DescribeFrame(f));
                index++;
            }

            if (total > index)
            {
                sb.AppendLine("  ... " + (total - index) + " more frames");
            }
        }

        /// <summary>
        /// Index of the selected frame in <paramref name="thread"/>'s stack. StackFrame2.Depth is not
        /// reliable after Break All, so frames are matched by function + file + line, with Depth only
        /// as a tie-breaker (recursion).
        /// </summary>
        private int CurrentFrameIndex(EnvDTE.Thread thread)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var current = SafeGet(() => Dbg.CurrentStackFrame) as StackFrame2;
            if (current == null)
            {
                return -1;
            }

            string fn = SafeGet(() => current.FunctionName);
            string file = SafeGet(() => current.FileName);
            uint line = SafeGet(() => current.LineNumber);
            uint depth = SafeGet(() => current.Depth);
            var matches = new List<int>();
            int i = 0;
            int depthMatch = -1;
            foreach (StackFrame f in thread.StackFrames)
            {
                var f2 = f as StackFrame2;
                if (f2 != null && SafeGet(() => f2.FunctionName) == fn && SafeGet(() => f2.FileName) == file && SafeGet(() => f2.LineNumber) == line)
                {
                    matches.Add(i);
                    if (SafeGet(() => f2.Depth) == depth)
                    {
                        depthMatch = i;
                    }
                }

                i++;
                if (i > 2000)
                {
                    break;
                }
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            return depthMatch >= 0 ? depthMatch : matches.Count > 0 ? matches[0] : -1;
        }

        internal async Task<ToolResult> SelectFrameAsync(int index)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "select_frame");
            EnvDTE.Thread thread = Dbg.CurrentThread;
            int count = thread.StackFrames.Count;
            if (index < 0 || index >= count)
            {
                return ToolResult.Error("Frame index out of range 0.." + (count - 1) + ".");
            }

            Dbg.CurrentStackFrame = thread.StackFrames.Item(index + 1);
            UpdateStateSummary();
            RefreshWatchSnapshot();
            RaiseStateChanged();

            var sb = new StringBuilder();
            StackFrame frame = Dbg.CurrentStackFrame;
            sb.AppendLine("Selected frame #" + index + ": " + DescribeFrame(frame));
            var f2 = frame as StackFrame2;
            string file = SafeGet(() => f2?.FileName) ?? "";
            int line = (int)(SafeGet(() => f2?.LineNumber) ?? 0);
            if (file.Length > 0 && line > 0)
            {
                AppendSource(sb, file, line, McpSettings.Current.SourceContextLines);
            }

            AppendLocals(sb, frame, McpSettings.Current.DefaultExpandDepth, null);
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        // ------------------------------------------------------------------ threads

        internal async Task<ToolResult> GetThreadsAsync()
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "get_threads");
            var sb = new StringBuilder();
            int currentId = SafeGet(() => Dbg.CurrentThread.ID);
            sb.AppendLine("Threads ('>' = current; select_thread(thread_id) to switch, thread_freeze(thread_id) to freeze, get_parallel_stacks for all stacks):");
            foreach (EnvDTE.Thread t in Dbg.CurrentProgram.Threads)
            {
                StackFrame top = null;
                try
                {
                    foreach (StackFrame f in t.StackFrames)
                    {
                        top = f;
                        break;
                    }
                }
                catch
                {
                }

                sb.Append(t.ID == currentId ? "> " : "  ")
                  .Append(t.ID.ToString(CultureInfo.InvariantCulture).PadRight(7))
                  .Append((SafeGet(() => t.Name) ?? "").PadRight(24))
                  .Append(SafeGet(() => t.IsFrozen) ? " [frozen] " : " ")
                  .AppendLine(top != null ? DescribeFrame(top) : SafeGet(() => t.Location) ?? "");
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> SelectThreadAsync(int threadId)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "select_thread");
            Dbg.CurrentThread = FindThread(threadId);
            UpdateStateSummary();
            RefreshWatchSnapshot();
            RaiseStateChanged();
            return ToolResult.Ok("Switched to thread " + threadId + ".\n" + BuildStateReport(full: true));
        }

        private EnvDTE.Thread FindThread(int threadId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (EnvDTE.Thread t in Dbg.CurrentProgram.Threads)
            {
                if (t.ID == threadId)
                {
                    return t;
                }
            }

            throw new ToolException("No thread with id " + threadId + ". Use get_threads.");
        }

        // ------------------------------------------------------------------ locals / evaluate

        internal async Task<ToolResult> GetLocalsAsync(int? depth, string filter)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "get_locals");
            var sb = new StringBuilder();
            StackFrame frame = Dbg.CurrentStackFrame;
            sb.AppendLine("Frame: " + DescribeFrame(frame));
            AppendLocals(sb, frame, depth ?? McpSettings.Current.DefaultExpandDepth, filter);
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private void AppendLocals(StringBuilder sb, StackFrame frame, int depth, string filter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame == null)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var localsSb = new StringBuilder();
            int localsCount = 0;
            try
            {
                foreach (Expression e in frame.Locals)
                {
                    string name = SafeGet(() => e.Name) ?? "";
                    seen.Add(name);
                    if (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    AppendExpression(localsSb, e, depth, "  ", null);
                    localsCount++;
                }
            }
            catch (Exception ex)
            {
                localsSb.AppendLine("  (locals unavailable: " + ex.Message + ")");
            }

            var argsSb = new StringBuilder();
            try
            {
                foreach (Expression e in frame.Arguments)
                {
                    string name = SafeGet(() => e.Name) ?? "";
                    if (seen.Contains(name) || (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        continue;
                    }

                    AppendExpression(argsSb, e, depth, "  ", null);
                }
            }
            catch
            {
            }

            sb.AppendLine("Locals" + (filter != null ? " matching '" + filter + "'" : "") + ":");
            sb.Append(localsCount == 0 && localsSb.Length == 0 ? "  (none)\n" : localsSb.ToString());
            if (argsSb.Length > 0)
            {
                sb.AppendLine("Arguments:");
                sb.Append(argsSb);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex SizeInSummary =
            new System.Text.RegularExpressions.Regex(@"\bsize\s*=\s*(\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex ArrayType =
            new System.Text.RegularExpressions.Regex(@"\[(\d+)\]\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Why a value must not be expanded, or null. Expanding children of uninitialized memory (a
        /// std::string or std::map whose size field is garbage) makes the evaluator walk that garbage,
        /// which can crash the debugger worker process (msvsmon.exe) and end the session. Visual
        /// Studio itself only expands on demand, so it never hits this.
        /// </summary>
        private static string UnsafeToExpand(string value, string type)
        {
            if (value.IndexOf("Error reading", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("Unable to read memory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("???", StringComparison.Ordinal) >= 0 ||
                value.IndexOf("0xcccccccc", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("0xdddddddd", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "unreadable or uninitialized memory";
            }

            System.Text.RegularExpressions.Match size = SizeInSummary.Match(value);
            if (size.Success && (!long.TryParse(size.Groups[1].Value, out long n) || n > 100000))
            {
                return "size " + size.Groups[1].Value + " is implausible (uninitialized?) or very large";
            }

            System.Text.RegularExpressions.Match array = ArrayType.Match(type);
            if (array.Success && (!long.TryParse(array.Groups[1].Value, out long len) || len > 100000))
            {
                return "array of " + array.Groups[1].Value + " elements";
            }

            return null;
        }

        private void AppendExpression(StringBuilder sb, Expression e, int depth, string indent, string displayName, string parentName = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            McpSettings s = McpSettings.Current;
            string name = displayName ?? SafeGet(() => e.Name) ?? "";
            if (name.Length == 0)
            {
                // The pointee of a pointer has no name of its own.
                name = parentName != null ? "*" + parentName : "?";
            }

            string type = SafeGet(() => e.Type) ?? "";
            string value = SafeGet(() => e.Value) ?? "";
            bool valid = SafeGet(() => e.IsValidValue);
            string rawValue = value;

            if (value.Length > s.MaxValueLength)
            {
                value = value.Substring(0, s.MaxValueLength) + "...(truncated)";
            }

            sb.Append(indent).Append(name);
            if (type.Length > 0)
            {
                sb.Append(" (").Append(type).Append(')');
            }

            sb.Append(" = ").Append(value.Replace("\r", "\\r").Replace("\n", "\\n"));
            if (!valid)
            {
                sb.Append("  [error]");
            }

            if (depth <= 0 || !valid)
            {
                sb.AppendLine();
                return;
            }

            string unsafeReason = UnsafeToExpand(rawValue, type);
            if (unsafeReason != null)
            {
                sb.Append("  [not expanded: ").Append(unsafeReason).AppendLine("]");
                return;
            }

            sb.AppendLine();
            Expressions members = SafeGet(() => e.DataMembers);
            if (members == null)
            {
                return;
            }

            // Deliberately no members.Count: that materializes every child.
            int shown = 0;
            bool more = false;
            try
            {
                foreach (Expression m in members)
                {
                    if (shown >= s.MaxChildren)
                    {
                        more = true;
                        break;
                    }

                    AppendExpression(sb, m, depth - 1, indent + "    ", null, name);
                    shown++;
                }
            }
            catch (Exception ex)
            {
                sb.Append(indent).Append("    (children unavailable: ").Append(ex.Message).AppendLine(")");
            }

            if (more)
            {
                sb.Append(indent).Append("    ... more (only the first ").Append(s.MaxChildren)
                  .AppendLine(" shown; evaluate a specific element, e.g. arr[100], or raise 'Max children per value')");
            }
        }

        internal async Task<ToolResult> EvaluateAsync(IList<string> expressions, int? depth)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "evaluate");
            List<string> list = expressions.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (list.Count == 0)
            {
                return ToolResult.Error("'expression' (or 'expressions': [...]) is required.");
            }

            var sb = new StringBuilder();
            int failed = 0;
            foreach (string expression in list)
            {
                Expression e = Dbg.GetExpression(expression, true, McpSettings.Current.EvaluationTimeoutMs);
                AppendExpression(sb, e, depth ?? McpSettings.Current.DefaultExpandDepth, "", expression);
                if (!SafeGet(() => e.IsValidValue))
                {
                    failed++;
                }
            }

            // One expression: an invalid one is an error. Several: report each, error only if all failed.
            bool error = failed == list.Count;
            return error ? ToolResult.Error(sb.ToString().TrimEnd()) : ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> SetVariableAsync(string expression, string value)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "set_variable");
            if (string.IsNullOrWhiteSpace(expression) || value == null)
            {
                return ToolResult.Error("'expression' and 'value' are required.");
            }

            int timeout = McpSettings.Current.EvaluationTimeoutMs;
            Expression e = Dbg.GetExpression(expression, false, timeout);
            if (!SafeGet(() => e.IsValidValue))
            {
                return ToolResult.Error("Cannot evaluate '" + expression + "': " + SafeGet(() => e.Value));
            }

            string before = SafeGet(() => e.Value);
            try
            {
                e.Value = value;
            }
            catch (Exception ex)
            {
                return ToolResult.Error("Could not assign '" + value + "' to '" + expression + "': " + ex.Message);
            }

            Expression after = Dbg.GetExpression(expression, true, timeout);
            RefreshWatchSnapshot();
            RaiseStateChanged();
            return ToolResult.Ok(expression + " = " + SafeGet(() => after.Value) + "   (was " + before + ")");
        }

        // ------------------------------------------------------------------ watches

        internal async Task<ToolResult> AddWatchesAsync(IEnumerable<string> expressions)
        {
            var added = new List<string>();
            lock (_watchGate)
            {
                foreach (string raw in expressions)
                {
                    string expr = (raw ?? "").Trim();
                    if (expr.Length > 0 && !_watches.Contains(expr))
                    {
                        _watches.Add(expr);
                        added.Add(expr);
                    }
                }
            }

            await _jtf.SwitchToMainThreadAsync();
            RefreshWatchSnapshot();
            RaiseStateChanged();
            string header = added.Count == 0 ? "No new watches (already present)." : "Added " + added.Count + " watch(es).";
            return ToolResult.Ok(header + "\n" + FormatWatches(McpSettings.Current.DefaultExpandDepth));
        }

        internal async Task<ToolResult> RemoveWatchesAsync(string expression, int? index, bool all)
        {
            int removed;
            lock (_watchGate)
            {
                if (all)
                {
                    removed = _watches.Count;
                    _watches.Clear();
                }
                else if (index.HasValue)
                {
                    if (index.Value < 1 || index.Value > _watches.Count)
                    {
                        return ToolResult.Error("No watch #" + index.Value + ".");
                    }

                    _watches.RemoveAt(index.Value - 1);
                    removed = 1;
                }
                else if (!string.IsNullOrEmpty(expression))
                {
                    removed = _watches.RemoveAll(w => w == expression.Trim());
                }
                else
                {
                    return ToolResult.Error("Pass expression, index or all=true.");
                }
            }

            await _jtf.SwitchToMainThreadAsync();
            RefreshWatchSnapshot();
            RaiseStateChanged();
            return ToolResult.Ok("Removed " + removed + " watch(es).\n" + FormatWatches(0));
        }

        internal async Task<ToolResult> ListWatchesAsync(int? depth)
        {
            await _jtf.SwitchToMainThreadAsync();
            return ToolResult.Ok(FormatWatches(depth ?? McpSettings.Current.DefaultExpandDepth));
        }

        private string FormatWatches(int depth)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var sb = new StringBuilder();
            AppendWatches(sb, depth);
            return sb.ToString().TrimEnd();
        }

        private void AppendWatches(StringBuilder sb, int depth)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string[] watches = Watches;
            if (watches.Length == 0)
            {
                sb.AppendLine("Watch: (empty; add with watch_add)");
                return;
            }

            bool inBreak = Dbg.CurrentMode == dbgDebugMode.dbgBreakMode;
            sb.AppendLine("Watch:" + (inBreak ? "" : " (values available in break mode only)"));
            for (int i = 0; i < watches.Length; i++)
            {
                if (!inBreak)
                {
                    sb.Append("  #").Append(i + 1).Append(' ').AppendLine(watches[i]);
                    continue;
                }

                Expression e = SafeGet(() => Dbg.GetExpression(watches[i], true, McpSettings.Current.EvaluationTimeoutMs));
                if (e == null)
                {
                    sb.Append("  #").Append(i + 1).Append(' ').Append(watches[i]).AppendLine(" = (evaluation failed)");
                    continue;
                }

                var one = new StringBuilder();
                AppendExpression(one, e, depth, "", watches[i]);
                sb.Append("  #").Append(i + 1).Append(' ').Append(one.ToString().Replace("\n    ", "\n      "));
            }
        }

        /// <summary>Values shown in the MCP Debugger window.</summary>
        private void RefreshWatchSnapshot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string[] watches = Watches;
            var values = new string[watches.Length];
            bool inBreak = SafeGet(() => Dbg.CurrentMode) == dbgDebugMode.dbgBreakMode;
            for (int i = 0; i < watches.Length; i++)
            {
                if (!inBreak)
                {
                    values[i] = watches[i];
                    continue;
                }

                Expression e = SafeGet(() => Dbg.GetExpression(watches[i], true, 1000));
                string v = e == null ? "?" : SafeGet(() => e.Value) ?? "?";
                if (v.Length > 200)
                {
                    v = v.Substring(0, 200) + "...";
                }

                values[i] = watches[i] + " = " + v;
            }

            _lastWatchValues = values;
        }
    }
}

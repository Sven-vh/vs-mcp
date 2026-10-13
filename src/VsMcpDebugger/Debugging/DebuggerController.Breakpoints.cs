using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        internal async Task<ToolResult> AddBreakpointAsync(
            string file, int? line, string function, string condition, string conditionType,
            int? hitCount, string hitCountType, string logMessage, bool? continueExecution, bool enabled)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (string.IsNullOrEmpty(function) && (string.IsNullOrEmpty(file) || !line.HasValue))
            {
                return ToolResult.Error("Pass either file + line, or function.");
            }

            string path = string.IsNullOrEmpty(function) ? ResolveSourcePath(file) : null;

            var condType = string.Equals(conditionType, "when_changed", StringComparison.OrdinalIgnoreCase)
                ? dbgBreakpointConditionType.dbgBreakpointConditionTypeWhenChanged
                : dbgBreakpointConditionType.dbgBreakpointConditionTypeWhenTrue;

            dbgHitCountType hcType = dbgHitCountType.dbgHitCountTypeNone;
            if (hitCount.HasValue && hitCount.Value > 0)
            {
                switch ((hitCountType ?? "equal").ToLowerInvariant())
                {
                    case "greater_or_equal": hcType = dbgHitCountType.dbgHitCountTypeGreaterOrEqual; break;
                    case "multiple": hcType = dbgHitCountType.dbgHitCountTypeMultiple; break;
                    default: hcType = dbgHitCountType.dbgHitCountTypeEqual; break;
                }
            }

            if (path != null)
            {
                Breakpoint existing = FindBreakpoints(path, line.Value).FirstOrDefault();
                if (existing != null)
                {
                    existing.Delete();
                }
            }

            Breakpoints created = Dbg.Breakpoints.Add(
                Function: function ?? "",
                File: path ?? "",
                Line: line ?? 1,
                Column: 1,
                Condition: condition ?? "",
                ConditionType: condType,
                Language: "",
                Data: "",
                DataCount: 1,
                Address: "",
                HitCount: hitCount ?? 0,
                HitCountType: hcType);

            var sb = new StringBuilder();
            foreach (Breakpoint bp in created)
            {
                if (!string.IsNullOrEmpty(logMessage) && bp is Breakpoint2 bp2)
                {
                    bp2.Message = logMessage;
                    bp2.BreakWhenHit = !(continueExecution ?? true);
                }

                if (!enabled)
                {
                    bp.Enabled = false;
                }
            }

            if (Dbg.CurrentMode != dbgDebugMode.dbgDesignMode)
            {
                // Binding to code happens asynchronously; give it a moment so the report is accurate.
                for (int i = 0; i < 10; i++)
                {
                    bool bound = true;
                    foreach (Breakpoint bp in created)
                    {
                        bound &= (SafeGet(() => bp.Children?.Count) ?? 0) > 0;
                    }

                    if (bound)
                    {
                        break;
                    }

                    await System.Threading.Tasks.Task.Delay(100);
                    await _jtf.SwitchToMainThreadAsync();
                }
            }

            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                bool mine = path != null
                    ? SamePath(SafeGet(() => bp.File), path) && SafeGet(() => bp.FileLine) == line.Value
                    : string.Equals(SafeGet(() => bp.FunctionName), function, StringComparison.Ordinal);
                if (mine)
                {
                    sb.AppendLine("Added " + DescribeBreakpoint(bp));
                }
            }

            if (sb.Length == 0)
            {
                sb.AppendLine("Breakpoint requested, but Visual Studio did not report it back. Check bp_list.");
            }

            if (Dbg.CurrentMode == dbgDebugMode.dbgDesignMode)
            {
                sb.Append("(Binds when debugging starts; a line without code moves to the next line that has code.)");
            }

            RaiseStateChanged();
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> ListBreakpointsAsync()
        {
            await _jtf.SwitchToMainThreadAsync();
            var sb = new StringBuilder();
            int index = 0;
            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                index++;
                sb.AppendLine(DescribeBreakpoint(bp));
            }

            return ToolResult.Ok(index == 0 ? "No breakpoints." : sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> RemoveBreakpointsAsync(int? id, string file, int? line, string function, bool all)
        {
            await _jtf.SwitchToMainThreadAsync();
            List<Breakpoint> targets = SelectBreakpoints(id, file, line, function, all);
            var removed = targets.Select(DescribeBreakpoint).ToList();
            foreach (Breakpoint bp in targets)
            {
                bp.Delete();
            }

            RaiseStateChanged();
            return ToolResult.Ok("Removed " + removed.Count + " breakpoint(s):\n  " + string.Join("\n  ", removed) +
                                 (id.HasValue ? "\n(Remaining breakpoints are renumbered; use bp_list.)" : ""));
        }

        internal async Task<ToolResult> SetBreakpointsEnabledAsync(int? id, string file, int? line, string function, bool all, bool enabled)
        {
            await _jtf.SwitchToMainThreadAsync();
            List<Breakpoint> targets = SelectBreakpoints(id, file, line, function, all);
            foreach (Breakpoint bp in targets)
            {
                bp.Enabled = enabled;
            }

            RaiseStateChanged();
            return ToolResult.Ok((enabled ? "Enabled " : "Disabled ") + targets.Count + " breakpoint(s):\n  " +
                                 string.Join("\n  ", targets.Select(DescribeBreakpoint)));
        }

        private List<Breakpoint> SelectBreakpoints(int? id, string file, int? line, string function, bool all)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var list = new List<Breakpoint>();
            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                list.Add(bp);
            }

            if (all)
            {
                return list;
            }

            if (id.HasValue)
            {
                if (id.Value < 1 || id.Value > list.Count)
                {
                    throw new ToolException("No breakpoint #" + id.Value + " (there are " + list.Count + "). Use bp_list.");
                }

                return new List<Breakpoint> { list[id.Value - 1] };
            }

            if (!string.IsNullOrEmpty(function))
            {
                List<Breakpoint> byName = list.Where(b => string.Equals(SafeGet(() => b.FunctionName), function, StringComparison.Ordinal)).ToList();
                if (byName.Count == 0)
                {
                    throw new ToolException("No function breakpoint on '" + function + "'.");
                }

                return byName;
            }

            if (!string.IsNullOrEmpty(file))
            {
                string path = ResolveSourcePath(file);
                List<Breakpoint> byFile = line.HasValue ? FindBreakpoints(path, line.Value).ToList() : list.Where(b => SamePath(SafeGet(() => b.File), path)).ToList();
                if (byFile.Count == 0)
                {
                    throw new ToolException("No breakpoint at " + Path.GetFileName(path) + (line.HasValue ? ":" + line : "") + ". Use bp_list.");
                }

                return byFile;
            }

            throw new ToolException("Identify the breakpoint(s) with id, file (+line), function, or all=true.");
        }

        private IEnumerable<Breakpoint> FindBreakpoints(string path, int line)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<Breakpoint>();
            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                if (SamePath(SafeGet(() => bp.File), path) && SafeGet(() => bp.FileLine) == line)
                {
                    result.Add(bp);
                }
            }

            return result;
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            {
                return false;
            }

            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        internal string DescribeBreakpoint(Breakpoint bp)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // BreakpointLastHit and Children are bound (child) breakpoints; describe the user's
            // breakpoint they belong to.
            if (SafeGet(() => bp.Type) == dbgBreakpointType.dbgBreakpointTypeBound && SafeGet(() => bp.Parent) is Breakpoint parent)
            {
                bp = parent;
            }

            var sb = new StringBuilder();
            int id = 0;
            foreach (Breakpoint candidate in Dbg.Breakpoints)
            {
                id++;
                if (SamePath(SafeGet(() => candidate.File), SafeGet(() => bp.File)) &&
                    SafeGet(() => candidate.FileLine) == SafeGet(() => bp.FileLine) &&
                    SafeGet(() => candidate.FunctionName) == SafeGet(() => bp.FunctionName))
                {
                    sb.Append('#').Append(id).Append(' ');
                    break;
                }

                if (string.IsNullOrEmpty(SafeGet(() => bp.File)) && SafeGet(() => candidate.FunctionName) == SafeGet(() => bp.FunctionName) &&
                    string.IsNullOrEmpty(SafeGet(() => candidate.File)))
                {
                    sb.Append('#').Append(id).Append(' ');
                    break;
                }
            }

            bool enabled = SafeGet(() => bp.Enabled);
            sb.Append(enabled ? "[on]  " : "[off] ");

            string file = SafeGet(() => bp.File) ?? "";
            string fn = SafeGet(() => bp.FunctionName) ?? "";
            if (file.Length > 0)
            {
                sb.Append(file).Append(':').Append(SafeGet(() => bp.FileLine).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append("function ").Append(fn);
            }

            string cond = SafeGet(() => bp.Condition) ?? "";
            if (cond.Length > 0)
            {
                bool changed = SafeGet(() => bp.ConditionType) == dbgBreakpointConditionType.dbgBreakpointConditionTypeWhenChanged;
                sb.Append("  condition: ").Append(cond).Append(changed ? " (when changed)" : " (when true)");
            }

            dbgHitCountType hc = SafeGet(() => bp.HitCountType);
            if (hc != dbgHitCountType.dbgHitCountTypeNone)
            {
                string op = hc == dbgHitCountType.dbgHitCountTypeEqual ? "=" : hc == dbgHitCountType.dbgHitCountTypeGreaterOrEqual ? ">=" : "multiple of";
                sb.Append("  hit count ").Append(op).Append(' ').Append(SafeGet(() => bp.HitCountTarget));
            }

            if (bp is Breakpoint2 bp2)
            {
                string msg = SafeGet(() => bp2.Message) ?? "";
                if (msg.Length > 0)
                {
                    sb.Append("  tracepoint: \"").Append(msg).Append('"').Append(SafeGet(() => bp2.BreakWhenHit) ? " (breaks)" : " (continues)");
                }
            }

            // Hit counts live on the bound (child) breakpoints.
            int hits = SafeGet(() => bp.CurrentHits);
            int childHits = 0;
            try
            {
                foreach (Breakpoint child in bp.Children)
                {
                    childHits += SafeGet(() => child.CurrentHits);
                }
            }
            catch
            {
            }

            sb.Append("  hits: ").Append(Math.Max(hits, childHits));

            if (Dbg.CurrentMode != dbgDebugMode.dbgDesignMode)
            {
                int bound = SafeGet(() => bp.Children?.Count) ?? 0;
                if (bound == 0)
                {
                    sb.Append("  NOT BOUND (yet): no code at this location, or its module is not loaded yet");
                }
                else
                {
                    // A breakpoint on a line without code binds to the next line that has code.
                    foreach (Breakpoint child in bp.Children)
                    {
                        int boundLine = SafeGet(() => child.FileLine);
                        if (file.Length > 0 && boundLine > 0 && boundLine != SafeGet(() => bp.FileLine))
                        {
                            sb.Append("  (bound at line ").Append(boundLine).Append(')');
                        }

                        break;
                    }
                }
            }

            return sb.ToString();
        }
    }
}

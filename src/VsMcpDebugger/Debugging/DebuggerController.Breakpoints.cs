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
            int? hitCount, string hitCountType, string logMessage, bool? continueExecution, bool enabled,
            string group = null, string data = null, int? dataSize = null, string filter = null)
        {
            await _jtf.SwitchToMainThreadAsync();
            bool isData = !string.IsNullOrWhiteSpace(data);
            if (isData && (!string.IsNullOrEmpty(function) || !string.IsNullOrEmpty(file) || line.HasValue))
            {
                return ToolResult.Error("'data' makes a data breakpoint; do not combine it with file/line/function.");
            }

            if (!isData && string.IsNullOrEmpty(function) && (string.IsNullOrEmpty(file) || !line.HasValue))
            {
                return ToolResult.Error("Pass either file + line, function, or data (a data breakpoint).");
            }

            string path = !isData && string.IsNullOrEmpty(function) ? ResolveSourcePath(file) : null;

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

            if (isData)
            {
                return await AddDataBreakpointAsync(data.Trim(), dataSize, condition ?? "", condType, hitCount ?? 0, hcType, group, filter, enabled);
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

                ApplyGroupAndFilter(bp, group, filter);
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

        internal async Task<ToolResult> ListBreakpointsAsync(string group = null)
        {
            await _jtf.SwitchToMainThreadAsync();
            var sb = new StringBuilder();
            int index = 0;
            int shown = 0;
            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                index++;
                if (!string.IsNullOrEmpty(group) && !InGroup(bp, group))
                {
                    continue;
                }

                shown++;
                sb.AppendLine(DescribeBreakpoint(bp));
            }

            if (index == 0)
            {
                return ToolResult.Ok("No breakpoints.");
            }

            if (shown == 0)
            {
                return ToolResult.Ok("No breakpoints in group '" + group + "'." + GroupsHint());
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> RemoveBreakpointsAsync(int? id, string file, int? line, string function, bool all, string group = null)
        {
            await _jtf.SwitchToMainThreadAsync();
            List<Breakpoint> targets = SelectBreakpoints(id, file, line, function, all, group);
            var removed = targets.Select(DescribeBreakpoint).ToList();
            foreach (Breakpoint bp in targets)
            {
                bp.Delete();
            }

            RaiseStateChanged();
            return ToolResult.Ok("Removed " + removed.Count + " breakpoint(s):\n  " + string.Join("\n  ", removed) +
                                 (id.HasValue ? "\n(Remaining breakpoints are renumbered; use bp_list.)" : ""));
        }

        internal async Task<ToolResult> SetBreakpointsEnabledAsync(int? id, string file, int? line, string function, bool all, bool enabled, string group = null)
        {
            await _jtf.SwitchToMainThreadAsync();
            List<Breakpoint> targets = SelectBreakpoints(id, file, line, function, all, group);
            foreach (Breakpoint bp in targets)
            {
                bp.Enabled = enabled;
            }

            RaiseStateChanged();
            return ToolResult.Ok((enabled ? "Enabled " : "Disabled ") + targets.Count + " breakpoint(s):\n  " +
                                 string.Join("\n  ", targets.Select(DescribeBreakpoint)));
        }

        private List<Breakpoint> SelectBreakpoints(int? id, string file, int? line, string function, bool all, string group = null)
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

            if (!string.IsNullOrEmpty(group))
            {
                List<Breakpoint> inGroup = list.Where(b => InGroup(b, group)).ToList();
                if (inGroup.Count == 0)
                {
                    throw new ToolException("No breakpoints in group '" + group + "'." + GroupsHint());
                }

                return inGroup;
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

            throw new ToolException("Identify the breakpoint(s) with id, file (+line), function, group, or all=true.");
        }

        // ------------------------------------------------------------------ groups, filters, data breakpoints

        /// <summary>What the agent asked a data breakpoint to watch, by address (hex digits, no prefix).</summary>
        private readonly Dictionary<string, string> _dataBreakpointLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static bool InGroup(Breakpoint bp, string group) =>
            string.Equals((SafeGet(() => bp.Tag) ?? "").Trim(), group.Trim(), StringComparison.OrdinalIgnoreCase);

        private string GroupsHint()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var groups = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Breakpoint bp in Dbg.Breakpoints)
            {
                string tag = SafeGet(() => bp.Tag) ?? "";
                if (tag.Length > 0)
                {
                    groups.Add(tag);
                }
            }

            return groups.Count == 0 ? " No breakpoint has a group (bp_add group=...)." : " Groups: " + string.Join(", ", groups) + ".";
        }

        /// <summary>Group = Breakpoint.Tag; filter = Breakpoint2.FilterBy (the "Filter" breakpoint setting).</summary>
        private static void ApplyGroupAndFilter(Breakpoint bp, string group, string filter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.IsNullOrWhiteSpace(group))
            {
                bp.Tag = group.Trim();
            }

            if (string.IsNullOrWhiteSpace(filter))
            {
                return;
            }

            const string syntax = " Syntax: ThreadId = 1234, ThreadName = worker, ProcessId = 99, ProcessName = game.exe, MachineName = PC (combine with &, ||, !)." +
                                  " Native alternative: condition=\"$TID == 1234\".";
            if (!(bp is Breakpoint2 bp2))
            {
                throw new ToolException("The breakpoint was added, but it does not support filters." + syntax);
            }

            try
            {
                bp2.FilterBy = filter.Trim();
            }
            catch (Exception ex)
            {
                throw new ToolException("The breakpoint was added, but Visual Studio rejected filter '" + filter + "': " + ex.Message + "." + syntax);
            }
        }

        private string DescribeDataTarget(Breakpoint bp)
        {
            string name = SafeGet(() => bp.Name) ?? "";
            if (name.Length > 0 && _dataBreakpointLabels.TryGetValue(name, out string exact))
            {
                return exact;
            }

            foreach (KeyValuePair<string, string> label in _dataBreakpointLabels)
            {
                if (name.IndexOf(label.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return label.Value;
                }
            }

            return name.Length > 0 ? name : "(address unknown)";
        }

        private async Task<ToolResult> AddDataBreakpointAsync(string data, int? dataSize, string condition, dbgBreakpointConditionType condType,
                                                            int hitCount, dbgHitCountType hcType, string group, string filter, bool enabled)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (Dbg.CurrentMode != dbgDebugMode.dbgBreakMode)
            {
                string now = Dbg.CurrentMode == dbgDebugMode.dbgDesignMode ? "not debugging" : "running";
                return ToolResult.Error("Data breakpoints need break mode (the address is resolved in the paused program; they are removed when debugging ends), but the debugger is " + now +
                                        ". Stop where the variable is in scope (a breakpoint, or debug_break), then call bp_add(data=...) again.");
            }

            string language = SafeGet(() => Dbg.CurrentStackFrame?.Language) ?? "";
            if (language.Length > 0 && language.IndexOf("C++", StringComparison.OrdinalIgnoreCase) < 0 && !language.Equals("C", StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult.Error("Data breakpoints through this tool are for native C/C++ code; the current frame is " + language + ".");
            }

            if (dataSize.HasValue && dataSize.Value != 1 && dataSize.Value != 2 && dataSize.Value != 4 && dataSize.Value != 8)
            {
                return ToolResult.Error("data_size must be 1, 2, 4 or 8 (hardware data breakpoints watch at most 8 aligned bytes).");
            }

            // A number is an address as is; "&x" is an address expression; anything else is watched at its address.
            ulong address;
            string target; // expression whose bytes are watched (for sizeof); null for a raw address
            if (TryParseNumber(data, out address))
            {
                target = null;
            }
            else
            {
                bool addressOf = data.StartsWith("&", StringComparison.Ordinal);
                address = EvaluateAddress(addressOf ? "(void*)(" + data + ")" : "(void*)&(" + data + ")", data);
                target = addressOf ? "*(" + data + ")" : data;
            }

            string sizeNote = "";
            int size;
            if (dataSize.HasValue)
            {
                size = dataSize.Value;
            }
            else if (target != null && EvaluateSizeOf(target) is long typeSize && typeSize > 0)
            {
                size = typeSize >= 8 ? 8 : typeSize >= 4 ? 4 : typeSize >= 2 ? 2 : 1;
                if (typeSize > 8)
                {
                    sizeNote = " (the value is " + typeSize + " bytes; only its first 8 are watched, the hardware limit: watch a member for another part)";
                }
                else if (size != typeSize)
                {
                    sizeNote = " (the value is " + typeSize + " bytes; watching the first " + size + ")";
                }
            }
            else
            {
                size = 4;
                sizeNote = " (size unknown: watching 4 bytes; pass data_size for another size)";
            }

            if (address % (ulong)size != 0)
            {
                sizeNote += ". Note: 0x" + address.ToString("x", CultureInfo.InvariantCulture) + " is not " + size +
                            "-byte aligned; the hardware watches aligned blocks, so Visual Studio may refuse it: try a smaller data_size";
            }

            string hex = address.ToString("X", CultureInfo.InvariantCulture);
            Breakpoints created;
            try
            {
                created = Dbg.Breakpoints.Add(
                    Function: "",
                    File: "",
                    Line: 1,
                    Column: 1,
                    Condition: condition,
                    ConditionType: condType,
                    Language: "",
                    Data: "0x" + hex,
                    DataCount: size,
                    Address: "",
                    HitCount: hitCount,
                    HitCountType: hcType);
            }
            catch (Exception ex)
            {
                return ToolResult.Error("Visual Studio could not set a data breakpoint on " + data + " (0x" + hex.ToLowerInvariant() + ", " + size + " bytes): " + ex.Message +
                                        " At most 4 data breakpoints can be active (hardware limit): remove one first (bp_list, bp_remove).");
            }

            string label = (target == null ? "0x" + hex.ToLowerInvariant() : data + " @ 0x" + hex.ToLowerInvariant()) + ", " + size + " bytes";
            _dataBreakpointLabels[hex] = label;
            RecordDataValue(label);
            foreach (Breakpoint bp in created)
            {
                string name = SafeGet(() => bp.Name) ?? "";
                if (name.Length > 0)
                {
                    _dataBreakpointLabels[name] = label;
                }
            }

            foreach (Breakpoint bp in created)
            {
                ApplyGroupAndFilter(bp, group, filter);
                if (!enabled)
                {
                    bp.Enabled = false;
                }
            }

            await System.Threading.Tasks.Task.Delay(150);
            await _jtf.SwitchToMainThreadAsync();
            var sb = new StringBuilder();
            foreach (Breakpoint bp in created)
            {
                sb.AppendLine("Added " + DescribeBreakpoint(bp));
            }

            if (sb.Length == 0)
            {
                sb.AppendLine("Data breakpoint requested, but Visual Studio did not report it back. Check bp_list.");
            }

            sb.Append("Breaks right after an instruction changes " + (target == null ? "this memory" : data) + sizeNote +
                      ". Data breakpoints are removed or disabled when debugging ends; at most 4 can be active.");
            RaiseStateChanged();
            return ToolResult.Ok(sb.ToString().TrimEnd());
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
            bool isData = SafeGet(() => bp.LocationType) == dbgBreakpointLocationType.dbgBreakpointLocationTypeData;
            foreach (Breakpoint candidate in Dbg.Breakpoints)
            {
                id++;
                bool candidateIsData = SafeGet(() => candidate.LocationType) == dbgBreakpointLocationType.dbgBreakpointLocationTypeData;
                if (isData || candidateIsData)
                {
                    if (isData && candidateIsData && SafeGet(() => candidate.Name) == SafeGet(() => bp.Name))
                    {
                        sb.Append('#').Append(id).Append(' ');
                        break;
                    }

                    continue;
                }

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
            if (isData)
            {
                sb.Append("data ").Append(DescribeDataTarget(bp));
            }
            else if (file.Length > 0)
            {
                sb.Append(file).Append(':').Append(SafeGet(() => bp.FileLine).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append("function ").Append(fn);
            }

            string group = SafeGet(() => bp.Tag) ?? "";
            if (group.Length > 0)
            {
                sb.Append(" [group: ").Append(group).Append(']');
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

                string filterBy = SafeGet(() => bp2.FilterBy) ?? "";
                if (filterBy.Length > 0)
                {
                    sb.Append("  filter: ").Append(filterBy);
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
                if (bound == 0 && isData)
                {
                    sb.Append("  NOT SET (yet): if it never triggers, Visual Studio could not set it (at most 4 hardware data breakpoints; the Breakpoints window shows the reason)");
                }
                else if (bound == 0)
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

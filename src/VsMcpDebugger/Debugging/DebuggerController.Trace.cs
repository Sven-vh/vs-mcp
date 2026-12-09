using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using VsMcpDebugger.Options;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        private const int MaxTraceLines = 120;

        /// <summary>
        /// Steps repeatedly until a condition holds, a line is reached, or something else stops
        /// execution, and returns a compact trace of the path (line per step, plus the trace
        /// expressions whose values changed) instead of one tool call per step.
        /// </summary>
        internal async Task<ToolResult> StepUntilAsync(string kind, string condition, string file, int? line, IList<string> trace, int maxSteps, int timeout)
        {
            kind = string.IsNullOrEmpty(kind) ? "over" : kind.Trim().ToLowerInvariant();
            Action<EnvDTE.Debugger> step;
            switch (kind)
            {
                case "over": step = d => d.StepOver(false); break;
                case "into": step = d => d.StepInto(false); break;
                default: throw new ToolException("'step' must be over or into.");
            }

            maxSteps = Math.Max(1, Math.Min(maxSteps, 5000));
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "step_until");
            condition = string.IsNullOrWhiteSpace(condition) ? null : condition.Trim();
            List<string> traceExprs = (trace ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
            if (condition == null && !line.HasValue && traceExprs.Count == 0)
            {
                return ToolResult.Error("Give 'until' (a condition), 'line', and/or 'trace' expressions. For a fixed number of steps use step_over(count=N).");
            }

            string path = null;
            if (line.HasValue)
            {
                path = string.IsNullOrEmpty(file)
                    ? SafeGet(() => (Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2)?.FileName)
                    : ResolveSourcePath(file);
                if (string.IsNullOrEmpty(path))
                {
                    return ToolResult.Error("The current frame has no source file; pass 'file' with 'line'.");
                }
            }

            if (condition != null)
            {
                Expression probe = SafeGet(() => Dbg.GetExpression(condition, true, McpSettings.Current.EvaluationTimeoutMs));
                if (probe == null || !SafeGet(() => probe.IsValidValue))
                {
                    return ToolResult.Error("The condition '" + condition + "' cannot be evaluated here: " + (SafeGet(() => probe?.Value) ?? "?") +
                                            ". Use an expression valid in the current scope (it is re-evaluated after every step).");
                }
            }

            var log = new List<string>();
            var previous = new Dictionary<string, string>(StringComparer.Ordinal);
            string previousFunction = null;
            AddTraceLine(log, 0, traceExprs, previous, ref previousFunction);

            string stop = null;
            int steps = 0;
            ToolResult interrupted = null;
            while (steps < maxSteps)
            {
                ToolResult r = await ResumeAsync("Step " + kind, step, true, timeout, quiet: true);
                await _jtf.SwitchToMainThreadAsync();
                steps++;
                if (r.IsError)
                {
                    return ToolResult.Error("step_until: step " + steps + " failed: " + r.Text + "\nTrace so far:\n" + string.Join("\n", Trim(log)));
                }

                if (r.Text.Length > 0)
                {
                    // Not a plain stop: dialog, timeout, program never resumed.
                    interrupted = r;
                    stop = "execution did not come back to break mode";
                    break;
                }

                if (Dbg.CurrentMode != dbgDebugMode.dbgBreakMode)
                {
                    stop = "the program ended";
                    break;
                }

                AddTraceLine(log, steps, traceExprs, previous, ref previousFunction);
                dbgEventReason reason = Dbg.LastBreakReason;
                if (reason != dbgEventReason.dbgEventReasonStep)
                {
                    stop = "interrupted by " + ReasonText(reason);
                    break;
                }

                if (line.HasValue)
                {
                    var f2 = Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2;
                    if ((int)(SafeGet(() => f2?.LineNumber) ?? 0) == line.Value && SamePath(SafeGet(() => f2?.FileName), path))
                    {
                        stop = "reached line " + line.Value;
                        break;
                    }
                }

                if (condition != null && IsTrue(condition))
                {
                    stop = "condition '" + condition + "' is true";
                    break;
                }
            }

            if (stop == null)
            {
                stop = "max_steps (" + maxSteps + ") reached without the condition/line";
            }

            var sb = new StringBuilder();
            sb.Append("step_until: ").Append(stop).Append(" after ").Append(steps).AppendLine(" step(s).");
            sb.AppendLine("Trace (#step line [function when it changes] values that changed):");
            foreach (string l in Trim(log))
            {
                sb.AppendLine(l);
            }

            sb.Append(interrupted != null ? interrupted.Text : BuildStateReport(full: true));
            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private static IEnumerable<string> Trim(List<string> log)
        {
            if (log.Count <= MaxTraceLines)
            {
                return log;
            }

            int head = 20;
            int tail = MaxTraceLines - head;
            return log.Take(head)
                      .Concat(new[] { "  ... " + (log.Count - head - tail) + " steps omitted ..." })
                      .Concat(log.Skip(log.Count - tail));
        }

        private void AddTraceLine(List<string> log, int index, List<string> traceExprs, Dictionary<string, string> previous, ref string previousFunction)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var frame = Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2;
            string fn = SafeGet(() => frame?.FunctionName) ?? "?";
            string file = SafeGet(() => frame?.FileName) ?? "";
            uint lineNo = SafeGet(() => frame?.LineNumber) ?? 0;
            var sb = new StringBuilder("  #").Append(index.ToString(CultureInfo.InvariantCulture).PadRight(4));
            sb.Append(file.Length > 0 ? "L" + lineNo.ToString(CultureInfo.InvariantCulture) : "[no source]");
            if (fn != previousFunction)
            {
                sb.Append("  in ").Append(fn);
                previousFunction = fn;
            }

            foreach (string expr in traceExprs)
            {
                Expression e = SafeGet(() => Dbg.GetExpression(expr, true, Math.Min(McpSettings.Current.EvaluationTimeoutMs, 2000)));
                string value = e != null && SafeGet(() => e.IsValidValue) ? SafeGet(() => e.Value) ?? "?" : "<n/a>";
                value = value.Replace("\r", "").Replace("\n", " ");
                if (value.Length > 80)
                {
                    value = value.Substring(0, 80) + "...";
                }

                if (!previous.TryGetValue(expr, out string old) || old != value)
                {
                    sb.Append("  ").Append(expr).Append('=').Append(value);
                    previous[expr] = value;
                }
            }

            log.Add(sb.ToString());
        }

        /// <summary>C/C++/C# truthiness of an evaluated condition.</summary>
        private bool IsTrue(string condition)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression e = SafeGet(() => Dbg.GetExpression(condition, true, Math.Min(McpSettings.Current.EvaluationTimeoutMs, 2000)));
            if (e == null || !SafeGet(() => e.IsValidValue))
            {
                return false;
            }

            string v = (SafeGet(() => e.Value) ?? "").Trim();
            if (v.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (v.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int space = v.IndexOf(' ');
            string number = space > 0 ? v.Substring(0, space) : v;
            if (number.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(number.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex) && hex != 0;
            }

            if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                return d != 0;
            }

            return false;
        }

        /// <summary>"Returned: value" after a step out, from the evaluator's $ReturnValue (C++ and .NET).</summary>
        private string ReturnValueLine()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression e = SafeGet(() => Dbg.GetExpression("$ReturnValue", true, 1000));
            if (e == null || !SafeGet(() => e.IsValidValue))
            {
                return null;
            }

            string value = SafeGet(() => e.Value) ?? "";
            string type = SafeGet(() => e.Type) ?? "";
            return value.Length == 0 ? null : "Returned: " + value + (type.Length > 0 ? " (" + type + ")" : "");
        }
    }
}

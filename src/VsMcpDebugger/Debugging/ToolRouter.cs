using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using VsMcpDebugger.Options;
using VsMcpDebugger.Server;

namespace VsMcpDebugger.Debugging
{
    /// <summary>
    /// Maps bridge commands (= MCP tool names) to <see cref="DebuggerController"/> calls. The tool
    /// schemas themselves live in the bridge (Tools.cs); argument names here must match them.
    /// </summary>
    internal sealed class ToolRouter
    {
        private enum Permission
        {
            None,
            Execution,
            Build,
            Breakpoints,
            ModifyState,
            VsCommands,
        }

        /// <summary>Tools whose 'line' can be given as a code snippet ('text').</summary>
        private static readonly HashSet<string> TextAnchored = new HashSet<string>(StringComparer.Ordinal)
        {
            "bp_add", "run_to_line", "set_next_statement", "step_until",
        };

        /// <summary>Tools that print program values (which may contain paths of their own): no path shortening.</summary>
        private static readonly HashSet<string> ValueTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "evaluate", "get_locals", "set_variable", "watch_add", "watch_list", "watch_remove", "read_memory", "write_memory",
            "evaluate_all_threads", "get_output", "get_registers",
        };

        private readonly DebuggerController _dbg;
        private readonly Func<string> _instanceInfo;
        private readonly Dictionary<string, (Permission perm, Func<JObject, Task<ToolResult>> run)> _routes;

        public ToolRouter(DebuggerController dbg, Func<string> instanceInfo)
        {
            _dbg = dbg;
            _instanceInfo = instanceInfo;
            _routes = new Dictionary<string, (Permission, Func<JObject, Task<ToolResult>>)>(StringComparer.Ordinal)
            {
                ["hello"] = (Permission.None, a => Task.FromResult(ToolResult.Ok(_instanceInfo()))),
                ["vs_status"] = (Permission.None, a => StatusAsync()),

                ["build"] = (Permission.Build, a => _dbg.BuildAsync(Int(a, "timeout_seconds") ?? 600, Bool(a, "rebuild") ?? false)),
                ["get_error_list"] = (Permission.None, a => _dbg.GetErrorListAsync(Int(a, "max") ?? 100, Bool(a, "errors_only") ?? false)),

                ["debug_start"] = (Permission.Execution, a => _dbg.StartAsync(Str(a, "mode"), Bool(a, "build"), Wait(a), Timeout(a), Str(a, "exe"), Str(a, "args"), Str(a, "cwd"), Str(a, "engine"))),
                ["debug_attach"] = (Permission.Execution, a => _dbg.AttachAsync(Int(a, "pid"), Str(a, "process_name"), Bool(a, "wait") ?? false, Timeout(a))),
                ["debug_stop"] = (Permission.Execution, a => _dbg.StopAsync(Bool(a, "detach") ?? false)),
                ["debug_restart"] = (Permission.Execution, a => _dbg.RestartAsync(Wait(a), Timeout(a))),
                ["debug_break"] = (Permission.Execution, a => _dbg.BreakAsync(Timeout(a))),
                ["debug_continue"] = (Permission.Execution, a => _dbg.ContinueAsync(Wait(a), Timeout(a))),
                ["step_over"] = (Permission.Execution, a => _dbg.StepAsync("over", Int(a, "count") ?? 1, Wait(a), Timeout(a))),
                ["step_into"] = (Permission.Execution, a => _dbg.StepAsync("into", Int(a, "count") ?? 1, Wait(a), Timeout(a))),
                ["step_out"] = (Permission.Execution, a => _dbg.StepAsync("out", Int(a, "count") ?? 1, Wait(a), Timeout(a))),
                ["run_to_line"] = (Permission.Execution, a => _dbg.RunToLineAsync(Str(a, "file"), RequiredInt(a, "line"), Wait(a), Timeout(a))),
                ["set_next_statement"] = (Permission.ModifyState, a => _dbg.SetNextStatementAsync(Str(a, "file"), Int(a, "line"), Int(a, "offset"), Bool(a, "allow_unsafe") ?? false)),
                ["step_until"] = (Permission.Execution, a => _dbg.StepUntilAsync(Str(a, "step"), Str(a, "until"), Str(a, "file"), Int(a, "line"),
                    StrList(a, "trace", "trace_expression").ToList(), Int(a, "max_steps") ?? 200, Timeout(a))),
                ["wait_for_break"] =(Permission.None, a => _dbg.WaitForBreakAsync(Timeout(a))),
                ["get_location"] = (Permission.None, a => LocationAsync()),

                ["bp_add"] = (Permission.Breakpoints, a => _dbg.AddBreakpointAsync(
                    Str(a, "file"), Int(a, "line"), Str(a, "function"), Str(a, "condition"), Str(a, "condition_type"),
                    Int(a, "hit_count"), Str(a, "hit_count_type"), Str(a, "log_message"), Bool(a, "continue_execution"), Bool(a, "enabled") ?? true,
                    Str(a, "group"), Str(a, "data"), Int(a, "data_size"), Str(a, "filter"))),
                ["bp_remove"] = (Permission.Breakpoints, a => _dbg.RemoveBreakpointsAsync(Int(a, "id"), Str(a, "file"), Int(a, "line"), Str(a, "function"), Bool(a, "all") ?? false, Str(a, "group"))),
                ["bp_set_enabled"] = (Permission.Breakpoints, a => _dbg.SetBreakpointsEnabledAsync(Int(a, "id"), Str(a, "file"), Int(a, "line"), Str(a, "function"), Bool(a, "all") ?? false, Bool(a, "enabled") ?? true, Str(a, "group"))),
                ["bp_list"] = (Permission.None, a => _dbg.ListBreakpointsAsync(Str(a, "group"))),

                // --- memory/exceptions (feature/bp-memory-tools)
                ["read_memory"] = (Permission.None, a => _dbg.ReadMemoryAsync(Str(a, "address"), Int(a, "size"), Str(a, "format"))),
                ["write_memory"] = (Permission.ModifyState, a => _dbg.WriteMemoryAsync(Str(a, "address"), Str(a, "bytes"))),
                ["exception_settings"] = (Permission.Breakpoints, a => _dbg.ExceptionSettingsAsync(Str(a, "action"), Str(a, "group"), Str(a, "name"), Bool(a, "break_when_thrown"), Int(a, "max"))),
                ["apply_code_changes"] = (Permission.Execution, a => _dbg.ApplyCodeChangesAsync(Int(a, "timeout_seconds") ?? 60)),

                ["get_callstack"] = (Permission.None, a => _dbg.GetCallStackAsync(Int(a, "max_frames") ?? 50, Int(a, "thread_id"))),
                ["select_frame"] = (Permission.None, a => _dbg.SelectFrameAsync(RequiredInt(a, "index"))),
                ["get_threads"] = (Permission.None, a => _dbg.GetThreadsAsync()),
                ["select_thread"] = (Permission.None, a => _dbg.SelectThreadAsync(RequiredInt(a, "thread_id"))),

                // --- threads/processes (feature/threads-tools)
                ["thread_freeze"] = (Permission.Execution, a => _dbg.FreezeThreadAsync(RequiredInt(a, "thread_id"), Bool(a, "frozen") ?? true)),
                ["get_parallel_stacks"] = (Permission.None, a => _dbg.GetParallelStacksAsync(Int(a, "max_frames") ?? 12)),
                ["evaluate_all_threads"] = (Permission.None, a => _dbg.EvaluateAllThreadsAsync(Str(a, "expression"), Str(a, "frame"))),
                ["get_registers"] = (Permission.None, a => _dbg.GetRegistersAsync(OptionalStrList(a, "names"))),
                ["get_modules"] = (Permission.None, a => _dbg.GetModulesAsync(Str(a, "filter"))),
                ["list_processes"] = (Permission.None, a => _dbg.ListProcessesAsync(Str(a, "filter"))),

                ["get_locals"] = (Permission.None, a => _dbg.GetLocalsAsync(Int(a, "depth"), Str(a, "filter"))),
                ["evaluate"] = (Permission.None, a => _dbg.EvaluateAsync(StrList(a, "expressions", "expression").ToList(), Int(a, "depth"))),
                ["set_variable"] = (Permission.ModifyState, a => _dbg.SetVariableAsync(Str(a, "expression"), Str(a, "value"))),

                ["watch_add"] = (Permission.None, a => _dbg.AddWatchesAsync(StrList(a, "expressions", "expression"))),
                ["watch_remove"] = (Permission.None, a => _dbg.RemoveWatchesAsync(Str(a, "expression"), Int(a, "index"), Bool(a, "all") ?? false)),
                ["watch_list"] = (Permission.None, a => _dbg.ListWatchesAsync(Int(a, "depth"))),

                ["get_output"] = (Permission.None, a => _dbg.GetOutputAsync(Str(a, "pane"), Int(a, "tail_lines"), Bool(a, "since_last") ?? false, Bool(a, "filter_noise"), Str(a, "contains"))),
                ["get_events"] = (Permission.None, a => Task.FromResult(ToolResult.Ok(_dbg.Events.Format(Int(a, "since") ?? 0, Int(a, "max") ?? 100)))),
                ["debuggee_dialog"] = (Permission.None, a => _dbg.DialogAsync(Str(a, "target"), Str(a, "action"), Str(a, "button"), Wait(a), Timeout(a))),
                ["debuggee_info"] = (Permission.None, a => _dbg.DebuggeeInfoAsync()),
                ["vs_execute_command"] = (Permission.VsCommands, a => ExecuteCommandAsync(Str(a, "command"), Str(a, "args"))),
            };
        }

        public async Task<ToolResult> DispatchAsync(string cmd, JObject args)
        {
            var sw = Stopwatch.StartNew();
            ToolResult result;
            bool log = McpSettings.Current.LogToolCalls && cmd != "hello" && cmd != "debuggee_info";
            if (!_routes.TryGetValue(cmd, out var route))
            {
                result = ToolResult.Error("Unknown command '" + cmd + "'. The bridge and extension versions may not match.");
            }
            else if (!Allowed(route.perm, out string denied))
            {
                result = ToolResult.Error(denied);
            }
            else
            {
                try
                {
                    _dbg.RequestedReport = DebuggerController.ParseReportMode(Str(args, "report"));
                    string anchor = TextAnchored.Contains(cmd) ? Str(args, "text") : null;
                    if (!string.IsNullOrWhiteSpace(anchor))
                    {
                        args["line"] = await _dbg.ResolveTextLineAsync(Str(args, "file"), Int(args, "line"), anchor);
                    }

                    result = await route.run(args);
                    if (!ValueTools.Contains(cmd) && _dbg.RequestedReport != ReportMode.Full && result.Text.Length > 0)
                    {
                        string shortened = await _dbg.ShortenPathsAsync(result.Text);
                        result = result.IsError ? ToolResult.Error(shortened) : ToolResult.Ok(shortened);
                    }
                }
                catch (ToolException ex)
                {
                    result = ToolResult.Error(ex.Message);
                }
                catch (COMException ex)
                {
                    result = ToolResult.Error("Visual Studio rejected the request: " + ex.Message + " (HRESULT 0x" + ex.ErrorCode.ToString("X8") + ")");
                }
                catch (Exception ex)
                {
                    result = ToolResult.Error(ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    _dbg.RequestedReport = ReportMode.Auto;
                }
            }

            if (log)
            {
                string argText = args.Count == 0 ? "" : " " + args.ToString(Newtonsoft.Json.Formatting.None);
                if (argText.Length > 160)
                {
                    argText = argText.Substring(0, 160) + "...";
                }

                McpActivityLog.Write((result.IsError ? "ERR " : "")
                                  + cmd + argText + "  (" + sw.ElapsedMilliseconds + " ms)"
                                  + (result.IsError ? " - " + FirstLine(result.Text) : ""));
            }

            return result;
        }

        private static string FirstLine(string text)
        {
            int nl = text.IndexOf('\n');
            return nl < 0 ? text : text.Substring(0, nl);
        }

        private static bool Allowed(Permission perm, out string message)
        {
            McpSettings s = McpSettings.Current;
            string setting = null;
            switch (perm)
            {
                case Permission.Execution: if (!s.AllowExecutionControl) setting = "Allow execution control"; break;
                case Permission.Build: if (!s.AllowBuild) setting = "Allow build"; break;
                case Permission.Breakpoints: if (!s.AllowBreakpointEdits) setting = "Allow breakpoint edits"; break;
                case Permission.ModifyState: if (!s.AllowModifyState) setting = "Allow modifying program state"; break;
                case Permission.VsCommands: if (!s.AllowVsCommands) setting = "Allow arbitrary VS commands"; break;
            }

            message = setting == null ? null : "Not permitted: the user has turned off '" + setting + "' in Tools > Options > MCP Debugger.";
            return setting == null;
        }

        private async Task<ToolResult> StatusAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            McpSettings s = McpSettings.Current;
            var sb = new StringBuilder();
            sb.AppendLine(_instanceInfo());
            sb.AppendLine("Solution/folder: " + (_dbg.SolutionPath.Length > 0 ? _dbg.SolutionPath : "(none open)") + (_dbg.IsOpenFolder ? "  [Open Folder mode]" : ""));
            sb.AppendLine(_dbg.BuildStateReport(full: false));
            ToolResult bps = await _dbg.ListBreakpointsAsync();
            sb.AppendLine("Breakpoints:");
            foreach (string line in bps.Text.Split('\n'))
            {
                sb.Append("  ").AppendLine(line.TrimEnd());
            }

            string[] watches = _dbg.Watches;
            sb.AppendLine("Watches: " + (watches.Length == 0 ? "(none)" : string.Join(", ", watches)));
            sb.AppendLine("Events: last_seq=" + _dbg.Events.LastSeq + " (get_events)");
            sb.Append("Permissions: execution=" + OnOff(s.AllowExecutionControl) + " build=" + OnOff(s.AllowBuild) +
                      " breakpoints=" + OnOff(s.AllowBreakpointEdits) + " modify_state=" + OnOff(s.AllowModifyState) +
                      " dialogs=" + OnOff(s.AllowDialogInteraction) + " vs_commands=" + OnOff(s.AllowVsCommands) +
                      "; default wait " + s.DefaultWaitSeconds + "s");
            return ToolResult.Ok(sb.ToString());
        }

        private async Task<ToolResult> LocationAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            return ToolResult.Ok(_dbg.BuildStateReport(full: true));
        }

        private static async Task<ToolResult> ExecuteCommandAsync(string command, string args)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return ToolResult.Error("'command' is required, e.g. \"Debug.Exceptions\" or \"Build.RebuildSolution\".");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = (DTE)Package.GetGlobalService(typeof(DTE));
            dte.ExecuteCommand(command.Trim(), args ?? "");
            return ToolResult.Ok("Executed " + command + (string.IsNullOrEmpty(args) ? "" : " " + args) + ".");
        }

        private static string OnOff(bool b) => b ? "on" : "off";

        // ------------------------------------------------------------------ argument helpers

        private static bool Wait(JObject a) => Bool(a, "wait") ?? true;

        private static int Timeout(JObject a) => Int(a, "timeout_seconds") ?? McpSettings.Current.DefaultWaitSeconds;

        private static string Str(JObject a, string name)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                return null;
            }

            return t.Type == JTokenType.String ? (string)t : t.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static int? Int(JObject a, string name)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                return null;
            }

            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
            {
                return (int)(double)t;
            }

            if (int.TryParse(((string)t ?? "").Trim(), out int v))
            {
                return v;
            }

            throw new ToolException("'" + name + "' must be an integer.");
        }

        private static int RequiredInt(JObject a, string name) =>
            Int(a, name) ?? throw new ToolException("'" + name + "' is required.");

        private static bool? Bool(JObject a, string name)
        {
            JToken t = a[name];
            if (t == null || t.Type == JTokenType.Null)
            {
                return null;
            }

            if (t.Type == JTokenType.Boolean)
            {
                return (bool)t;
            }

            string s = ((string)t ?? "").Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes")
            {
                return true;
            }

            if (s == "false" || s == "0" || s == "no")
            {
                return false;
            }

            throw new ToolException("'" + name + "' must be true or false.");
        }

        /// <summary>An optional array of strings; a plain string is split on commas.</summary>
        private static IList<string> OptionalStrList(JObject a, string name)
        {
            JToken t = a[name];
            if (t is JArray arr)
            {
                return arr.Select(x => (string)x).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            }

            if (t != null && t.Type == JTokenType.String)
            {
                return ((string)t).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            }

            return null;
        }

        private static IEnumerable<string> StrList(JObject a, string listName, string singleName)
        {
            var result = new List<string>();
            JToken list = a[listName];
            if (list is JArray arr)
            {
                result.AddRange(arr.Select(x => (string)x));
            }
            else if (list != null && list.Type == JTokenType.String)
            {
                result.Add((string)list);
            }

            string single = Str(a, singleName);
            if (single != null)
            {
                result.Add(single);
            }

            if (result.Count == 0)
            {
                throw new ToolException("Pass 'expressions' (array) or 'expression'.");
            }

            return result;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VsMcpBridge
{
    /// <summary>
    /// Minimal MCP server over stdio (newline-delimited JSON-RPC 2.0): initialize, ping, tools/list,
    /// tools/call. Requests are handled concurrently; responses are serialized onto stdout.
    /// </summary>
    internal sealed class McpServer
    {
        public static readonly string Version = typeof(McpServer).Assembly.GetName().Version.ToString(3);
        private static readonly string[] SupportedProtocols = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };

        private readonly VsConnection _vs;
        private readonly TextWriter _out;
        private readonly object _writeGate = new object();

        public McpServer(VsConnection vs, TextWriter output)
        {
            _vs = vs;
            _out = output;
        }

        public void Run(TextReader input)
        {
            var running = new List<Task>();
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }

                Dictionary<string, object> msg;
                try
                {
                    msg = Json.ParseObject(line);
                }
                catch (Exception ex)
                {
                    Send(Error(null, -32700, "Parse error: " + ex.Message));
                    continue;
                }

                if (msg == null)
                {
                    continue;
                }

                string method = msg.GetString("method");
                bool isRequest = msg.ContainsKey("id") && method != null;
                if (!isRequest)
                {
                    continue; // notifications (initialized, cancelled) and stray responses
                }

                running.Add(Task.Run(() => HandleAsync(msg, method)));
                running.RemoveAll(t => t.IsCompleted);
            }

            Task.WaitAll(running.ToArray(), TimeSpan.FromSeconds(5));
        }

        private async Task HandleAsync(Dictionary<string, object> msg, string method)
        {
            object id = msg.Get("id");
            var p = msg.Get("params") as Dictionary<string, object> ?? new Dictionary<string, object>();
            try
            {
                switch (method)
                {
                    case "initialize":
                        Send(Result(id, Initialize(p)));
                        break;
                    case "ping":
                        Send(Result(id, new Dictionary<string, object>()));
                        break;
                    case "tools/list":
                        Send(Result(id, new Dictionary<string, object> { ["tools"] = Tools.All() }));
                        break;
                    case "tools/call":
                        Send(Result(id, await CallToolAsync(p)));
                        break;
                    case "resources/list":
                        Send(Result(id, new Dictionary<string, object> { ["resources"] = new object[0] }));
                        break;
                    case "prompts/list":
                        Send(Result(id, new Dictionary<string, object> { ["prompts"] = new object[0] }));
                        break;
                    default:
                        Send(Error(id, -32601, "Method not found: " + method));
                        break;
                }
            }
            catch (Exception ex)
            {
                Send(Error(id, -32603, ex.Message));
            }
        }

        private static Dictionary<string, object> Initialize(Dictionary<string, object> p)
        {
            string requested = p.GetString("protocolVersion");
            string version = SupportedProtocols.Contains(requested) ? requested : SupportedProtocols[1];
            return new Dictionary<string, object>
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new Dictionary<string, object> { ["tools"] = new Dictionary<string, object> { ["listChanged"] = false } },
                ["serverInfo"] = new Dictionary<string, object> { ["name"] = "vs-debugger", ["title"] = "Visual Studio Debugger", ["version"] = Version },
                ["instructions"] = Tools.Instructions,
            };
        }

        private async Task<Dictionary<string, object>> CallToolAsync(Dictionary<string, object> p)
        {
            string name = p.GetString("name") ?? "";
            var args = p.Get("arguments") as Dictionary<string, object> ?? new Dictionary<string, object>();
            try
            {
                switch (name)
                {
                    case "vs_list_instances":
                        return Text(ListInstances(), false);
                    case "vs_select_instance":
                        return Text(_vs.Select(args.GetInt("pid") ?? throw new BridgeException("'pid' is required.")), false);
                    case "get_console_output":
                        return await ConsoleOutputAsync(args);
                    case "batch":
                        return await BatchAsync(args);
                }

                if (!Tools.All().Any(t => (string)t["name"] == name))
                {
                    return Text("Unknown tool: " + name, true);
                }

                (string text, bool isError, string note) = await _vs.CallAsync(name, args, TimeoutFor(name, args));
                return Text(note == null ? text : note + "\n" + text, isError);
            }
            catch (BridgeException ex)
            {
                return Text(ex.Message, true);
            }
            catch (Exception ex)
            {
                return Text(ex.GetType().Name + ": " + ex.Message, true);
            }
        }

        /// <summary>
        /// Several tool calls in one round trip. Execution steps before the last report briefly; the
        /// batch stops at an error or when execution needs attention, then appends the full state.
        /// </summary>
        private async Task<Dictionary<string, object>> BatchAsync(Dictionary<string, object> args)
        {
            object[] calls = args.Get("calls") as object[];
            if (calls == null || calls.Length == 0)
            {
                return Text("'calls' is required, e.g. [{\"tool\": \"bp_add\", \"args\": {\"file\": \"main.cpp\", \"line\": 48}}, {\"tool\": \"debug_start\"}].", true);
            }

            bool stopOnError = !(args.Get("stop_on_error") is bool b) || b;
            var sb = new StringBuilder();
            string stopReason = null;
            bool lastWasBrief = false;
            bool failed = false;
            int done = 0;
            for (int i = 0; i < calls.Length; i++)
            {
                var call = calls[i] as Dictionary<string, object>;
                string tool = call?.GetString("tool") ?? call?.GetString("name");
                if (string.IsNullOrEmpty(tool))
                {
                    sb.AppendLine("[" + (i + 1) + "] ERROR: each call needs \"tool\" (and optional \"args\").");
                    failed = true;
                    stopReason = "invalid call";
                    break;
                }

                var given = (call.Get("args") ?? call.Get("arguments")) as Dictionary<string, object>;
                var callArgs = given == null ? new Dictionary<string, object>() : new Dictionary<string, object>(given);
                bool last = i == calls.Length - 1;
                bool brief = false;
                if (!last && Tools.HasReport(tool) && !callArgs.ContainsKey("report"))
                {
                    callArgs["report"] = "brief";
                    brief = true;
                }

                Dictionary<string, object> result = tool == "batch"
                    ? Text("batch cannot be nested.", true)
                    : await CallToolAsync(new Dictionary<string, object> { ["name"] = tool, ["arguments"] = callArgs });
                string text = ResultText(result);
                bool isError = result.Get("isError") is bool e && e;
                done++;
                lastWasBrief = brief || callArgs.GetString("report") == "brief";
                sb.Append('[').Append(i + 1).Append("] ").Append(tool).AppendLine(isError ? " -> ERROR" : "");
                sb.AppendLine(text.Trim());

                if (isError && stopOnError)
                {
                    failed = true;
                    stopReason = "step " + (i + 1) + " failed";
                    break;
                }

                string attention = Tools.HasReport(tool) ? NeedsAttention(text) : null;
                if (attention != null && !last)
                {
                    stopReason = attention;
                    break;
                }
            }

            if (done < calls.Length)
            {
                var skipped = new List<string>();
                for (int i = done; i < calls.Length; i++)
                {
                    skipped.Add((calls[i] as Dictionary<string, object>)?.GetString("tool") ?? "?");
                }

                sb.AppendLine("BATCH STOPPED after " + done + " of " + calls.Length + " steps (" + stopReason + "). Not run: " + string.Join(", ", skipped) + ".");
                if (lastWasBrief)
                {
                    Dictionary<string, object> state = await CallToolAsync(new Dictionary<string, object> { ["name"] = "get_location", ["arguments"] = new Dictionary<string, object>() });
                    sb.AppendLine("Current state:").AppendLine(ResultText(state).Trim());
                }
            }

            return Text(sb.ToString().TrimEnd(), failed);
        }

        private static string ResultText(Dictionary<string, object> result)
        {
            var content = result.Get("content") as object[];
            return content != null && content.Length > 0 && content[0] is Dictionary<string, object> c ? c.GetString("text") ?? "" : "";
        }

        /// <summary>Why the rest of a batch should not run blindly after this execution result, or null.</summary>
        private static string NeedsAttention(string text)
        {
            if (text.Contains("BLOCKED:"))
            {
                return "Visual Studio is showing a dialog";
            }

            if (text.Contains("debuggee is showing a dialog"))
            {
                return "the program is showing a dialog";
            }

            if (text.Contains("BREAK (exception thrown)") || text.Contains("BREAK (unhandled exception)"))
            {
                return "an exception stopped the program";
            }

            if (text.Contains("No break within"))
            {
                return "timed out while the program kept running";
            }

            if (text.Contains("STATE: NOT DEBUGGING"))
            {
                return "the program is no longer being debugged";
            }

            return null;
        }

        private static TimeSpan TimeoutFor(string name, Dictionary<string, object> args)
        {
            int seconds = args.GetInt("timeout_seconds") ?? (name == "build" || name == "debug_start" || name == "run_to_line" ? 600 : 30);
            // Building before a start can take a while on top of the wait itself.
            if (name == "debug_start" || name == "run_to_line" || name == "step_over" || name == "step_into" || name == "debug_restart")
            {
                seconds += 600;
            }

            int count = Math.Max(1, args.GetInt("count") ?? (name == "step_until" ? Math.Min(args.GetInt("max_steps") ?? 200, 5000) : 1));
            return TimeSpan.FromSeconds(Math.Min(seconds * (double)count + 60, 24 * 3600));
        }

        private string ListInstances()
        {
            List<VsInstance> all = VsConnection.DiscoverInstances();
            if (all.Count == 0)
            {
                return "No running Visual Studio instance has the MCP Debugger extension loaded.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("Visual Studio instances ('*' = connected):");
            foreach (VsInstance i in all)
            {
                sb.Append(_vs.Connected?.Pid == i.Pid ? "* " : "  ").AppendLine(i.Describe());
            }

            sb.Append("Bridge cwd: " + Environment.CurrentDirectory);
            return sb.ToString();
        }

        private async Task<Dictionary<string, object>> ConsoleOutputAsync(Dictionary<string, object> args)
        {
            (string infoText, bool isError, string note) = await _vs.CallAsync("debuggee_info", new Dictionary<string, object>(), TimeSpan.FromSeconds(30));
            if (isError)
            {
                return Text(infoText, true);
            }

            Dictionary<string, object> info = Json.ParseObject(infoText);
            int pid = info.GetInt("pid") ?? 0;
            string name = info.GetString("name");
            int tail = args.GetInt("tail_lines") ?? 100;
            ConsoleReader.Status status = ConsoleReader.Status.NothingDebugged;
            string text = await Task.Run(() => ConsoleReader.Read(pid, name, tail, out status));
            if (status != ConsoleReader.Status.Ok)
            {
                // No console to read: fall back to the Visual Studio Output window, which always
                // exists while debugging and holds what the program sent to the debugger.
                string who = string.IsNullOrEmpty(name) ? "The program" : name;
                string why;
                switch (status)
                {
                    case ConsoleReader.Status.NoConsole:
                        why = who + " has no console window (a GUI/windowed program, or started without one), so its printf / std::cout output " +
                              "is not captured anywhere. Showing the Visual Studio Output window (Debug pane) instead: OutputDebugString, " +
                              "tracepoints, exceptions, exit code. To see more, log with OutputDebugString or use tracepoints (bp_add log_message).";
                        break;
                    case ConsoleReader.Status.ConsoleClosed:
                        why = who + " has exited and its console window is already closed (Tools > Options > Debugging > General > 'Automatically " +
                              "close the console when debugging stops'), so its printf / std::cout output is gone. Next time read it while the " +
                              "program is paused (e.g. a breakpoint on the last line of main). Showing the Visual Studio Output window (Debug pane) instead:";
                        break;
                    default:
                        why = "Nothing has been debugged in this Visual Studio session yet. Showing the Visual Studio Output window (Debug pane):";
                        break;
                }

                (string pane, bool paneError, _) = await _vs.CallAsync(
                    "get_output",
                    new Dictionary<string, object> { ["pane"] = "Debug", ["tail_lines"] = tail },
                    TimeSpan.FromSeconds(30));
                text = why + "\n" + pane;
                return Text(note == null ? text : note + "\n" + text, paneError && status == ConsoleReader.Status.NothingDebugged);
            }

            return Text(note == null ? text : note + "\n" + text, false);
        }

        // ------------------------------------------------------------------ JSON-RPC plumbing

        private static Dictionary<string, object> Text(string text, bool isError) => new Dictionary<string, object>
        {
            ["content"] = new object[] { new Dictionary<string, object> { ["type"] = "text", ["text"] = text } },
            ["isError"] = isError,
        };

        private static Dictionary<string, object> Result(object id, object result) => new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };

        private static Dictionary<string, object> Error(object id, int code, string message) => new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new Dictionary<string, object> { ["code"] = code, ["message"] = message },
        };

        private void Send(Dictionary<string, object> message)
        {
            string json = Json.Serialize(message);
            lock (_writeGate)
            {
                _out.Write(json);
                _out.Write('\n');
                _out.Flush();
            }
        }
    }
}

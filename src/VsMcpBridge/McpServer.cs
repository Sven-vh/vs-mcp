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

        private static TimeSpan TimeoutFor(string name, Dictionary<string, object> args)
        {
            int seconds = args.GetInt("timeout_seconds") ?? (name == "build" || name == "debug_start" || name == "run_to_line" ? 600 : 30);
            // Building before a start can take a while on top of the wait itself.
            if (name == "debug_start" || name == "run_to_line" || name == "step_over" || name == "step_into" || name == "debug_restart")
            {
                seconds += 600;
            }

            int count = Math.Max(1, args.GetInt("count") ?? 1);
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
            string text = await Task.Run(() => ConsoleReader.Read(pid, name, tail, out _));
            bool ok = !text.StartsWith("No debuggee", StringComparison.Ordinal) && !text.StartsWith("Could not", StringComparison.Ordinal);
            return Text(note == null ? text : note + "\n" + text, !ok);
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

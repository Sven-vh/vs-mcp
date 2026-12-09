using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VsMcpBridge
{
    internal sealed class VsInstance
    {
        public int Pid;
        public string Pipe = "";
        public bool Enabled;
        public string Solution = "";
        public string SolutionDir = "";
        public string Label = "";
        public string VsVersion = "";
        public string RootSuffix = "";
        public DateTime StartedUtc;

        public string Describe() =>
            "pid " + Pid + "  " + (Solution.Length > 0 ? Solution : "(no solution/folder open)") +
            (Label.Length > 0 ? "  label '" + Label + "'" : "") +
            (RootSuffix.Length > 0 ? "  [hive " + RootSuffix + "]" : "") +
            (Enabled ? "" : "  [MCP DISABLED in this instance]") +
            "  " + VsVersion;
    }

    /// <summary>
    /// Finds Visual Studio instances through the extension's discovery files and talks to the chosen
    /// one over its named pipe (newline-delimited JSON, multiplexed by id).
    /// </summary>
    internal sealed class VsConnection
    {
        private static readonly string InstancesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VsMcpDebugger", "instances");

        private readonly object _gate = new object();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<Dictionary<string, object>>> _pending =
            new ConcurrentDictionary<long, TaskCompletionSource<Dictionary<string, object>>>();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        private NamedPipeClientStream _pipe;
        private StreamWriter _writer;
        private VsInstance _connected;
        private int? _selectedPid;
        private long _nextId;

        public VsConnection(int? pinnedPid)
        {
            _selectedPid = pinnedPid;
        }

        public VsInstance Connected => _connected;

        public static List<VsInstance> DiscoverInstances()
        {
            var result = new List<VsInstance>();
            if (!Directory.Exists(InstancesDir))
            {
                return result;
            }

            foreach (string file in Directory.GetFiles(InstancesDir, "*.json"))
            {
                try
                {
                    Dictionary<string, object> o = Json.ParseObject(File.ReadAllText(file));
                    var inst = new VsInstance
                    {
                        Pid = o.GetInt("pid") ?? 0,
                        Pipe = o.GetString("pipe") ?? "",
                        Enabled = o.Get("enabled") is bool b && b,
                        Solution = o.GetString("solution") ?? "",
                        SolutionDir = o.GetString("solutionDir") ?? "",
                        Label = o.GetString("label") ?? "",
                        VsVersion = o.GetString("vsVersion") ?? "",
                        RootSuffix = o.GetString("rootSuffix") ?? "",
                    };
                    DateTime.TryParse(o.GetString("startedUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out inst.StartedUtc);

                    if (!IsAlive(inst.Pid))
                    {
                        TryDelete(file);
                        continue;
                    }

                    result.Add(inst);
                }
                catch
                {
                    // Partially written file; skip this round.
                }
            }

            return result.OrderByDescending(i => i.StartedUtc).ToList();
        }

        private static bool IsAlive(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return !p.HasExited && p.ProcessName.Equals("devenv", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); } catch { }
        }

        public string Select(int pid)
        {
            VsInstance inst = DiscoverInstances().FirstOrDefault(i => i.Pid == pid);
            if (inst == null)
            {
                throw new BridgeException("No Visual Studio instance with pid " + pid + " runs the MCP Debugger extension. Use vs_list_instances.");
            }

            lock (_gate)
            {
                _selectedPid = pid;
                Disconnect();
            }

            EnsureConnected();
            return "Connected to Visual Studio " + inst.Describe();
        }

        /// <summary>Instance choice: explicit selection, else the one whose folder contains the cwd, else the newest.</summary>
        private VsInstance Choose(out string note)
        {
            note = null;
            List<VsInstance> all = DiscoverInstances();
            if (all.Count == 0)
            {
                throw new BridgeException(
                    "No Visual Studio instance with the MCP Debugger extension is running. Ask the user to start Visual Studio (2022 or 2026) " +
                    "(the extension loads automatically; check Extensions > Manage Extensions if it does not).");
            }

            if (_selectedPid.HasValue)
            {
                VsInstance chosen = all.FirstOrDefault(i => i.Pid == _selectedPid.Value);
                if (chosen != null)
                {
                    return chosen;
                }

                note = "Previously selected Visual Studio (pid " + _selectedPid + ") is gone; picked another instance.";
                _selectedPid = null;
            }

            List<VsInstance> enabled = all.Where(i => i.Enabled).ToList();
            if (enabled.Count == 0)
            {
                throw new BridgeException(
                    "Visual Studio is running but the MCP Debugger is disabled there (" + string.Join("; ", all.Select(i => "pid " + i.Pid)) +
                    "). Ask the user to enable it: Tools > MCP Debugger: Enabled, or Tools > Options > MCP Debugger.");
            }

            string cwd = Environment.CurrentDirectory.TrimEnd('\\') + "\\";
            VsInstance byFolder = enabled.FirstOrDefault(i => i.SolutionDir.Length > 0 &&
                (cwd.StartsWith(i.SolutionDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
                 (i.SolutionDir.TrimEnd('\\') + "\\").StartsWith(cwd, StringComparison.OrdinalIgnoreCase)));
            VsInstance pick = byFolder ?? enabled[0];
            if (enabled.Count > 1)
            {
                note = (note == null ? "" : note + " ") +
                       "Several Visual Studio instances are running; connected to pid " + pick.Pid + " (" +
                       (pick.Solution.Length > 0 ? Path.GetFileName(pick.Solution.TrimEnd('\\')) : "no solution") +
                       "). Use vs_list_instances / vs_select_instance to switch.";
            }

            return pick;
        }

        private string EnsureConnected()
        {
            lock (_gate)
            {
                if (_pipe != null && _pipe.IsConnected && _connected != null && IsAlive(_connected.Pid))
                {
                    return null;
                }

                Disconnect();
                VsInstance inst = Choose(out string note);
                if (!inst.Enabled)
                {
                    throw new BridgeException("The MCP Debugger is disabled in Visual Studio pid " + inst.Pid +
                                              ". Ask the user to enable it (Tools > MCP Debugger: Enabled).");
                }

                var pipe = new NamedPipeClientStream(".", inst.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    pipe.Connect(3000);
                }
                catch (Exception ex)
                {
                    pipe.Dispose();
                    throw new BridgeException("Could not connect to Visual Studio pid " + inst.Pid + " (" + ex.Message +
                                              "). It may still be starting up, or the MCP Debugger was just disabled.");
                }

                _pipe = pipe;
                var encoding = new UTF8Encoding(false);
                _writer = new StreamWriter(pipe, encoding, 64 * 1024, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
                var reader = new StreamReader(pipe, encoding, false, 64 * 1024, leaveOpen: true);
                _connected = inst;
                if (_selectedPid == null)
                {
                    _selectedPid = inst.Pid;
                }

                Task.Run(() => ReadLoopAsync(pipe, reader));
                return note;
            }
        }

        private async Task ReadLoopAsync(NamedPipeClientStream pipe, StreamReader reader)
        {
            try
            {
                while (true)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    Dictionary<string, object> msg;
                    try
                    {
                        msg = Json.ParseObject(line);
                    }
                    catch
                    {
                        continue;
                    }

                    object idObj = msg.Get("id");
                    long id = idObj is int i ? i : idObj is long l ? l : idObj is decimal d ? (long)d : -1;
                    if (_pending.TryRemove(id, out var tcs))
                    {
                        tcs.TrySetResult(msg);
                    }
                }
            }
            catch
            {
            }

            lock (_gate)
            {
                if (ReferenceEquals(_pipe, pipe))
                {
                    Disconnect();
                }
            }

            foreach (var kv in _pending.ToArray())
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                {
                    tcs.TrySetException(new BridgeException("Lost the connection to Visual Studio (closed, disabled, or crashed)."));
                }
            }
        }

        private void Disconnect()
        {
            try { _writer?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _writer = null;
            _pipe = null;
            _connected = null;
        }

        /// <summary>Sends a command to the extension. Returns (text, isError, connectNote).</summary>
        public async Task<(string text, bool isError, string note)> CallAsync(string cmd, Dictionary<string, object> args, TimeSpan timeout)
        {
            string note = null;
            for (int attempt = 0; ; attempt++)
            {
                note = EnsureConnected() ?? note;
                long id = Interlocked.Increment(ref _nextId);
                var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending[id] = tcs;
                string line = Json.Serialize(new Dictionary<string, object> { ["id"] = id, ["cmd"] = cmd, ["args"] = args ?? new Dictionary<string, object>() });

                StreamWriter writer = _writer;
                try
                {
                    await _writeLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await writer.WriteLineAsync(line).ConfigureAwait(false);
                    }
                    finally
                    {
                        _writeLock.Release();
                    }
                }
                catch (Exception) when (attempt == 0)
                {
                    // Stale pipe (VS restarted, server toggled): reconnect once.
                    _pending.TryRemove(id, out _);
                    lock (_gate)
                    {
                        Disconnect();
                    }

                    continue;
                }

                Task finished = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
                if (finished != tcs.Task)
                {
                    _pending.TryRemove(id, out _);
                    throw new BridgeException("Visual Studio did not answer '" + cmd + "' within " + (int)timeout.TotalSeconds +
                                              "s. It may be blocked by a modal dialog; check Visual Studio (or ask the user to).");
                }

                Dictionary<string, object> response = await tcs.Task.ConfigureAwait(false);
                return (response.GetString("text") ?? "", response.Get("isError") is bool e && e, note);
            }
        }
    }

    internal sealed class BridgeException : Exception
    {
        public BridgeException(string message) : base(message)
        {
        }
    }
}

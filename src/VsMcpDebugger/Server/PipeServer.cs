using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VsMcpDebugger.Debugging;

namespace VsMcpDebugger.Server
{
    /// <summary>
    /// Named-pipe endpoint the stdio bridge (VsMcpBridge.exe) connects to.
    /// </summary>
    /// <remarks>
    /// Protocol: UTF-8, one JSON object per line, multiplexed by id.
    ///   request  {"id": 1, "cmd": "step_over", "args": {...}}
    ///   response {"id": 1, "text": "...", "isError": false}
    /// The pipe ACL grants access to the current Windows user only.
    /// <para>
    /// Discovery: every running instance writes %LOCALAPPDATA%\VsMcpDebugger\instances\&lt;pid&gt;.json
    /// (also while disabled, with "enabled": false, so the bridge can explain why it cannot connect).
    /// </para>
    /// </remarks>
    internal sealed class PipeServer : IDisposable
    {
        public static readonly string DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VsMcpDebugger");

        public static readonly string InstancesDirectory = Path.Combine(DataDirectory, "instances");

        private readonly Func<string, JObject, Task<ToolResult>> _dispatch;
        private readonly object _gate = new object();
        private readonly List<NamedPipeServerStream> _streams = new List<NamedPipeServerStream>();
        private CancellationTokenSource _cts;
        private int _clientCount;

        public PipeServer(Func<string, JObject, Task<ToolResult>> dispatch)
        {
            _dispatch = dispatch;
            PipeName = "VsMcpDebugger-" + Process.GetCurrentProcess().Id.ToString();
        }

        public string PipeName { get; }

        public bool IsRunning => _cts != null;

        public int ClientCount => _clientCount;

        public event EventHandler StateChanged;

        public void Start()
        {
            lock (_gate)
            {
                if (_cts != null)
                {
                    return;
                }

                _cts = new CancellationTokenSource();
                CancellationToken token = _cts.Token;
                Task.Run(() => AcceptLoopAsync(token));
            }

            McpActivityLog.Write("Server started on \\\\.\\pipe\\" + PipeName);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            lock (_gate)
            {
                if (_cts == null)
                {
                    return;
                }

                _cts.Cancel();
                _cts.Dispose();
                _cts = null;

                foreach (NamedPipeServerStream s in _streams)
                {
                    try { s.Dispose(); } catch { }
                }

                _streams.Clear();
            }

            McpActivityLog.Write("Server stopped (disabled).");
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private NamedPipeServerStream CreateStream()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                WindowsIdentity.GetCurrent().User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            return new NamedPipeServerStream(
                PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                64 * 1024,
                64 * 1024,
                security);
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream stream;
                try
                {
                    stream = CreateStream();
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested)
                        {
                            stream.Dispose();
                            return;
                        }

                        _streams.Add(stream);
                    }

                    await stream.WaitForConnectionAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (token.IsCancellationRequested || ex is ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    McpActivityLog.Write("Pipe error: " + ex.Message);
                    await Task.Delay(1000).ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(stream, token));
            }
        }

        private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken token)
        {
            Interlocked.Increment(ref _clientCount);
            McpActivityLog.Write("Agent connected.");
            StateChanged?.Invoke(this, EventArgs.Empty);

            var writeLock = new SemaphoreSlim(1, 1);
            var encoding = new UTF8Encoding(false);
            try
            {
                using (var reader = new StreamReader(stream, encoding, false, 64 * 1024, leaveOpen: true))
                using (var writer = new StreamWriter(stream, encoding, 64 * 1024, leaveOpen: true) { NewLine = "\n", AutoFlush = true })
                {
                    while (!token.IsCancellationRequested)
                    {
                        string line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null)
                        {
                            break;
                        }

                        if (line.Length == 0)
                        {
                            continue;
                        }

                        _ = Task.Run(() => ProcessRequestAsync(line, writer, writeLock));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException)
            {
                // Client went away or server stopped.
            }
            finally
            {
                lock (_gate)
                {
                    _streams.Remove(stream);
                }

                try { stream.Dispose(); } catch { }
                Interlocked.Decrement(ref _clientCount);
                McpActivityLog.Write("Agent disconnected.");
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private async Task ProcessRequestAsync(string line, StreamWriter writer, SemaphoreSlim writeLock)
        {
            JToken id = null;
            ToolResult result;
            try
            {
                JObject request = JObject.Parse(line);
                id = request["id"];
                string cmd = (string)request["cmd"] ?? "";
                var args = request["args"] as JObject ?? new JObject();
                result = await _dispatch(cmd, args).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = ToolResult.Error("Bad request: " + ex.Message);
            }

            var response = new JObject
            {
                ["id"] = id,
                ["text"] = result.Text,
                ["isError"] = result.IsError,
            };

            string json = response.ToString(Formatting.None);
            await writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(json).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
            }
            finally
            {
                writeLock.Release();
            }
        }

        /// <summary>Writes (or refreshes) this instance's discovery file.</summary>
        public static void WriteDiscoveryFile(JObject info)
        {
            try
            {
                Directory.CreateDirectory(InstancesDirectory);
                string path = Path.Combine(InstancesDirectory, Process.GetCurrentProcess().Id + ".json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, info.ToString(Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                McpActivityLog.Write("Could not write discovery file: " + ex.Message);
            }
        }

        public static void DeleteDiscoveryFile()
        {
            try
            {
                string path = Path.Combine(InstancesDirectory, Process.GetCurrentProcess().Id + ".json");
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}

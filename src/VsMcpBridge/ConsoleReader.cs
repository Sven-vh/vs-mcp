using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VsMcpBridge
{
    /// <summary>
    /// Reads the text of another process's console window. Runs in a throw-away child process
    /// (VsMcpBridge.exe --read-console), because attaching to a console makes the attached process
    /// receive that console's close/Ctrl+C events - neither Visual Studio nor the long-lived bridge
    /// should ever be exposed to that.
    /// </summary>
    internal static class ConsoleReader
    {
        /// <summary>Child-process entry point. Writes the buffer text to <paramref name="outFile"/>.</summary>
        public static int RunHelper(int pid, string outFile)
        {
            try
            {
                FreeConsole();
                if (!AttachConsole((uint)pid))
                {
                    File.WriteAllText(outFile, "ERROR: AttachConsole failed (" + Marshal.GetLastWin32Error() + ")", Encoding.UTF8);
                    return 2;
                }

                // Ignore Ctrl+C/Break while attached.
                SetConsoleCtrlHandler(IntPtr.Zero, true);

                IntPtr h = CreateFile("CONOUT$", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == INVALID_HANDLE_VALUE || !GetConsoleScreenBufferInfo(h, out CONSOLE_SCREEN_BUFFER_INFO info))
                {
                    FreeConsole();
                    File.WriteAllText(outFile, "ERROR: cannot open the console screen buffer", Encoding.UTF8);
                    return 3;
                }

                int width = info.dwSize.X;
                int lastRow = Math.Max((int)info.dwCursorPosition.Y, 0);
                var lines = new List<string>();
                var buffer = new StringBuilder(width);
                for (short y = 0; y <= lastRow; y++)
                {
                    buffer.Clear();
                    buffer.EnsureCapacity(width);
                    var chars = new char[width];
                    if (ReadConsoleOutputCharacter(h, chars, (uint)width, new COORD { X = 0, Y = y }, out uint read))
                    {
                        lines.Add(new string(chars, 0, (int)read).TrimEnd());
                    }
                }

                CloseHandle(h);
                FreeConsole();

                // Trailing blank rows are just unused buffer.
                while (lines.Count > 0 && lines[lines.Count - 1].Length == 0)
                {
                    lines.RemoveAt(lines.Count - 1);
                }

                File.WriteAllText(outFile, "OK\n" + string.Join("\n", lines), Encoding.UTF8);
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(outFile, "ERROR: " + ex.Message, Encoding.UTF8); } catch { }
                return 1;
            }
        }

        /// <summary>
        /// Tries the debuggee first, then Visual Studio's console host processes (VsDebugConsole.exe
        /// keeps the window open after the program exits), newest first.
        /// </summary>
        public enum Status
        {
            /// <summary>Console text returned.</summary>
            Ok,

            /// <summary>Nothing has been debugged in this Visual Studio session yet.</summary>
            NothingDebugged,

            /// <summary>The program runs but has no console (GUI / windowed program).</summary>
            NoConsole,

            /// <summary>The program exited and its console window is gone.</summary>
            ConsoleClosed,
        }

        /// <summary>
        /// Reads the debuggee's console. A running debuggee is read directly; one that has exited is
        /// found in Visual Studio's console host (VsDebugConsole.exe keeps the window open after the
        /// program ends), but only a window that shows this very process's exit line - an older
        /// console left open by an earlier session must never be passed off as this program's output.
        /// </summary>
        public static string Read(int debuggeePid, string debuggeeName, int tailLines, out Status status)
        {
            string label = (string.IsNullOrEmpty(debuggeeName) ? "the program" : debuggeeName) + " (pid " + debuggeePid + ")";
            if (debuggeePid <= 0)
            {
                status = Status.NothingDebugged;
                return null;
            }

            if (IsRunning(debuggeePid))
            {
                string text = RunChild(debuggeePid, out _);
                status = text == null ? Status.NoConsole : Status.Ok;
                return text == null ? null : Format("Console of " + label, text, tailLines);
            }

            string marker = "(process " + debuggeePid + ")";
            foreach (Process host in Process.GetProcessesByName("VsDebugConsole").OrderByDescending(SafeStart))
            {
                string text = RunChild(host.Id, out _);
                if (text != null && text.IndexOf(marker, StringComparison.Ordinal) >= 0)
                {
                    status = Status.Ok;
                    return Format("Console of " + label + " (exited; window kept open by Visual Studio)", text, tailLines);
                }
            }

            status = Status.ConsoleClosed;
            return null;
        }

        private static string Format(string header, string text, int tailLines)
        {
            List<string> lines = text.Split('\n').ToList();
            int total = lines.Count;
            if (tailLines > 0 && lines.Count > tailLines)
            {
                lines = lines.Skip(lines.Count - tailLines).ToList();
            }

            return header + ": " + total + " line(s)" + (total > lines.Count ? ", last " + lines.Count + " shown" : "") + ".\n" +
                   (lines.Count == 0 || (lines.Count == 1 && lines[0].Length == 0) ? "(empty)" : string.Join("\n", lines));
        }

        private static bool IsRunning(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return !p.HasExited;
                }
            }
            catch
            {
                return false;
            }
        }

        private static DateTime SafeStart(Process p)
        {
            try { return p.StartTime; } catch { return DateTime.MinValue; }
        }

        private static string RunChild(int pid, out string error)
        {
            string outFile = Path.Combine(Path.GetTempPath(), "vsmcp_console_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--read-console " + pid + " \"" + outFile + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (Process child = Process.Start(psi))
                {
                    if (!child.WaitForExit(8000))
                    {
                        try { child.Kill(); } catch { }
                        error = "timed out";
                        return null;
                    }
                }

                string content = File.Exists(outFile) ? File.ReadAllText(outFile, Encoding.UTF8) : "ERROR: no output";
                if (content.StartsWith("OK\n", StringComparison.Ordinal) || content == "OK")
                {
                    error = null;
                    return content.Length > 3 ? content.Substring(3) : "";
                }

                error = content.StartsWith("ERROR: ", StringComparison.Ordinal) ? content.Substring(7) : content;
                return null;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                try { File.Delete(outFile); } catch { }
            }
        }

        // ------------------------------------------------------------------ interop

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SMALL_RECT
        {
            public short Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CONSOLE_SCREEN_BUFFER_INFO
        {
            public COORD dwSize;
            public COORD dwCursorPosition;
            public short wAttributes;
            public SMALL_RECT srWindow;
            public COORD dwMaximumWindowSize;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleScreenBufferInfo(IntPtr handle, out CONSOLE_SCREEN_BUFFER_INFO info);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ReadConsoleOutputCharacterW")]
        private static extern bool ReadConsoleOutputCharacter(IntPtr handle, [Out] char[] buffer, uint length, COORD readCoord, out uint read);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

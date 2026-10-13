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
        public static string Read(int debuggeePid, string debuggeeName, int tailLines, out bool ok)
        {
            var candidates = new List<(int pid, string what)>();
            if (debuggeePid > 0)
            {
                candidates.Add((debuggeePid, (string.IsNullOrEmpty(debuggeeName) ? "debuggee" : debuggeeName) + " (pid " + debuggeePid + ")"));
            }

            foreach (Process p in Process.GetProcessesByName("VsDebugConsole").OrderByDescending(SafeStart))
            {
                candidates.Add((p.Id, "VsDebugConsole.exe (pid " + p.Id + ", console kept open by Visual Studio)"));
            }

            var errors = new List<string>();
            foreach ((int pid, string what) in candidates)
            {
                string text = RunChild(pid, out string error);
                if (text == null)
                {
                    errors.Add(what + ": " + error);
                    continue;
                }

                List<string> lines = text.Split('\n').ToList();
                int total = lines.Count;
                if (tailLines > 0 && lines.Count > tailLines)
                {
                    lines = lines.Skip(lines.Count - tailLines).ToList();
                }

                ok = true;
                return "Console of " + what + ": " + total + " line(s)" + (total > lines.Count ? ", last " + lines.Count + " shown" : "") + ".\n" +
                       (lines.Count == 0 || (lines.Count == 1 && lines[0].Length == 0) ? "(empty)" : string.Join("\n", lines));
            }

            ok = false;
            bool exited = debuggeePid <= 0 || !IsRunning(debuggeePid);
            if (exited && !candidates.Skip(1).Any())
            {
                return "The program has exited and its console window is already closed (Visual Studio option Tools > Options > Debugging > " +
                       "General > 'Automatically close the console when debugging stops' is on), so its output is gone. " +
                       "To read the final output, set a breakpoint on the last line of main (e.g. the return) and call get_console_output while paused, " +
                       "or ask the user to turn that option off.";
            }

            return "Could not read a console window:\n  " + string.Join("\n  ", errors) +
                   "\nGUI programs have no console; for OutputDebugString output use get_output(pane='Debug').";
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

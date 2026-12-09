using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using EnvDTE90;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using VsMcpDebugger.Options;
using Stopwatch = System.Diagnostics.Stopwatch;
using Task = System.Threading.Tasks.Task;

namespace VsMcpDebugger.Debugging
{
    /// <summary>Raw memory (read_memory / write_memory), exception settings, and Edit and Continue.</summary>
    internal sealed partial class DebuggerController
    {
        private const int MaxMemoryBytes = 4096;

        private static readonly string[] MemoryFormats = { "hex", "i8", "u8", "i16", "u16", "i32", "u32", "i64", "u64", "f32", "f64", "ascii", "utf16" };

        private static readonly Regex LeadingHex = new Regex(@"^\s*0[xX]([0-9a-fA-F`]{1,17})", RegexOptions.Compiled);

        // ------------------------------------------------------------------ read_memory / write_memory

        internal async Task<ToolResult> ReadMemoryAsync(string address, int? size, string format)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "read_memory");
            if (string.IsNullOrWhiteSpace(address))
            {
                return ToolResult.Error("'address' is required: a number (0x...) or an expression (a pointer, &var, an array).");
            }

            format = (format ?? "hex").Trim().ToLowerInvariant();
            if (!MemoryFormats.Contains(format))
            {
                return ToolResult.Error("Unknown format '" + format + "'. Use one of: " + string.Join(", ", MemoryFormats) + ".");
            }

            int count = size ?? 256;
            if (count < 1)
            {
                return ToolResult.Error("'size' must be at least 1.");
            }

            string capNote = "";
            if (count > MaxMemoryBytes)
            {
                capNote = " (capped at " + MaxMemoryBytes + "; read the rest with a higher address)";
                count = MaxMemoryBytes;
            }

            ulong addr = ResolveMemoryAddress(address.Trim(), out string origin);
            int pid = DebuggeeProcessId();
            byte[] buf = ReadDebuggeeMemory(pid, addr, count, out int read, out int error, out bool is32);
            int width = is32 ? 8 : 16;
            if (read == 0)
            {
                return ToolResult.Error("Memory at " + FormatAddress(addr, width) + " (" + origin + ") is not readable: " + Win32Message(error) +
                                        ". Unmapped or protected memory; check the pointer value with evaluate.");
            }

            var sb = new StringBuilder();
            sb.Append(origin).Append(" -> ").Append(FormatAddress(addr, width)).Append(", ").Append(count).Append(" bytes").Append(capNote);
            if (read < count)
            {
                sb.Append("; only the first ").Append(read).Append(" are readable (").Append(FormatAddress(addr + (ulong)read, width))
                  .Append(": ").Append(Win32Message(error)).Append(')');
            }

            sb.AppendLine(":");
            switch (format)
            {
                case "hex":
                    AppendHexDump(sb, buf, read, addr, width);
                    break;
                case "ascii":
                case "utf16":
                    AppendString(sb, buf, read, format == "utf16");
                    break;
                default:
                    AppendValues(sb, buf, read, addr, width, format);
                    break;
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }

        internal async Task<ToolResult> WriteMemoryAsync(string address, string bytes)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "write_memory");
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(bytes))
            {
                return ToolResult.Error("'address' and 'bytes' are required, e.g. address=\"&p.x\", bytes=\"2a 00 00 00\".");
            }

            byte[] data = ParseHexBytes(bytes);
            if (data.Length > MaxMemoryBytes)
            {
                return ToolResult.Error("At most " + MaxMemoryBytes + " bytes per write_memory call (got " + data.Length + ").");
            }

            ulong addr = ResolveMemoryAddress(address.Trim(), out string origin);
            int pid = DebuggeeProcessId();
            byte[] before = ReadDebuggeeMemory(pid, addr, data.Length, out int readBefore, out int error, out bool is32);
            int width = is32 ? 8 : 16;
            if (readBefore < data.Length)
            {
                return ToolResult.Error("Nothing written: memory at " + FormatAddress(addr + (ulong)readBefore, width) + " is not readable (" + Win32Message(error) + ").");
            }

            // Through the expression evaluator first, so the debugger's own view (locals, watches)
            // sees the new bytes; WriteProcessMemory for the rest (other languages, protected pages).
            int viaDebugger = WriteViaEvaluator(addr, data);
            if (viaDebugger < data.Length)
            {
                WriteDebuggeeMemory(pid, addr + (ulong)viaDebugger, data, viaDebugger, data.Length - viaDebugger, width);
            }

            byte[] after = ReadDebuggeeMemory(pid, addr, data.Length, out int readAfter, out _, out _);
            RefreshWatchSnapshot();
            RaiseStateChanged();

            var sb = new StringBuilder();
            bool same = readAfter == data.Length && after.Take(data.Length).SequenceEqual(data);
            sb.Append(same ? "Wrote " : "WARNING: wrote ").Append(data.Length).Append(" byte(s) at ").Append(FormatAddress(addr, width))
              .Append(" (").Append(origin).Append(')')
              .Append(viaDebugger == data.Length ? " via the debugger" : viaDebugger == 0 ? " via WriteProcessMemory" : " via the debugger + WriteProcessMemory");
            sb.AppendLine(same ? "." : ", but reading back gives different bytes (the program or a protection change may have interfered).");
            sb.Append("was: ").AppendLine(HexBytes(before, Math.Min(64, data.Length)) + (data.Length > 64 ? " ..." : ""));
            sb.AppendLine("now:");
            AppendHexDump(sb, after, readAfter, addr, width);
            return same ? ToolResult.Ok(sb.ToString().TrimEnd()) : ToolResult.Error(sb.ToString().TrimEnd());
        }

        /// <summary>
        /// Address for read/write_memory: a number as is; a pointer or array by its value (where it
        /// points / its first element); anything else by its address (&amp;expr).
        /// </summary>
        private ulong ResolveMemoryAddress(string text, out string origin)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (TryParseNumber(text, out ulong v))
            {
                origin = text;
                return v;
            }

            Expression e = Dbg.GetExpression(text, false, McpSettings.Current.EvaluationTimeoutMs);
            if (!SafeGet(() => e.IsValidValue))
            {
                throw new ToolException("Cannot evaluate '" + text + "': " + SafeGet(() => e.Value) +
                                        ". Pass an address (0x...) or an expression: a pointer (ptr), &var, an array, or a variable.");
            }

            string type = (SafeGet(() => e.Type) ?? "").Trim();
            string value = SafeGet(() => e.Value) ?? "";
            if ((type.Contains("*") || type.Contains("[")) && TryParseLeadingHex(value, out v))
            {
                if (v == 0)
                {
                    throw new ToolException("'" + text + "' is a null pointer (" + type + ").");
                }

                origin = text + " (" + type + ")";
                return v;
            }

            v = EvaluateAddress("(void*)&(" + text + ")", text);
            origin = "&" + text + " (" + (type.Length > 0 ? type : "?") + ")";
            return v;
        }

        /// <summary>Evaluates an expression that yields a pointer and returns its value.</summary>
        private ulong EvaluateAddress(string expression, string original)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression e = Dbg.GetExpression(expression, false, McpSettings.Current.EvaluationTimeoutMs);
            string value = SafeGet(() => e.Value) ?? "";
            if (SafeGet(() => e.IsValidValue) && TryParseLeadingHex(value, out ulong v))
            {
                if (v == 0)
                {
                    throw new ToolException("'" + original + "' is a null pointer.");
                }

                return v;
            }

            throw new ToolException("Cannot get the address of '" + original + "': " + value +
                                    ". Pass a variable or member (p.x), an address expression (&inv.spawn, ptr) or a number (0x...).");
        }

        private long? EvaluateSizeOf(string expression)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression e = SafeGet(() => Dbg.GetExpression("sizeof(" + expression + ")", false, McpSettings.Current.EvaluationTimeoutMs));
            if (e == null || !SafeGet(() => e.IsValidValue))
            {
                return null;
            }

            string value = (SafeGet(() => e.Value) ?? "").Trim();
            int space = value.IndexOf(' ');
            if (space > 0)
            {
                value = value.Substring(0, space);
            }

            return TryParseNumber(value, out ulong n) && n < int.MaxValue ? (long?)n : null;
        }

        private static bool TryParseNumber(string text, out ulong value)
        {
            value = 0;
            string t = (text ?? "").Trim().Replace("`", "");
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                string digits = t.Substring(2);
                return digits.Length > 0 && digits.Length <= 16 &&
                       ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
            }

            return t.Length > 0 && t.All(char.IsDigit) && ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseLeadingHex(string text, out ulong value)
        {
            value = 0;
            Match m = LeadingHex.Match(text ?? "");
            return m.Success && ulong.TryParse(m.Groups[1].Value.Replace("`", ""), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        private static byte[] ParseHexBytes(string text)
        {
            var result = new List<byte>();
            foreach (string raw in text.Split(new[] { ' ', ',', '\t', '\r', '\n', '-' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string token = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw.Substring(2) : raw;
                if (token.Length == 0 || token.Any(c => !Uri.IsHexDigit(c)))
                {
                    throw new ToolException("'bytes' must be hex, e.g. \"DE AD BE EF\" or \"deadbeef\"; '" + raw + "' is not.");
                }

                if (token.Length == 1)
                {
                    token = "0" + token;
                }
                else if (token.Length % 2 != 0)
                {
                    throw new ToolException("'" + raw + "' has an odd number of hex digits; separate single bytes with spaces or pad them (0a).");
                }

                for (int i = 0; i < token.Length; i += 2)
                {
                    result.Add(byte.Parse(token.Substring(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                }
            }

            if (result.Count == 0)
            {
                throw new ToolException("'bytes' is empty.");
            }

            return result.ToArray();
        }

        private int DebuggeeProcessId()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int pid = SafeGet(() => Dbg.CurrentProcess?.ProcessID) ?? 0;
            if (pid <= 0)
            {
                CaptureDebuggee();
                pid = _debuggeePid;
            }

            if (pid <= 0)
            {
                throw new ToolException("No debugged process found.");
            }

            return pid;
        }

        /// <summary>
        /// Writes through the C++ expression evaluator (8 bytes at a time, then single bytes).
        /// Returns how many leading bytes were written; 0 when the current frame is not C/C++.
        /// </summary>
        private int WriteViaEvaluator(ulong address, byte[] data)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string language = SafeGet(() => Dbg.CurrentStackFrame?.Language) ?? "";
            if (language.IndexOf("C++", StringComparison.OrdinalIgnoreCase) < 0 && !language.Equals("C", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            int timeout = McpSettings.Current.EvaluationTimeoutMs;
            int offset = 0;
            while (offset < data.Length)
            {
                int n = data.Length - offset >= 8 ? 8 : 1;
                ulong value = 0;
                for (int i = n - 1; i >= 0; i--)
                {
                    value = (value << 8) | data[offset + i];
                }

                string lhs = "*(" + (n == 8 ? "unsigned __int64" : "unsigned char") + "*)0x" +
                             (address + (ulong)offset).ToString("x", CultureInfo.InvariantCulture);
                Expression e = SafeGet(() => Dbg.GetExpression(lhs, false, timeout));
                if (e == null || !SafeGet(() => e.IsValidValue))
                {
                    return offset;
                }

                try
                {
                    e.Value = "0x" + value.ToString("x", CultureInfo.InvariantCulture);
                }
                catch
                {
                    return offset;
                }

                offset += n;
            }

            return offset;
        }

        private static string FormatAddress(ulong address, int width) =>
            "0x" + address.ToString("x" + width.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        private static string HexBytes(byte[] buf, int count) =>
            string.Join(" ", buf.Take(count).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

        private static void AppendHexDump(StringBuilder sb, byte[] buf, int count, ulong address, int width)
        {
            for (int off = 0; off < count; off += 16)
            {
                int len = Math.Min(16, count - off);
                sb.Append(FormatAddress(address + (ulong)off, width)).Append(": ");
                sb.Append(HexBytes(buf.Skip(off).ToArray(), len).PadRight(47)).Append("  |");
                for (int i = 0; i < len; i++)
                {
                    byte b = buf[off + i];
                    sb.Append(b >= 0x20 && b < 0x7f ? (char)b : '.');
                }

                sb.AppendLine("|");
            }
        }

        private static void AppendValues(StringBuilder sb, byte[] buf, int count, ulong address, int width, string format)
        {
            int size = int.Parse(format.Substring(1), CultureInfo.InvariantCulture) / 8;
            int perLine = Math.Max(1, 16 / size);
            int values = count / size;
            for (int i = 0; i < values; i += perLine)
            {
                sb.Append(FormatAddress(address + (ulong)(i * size), width)).Append(':');
                for (int j = i; j < Math.Min(values, i + perLine); j++)
                {
                    sb.Append(' ').Append(FormatValue(buf, j * size, format));
                }

                sb.AppendLine();
            }

            if (count % size != 0)
            {
                sb.AppendLine("(" + count % size + " trailing byte(s) do not fill a " + format + ")");
            }
        }

        private static string FormatValue(byte[] buf, int offset, string format)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            switch (format)
            {
                case "i8": return ((sbyte)buf[offset]).ToString(inv);
                case "u8": return buf[offset].ToString(inv);
                case "i16": return BitConverter.ToInt16(buf, offset).ToString(inv);
                case "u16": return BitConverter.ToUInt16(buf, offset).ToString(inv);
                case "i32": return BitConverter.ToInt32(buf, offset).ToString(inv);
                case "u32": return BitConverter.ToUInt32(buf, offset).ToString(inv);
                case "i64": return BitConverter.ToInt64(buf, offset).ToString(inv);
                case "u64": return BitConverter.ToUInt64(buf, offset).ToString(inv);
                case "f32": return BitConverter.ToSingle(buf, offset).ToString("R", inv);
                case "f64": return BitConverter.ToDouble(buf, offset).ToString("R", inv);
                default: return "?";
            }
        }

        private static void AppendString(StringBuilder sb, byte[] buf, int count, bool utf16)
        {
            var text = new StringBuilder();
            int chars = 0;
            bool terminated = false;
            int step = utf16 ? 2 : 1;
            for (int i = 0; i + step <= count; i += step)
            {
                char c = utf16 ? (char)BitConverter.ToUInt16(buf, i) : (char)buf[i];
                if (c == '\0')
                {
                    terminated = true;
                    break;
                }

                chars++;
                switch (c)
                {
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    case '\\': text.Append("\\\\"); break;
                    case '"': text.Append("\\\""); break;
                    default:
                        if (c < 0x20 || c == 0x7f || (!utf16 && c > 0x7e))
                        {
                            text.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            text.Append(c);
                        }

                        break;
                }
            }

            sb.Append('"').Append(text).Append("\" (").Append(chars).Append(utf16 ? " UTF-16 chars" : " chars")
              .Append(terminated ? ", NUL-terminated)" : ", no NUL within the bytes read: raise size for more)");
        }

        private static string Win32Message(int error) =>
            error == 0 ? "unknown error" : new Win32Exception(error).Message.TrimEnd('.') + " (Win32 error " + error + ")";

        // ------------------------------------------------------------------ process memory (P/Invoke)

        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, IntPtr size, out IntPtr read);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process(IntPtr process, out bool wow64);

        private static IntPtr OpenDebuggee(int pid, uint access)
        {
            IntPtr h = OpenProcess(access, false, pid);
            if (h == IntPtr.Zero)
            {
                throw new ToolException("Cannot open process " + pid + ": " + Win32Message(Marshal.GetLastWin32Error()) +
                                        ". Memory tools work only for processes on this machine.");
            }

            return h;
        }

        /// <summary>Reads page by page, so an unreadable page ends the read instead of failing it.</summary>
        private static byte[] ReadDebuggeeMemory(int pid, ulong address, int count, out int read, out int error, out bool is32)
        {
            IntPtr h = OpenDebuggee(pid, PROCESS_VM_READ | PROCESS_QUERY_INFORMATION);
            try
            {
                is32 = IsWow64Process(h, out bool wow64) && wow64;
                var buf = new byte[count];
                read = 0;
                error = 0;
                while (read < count)
                {
                    ulong cur = unchecked(address + (ulong)read);
                    int chunk = (int)Math.Min((ulong)(count - read), 0x1000 - (cur & 0xFFF));
                    var tmp = new byte[chunk];
                    if (!ReadProcessMemory(h, new IntPtr(unchecked((long)cur)), tmp, new IntPtr(chunk), out IntPtr got))
                    {
                        error = Marshal.GetLastWin32Error();
                        int partial = (int)Math.Min(chunk, Math.Max(0, got.ToInt64()));
                        Array.Copy(tmp, 0, buf, read, partial);
                        read += partial;
                        break;
                    }

                    Array.Copy(tmp, 0, buf, read, chunk);
                    read += chunk;
                }

                return buf;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static void WriteDebuggeeMemory(int pid, ulong address, byte[] data, int offset, int count, int width)
        {
            IntPtr h = OpenDebuggee(pid, PROCESS_VM_WRITE | PROCESS_VM_OPERATION | PROCESS_QUERY_INFORMATION);
            try
            {
                byte[] slice = data.Skip(offset).Take(count).ToArray();
                var target = new IntPtr(unchecked((long)address));
                if (!WriteProcessMemory(h, target, slice, new IntPtr(count), out IntPtr written) || written.ToInt64() != count)
                {
                    int error = Marshal.GetLastWin32Error();
                    throw new ToolException("Writing " + count + " byte(s) at " + FormatAddress(address, width) + " failed after " + Math.Max(0, written.ToInt64()) +
                                            " byte(s): " + Win32Message(error) + " (read-only or unmapped memory).");
                }

                FlushInstructionCache(h, target, new IntPtr(count));
            }
            finally
            {
                CloseHandle(h);
            }
        }

        // ------------------------------------------------------------------ exception_settings

        internal async Task<ToolResult> ExceptionSettingsAsync(string action, string group, string name, bool? breakWhenThrown, int? max)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (!(Dbg is Debugger3 dbg3))
            {
                return ToolResult.Error("This Visual Studio does not expose exception settings (EnvDTE90.Debugger3).");
            }

            var groups = new List<ExceptionSettings>();
            foreach (ExceptionSettings g in dbg3.ExceptionGroups)
            {
                groups.Add(g);
            }

            ExceptionSettings selected = null;
            if (!string.IsNullOrWhiteSpace(group))
            {
                selected = FindExceptionGroup(groups, group, allowPartial: true) ??
                           throw new ToolException("No exception group '" + group + "'. Groups: " + string.Join(", ", groups.Select(g => SafeGet(() => g.Name))) + ".");
            }

            action = (action ?? "list").Trim().ToLowerInvariant();
            if (action == "list")
            {
                return ToolResult.Ok(ListExceptionSettings(groups, selected, name, max ?? 100));
            }

            if (action != "set")
            {
                return ToolResult.Error("action must be list or set.");
            }

            if (!breakWhenThrown.HasValue)
            {
                return ToolResult.Error("action=set needs break_when_thrown (true or false).");
            }

            bool on = breakWhenThrown.Value;
            string onText = on ? "on" : "off";
            ExceptionSettings asGroup = string.IsNullOrWhiteSpace(name) ? selected : FindExceptionGroup(groups, name, allowPartial: false);
            if (asGroup != null)
            {
                string groupName = SafeGet(() => asGroup.Name);
                int n = 0;
                var items = new List<ExceptionSetting>();
                foreach (ExceptionSetting s in asGroup)
                {
                    items.Add(s);
                }

                foreach (ExceptionSetting s in items)
                {
                    asGroup.SetBreakWhenThrown(on, s);
                    n++;
                }

                return ToolResult.Ok(groupName + ": break when thrown = " + onText + " for all " + n + " listed exception(s)." +
                                     (on ? " Types not in the list follow the group's '<All ... not in this list>' checkbox, which the automation API cannot change: if one" +
                                           " does not break, add it by name: exception_settings(action=\"set\", name=\"std::runtime_error\", break_when_thrown=true)." : ""));
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                return ToolResult.Error("action=set needs name: an exception (e.g. std::runtime_error, System.NullReferenceException, 0xC0000005) or a group (e.g. C++ Exceptions).");
            }

            name = name.Trim();
            foreach (ExceptionSettings g in selected != null ? new List<ExceptionSettings> { selected } : groups)
            {
                foreach (ExceptionSetting s in g)
                {
                    if (string.Equals(SafeGet(() => s.Name), name, StringComparison.OrdinalIgnoreCase))
                    {
                        g.SetBreakWhenThrown(on, s);
                        return ToolResult.Ok(SafeGet(() => s.Name) + " (" + SafeGet(() => g.Name) + "): break when thrown = " + (SafeGet(() => s.BreakWhenThrown) ? "on" : "off") + ".");
                    }
                }
            }

            // Not listed yet: add it to the given group, or the one its name suggests.
            ExceptionSettings target = selected ?? GuessExceptionGroup(groups, name);
            if (target == null)
            {
                return ToolResult.Error("'" + name + "' is not listed; pass group (" + string.Join(", ", groups.Select(g => SafeGet(() => g.Name))) + ") to add it.");
            }

            uint code = 0;
            bool supportsCodes = SafeGet(() => target.SupportsExceptionCodes);
            if (supportsCodes && TryParseNumber(name, out ulong parsed) && parsed <= uint.MaxValue)
            {
                code = (uint)parsed;
            }
            else if (supportsCodes)
            {
                return ToolResult.Error(SafeGet(() => target.Name) + " are identified by code: pass name as a number, e.g. 0xC0000005.");
            }

            ExceptionSetting added = target.NewException(name, code);
            target.SetBreakWhenThrown(on, added);
            return ToolResult.Ok("Added " + name + " to " + SafeGet(() => target.Name) + "; break when thrown = " + (SafeGet(() => added.BreakWhenThrown) ? "on" : "off") + ".");
        }

        private static string ListExceptionSettings(List<ExceptionSettings> groups, ExceptionSettings selected, string name, int max)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var sb = new StringBuilder();
            if (selected == null && string.IsNullOrWhiteSpace(name))
            {
                foreach (ExceptionSettings g in groups)
                {
                    var on = new List<string>();
                    int count = 0;
                    foreach (ExceptionSetting s in g)
                    {
                        count++;
                        if (SafeGet(() => s.BreakWhenThrown))
                        {
                            on.Add(SafeGet(() => s.Name));
                        }
                    }

                    sb.Append(SafeGet(() => g.Name)).Append(": ").Append(count).Append(" exception(s), break when thrown: ")
                      .AppendLine(on.Count == 0 ? "none" : on.Count == count ? "all" : string.Join(", ", on.Take(8)) + (on.Count > 8 ? ", ... (" + on.Count + " in total)" : ""));
                }

                sb.Append("Details: exception_settings(group=\"C++ Exceptions\") or name=\"runtime_error\". Change: action=\"set\", name=<exception or group>, break_when_thrown=true.");
                return sb.ToString();
            }

            int shown = 0, matched = 0;
            foreach (ExceptionSettings g in selected != null ? new List<ExceptionSettings> { selected } : groups)
            {
                bool header = false;
                foreach (ExceptionSetting s in g)
                {
                    string n = SafeGet(() => s.Name) ?? "";
                    if (!string.IsNullOrWhiteSpace(name) && n.IndexOf(name.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    matched++;
                    if (shown >= max)
                    {
                        continue;
                    }

                    if (!header)
                    {
                        sb.AppendLine(SafeGet(() => g.Name) + ":");
                        header = true;
                    }

                    shown++;
                    uint code = SafeGet(() => s.Code);
                    sb.Append("  [").Append(SafeGet(() => s.BreakWhenThrown) ? 'x' : ' ').Append("] ").Append(n)
                      .Append(code != 0 && n.IndexOf(code.ToString("X", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase) < 0 ? " (0x" + code.ToString("X8", CultureInfo.InvariantCulture) + ")" : "")
                      .AppendLine(SafeGet(() => s.UserDefined) ? " (added)" : "");
                }
            }

            if (matched == 0)
            {
                return "No exception" + (string.IsNullOrWhiteSpace(name) ? "s" : " matching '" + name + "'") + (selected != null ? " in " + SafeGet(() => selected.Name) : "") +
                       ". action=\"set\" adds an exception that is not listed (e.g. name=\"std::runtime_error\", group=\"C++ Exceptions\").";
            }

            if (matched > shown)
            {
                sb.AppendLine("... " + (matched - shown) + " more (narrow with name=..., or raise max)");
            }

            sb.Append("[x] = break when thrown.");
            return sb.ToString();
        }

        private static ExceptionSettings FindExceptionGroup(List<ExceptionSettings> groups, string text, bool allowPartial)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string t = text.Trim();
            switch (t.ToLowerInvariant())
            {
                case "c++":
                case "cpp":
                    t = "C++ Exceptions";
                    break;
                case "clr":
                case ".net":
                case "managed":
                    t = "Common Language Runtime Exceptions";
                    break;
                case "win32":
                case "seh":
                    t = "Win32 Exceptions";
                    break;
            }

            ExceptionSettings exact = groups.FirstOrDefault(g => string.Equals(SafeGet(() => g.Name), t, StringComparison.OrdinalIgnoreCase));
            if (exact != null || !allowPartial)
            {
                return exact;
            }

            List<ExceptionSettings> partial = groups.Where(g => (SafeGet(() => g.Name) ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            return partial.Count == 1 ? partial[0] : null;
        }

        private static ExceptionSettings GuessExceptionGroup(List<ExceptionSettings> groups, string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string guess = TryParseNumber(name, out _) ? "Win32 Exceptions"
                         : name.Contains("::") || !name.Contains(".") ? "C++ Exceptions"
                         : "Common Language Runtime Exceptions";
            return FindExceptionGroup(groups, guess, allowPartial: false);
        }

        // ------------------------------------------------------------------ apply_code_changes (Edit and Continue)

        internal async Task<ToolResult> ApplyCodeChangesAsync(int timeoutSeconds)
        {
            await _jtf.SwitchToMainThreadAsync();
            RequireMode(dbgDebugMode.dbgBreakMode, "apply_code_changes");
            const string notApplied = "Edit and Continue needs: a Debug build (C++: /ZI, Program Database for Edit And Continue, and no /OPT:REF or /INCREMENTAL:NO), " +
                                      "Tools > Options > Debugging > .NET/C++ Hot Reload enabled, and a saved source edit while paused.";
            Command cmd = SafeGet(() => _dte.Commands.Item("Debug.ApplyCodeChanges", -1));
            if (cmd == null)
            {
                return ToolResult.Error("Visual Studio has no Debug.ApplyCodeChanges command. " + notApplied);
            }

            if (!SafeGet(() => cmd.IsAvailable))
            {
                return ToolResult.Ok("Nothing to apply: Apply Code Changes is not available right now (no pending source edits, or Edit and Continue is not supported for this session). " + notApplied);
            }

            // Snapshot every Output pane and the Error List, to report only what this apply produced.
            var cursors = new Dictionary<string, PaneCursor>(StringComparer.OrdinalIgnoreCase);
            foreach (string pane in PaneNames().Where(p => !string.IsNullOrEmpty(p)))
            {
                var c = new PaneCursor();
                c.Set(SafeGet(() => GetPaneText(pane)) ?? "");
                cursors[pane] = c;
            }

            HashSet<string> errorsBefore = new HashSet<string>(ErrorListErrors());

            await TaskScheduler.Default;
            JoinableTask apply = _jtf.RunAsync(async () =>
            {
                await _jtf.SwitchToMainThreadAsync();
                _dte.ExecuteCommand("Debug.ApplyCodeChanges");
            });

            var sw = Stopwatch.StartNew();
            long lastChange = 0;
            int lastLength = -1;
            long blockedSince = -1;
            bool timedOut = false;
            while (true)
            {
                await Task.Delay(250);
                if (apply.Task.IsFaulted)
                {
                    break;
                }

                // A rude edit or a failed compile can make VS ask a question; report it instead of hanging.
                IntPtr modal = IntPtr.Zero;
                if (NativeDialogs.FindModalBlocker(_devenvPid, _mainWindow, out modal) != null)
                {
                    blockedSince = blockedSince < 0 ? sw.ElapsedMilliseconds : blockedSince;
                    if (sw.ElapsedMilliseconds - blockedSince >= 2000 && modal != IntPtr.Zero &&
                        NativeDialogs.DescribeWithUia(modal) is NativeDialogs.DialogInfo info &&
                        info.Buttons.Select(b => b.Key).Concat(info.UiaButtons).Any(b => b.IndexOf("Cancel", StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        return await DescribeOutcomeAsync(WaitOutcome.VsDialog, timeoutSeconds, "apply_code_changes");
                    }
                }
                else
                {
                    blockedSince = -1;
                }

                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                {
                    timedOut = true;
                    break;
                }

                if (!apply.Task.IsCompleted)
                {
                    continue;
                }

                await _jtf.SwitchToMainThreadAsync();
                int length = cursors.Keys.Sum(p => (SafeGet(() => GetPaneText(p)) ?? "").Length);
                dbgDebugMode mode = Dbg.CurrentMode;
                await TaskScheduler.Default;
                if (length != lastLength)
                {
                    lastLength = length;
                    lastChange = sw.ElapsedMilliseconds;
                }

                if (mode == dbgDebugMode.dbgDesignMode ||
                    (mode == dbgDebugMode.dbgBreakMode && sw.ElapsedMilliseconds >= 1500 && sw.ElapsedMilliseconds - lastChange >= 1200))
                {
                    break;
                }
            }

            await _jtf.SwitchToMainThreadAsync();
            if (apply.Task.IsFaulted)
            {
                return ToolResult.Error("Apply Code Changes failed: " + Unwrap(apply.Task.Exception).Message + ". " + notApplied);
            }

            var lines = new List<string>();
            foreach (KeyValuePair<string, PaneCursor> pane in cursors)
            {
                string text = SafeGet(() => GetPaneText(pane.Key)) ?? "";
                IEnumerable<string> fresh = SplitLines(text.Substring(pane.Value.Resolve(text)))
                    .Where(l => l.Trim().Length > 0 && !NoiseLine.IsMatch(l) && !l.TrimStart().StartsWith("[NavTree]", StringComparison.Ordinal));
                foreach (string l in fresh)
                {
                    lines.Add("[" + pane.Key + "] " + l.TrimEnd());
                }
            }

            List<string> newErrors = ErrorListErrors().Where(e => !errorsBefore.Contains(e)).ToList();
            bool failed = lines.Any(l => DiagnosticLine.IsMatch(l) && DiagnosticLine.Match(l).Groups["kind"].Value == "error") ||
                          lines.Any(l => Regex.IsMatch(l, @"(cannot|could not|unable to) (be )?appl|rude edit|edit and continue.*(fail|error)|hot reload.*(fail|error)", RegexOptions.IgnoreCase));

            var sb = new StringBuilder();
            if (timedOut)
            {
                sb.AppendLine("Apply Code Changes still running after " + timeoutSeconds + "s.");
            }
            else if (failed)
            {
                sb.AppendLine("CODE CHANGES NOT APPLIED: Edit and Continue reported errors. Fix them and call apply_code_changes again, or debug_stop + debug_start to rebuild.");
            }
            else if (lines.Count == 0)
            {
                sb.AppendLine("Apply Code Changes ran; Visual Studio reported nothing (no pending edits?). If you edited code: save the file first. " + notApplied);
            }
            else
            {
                sb.AppendLine("Code changes applied. Continue or step to run the new code (the current line keeps executing the old code until it is left).");
            }

            foreach (string l in lines.Take(40))
            {
                sb.Append("  ").AppendLine(l);
            }

            if (lines.Count > 40)
            {
                sb.AppendLine("  ... " + (lines.Count - 40) + " more lines (get_output)");
            }

            if (newErrors.Count > 0)
            {
                sb.AppendLine("New Error List errors" + (failed ? "" : " (may be IntelliSense only)") + ":");
                foreach (string e in newErrors.Take(20))
                {
                    sb.Append("  ").AppendLine(e);
                }
            }

            sb.Append(BuildStateReport(full: false));
            return failed ? ToolResult.Error(sb.ToString().TrimEnd()) : ToolResult.Ok(sb.ToString().TrimEnd());
        }

        private List<string> ErrorListErrors()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<string>();
            ErrorItems items = SafeGet(() => _dte.ToolWindows.ErrorList.ErrorItems);
            int count = items == null ? 0 : SafeGet(() => items.Count);
            for (int i = 1; i <= count && i <= 500; i++)
            {
                ErrorItem item = SafeGet(() => items.Item(i));
                if (item == null || SafeGet(() => item.ErrorLevel) != vsBuildErrorLevel.vsBuildErrorLevelHigh)
                {
                    continue;
                }

                string file = SafeGet(() => item.FileName) ?? "";
                result.Add((file.Length > 0 ? file + "(" + SafeGet(() => item.Line) + "): " : "") + SafeGet(() => item.Description));
            }

            return result;
        }
    }
}

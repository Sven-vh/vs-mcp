using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;

namespace VsMcpDebugger.Debugging
{
    internal sealed partial class DebuggerController
    {
        private static readonly Regex DataLabel = new Regex(@"^(?<expr>.*?)\s*@?\s*0x(?<addr>[0-9a-f]+), (?<size>\d+) bytes$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Last known value per data breakpoint label, to report "(was ...)" on the next hit.</summary>
        private readonly Dictionary<string, string> _dataValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Line of the code snippet <paramref name="text"/> in a file: the unique line containing it,
        /// or the match nearest to <paramref name="near"/>. Lets agents anchor on code they read
        /// instead of line numbers that shift with every edit.
        /// </summary>
        internal async Task<int> ResolveTextLineAsync(string file, int? near, string text)
        {
            await _jtf.SwitchToMainThreadAsync();
            string path = string.IsNullOrEmpty(file)
                ? SafeGet(() => (Dbg.CurrentStackFrame as EnvDTE90a.StackFrame2)?.FileName)
                : ResolveSourcePath(file);
            if (string.IsNullOrEmpty(path))
            {
                throw new ToolException("'text' needs 'file' (there is no current source file).");
            }

            string[] lines = ReadSourceLines(path) ?? throw new ToolException("Cannot read " + path + ".");
            string needle = text.Trim();
            var hits = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf(needle, StringComparison.Ordinal) >= 0)
                {
                    hits.Add(i + 1);
                }
            }

            if (hits.Count == 0)
            {
                // Agents often normalize whitespace when quoting code.
                string squeezed = Squeeze(needle);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (squeezed.Length > 0 && Squeeze(lines[i]).IndexOf(squeezed, StringComparison.Ordinal) >= 0)
                    {
                        hits.Add(i + 1);
                    }
                }
            }

            if (hits.Count == 0)
            {
                throw new ToolException("No line of " + DisplayPath(path) + " contains \"" + needle + "\".");
            }

            if (hits.Count == 1)
            {
                return hits[0];
            }

            if (near.HasValue)
            {
                return hits.OrderBy(h => Math.Abs(h - near.Value)).First();
            }

            throw new ToolException("\"" + needle + "\" occurs on " + hits.Count + " lines of " + DisplayPath(path) + ": " +
                                    string.Join(", ", hits.Take(12)) + (hits.Count > 12 ? ", ..." : "") +
                                    ". Use a more specific snippet, or pass 'line' as a hint (the nearest match wins).");
        }

        private static string Squeeze(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (!char.IsWhiteSpace(c))
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        internal async Task<string> ShortenPathsAsync(string text)
        {
            await _jtf.SwitchToMainThreadAsync();
            return ShortenPaths(text);
        }

        /// <summary>Remember a data breakpoint's value when it is set, for "(was ...)" on the first hit.</summary>
        private void RecordDataValue(string label)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string value = ReadDataValue(label, out _);
            if (value != null)
            {
                _dataValues[label] = value;
            }
        }

        /// <summary>"Data: p.x = 153 (was 3)" for a hit data breakpoint, or null.</summary>
        private string DataHitLine(Breakpoint bp)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (bp == null)
            {
                return null;
            }

            if (SafeGet(() => bp.Type) == dbgBreakpointType.dbgBreakpointTypeBound && SafeGet(() => bp.Parent) is Breakpoint parent)
            {
                bp = parent;
            }

            if (SafeGet(() => bp.LocationType) != dbgBreakpointLocationType.dbgBreakpointLocationTypeData)
            {
                return null;
            }

            string label = DescribeDataTarget(bp);
            string value = ReadDataValue(label, out string name);
            if (value == null)
            {
                return null;
            }

            string was = _dataValues.TryGetValue(label, out string old) ? old : null;
            _dataValues[label] = value;
            return "Data: " + name + " = " + value + (was != null ? "   (was " + was + ")" : "") +
                   " - the instruction that changed it is the one just before the current line.";
        }

        private string ReadDataValue(string label, out string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            name = label;
            Match m = DataLabel.Match(label ?? "");
            if (!m.Success)
            {
                return null;
            }

            string expr = m.Groups["expr"].Value.Trim();
            name = expr.Length > 0 ? expr : "0x" + m.Groups["addr"].Value;
            string type;
            switch (int.Parse(m.Groups["size"].Value, CultureInfo.InvariantCulture))
            {
                case 1: type = "unsigned char"; break;
                case 2: type = "short"; break;
                case 4: type = "int"; break;
                case 8: type = "__int64"; break;
                default: return null;
            }

            // Read through the address: the variable's own scope may be gone where the hit lands.
            string read = "*(" + type + "*)0x" + m.Groups["addr"].Value;
            Expression e = SafeGet(() => Dbg.GetExpression(read, true, 1000));
            if (e == null || !SafeGet(() => e.IsValidValue))
            {
                return null;
            }

            return SafeGet(() => e.Value);
        }
    }
}

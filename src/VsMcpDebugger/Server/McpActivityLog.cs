using System;
using System.Collections.Generic;
using System.Globalization;
using VsMcpDebugger.Options;

namespace VsMcpDebugger.Server
{
    /// <summary>
    /// What the MCP Debugger window shows: connections and agent requests. Thread-safe; the
    /// <see cref="Added"/> event may fire on any thread.
    /// </summary>
    internal static class McpActivityLog
    {
        private static readonly object Gate = new object();
        private static readonly LinkedList<string> Entries = new LinkedList<string>();

        public static event EventHandler<string> Added;
        public static event EventHandler Cleared;

        public static void Write(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message;
            lock (Gate)
            {
                Entries.AddLast(line);
                int max = McpSettings.Current.MaxLogEntries;
                while (Entries.Count > max)
                {
                    Entries.RemoveFirst();
                }
            }

            Added?.Invoke(null, line);
        }

        public static string[] Snapshot()
        {
            lock (Gate)
            {
                var result = new string[Entries.Count];
                Entries.CopyTo(result, 0);
                return result;
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                Entries.Clear();
            }

            Cleared?.Invoke(null, EventArgs.Empty);
        }
    }
}

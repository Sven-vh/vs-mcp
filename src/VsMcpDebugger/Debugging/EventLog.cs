using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace VsMcpDebugger.Debugging
{
    /// <summary>
    /// Debugger events (breaks, exceptions, session start/end, builds) with increasing sequence
    /// numbers, so an agent can poll with get_events(since=N) while the program runs.
    /// </summary>
    internal sealed class EventLog
    {
        private const int Capacity = 1000;

        private readonly object _gate = new object();
        private readonly LinkedList<Entry> _entries = new LinkedList<Entry>();
        private int _seq;

        public int LastSeq
        {
            get { lock (_gate) { return _seq; } }
        }

        public void Add(string kind, string text)
        {
            lock (_gate)
            {
                _entries.AddLast(new Entry(++_seq, DateTime.Now, kind, text));
                while (_entries.Count > Capacity)
                {
                    _entries.RemoveFirst();
                }
            }
        }

        public string Format(int since, int max)
        {
            List<Entry> items;
            int last;
            lock (_gate)
            {
                items = _entries.Where(e => e.Seq > since).ToList();
                last = _seq;
            }

            var sb = new StringBuilder();
            if (items.Count > max)
            {
                sb.AppendLine("(" + (items.Count - max) + " older events omitted)");
                items = items.Skip(items.Count - max).ToList();
            }

            foreach (Entry e in items)
            {
                sb.Append('#').Append(e.Seq.ToString(CultureInfo.InvariantCulture)).Append(' ')
                  .Append(e.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(e.Kind.PadRight(9)).Append(' ')
                  .AppendLine(e.Text);
            }

            if (items.Count == 0)
            {
                sb.AppendLine("No events since #" + since + ".");
            }

            sb.Append("last_seq=").Append(last.ToString(CultureInfo.InvariantCulture))
              .Append(" (pass since=").Append(last.ToString(CultureInfo.InvariantCulture)).Append(" to get only newer events)");
            return sb.ToString();
        }

        private sealed class Entry
        {
            public Entry(int seq, DateTime time, string kind, string text)
            {
                Seq = seq;
                Time = time;
                Kind = kind;
                Text = text;
            }

            public int Seq { get; }
            public DateTime Time { get; }
            public string Kind { get; }
            public string Text { get; }
        }
    }
}

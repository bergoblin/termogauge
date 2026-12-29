using System.Collections.Generic;
using System.Linq;

namespace TermoGauge
{
    public sealed class Alert
    {
        public string Id, Level, Title, Text, Part;   // Level: warm (keep an eye on it) or hot (act now)
        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object> { { "id", Id }, { "level", Level }, { "title", Title }, { "text", Text }, { "part", Part } };
        }
    }

    /// <summary>Turns conditions that last into alerts, so a one-second spike never bothers anyone.</summary>
    public sealed class AlertMonitor
    {
        private const int WarmAfter = 15, HotAfter = 3, ClearAfter = 8;
        private sealed class Entry { public Alert Alert; public int For, Gone; public bool Shown; }
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();

        /// <summary>Call once per second with every condition that is true right now. Returns the alerts to show, most serious first.</summary>
        public List<Alert> Update(IEnumerable<Alert> now)
        {
            var seen = new HashSet<string>();
            foreach (Alert a in now)
            {
                if (!seen.Add(a.Id)) continue;
                Entry e;
                if (!_entries.TryGetValue(a.Id, out e)) _entries[a.Id] = e = new Entry();
                e.Alert = a;
                e.Gone = 0;
                e.For++;
                if (e.For >= (a.Level == "hot" ? HotAfter : WarmAfter)) e.Shown = true;
            }
            foreach (string id in _entries.Keys.ToList())
            {
                Entry e = _entries[id];
                if (seen.Contains(id)) continue;
                if (!e.Shown || ++e.Gone >= ClearAfter) _entries.Remove(id);
            }
            return _entries.Values.Where(e => e.Shown).Select(e => e.Alert).OrderBy(a => a.Level == "hot" ? 0 : 1).ToList();
        }
    }
}

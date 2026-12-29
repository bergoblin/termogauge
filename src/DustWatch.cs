using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace TermoGauge
{
    /// <summary>
    /// Notices that the PC runs hotter than it used to with the same work, which is what dust does.
    ///
    /// No sensor sees dust. So while a part works steadily, this keeps how far it is above the motherboard, which follows the
    /// weather, apart for each amount of power and each fan speed. The first days teach what is usual; later days are compared with them.
    /// Everything stays in one small file of this PC.
    /// </summary>
    public sealed class DustWatch
    {
        public const int LearnDays = 5, LearnSamples = 12, JudgeDays = 5;
        public const float TooMuch = 6;
        private const int Window = 240, MostPlaces = 60, MostDays = 60, MostPerDay = 40;

        public sealed class Place { public List<float> Rises { get; set; } public List<string> On { get; set; } }
        public sealed class Day { public string Date { get; set; } public List<float> Extra { get; set; } }
        public sealed class Part { public Dictionary<string, Place> Places { get; set; } public List<Day> Days { get; set; } public float Best { get; set; } }
        public sealed class Memory { public Dictionary<string, Part> Parts { get; set; } public string Cleaned { get; set; } public float Before { get; set; } }

        /// <summary>One stretch of time: two halves that must look alike, or the part was not working steadily.</summary>
        private sealed class Stretch
        {
            private readonly double[,] _sum = new double[2, 4];
            private int _n;
            public bool Add(float temp, float board, float power, float rpm, out double[] mean)
            {
                int half = _n < Window / 2 ? 0 : 1;
                float[] now = { temp, board, power, rpm };
                for (int i = 0; i < 4; i++) _sum[half, i] += now[i];
                mean = null;
                if (++_n < Window) return false;
                double[] a = Enumerable.Range(0, 4).Select(i => _sum[0, i] / (Window / 2)).ToArray(), b = Enumerable.Range(0, 4).Select(i => _sum[1, i] / (Window / 2)).ToArray();
                Clear();
                mean = b;
                return Math.Abs(a[0] - b[0]) <= 2.5 && Math.Abs(a[2] - b[2]) <= 0.15 * b[2] && Math.Abs(a[3] - b[3]) <= Math.Max(80, 0.12 * b[3]);
            }
            public void Clear() { _n = 0; Array.Clear(_sum, 0, _sum.Length); }
        }

        private readonly string _file;
        private readonly Dictionary<string, Stretch> _now = new Dictionary<string, Stretch>();
        private Memory _memory;
        private volatile bool _cleaned;
        private volatile string _replacement;

        public DustWatch(string file) { _file = file; _memory = Load(file); }

        /// <summary>The notes as text, for a copy.</summary>
        public string Text { get { try { return File.Exists(_file) ? File.ReadAllText(_file) : null; } catch (IOException) { return null; } } }
        /// <summary>Takes the notes of a copy at the next reading.</summary>
        public void Replace(string text) { _replacement = text; }

        /// <summary>The person cleaned the PC. The next days show how much it helped.</summary>
        public void Cleaned() { _cleaned = true; }

        /// <summary>Call once per second. A missing value ends the stretch.</summary>
        public void Add(string id, float? temp, float? board, float? power, float? rpm, float leastPower, DateTime now)
        {
            string text = _replacement;
            if (text != null) { _replacement = null; _memory = Parse(text); Save(); }
            if (_cleaned) { _cleaned = false; Clean(now); }
            Stretch s;
            if (!_now.TryGetValue(id, out s)) _now[id] = s = new Stretch();
            if (!(temp > 0) || !(board > 0) || !(power >= leastPower) || !(rpm >= 0)) { s.Clear(); return; }
            double[] mean;
            if (s.Add(temp.Value, board.Value, power.Value, rpm.Value, out mean)) { Learn(id, mean, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); Save(); }
        }

        private void Learn(string id, double[] mean, string today)
        {
            Part part;
            if (!_memory.Parts.TryGetValue(id, out part)) _memory.Parts[id] = part = new Part { Places = new Dictionary<string, Place>(), Days = new List<Day>() };
            double band = Math.Round(Math.Log(mean[2]) / Math.Log(1.2)), middle = Math.Pow(1.2, band);
            // Brought to the middle of its band of power, so that 52 W and 60 W can be compared.
            float rise = (float)Math.Round((mean[0] - mean[1]) * middle / mean[2], 2);
            string key = band.ToString(CultureInfo.InvariantCulture) + "/" + Math.Round(mean[3] / 250).ToString(CultureInfo.InvariantCulture);
            Place place;
            if (!part.Places.TryGetValue(key, out place))
            {
                if (part.Places.Count >= MostPlaces) return;
                part.Places[key] = place = new Place { Rises = new List<float>(), On = new List<string>() };
            }
            if (!Knows(place))
            {
                if (place.Rises.Count < 200) place.Rises.Add(rise);
                if (!place.On.Contains(today)) place.On.Add(today);
                return;
            }
            Day day = part.Days.LastOrDefault();
            if (day == null || day.Date != today) { part.Days.Add(day = new Day { Date = today, Extra = new List<float>() }); if (part.Days.Count > MostDays) part.Days.RemoveAt(0); }
            if (day.Extra.Count < MostPerDay) day.Extra.Add((float)Math.Round(rise - Median(place.Rises), 2));
            float? level = Level(part);
            if (level < part.Best) part.Best = level.Value;
        }

        private static bool Knows(Place p) { return p.Rises.Count >= LearnSamples && p.On.Count >= LearnDays; }
        private static float Median(IEnumerable<float> values) { List<float> v = values.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2; }

        private static List<float> Recent(Part part) { return part.Days.Where(d => d.Extra.Count >= 2).Reverse().Take(JudgeDays).Select(d => Median(d.Extra)).ToList(); }
        /// <summary>How much hotter than usual the last days were, or null without enough of them.</summary>
        private static float? Level(Part part) { List<float> days = Recent(part); return days.Count < JudgeDays ? (float?)null : Median(days); }

        /// <summary>Degrees above the best it ever did, if most of the last days agree that it is too much. Otherwise null.</summary>
        public float? Problem(string id)
        {
            Part part;
            if (!_memory.Parts.TryGetValue(id, out part)) return null;
            float? level = Level(part);
            return level - part.Best >= TooMuch && Recent(part).Count(d => d - part.Best >= TooMuch - 1) >= JudgeDays - 1 ? level - part.Best : null;
        }

        private float? Worst() { return _memory.Parts.Values.Select(p => Level(p) - p.Best).Where(x => x.HasValue).OrderByDescending(x => x).FirstOrDefault(); }

        private void Clean(DateTime now)
        {
            _memory.Before = Worst() ?? 0;
            _memory.Cleaned = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (Part p in _memory.Parts.Values) p.Days.Clear();   // What is usual stays, to compare with it.
            Save();
        }

        public Dictionary<string, object> Describe()
        {
            float? worst = Worst();
            int learned = _memory.Parts.Values.SelectMany(p => p.Places.Values).Select(p => Math.Min(100 * p.Rises.Count / LearnSamples, 100 * p.On.Count / LearnDays)).DefaultIfEmpty(0).Max();
            return new Dictionary<string, object>
            {
                { "learned", Math.Min(100, learned) }, { "days", _memory.Parts.Values.Select(p => Recent(p).Count).DefaultIfEmpty(0).Max() }, { "needs", JudgeDays },
                { "extra", worst.HasValue ? (object)(int)Math.Round(worst.Value) : null }, { "cleaned", _memory.Cleaned }, { "before", (int)Math.Round(_memory.Before) },
                { "dusty", _memory.Parts.Keys.Any(id => Problem(id).HasValue) }
            };
        }

        // ---- The file ----

        private static bool Sane(float v) { return v > -100 && v < 200; }   // Also false for "not a number".
        private static bool IsDate(string text) { DateTime d; return DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d); }

        private static Memory Load(string file)
        {
            string text = null;
            try { if (File.Exists(file) && new FileInfo(file).Length < 1 << 20) text = File.ReadAllText(file); }
            catch (Exception ex) { Log.Write("Dust notes not read", ex); }
            return Parse(text);
        }

        /// <summary>Whatever makes sense in some notes, which may come from anywhere.</summary>
        private static Memory Parse(string text)
        {
            Memory m = null;
            try { if (text != null) m = new JavaScriptSerializer().Deserialize<Memory>(text); }
            catch (Exception ex) { Log.Write("Dust notes not understood", ex); }
            m = m ?? new Memory();
            m.Parts = (m.Parts ?? new Dictionary<string, Part>()).Where(p => p.Value != null && (p.Key == "cpu" || p.Key == "gpu")).ToDictionary(p => p.Key, p => p.Value);
            foreach (Part p in m.Parts.Values)
            {
                p.Places = (p.Places ?? new Dictionary<string, Place>()).Where(x => x.Value != null && x.Value.Rises != null && x.Value.On != null && x.Value.Rises.All(Sane) && x.Value.On.All(IsDate)).Take(MostPlaces).ToDictionary(x => x.Key, x => x.Value);
                p.Days = (p.Days ?? new List<Day>()).Where(d => d != null && IsDate(d.Date) && d.Extra != null && d.Extra.All(Sane)).Take(MostDays).ToList();
                if (!Sane(p.Best) || p.Best > 0) p.Best = 0;
            }
            if (!IsDate(m.Cleaned)) m.Cleaned = null;
            if (!Sane(m.Before)) m.Before = 0;
            return m;
        }

        private void Save()
        {
            try { SafeFile.Write(_file, new JavaScriptSerializer().Serialize(_memory)); }
            catch (Exception ex) { Log.Write("Dust notes not saved", ex); }
        }
    }
}

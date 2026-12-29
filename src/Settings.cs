using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace TermoGauge
{
    /// <summary>What the fan test measured. Speeds are RPM at 45, 75 and 100 percent.</summary>
    public sealed class Calibration
    {
        public bool Works { get; set; }
        public string Problem { get; set; }
        public int Low { get; set; }
        public int Mid { get; set; }
        public int High { get; set; }
        public int Floor { get; set; }   // Lowest percent this fan may run at. Raised if the fan ever stalls.

        /// <summary>A file can say anything. A fan is only trusted if its numbers pass the same judgment as in the test.</summary>
        public void Check()
        {
            Works = Works && Low < 20000 && High < 20000 && FanController.Judge(High, Low, Mid).Works;
            Floor = Math.Max(0, Math.Min(80, Floor));
        }
    }

    public sealed class Light
    {
        public string Mode { get; set; }   // One of LightEffects
        public string Color { get; set; }
        public int Brightness { get; set; }
        public int Speed { get; set; }     // 1 slow, 2 normal, 3 fast
        public bool ByTemperature { get; set; }   // The processor's temperature chooses the color.
        public Light Copy() { return (Light)MemberwiseClone(); }
    }

    /// <summary>How the keyboard plays an effect: rounds per second, and where a round is when the effect begins.</summary>
    public sealed class Pace
    {
        public double Turns { get; set; }
        public double Offset { get; set; }
    }

    public sealed class Profile
    {
        public int[] CpuCurve { get; set; }
        public int[] CaseCurve { get; set; }
        public Light Light { get; set; }                        // For everything that has no light of its own.
        public Dictionary<string, Light> Own { get; set; }      // By device: memory0, memory1, keyboard or the name of a connector.
    }

    /// <summary>A motherboard light connector, as the person identified it.</summary>
    public sealed class LightPart
    {
        public string Key { get; set; }
        public string Label { get; set; }   // Empty: nothing lit up.
        public bool On { get; set; }
    }

    /// <summary>What was last sent to the keyboard, which cannot tell its own colors.</summary>
    public sealed class KeyboardMemory
    {
        public bool On { get; set; }
        public string Shown { get; set; }     // The look this app applied, or null while the keyboard has its own.
        public byte[] Original { get; set; }  // Its settings before the first change.
        public byte[] Table { get; set; }
    }

    /// <summary>Everything that is remembered between runs. Lock the instance to read or change it.</summary>
    public sealed class Settings
    {
        public const string Default = "Default";
        public static readonly int[] CurveTemps = { 30, 45, 60, 75 };
        public static readonly string[] ProfileNames = { "Silent", "Gaming", "Night" };
        public const string KeyboardKey = "keyboard";
        private const long MostBytes = 1 << 20;
        private const int MostNames = 32, LongestName = 64, LongestLabel = 40;
        public static readonly string[] Coolers = { "standard", "tower", "liquid" };
        public const int MostFrontFans = 3;
        public static readonly string[] Themes = { "dark", "light", "system" };

        public string Active { get; set; }
        public Dictionary<string, Calibration> Fans { get; set; }
        public Dictionary<string, Profile> Profiles { get; set; }
        public bool LightsEnabled { get; set; }
        public List<LightPart> Lights { get; set; }
        public bool MemoryLightsAllowed { get; set; }   // Set only by the person, after seeing what was found.
        public bool AllDark { get; set; }   // Everything off for now, without touching the profiles.
        public KeyboardMemory Keyboard { get; set; }
        public Dictionary<string, Pace> Paces { get; set; }   // Learned by the person, by effect and speed: "Cycle/1".
        public Dictionary<string, string> FanNames { get; set; }   // The person's own, by fan.
        public string FrontFan { get; set; }   // The case fan whose place is the front.
        public string Cooler { get; set; }   // How the processor's cooler is drawn.
        public int? FrontFans { get; set; }   // How many the case has at the front. The board cannot count those that share a connector.
        public string Theme { get; set; }
        public string Language { get; set; }
        public bool DarkWithPc { get; set; }   // Lights go off when the PC shuts down or sleeps.
        public bool KeepRunning { get; set; }
        public bool TrayExplained { get; set; }
        public bool TourSeen { get; set; }

        public Settings()
        {
            Active = Default;
            Fans = new Dictionary<string, Calibration>();
            Profiles = new Dictionary<string, Profile>();
            Lights = new List<LightPart>();
            KeepRunning = true;
            DarkWithPc = true;
            Keyboard = new KeyboardMemory();
        }

        public static Profile Factory(string name)
        {
            switch (name)
            {
                case "Gaming": return Make(new[] { 40, 50, 70, 95 }, new[] { 35, 45, 65, 90 }, "Static", "#ff8000", 100, true);
                case "Night": return Make(new[] { 30, 32, 50, 80 }, new[] { 25, 25, 42, 70 }, "Off", "#7cc4e8", 40);
                default: return Make(new[] { 30, 36, 55, 82 }, new[] { 25, 30, 48, 72 }, "Static", "#7cc4e8", 80, true);
            }
        }

        private static Profile Make(int[] cpu, int[] box, string mode, string color, int brightness, bool byTemperature = false)
        {
            return new Profile { CpuCurve = cpu, CaseCurve = box, Light = new Light { Mode = mode, Color = color, Brightness = brightness, Speed = 2, ByTemperature = byTemperature }, Own = new Dictionary<string, Light>() };
        }

        /// <summary>Repairs anything missing or out of range, so a damaged file can never produce an unsafe curve.</summary>
        public Settings Checked()
        {
            Fans = Fans ?? new Dictionary<string, Calibration>();
            Keyboard = Keyboard ?? new KeyboardMemory();
            FanNames = (FanNames ?? new Dictionary<string, string>()).Where(n => n.Key.Length <= LongestName && !string.IsNullOrWhiteSpace(n.Value)).Take(MostNames).ToDictionary(n => n.Key, n => n.Value.Length > LongestLabel ? n.Value.Substring(0, LongestLabel) : n.Value);
            Paces = (Paces ?? new Dictionary<string, Pace>()).Where(p => p.Value != null && p.Value.Turns > 0.02 && p.Value.Turns < 5 && Math.Abs(p.Value.Offset) <= 1 && KnownPace(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            Profiles = Profiles ?? new Dictionary<string, Profile>();
            Lights = (Lights ?? new List<LightPart>()).Where(l => l != null && l.Key != null).ToList();
            foreach (string id in Fans.Keys.ToList()) if (Fans[id] == null) Fans.Remove(id); else Fans[id].Check();
            Lights = Lights.Where(l => l.Key.Length <= LongestName && (l.Label ?? "").Length <= LongestName).Take(MostNames).ToList();
            foreach (string name in Profiles.Keys.Where(n => n != Default && !ProfileNames.Contains(n)).ToList()) Profiles.Remove(name);
            foreach (string name in new[] { Default }.Concat(ProfileNames))   // Default only uses its light.
            {
                Profile p, factory = Factory(name);
                if (!Profiles.TryGetValue(name, out p) || p == null) Profiles[name] = p = factory;
                p.CpuCurve = CheckedCurve(p.CpuCurve, factory.CpuCurve, FanController.CpuFloor);
                p.CaseCurve = CheckedCurve(p.CaseCurve, factory.CaseCurve, FanController.CaseFloor);
                if (!IsGood(p.Light, null)) p.Light = factory.Light;
                Tidy(p.Light);
                p.Own = (p.Own ?? new Dictionary<string, Light>()).Where(o => o.Key.Length <= LongestName && IsGood(o.Value, o.Key)).Take(MostNames).ToDictionary(o => o.Key, o => Tidy(o.Value));
            }
            if (!ProfileNames.Contains(Active)) Active = Default;
            if (!Themes.Contains(Theme)) Theme = "dark";
            if (!Coolers.Contains(Cooler)) Cooler = Coolers[0];
            if (!(FrontFans >= 0 && FrontFans <= MostFrontFans)) FrontFans = MostFrontFans;
            if (FrontFan != null && (FrontFan.Length > LongestName || FrontFan == "")) FrontFan = null;
            if (!Texts.Languages.Contains(Language)) Language = Texts.FromWindows();
            return this;
        }

        private static bool KnownPace(string key) { int at = key.IndexOf('/'), speed; return at > 0 && int.TryParse(key.Substring(at + 1), out speed) && LightEffects.PaceOf(key.Substring(0, at), speed) != null; }

        /// <summary>The learned pace of an effect, or null.</summary>
        public Pace PaceFor(Light light) { Pace p; return Paces != null && Paces.TryGetValue(light.Mode + "/" + light.Speed, out p) ? p : null; }

        private static bool IsGood(Light l, string device)
        {
            return l != null && IsColor(l.Color) && (LightEffects.Shared.Contains(l.Mode) || (device == KeyboardKey && LightEffects.KeyboardOnly.Contains(l.Mode)));
        }

        private static Light Tidy(Light l)
        {
            l.Brightness = Math.Max(10, Math.Min(100, l.Brightness));
            l.Speed = l.Speed < 1 || l.Speed > 3 ? 2 : l.Speed;
            return l;
        }

        /// <summary>The light that a device shows now: its own, or the one for all. Call it while holding the lock.</summary>
        public Light LightFor(string device)
        {
            Profile p = Profiles[Active];
            Light l;
            if (p.Own == null || !p.Own.TryGetValue(device, out l)) l = p.Light;
            l = l.Copy();
            if (AllDark) l.Mode = "Off";
            return l;
        }

        /// <summary>Profiles, colors and options as they came. What was found out about this PC stays: the fan test, the connectors, the permission for the memory, the language.</summary>
        public void Restore()
        {
            Active = Default;
            Profiles = new Dictionary<string, Profile>();
            Paces = new Dictionary<string, Pace>();
            Theme = null;
            AllDark = false;
            DarkWithPc = KeepRunning = true;
            foreach (LightPart l in Lights) l.On = true;
            Checked();
        }

        /// <summary>Takes what a person chooses from a saved copy.</summary>
        public void TakeChoicesOf(Settings old)
        {
            Active = old.Active;
            Profiles = old.Profiles;
            Paces = old.Paces;
            Theme = old.Theme;
            AllDark = old.AllDark;
            DarkWithPc = old.DarkWithPc;
            KeepRunning = old.KeepRunning;
            Lights = old.Lights;
            Checked();
        }

        /// <summary>Whether a memory stick takes part. A single stick can be left out; before that existed there was one switch for all.</summary>
        public bool MemoryOn(int stick)
        {
            LightPart part = Lights.FirstOrDefault(l => l.Key == "memory" + stick) ?? Lights.FirstOrDefault(l => l.Key == "memory");
            return part == null || part.On;
        }

        /// <summary>A valid curve has four points, stays above the floor and never slows down as it gets hotter.</summary>
        public static int[] CheckedCurve(int[] curve, int[] fallback, int floor)
        {
            if (curve == null || curve.Length != CurveTemps.Length) return (int[])fallback.Clone();
            var result = new int[curve.Length];
            int last = floor;
            for (int i = 0; i < curve.Length; i++) result[i] = last = Math.Max(last, Math.Min(100, curve[i]));
            return result;
        }

        public static bool IsColor(string text)
        {
            return text != null && System.Text.RegularExpressions.Regex.IsMatch(text, "^#[0-9a-fA-F]{6}$");
        }

        public static Settings Load(string file)
        {
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length < MostBytes) return (new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(file)) ?? new Settings()).Checked();
            }
            catch (Exception ex) { Log.Write("Settings not read, defaults are used", ex); }
            return new Settings { Cooler = Coolers[0] }.Checked();
        }

        /// <summary>The fan test is about the PC and not about a person, so a second person does not have to repeat it.</summary>
        public void ShareFans(string folder)
        {
            string file = Path.Combine(folder, "fans.json");
            try
            {
                SafeFile.Protect(folder);
                var json = new JavaScriptSerializer();
                lock (this)
                {
                    if (Fans.Count == 0 && File.Exists(file)) Fans = json.Deserialize<Dictionary<string, Calibration>>(File.ReadAllText(file)) ?? Fans;
                    else if (Fans.Count > 0) SafeFile.Write(file, json.Serialize(Fans));
                    Checked();
                }
            }
            catch (Exception ex) { Log.Write("Fan test not shared", ex); }
        }

        public void Save(string file)
        {
            try
            {
                SafeFile.Write(file, new JavaScriptSerializer().Serialize(this));
            }
            catch (Exception ex) { Log.Write("Settings not saved", ex); }
        }
    }
}

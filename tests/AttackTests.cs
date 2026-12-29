using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using TermoGauge;

/// <summary>Files and messages made to do harm, and the dust watch over simulated months.</summary>
static class AttackTests
{
    static readonly string Box = Path.Combine(Path.GetTempPath(), "attack-" + Guid.NewGuid());
    static string At(string name) { return Path.Combine(Box, name); }
    static void Link(string from, string to) { Process.Start(new ProcessStartInfo("/bin/ln", "-s \"" + to + "\" \"" + from + "\"") { UseShellExecute = false }).WaitForExit(); }

    static bool Safe(Settings s)
    {
        return s.Profiles.Values.All(p => p.CpuCurve.Length == 4 && p.CaseCurve.Length == 4 && p.CpuCurve.All(v => v >= FanController.CpuFloor && v <= 100) && p.CaseCurve.All(v => v >= FanController.CaseFloor && v <= 100)
                && p.Own.Count <= 32 && p.Own.Values.Concat(new[] { p.Light }).All(l => Settings.IsColor(l.Color) && l.Brightness >= 10 && l.Brightness <= 100 && l.Speed >= 1 && l.Speed <= 3))
            && s.Profiles.ContainsKey(s.Active) && s.Fans.Values.All(f => f.Floor >= 0 && f.Floor <= 80 && (!f.Works || FanController.Judge(f.High, f.Low, f.Mid).Works)) && s.Lights.Count <= 32;
    }

    public static void Run(Action<string, bool> check)
    {
        Directory.CreateDirectory(Box);
        var random = new Random(7);

        // ---- Settings
        string file = At("settings.json"), whole; var good = new Settings().Checked(); good.Fans["a"] = new Calibration { Works = true, High = 2000, Mid = 1500, Low = 1000 }; good.Lights.Add(new LightPart { Key = "D_LED1", Label = "Front fans", On = true });
        good.Save(file); whole = File.ReadAllText(file);
        bool safe = true; string[] bits = { "null", "-1", "99999999999", "1e400", "\"\"", "[]", "{}", "true", "NaN", "\"../../x\"", "\"<script>\"", "[[[[[[", "\u0000" };
        for (int i = 0; i < 4000 && safe; i++)
        {
            char[] c = whole.ToCharArray(); string t;
            if (i % 2 == 0) { for (int j = 0; j < 1 + i % 9; j++) c[random.Next(c.Length)] = (char)random.Next(32, 127); t = new string(c); }
            else { int from = whole.IndexOf(':', random.Next(whole.Length / 2)); int to = whole.IndexOfAny(new[] { ',', '}' }, from + 1); t = whole.Substring(0, from + 1) + bits[random.Next(bits.Length)] + whole.Substring(to); }
            File.WriteAllText(file, t);
            try { Settings w = Settings.Load(file); safe = Safe(w); if (!safe) Console.WriteLine("     " + new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(w)); } catch (Exception ex) { Console.WriteLine(ex); safe = false; }
        }
        check("Attack: 4000 damaged settings files never give an unsafe curve or a crash", safe);

        // ---- Copies
        Action<string> wrong = text => File.WriteAllText(At("copy.json"), text);
        Func<string, string> refusal = text => { wrong(text); try { SettingsCopy.Read(At("copy.json")); return null; } catch (InvalidDataException ex) { return ex.Message; } };
        Func<Settings> mine = () => { var s = new Settings().Checked(); s.Active = "Gaming"; s.Language = "es"; s.LightsEnabled = true; s.MemoryLightsAllowed = true; s.FanNames["a"] = "Tower"; s.Paces["Cycle/1"] = new Pace { Turns = 0.16, Offset = -0.3 }; s.Profiles["Gaming"].CpuCurve[1] = 77; s.Fans["a"] = new Calibration { Works = true, High = 2000, Mid = 1500, Low = 1000 }; s.Lights.Add(new LightPart { Key = "D_LED1", Label = "Front fans", On = true }); s.Keyboard.On = true; return s; };
        string copied = SettingsCopy.Write(mine(), "{}", "B550M"); wrong(copied);
        var clean = new Settings().Checked(); bool same = SettingsCopy.Read(At("copy.json")).ApplyTo(clean, "B550M", false);
        check("Copy: after reinstalling Windows everything comes back", same && clean.Active == "Gaming" && clean.Language == "es" && clean.LightsEnabled && clean.MemoryLightsAllowed && clean.Keyboard.On && clean.FanNames["a"] == "Tower" && clean.Profiles["Gaming"].CpuCurve[1] == 77 && clean.Fans["a"].Works && clean.Lights[0].Label == "Front fans");
        var hers = new Settings().Checked(); hers.Language = "pt"; hers.Active = "Night"; SettingsCopy.Read(At("copy.json")).ApplyTo(hers, "B550M", true);
        check("Copy: another person can take the fan test and connectors alone", hers.Fans["a"].Works && hers.Lights.Count == 1 && hers.Paces.Count == 1 && hers.Active == "Night" && hers.Language == "pt" && !hers.LightsEnabled && hers.Profiles["Gaming"].CpuCurve[1] == 50);
        var other = new Settings().Checked(); other.Lights.Add(new LightPart { Key = "LED_C1", Label = "Own" }); bool elsewhere = SettingsCopy.Read(At("copy.json")).ApplyTo(other, "X870", false);
        check("Copy: another motherboard takes the choices, never the fan test", !elsewhere && other.Active == "Gaming" && other.Fans.Count == 0 && !other.MemoryLightsAllowed && other.Lights.Single().Label == "Own" && !new SettingsCopy { Settings = mine(), Board = "" }.ApplyTo(new Settings().Checked(), "", false));
        check("Copy: what is not a copy is refused", new[] { "", "null", "[]", "{", "{}", whole, "\u0001\u0002", copied.Replace("termogauge-settings", "x") }.All(t => refusal(t) == "That file is not a copy of TermoGauge.") && refusal(new string(' ', 5 << 20)) != null && refusal(copied.Replace("\"Version\":1", "\"Version\":2")).Contains("newer"));
        bool sound = true;
        for (int i = 0; i < 3000 && sound; i++)
        {
            char[] c = copied.ToCharArray(); for (int j = 0; j < 1 + i % 6; j++) c[random.Next(c.Length)] = (char)random.Next(32, 127);
            wrong(new string(c)); var s = new Settings().Checked();
            try { SettingsCopy.Read(At("copy.json")).ApplyTo(s, "B550M", false); } catch (InvalidDataException) { } catch (Exception ex) { Console.WriteLine(ex); sound = false; }
            sound &= Safe(s);
        }
        check("Attack: 3000 damaged copies never give an unsafe curve or a crash", sound);
        File.WriteAllText(file, new string('[', 200000)); check("Attack: endless nesting is survived", Safe(Settings.Load(file)));
        using (var big = new FileStream(file, FileMode.Create)) big.SetLength(300L << 20); long before = GC.GetTotalMemory(true); check("Attack: a huge file is not read", Safe(Settings.Load(file)) && GC.GetTotalMemory(false) - before < 20 << 20);
        var liar = new Settings(); liar.Fans["x"] = new Calibration { Works = true, High = 0, Low = 0, Mid = 0, Floor = -50 }; liar.Checked(); check("Attack: a fan is not trusted because a file says so", !liar.Fans["x"].Works && liar.Fans["x"].Floor == 0);
        var many = new Settings().Checked(); for (int i = 0; i < 5000; i++) many.Profiles["Default"].Own["x" + i] = new Light { Mode = "Static", Color = "#ffffff" }; many.Checked(); check("Attack: names cannot pile up", many.Profiles["Default"].Own.Count == 32);

        // ---- Links planted to make an administrator overwrite something
        File.WriteAllText(At("victim.txt"), "untouched"); Link(At("trap.json"), At("victim.txt")); new Settings().Checked().Save(At("trap.json"));
        Directory.CreateDirectory(At("victims")); Link(At("folder"), At("victims")); new Settings().Checked().Save(Path.Combine(At("folder"), "settings.json"));
        Link(At("early.json.tmp"), At("victim.txt")); new Settings().Checked().Save(At("early.json"));
        check("Attack: nothing is written through a link", File.ReadAllText(At("victim.txt")) == "untouched" && !Directory.EnumerateFileSystemEntries(At("victims")).Any());
        bool refused = false; try { SafeFile.Protect(At("folder")); } catch (IOException) { refused = true; } check("Attack: a linked shared folder is refused", refused);

        // ---- The keyboard
        check("Attack: only the three light commands exist", Enumerable.Range(0, 256).Count(c => { var r = new byte[520]; r[0] = 9; r[1] = (byte)c; return S98.IsAllowed(r); }) == 3 && !S98.IsAllowed(null));

        // ---- Dust
        Func<DustWatch, DateTime, float, float, DateTime> work = (w, day, extra, season) =>
        {
            for (int stretch = 0; stretch < 4; stretch++) for (int t = 0; t < 240; t++)
                w.Add("cpu", 30 + season + 0.6f * 58 + extra + (float)Math.Sin(t) * 0.8f, 30 + season, 58 + t % 5, 1500 + t % 40, 25, day.AddSeconds(stretch * 240 + t));
            return day.AddDays(1);
        };
        Func<DustWatch, string, object> tell = (w, name) => w.Describe()[name];
        string notes = At("dust.json"); var dust = new DustWatch(notes); var now = new DateTime(2027, 1, 4);
        for (int i = 0; i < 3; i++) now = work(dust, now, 0, 0);
        check("Dust: at first it only learns", (int)tell(dust, "learned") == 60 && dust.Problem("cpu") == null);
        for (int i = 0; i < 12; i++) now = work(dust, now, 0, 0);
        check("Dust: a clean PC is no problem", (int)tell(dust, "learned") == 100 && (int)tell(dust, "extra") == 0 && dust.Problem("cpu") == null);
        for (int i = 0; i < 20; i++) now = work(dust, now, 1, 9);
        check("Dust: a hot summer is not dust", dust.Problem("cpu") == null);
        dust = new DustWatch(notes); now = work(dust, now, 15, 0); check("Dust: one odd day is not dust", dust.Problem("cpu") == null);
        for (int i = 0; i < 6; i++) now = work(dust, now, 8, 0);
        check("Dust: a PC that runs hotter for days is noticed, also after a restart", dust.Problem("cpu") >= 7 && (bool)tell(dust, "dusty") && dust.Problem("gpu") == null);
        dust.Cleaned(); now = work(dust, now, 1, 0); check("Dust: after cleaning the notice goes", dust.Problem("cpu") == null && (int)tell(dust, "before") >= 7);
        for (int i = 0; i < 6; i++) now = work(dust, now, 1, 0); check("Dust: and it shows how much it helped", (int)tell(dust, "extra") == 1 && !(bool)tell(dust, "dusty"));
        var uneven = new DustWatch(At("uneven.json")); for (int i = 0; i < 20000; i++) uneven.Add("cpu", 55 + 15 * (float)Math.Sin(i / 90.0), 30, 50 + 24 * (float)Math.Sin(i / 70.0), 1000, 25, now.AddSeconds(i)); check("Dust: uneven work teaches nothing", (int)tell(uneven, "learned") == 0);
        whole = File.ReadAllText(notes); safe = true;
        for (int i = 0; i < 1500 && safe; i++)
        {
            char[] c = whole.ToCharArray(); for (int j = 0; j < 1 + i % 6; j++) c[random.Next(c.Length)] = (char)random.Next(32, 127); File.WriteAllText(At("d.json"), new string(c));
            try { var w = new DustWatch(At("d.json")); w.Describe(); w.Problem("cpu"); if (i % 50 == 0) work(w, now, 0, 0); } catch (Exception ex) { Console.WriteLine(ex); safe = false; }
        }
        check("Attack: 1500 damaged dust files are survived", safe && new FileInfo(notes).Length < 20000);
        Directory.Delete(Box, true);
    }
}

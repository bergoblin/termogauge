using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using TermoGauge;

/// <summary>Two Trident Z sticks in slots 2 and 3, next to the chips that must never be touched.</summary>
class SimBus : ISmBus
{
    public class Ene { public byte At = 0x77, Slot; public ushort Pointer; public Dictionary<ushort, byte> R = new Dictionary<ushort, byte>(); public int Wanted = -1; }
    public List<Ene> Sticks = new List<Ene>(); public static List<string> Touched = new List<string>(); public static int ValueWrites, Saves; public bool NoBlocks; public static int Open;
    public SimBus(string version = "DIMM_LED-0103", int leds = 5)
    {
        Open++;
        foreach (byte slot in new byte[] { 2, 3 }) { var e = new Ene { Slot = slot }; for (int i = 0; i < version.Length; i++) e.R[(ushort)(0x1000 + i)] = (byte)version[i]; e.R[0x1C02] = (byte)leds; Sticks.Add(e); }
    }
    IEnumerable<Ene> On(byte a) { lock (Touched) Touched.Add(a.ToString("X2")); if (a < 0x70 || a > 0x77) throw new Exception("Forbidden address " + a.ToString("X2")); return Sticks.Where(s => s.At == a).ToList(); }
    public int ReadByte(byte a) { return On(a).Any() ? 0 : -1; }
    public int ReadData(byte a, byte c) { Ene e = On(a).FirstOrDefault(); if (e == null) return -1; if (c >= 0xA0 && c < 0xB0) return c - 0xA0; byte v; return c == 0x81 && e.R.TryGetValue(e.Pointer, out v) ? v : 0; }
    public int WriteWord(byte a, byte c, ushort v) { var l = On(a); foreach (Ene e in l) e.Pointer = (ushort)((v << 8) | (v >> 8)); return l.Any() ? 0 : -1; }
    void Put(Ene e, byte v)
    {
        ValueWrites++; if (e.Pointer == 0x80A0 && v == 0xAA) Saves++;
        if (e.Pointer == 0x80F8) e.Wanted = v; else if (e.Pointer == 0x80F9) { if (e.Wanted == e.Slot) e.At = (byte)(v >> 1); } else e.R[e.Pointer] = v;
        e.Pointer++;
    }
    public int WriteData(byte a, byte c, byte v) { var l = On(a).ToList(); if (c != 1) throw new Exception("command"); foreach (Ene e in l) Put(e, v); return l.Any() ? 0 : -1; }
    public int WriteBlock(byte a, byte c, byte[] d) { if (NoBlocks) return -1; var l = On(a).ToList(); foreach (Ene e in l) foreach (byte v in d) Put(e, v); return l.Any() ? 0 : -1; }
    public Dictionary<int, int> Warm = new Dictionary<int, int>(); public static List<string> Asked = new List<string>();
    public int ReadThermometer(byte a, byte r) { if (!MemoryThermometers.MayRead(a, r)) throw new Exception("Forbidden thermometer"); lock (Asked) Asked.Add(a.ToString("X2")); int v; return !Warm.TryGetValue(a, out v) ? -1 : r == 6 ? 0x104A : v; }
    public void Dispose() { }
}

/// <summary>An IT5702 that keeps what each strip and connector shows.</summary>
class SimChip : IReportChannel
{
    public byte[] Last; public string Name = "IT5702-GIGABYTE V2.0.10.0"; public Dictionary<byte, byte[]> Strips = new Dictionary<byte, byte[]>(); public Dictionary<int, int> Pending = new Dictionary<int, int>(), Single = new Dictionary<int, int>(); public int Mode, Count; public List<byte> Commands = new List<byte>();
    public void Send(byte[] r)
    {
        Count++; Last = r; Commands.Add(r[1]);
        if (r[1] == 0x32) Mode = r[2];
        if (r[1] == 0x58 || r[1] == 0x59) { byte[] s; if (!Strips.TryGetValue(r[1], out s)) Strips[r[1]] = s = new byte[96]; Array.Copy(r, 5, s, r[2] | r[3] << 8, r[4]); }
        if (r[1] >= 0x20 && r[1] < 0x28 && r[11] == 1) Pending[r[1] - 0x20] = r[14] | r[15] << 8 | r[16] << 16;
        if (r[1] == 0x28) foreach (var p in Pending.ToList()) if ((r[2] & 1 << p.Key) != 0) { Single[p.Key] = p.Value; Pending.Remove(p.Key); }
    }
    public byte[] Receive() { var r = new byte[64]; r[0] = 0xCC; System.Text.Encoding.ASCII.GetBytes(Name).CopyTo(r, 12); r[44] = 2; r[45] = 0; r[46] = 1; r[48] = 0; r[49] = 1; r[50] = 2; return r; }
    public void Dispose() { }
}

static class LightTests
{
    public static void Run(Action<string, bool> check)
    {
        bool safe = true;
        Func<ILightDevice, int[], int[][]> all = (d, c) => d.Zones.Select((_, z) => Enumerable.Repeat(c[Math.Min(z, c.Length - 1)], d.Lights(z)).ToArray()).ToArray();
        for (int a = 0; a < 256; a++) foreach (ushort r in new ushort[] { 0x8000, 0x800E, 0x800F, 0x8020, 0x8021, 0x80A0, 0x80F8, 0x80F9, 0x1C02, 0x0000 }) for (int v = 0; v < 256; v++)
            if (MemoryLights.MayWrite((byte)a, r, (byte)v) && (a < 0x70 || a > 0x77 || r == 0x800F || r == 0x8021 || r == 0x1C02 || r == 0 || (r == 0x80A0 && v != 1) || (r == 0x80F9 && (v < 0xE0 || v > 0xEC)))) safe = false;
        check("Memory: a thermometer can only be read, and nothing near it", Enumerable.Range(0, 256).All(a => Enumerable.Range(0, 256).All(r => MemoryThermometers.MayRead((byte)a, (byte)r) == (a >= 0x18 && a <= 0x1B && (r == 5 || r == 6)))) && Enumerable.Range(0x18, 4).All(a => !MemoryLights.IsLightAddress((byte)a)));
        var warmBus = new SimBus(); check("Memory: sticks without a thermometer say so", MemoryThermometers.Read(warmBus).Count == 0); warmBus.Warm[0x19] = 0xC000 | (39 * 16 + 4); warmBus.Warm[0x1B] = 0x1FF0; var warmth = MemoryThermometers.Read(warmBus); check("Memory: a thermometer is understood and nonsense is not", warmth.Count == 1 && warmth["A2"] == 39.2f);
        check("Memory: no rule allows a data chip, a save or an unknown register", safe);
        check("Board: saving, calibration and strip length are never sent", new byte[] { 0x5E, 0x47, 0x33, 0x34, 0x3C, 0x90 }.All(c => !GigabyteLights.IsAllowed(c)));

        var bus = new SimBus(); var seen = MemoryLights.Look(bus);
        check("Memory: looking recognizes the sticks and writes no value", seen.Count == 1 && seen[0].Ok && seen[0].Version == "DIMM_LED-0103" && seen[0].Leds == 5 && SimBus.ValueWrites == 0);
        MemoryLights m = MemoryLights.Open(bus);
        check("Memory: each stick gets its own address, as OpenRGB does", m.Count == 2 && bus.Sticks.Select(s => (int)s.At).SequenceEqual(new[] { 0x72, 0x73 }));
        check("Memory: opening again after OpenRGB changes nothing", MemoryLights.Open(bus).Count == 2 && bus.Sticks[0].At == 0x72);
        m.Begin(); m.Show(all(m, new[] { 0x102030 }));
        Func<SimBus.Ene, int, byte> led = (e, i) => e.R[(ushort)(0x8000 + i)];
        check("Memory: every light gets the color in the chip's order", bus.Sticks.All(e => Enumerable.Range(0, 5).All(i => led(e, i * 3) == 0x10 && led(e, i * 3 + 1) == 0x30 && led(e, i * 3 + 2) == 0x20) && e.R[0x8020] == 1));
        int writes = SimBus.ValueWrites; m.Show(all(m, new[] { 0x102030 })); check("Memory: the same color is not sent twice", SimBus.ValueWrites == writes);
        bus.NoBlocks = true; m.Show(all(m, new[] { 0xAABBCC })); check("Memory: works without block writes", led(bus.Sticks[1], 12) == 0xAA && led(bus.Sticks[1], 13) == 0xCC && led(bus.Sticks[1], 14) == 0xBB);
        bus.NoBlocks = false; writes = SimBus.ValueWrites; var different = all(m, new[] { 0xAABBCC }); different[1][4] = 0x010203; m.Show(different);
        check("Memory: one light of one stick can change alone", led(bus.Sticks[1], 12) == 1 && led(bus.Sticks[0], 12) == 0xAA && SimBus.ValueWrites == writes + 3);
        m.End(new int[2]); check("Memory: its own effect comes back", bus.Sticks.All(e => e.R[0x8020] == 0));
        bool refused = false; writes = SimBus.ValueWrites; try { MemoryLights.Open(new SimBus("AUDA0-E6K5-0101")); } catch (System.IO.IOException) { refused = true; }
        check("Memory: an unknown controller is left alone", refused && SimBus.ValueWrites == writes);

        var chip = new SimChip(); var g = new GigabyteLights(chip); g.Begin(); g.Show(all(g, new[] { 0x112233, 0x112233, 0xFF0000, 0, 0 }));
        check("Board: strips use the order stored in the board", chip.Mode == 3 && Enumerable.Range(0, 32).All(i => chip.Strips[0x58].Skip(i * 3).Take(3).SequenceEqual(new byte[] { 0x22, 0x11, 0x33 }) && chip.Strips[0x59].Skip(i * 3).Take(3).SequenceEqual(new byte[] { 0x33, 0x22, 0x11 })));
        check("Board: a simple connector gets its color", chip.Single[1] == 0xFF0000);
        int count = chip.Count; g.Show(all(g, new[] { 0x112233, 0x112233, 0xFF0000, 0, 0 })); check("Board: the same color is not sent twice", chip.Count == count);
        var ring = all(g, new[] { 0, 0, 0, 0, 0 }); ring[0][1] = 0xFFFFFF; g.Show(ring); check("Board: a strip repeats after each fan", Enumerable.Range(0, 32).All(i => (chip.Strips[0x58][i * 3] == 0xFF) == (i % 8 == 1)));
        refused = false; try { new GigabyteLights(new SimChip { Name = "IT8297BX" }); } catch (System.IO.IOException) { refused = true; } check("Board: another controller is refused", refused);

        // The whole thing together.
        chip = new SimChip(); bus = new SimBus(); SimBus.ValueWrites = 0; bool rival = false, asleep = false, throw_ = false; int looks = 0, restarts = 0; Dictionary<string, object> state = null;
        var set = new Settings().Checked(); set.Lights.Add(new LightPart { Key = "D_LED1", Label = "Front fans", On = true }); set.Checked();
        set.Profiles["Default"].Light = new Light { Mode = "Static", Color = "#ff0000", Brightness = 100 };
        var l = new LightingController(set, x => state = x, () => { looks++; if (asleep) throw_ = true; return asleep ? null : new GigabyteLights(chip); }, () => bus, () => rival, () => { restarts++; asleep = false; }); l.SetTemperature(50); l.Start(); Thread.Sleep(1500);
        var found = (List<object>)state["memoryFound"];
        check("Lights: at first everything is only read", found.Count == 1 && (bool)((Dictionary<string, object>)found[0])["ok"] && SimBus.ValueWrites == 0 && chip.Commands.All(c => c == 0x60));
        set.LightsEnabled = true; l.Nudge(); Thread.Sleep(800);
        check("Lights: the board follows, memory waits for permission", chip.Strips[0x58][1] == 0xFF && chip.Strips[0x59].All(b => b == 0) && SimBus.ValueWrites == 0);
        set.MemoryLightsAllowed = true; l.Refresh(); Thread.Sleep(1500);
        check("Lights: with permission memory joins", (int)state["memory"] == 2 && led(bus.Sticks[0], 0) == 0xFF && led(bus.Sticks[0], 1) == 0);
        l.Find("D_LED2"); Thread.Sleep(900); check("Lights: finding lights one connector only", chip.Strips[0x59].Any(b => b > 0) && chip.Strips[0x58].All(b => b == 0) && led(bus.Sticks[0], 0) == 0); l.Find(null); Thread.Sleep(900);
        set.Profiles["Default"].Light.Mode = "Breathing"; l.Nudge(); int frames = chip.Count; Thread.Sleep(2500); check("Lights: breathing is smooth", chip.Count - frames > 40);
        set.Profiles["Default"].Light.Mode = "Static"; set.Profiles["Default"].Own["memory1"] = new Light { Mode = "Static", Color = "#0000ff", Brightness = 100, Speed = 2 }; l.Nudge(); Thread.Sleep(500);
        check("Lights: one stick keeps its own color", led(bus.Sticks[0], 0) == 0xFF && led(bus.Sticks[1], 0) == 0 && led(bus.Sticks[1], 1) == 0xFF && chip.Strips[0x58][1] == 0xFF);
        set.Lights.Add(new LightPart { Key = "memory0", Label = "Memory 1", On = false }); l.Nudge(); Thread.Sleep(500); check("Lights: one stick can be left out", led(bus.Sticks[0], 0) == 0 && led(bus.Sticks[1], 1) == 0xFF);
        set.Lights.RemoveAll(x => x.Key == "memory0"); set.Profiles["Default"].Own.Clear();
        foreach (string mode in LightEffects.Shared) for (double at = 0; at < 14; at += 0.37) for (int speed = 1; speed < 4; speed++) for (int i = 0; i < 8; i++)
        { int c = LightEffects.At(new Light { Mode = mode, Color = "#ffffff", Brightness = 100, Speed = speed }, 55, at, i, 8); if (c < 0 || c > 0xFFFFFF) safe = false; }
        check("Effects: every color is valid", safe);
        int warm = LightEffects.At(new Light { Mode = "Static", Color = "#f2a65a", Brightness = 100 }, null, 0, 0, 1), pure = LightEffects.At(new Light { Mode = "Static", Color = "#ff0000", Brightness = 100 }, null, 0, 0, 1);
        check("Effects: amber is not washed out and pure colors stay", (warm >> 16) > 2 * ((warm >> 8) & 255) && (warm & 255) < 30 && pure == 0xFF0000);
        foreach (string mode in new[] { "Cycle", "Rainbow", "Breathing", "Comet", "Scanner" })
        {
            var lit = new Light { Mode = mode, Color = "#ff0000", Brightness = 100, Speed = 1 }; var p = new Pace { Turns = 0.2, Offset = -0.4 };
            check("Pace: " + mode + " has its mark on the learned moment", (LightEffects.At(lit, null, 2, 0, 8, p) >> 16) > 250 && LightEffects.At(lit, null, 2, 0, 8, p) == LightEffects.At(lit, null, 7, 0, 8, p) && LightEffects.At(lit, null, 2, 0, 8, p) != LightEffects.At(lit, null, 4.2, 0, 8, p));
        }
        Func<string, float, int> warmAt = (mode, t) => LightEffects.At(new Light { Mode = mode, Color = "#0000ff", Brightness = 100, Speed = 1, ByTemperature = true }, t, 0, 0, 8);
        check("Effects: the temperature colors those that take a color, and no other", warmAt("Comet", 80) >> 16 > 200 && warmAt("Comet", 35) >> 16 < 60 && warmAt("Rainbow", 80) == warmAt("Rainbow", 35) && warmAt("Off", 80) == 0);
        string strange = System.IO.Path.GetTempFileName(); System.IO.File.WriteAllText(strange, "{\"FrontFans\":9,\"Profiles\":{\"Gaming\":{\"Light\":{\"Mode\":\"Nonsense\",\"Color\":\"#ffffff\"}}}}"); Settings mended = Settings.Load(strange);
        var plain = Settings.Load("/nowhere/none.json"); var drawn = new Settings { Cooler = "x", FrontFan = new string('a', 99), FrontFans = -1 }.Checked(); check("Settings: a new PC starts with the standard cooler and three front fans", plain.Cooler == "standard" && plain.FrontFans == 3 && drawn.Cooler == "standard" && drawn.FrontFan == null && drawn.FrontFans == 3 && new Settings { FrontFans = 0 }.Checked().FrontFans == 0);
        check("Settings: what is unknown becomes a usual value", mended.FrontFans == 3 && mended.Profiles["Gaming"].Light.Mode == "Static");
        var changed = new Settings().Checked(); changed.Active = "Night"; changed.Fans["f"] = new Calibration { Works = true, High = 2000, Mid = 1500, Low = 1000 }; changed.Lights.Add(new LightPart { Key = "D_LED1", Label = "Front fans" }); changed.Profiles["Gaming"].CpuCurve[1] = 99; changed.Language = "pt"; changed.KeepRunning = false;
        var fresh = new System.Web.Script.Serialization.JavaScriptSerializer(); var old = fresh.Deserialize<Settings>(fresh.Serialize(changed)); changed.Restore();
        check("Settings: restoring keeps what was found out about the PC", changed.Active == "Default" && changed.KeepRunning && changed.Profiles["Gaming"].CpuCurve[1] == 50 && changed.Fans["f"].Works && changed.Lights[0].Label == "Front fans" && changed.Language == "pt");
        changed.TakeChoicesOf(old); check("Settings: a copy brings the choices back", changed.Active == "Night" && !changed.KeepRunning && changed.Profiles["Gaming"].CpuCurve[1] == 99);
        var taught = new Settings(); taught.Paces = new Dictionary<string, Pace> { { "Cycle/1", new Pace { Turns = 0.16, Offset = -0.3 } }, { "Cycle/9", new Pace { Turns = 1 } }, { "Static/1", new Pace { Turns = 1 } }, { "Comet/2", new Pace { Turns = 900 } }, { "x", null } };
        string kept = System.IO.Path.GetTempFileName(); taught.Checked().Save(kept); taught = Settings.Load(kept);
        check("Pace: what was learned is kept and nonsense is not", taught.Paces.Keys.Single() == "Cycle/1" && taught.PaceFor(new Light { Mode = "Cycle", Speed = 1 }).Turns == 0.16 && taught.PaceFor(new Light { Mode = "Cycle", Speed = 2 }) == null);
        string busy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "busy" + Guid.NewGuid()); System.IO.Directory.CreateDirectory(busy);   // A folder in the way stands for a file that is held.
        new Thread(() => { Thread.Sleep(150); System.IO.Directory.Delete(busy); }).Start(); set.Save(busy); check("Settings: a file that is busy for a moment is saved anyway", System.IO.File.Exists(busy) && Settings.Load(busy).LightsEnabled);
        set.Profiles["Default"].Light.Mode = "Rainbow"; l.Nudge(); Thread.Sleep(500); check("Lights: rainbow colors differ along a fan", chip.Strips[0x58].Take(24).Distinct().Count() > 6);
        var odd = new Settings(); odd.Profiles["Default"] = new Profile { Light = new Light { Mode = "Ripple", Color = "#ffffff" }, Own = new Dictionary<string, Light> { { "keyboard", new Light { Mode = "Ripple", Color = "#ffffff" } }, { "memory0", new Light { Mode = "Ripple", Color = "#ffffff" } }, { "x", null } } }; odd.Checked();
        check("Settings: keyboard effects stay with the keyboard", odd.Profiles["Default"].Light.Mode == "Static" && odd.Profiles["Default"].Light.ByTemperature && odd.Profiles["Default"].Own.Keys.Single() == "keyboard" && odd.Profiles["Default"].Own["keyboard"].Speed == 2);
        set.Profiles["Default"].Light = new Light { Mode = "Breathing", Color = "#ff0000", Brightness = 100, Speed = 2 };
        set.AllDark = true; l.Nudge(); Thread.Sleep(500); check("Lights: all off means dark", chip.Strips[0x58].All(b => b == 0) && led(bus.Sticks[1], 0) == 0); set.AllDark = false; l.Nudge(); Thread.Sleep(300);
        rival = true; Thread.Sleep(4500); count = chip.Count; writes = SimBus.ValueWrites; Thread.Sleep(1500); check("Lights: stands aside while OpenRGB is open", (bool)state["rival"] && chip.Count == count && SimBus.ValueWrites == writes);
        rival = false; Thread.Sleep(4500); check("Lights: returns when OpenRGB closes", chip.Count > count && (int)state["memory"] == 2);
        l.GoDark(1500); check("Lights: they go dark with the PC", chip.Strips[0x58].All(b => b == 0) && bus.Sticks.All(e => Enumerable.Range(0, 15).All(i => led(e, i) == 0) && e.R[0x8020] == 1));
        count = chip.Count; Thread.Sleep(1300); check("Lights: and stay so", chip.Count == count);
        l.Paused = false; Thread.Sleep(1500); check("Lights: and come back when it wakes up", chip.Strips[0x58].Any(b => b > 0));
        l.GoDark(1500); asleep = true; l.Paused = false; Thread.Sleep(1500); check("Wake: a board that is late is reported", (bool)state["boardMissing"] && (int)state["memory"] == 2 && throw_);
        looks = 0; Thread.Sleep(4000); check("Wake: and restarted when it does not answer", looks >= 1 && restarts == 1); Thread.Sleep(3500); check("Wake: its color comes back by itself", chip.Strips[0x58].Any(b => b > 0) && !(bool)state["boardMissing"]);
        set.Profiles["Default"].Light = new Light { Mode = "Static", Color = "#ff0000", Brightness = 100, Speed = 2 }; l.GoDark(1500); l.Paused = false; Thread.Sleep(1500);
        foreach (var e in bus.Sticks) for (int i = 0; i < 15; i++) e.R[(ushort)(0x8000 + i)] = 0; chip.Strips[0x58] = new byte[96]; Thread.Sleep(5500);
        check("Wake: devices that start over get their color again", led(bus.Sticks[0], 0) == 0xFF && chip.Strips[0x58][1] == 0xFF);
        l.GoDark(1500); asleep = true; l.Paused = false; Thread.Sleep(9000); check("Wake: every sleep gets its own restart", restarts == 2 && !(bool)state["boardMissing"]);
        l.Dispose(); check("Lights: closing leaves the color on the case and frees the memory", chip.Strips[0x58][1] == 0xFF && bus.Sticks.All(e => e.R[0x8020] == 0));
        check("Memory: nothing outside 0x70 to 0x77 was ever addressed, and nothing was saved", SimBus.Touched.All(a => a[0] == '7' && a[1] <= '7') && SimBus.Saves == 0);
    }
}

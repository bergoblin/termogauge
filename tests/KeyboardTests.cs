using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using TermoGauge;

/// <summary>An S98 that answers like the real one and keeps what it is sent.</summary>
class SimKeyboard : IKeyboardPort
{
    public static byte[] Settings = Fresh(); public static byte[] Table = new byte[420]; public static List<byte> Writes = new List<byte>(); public static bool Forgetful, CutOff; public static int Opened;
    byte[] _answer = new byte[520];
    public static byte[] Fresh() { var s = Enumerable.Range(0, 128).Select(i => (byte)(i * 7)).ToArray(); s[5] = 0; s[9] = 1; s[10] = 19; s[126] = 90; s[127] = 165; return s; }
    public SimKeyboard() { Opened++; }
    public event Action<byte[]> Input;
    public void SetFeature(byte[] r)
    {
        if (r.Length != 520 || r[0] != 9) throw new Exception("shape");
        if (r[1] == 132) { _answer = (byte[])r.Clone(); Settings.CopyTo(_answer, 8); return; }
        if (CutOff) { Settings = r.Skip(8).Take(128).ToArray(); throw new System.IO.IOException("asleep"); }
        Writes.Add(r[1]); int n = r[6] | r[7] << 8;
        if (r[1] == 4 && !Forgetful) Settings = r.Skip(8).Take(n).ToArray();
        if (r[1] == 10) Table = r.Skip(8).Take(n).ToArray();
        if (Input != null) Input(new byte[] { 9, 0, 6, 0, 1 });
    }
    public void GetFeature(byte[] b) { _answer.CopyTo(b, 0); }
    public void Dispose() { }
}

static class KeyboardTests
{
    public static void Run(Action<string, bool> check)
    {
        byte[] before = SimKeyboard.Fresh(), table;
        byte[] next = KeyboardLights.Build(before, KeyboardLights.FactoryTable(), new Light { Mode = "Static", Color = "#804000", Brightness = 50 }, out table);
        var changed = Enumerable.Range(0, 128).Where(i => next[i] != before[i]).ToArray();
        check("Keyboard: one color changes only light bytes", changed.SequenceEqual(new[] { 9, 10, 58, 59 }) && next[10] == 1 && next[58] == 10 && (next[59] & 15) == 0);
        check("Keyboard: the color goes out at full strength", table.Skip(21).Take(3).SequenceEqual(new byte[] { 255, 54, 0 }) && table.Length == 420);
        next = KeyboardLights.Build(before, KeyboardLights.FactoryTable(), new Light { Mode = "Wave", Color = "#ff0000", Brightness = 100, Speed = 1 }, out table);
        check("Keyboard: a wave is its stream in one color", next[10] == 11 && next[79] == 0x10 && table.Skip(231).Take(3).SequenceEqual(new byte[] { 255, 0, 0 }));
        next = KeyboardLights.Build(before, KeyboardLights.FactoryTable(), new Light { Mode = "Off", Color = "#ffffff", Brightness = 50 }, out table);
        check("Keyboard: off needs no colors", table == null && next[10] == 0 && next[9] == 0);
        check("Keyboard: only known commands pass", S98.IsAllowed(S98.Request(4, new byte[128], 128)) && !S98.IsAllowed(S98.Request(5, null, 0)) && !S98.IsAllowed(S98.Request(0xf0, null, 0)) && !S98.IsAllowed(new byte[3]));

        var s = new Settings().Checked(); int? here = null; var sent = new List<string>(); string owner = System.IO.Path.GetTempFileName(); System.IO.File.WriteAllText(owner, Environment.UserName); int saves = 0; bool down = false;
        var k = new KeyboardService(s, (t, d) => { lock (sent) { sent.Add(t); } }, () => saves++, () => here, () => new SimKeyboard(), () => down, owner);
        k.Start(); Thread.Sleep(1200); here = 555; Thread.Sleep(2500);
        check("Keyboard: plugging in is noticed and changes nothing", sent.Contains("keyboard") && SimKeyboard.Writes.Count == 0);
        s.LightsEnabled = true; s.Keyboard.On = true; s.Profiles["Default"].Light = new Light { Mode = "Static", Color = "#ff0000", Brightness = 100 }; k.Nudge(); Thread.Sleep(3500);
        check("Keyboard: the shared color arrives, once", SimKeyboard.Settings[10] == 1 && SimKeyboard.Settings[9] == 0 && SimKeyboard.Writes.SequenceEqual(new byte[] { 10, 4 }) && s.Keyboard.Original.SequenceEqual(before));
        Thread.Sleep(3000); check("Keyboard: nothing is written while nothing changes", SimKeyboard.Writes.Count == 2);
        for (int i = 0; i < 8; i++) { s.Profiles["Default"].Light = new Light { Mode = "Static", Color = "#0000f" + i, Brightness = 100 }; k.Nudge(); Thread.Sleep(200); }
        Thread.Sleep(3200); check("Keyboard: quick changes end in one write", SimKeyboard.Writes.Count(w => w == 10) == 2);
        down = true; int count = SimKeyboard.Writes.Count; s.Profiles["Default"].Light = new Light { Mode = "Static", Color = "#00ff00", Brightness = 100 }; k.Nudge(); Thread.Sleep(5000);
        check("Keyboard: nothing is stored while a key is down", SimKeyboard.Writes.Count == count);
        down = false; Thread.Sleep(5500);
        check("Keyboard: the change arrives once the key is up", SimKeyboard.Writes.Skip(count).SequenceEqual(new byte[] { 10 }));
        SimKeyboard.Settings[10] = 10; Thread.Sleep(3000); k.Nudge(); Thread.Sleep(1500); check("Keyboard: choosing again undoes an effect set with its Fn keys", SimKeyboard.Settings[10] == 1);
        count = SimKeyboard.Writes.Count; k.Nudge(); Thread.Sleep(1500); check("Keyboard: choosing the same again stores nothing", SimKeyboard.Writes.Count == count);
        s.Profiles["Default"].Light = new Light { Mode = "Static", ByTemperature = true, Color = "#ff0000", Brightness = 100, Speed = 2 }; k.SetTemperature(58); k.Nudge(); Thread.Sleep(1500);
        check("Keyboard: following the temperature uses its color and arrives soon", SimKeyboard.Settings[10] == 1 && s.Keyboard.Shown == "1#4cc9b0100/2");
        s.Profiles["Default"].Light.Mode = "Rainbow"; k.Nudge(); Thread.Sleep(1500); check("Keyboard: an effect with its own colors ignores the temperature", s.Keyboard.Shown == "11#ff0000100/2");
        s.Profiles["Default"].Light.Mode = "Breathing"; k.Nudge(); Thread.Sleep(1500); check("Keyboard: an effect can wear the color of the temperature", s.Keyboard.Shown == "2#4cc9b0100/2"); s.Profiles["Default"].Light.Mode = "Static"; k.Nudge(); Thread.Sleep(1500);
        count = SimKeyboard.Writes.Count; k.SetTemperature(90); Thread.Sleep(3000);
        check("Keyboard: a short peak stores nothing", SimKeyboard.Writes.Count == count);
        var steps = new TemperatureSteps(); steps.Set(50); int at = 0, changes = 0;
        for (; at < 14; at++) if (steps.Follow(80, at)) changes++;
        check("Steps: a change has to last", changes == 0); 
        for (; at < 20; at++) if (steps.Follow(80, at)) changes++;
        check("Steps: then it follows", changes == 1 && steps.Step == 3);
        for (; at < 190; at++) if (steps.Follow(40, at)) changes++;
        check("Steps: changes are spaced out", changes == 1);
        for (; at < 86000; at++) if (steps.Follow(at / 400 % 2 == 0 ? 80 : 40, at)) changes++;
        check("Steps: a day has a limit", changes == TemperatureSteps.MostPerDay);
        steps = new TemperatureSteps(); steps.Set(67); changes = 0; for (at = 0; at < 9000; at++) if (steps.Follow(at / 300 % 2 == 0 ? 66 : 69, at)) changes++;
        check("Steps: wavering at a border changes nothing", changes == 0);
        check("Heat: a demanding game is amber and only the limit is red", LightEffects.StepColor(40) == 0x4fa8e0 && LightEffects.StepColor(60) == 0x4cc9b0 && LightEffects.StepColor(75) == 0xf2b045 && LightEffects.StepColor(85) == 0xee5a3b && LightEffects.StepColor(20) == LightEffects.StepColor(40) && LightEffects.StepColor(110) == LightEffects.StepColor(85));
        k.GoDark(2000); check("Keyboard: goes dark with the PC", SimKeyboard.Settings[10] == 0); k.Paused = false; k.Nudge(); Thread.Sleep(2500); check("Keyboard: its light comes back", SimKeyboard.Settings[10] == 1);
        SimKeyboard.CutOff = true; k.GoDark(2000); SimKeyboard.CutOff = false; check("Keyboard: sleep cuts it short after it went dark", SimKeyboard.Settings[10] == 0); k.Paused = false; Thread.Sleep(3000); check("Keyboard: its light still comes back", SimKeyboard.Settings[10] == 1);
        System.IO.File.WriteAllText(owner, "someone else"); count = SimKeyboard.Writes.Count; k.Nudge(); Thread.Sleep(2500); check("Keyboard: after another person it shows this one's light", SimKeyboard.Writes.Count > count && System.IO.File.ReadAllText(owner) == Environment.UserName);
        s.Keyboard.On = false; k.Nudge(); Thread.Sleep(3500);
        check("Keyboard: switching off gives its own look back", SimKeyboard.Settings.SequenceEqual(before) && s.Keyboard.Shown == null);
        s.Keyboard.On = true; SimKeyboard.Forgetful = true; k.Nudge(); SimKeyboard.Writes.Clear(); Thread.Sleep(8000);
        check("Keyboard: a refused change is not repeated forever", SimKeyboard.Writes.Count(w => w == 4) <= 3 && s.Keyboard.Shown == null);
        k.Dispose(); SimKeyboard.Forgetful = false;
        string file = System.IO.Path.GetTempFileName(); s.Keyboard.Table = KeyboardLights.FactoryTable(); s.Keyboard.Original = before; s.Save(file);
        check("Keyboard: its memory survives a restart", Settings.Load(file).Keyboard.Table.SequenceEqual(s.Keyboard.Table) && Settings.Load(file).Keyboard.Original.SequenceEqual(before));
    }
}

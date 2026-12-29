using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TermoGauge;

/// <summary>A fan with inertia. The BIOS runs it at 40 percent.</summary>
class SimFan : IFanPort
{
    public string Id { get; set; } public string Name { get; set; } public bool IsCpu { get; set; }
    public float Rpm { get; set; }
    public int Max = 2000, StallBelow = 0; public int? Command; public bool Deaf, Dead; public int Releases;
    public List<int> Sent = new List<int>();
    public void Set(int p) { Command = p; Sent.Add(p); }
    public void Release() { Command = null; Releases++; }
    public void Step() { int p = Deaf || Command == null ? 40 : Command.Value; float goal = Dead || p < StallBelow ? 0 : Max * p / 100f; Rpm += (goal - Rpm) * 0.6f; if (Rpm < 30 && goal == 0) Rpm = 0; }
}

static class ControlTests
{
    class Rig
    {
        public Settings S = new Settings().Checked(); public SimFan Cpu = new SimFan { Id = "c", Name = "CPU cooler", IsCpu = true, Rpm = 800 }, Box = new SimFan { Id = "b", Name = "Case fans", Max = 1200, Rpm = 480 };
        public List<IFanPort> Ports; public FanController F; public bool Engaged; public int Saves;
        public Rig() { Ports = new List<IFanPort> { Cpu, Box }; F = new FanController(S, e => Engaged = e, () => Saves++); }
        public void Run(int seconds, float? cpu, float? gpu = 40) { for (int i = 0; i < seconds; i++) { Cpu.Step(); Box.Step(); F.Tick(Ports, cpu, gpu); } }
        public Rig Tested() { F.RequestTest(); Run(35, 45); return this; }
        public Dictionary<string, object> Fan(int i) { return (Dictionary<string, object>)((List<object>)F.Describe(Ports)["fans"])[i]; }
    }

    public static void Run(Action<string, bool> check)
    {
        var r = new Rig(); r.S.Active = "Silent"; r.Run(20, 50);
        check("An untested fan is never touched", r.Cpu.Sent.Count == 0 && !r.Engaged);

        r = new Rig().Tested();
        check("The test accepts fans that obey", r.S.Fans["c"].Works && r.S.Fans["b"].Works && r.Saves == 1);
        check("The test ends with the BIOS in charge", r.Cpu.Command == null && r.Box.Command == null && !r.Engaged);
        check("The test never goes below 45 percent", r.Cpu.Sent.Min() == 45);

        r = new Rig(); r.Cpu.Deaf = true; r.Tested();
        check("The test rejects a fan that ignores commands", !r.S.Fans["c"].Works && r.S.Fans["c"].Problem == "ignored" && r.S.Fans["b"].Works);
        r = new Rig(); r.Cpu.StallBelow = 60; r.Tested();
        check("The test rejects a fan that stalls at 45 percent", r.S.Fans["c"].Problem == "stalls");
        r = new Rig(); r.F.RequestTest(); r.Run(12, 45); r.Run(1, 82);
        check("The test stops if the processor gets hot", !r.F.Testing && r.Cpu.Command == null && r.S.Fans.Count == 0);
        r = new Rig(); r.F.RequestTest(); r.Run(2, 75);
        check("The test refuses to start on a busy processor", !r.F.Testing && r.Cpu.Sent.Count == 0);
        r = new Rig(); r.F.RequestTest(); r.Run(5, 45); r.F.CancelTest(); r.Run(1, 45);
        check("The test can be stopped", !r.F.Testing && r.Cpu.Command == null);

        r = new Rig().Tested(); r.S.Active = "Silent"; r.Run(60, 45);
        check("The curve is followed", r.Cpu.Command == 36 && r.Box.Command == 30 && r.Engaged);
        r.Run(1, 86); check("85 degrees means full speed at once", r.Cpu.Command == 100 && r.Box.Command == 100);
        r.Run(5, 50); check("Speed comes down gently", r.Cpu.Command >= 88);
        r.Run(60, 45, 91); check("A hot graphics card drives the case fans too", r.Box.Command == 100);
        r.Run(60, 45); r.Run(3, null); check("A short gap keeps the speed", r.Cpu.Command == 36);
        r.Run(4, null); check("Without a temperature the BIOS takes over", r.Cpu.Command == null && r.Box.Command == null && !r.Engaged && (bool)r.F.Describe(r.Ports)["sensorLost"]);
        r.Run(8, 45); check("Control returns with the temperature", r.Engaged);
        r.F.Paused = true; r.Run(1, 45); check("Sleep gives the fans back", !r.Engaged && r.Cpu.Command == null);
        r.F.Paused = false; r.Run(30, 45); check("Waking up takes them again", r.Engaged);
        r.S.Active = "Default"; r.Run(1, 45); check("Default gives the fans back", !r.Engaged && r.Cpu.Command == null);

        r = new Rig().Tested(); r.S.Active = "Silent"; r.Run(60, 45); r.Cpu.Dead = true; r.Run(40, 45);
        check("A dead fan raises a fault and goes to the BIOS", (string)r.Fan(0)["fault"] == "stopped" && r.Cpu.Command == null && r.Box.Command != null);
        r = new Rig().Tested(); r.S.Active = "Night"; r.Box.StallBelow = 30; r.Run(90, 40);
        check("A stalled fan is pushed and gets a higher floor", r.Fan(1)["fault"] == null && r.S.Fans["b"].Floor >= 30 && r.Box.Rpm > 0);
        r = new Rig().Tested(); r.S.Active = "Gaming"; r.Run(60, 60); r.Cpu.Deaf = true; r.Run(60, 60);
        check("A fan that stops obeying goes to the BIOS", (string)r.Fan(0)["fault"] == "ignored" && r.Cpu.Command == null);
        r = new Rig().Tested(); r.S.Active = "Silent"; bool calm = true;
        var random = new Random(1); for (int i = 0; i < 3000; i++) { r.Run(1, 40 + (float)random.NextDouble() * 40, 40 + (float)random.NextDouble() * 30); calm &= r.Fan(0)["fault"] == null && r.Fan(1)["fault"] == null; }
        check("An hour of jumpy load causes no false alarm", calm && r.Engaged);

        var bad = new Settings { Active = "Hack" }; bad.Profiles["Silent"] = new Profile { CpuCurve = new[] { 90, 10, -5, 400 }, CaseCurve = new[] { 1 } };
        bad.Checked(); check("A damaged file is repaired", bad.Active == "Default" && bad.Profiles["Silent"].CpuCurve.SequenceEqual(new[] { 90, 90, 90, 100 }) && bad.Profiles["Silent"].CaseCurve.Length == 4 && bad.Profiles["Night"].Light.Mode == "Off");
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "/settings.json"); r.S.Save(file); r.S.Save(file); Settings again = Settings.Load(file);
        check("Settings survive a restart", again.Active == "Silent" && again.Fans["c"].High == r.S.Fans["c"].High && again.Profiles["Gaming"].CpuCurve[3] == 95);
        File.WriteAllText(file, "{broken"); check("An unreadable file falls back to defaults", Settings.Load(file).Active == "Default");
        for (int i = 0, last = 0; i < 100; i++) { int v = FanController.SpeedAt(new[] { 30, 40, 60, 80 }, i); if (v < last) check("Curve never drops", false); last = v; }

        var m = new AlertMonitor(); Func<string, int, int> feed = (level, n) => { int c = 0; for (int i = 0; i < n; i++) c = m.Update(level == null ? new Alert[0] : new[] { new Alert { Id = "x", Level = level } }).Count; return c; };
        check("A two-second spike is not an alert", feed("hot", 2) == 0 && feed(null, 1) == 0);
        check("Lasting heat is an alert, and it lingers briefly", feed("hot", 3) == 1 && feed(null, 7) == 1 && feed(null, 1) == 0);
        check("Mild warmth waits longer", feed("warm", 14) == 0 && feed("warm", 1) == 1);

        KeyboardTests.Run(check);

        LightTests.Run(check);
    }
}

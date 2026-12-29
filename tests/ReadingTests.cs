using System;
using System.Collections.Generic;
using System.Linq;
using LibreHardwareMonitor.Hardware;
using TermoGauge;

class FakeSensor : ISensor
{
    public FakeSensor(IHardware h, SensorType t, int i, string n, float? v) { Hardware = h; SensorType = t; Index = i; Name = n; Value = v; }
    readonly FakeControl control = new FakeControl();
    public IControl Control { get { return SensorType == SensorType.Control ? control : null; } }
    public IHardware Hardware { get; set; }
    public Identifier Identifier { get { return new Identifier(Hardware.Identifier, SensorType.ToString().ToLower(), Index.ToString()); } }
    public int Index { get; set; }
    public bool IsDefaultHidden { get { return false; } }
    public float? Max { get { return null; } }
    public float? Min { get { return null; } }
    public string Name { get; set; }
    public IReadOnlyList<IParameter> Parameters { get { return null; } }
    public SensorType SensorType { get; set; }
    public float? Value { get; set; }
    public IEnumerable<SensorValue> Values { get { return null; } }
    public TimeSpan ValuesTimeWindow { get; set; }
    public void ResetMin() { } public void ResetMax() { } public void ClearValues() { }
    public void Accept(IVisitor v) { } public void Traverse(IVisitor v) { }
}
class FakeControl : IControl
{
    public static int Touched;
    public void SetDefault() { Touched++; } public void SetSoftware(float v) { Touched++; }
    public ControlMode ControlMode { get { return ControlMode.Undefined; } } public Identifier Identifier { get { return null; } }
    public float MaxSoftwareValue { get { return 100; } } public float MinSoftwareValue { get { return 0; } } public ISensor Sensor { get { return null; } } public float SoftwareValue { get { return 0; } }
}
class FakeHardware : IHardware
{
    public FakeHardware(HardwareType t, string n, string id) { HardwareType = t; Name = n; Identifier = new Identifier(id); SubHardware = new IHardware[0]; }
    public List<ISensor> List = new List<ISensor>();
    public FakeHardware Add(SensorType t, int i, string n, float? v) { List.Add(new FakeSensor(this, t, i, n, v)); return this; }
    public string GetReport() { return ""; } public void Update() { }
    public HardwareType HardwareType { get; set; } public Identifier Identifier { get; set; } public string Name { get; set; }
    public IHardware Parent { get { return null; } }
    public ISensor[] Sensors { get { return List.ToArray(); } }
    public IHardware[] SubHardware { get; set; }
    public IDictionary<string, string> Properties { get { return null; } }
    public event SensorEventHandler SensorAdded { add { } remove { } }
    public event SensorEventHandler SensorRemoved { add { } remove { } }
    public void Accept(IVisitor v) { } public void Traverse(IVisitor v) { }
}
class Tests
{
    static int failures;
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "ok   " : "FAIL ") + name); if (!ok) failures++; }
    static int Main()
    {
        var cpu = new FakeHardware(HardwareType.Cpu, "CPU", "cpu").Add(SensorType.Temperature, 2, "Core (Tctl/Tdie)", 52.34f).Add(SensorType.Load, 0, "CPU Total", 9).Add(SensorType.Power, 0, "Package", 31);
        var igpu = new FakeHardware(HardwareType.GpuAmd, "Integrated", "igpu");
        var gpu = new FakeHardware(HardwareType.GpuAmd, "RX 9060", "gpu").Add(SensorType.Temperature, 0, "GPU Core", 47).Add(SensorType.Temperature, 1, "GPU Hot Spot", 55).Add(SensorType.Fan, 0, "GPU Fan", 0);
        var chip = new FakeHardware(HardwareType.SuperIO, "ITE", "lpc")
            .Add(SensorType.Fan, 0, "Fan #1", 900).Add(SensorType.Fan, 1, "Fan #2", 0).Add(SensorType.Fan, 2, "Fan #3", null)
            .Add(SensorType.Control, 0, "Fan Control #1", 41.96f)
            .Add(SensorType.Temperature, 0, "Temperature #1", 36).Add(SensorType.Temperature, 1, "Temperature #2", -55).Add(SensorType.Temperature, 2, "Temperature #3", 127);
        var board = new FakeHardware(HardwareType.Motherboard, "Gigabyte B550M DS3H AC R2", "motherboard") { SubHardware = new IHardware[] { chip } };
        chip.Add(SensorType.Temperature, 3, "Temperature #4", 22).Add(SensorType.Temperature, 5, "Temperature #6", 46);
        var ssd = new FakeHardware(HardwareType.Storage, "KINGSTON SNV2S1000G", "nvme").Add(SensorType.Temperature, 0, "Composite Temperature", 45).Add(SensorType.Temperature, 2, "Temperature #2", 73.9f)
            .Add(SensorType.Temperature, 10, "Warning Temperature", 76).Add(SensorType.Data, 3, "Total Space", 1000.2f);
        var all = new List<IHardware> { board, cpu, igpu, gpu, ssd };
        var controller = new FanController(new Settings().Checked(), _ => { }, () => { });
        var service = new SensorService(_ => { }, controller, System.IO.Path.GetTempFileName());
        var r = service.BuildReading(all);
        Func<string, Dictionary<string, object>> group = k => (Dictionary<string, object>)r[k];
        Func<string, List<Dictionary<string, object>>> list = k => ((List<object>)r[k]).Cast<Dictionary<string, object>>().ToList();
        Func<string, string> rows = title => string.Join(",", ((List<Dictionary<string, object>>)list("details").First(d => (string)d["title"] == title)["rows"]).Select(x => (string)x["name"]));
        Check("CPU temperature is rounded", (float?)group("cpu")["temp"] == 52.3f);
        Check("The card with a temperature wins", (float?)group("gpu")["temp"] == 47);
        Check("Spinning and GPU fans are listed", list("fans").Count == 2);
        Check("Fan gets the board's name", (string)list("fans")[0]["name"] == "CPU cooler");
        Check("Silent headers are counted", (int)r["idleHeaders"] == 2);
        Check("Unused and impossible board probes are dropped", rows("Motherboard") == "System,Chipset");
        Check("Drive uses its composite temperature and limit", (float?)list("drives")[0]["value"] == 45 && (float?)list("drives")[0]["warning"] == 76);
        Check("Drive details keep the internal sensor", rows("Kingston 1 TB") == "Temperature,Internal sensor 2,Warning limit");
        Check("Drive names", SensorService.DriveName("SAMSUNG MZAL4512HBLU-00BL2", 512.1f) == "Samsung 512 GB" && SensorService.DriveName("WD Blue", 2000.4f) == "WD Blue" && SensorService.DriveName("CT500P3", 500) == "CT500P3");
        Check("Other boards keep the library's names", BoardNames.Fan("MSI X", 0, "Fan #1") == "Fan #1" && BoardNames.Temperature("MSI X", 3, "Temperature #4") == "Temperature #4");
        ((FakeSensor)chip.List[0]).Value = 0;
        r = service.BuildReading(all);
        Check("A fan that stops stays visible", ((List<object>)r["fans"]).Count == 2);
        Check("No hardware at all is handled", service.BuildReading(new List<IHardware>()).ContainsKey("fans"));
        Check("Names are shortened", SensorService.ShortName("AMD Radeon RX 9060") == "RX 9060" && SensorService.ShortName("AMD Ryzen 5 5500") == "Ryzen 5 5500" && SensorService.ShortName("NVIDIA GeForce RTX 4070") == "RTX 4070" && SensorService.ShortName("Intel(R) Core(TM) i5-12400") == "Core i5-12400" && SensorService.ShortName(null) == "");
        Check("G.Skill is recognized", SystemInfo.MemoryMaker("Unknown", "F4-3000C16-8GTZR") == "G.Skill ");
        Check("Board placeholder is recognized", SystemInfo.IsPlaceholder("x.x") && !SystemInfo.IsPlaceholder("1.0"));
        string json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(r);
        service.Finish(r);
        Check("Reading serializes with invariant decimals", json.Contains("52.3"));
        Func<string, float?> peak = id => (float?)((List<object>)r["temps"]).Cast<Dictionary<string, object>>().First(x => (string)x["id"] == id)["peak"];
        gpu.Add(SensorType.Temperature, 2, "GPU Memory", 96); r = service.BuildReading(all); service.Finish(r); float before = ((FakeSensor)gpu.List[0]).Value.Value;
        ((FakeSensor)gpu.List[0]).Value = 71; r = service.BuildReading(all); service.Finish(r); ((FakeSensor)gpu.List[0]).Value = before; r = service.BuildReading(all); service.Finish(r);
        Check("The highest temperature is remembered", peak("gpu") == 71 && (float?)group("gpu")["temp"] == before && (float?)group("gpu")["memoryPeak"] == 96);
        for (int i = 0; i < 16; i++) { r = service.BuildReading(all); service.Finish(r); }
        Check("Warm graphics memory is an alert", ((List<object>)r["alerts"]).Cast<Dictionary<string, object>>().Any(x => (string)x["id"] == "gpu/memory" && (string)x["level"] == "warm"));
        service.ResetPeaks(); r = service.BuildReading(all); service.Finish(r); Check("And forgotten when asked", peak("gpu") == before);
        ((FakeSensor)gpu.List[0]).Value = 78;
        for (int i = 0; i < 4; i++) { r = service.BuildReading(all); service.Finish(r); }
        Check("A warm card with resting fans is an alert", ((List<object>)r["alerts"]).Cast<Dictionary<string, object>>().Any(x => (string)x["id"] == "gpu/fans"));
        controller.ReleaseAll(new List<IFanPort>());
        Check("Reading alone never touches fan control", FakeControl.Touched == 0);
        Check("The connector with a control is offered", ((List<object>)((Dictionary<string, object>)r["control"])["fans"]).Count == 1);
        Check("Memory slots are read", SlotReport.MemorySlot("P0 CHANNEL A", "DIMM 1") == "A2" && SlotReport.MemorySlot("P0 CHANNEL B", "DIMM 0") == "B1" && SlotReport.MemorySlot("BANK 0", "DIMM 1") == null && SlotReport.MemorySlot(null, null) == null);
        Func<int, int, Dictionary<string, string>> two = (a, b) => SlotReport.DriveSlots("B550M DS3H AC R2", new[] { new KeyValuePair<string, int>("K", a), new KeyValuePair<string, int>("S", b) });
        Check("SSD slots come from their lanes", two(4, 2)["K"] == "M2A" && two(2, 4)["K"] == "M2B" && two(4, 4).Count == 0 && two(5, 1).Count == 0 && SlotReport.DriveSlots("Other", new[] { new KeyValuePair<string, int>("K", 4), new KeyValuePair<string, int>("S", 2) }).Count == 0);
        Check("A drive in the list keeps its model", ((List<object>)r["temps"]).Cast<Dictionary<string, object>>().Where(x => ((string)x["part"]).StartsWith("partDrive")).All(x => x.ContainsKey("model")));
        ControlTests.Run(Check);
        AttackTests.Run(Check);
        return failures;
    }
}

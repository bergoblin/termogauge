using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace TermoGauge
{
    /// <summary>
    /// Reads the sensors and runs the fan controller on one background thread.
    /// That thread is the only one that uses the hardware library.
    /// </summary>
    public sealed class SensorService : IDisposable
    {
        private const int IntervalMs = 1000;
        private const int DriveEveryTicks = 30;   // Drives change slowly and SMART reads are comparatively slow.

        private readonly Action<Dictionary<string, object>> _onReading;
        private readonly FanController _controller;
        public readonly DustWatch Dust;
        private readonly AlertMonitor _alerts = new AlertMonitor();
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly HashSet<string> _seenSpinning = new HashSet<string>();
        private readonly Dictionary<string, FanPort> _ports = new Dictionary<string, FanPort>();
        private readonly List<string> _portOrder = new List<string>();
        private Thread _thread;
        private const float DustCpuWatts = 25, DustGpuWatts = 45;   // With less there is little heat to compare.
        private readonly Dictionary<string, float> _peaks = new Dictionary<string, float>();
        private DateTime _peaksSince = DateTime.UtcNow;
        private volatile bool _resetPeaks;

        /// <summary>Forgets the highest temperatures, to measure from now on.</summary>
        public void ResetPeaks() { _resetPeaks = true; }

        private float? Peak(string id, float? value)
        {
            float old;
            bool known = _peaks.TryGetValue(id, out old);
            if (value.HasValue && (!known || value.Value > old)) { _peaks[id] = old = value.Value; known = true; }
            return known ? old : (float?)null;
        }

        public SensorService(Action<Dictionary<string, object>> onReading, FanController controller, string dustFile)
        {
            Dust = new DustWatch(dustFile);
            _onReading = onReading;
            _controller = controller;
        }

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Sensors" };
            _thread.Start();
        }

        public void Dispose()
        {
            _stop.Set();
            if (_thread != null) _thread.Join(10000);
        }

        private sealed class FanPort : IFanPort
        {
            private readonly ISensor _fan, _control;
            public FanPort(ISensor fan, ISensor control, string name, bool cpu) { _fan = fan; _control = control; Name = name; IsCpu = cpu; }
            public string Id { get { return _fan.Identifier.ToString(); } }
            public string Name { get; private set; }
            public bool IsCpu { get; private set; }
            public float Rpm { get { return _fan.Value ?? 0; } }
            public void Set(int percent) { _control.Control.SetSoftware(Math.Max(FanController.CaseFloor, Math.Min(100, percent))); }
            public void Release() { _control.Control.SetDefault(); }
        }

        private IList<IFanPort> Ports { get { return _portOrder.Select(id => (IFanPort)_ports[id]).ToList(); } }

        private void Run()
        {
            Computer computer = null;
            try
            {
                computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMotherboardEnabled = true,
                    IsStorageEnabled = true,
                    IsMemoryEnabled = false   // Would use the SMBus, which RGB software also uses for the RAM lights.
                };
                computer.Open();

                int tick = 0, failures = 0;
                do
                {
                    try
                    {
                        List<IHardware> hardware = computer.Hardware.ToList();
                        foreach (IHardware h in hardware) Update(h, tick);
                        Dictionary<string, object> reading = BuildReading(hardware);
                        _controller.Tick(Ports, Temp(reading, "cpu"), Temp(reading, "gpu"));
                        Finish(reading);
                        _onReading(reading);
                        failures = 0;
                        if (tick == 8) WriteReport(hardware);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Sensor reading failed", ex);
                        // Without readings the app is blind, so the BIOS takes the fans back.
                        if (++failures >= 3) TryRelease();
                        _onReading(Failure(ex));
                    }
                    tick++;
                } while (!_stop.WaitOne(IntervalMs));
            }
            catch (Exception ex)
            {
                Log.Write("Sensors could not start", ex);
                _onReading(Failure(ex));
            }
            finally
            {
                TryRelease();
                if (computer != null)
                {
                    try { computer.Close(); } catch (Exception ex) { Log.Write("Sensors did not close cleanly", ex); }
                }
            }
        }

        private void TryRelease()
        {
            try { _controller.ReleaseAll(Ports); } catch (Exception ex) { Log.Write("Fans were not released", ex); }
        }

        private static float? Temp(Dictionary<string, object> reading, string part)
        {
            object group;
            return reading.TryGetValue(part, out group) ? (float?)((Dictionary<string, object>)group)["temp"] : null;
        }

        /// <summary>Adds the main temperatures with their status, the fan control state and the alerts.</summary>
        public void Finish(Dictionary<string, object> reading)
        {
            var temps = new List<object>();
            var conditions = new List<Alert>();
            AddTemp(temps, conditions, "cpu", "partCpu", "CPU", Temp(reading, "cpu"), 100, 80, 85, "Check that its cooler spins and is free of dust.");
            AddTemp(temps, conditions, "gpu", "partGpu", "GPU", Temp(reading, "gpu"), 100, 80, 90, "Check that its fans spin and that the case has airflow.");
            object found;
            var card = reading.TryGetValue("gpu", out found) ? (Dictionary<string, object>)found : null;
            float? memory = card == null ? null : (float?)card["memory"];
            if (memory >= 95) conditions.Add(Make("gpu/memory", memory >= 105 ? "hot" : "warm", "Graphics card memory is " + (memory >= 105 ? "too hot" : "warm"), "It is at " + (int)memory + " °C. Check that its fans spin and that the case has airflow.", "partGpu"));
            int n = 0;
            foreach (Dictionary<string, object> d in (List<object>)reading["drives"])
            {
                float limit = (float?)d["warning"] ?? 70;   // The drive states its own limit; 70 is used if it does not.
                string part = "partDrive" + n++;
                AddTemp(temps, conditions, (string)d["id"], part, (string)d["name"], (float?)d["value"], limit, limit - 10, limit, "Improve the airflow around it or add a heatsink.");
                var added = temps.LastOrDefault() as Dictionary<string, object>;
                if (added != null && Equals(added["id"], d["id"])) { added["model"] = d["model"]; added["facts"] = d["facts"]; }
                float? inner = (float?)d["inner"], life = (float?)d["life"];
                if (inner >= limit) conditions.Add(Make(d["id"] + "/inner", "warm", d["name"] + " has a hot spot", "An internal sensor reads " + (int)inner + " °C and the drive's limit is " + (int)limit + " °C.", part));
                if (life <= 10) conditions.Add(Make(d["id"] + "/life", "hot", d["name"] + " is wearing out", "It reports " + (int)life + "% of its life left. Back up your files.", part));
            }
            foreach (Dictionary<string, object> b in (List<object>)reading["board"])
            {
                float value = (float)b["value"];
                bool power = ((string)b["name"]).Contains("power stage");
                int warm = power ? 90 : 75, hot = power ? 105 : 90;
                if (value >= warm) conditions.Add(Make("board/" + b["name"], value >= hot ? "hot" : "warm", b["name"] + " is " + (value >= hot ? "too hot" : "warm"), "This motherboard sensor reads " + (int)value + " °C.", "partBoard"));
            }

            // Graphics cards rest their fans while cool, so 0 RPM only matters once the card is warm.
            float? gpuTemp = Temp(reading, "gpu");
            List<Dictionary<string, object>> gpuFans = ((List<object>)reading["fans"]).Cast<Dictionary<string, object>>().Where(f => (string)f["source"] == "gpu").ToList();
            if (gpuTemp >= 75 && gpuFans.Count > 0 && gpuFans.All(f => !((float?)f["value"] > 0)))
                conditions.Add(Make("gpu/fans", "hot", "Graphics card fans are not spinning", "The card is at " + (int)gpuTemp + " °C and its fans report 0 RPM. Close the game and check them.", "partGpu"));

            Dictionary<string, object> control = _controller.Describe(Ports);
            if (!_controller.Testing)
                foreach (Dictionary<string, object> f in (List<object>)control["fans"])
                {
                    string part = (bool)f["cpu"] ? "partCpu" : "partFront", fault = (string)f["fault"], id = (string)f["id"];
                    // A BIOS may stop case fans on purpose while the PC is cool.
                    bool should = (bool)f["cpu"] || f["percent"] != null || Temp(reading, "cpu") >= 60;
                    if ((int)f["rpm"] <= 0 && should)
                        conditions.Add(Make(id + "/stopped", "hot", f["name"] + ": no rotation", "It was spinning and now reports 0 RPM. Check its cable and that nothing blocks it.", part));
                    else if (fault == "stopped")
                        conditions.Add(Make(id + "/stalled", "warm", f["name"] + " stopped for a moment", "The BIOS is controlling it now. Check it and run the fan test again.", part));
                    else if (fault == "ignored")
                        conditions.Add(Make(id + "/ignored", "warm", f["name"] + ": not obeying", "Its speed does not match what was requested, so the BIOS is controlling it. Run the fan test again.", part));
                }
            if ((bool)control["sensorLost"]) conditions.Add(Make("sensor", "hot", "No processor temperature", "The BIOS is controlling the fans until the reading comes back.", "partCpu"));

            if (_resetPeaks) { _resetPeaks = false; _peaks.Clear(); _peaksSince = DateTime.UtcNow; }
            foreach (Dictionary<string, object> t in temps) t["peak"] = Peak((string)t["id"], (float?)t["value"]);
            if (card != null) card["memoryPeak"] = Peak("gpu/memory", (float?)card["memory"]);
            reading["peaksSince"] = (_peaksSince - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            WatchDust(reading, control, card, gpuFans, conditions);
            reading["temps"] = temps;
            reading["control"] = control;
            reading["alerts"] = _alerts.Update(conditions).Select(a => (object)a.ToJson()).ToList();
        }

        private void WatchDust(Dictionary<string, object> reading, Dictionary<string, object> control, Dictionary<string, object> card, List<Dictionary<string, object>> gpuFans, List<Alert> conditions)
        {
            object found;
            var cpu = reading.TryGetValue("cpu", out found) ? (Dictionary<string, object>)found : null;
            float? board = ((List<object>)reading["board"]).Cast<Dictionary<string, object>>().Where(b => (string)b["name"] == "System").Select(b => (float?)b["value"]).FirstOrDefault();
            Dictionary<string, object> cooler = ((List<object>)control["fans"]).Cast<Dictionary<string, object>>().FirstOrDefault(f => (bool)f["cpu"]);
            if (cpu != null && !_controller.Testing) Dust.Add("cpu", (float?)cpu["temp"], board, (float?)cpu["power"], cooler == null ? null : (float?)(int)cooler["rpm"], DustCpuWatts, DateTime.Now);
            if (card != null) Dust.Add("gpu", (float?)card["temp"], board, (float?)card["power"], gpuFans.Count == 0 ? null : (float?)gpuFans[0]["value"], DustGpuWatts, DateTime.Now);
            foreach (string[] p in new[] { new[] { "cpu", "CPU", "partCpu" }, new[] { "gpu", "GPU", "partGpu" } })
            {
                float? extra = Dust.Problem(p[0]);
                if (extra.HasValue) conditions.Add(Make("dust/" + p[0], "warm", p[1] + ": hotter than it used to be", "It runs " + (int)Math.Round(extra.Value) + " °C hotter with the same work. It may be dust.", p[2]));
            }
            reading["dust"] = Dust.Describe();
        }

        private static Alert Make(string id, string level, string title, string text, string part)
        {
            return new Alert { Id = id, Level = level, Title = title, Text = text, Part = part };
        }

        private static void AddTemp(List<object> temps, List<Alert> conditions, string id, string part, string name, float? value, float limit, float warm, float hot, string advice)
        {
            string status = value >= hot ? "hot" : value >= warm ? "warm" : "";
            temps.Add(new Dictionary<string, object> { { "id", id }, { "part", part }, { "name", name }, { "value", value }, { "limit", limit }, { "hot", hot }, { "status", status } });
            if (status != "") conditions.Add(Make(id, status, name + (status == "hot" ? " is too hot" : " is warm"), "It is at " + (int)Math.Round(value.Value) + " °C. " + advice, part));
        }

        private static Dictionary<string, object> Failure(Exception ex)
        {
            return new Dictionary<string, object> { { "error", ex.Message } };
        }

        private static void Update(IHardware h, int tick)
        {
            if (h.HardwareType == HardwareType.Storage && tick % DriveEveryTicks != 0) return;
            h.Update();
            foreach (IHardware sub in h.SubHardware) Update(sub, tick);
        }

        public Dictionary<string, object> BuildReading(IList<IHardware> hardware)
        {
            var reading = new Dictionary<string, object>();
            var fans = new List<object>();
            var drives = new List<object>();
            var board = new List<object>();
            var details = new List<object>();
            int idleHeaders = 0;

            IHardware cpu = hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (cpu != null)
            {
                float? clock = Value(cpu, SensorType.Clock, "Cores (Average)");
                float? power = Value(cpu, SensorType.Power, "Package");
                reading["cpu"] = new Dictionary<string, object>
                {
                    { "name", ShortName(cpu.Name) },
                    { "clock", clock },
                    { "temp", Value(cpu, SensorType.Temperature, "Tctl", "Package", "Core Max", "") },
                    { "load", Value(cpu, SensorType.Load, "CPU Total") },
                    { "power", power }
                };
                Detail(details, "Processor", new[]
                {
                    Row("Temperature", Value(cpu, SensorType.Temperature, "Tctl", "Package", ""), "°C"),
                    Row("Load", Value(cpu, SensorType.Load, "CPU Total"), "%"),
                    Row("Average clock", clock, "MHz"),
                    Row("Power", power, "W")
                });
            }

            // Prefer the graphics card that reports a temperature over an idle integrated one.
            IHardware gpu = hardware.Where(IsGpu).OrderByDescending(h => Value(h, SensorType.Temperature, "GPU Core", "").HasValue).FirstOrDefault();
            if (gpu != null)
            {
                float? power = Value(gpu, SensorType.Power, "Package", "Total", "");
                reading["gpu"] = new Dictionary<string, object>
                {
                    { "name", ShortName(gpu.Name) },
                    { "hotSpot", Value(gpu, SensorType.Temperature, "Hot Spot") },
                    { "temp", Value(gpu, SensorType.Temperature, "GPU Core", "") },
                    { "load", Value(gpu, SensorType.Load, "GPU Core") },
                    { "memory", Value(gpu, SensorType.Temperature, "Memory") },
                    { "power", power }
                };
                Detail(details, "Graphics card", new[]
                {
                    Row("Core", Value(gpu, SensorType.Temperature, "GPU Core"), "°C"),
                    Row("Hot spot", Value(gpu, SensorType.Temperature, "Hot Spot"), "°C"),
                    Row("Memory", Value(gpu, SensorType.Temperature, "Memory"), "°C"),
                    Row("Load", Value(gpu, SensorType.Load, "GPU Core"), "%"),
                    Row("Power", power, "W")
                });
            }

            foreach (IHardware h in hardware)
            {
                if (h.HardwareType == HardwareType.Motherboard)
                {
                    foreach (IHardware chip in h.SubHardware)
                    {
                        idleHeaders += AddFans(fans, chip, h.Name);
                        var rows = new List<Dictionary<string, object>>();
                        foreach (ISensor s in OfType(chip, SensorType.Temperature))
                        {
                            // Unconnected probes report values such as -55 or 127.
                            string name = BoardNames.Temperature(h.Name, s.Index, s.Name);
                            if (name == null || !(s.Value > 5 && s.Value < 115)) continue;
                            rows.Add(Row(name, s.Value, "°C"));
                            board.Add(new Dictionary<string, object> { { "name", name }, { "value", s.Value.Value } });
                        }
                        Detail(details, "Motherboard", rows);
                    }
                }
                else if (IsGpu(h)) AddFans(fans, h, null);
                else if (h.HardwareType == HardwareType.Storage) AddDrive(drives, details, h);
            }

            reading["ram"] = Ram();
            reading["fans"] = fans;
            reading["idleHeaders"] = idleHeaders;
            reading["drives"] = drives;
            reading["board"] = board;
            reading["details"] = details;
            return reading;
        }

        [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus { public uint Length, Load; public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended; }
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        /// <summary>How full the RAM is, as Windows counts it. Null if it does not say.</summary>
        private static Dictionary<string, object> Ram()
        {
            var s = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            try { if (!GlobalMemoryStatusEx(ref s) || s.Total == 0) return null; } catch (EntryPointNotFoundException) { return null; } catch (DllNotFoundException) { return null; }
            return new Dictionary<string, object> { { "percent", (int)s.Load }, { "used", Math.Round((s.Total - s.Free) / (double)(1 << 30), 1) } };
        }

        /// <summary>"AMD Radeon RX 9060" becomes "RX 9060", for the places with little room.</summary>
        public static string ShortName(string name)
        {
            return System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\((R|TM)\)|\b(AMD|Intel|NVIDIA|Radeon|GeForce|Graphics|Processor)\b|\b\d+-Core\b", "").Replace("  ", " ").Trim();
        }

        private static void AddDrive(List<object> drives, List<object> details, IHardware h)
        {
            List<ISensor> temps = OfType(h, SensorType.Temperature).Where(s => s.Value > 0).ToList();
            Func<string, float?> named = text => temps.Where(s => s.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)).Select(s => Round(s.Value)).FirstOrDefault();
            float? warning = named("Warning"), critical = named("Critical");
            List<ISensor> probes = temps.Where(s => !s.Name.StartsWith("Warning") && !s.Name.StartsWith("Critical")).ToList();
            float? main = named("Composite") ?? probes.Select(s => Round(s.Value)).FirstOrDefault();
            string name = DriveName(h.Name, Value(h, SensorType.Data, "Total Space"));
            if (main.HasValue)
                drives.Add(new Dictionary<string, object> { { "id", h.Identifier.ToString() }, { "name", name }, { "model", (h.Name ?? "").Trim() }, { "value", main }, { "warning", warning },
                    { "inner", probes.Where(s => !s.Name.StartsWith("Composite")).Select(s => Round(s.Value)).Max() }, { "life", Value(h, SensorType.Level, "Life") },
                    { "facts", new Dictionary<string, object> { { "size", Value(h, SensorType.Data, "Total Space") }, { "free", Value(h, SensorType.Data, "Free Space") }, { "life", Value(h, SensorType.Level, "Life") }, { "written", Value(h, SensorType.Data, "Data Written") }, { "hours", Value(h, SensorType.Factor, "Power On Hours") } } } });

            var rows = new List<Dictionary<string, object>> { Row("Temperature", main, "°C") };
            rows.AddRange(probes.Where(s => !s.Name.StartsWith("Composite")).Select(s => Row(s.Name.Replace("Temperature #", "Internal sensor "), s.Value, "°C")));
            rows.Add(Row("Warning limit", warning, "°C"));
            rows.Add(Row("Critical limit", critical, "°C"));
            rows.Add(Row("Life left", Value(h, SensorType.Level, "Life"), "%"));
            rows.Add(Row("Used space", Value(h, SensorType.Load, "Used Space"), "%"));
            Detail(details, name, rows);
        }

        /// <summary>"KINGSTON SNV2S1000G" with 1000.2 GB becomes "Kingston 1 TB".</summary>
        public static string DriveName(string model, float? gigabytes)
        {
            string maker = (model ?? "").Trim().Split(' ')[0];
            if (maker.Length < 3 || maker.Any(char.IsDigit) || !gigabytes.HasValue) return model;
            maker = char.ToUpperInvariant(maker[0]) + (maker == maker.ToUpperInvariant() && maker.Length > 3 ? maker.Substring(1).ToLowerInvariant() : maker.Substring(1));
            var plain = System.Globalization.CultureInfo.InvariantCulture;
            return maker + " " + (gigabytes >= 950 ? Math.Round(gigabytes.Value / 1000, 1).ToString("0.#", plain) + " TB" : Math.Round(gigabytes.Value).ToString(plain) + " GB");
        }

        private static Dictionary<string, object> Row(string name, float? value, string unit)
        {
            return new Dictionary<string, object> { { "name", name }, { "value", Round(value) }, { "unit", unit } };
        }

        private static void Detail(List<object> details, string title, IEnumerable<Dictionary<string, object>> rows)
        {
            List<Dictionary<string, object>> known = rows.Where(r => r["value"] != null).ToList();
            if (known.Count > 0) details.Add(new Dictionary<string, object> { { "title", title }, { "rows", known } });
        }

        /// <summary>
        /// Adds the fans that spin, or did since the app started. Returns how many headers stayed silent.
        /// The board name is null for a graphics card, whose fans are listed even while stopped.
        /// </summary>
        private int AddFans(List<object> fans, IHardware hardware, string board)
        {
            int silent = 0;
            foreach (ISensor s in OfType(hardware, SensorType.Fan))
            {
                string id = s.Identifier.ToString();
                float rpm = s.Value ?? 0;
                if (rpm > 0) _seenSpinning.Add(id);
                if (board != null && !_seenSpinning.Contains(id)) { silent++; continue; }
                string name = board == null ? "Graphics card" : BoardNames.Fan(board, s.Index, s.Name);
                if (board != null && !_ports.ContainsKey(id))
                {
                    ISensor control = OfType(hardware, SensorType.Control).FirstOrDefault(c => c.Index == s.Index);
                    if (control != null && control.Control != null)
                    {
                        _ports[id] = new FanPort(s, control, name, name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0);
                        _portOrder.Add(id);
                    }
                }
                fans.Add(new Dictionary<string, object>
                {
                    { "id", id },
                    { "name", name },
                    { "value", Round(rpm) },
                    { "source", board == null ? "gpu" : "board" }
                });
            }
            return silent;
        }

        private static bool IsGpu(IHardware h)
        {
            return h.HardwareType == HardwareType.GpuAmd || h.HardwareType == HardwareType.GpuNvidia || h.HardwareType == HardwareType.GpuIntel;
        }

        private static IEnumerable<ISensor> OfType(IHardware h, SensorType type)
        {
            return h.Sensors.Where(s => s.SensorType == type).OrderBy(s => s.Index);
        }

        /// <summary>First sensor with a value whose name contains one of the hints, in order. An empty hint matches any.</summary>
        private static float? Value(IHardware h, SensorType type, params string[] hints)
        {
            foreach (string hint in hints)
            {
                ISensor match = OfType(h, type).FirstOrDefault(s => s.Value.HasValue && s.Name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0);
                if (match != null) return Round(match.Value);
            }
            return null;
        }

        private static float? Round(float? value)
        {
            if (!value.HasValue || float.IsNaN(value.Value) || float.IsInfinity(value.Value)) return null;
            return (float)Math.Round(value.Value, 1);
        }

        /// <summary>Writes every sensor once per run, to help identify the board's connectors. Holds no serial numbers.</summary>
        private static void WriteReport(IEnumerable<IHardware> hardware)
        {
            try
            {
                var text = new StringBuilder("TermoGauge sensor report, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + Environment.NewLine);
                foreach (IHardware h in hardware) Describe(h, text, "");
                SafeFile.Write(Path.Combine(AppPaths.Reports, "sensor-report.txt"), text.ToString());
            }
            catch (Exception ex) { Log.Write("Report not written", ex); }
        }

        private static void Describe(IHardware h, StringBuilder text, string indent)
        {
            text.AppendLine(indent + "[" + h.HardwareType + "] " + h.Name);
            foreach (ISensor s in h.Sensors.OrderBy(x => x.SensorType).ThenBy(x => x.Index))
                text.AppendLine(indent + "  " + s.SensorType + " | " + s.Name + " = " + (s.Value.HasValue ? s.Value.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "no value"));
            foreach (IHardware sub in h.SubHardware) Describe(sub, text, indent + "  ");
        }
    }
}

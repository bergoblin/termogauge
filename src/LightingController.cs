using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TermoGauge
{
    /// <summary>
    /// Colors the board and memory lights on its own thread, so that a slow answer never delays the fans.
    /// While it is switched off nothing is written. It also stands aside while OpenRGB is open,
    /// because two apps writing to the same lights confuse both.
    /// </summary>
    public sealed class LightingController : IDisposable
    {
        private const int Dark = 0;
        private readonly Settings _settings;
        private readonly Action<Dictionary<string, object>> _onState;
        private readonly Func<ILightDevice> _board;
        private readonly Func<ISmBus> _bus;
        private readonly Func<bool> _rival;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<ILightDevice> _devices = new List<ILightDevice>();
        private readonly HashSet<ILightDevice> _begun = new HashSet<ILightDevice>();
        private List<MemoryLights.Stick> _sticks = new List<MemoryLights.Stick>();
        private Thread _thread;
        private volatile bool _stop, _refresh = true, _paused, _goDark;
        private readonly ManualResetEvent _isDark = new ManualResetEvent(false);
        private volatile string _finding;
        private string _memoryProblem;
        private IDictionary<string, float> _memoryTemps;   // Null until somebody looked.
        private double _memoryTempsAt;
        private const double MemoryTempsEvery = 5;
        private bool _hasTemp, _blink, _moving, _rivalOpen, _looked, _memoryOpen;
        private double _describedAt = -1, _rivalAt = -10;
        private float _temp;
        private int _failures;

        // After sleep the devices need a while. They answer late, or answer and then start over, so nothing here is tried only once.
        private static readonly double[] RepaintAfter = { 5, 10, 20, 40, 80 };
        private const int RestartAfterTries = 2;
        private readonly Action _restartBoard;
        private volatile bool _woke;
        private double _wokeAt = double.NegativeInfinity, _boardAt, _retryAt = double.PositiveInfinity;
        private int _repaints, _boardTries;
        private bool _boardMissing;

        public LightingController(Settings settings, Action<Dictionary<string, object>> onState, Func<ILightDevice> board = null, Func<ISmBus> bus = null, Func<bool> rival = null, Action restartBoard = null)
        {
            _settings = settings;
            _onState = onState;
            _board = board ?? (() => GigabyteLights.Find());
            _restartBoard = restartBoard ?? GigabyteLights.Restart;
            _bus = bus ?? (() => new AmdSmBus());
            _rival = rival ?? (() => { Process[] p = Process.GetProcessesByName("OpenRGB"); foreach (Process x in p) x.Dispose(); return p.Length > 0; });
        }

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Lights" };
            _thread.Start();
        }

        public void Dispose()
        {
            _stop = true;
            _wake.Set();
            if (_thread != null) _thread.Join(6000);
        }

        public void SetTemperature(float? value) { if (value.HasValue) { _temp = value.Value; _hasTemp = true; } }
        /// <summary>Applies changed settings now instead of at the next round.</summary>
        public void Nudge() { _wake.Set(); }
        /// <summary>Looks for the devices again.</summary>
        public void Refresh() { _failures = 0; _refresh = true; _wake.Set(); }
        /// <summary>Blinks one connector so that the person can tell what hangs on it. Null ends the search.</summary>
        public void Find(string key) { _finding = key; _wake.Set(); }
        /// <summary>Ends OpenRGB because the person asked for it. Its window can be hidden next to the clock, or be gone while the program goes on.</summary>
        public void CloseRival()
        {
            foreach (Process p in Process.GetProcessesByName("OpenRGB"))
                using (p)
                    try { if (!p.CloseMainWindow() || !p.WaitForExit(2000)) p.Kill(); } catch (Exception ex) { Log.Write("OpenRGB not closed", ex); }
            _rivalAt = -10;
            _wake.Set();
        }
        /// <summary>
        /// Turns off what the app controls and leaves it so, because the board keeps feeding its lights while the PC is off or asleep.
        /// The devices are not released: a released memory stick would start its own effect again.
        /// </summary>
        public void GoDark(int waitMs)
        {
            lock (_settings) if (!_settings.LightsEnabled) return;
            _isDark.Reset();
            _goDark = true;
            _wake.Set();
            if (_thread != null) _isDark.WaitOne(waitMs);
        }
        public bool Paused { get { return _paused; } set { _paused = value; if (!value) { _woke = true; Refresh(); } } }

        private void Run()
        {
            while (!_stop)
            {
                try
                {
                    if (_goDark)
                    {
                        _goDark = false;
                        _paused = true;
                        try { foreach (ILightDevice d in _begun) d.Show(d.Zones.Select((_, z) => new int[d.Lights(z)]).ToArray()); }
                        finally { Drop(); _isDark.Set(); }
                    }
                    double now = _clock.Elapsed.TotalSeconds;
                    if (now - _rivalAt >= 3)
                    {
                        bool open = _rival();
                        _rivalAt = now;
                        if (open != _rivalOpen) { _rivalOpen = open; if (open) { Drop(); WriteReport("Standing aside: OpenRGB is running"); } else _refresh = true; }
                    }
                    if (!_paused && !_rivalOpen)
                    {
                        if (_woke) { _woke = false; _wokeAt = now; _repaints = 0; }
                        if (now >= _retryAt) { _retryAt = double.PositiveInfinity; _refresh = true; }
                        if (_refresh) { _refresh = false; Connect(); }
                        else if (_boardMissing && now >= _boardAt) FindBoard();
                        if (_repaints < RepaintAfter.Length && now - _wokeAt >= RepaintAfter[_repaints]) { _repaints++; _begun.Clear(); }   // Everything is sent again.
                        Paint();
                        MemoryLights sticks = _memoryTemps != null && _memoryTemps.Count > 0 && now - _memoryTempsAt >= MemoryTempsEvery ? _devices.OfType<MemoryLights>().FirstOrDefault() : null;
                        if (sticks != null) ReadMemoryTemps(sticks);
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("Lights failed", ex);
                    Drop();
                    _retryAt = _clock.Elapsed.TotalSeconds + (++_failures < 3 ? 1 : 15);
                }
                if (!_moving || _clock.Elapsed.TotalSeconds - _describedAt >= 1)
                {
                    _describedAt = _clock.Elapsed.TotalSeconds;
                    _onState(Describe());
                }
                _wake.WaitOne(_finding != null ? 500 : _moving && _devices.Count > 0 ? 80 : 1000);
            }
            Release();
            Drop();
        }

        private void Connect()
        {
            Release();
            Drop();
            WriteReport("Looking for lights. If this line stays, the search did not finish.");
            _boardTries = 0;
            FindBoard();

            ISmBus bus = null;
            _memoryOpen = false;
            _memoryProblem = null;
            try
            {
                bus = _bus();
                bool allowed;
                lock (_settings) allowed = _settings.MemoryLightsAllowed;
                if (allowed)
                {
                    MemoryLights memory = MemoryLights.Open(bus);
                    bus = null;   // The device owns it now.
                    _devices.Add(memory);
                    _memoryOpen = true;
                    ReadMemoryTemps(memory);
                }
                else _sticks = MemoryLights.Look(bus);
            }
            catch (Exception ex)
            {
                _memoryProblem = (ex.InnerException ?? ex).Message;
                Log.Write("Memory lights", ex);
            }
            finally { if (bus != null) bus.Dispose(); }
            _looked = true;
            WriteReport();
        }

        /// <summary>A stick without a thermometer never gets one, so the others are the only ones asked again.</summary>
        private void ReadMemoryTemps(MemoryLights memory)
        {
            _memoryTempsAt = _clock.Elapsed.TotalSeconds;
            try { _memoryTemps = memory.Temperatures(); } catch (Exception ex) { Log.Write("Memory temperature", ex); _memoryTemps = null; }
        }

        /// <summary>Looks for the board's light controller, and keeps trying if the person has already named its connectors.</summary>
        private void FindBoard()
        {
            ILightDevice board = _board();
            if (board != null) _devices.Add(board);
            bool expected;
            lock (_settings) expected = _settings.Lights.Any(l => !l.Key.StartsWith("memory", StringComparison.Ordinal) && !string.IsNullOrEmpty(l.Label));
            bool was = _boardMissing;
            _boardMissing = board == null && expected;
            if (!_boardMissing) { if (was) { _boardTries = 0; WriteReport(); } return; }
            _boardTries++;
            if (_boardTries == RestartAfterTries) try { _restartBoard(); } catch (Exception ex) { Log.Write("Light controller not restarted", ex); }
            _boardAt = _clock.Elapsed.TotalSeconds + (_boardTries < 12 ? 3 : 30);
        }

        private void Drop()
        {
            foreach (ILightDevice d in _devices) try { d.Dispose(); } catch (Exception) { }
            _devices.Clear();
            _begun.Clear();
            _moving = false;
        }

        /// <summary>Starts the moving effects from the beginning, together with the keyboard.</summary>
        public void StartEffects() { Volatile.Write(ref _effectsFrom, _clock.Elapsed.TotalSeconds); _wake.Set(); }
        private double _effectsFrom;
        /// <summary>Seconds since the effects began. The drawings of the page count from the same moment.</summary>
        public double EffectSeconds { get { return _clock.Elapsed.TotalSeconds - Volatile.Read(ref _effectsFrom); } }

        private float? Temp { get { return _hasTemp ? _temp : (float?)null; } }

        /// <summary>The name under which a zone keeps its own light, or null if nobody has said what hangs on it.</summary>
        private string DeviceOf(ILightDevice d, int zone, out bool on)
        {
            on = true;
            if (d.IsMemory) { on = _settings.MemoryOn(zone); return d.Zones[zone]; }
            LightPart part = _settings.Lights.FirstOrDefault(l => l.Key == d.Zones[zone]);
            if (part == null || string.IsNullOrEmpty(part.Label)) return null;
            on = part.On;
            return part.Label;
        }

        private void Release()
        {
            foreach (ILightDevice d in _begun)
                try
                {
                    var rest = new int[d.Zones.Count];
                    lock (_settings)
                        for (int z = 0; z < rest.Length; z++)
                        {
                            bool on;
                            string device = DeviceOf(d, z, out on);
                            rest[z] = device != null && on ? LightEffects.Rest(_settings.LightFor(device), Temp) : Dark;
                        }
                    d.End(rest);
                }
                catch (Exception ex) { Log.Write("Lights not given back", ex); }
            _begun.Clear();
        }

        private void Paint()
        {
            string finding = _finding;
            bool moving = false;
            double seconds = EffectSeconds;
            _blink = !_blink;
            foreach (ILightDevice d in _devices)
            {
                var next = new int[d.Zones.Count][];
                bool used = false;
                lock (_settings)
                {
                    if (!_settings.LightsEnabled && finding == null) break;
                    for (int z = 0; z < next.Length; z++)
                    {
                        bool on;
                        string device = DeviceOf(d, z, out on);
                        int n = d.Lights(z);
                        if (finding != null) next[z] = Enumerable.Repeat(d.Zones[z] == finding ? (_blink ? 0xff2020 : 0x2060ff) : Dark, n).ToArray();
                        else if (device == null || !on) next[z] = new int[n];
                        else
                        {
                            Light light = _settings.LightFor(device);
                            moving |= LightEffects.Moves(light.Mode);
                            next[z] = LightEffects.Row(light, Temp, seconds, n, _settings.PaceFor(light));
                        }
                        used |= device != null || finding != null;
                    }
                }
                if (!used) continue;
                if (_begun.Add(d)) d.Begin();
                d.Show(next);
            }
            _moving = moving;
            bool idle;
            lock (_settings) idle = !_settings.LightsEnabled && finding == null;
            if (idle) Release();
            _failures = 0;
        }

        private Dictionary<string, object> Describe()
        {
            ILightDevice board = _devices.FirstOrDefault(d => !d.IsMemory);
            var zones = board == null ? new List<object>() : board.Zones.Select(z => (object)new Dictionary<string, object> { { "key", z }, { "name", z } }).ToList();
            MemoryLights memory = _devices.OfType<MemoryLights>().FirstOrDefault();
            return new Dictionary<string, object>
            {
                { "waiting", !_looked && !_rivalOpen }, { "rival", _rivalOpen }, { "zones", zones }, { "finding", _finding }, { "boardMissing", _boardMissing && !_rivalOpen },
                { "memory", memory == null ? 0 : memory.Count },
                { "memoryFound", _memoryOpen ? null : _sticks.Select(s => (object)new Dictionary<string, object> { { "version", s.Version }, { "leds", s.Leds }, { "ok", s.Ok }, { "shared", s.At == 0x77 } }).ToList() },
                { "memoryProblem", _memoryProblem }, { "memoryTemps", _memoryTemps }
            };
        }

        /// <summary>What was found, for support. Written after each search.</summary>
        private void WriteReport(string state = null)
        {
            try
            {
                var t = new StringBuilder("TermoGauge lights report, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine);
                if (state != null) { SafeFile.Write(Path.Combine(AppPaths.Reports, "lights-report.txt"), t.AppendLine(state).ToString()); return; }
                GigabyteLights board = _devices.OfType<GigabyteLights>().FirstOrDefault();
                t.AppendLine("Board: " + (board == null ? "not found, tries: " + _boardTries : board.Description));
                t.AppendLine("Memory in use: " + _memoryOpen + (_memoryProblem == null ? "" : ", problem: " + _memoryProblem));
                t.AppendLine("Memory thermometers: " + (_memoryTemps == null ? "not asked" : _memoryTemps.Count == 0 ? "none" : string.Join(", ", _memoryTemps.Select(x => x.Key + " " + x.Value))));
                foreach (MemoryLights.Stick s in _sticks) t.AppendLine("Memory controller at 0x" + s.At.ToString("X2") + ": " + s.Version + ", " + s.Leds + " lights, recognized: " + s.Ok);
                SafeFile.Write(Path.Combine(AppPaths.Reports, "lights-report.txt"), t.ToString());
            }
            catch (Exception ex) { Log.Write("Lights report not written", ex); }
        }
    }
}

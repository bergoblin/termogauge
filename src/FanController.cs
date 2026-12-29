using System;
using System.Collections.Generic;
using System.Linq;

namespace TermoGauge
{
    /// <summary>One motherboard fan connector.</summary>
    public interface IFanPort
    {
        string Id { get; }
        string Name { get; }
        bool IsCpu { get; }
        float Rpm { get; }
        void Set(int percent);
        void Release();   // Gives the connector back to the BIOS.
    }

    /// <summary>
    /// Decides fan speeds. Tick runs once per second on the sensor thread, the only thread that touches the hardware.
    /// Rules, in order of priority:
    ///  1. A fan is controlled only after a test proved that it obeys.
    ///  2. Without a CPU temperature, every fan goes back to the BIOS.
    ///  3. At 85 degrees every fan runs at full speed.
    ///  4. A fan that stalls or stops obeying goes back to the BIOS and an alert is raised.
    /// </summary>
    public sealed class FanController
    {
        public const int CpuFloor = 30, CaseFloor = 25;
        public const int FullSpeedAt = 85, GpuFullSpeedAt = 90;
        private const int Average = 5, LostAfter = 5, StallAfter = 5, DisobeyAfter = 20, TestTempLimit = 80;
        private const int RisePerSecond = 10, FallPerSecond = 2, StartPercent = 60;

        private static readonly int[] TestPercents = { 100, 45, 75 };
        private static readonly int[] TestSeconds = { 9, 12, 9 };

        private sealed class State
        {
            public bool Engaged;
            public float Percent;
            public int Sent = -1, Steady, StalledFor, DisobeyFor, KickLeft;
            public string Fault;
            public readonly List<float> Samples = new List<float>();
            public readonly int[] Measured = new int[3];
        }

        private readonly Settings _settings;
        private readonly Action<bool> _engagedChanged;
        private readonly Action _changed;
        private readonly Dictionary<string, State> _states = new Dictionary<string, State>();
        private readonly Queue<float> _cpu = new Queue<float>(), _hottest = new Queue<float>();
        private volatile bool _testRequested, _cancelRequested, _paused;
        private int _testPhase = -1, _testTick, _lost, _found;
        private volatile bool _wasEngaged;
        private bool _sensorLost;
        private string _lastProfile, _testMessage;

        public FanController(Settings settings, Action<bool> engagedChanged, Action settingsChanged)
        {
            _settings = settings;
            _engagedChanged = engagedChanged;
            _changed = settingsChanged;
        }

        public void RequestTest() { _cancelRequested = false; _testRequested = true; }
        public void CancelTest() { _cancelRequested = true; }
        /// <summary>While paused, for example during sleep, the BIOS is in charge.</summary>
        public bool Paused { get { return _paused; } set { _paused = value; } }
        public bool Testing { get { return _testPhase >= 0; } }
        public bool Engaged { get { return _wasEngaged; } }

        public void Tick(IList<IFanPort> ports, float? cpu, float? gpu)
        {
            foreach (IFanPort p in ports) if (!_states.ContainsKey(p.Id)) _states[p.Id] = new State();
            try
            {
                if (_paused) { StopTest(ports, null); ReleaseAll(ports); return; }
                if (_cancelRequested) { _cancelRequested = false; _testRequested = false; StopTest(ports, "The test was stopped."); }
                if (_testRequested) { _testRequested = false; StartTest(ports, cpu); }
                if (Testing) { TestTick(ports, cpu); return; }
                Follow(ports, cpu, gpu);
            }
            finally { ReportEngaged(); }
        }

        public void ReleaseAll(IList<IFanPort> ports)
        {
            foreach (IFanPort p in ports) Release(p);
            ReportEngaged();
        }

        // ---- Following the curve ----

        private void Follow(IList<IFanPort> ports, float? cpu, float? gpu)
        {
            Profile profile = null;
            var calibrations = new Dictionary<string, Calibration>();
            string active;
            lock (_settings)
            {
                active = _settings.Active;
                if (active != Settings.Default) profile = _settings.Profiles[active];
                foreach (KeyValuePair<string, Calibration> c in _settings.Fans) calibrations[c.Key] = c.Value;
            }
            if (active != _lastProfile)
            {
                _lastProfile = active;
                foreach (State s in _states.Values) { s.Fault = null; s.DisobeyFor = 0; s.StalledFor = 0; }
            }

            if (!cpu.HasValue || cpu <= 0) { _found = 0; if (_lost < LostAfter) _lost++; }
            else { _lost = 0; if (_found < LostAfter) _found++; }
            if (_lost >= LostAfter) _sensorLost = true;
            else if (_found >= LostAfter) _sensorLost = false;

            if (profile == null || _sensorLost) { _cpu.Clear(); _hottest.Clear(); ReleaseAll(ports); return; }
            if (!cpu.HasValue || cpu <= 0) return;   // A single missing reading: hold the current speeds.

            float cpuNow = cpu.Value, hotNow = Math.Max(cpuNow, gpu ?? 0);
            float cpuTemp = Push(_cpu, cpuNow), hotTemp = Push(_hottest, hotNow);
            bool emergency = cpuNow >= FullSpeedAt || gpu >= GpuFullSpeedAt;

            foreach (IFanPort port in ports)
            {
                State state = _states[port.Id];
                Calibration calibration;
                if (!calibrations.TryGetValue(port.Id, out calibration) || !calibration.Works || state.Fault != null) { Release(port); continue; }
                int floor = Math.Max(port.IsCpu ? CpuFloor : CaseFloor, calibration.Floor);
                int target = emergency ? 100 : Math.Max(floor, SpeedAt(port.IsCpu ? profile.CpuCurve : profile.CaseCurve, port.IsCpu ? cpuTemp : hotTemp));
                Drive(port, state, calibration, target, emergency);
            }
        }

        private void Drive(IFanPort port, State state, Calibration calibration, int target, bool emergency)
        {
            if (!state.Engaged) { state.Engaged = true; state.Percent = Math.Max(target, StartPercent); state.Steady = 0; }

            if (port.Rpm <= 0) state.StalledFor++; else if (state.KickLeft == 0) state.StalledFor = 0;
            if (state.StalledFor == StallAfter)
            {
                // Too slow to keep turning: push it hard and never ask for so little again.
                state.KickLeft = 10;
                lock (_settings) calibration.Floor = Math.Min(80, Math.Max(calibration.Floor, (int)state.Percent + 10));
                _changed();
            }
            if (state.KickLeft > 0)
            {
                state.KickLeft--;
                if (state.KickLeft == 0 && port.Rpm <= 0) { Fault(port, state, "stopped"); return; }
                if (state.KickLeft == 0) state.StalledFor = 0;
                target = 100;
                emergency = true;
            }

            float before = state.Percent;
            if (emergency) state.Percent = 100;
            else if (target > state.Percent) state.Percent = Math.Min(target, state.Percent + RisePerSecond);
            else state.Percent = Math.Max(target, state.Percent - FallPerSecond);

            Send(port, state, (int)Math.Round(state.Percent));

            // Compare with the test once the speed has settled.
            state.Steady = Math.Abs(before - state.Percent) < 0.5f ? state.Steady + 1 : 0;
            float expected = Expected(calibration, state.Percent);
            bool wrong = state.Steady >= 8 && port.Rpm > 0 && expected > 0 && (port.Rpm < expected * 0.6f || port.Rpm > expected * 1.6f);
            state.DisobeyFor = wrong ? state.DisobeyFor + 1 : 0;
            if (state.DisobeyFor >= DisobeyAfter) Fault(port, state, "ignored");
        }

        private void Fault(IFanPort port, State state, string fault) { Release(port); state.Fault = fault; state.KickLeft = 0; }

        private static void Send(IFanPort port, State state, int percent)
        {
            if (percent == state.Sent) return;
            port.Set(percent);
            state.Sent = percent;
        }

        private void Release(IFanPort port)
        {
            State state;
            if (!_states.TryGetValue(port.Id, out state) || (!state.Engaged && state.Sent < 0)) return;
            port.Release();
            state.Engaged = false;
            state.Sent = -1;
            state.Steady = state.StalledFor = state.DisobeyFor = state.KickLeft = 0;
        }

        private void ReportEngaged()
        {
            bool engaged = _states.Values.Any(s => s.Sent >= 0);
            if (engaged == _wasEngaged) return;
            _wasEngaged = engaged;
            _engagedChanged(engaged);
        }

        private static float Push(Queue<float> window, float value)
        {
            window.Enqueue(value);
            while (window.Count > Average) window.Dequeue();
            return window.Average();
        }

        public static int SpeedAt(int[] curve, float temp)
        {
            int[] t = Settings.CurveTemps;
            if (temp >= FullSpeedAt) return 100;
            if (temp <= t[0]) return curve[0];
            for (int i = 1; i < t.Length; i++)
                if (temp <= t[i]) return (int)Math.Round(curve[i - 1] + (curve[i] - curve[i - 1]) * (temp - t[i - 1]) / (t[i] - t[i - 1]));
            int last = t.Length - 1;
            return (int)Math.Round(curve[last] + (100 - curve[last]) * (temp - t[last]) / (FullSpeedAt - t[last]));
        }

        private static float Expected(Calibration c, float percent)
        {
            if (percent < 45) return 0;   // Not measured, so not judged.
            return percent <= 75 ? c.Low + (c.Mid - c.Low) * (percent - 45) / 30 : c.Mid + (c.High - c.Mid) * (percent - 75) / 25;
        }

        // ---- Test ----

        private void StartTest(IList<IFanPort> ports, float? cpu)
        {
            if (Testing) return;
            if (!cpu.HasValue) { _testMessage = "The test needs the CPU temperature, which is not available."; return; }
            if (cpu >= 70) { _testMessage = "The processor is busy. Close heavy apps, wait a minute and try again."; return; }
            if (ports.Count == 0) { _testMessage = "No controllable fans were found."; return; }
            _testMessage = null;
            _testPhase = 0;
            _testTick = 0;
            foreach (IFanPort p in ports) { _states[p.Id].Fault = null; _states[p.Id].Samples.Clear(); }
        }

        private void TestTick(IList<IFanPort> ports, float? cpu)
        {
            if (!cpu.HasValue || cpu >= TestTempLimit) { StopTest(ports, "The test stopped to protect the processor. The BIOS is controlling the fans."); return; }
            foreach (IFanPort p in ports)
            {
                State s = _states[p.Id];
                if (_testTick >= TestSeconds[_testPhase] - 3) s.Samples.Add(p.Rpm);
                Send(p, s, TestPercents[_testPhase]);
            }
            if (++_testTick < TestSeconds[_testPhase]) return;

            foreach (IFanPort p in ports)
            {
                State s = _states[p.Id];
                s.Measured[_testPhase] = (int)s.Samples.Average();
                s.Samples.Clear();
            }
            _testTick = 0;
            if (++_testPhase < TestPercents.Length) return;

            lock (_settings)
                foreach (IFanPort p in ports) _settings.Fans[p.Id] = Judge(_states[p.Id].Measured[0], _states[p.Id].Measured[1], _states[p.Id].Measured[2]);
            StopTest(ports, null);
            _changed();
        }

        public static Calibration Judge(int high, int low, int mid)
        {
            var c = new Calibration { High = high, Low = low, Mid = mid };
            if (high <= 0) c.Problem = "silent";
            else if (low <= 0 || mid <= 0) c.Problem = "stalls";
            else if (high < low * 1.2 || mid < low * 1.07) c.Problem = "ignored";
            else c.Works = true;
            return c;
        }

        private void StopTest(IList<IFanPort> ports, string message)
        {
            if (!Testing) return;
            _testPhase = -1;
            _testMessage = message;
            ReleaseAll(ports);
        }

        // ---- For the interface ----

        public Dictionary<string, object> Describe(IList<IFanPort> ports)
        {
            var fans = new List<object>();
            foreach (IFanPort p in ports)
            {
                State s;
                if (!_states.TryGetValue(p.Id, out s)) _states[p.Id] = s = new State();
                Calibration c;
                lock (_settings) _settings.Fans.TryGetValue(p.Id, out c);
                fans.Add(new Dictionary<string, object>
                {
                    { "id", p.Id }, { "name", p.Name }, { "cpu", p.IsCpu }, { "rpm", (int)p.Rpm },
                    { "percent", s.Engaged ? (object)(int)Math.Round(s.Percent) : null },
                    { "tested", c != null }, { "works", c != null && c.Works }, { "problem", c == null ? null : c.Problem }, { "fault", s.Fault },
                    { "low", c == null ? 0 : c.Low }, { "high", c == null ? 0 : c.High },
                    { "floor", Math.Max(p.IsCpu ? CpuFloor : CaseFloor, c == null ? 0 : c.Floor) }
                });
            }
            int total = TestSeconds.Sum(), done = Testing ? TestSeconds.Take(_testPhase).Sum() + _testTick : 0;
            return new Dictionary<string, object>
            {
                { "fans", fans }, { "testing", Testing }, { "testLeft", total - done }, { "testDone", 100 * done / total },
                { "testPercent", Testing ? TestPercents[_testPhase] : 0 }, { "message", _testMessage }, { "sensorLost", _sensorLost && _lastProfile != Settings.Default }
            };
        }
    }
}

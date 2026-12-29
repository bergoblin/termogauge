using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TermoGauge
{
    /// <summary>
    /// The lights of the keyboard, on a thread of their own. The keyboard is only held while something is sent, so Keytelier can use it too.
    /// </summary>
    public sealed class KeyboardService : IDisposable
    {
        private const int SettleMs = 350;      // Wait for the person to finish choosing.
        private const int MaxFailures = 3;
        private const int MostFailures = 10, RestMs = 15000;   // After a few failures it tries less often, and then no more.
        private const string Dark = "dark";    // Turned off with the PC, so any look has to be sent again.
        private const int KeysUpMs = 250;      // No key may be down for this long before a change is stored.

        private readonly Settings _settings;
        private readonly Action<string, object> _send;
        private readonly Action _save;
        private readonly Func<IKeyboardPort> _open;
        private readonly Func<int?> _find;
        private readonly Func<bool> _held;
        private readonly string _ownerFile;
        private readonly BlockingCollection<Action> _work = new BlockingCollection<Action>();
        private readonly Timer _timer;
        private IKeyboardPort _port;
        private int _failures;
        private int? _present;
        private readonly TemperatureSteps _steps = new TemperatureSteps();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private volatile object _temp;   // A boxed float, or null before the first reading.
        private volatile bool _chosen = true;   // Something was chosen, or the app has just started: the keyboard is looked at again.
        private long _changedAt, _failedAt;
        private volatile bool _paused;
        private string _stepColor;
        private string _problem, _lastState;
        private Thread _thread;

        public KeyboardService(Settings settings, Action<string, object> send, Action save, Func<int?> find = null, Func<IKeyboardPort> open = null, Func<bool> held = null, string ownerFile = null)
        {
            _settings = settings;
            _send = send;
            _save = save;
            _held = held ?? Keys.AnyHeld;
            _ownerFile = ownerFile;
            _find = find ?? (() => { HidSharp.HidDevice d = S98Port.Find(); return d == null ? (int?)null : d.ProductID; });
            _open = open ?? (() => { HidSharp.HidDevice d = S98Port.Find(); if (d == null) throw new IOException("The keyboard is not connected"); return new S98Port(d); });
            _timer = new Timer(_ => { if (_work.Count < 3) Post(Look); });
        }

        private static long Now { get { return Environment.TickCount & int.MaxValue; } }
        private static bool Passed(long since, int ms) { long d = Now - since; return d < 0 || d >= ms; }

        public void Start()
        {
            _changedAt = Now;
            _thread = new Thread(() =>
            {
                foreach (Action job in _work.GetConsumingEnumerable())
                    try { job(); } catch (Exception ex) { Log.Write("Keyboard", ex); }
            }) { IsBackground = true, Name = "Keyboard" };
            _thread.Start();
            _timer.Change(300, 1000);
        }

        public void Dispose()
        {
            _timer.Dispose();
            Post(Drop);
            _work.CompleteAdding();
            if (_thread != null) _thread.Join(4000);
        }

        /// <summary>The keyboard has just begun an effect. The other lights begin with it.</summary>
        public event Action Restarted;
        public bool Paused { get { return _paused; } set { _paused = value; if (value) Post(Drop); else { _failures = 0; _changedAt = Now; } } }
        /// <summary>Stores "off" on the keyboard, whose USB port may stay powered. The next start brings its light back.</summary>
        public void GoDark(int waitMs)
        {
            lock (_settings) if (!_settings.Keyboard.On || !_settings.LightsEnabled || _settings.Keyboard.Shown == null) return;
            var done = new ManualResetEvent(false);
            Post(() =>
            {
                try
                {
                    _paused = true;
                    // Noted first: sleep can cut this short at any point, and then the color has to be sent again.
                    lock (_settings) _settings.Keyboard.Shown = Dark;
                    IKeyboardPort port = Port();
                    byte[] table, now = KeyboardLights.Read(port), off = KeyboardLights.Build(now, KeyboardLights.FactoryTable(), new Light { Mode = "Off", Color = "#000000" }, out table);
                    if (KeyboardLights.LooksRight(off) && !off.SequenceEqual(now)) KeyboardLights.Send(port, S98.WriteSettings, off);
                }
                catch (Exception ex) { Log.Write("Keyboard not turned off", ex); }
                finally { Drop(); done.Set(); }
            });
            done.WaitOne(waitMs);
        }
        /// <summary>Call after any change of profile or light.</summary>
        public void Nudge() { _changedAt = Now; _failures = 0; _chosen = true; Soon(SettleMs + 20); }
        public void SetTemperature(float? value) { if (value.HasValue) _temp = value.Value; }
        private void Soon(int ms) { try { _timer.Change(ms, 1000); } catch (ObjectDisposedException) { } }

        /// <summary>The color of the present temperature step, or null when the lights do not follow the temperature.</summary>
        private string StepColor(Light light)
        {
            object temp = _temp;
            if (!light.ByTemperature || !LightEffects.TakesColor(light.Mode)) return null;
            if (temp == null) return _steps.Step < 0 ? "" : ColorOf(_steps.Step);
            if (_chosen) _steps.Set((float)temp); else _steps.Follow((float)temp, _clock.Elapsed.TotalSeconds);
            return ColorOf(_steps.Step);
        }

        private static string ColorOf(int step)
        {
            return "#" + LightEffects.StepColor(TemperatureSteps.Shown[step]).ToString("x6");
        }
        public void ShareState() { _lastState = null; }

        private void Post(Action job) { try { _work.Add(job); } catch (InvalidOperationException) { } }

        private void Drop()
        {
            if (_port != null) _port.Dispose();
            _port = null;
        }

        private IKeyboardPort Port()
        {
            if (_port != null) return _port;
            return _port = _open();
        }

        // ---- Presence and lights ----

        private void Look()
        {
            if (_paused) return;
            int? found = _find();
            if (found != _present)
            {
                if (_present != null) Drop();
                _present = found;
                _failures = 0;
            }
            if (found != null) Sync();
            Share();
        }

        private void Sync()
        {
            Light light;
            bool wanted;
            byte[] original;
            string done;
            lock (_settings)
            {
                KeyboardMemory m = _settings.Keyboard;
                wanted = m.On && _settings.LightsEnabled;
                light = _settings.LightFor(Settings.KeyboardKey);
                original = m.Original;
                done = m.Shown;
            }
            string follow = wanted ? StepColor(light) : null;
            if (follow == "") return;   // No temperature yet.
            bool chosen = _chosen;
            _stepColor = follow;
            if (follow != null) light.Color = follow;
            string look = wanted ? KeyboardLights.EffectFor(light.Mode) + light.Color.ToLowerInvariant() + light.Brightness + "/" + light.Speed + (light.Mode == "Embers" ? "e" : light.Mode == "Wave" ? "w" : light.Mode == "Aurora" ? "a" : "") : null;
            // The keyboard remembers one look for everybody. If someone else used this PC, it shows theirs.
            bool others = look != null && done != null && Owner() != Environment.UserName;
            if ((look == done && !others && !(chosen && look != null)) || (_failures >= MaxFailures && (_failures >= MostFailures || !Passed(_failedAt, RestMs))) || !Passed(_changedAt, SettleMs)) return;
            if (!Keys.Quiet(_held, KeysUpMs)) { Soon(300); return; }
            try
            {
                IKeyboardPort port = Port();
                byte[] now = KeyboardLights.Read(port);
                _chosen = false;
                if (wanted)
                {
                    byte[] table, newTable;
                    lock (_settings) table = _settings.Keyboard.Table;
                    byte[] next = KeyboardLights.Build(now, table != null && table.Length == KeyboardLights.TableLength ? table : KeyboardLights.FactoryTable(), light, out newTable);
                    // Its own Fn keys can change the effect. If it still shows the right one, nothing is stored again.
                    if (look == done && !others && next.SequenceEqual(now)) { _failures = 0; _problem = null; return; }
                    if (done == null) Remember(m => m.Original = now);   // Saved before the first change.
                    if (newTable != null)
                    {
                        KeyboardLights.Send(port, S98.WriteColors, newTable);
                        Remember(m => m.Table = newTable);
                    }
                    KeyboardLights.Write(port, next, now);
                    if (_ownerFile != null) try { SafeFile.Write(_ownerFile, Environment.UserName); } catch (Exception ex) { Log.Write("Keyboard owner not saved", ex); }
                }
                else if (KeyboardLights.LooksRight(original)) KeyboardLights.Write(port, KeyboardLights.WithLightsOf(now, original), now);
                Remember(m => { m.Shown = look; if (look == null) m.Original = null; });
                if (look != null && Restarted != null) Restarted();
                _failures = 0;
                _problem = null;
            }
            catch (Exception ex)
            {
                _problem = ex.Message;
                _failedAt = Now;
                if (++_failures == MaxFailures) Log.Write("Keyboard lights not changed", ex);
                Drop();
            }
            finally { Drop(); }
        }

        private string Owner()
        {
            try { return _ownerFile != null && File.Exists(_ownerFile) ? File.ReadAllText(_ownerFile) : Environment.UserName; } catch (Exception) { return Environment.UserName; }
        }

        private void Remember(Action<KeyboardMemory> change)
        {
            lock (_settings) change(_settings.Keyboard);
            _save();
        }

        private void Share()
        {
            string state = (_present != null) + "|" + _stepColor + "|" + (_failures >= MaxFailures ? _problem : null);
            if (state == _lastState) return;
            _lastState = state;
            _send("keyboard", new Dictionary<string, object> { { "present", _present != null }, { "color", _stepColor }, { "problem", _failures >= MaxFailures ? _problem : null } });
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace TermoGauge
{
    /// <summary>
    /// The window, the tray icon and the link with the page. The fans and lights run without the window,
    /// which may be hidden behind the tray icon.
    /// </summary>
    public sealed class MainWindow : Form
    {
        private const string Host = "termogauge.local";
        private const int HistoryLength = 600;
        private readonly WebView2 _view = new WebView2();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly NotifyIcon _tray = new NotifyIcon();
        private readonly Settings _settings = Settings.Load(AppPaths.Settings);
        private readonly FanController _fans;
        private readonly SensorService _sensors;
        private readonly LightingController _lights;
        private readonly KeyboardService _keyboard;
        private Dictionary<string, object> _places;
        private static readonly string Version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        private readonly RegisteredWaitHandle _showRequest;
        private readonly RegisteredWaitHandle _exitRequest;
        private readonly System.Threading.Timer _heartbeat;
        private readonly Dictionary<string, List<float?>> _history = new Dictionary<string, List<float?>>();   // By the id of each temperature.
        private readonly HashSet<string> _notified = new HashSet<string>();
        private string _lastLights, _trayText;
        private object _system;
        private bool _pageReady, _exiting;
        private int _silence;

        public MainWindow(EventWaitHandle show, EventWaitHandle exit)
        {
            Text = "TermoGauge " + Version;
            BackColor = Color.FromArgb(0x16, 0x18, 0x1b);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1280, 780);
            MinimumSize = new Size(480, 520);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { Icon = SystemIcons.Application; }
            _view.Dock = DockStyle.Fill;
            _view.DefaultBackgroundColor = BackColor;
            Controls.Add(_view);

            CreateHandle();   // Readings arrive through it, also while the window is hidden.

            _tray.Icon = Icon;
            _tray.Text = "TermoGauge";
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (s, e) => { FillTrayMenu(); e.Cancel = false; };
            _tray.DoubleClick += (s, e) => Reveal();
            _tray.BalloonTipClicked += (s, e) => Reveal();
            _tray.Visible = true;

            _settings.ShareFans(AppPaths.Shared);
            _fans = new FanController(_settings, Watchdog.Engaged, () => Ui(SaveAndShare));
            _sensors = new SensorService(r => { Interlocked.Exchange(ref _silence, 0); Ui(() => OnReading(r)); }, _fans, Path.Combine(AppPaths.UserData, "dust.json"));
            _lights = new LightingController(_settings, s => Ui(() => OnLights(s)));
            _keyboard = new KeyboardService(_settings, (type, data) => Ui(() => Send(type, data)), () => Ui(SaveAndShare), null, null, null, Path.Combine(AppPaths.Shared, "keyboard-user.txt"));
            _keyboard.Restarted += () => { _lights.StartEffects(); Ui(() => Send("effectsStart", _lights.EffectSeconds)); };
            _sensors.Start();
            _keyboard.Start();
            _lights.Start();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                SlotReport.Places places = SlotReport.Write();
                Ui(() => { _places = new Dictionary<string, object> { { "memory", places.Memory }, { "drives", places.Drives }, { "sticks", places.Sticks }, { "free", places.Free }, { "version", Version } }; Send("places", _places); });
                try { object system = SystemInfo.Read(); Ui(() => { _system = system; Send("system", system); }); } catch (Exception ex) { Log.Write("System details not read", ex); }
            });
            _showRequest = ThreadPool.RegisterWaitForSingleObject(show, (s, t) => Ui(Reveal), null, -1, false);
            _exitRequest = ThreadPool.RegisterWaitForSingleObject(exit, (s, t) => Ui(Exit), null, -1, true);
            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.SessionSwitch += OnSession;
            _heartbeat = new System.Threading.Timer(_ => CheckHeartbeat(), null, 5000, 1000);
        }

        /// <summary>
        /// If the sensor thread hangs while it controls fans, nobody is watching the temperature any more.
        /// Ending the process lets the watchdog set the fans to full speed. Counts seconds awake, so sleep does not matter.
        /// </summary>
        private void CheckHeartbeat()
        {
            if (Interlocked.Increment(ref _silence) < 40 || _fans.Paused || !_fans.Engaged) return;
            Log.Write("Sensors stopped answering", new TimeoutException("40 seconds without a reading"));
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }

        // ---- Window and tray ----

        private void Reveal()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            StartPage();
        }

        private async void StartPage()
        {
            try
            {
                Rectangle area = Screen.FromControl(this).WorkingArea;
                if (Width > area.Width || Height > area.Height) WindowState = FormWindowState.Maximized;

                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, AppPaths.UserData, null);
                await _view.EnsureCoreWebView2Async(environment);
                CoreWebView2 web = _view.CoreWebView2;
                web.Settings.AreDevToolsEnabled = false;
                web.Settings.AreDefaultContextMenusEnabled = false;
                web.Settings.IsStatusBarEnabled = false;
                web.Settings.AreHostObjectsAllowed = false;
                web.Settings.IsPasswordAutosaveEnabled = false;
                web.Settings.IsGeneralAutofillEnabled = false;
                ShowTheme();
                web.SetVirtualHostNameToFolderMapping(Host, AppPaths.Ui, CoreWebView2HostResourceAccessKind.Deny);
                web.NavigationStarting += (s, a) => { if (!a.Uri.StartsWith("https://" + Host + "/", StringComparison.Ordinal)) a.Cancel = true; };
                web.FrameNavigationStarting += (s, a) => a.Cancel = true;
                web.NewWindowRequested += (s, a) => a.Handled = true;
                web.ProcessFailed += (s, a) => { Log.Write("The page stopped", new Exception(a.ProcessFailedKind.ToString())); if (a.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) web.Reload(); };
                web.WebMessageReceived += (s, a) => { if (a.Source.StartsWith("https://" + Host + "/index.html", StringComparison.Ordinal)) OnCommand(a.TryGetWebMessageAsString()); };
                web.PermissionRequested += (s, a) => a.State = CoreWebView2PermissionState.Deny;
                web.Navigate("https://" + Host + "/index.html?v=100c");
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                Log.Write("WebView2 missing", ex);
                MessageBox.Show("TermoGauge needs the Microsoft Edge WebView2 Runtime, which normally comes with Windows 11.", "TermoGauge", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Exit();
            }
            catch (Exception ex) { Program.Fail(ex); Exit(); }
        }

        private void FillTrayMenu()
        {
            ToolStripItemCollection items = _tray.ContextMenuStrip.Items;
            items.Clear();
            string language;
            lock (_settings) language = _settings.Language;
            Func<string, string> say = text => Texts.Say(text, language);
            items.Add(say("Open TermoGauge"), null, (s, e) => Reveal());
            items.Add(new ToolStripSeparator());
            string active;
            lock (_settings) active = _settings.Active;
            foreach (string name in new[] { Settings.Default }.Concat(Settings.ProfileNames))
            {
                string chosen = name;
                items.Add(new ToolStripMenuItem(say(name), null, (s, e) => { Change(() => _settings.Active = chosen); NudgeLights(); }) { Checked = name == active });
            }
            bool enabled, dark;
            lock (_settings) { enabled = _settings.LightsEnabled; dark = _settings.AllDark; }
            if (enabled) items.Add(new ToolStripMenuItem(say("All lights off"), null, (s, e) => { Change(() => _settings.AllDark = !dark); NudgeLights(); }) { Checked = dark });
            items.Add(new ToolStripSeparator());
            items.Add(say("Exit"), null, (s, e) => Exit());
        }

        private void Exit() { _exiting = true; Close(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.WindowsShutDown) { _shuttingDown = true; DarkWithPc(true); }
            bool explain = false, stay;
            lock (_settings)
            {
                stay = _settings.KeepRunning && (_settings.Active != Settings.Default || _settings.LightsEnabled);
                if (e.CloseReason == CloseReason.UserClosing && !_exiting && stay && !_settings.TrayExplained) explain = _settings.TrayExplained = true;
            }
            if (e.CloseReason == CloseReason.UserClosing && !_exiting && stay)
            {
                e.Cancel = true;
                _fans.CancelTest();
                _lights.Find(null);
                Hide();
                if (explain)
                {
                    _settings.Save(AppPaths.Settings);
                    _tray.ShowBalloonTip(8000, Texts.Say("TermoGauge is still running", _settings.Language), Texts.Say("It keeps your fans and lights under control from here. Right-click this icon to exit.", _settings.Language), ToolTipIcon.Info);
                }
            }
            base.OnFormClosing(e);
        }

        private bool _shuttingDown;

        /// <summary>Another app or the person can still stop a shutdown. Windows then says so, and the lights come back.</summary>
        protected override void WndProc(ref Message m)
        {
            const int endSession = 0x16;
            base.WndProc(ref m);
            if (m.Msg != endSession || m.WParam != IntPtr.Zero || !_shuttingDown) return;
            _shuttingDown = false;
            if (!_away) Hold(false);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _pageReady = false;
            _heartbeat.Dispose();
            Hide();
            _tray.Visible = false;
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.SessionSwitch -= OnSession;
            _showRequest.Unregister(null);
            _exitRequest.Unregister(null);
            _sensors.Dispose();   // First: this gives the fans back to the BIOS.
            _lights.Dispose();
            _keyboard.Dispose();
            _tray.Dispose();
            base.OnFormClosed(e);
        }

        /// <summary>The board resets its fan chip during sleep, so control stops before it and starts again after.</summary>
        private void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) { _fans.Paused = true; DarkWithPc(false); Hold(true); Thread.Sleep(300); }
            else if (e.Mode == PowerModes.Resume) ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(5000); if (!_away) Hold(false); });
        }

        private volatile bool _away;

        private void Hold(bool on) { _fans.Paused = on; _lights.Paused = on; _keyboard.Paused = on; }

        /// <summary>Windows gives an app about two seconds before the PC sleeps, so the two take their time side by side.</summary>
        private void DarkWithPc(bool shutdown)
        {
            lock (_settings) if (!_settings.DarkWithPc) return;
            // The S98 goes dark by itself while the PC sleeps and wakes up with its color, so nothing is stored on it then.
            var keyboard = new Thread(() => { if (shutdown) _keyboard.GoDark(1500); }) { IsBackground = true };
            keyboard.Start();
            _lights.GoDark(1200);
            keyboard.Join(1500);
            _settings.Save(AppPaths.Settings);
        }

        /// <summary>When another person takes over the screen, their own TermoGauge controls the fans and lights.</summary>
        private void OnSession(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.ConsoleDisconnect) { _away = true; Hold(true); }
            else if (e.Reason == SessionSwitchReason.ConsoleConnect) { _away = false; Hold(false); }
        }

        // ---- From the background threads ----

        private void Ui(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch (InvalidOperationException) { }   // The window closed meanwhile.
        }

        private void OnReading(Dictionary<string, object> reading)
        {
            object temps, alerts;
            if (reading.TryGetValue("temps", out temps))
            {
                List<float?> values = ((List<object>)temps).Cast<Dictionary<string, object>>().Take(2).Select(t => (float?)t["value"]).ToList();
                foreach (Dictionary<string, object> t in (List<object>)temps)
                {
                    List<float?> past;
                    if (!_history.TryGetValue((string)t["id"], out past)) _history[(string)t["id"]] = past = new List<float?>();
                    past.Add((float?)t["value"]);
                    if (past.Count > HistoryLength) past.RemoveAt(0);
                }
                float? hottest = values.Max();   // Of the processor and the graphics card.
                _lights.SetTemperature(hottest);
                _keyboard.SetTemperature(hottest);
                string text = "TermoGauge" + (values[0].HasValue ? "\nCPU " + Math.Round(values[0].Value) + " °C" : "") + (values[1].HasValue ? "\nGPU " + Math.Round(values[1].Value) + " °C" : "");
                if (text != _trayText) _tray.Text = _trayText = text;
            }
            if (reading.TryGetValue("alerts", out alerts)) Notify(((List<object>)alerts).Cast<Dictionary<string, object>>().ToList());
            Send("reading", reading);
        }

        /// <summary>A Windows notification for serious alerts, once each, and only while the window is not in front.</summary>
        private void Notify(List<Dictionary<string, object>> alerts)
        {
            List<Dictionary<string, object>> hot = alerts.Where(a => (string)a["level"] == "hot").ToList();
            _notified.RemoveWhere(id => hot.All(a => (string)a["id"] != id));
            foreach (Dictionary<string, object> a in hot)
                if (_notified.Add((string)a["id"]) && ActiveForm != this) 
                {
                    // The page knows the languages, so it sends the text back translated.
                    if (_pageReady) Send("notify", a); else _tray.ShowBalloonTip(10000, (string)a["title"], (string)a["text"], ToolTipIcon.Warning);
                }
        }

        private void OnLights(Dictionary<string, object> state)
        {
            string text = _json.Serialize(state);
            if (text == _lastLights) return;
            _lastLights = text;
            Send("lights", state);
        }

        // ---- The page ----

        private void Send(string type, object data)
        {
            if (!_pageReady || _view.CoreWebView2 == null) return;
            _view.CoreWebView2.PostWebMessageAsJson(_json.Serialize(new Dictionary<string, object> { { "type", type }, { "data", data } }));
        }

        private void ShareState()
        {
            Dictionary<string, object> state;
            lock (_settings)
                state = new Dictionary<string, object>
                {
                    { "active", _settings.Active }, { "profiles", _settings.Profiles }, { "names", new[] { Settings.Default }.Concat(Settings.ProfileNames).ToArray() },
                    { "factory", Settings.ProfileNames.ToDictionary(n => n, Settings.Factory) },
                    { "curveTemps", Settings.CurveTemps }, { "lightsEnabled", _settings.LightsEnabled }, { "lights", _settings.Lights }, { "allDark", _settings.AllDark }, { "paces", _settings.Paces }, { "memoryAllowed", _settings.MemoryLightsAllowed }, { "keyboardOn", _settings.Keyboard.On },
                    { "keepRunning", _settings.KeepRunning }, { "theme", _settings.Theme }, { "language", _settings.Language }, { "darkWithPc", _settings.DarkWithPc }, { "needsRestart", Watchdog.NeedsRestart }, { "fanNames", _settings.FanNames }, { "frontFan", _settings.FrontFan }, { "cooler", _settings.Cooler }, { "frontFans", _settings.FrontFans }, { "tourSeen", _settings.TourSeen }
                };
            Send("state", state);
        }

        private void SaveAndShare()
        {
            lock (_settings) { _settings.Checked(); _settings.Save(AppPaths.Settings); }
            ShareState();
        }

        private void Change(Action change)
        {
            lock (_settings) change();
            SaveAndShare();
        }

        private void OnCommand(string text)
        {
            try
            {
                var m = _json.Deserialize<Dictionary<string, object>>(text ?? "");
                object raw;
                Func<string, string> str = key => m.TryGetValue(key, out raw) ? raw as string : null;
                Func<string, bool> on = key => m.TryGetValue(key, out raw) && raw is bool && (bool)raw;
                switch (str("cmd"))
                {
                    case "ready":
                        _pageReady = true;
                        ShareState();
                        Send("history", _history);
                        if (_system != null) Send("system", _system);
                        if (_places != null) Send("places", _places);
                        Send("effectsStart", _lights.EffectSeconds);
                        _lastLights = null;
                        _keyboard.ShareState();
                        break;
                    case "profile": Change(() => _settings.Active = str("name")); NudgeLights(); break;
                    case "curve": SetCurve(str("profile"), str("role"), ((System.Collections.ArrayList)m["points"]).Cast<object>().Select(Convert.ToInt32).ToArray()); break;
                    case "cleaned": _sensors.Dust.Cleaned(); break;
                    case "resetPeaks": _sensors.ResetPeaks(); break;
                    case "test": _fans.RequestTest(); break;
                    case "cancelTest": _fans.CancelTest(); break;
                    case "light":
                        Change(() =>
                        {
                            Profile p;
                            _settings.AllDark = false;   // Whoever chooses a light wants to see it.
                            if (!_settings.Profiles.TryGetValue(str("profile") ?? "", out p)) return;
                            var light = new Light { Mode = str("mode"), Color = str("color"), Brightness = Convert.ToInt32(m["brightness"]), Speed = Convert.ToInt32(m["speed"]), ByTemperature = on("byTemperature") };
                            if (string.IsNullOrEmpty(str("device"))) p.Light = light; else p.Own[str("device")] = light;
                        });
                        NudgeLights();
                        break;
                    case "pace":   // The person showed the lights what the keyboard does.
                        Change(() => _settings.Paces[str("mode") + "/" + Convert.ToInt32(m["speed"])] = new Pace { Turns = Convert.ToDouble(m["turns"]), Offset = Convert.ToDouble(m["offset"]) });
                        _lights.Nudge();
                        break;
                    case "linkLights":   // All lights as one again, with the light sent just before.
                        Change(() => { Profile p; if (_settings.Profiles.TryGetValue(str("profile") ?? "", out p)) p.Own.Clear(); });
                        NudgeLights();
                        break;
                    case "unlinkLights":   // Each device starts from what it shows now.
                        Change(() =>
                        {
                            Profile p;
                            if (!_settings.Profiles.TryGetValue(str("profile") ?? "", out p)) return;
                            foreach (string device in ((System.Collections.ArrayList)m["devices"]).OfType<string>())
                                if (!p.Own.ContainsKey(device)) p.Own[device] = p.Light.Copy();
                        });
                        NudgeLights();
                        break;
                    case "notify": if (!string.IsNullOrEmpty(str("title"))) _tray.ShowBalloonTip(10000, str("title"), str("text") ?? "", ToolTipIcon.Warning); break;
                    case "language": Change(() => _settings.Language = str("language")); break;
                    case "darkWithPc": Change(() => _settings.DarkWithPc = on("on")); break;
                    case "theme": Change(() => _settings.Theme = str("theme")); ShowTheme(); break;
                    case "lightsEnabled": Change(() => { _settings.LightsEnabled = on("on"); _settings.AllDark = false; }); NudgeLights(); break;
                    case "allowMemory": Change(() => _settings.MemoryLightsAllowed = on("on")); _lights.Refresh(); break;
                    case "allDark": Change(() => _settings.AllDark = on("on")); NudgeLights(); break;
                    case "keyboardLights": Change(() => _settings.Keyboard.On = on("on")); NudgeLights(); break;
                    case "lightPart": SetLightPart(str("key"), str("label"), on("on")); break;
                    case "find": _lights.Find(str("key")); break;
                    case "closeRival": ThreadPool.QueueUserWorkItem(_ => _lights.CloseRival()); break;
                    case "refreshLights": _lights.Refresh(); break;
                    case "fanName": Change(() => { if (string.IsNullOrWhiteSpace(str("name"))) _settings.FanNames.Remove(str("id")); else _settings.FanNames[str("id")] = str("name").Trim(); }); break;
                    case "frontFan": Change(() => _settings.FrontFan = str("id")); break;
                    case "frontFans": Change(() => { _settings.FrontFans = Convert.ToInt32(m["count"]); _settings.Checked(); }); break;
                    case "cooler": Change(() => _settings.Cooler = str("type") ?? ""); break;
                    case "tourSeen": Change(() => _settings.TourSeen = true); break;
                    case "saveCopy": BeginInvoke((Action)SaveCopy); break;   // Not here: the page waits until its message is dealt with.
                    case "loadCopy": bool onlyThisPc = on("onlyThisPc"); BeginInvoke((Action)(() => LoadCopy(onlyThisPc))); break;
                    case "restore": Change(_settings.Restore); ShowTheme(); NudgeLights(); break;
                    case "keepRunning": Change(() => _settings.KeepRunning = on("on")); break;
                }
            }
            catch (Exception ex) { Log.Write("Command not understood", ex); ShareState(); }
        }

        private void SaveCopy()
        {
            using (var dialog = new SaveFileDialog { FileName = "TermoGauge copy " + DateTime.Now.ToString("yyyy-MM-dd") + ".json", Filter = "TermoGauge (*.json)|*.json", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(dialog.FileName, SettingsCopy.Write(_settings, _sensors.Dust.Text, SettingsCopy.ThisBoard())); Send("copy", "Copy saved. Keep it outside this PC."); }
                catch (Exception ex) { Log.Write("Copy not saved", ex); Send("copy", "The copy could not be saved there."); }
            }
        }

        private void LoadCopy(bool onlyThisPc)
        {
            using (var dialog = new OpenFileDialog { Filter = "TermoGauge (*.json)|*.json", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    SettingsCopy copy = SettingsCopy.Read(dialog.FileName);
                    bool same = false;
                    Change(() => { same = copy.ApplyTo(_settings, SettingsCopy.ThisBoard(), onlyThisPc); });
                    if (same) { if (copy.Dust != null) _sensors.Dust.Replace(copy.Dust); _settings.ShareFans(AppPaths.Shared); }
                    ShowTheme();
                    _lights.Refresh();
                    NudgeLights();
                    Send("copy", same ? "Copy loaded." : onlyThisPc ? "That copy is from another motherboard, so nothing was taken from it." : "Copy loaded. It is from another motherboard, so test the fans and identify the connectors here.");
                }
                catch (InvalidDataException ex) { Send("copy", ex.Message); }
                catch (Exception ex) { Log.Write("Copy not loaded", ex); ShareState(); }
            }
        }

        /// <summary>The page follows the color scheme that the browser part reports.</summary>
        private void ShowTheme()
        {
            string theme;
            lock (_settings) theme = _settings.Theme;
            if (_view.CoreWebView2 != null) _view.CoreWebView2.Profile.PreferredColorScheme = theme == "light" ? CoreWebView2PreferredColorScheme.Light : theme == "system" ? CoreWebView2PreferredColorScheme.Auto : CoreWebView2PreferredColorScheme.Dark;
            object light = theme == "system" ? Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) : null;
            int dark = theme == "light" || (light is int && (int)light == 1) ? 0 : 1;
            try { DwmSetWindowAttribute(Handle, 20, ref dark, 4); } catch (Exception) { }   // The title bar. Older Windows lacks this.
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private void NudgeLights() { _lights.Nudge(); _keyboard.Nudge(); }

        private void SetCurve(string profile, string role, int[] points)
        {
            Change(() =>
            {
                Profile p;
                if (!_settings.Profiles.TryGetValue(profile ?? "", out p)) return;
                if (role == "cpu") p.CpuCurve = points; else if (role == "case") p.CaseCurve = points;
            });
        }

        private void SetLightPart(string key, string label, bool on)
        {
            if (string.IsNullOrEmpty(key)) return;
            Change(() =>
            {
                LightPart part = _settings.Lights.FirstOrDefault(l => l.Key == key);
                if (part == null) _settings.Lights.Add(part = new LightPart { Key = key });
                part.Label = (label ?? "").Trim();
                if (part.Label.Length > 40) part.Label = part.Label.Substring(0, 40);
                part.On = on;
            });
            _lights.Nudge();
        }
    }
}

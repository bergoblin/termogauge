using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace TermoGauge
{
    /// <summary>
    /// A second copy of the app that only waits. If the main one dies while it was controlling fans,
    /// the chip would keep the last speed forever, so this copy sets those fans to full speed.
    /// </summary>
    public static class Watchdog
    {
        private static string Marker { get { return Path.Combine(AppPaths.UserData, "fans-in-use.txt"); } }
        private static Process _process;

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        /// <summary>
        /// True when a run since Windows started ended without giving the fans back.
        /// The chip then no longer holds the BIOS setting, and only a restart brings it back.
        /// </summary>
        public static bool LeftBehind { get { return File.Exists(Marker) && File.GetLastWriteTimeUtc(Marker) > DateTime.UtcNow.AddMilliseconds(-(double)GetTickCount64()); } }
        public static readonly bool NeedsRestart = LeftBehind;
        private static void Forget() { if (!NeedsRestart) try { File.Delete(Marker); } catch (Exception ex) { Log.Write("Marker not deleted", ex); } }

        public static void Engaged(bool engaged)
        {
            if (!engaged) { Forget(); return; }
            try
            {
                SafeFile.Write(Marker, DateTime.Now.ToString("s"));
                if (_process == null || _process.HasExited)
                    _process = Process.Start(new ProcessStartInfo(Path.Combine(AppPaths.Root, "TermoGauge.exe"), "--watchdog " + Process.GetCurrentProcess().Id) { UseShellExecute = false });
            }
            catch (Exception ex) { Log.Write("Watchdog not started", ex); }
        }

        public static void Run(int parent)
        {
            try { using (Process p = Process.GetProcessById(parent)) p.WaitForExit(); }
            catch (ArgumentException) { }   // Already gone.
            if (!LeftBehind) return;
            Thread.Sleep(500);
            var computer = new Computer { IsMotherboardEnabled = true };
            computer.Open();
            foreach (IHardware chip in computer.Hardware.SelectMany(h => h.SubHardware))
            {
                chip.Update();
                foreach (ISensor fan in chip.Sensors.Where(s => s.SensorType == SensorType.Fan && s.Value > 0))
                {
                    ISensor control = chip.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Control && s.Index == fan.Index);
                    if (control != null && control.Control != null) control.Control.SetSoftware(100);
                }
            }
            Log.Write("TermoGauge ended unexpectedly; fans were set to full speed", new Exception("Watchdog"));
            // A normal exit would close the library, which would restore the stale speed.
            Process.GetCurrentProcess().Kill();
        }
    }
}

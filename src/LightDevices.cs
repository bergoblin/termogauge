using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using HidSharp;

namespace TermoGauge
{
    /// <summary>Something with lights. Every zone shows one color at a time, given as 0xRRGGBB.</summary>
    public interface ILightDevice : IDisposable
    {
        bool IsMemory { get; }
        IList<string> Zones { get; }
        /// <summary>How many lights the zone shows separately.</summary>
        int Lights(int zone);
        void Begin();
        /// <summary>One color for each light of each zone.</summary>
        void Show(int[][] colors);
        /// <summary>Stops the control. A board keeps the resting color, memory returns to its own effect.</summary>
        void End(int[] restingColors);
    }

    /// <summary>A 64-byte feature report channel, so that tests can stand in for the chip.</summary>
    public interface IReportChannel : IDisposable
    {
        void Send(byte[] report);
        byte[] Receive();
    }

    /// <summary>
    /// The IT5702 light controller on Gigabyte boards, reached through its internal USB connection.
    /// Only live colors are sent. The commands that save to its flash memory, set the calibration
    /// or change the strip length are not in the list of allowed ones, so they can never go out.
    /// </summary>
    public sealed class GigabyteLights : ILightDevice
    {
        public const int Length = 64;
        private const byte Report = 0xCC;
        private const byte Info = 0x60, Apply = 0x28, Beat = 0x31, StripMode = 0x32, LampArray = 0x48, FirstEffect = 0x20, LastEffect = 0x27;
        private const int StripLeds = 32, LedsPerPacket = 19, LedsPerFan = 8;
        private static readonly byte[] Strips = { 0x58, 0x59 };
        private static readonly int[] Single = { 1, 2, 4 };
        private static readonly string[] Names = { "D_LED1", "D_LED2", "LED_C1", "LED_CPU", "LED_C2" };

        private readonly IReportChannel _channel;
        private readonly byte[][] _order = new byte[2][];
        private int[][] _shown;
        private bool _lampArray;

        public bool IsMemory { get { return false; } }
        public IList<string> Zones { get { return Names; } }
        /// <summary>Strips repeat after eight lights, which is one fan, so that fans in a row look alike.</summary>
        public int Lights(int zone) { return zone < Strips.Length ? LedsPerFan : 1; }
        public string Description { get; private set; }

        private sealed class HidChannel : IReportChannel
        {
            private readonly HidStream _stream;
            public HidChannel(HidStream stream) { _stream = stream; }
            public void Send(byte[] report) { _stream.SetFeature(report); }
            public byte[] Receive() { var b = new byte[Length]; b[0] = Report; _stream.GetFeature(b); return b; }
            public void Dispose() { _stream.Dispose(); }
        }

        public static GigabyteLights Find()
        {
            foreach (HidDevice d in DeviceList.Local.GetHidDevices(0x048D, 0x5702, null, null))
            {
                try
                {
                    HidStream stream;
                    if (d.GetMaxFeatureReportLength() != Length || !d.GetReportDescriptor().FeatureReports.Any(r => r.ReportID == Report) || !d.TryOpen(out stream)) continue;
                    var channel = new HidChannel(stream);
                    try { return new GigabyteLights(channel); } catch (Exception ex) { channel.Dispose(); Log.Write("Board lights not recognized", ex); }
                }
                catch (Exception ex) { Log.Write("Board lights not opened", ex); }
            }
            return null;
        }

        /// <summary>
        /// The same as unplugging the controller and plugging it in again, for one that is there but no longer answers after sleep.
        /// It only drives lights, so nothing else on the board notices.
        /// </summary>
        public static void Restart()
        {
            HidDevice d = DeviceList.Local.GetHidDevices(0x048D, 0x5702, null, null).FirstOrDefault();
            string usb = d == null ? null : SlotReport.UsbParent(d.DevicePath);
            if (usb == null || !usb.StartsWith(@"USB\VID_048D&PID_5702", StringComparison.OrdinalIgnoreCase)) return;
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "/restart-device \"" + usb + "\"") { UseShellExecute = false, CreateNoWindow = true };
            using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(start)) p.WaitForExit(10000);
            Log.Write("Light controller restarted", new IOException("It was there but did not answer: " + usb));
        }

        public GigabyteLights(IReportChannel channel)
        {
            _channel = channel;
            Command(Info, 0, 0);
            byte[] r = channel.Receive();
            Description = Encoding.ASCII.GetString(r, 12, 28).Split('\0')[0];
            if (!Description.StartsWith("IT5702-GIGABYTE", StringComparison.Ordinal)) throw new IOException("Unknown light controller: " + Description);
            _lampArray = (r[11] & 2) != 0;
            _order[0] = Order(r, 44);
            _order[1] = Order(r, 48);
        }

        /// <summary>Where blue, green and red go in each group of three bytes. The board stores it for every strip.</summary>
        private static byte[] Order(byte[] r, int at)
        {
            var o = new[] { r[at], r[at + 1], r[at + 2] };
            return o.OrderBy(b => b).SequenceEqual(new byte[] { 0, 1, 2 }) ? o : new byte[] { 2, 0, 1 };   // Otherwise the usual green, red, blue.
        }

        public static bool IsAllowed(byte command)
        {
            return command == Info || command == Apply || command == Beat || command == StripMode || command == LampArray
                || (command >= FirstEffect && command <= LastEffect) || Strips.Contains(command);
        }

        private void Send(byte[] report)
        {
            if (report.Length != Length || report[0] != Report || !IsAllowed(report[1])) throw new InvalidOperationException("This light command is not allowed");
            _channel.Send(report);
        }

        private void Command(byte command, byte a, byte b)
        {
            var r = new byte[Length];
            r[0] = Report; r[1] = command; r[2] = a; r[3] = b;
            Send(r);
        }

        public void Begin()
        {
            if (_lampArray) Command(LampArray, 0, 0);   // Windows would otherwise color the lights as well.
            for (byte e = FirstEffect; e <= LastEffect; e++) Command(e, 0, 0);
            Command(Apply, 0xFF, 0);
            Command(Beat, 0, 0);
            Command(StripMode, 3, 0);   // Both strips take their colors from us instead of from an effect.
            Thread.Sleep(50);
            _shown = null;
        }

        public void Show(int[][] colors)
        {
            for (int s = 0; s < Strips.Length; s++) if (_shown == null || !_shown[s].SequenceEqual(colors[s])) Strip(s, colors[s]);
            int changed = 0;
            for (int i = 0; i < Single.Length; i++)
            {
                int color = colors[Strips.Length + i][0];
                if (_shown != null && _shown[Strips.Length + i][0] == color) continue;
                var r = new byte[Length];
                r[0] = Report;
                r[1] = (byte)(FirstEffect + Single[i]);
                r[2] = (byte)(1 << Single[i]);
                r[11] = 1;      // A steady color
                r[12] = 255;    // at full brightness, since the color already holds it.
                r[14] = (byte)color; r[15] = (byte)(color >> 8); r[16] = (byte)(color >> 16);
                Send(r);
                changed |= r[2];
            }
            if (changed != 0) Command(Apply, (byte)changed, 0);
            _shown = colors.Select(c => (int[])c.Clone()).ToArray();
        }

        private void Strip(int strip, int[] colors)
        {
            byte[] order = _order[strip];
            for (int first = 0; first < StripLeds; first += LedsPerPacket)
            {
                int count = Math.Min(LedsPerPacket, StripLeds - first);
                var r = new byte[Length];
                r[0] = Report; r[1] = Strips[strip];
                r[2] = (byte)(first * 3); r[3] = (byte)((first * 3) >> 8);
                r[4] = (byte)(count * 3);
                for (int i = 0; i < count; i++)
                {
                    int color = colors[(first + i) % colors.Length];
                    r[5 + i * 3 + order[0]] = (byte)color;
                    r[5 + i * 3 + order[1]] = (byte)(color >> 8);
                    r[5 + i * 3 + order[2]] = (byte)(color >> 16);
                }
                Send(r);
            }
        }

        public void End(int[] restingColors) { if (_shown != null) Show(restingColors.Select((c, z) => Enumerable.Repeat(c, Lights(z)).ToArray()).ToArray()); }
        public void Dispose() { _channel.Dispose(); }
    }
}

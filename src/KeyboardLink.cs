using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HidSharp;

namespace TermoGauge
{
    /// <summary>The configuration channel of a keyboard: feature reports out and back, input reports as events.</summary>
    public interface IKeyboardPort : IDisposable
    {
        void SetFeature(byte[] report);
        void GetFeature(byte[] report);
        event Action<byte[]> Input;
    }

    /// <summary>The Royal Kludge S98, connected by cable.</summary>
    public sealed class S98Port : IKeyboardPort
    {
        public const int VendorId = 0x258A;
        public const int ReportLength = 520;   // The report number and 519 bytes.
        private static readonly int[] Products = { 431, 447, 547, 548, 555, 559, 560, 575, 577 };
        private readonly List<HidStream> _streams = new List<HidStream>();
        private readonly HidStream _main;
        private volatile bool _closed;

        public event Action<byte[]> Input;

        private static IEnumerable<HidDevice> Parts()
        {
            return DeviceList.Local.GetHidDevices(VendorId, null, null, null).Where(d => Products.Contains(d.ProductID));
        }

        private static int Length(Func<int> read) { try { return read(); } catch (Exception) { return 0; } }

        public static HidDevice Find() { return Parts().FirstOrDefault(d => Length(d.GetMaxFeatureReportLength) == ReportLength); }

        public S98Port(HidDevice device)
        {
            HidStream main;
            if (!device.TryOpen(out main)) throw new IOException("The keyboard is in use by another app");
            _main = main;
            Listen(device, main);
            // Windows splits the keyboard into parts; its confirmations may arrive on another one. Typing itself is not readable.
            foreach (HidDevice part in Parts().Where(d => d.DevicePath != device.DevicePath && d.ProductID == device.ProductID && Length(d.GetMaxInputReportLength) > 0))
            {
                HidStream stream;
                if (!Confirms(part) || !part.TryOpen(out stream)) continue;
                Listen(part, stream);
            }
        }

        private static bool Confirms(HidDevice part)
        {
            try { return part.GetReportDescriptor().InputReports.Any(r => r.ReportID == 9); } catch (Exception) { return false; }
        }

        private void Listen(HidDevice part, HidStream stream)
        {
            _streams.Add(stream);
            int length = Length(part.GetMaxInputReportLength);
            if (length <= 0) return;
            stream.ReadTimeout = Timeout.Infinite;
            new Thread(() =>
            {
                var buffer = new byte[length];
                try
                {
                    while (!_closed)
                    {
                        int n = stream.Read(buffer, 0, buffer.Length);
                        Action<byte[]> handler = Input;
                        if (n > 0 && buffer[0] == 9 && handler != null) handler(buffer.Take(n).ToArray());
                    }
                }
                catch (Exception) { }   // Unplugged or closed.
            }) { IsBackground = true, Name = "Keyboard input" }.Start();
        }

        public void SetFeature(byte[] report) { _main.SetFeature(report); }
        public void GetFeature(byte[] report) { _main.GetFeature(report); }

        public void Dispose()
        {
            _closed = true;
            foreach (HidStream s in _streams) try { s.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>The commands for the lights. Anything else, such as one for the keys or the firmware, is never sent.</summary>
    public static class S98
    {
        public const byte Report = 9;
        public const byte ReadSettings = 132, WriteSettings = 4, WriteColors = 10;

        public static bool IsAllowed(byte[] report) { return report != null && report.Length == S98Port.ReportLength && report[0] == Report && (report[1] == ReadSettings || report[1] == WriteSettings || report[1] == WriteColors); }

        /// <summary>Report number, command, three parameters, an index, the length and the data.</summary>
        public static byte[] Request(byte command, byte[] data, int length)
        {
            var r = new byte[S98Port.ReportLength];
            r[0] = Report;
            r[1] = command;
            r[4] = 1;
            r[6] = (byte)(length & 255);
            r[7] = (byte)(length >> 8);
            if (data != null) Array.Copy(data, 0, r, 8, data.Length);
            return r;
        }
    }
}

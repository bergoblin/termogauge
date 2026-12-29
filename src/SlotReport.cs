using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TermoGauge
{
    /// <summary>Writes where the memory sticks and the SSDs sit, as Windows and the board tell it. Serial numbers are left out.</summary>
    public static class SlotReport
    {
        /// <summary>Slot names of the sticks, such as A2, and of the drives by model. Only what is certain; the rest is left out.</summary>
        public sealed class Places
        {
            public readonly List<string> Memory = new List<string>(), Free = new List<string>();
            public readonly List<Dictionary<string, object>> Sticks = new List<Dictionary<string, object>>();
            public readonly Dictionary<string, Dictionary<string, object>> Drives = new Dictionary<string, Dictionary<string, object>>();
        }

        /// <summary>"P0 CHANNEL A" with "DIMM 1" is A2. Null if the board says it in another way.</summary>
        public static string MemorySlot(string bank, string device)
        {
            Match channel = Regex.Match((bank ?? "").Trim(), @"CHANNEL ([A-D])$", RegexOptions.IgnoreCase), slot = Regex.Match((device ?? "").Trim(), @"^DIMM ([01])$", RegexOptions.IgnoreCase);
            return channel.Success && slot.Success ? channel.Groups[1].Value.ToUpperInvariant() + (int.Parse(slot.Groups[1].Value) + 1) : null;
        }

        /// <summary>On the B550M DS3H family M2A has four lanes and M2B two, so two drives with four and two lanes tell their slots.</summary>
        public static Dictionary<string, string> DriveSlots(string board, IList<KeyValuePair<string, int>> lanes)
        {
            var slots = new Dictionary<string, string>();
            if (!(board ?? "").StartsWith("B550M DS3H", StringComparison.OrdinalIgnoreCase) || lanes.Count != 2 || lanes[0].Key == lanes[1].Key || lanes[0].Value + lanes[1].Value != 6 || Math.Abs(lanes[0].Value - lanes[1].Value) != 2) return slots;
            foreach (KeyValuePair<string, int> d in lanes) slots[d.Key] = d.Value == 4 ? "M2A" : "M2B";
            return slots;
        }

        [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Group; public uint Id; }
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
        [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(out uint parent, uint node, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, byte[] buffer, ref uint size, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);

        /// <summary>From \\?\hid#vid_1&pid_2#7&3#{class} to the USB device that it belongs to, or null.</summary>
        public static string UsbParent(string path)
        {
            string[] parts = (path ?? "").Replace(@"\\?\", "").Split('#');
            uint node;
            if (parts.Length < 3 || CM_Locate_DevNodeW(out node, string.Join(@"\", parts.Take(3)), 0) != 0) return null;
            string found = null;
            for (int level = 0; level < 3 && CM_Get_Parent(out node, node, 0) == 0; level++)
            {
                var id = new StringBuilder(400);
                if (CM_Get_Device_IDW(node, id, id.Capacity, 0) != 0 || !id.ToString().StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)) break;
                found = id.ToString();
                if (found.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0) break;   // Parts of a device lead on to the whole of it.
            }
            return found;
        }

        private static readonly Guid Pci = new Guid("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");
        private static readonly Guid Device = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
        private const uint Speed = 9, Width = 10, MaxSpeed = 11, MaxWidth = 12, Location = 15, Paths = 37;

        public static Places Write()
        {
            var places = new Places();
            var lanes = new List<KeyValuePair<string, int>>();
            var speeds = new Dictionary<string, int>();
            string board = "";
            try
            {
                var t = new StringBuilder("TermoGauge slot report, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + Environment.NewLine);
                t.AppendLine("[Memory]");
                try
                {
                    foreach (LibreHardwareMonitor.Hardware.MemoryDevice m in new LibreHardwareMonitor.Hardware.SMBios().MemoryDevices)
                    {
                        string slot = MemorySlot(m.BankLocator, m.DeviceLocator);
                        if (m.Size == 0) { if (slot != null) places.Free.Add(slot); continue; }
                        if (slot != null) places.Memory.Add(slot);
                        string part = (m.PartNumber ?? "").Trim();
                        places.Sticks.Add(new Dictionary<string, object> { { "slot", slot }, { "part", SystemInfo.MemoryMaker(m.ManufacturerName ?? "", part) + part }, { "size", m.Size / 1024 }, { "speed", (int)m.ConfiguredSpeed } });
                        t.AppendLine("  " + m.BankLocator + " | " + m.DeviceLocator + " | " + m.PartNumber + " | " + m.Size + " MB | slot " + (slot ?? "unknown"));
                    }
                }
                catch (Exception ex) { t.AppendLine("  not read: " + ex.Message); }
                Part(t, "Board", "SELECT * FROM Win32_BaseBoard", b => { board = Text(b, "Product"); t.AppendLine("  " + board); });
                Part(t, "Drives", "SELECT * FROM Win32_DiskDrive", d => { int speed, n = Drive(t, d, out speed); if (n > 0) speeds[Text(d, "Model")] = speed; if (n > 0) lanes.Add(new KeyValuePair<string, int>(Text(d, "Model"), n)); });
                Dictionary<string, string> slots = DriveSlots(board, lanes);
                foreach (KeyValuePair<string, int> d in lanes)
                {
                    string slot;
                    slots.TryGetValue(d.Key, out slot);
                    int speed;
                    speeds.TryGetValue(d.Key, out speed);
                    places.Drives[d.Key] = new Dictionary<string, object> { { "slot", slot }, { "to", slot == "M2A" ? "CPU" : slot == "M2B" ? "chipset" : null }, { "link", speed > 0 ? "PCIe " + speed + ".0 x" + d.Value : null } };
                    t.AppendLine("  " + d.Key + " is in " + (slot ?? "an unknown slot"));
                }
                SafeFile.Write(Path.Combine(AppPaths.Reports, "slot-report.txt"), t.ToString());
            }
            catch (Exception ex) { Log.Write("Slot report not written", ex); }
            return places;
        }

        private static void Part(StringBuilder t, string title, string wql, Action<ManagementBaseObject> show)
        {
            t.AppendLine("[" + title + "]");
            try
            {
                using (var searcher = new ManagementObjectSearcher(wql))
                using (ManagementObjectCollection found = searcher.Get())
                    foreach (ManagementBaseObject o in found) show(o);
            }
            catch (Exception ex) { t.AppendLine("  not read: " + ex.Message); }
        }

        private static string Text(ManagementBaseObject o, string name) { return (Convert.ToString(o[name]) ?? "").Trim(); }

        /// <summary>The number of lanes that the drive uses, or 0.</summary>
        private static int Drive(StringBuilder t, ManagementBaseObject d, out int speed)
        {
            speed = 0;
            t.AppendLine("  " + Text(d, "Model"));
            uint node;
            if (CM_Locate_DevNodeW(out node, Text(d, "PNPDeviceID"), 0) != 0) { t.AppendLine("    not located"); return 0; }
            int lanes = 0;
            // From the drive up to its controller, and on to the slot that holds it.
            for (int level = 0; level < 8; level++)
            {
                byte[] path = Read(node, Device, Paths);
                string where = path == null ? "" : Encoding.Unicode.GetString(path).Split('\0')[0];
                byte[] at = Read(node, Device, Location), width = Read(node, Pci, Width);
                if (lanes == 0 && width != null && width.Length >= 4)   // The first one is the drive's own controller.
                {
                    lanes = (int)BitConverter.ToUInt32(width, 0);
                    int.TryParse(Number(node, Speed), out speed);
                }
                t.AppendLine("    " + level + ": link x" + Number(node, Width) + " of x" + Number(node, MaxWidth) + ", speed " + Number(node, Speed) + " of " + Number(node, MaxSpeed)
                    + ", " + where + (at == null ? "" : ", " + Encoding.Unicode.GetString(at).Trim('\0')));
                uint parent;
                if (CM_Get_Parent(out parent, node, 0) != 0) break;
                node = parent;
            }
            return lanes;
        }

        private static string Number(uint node, uint id) { byte[] b = Read(node, Pci, id); return b == null || b.Length < 4 ? "?" : BitConverter.ToUInt32(b, 0).ToString(); }

        private static byte[] Read(uint node, Guid group, uint id)
        {
            var key = new PropertyKey { Group = group, Id = id };
            uint type, size = 4096;
            var buffer = new byte[size];
            if (CM_Get_DevNode_PropertyW(node, ref key, out type, buffer, ref size, 0) != 0 || size == 0) return null;
            Array.Resize(ref buffer, (int)size);
            return buffer;
        }
    }
}

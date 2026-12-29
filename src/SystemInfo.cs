using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace TermoGauge
{
    /// <summary>Identifies the board, BIOS, processor, memory, graphics card and drives. Serial numbers are never read.</summary>
    public static class SystemInfo
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetFirmwareType(out uint type);

        public static List<object> Read()
        {
            var groups = new List<object>();
            SMBios smbios = null;
            try { smbios = new SMBios(); } catch (Exception ex) { Log.Write("SMBIOS not read", ex); }

            Add(groups, "Motherboard", rows =>
            {
                if (smbios == null || smbios.Board == null) return;
                Row(rows, "Maker", smbios.Board.ManufacturerName);
                Row(rows, "Model", smbios.Board.ProductName);
                Row(rows, "Revision", IsPlaceholder(smbios.Board.Version) ? "Not reported by the board" : smbios.Board.Version);
            });
            Add(groups, "BIOS", rows =>
            {
                if (smbios != null && smbios.Bios != null)
                {
                    Row(rows, "Version", smbios.Bios.Version);
                    if (smbios.Bios.Date.HasValue) Row(rows, "Date", smbios.Bios.Date.Value.ToString("d MMMM yyyy", CultureInfo.InvariantCulture));
                    Row(rows, "Vendor", smbios.Bios.Vendor);
                }
                uint firmware;
                if (GetFirmwareType(out firmware)) Row(rows, "Boot mode", firmware == 2 ? "UEFI" : firmware == 1 ? "Legacy BIOS" : null);
                object secure = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", null);
                Row(rows, "Secure Boot", secure is int ? ((int)secure == 1 ? "On" : "Off") : "Not available");
            });
            Add(groups, "Processor", rows =>
            {
                foreach (ManagementBaseObject p in Query("SELECT * FROM Win32_Processor"))
                {
                    Row(rows, "Model", Text(p, "Name"));
                    Row(rows, "Cores", Text(p, "NumberOfCores") + " cores, " + Text(p, "NumberOfLogicalProcessors") + " threads");
                    Row(rows, "Socket", Text(p, "SocketDesignation"));
                    long l3;
                    if (long.TryParse(Text(p, "L3CacheSize"), out l3) && l3 > 0) Row(rows, "L3 cache", (l3 / 1024) + " MB");
                }
            });
            Add(groups, "RAM", rows =>
            {
                int n = 0;
                if (smbios != null)
                    foreach (MemoryDevice d in smbios.MemoryDevices.Where(d => d.Size > 0))
                        Row(rows, SlotReport.MemorySlot(d.BankLocator, d.DeviceLocator) ?? "Stick " + ++n, string.Join(", ", new[] { MemoryMaker(d.ManufacturerName ?? "", (d.PartNumber ?? "").Trim()) + (d.PartNumber ?? "").Trim(), d.Size / 1024 + " GB", d.ConfiguredSpeed + " MT/s" }));
                if (rows.Count > 0) return;
                foreach (ManagementBaseObject m in Query("SELECT * FROM Win32_PhysicalMemory"))
                {
                    n++;
                    long bytes;
                    long.TryParse(Text(m, "Capacity"), out bytes);
                    string part = Text(m, "PartNumber");
                    Row(rows, "Stick " + n, string.Join(", ", new[] { MemoryMaker(Text(m, "Manufacturer"), part) + part, (bytes >> 30) + " GB", Text(m, "ConfiguredClockSpeed") + " MT/s" }));
                }
            });
            Add(groups, "Graphics card", rows =>
            {
                foreach (ManagementBaseObject g in Query("SELECT * FROM Win32_VideoController"))
                {
                    if (!Text(g, "PNPDeviceID").StartsWith("PCI", StringComparison.OrdinalIgnoreCase)) continue;
                    string name = Text(g, "Name");
                    Row(rows, "Model", name);
                    long vram = VideoMemory(name);
                    if (vram > 0) Row(rows, "Memory", (vram >> 30) + " GB");
                    Row(rows, "Driver", Text(g, "DriverVersion"));
                }
            });
            Add(groups, "Drives", rows =>
            {
                foreach (ManagementBaseObject d in Query("SELECT * FROM Win32_DiskDrive"))
                {
                    long size;
                    if (!long.TryParse(Text(d, "Size"), out size) || Text(d, "InterfaceType") == "USB") continue;
                    Row(rows, Text(d, "Model"), Math.Round(size / 1e9) + " GB");
                }
            });
            Add(groups, "Windows", rows =>
            {
                foreach (ManagementBaseObject o in Query("SELECT * FROM Win32_OperatingSystem"))
                {
                    Row(rows, "Edition", Text(o, "Caption").Replace("Microsoft ", ""));
                    Row(rows, "Version", Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", null) as string);
                    Row(rows, "Build", Text(o, "BuildNumber"));
                }
            });
            return groups;
        }

        /// <summary>One group that fails must not hide the others.</summary>
        private static void Add(List<object> groups, string title, Action<List<object>> fill)
        {
            var rows = new List<object>();
            try { fill(rows); } catch (Exception ex) { Log.Write(title + " not read", ex); }
            if (rows.Count > 0) groups.Add(new Dictionary<string, object> { { "title", title }, { "rows", rows } });
        }

        private static void Row(List<object> rows, string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new[] { label, value.Trim() });
        }

        private static IEnumerable<ManagementBaseObject> Query(string wql)
        {
            using (var searcher = new ManagementObjectSearcher(wql))
            using (ManagementObjectCollection results = searcher.Get())
                return results.Cast<ManagementBaseObject>().ToList();
        }

        private static string Text(ManagementBaseObject o, string property)
        {
            object value = o[property];
            return value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }

        public static bool IsPlaceholder(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            string v = value.Trim().ToLowerInvariant();
            return v == "x.x" || v == "default string" || v.StartsWith("to be filled");
        }

        /// <summary>Some sticks report "Unknown" as maker. G.Skill part numbers such as F4-3000C16-8GTZR identify themselves.</summary>
        public static string MemoryMaker(string maker, string part)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(part, @"^F[45]-\d{4}")) return "G.Skill ";
            return IsPlaceholder(maker) || maker == "Unknown" ? "" : maker + " ";
        }

        /// <summary>Win32_VideoController caps memory at 4 GB, so the driver's own registry value is used.</summary>
        private static long VideoMemory(string name)
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (root == null) return 0;
                foreach (string sub in root.GetSubKeyNames().Where(s => s.Length == 4))
                {
                    try
                    {
                        using (RegistryKey key = root.OpenSubKey(sub))
                        {
                            if (key == null || key.GetValue("DriverDesc") as string != name) continue;
                            object size = key.GetValue("HardwareInformation.qwMemorySize");
                            if (size is long) return (long)size;
                        }
                    }
                    catch (System.Security.SecurityException) { }
                }
            }
            return 0;
        }
    }
}

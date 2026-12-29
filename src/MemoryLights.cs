using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using LibreHardwareMonitor.PawnIo;

namespace TermoGauge
{
    /// <summary>The motherboard's SMBus. Results below zero mean that nobody answered.</summary>
    public interface ISmBus : IDisposable
    {
        int ReadByte(byte address);
        int ReadData(byte address, byte command);
        int WriteData(byte address, byte command, byte value);
        int WriteWord(byte address, byte command, ushort value);
        int WriteBlock(byte address, byte command, byte[] data);
        /// <summary>Reads two bytes from a thermometer. There is no way to write to one.</summary>
        int ReadThermometer(byte address, byte register);
    }

    /// <summary>The AMD chipset's bus through the signed PawnIO driver and the module that ships with the sensor library.</summary>
    public sealed class AmdSmBus : ISmBus
    {
        private const int Byte = 1, ByteData = 2, WordData = 3, BlockData = 5, Read = 1, Write = 0;
        private readonly PawnIo _driver;
        private readonly Mutex _shared = new Mutex(false, @"Global\Access_SMBUS.HTP.Method");   // Hardware tools agree on this name to take turns.

        public AmdSmBus()
        {
            MethodInfo load = typeof(PawnIo).GetMethod("LoadModuleFromResource", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (load == null) throw new IOException("The bus module is not available");
            _driver = (PawnIo)load.Invoke(null, new object[] { typeof(PawnIo).Assembly, "LibreHardwareMonitor.Resources.PawnIo.SmbusPIIX4.bin" });
            if (_driver == null || !_driver.IsLoaded) throw new IOException("The memory bus is not available");
            uint n;
            if (Locked(() => _driver.ExecuteHr("ioctl_piix4_port_sel", new long[] { 0 }, 1, new long[1], 1, out n)) != 0) throw new IOException("The memory bus could not be selected");
        }

        private int Locked(Func<int> action)
        {
            bool mine;
            try { mine = _shared.WaitOne(2000); } catch (AbandonedMutexException) { mine = true; }
            if (!mine) return -1;
            try { return action(); } finally { _shared.ReleaseMutex(); }
        }

        /// <summary>The driver takes address, direction, command, kind and up to 40 bytes of data.</summary>
        private int Transfer(byte address, int direction, byte command, int kind, byte[] data, out byte[] answer)
        {
            if (!MemoryLights.IsLightAddress(address) && !(direction == Read && kind == WordData && MemoryThermometers.MayRead(address, command))) throw new InvalidOperationException("Only light controllers may be addressed on the memory bus");
            var bytes = new byte[40];
            if (data != null) Array.Copy(data, bytes, data.Length);
            var input = new long[9];
            input[0] = address; input[1] = direction; input[2] = command; input[3] = kind;
            Buffer.BlockCopy(bytes, 0, input, 32, 40);
            var output = new long[5];
            int result = Locked(() => { uint n; return _driver.ExecuteHr("ioctl_smbus_xfer", input, 9, output, 5, out n); });
            answer = new byte[40];
            Buffer.BlockCopy(output, 0, answer, 0, 40);
            return result == 0 ? 0 : -1;
        }

        private int ReadOne(byte address, byte command, int kind) { byte[] a; return Transfer(address, Read, command, kind, null, out a) < 0 ? -1 : a[0]; }
        private int WriteAny(byte address, byte command, int kind, params byte[] data) { byte[] a; return Transfer(address, Write, command, kind, data, out a); }
        public int ReadByte(byte address) { return ReadOne(address, 0, Byte); }
        public int ReadData(byte address, byte command) { return ReadOne(address, command, ByteData); }
        public int WriteData(byte address, byte command, byte value) { return WriteAny(address, command, ByteData, value); }
        public int WriteWord(byte address, byte command, ushort value) { return WriteAny(address, command, WordData, (byte)value, (byte)(value >> 8)); }
        public int WriteBlock(byte address, byte command, byte[] data) { return WriteAny(address, command, BlockData, new[] { (byte)data.Length }.Concat(data).ToArray()); }
        public int ReadThermometer(byte address, byte register) { byte[] a; return Transfer(address, Read, register, WordData, null, out a) < 0 ? -1 : a[0] << 8 | a[1]; }   // The high byte comes first.
        public void Dispose() { _driver.Close(); _shared.Dispose(); }
    }

    /// <summary>
    /// The ENE light controllers on Trident Z RGB memory.
    ///
    /// The same bus carries the chips that describe each stick to the BIOS, at 0x50 to 0x57. Damaging those can keep a PC
    /// from starting, so two separate checks refuse every address outside 0x70 to 0x77, where the light controllers live.
    /// Within a light controller only the live color, its on switch, "apply" and the bus address can be written.
    /// "Save" is never sent, so whatever happens, switching the PC off and on brings the original lights back.
    /// </summary>
    public sealed class MemoryLights : ILightDevice
    {
        private const byte Shared = 0x77, First = 0x70;
        private const ushort NameRegister = 0x1000, MicronRegister = 0x1030, LedCountRegister = 0x1C02;
        private const ushort Colors = 0x8000, Direct = 0x8020, ApplyRegister = 0x80A0, Slot = 0x80F8, Address = 0x80F9;
        private const int Slots = 7, MaxLeds = 5;
        private static readonly string[] Known = { "DIMM_LED-0102", "DIMM_LED-0103" };

        public sealed class Stick { public byte At; public string Version; public int Leds; public bool Ok; }

        private readonly ISmBus _bus;
        private readonly List<Stick> _sticks;
        private int[][] _shown;
        private bool _begun;

        public bool IsMemory { get { return true; } }
        public IList<string> Zones { get { return _sticks.Select((s, i) => "memory" + i).ToArray(); } }
        public int Lights(int zone) { return _sticks[zone].Leds; }
        public int Count { get { return _sticks.Count; } }

        public static bool IsLightAddress(byte address) { return address >= First && address <= Shared; }

        public static bool MayWrite(byte address, ushort register, byte value)
        {
            if (!IsLightAddress(address)) return false;
            if (register == Slot) return address == Shared && value < 8;
            if (register == Address) return address == Shared && (value & 1) == 0 && IsLightAddress((byte)(value >> 1)) && value >> 1 != Shared;
            if (register == ApplyRegister) return value == 1;   // 0xAA would save.
            if (register == Direct) return value <= 1;
            return register >= Colors && register < Colors + MaxLeds * 3;
        }

        private MemoryLights(ISmBus bus, List<Stick> sticks) { _bus = bus; _sticks = sticks; }

        // ---- Looking ----

        /// <summary>
        /// Lists the light controllers. The only thing sent is the number of the register to read,
        /// and only to chips that already answered like a light controller.
        /// </summary>
        public static List<Stick> Look(ISmBus bus)
        {
            var found = new List<Stick>();
            for (byte a = First; a <= Shared; a++)
            {
                if (!Answers(bus, a)) continue;
                var stick = new Stick { At = a, Version = Text(bus, a, NameRegister, 15), Leds = ReadRegister(bus, a, LedCountRegister) };
                stick.Ok = Known.Contains(stick.Version) && stick.Leds == MaxLeds && Text(bus, a, MicronRegister, 6) != "Micron";
                found.Add(stick);
            }
            return found;
        }

        /// <summary>These controllers return 0 to 15 at 0xA0 to 0xAF. Plain reads, harmless to anything else.</summary>
        private static bool Answers(ISmBus bus, byte address)
        {
            if (bus.ReadByte(address) < 0) return false;
            for (int i = 0; i < 16; i++) if (bus.ReadData(address, (byte)(0xA0 + i)) != i) return false;
            return true;
        }

        private static ushort Swap(ushort v) { return (ushort)((v << 8) | (v >> 8)); }

        private static int ReadRegister(ISmBus bus, byte address, ushort register)
        {
            return bus.WriteWord(address, 0x00, Swap(register)) < 0 ? -1 : bus.ReadData(address, 0x81);
        }

        private static string Text(ISmBus bus, byte address, ushort register, int length)
        {
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < length; i++)
            {
                int c = ReadRegister(bus, address, (ushort)(register + i));
                if (c <= 0) break;
                text.Append(c >= 32 && c < 127 ? (char)c : '?');
            }
            return text.ToString();
        }

        // ---- Using, only after the person agreed ----

        /// <summary>Gives each stick its own address, since they all start at the shared one, and checks each of them again.</summary>
        public static MemoryLights Open(ISmBus bus)
        {
            List<Stick> first = Look(bus);
            if (first.Count == 0) throw new IOException("No RAM lights answered");
            if (first.Any(s => !s.Ok)) throw new IOException("Unknown RAM lights: " + first.First(s => !s.Ok).Version);
            var taken = new HashSet<byte>(first.Select(s => s.At));
            byte next = First;
            for (byte slot = 0; slot < Slots && bus.ReadByte(Shared) >= 0; slot++)
            {
                while (next < Shared && (taken.Contains(next) || bus.ReadByte(next) >= 0)) next++;
                if (next >= Shared) break;
                WriteRegister(bus, Shared, Slot, slot);
                WriteRegister(bus, Shared, Address, (byte)(next << 1));
                next++;
            }
            List<Stick> sticks = Look(bus).Where(s => s.At != Shared).ToList();
            if (sticks.Count == 0 || sticks.Any(s => !s.Ok)) throw new IOException("The RAM lights did not answer as expected");
            return new MemoryLights(bus, sticks);
        }

        private static void WriteRegister(ISmBus bus, byte address, ushort register, byte value)
        {
            if (!MayWrite(address, register, value)) throw new InvalidOperationException("This memory register may not be written");
            if (bus.WriteWord(address, 0x00, Swap(register)) < 0 || bus.WriteData(address, 0x01, value) < 0) throw new IOException("The RAM lights did not answer");
        }

        public void Begin()
        {
            _shown = null;
            foreach (Stick s in _sticks) { WriteRegister(_bus, s.At, Direct, 1); WriteRegister(_bus, s.At, ApplyRegister, 1); }
            _begun = true;
        }

        public void Show(int[][] colors)
        {
            int[][] before = _shown;
            _shown = null;   // Until every stick has answered.
            for (int stick = 0; stick < _sticks.Count; stick++)
                for (int led = 0; led < _sticks[stick].Leds; led++)
                {
                    Stick s = _sticks[stick];
                    int c = colors[stick][led];
                    if (before != null && before[stick][led] == c) continue;
                    var one = new[] { (byte)(c >> 16), (byte)c, (byte)(c >> 8) };   // Red, blue, green.
                    ushort register = (ushort)(Colors + led * 3);
                    if (!MayWrite(s.At, register, 0) || !MayWrite(s.At, (ushort)(register + 2), 0)) throw new InvalidOperationException("This memory register may not be written");
                    if (_bus.WriteWord(s.At, 0x00, Swap(register)) >= 0 && _bus.WriteBlock(s.At, 0x03, one) >= 0) continue;
                    for (int i = 0; i < 3; i++) WriteRegister(_bus, s.At, (ushort)(register + i), one[i]);
                }
            _shown = colors.Select(c => (int[])c.Clone()).ToArray();
        }

        public void End(int[] restingColors)
        {
            if (!_begun) return;
            _begun = false;
            foreach (Stick s in _sticks) { WriteRegister(_bus, s.At, Direct, 0); WriteRegister(_bus, s.At, ApplyRegister, 1); }
        }

        public IDictionary<string, float> Temperatures() { return MemoryThermometers.Read(_bus); }
        public void Dispose() { _bus.Dispose(); }
    }

    /// <summary>
    /// The thermometer that some DDR4 sticks carry (JEDEC TSE2002), at 0x18 plus the number of the slot. It is only read, and only
    /// its temperature and its maker. Nothing else of the bus can be reached from here.
    /// </summary>
    public static class MemoryThermometers
    {
        private const byte First = 0x18, Degrees = 5, Maker = 6;
        private static readonly string[] Slots = { "A1", "A2", "B1", "B2" };

        public static bool MayRead(byte address, byte register) { return address >= First && address < First + Slots.Length && (register == Degrees || register == Maker); }

        /// <summary>The temperature by slot. Empty if no stick has a thermometer.</summary>
        public static IDictionary<string, float> Read(ISmBus bus)
        {
            var found = new Dictionary<string, float>();
            for (int slot = 0; slot < Slots.Length; slot++)
            {
                int maker = bus.ReadThermometer((byte)(First + slot), Maker);
                if (maker <= 0 || maker == 0xFFFF) continue;
                int raw = bus.ReadThermometer((byte)(First + slot), Degrees);
                if (raw < 0) continue;
                float value = ((raw & 0x0FFF) - ((raw & 0x1000) != 0 ? 4096 : 0)) / 16f;
                if (value > 5 && value < 115) found[Slots[slot]] = (float)Math.Round(value, 1);
            }
            return found;
        }
    }
}

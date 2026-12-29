using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace TermoGauge
{
    /// <summary>
    /// A file with everything that would be lost with Windows. What was measured on one PC, such as the fan test, is only
    /// taken back on a PC with the same motherboard, since on another one it would say nothing about its fans.
    /// </summary>
    public sealed class SettingsCopy
    {
        public const string Kind = "termogauge-settings";
        private const int Newest = 1;
        private const long MostBytes = 4 << 20;

        public string Format { get; set; }
        public int Version { get; set; }
        public string Board { get; set; }
        public Settings Settings { get; set; }
        public string Dust { get; set; }

        /// <summary>The motherboard's model, as Windows keeps it.</summary>
        public static string ThisBoard()
        {
            return (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardProduct", null) as string ?? "").Trim();
        }

        public static string Write(Settings settings, string dust, string board)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = (int)MostBytes };
            lock (settings)
            {
                var own = json.Deserialize<Settings>(json.Serialize(settings));
                own.Keyboard = new KeyboardMemory { On = settings.Keyboard.On };   // What a keyboard has stored is no use after a while.
                return json.Serialize(new SettingsCopy { Format = Kind, Version = Newest, Board = board, Settings = own, Dust = dust });
            }
        }

        /// <summary>Reads a copy, or tells in words for the person why it cannot be used.</summary>
        public static SettingsCopy Read(string file)
        {
            SettingsCopy copy = null;
            try { if (new FileInfo(file).Length <= MostBytes) copy = new JavaScriptSerializer { MaxJsonLength = (int)MostBytes }.Deserialize<SettingsCopy>(File.ReadAllText(file)); }
            catch (Exception ex) { Log.Write("Copy not read", ex); }
            if (copy == null || copy.Format != Kind || copy.Settings == null) throw new InvalidDataException("That file is not a copy of TermoGauge.");
            if (copy.Version > Newest) throw new InvalidDataException("That copy was made by a newer version. Update TermoGauge first.");
            copy.Settings.Checked();
            return copy;
        }

        /// <summary>Puts a copy in place. Call it while holding the lock. Returns whether it was made on this same PC.</summary>
        public bool ApplyTo(Settings settings, string board, bool onlyThisPc)
        {
            bool same = !string.IsNullOrEmpty(board) && string.Equals(Board, board, StringComparison.OrdinalIgnoreCase);
            List<LightPart> connectors = settings.Lights;
            if (!onlyThisPc)
            {
                settings.TakeChoicesOf(Settings);
                settings.Language = Settings.Language;
                settings.LightsEnabled = Settings.LightsEnabled;
                settings.Keyboard.On = Settings.Keyboard.On;
                settings.Lights = connectors;
            }
            if (same)
            {
                settings.Fans = Settings.Fans;
                settings.FanNames = Settings.FanNames;
                settings.FrontFan = Settings.FrontFan;
                settings.Cooler = Settings.Cooler;
                settings.FrontFans = Settings.FrontFans;
                settings.Paces = Settings.Paces;   // The pace of the keyboard, which stays with the PC.
                settings.Lights = Settings.Lights;
                settings.MemoryLightsAllowed = Settings.MemoryLightsAllowed;
            }
            settings.Checked();
            return same;
        }
    }
}

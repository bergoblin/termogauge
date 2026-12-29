using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace TermoGauge
{
    /// <summary>
    /// Gives the S98 one look: off, one color, breathing or a color cycle. The keyboard stores what it is sent,
    /// so callers write only when the person changes something, never to follow a temperature.
    /// Only the bytes about light change; keys and other settings are sent back exactly as they were read.
    /// </summary>
    public static class KeyboardLights
    {
        public const int SettingsLength = 128, TableLength = 420;
        private const int Shared = 5, Painted = 9, Effect = 10, Each = 56, End = 126, MaxBrightness = 20, Rainbow = 7;
        private static readonly int[] Palette = { 0xff0000, 0x00ff00, 0x0000ff, 0xffff00, 0xff00ff, 0x00ffff, 0xffffff };

        /// <summary>Seven colors for each of twenty effects, as the keyboard leaves the factory. The table cannot be read back.</summary>
        public static byte[] FactoryTable()
        {
            return Enumerable.Range(0, 20).SelectMany(_ => Palette.SelectMany(c => new[] { (byte)(c >> 16), (byte)(c >> 8), (byte)c })).ToArray();
        }

        public static int EffectFor(string mode)
        {
            switch (mode)
            {
                case "Off": return 0;
                case "Breathing": return 2;
                case "Cycle": return 3;
                case "Rainbow": return 11;
                case "Aurora": return 11;   // Neon Stream in one color: soft waves that move right.
                case "Wave": return 11;
                case "Scanner": return 14;
                case "Comet": return 10;    // Snake is the only one with a head and a tail. It runs along the rows.
                case "Flash": return 4;
                case "Wheel": return 6;
                case "Trail": return 9;
                case "Blossom": return 17;
                case "Sparkle": return 8;
                case "Embers": return 8;
                case "Raindrops": return 5;
                case "Ripple": return 7;
                case "Reaction": return 12;
                case "Sine": return 13;
                case "Windmill": return 15;
                case "Waterfall": return 16;
                default: return 1;
            }
        }

        /// <summary>The new settings, and the new color table or null if the effect does not use its own color.</summary>
        public static byte[] Build(byte[] now, byte[] table, Light light, out byte[] newTable)
        {
            var s = (byte[])now.Clone();
            int effect = EffectFor(light.Mode);
            newTable = null;
            s[Effect] = (byte)effect;
            s[Painted] = 0;
            if (effect == 0) return s;

            int color = Rainbow;
            if (LightEffects.TakesColor(light.Mode) || light.Mode == "Embers" || light.Mode == "Aurora")
            {
                color = 0;
                newTable = (byte[])table.Clone();
                int c = light.Mode == "Embers" ? 0xff6a10 : light.Mode == "Aurora" ? 0x18d8a0 : Convert.ToInt32(light.Color.Substring(1), 16);
                int[] rgb = new[] { c >> 16, (c >> 8) & 255, c & 255 }.Select(v => (int)Math.Round(LightEffects.ForLed(v))).ToArray();
                int top = Math.Max(1, rgb.Max());   // Brightness is a separate setting, so the color itself is sent at full strength.
                for (int i = 0; i < 3; i++) newTable[effect * 21 + i] = (byte)(c == 0 ? 0 : rgb[i] * 255 / top);
            }
            byte brightness = (byte)Math.Max(1, Math.Round(light.Brightness * MaxBrightness / 100.0));
            int speed = light.Speed == 1 ? 1 : light.Speed == 3 ? 4 : 2;
            if (s[Shared] == 0)
            {
                s[Each + effect * 2] = brightness;
                s[Each + effect * 2 + 1] = (byte)((speed << 4) | color);
            }
            else { s[6] = brightness; s[7] = (byte)speed; s[8] = (byte)color; }
            return s;
        }

        /// <summary>Current settings with the light bytes of an earlier moment, for giving the old look back.</summary>
        public static byte[] WithLightsOf(byte[] now, byte[] before)
        {
            var s = (byte[])now.Clone();
            foreach (int i in new[] { Shared, 6, 7, 8, Painted, Effect, Effect + 1 }.Concat(Enumerable.Range(Each, 40))) s[i] = before[i];
            return s;
        }

        public static bool LooksRight(byte[] s) { return s != null && s.Length == SettingsLength && s[End] == 90 && s[End + 1] == 165; }

        /// <summary>Reads until two answers in a row agree.</summary>
        public static byte[] Read(IKeyboardPort port)
        {
            byte[] last = null;
            for (int i = 0; i < 6; i++)
            {
                byte[] request = S98.Request(S98.ReadSettings, null, SettingsLength), answer = new byte[S98Port.ReportLength];
                port.SetFeature(request);
                answer[0] = S98.Report;
                port.GetFeature(answer);
                byte[] now = answer.Take(8).SequenceEqual(request.Take(8)) ? answer.Skip(8).Take(SettingsLength).ToArray() : null;
                if (LooksRight(now) && last != null && now.SequenceEqual(last)) return now;
                last = LooksRight(now) ? now : null;
                Thread.Sleep(15);
            }
            throw new IOException("The keyboard did not give a steady answer");
        }

        public static void Write(IKeyboardPort port, byte[] settings, byte[] now)
        {
            if (!LooksRight(settings)) throw new InvalidOperationException("Damaged keyboard settings were not sent");
            if (settings.SequenceEqual(now)) return;
            Send(port, S98.WriteSettings, settings);
            if (!Read(port).SequenceEqual(settings)) throw new IOException("The keyboard did not keep the change");
        }

        public static void Send(IKeyboardPort port, byte command, byte[] data)
        {
            using (var confirmed = new ManualResetEvent(false))
            {
                Action<byte[]> watch = r => { if (r.Length > 4 && r[2] == 6) confirmed.Set(); };
                port.Input += watch;
                try { port.SetFeature(S98.Request(command, data, data.Length)); confirmed.WaitOne(300); }
                finally { port.Input -= watch; }
            }
            Thread.Sleep(150);
        }
    }
}

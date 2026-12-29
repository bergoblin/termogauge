using System;
using System.Collections.Generic;
using System.Linq;

namespace TermoGauge
{
    /// <summary>What each light of a device shows at a moment. ui/app.js holds the same formulas for the preview.</summary>
    public static class LightEffects
    {
        /// <summary>For every device.</summary>
        public static readonly string[] Shared = { "Static", "Breathing", "Cycle", "Rainbow", "Aurora", "Wave", "Comet", "Scanner", "Sparkle", "Embers", "Off" };
        /// <summary>Built into the S98, so only for the keyboard.</summary>
        public static readonly string[] KeyboardOnly = { "Ripple", "Reaction", "Flash", "Trail", "Raindrops", "Sine", "Wheel", "Windmill", "Waterfall", "Blossom" };
        private static readonly double[] Speeds = { 0.5, 1, 2 };
        // The S98 plays its effects by itself, so the other lights keep its pace: rounds per second at slow, normal and fast.
        // The slow ones come from videos of a real one; the others are estimates until the person teaches them.
        private static readonly Dictionary<string, Pace[]> KeyboardPaces = new Dictionary<string, Pace[]>
        {
            { "Cycle", Paces(0, 0.156, 0.303, 0.588) }, { "Rainbow", Paces(0, 0.212, 0.411, 0.799) }, { "Breathing", Paces(-0.1, 0.198, 0.384, 0.746) },
            { "Comet", Paces(0, 0.294, 0.504, 0.924) }, { "Scanner", Paces(0, 0.67, 1.2, 1.9) }, { "Wave", Paces(0.5, 0.361, 0.7, 1.357) }
        };
        private const double RainbowSpread = 0.85;
        private static readonly int[][] Stops = { new[] { 0x4f, 0xa8, 0xe0 }, new[] { 0x4c, 0xc9, 0xb0 }, new[] { 0xf2, 0xb0, 0x45 }, new[] { 0xee, 0x5a, 0x3b } };

        private static Pace[] Paces(double offset, params double[] turns) { return turns.Select(t => new Pace { Turns = t, Offset = offset }).ToArray(); }

        /// <summary>The pace of an effect that the keyboard shares, or null for the others.</summary>
        public static Pace PaceOf(string mode, int speed) { Pace[] all; return mode != null && speed >= 1 && speed <= 3 && KeyboardPaces.TryGetValue(mode, out all) ? all[speed - 1] : null; }

        public static bool Moves(string mode) { return mode != "Static" && mode != "Off"; }

        private static readonly HashSet<string> OneColor = new HashSet<string> { "Static", "Breathing", "Wave", "Comet", "Scanner", "Sparkle", "Ripple", "Reaction", "Flash", "Raindrops", "Sine", "Wheel" };
        /// <summary>Whether the effect takes a color, which can then be the one of the temperature.</summary>
        public static bool TakesColor(string mode) { return OneColor.Contains(mode); }

        private static double Part(double v) { return v - Math.Floor(v); }
        private static double Chance(int i) { return Part(Math.Sin(i * 12.9898 + 1) * 43758.5453); }
        private static double Wave(double v) { return 0.5 + 0.5 * Math.Sin(v * 2 * Math.PI); }

        private static double[] Hue(double turn)
        {
            double hue = Part(turn) * 6;
            return new[] { 5, 3, 1 }.Select(k => { double o = (k + hue) % 6; return 255 * (1 - Math.Max(0, Math.Min(1, Math.Min(o, 4 - o)))); }).ToArray();
        }

        /// <summary>
        /// Blue, green, amber and red. A demanding game brings a healthy processor to 70 or 80 degrees, so red waits until 85,
        /// a little before many processors slow themselves down. Whole degrees, so small changes cause no traffic.
        /// </summary>
        private static double[] Heat(float temp)
        {
            int[] at = TemperatureSteps.Shown;
            double t = Math.Max(at[0], Math.Min(at[3], Math.Round(temp)));
            int s = t < at[1] ? 0 : t < at[2] ? 1 : 2;
            double p = s + (t - at[s]) / (at[s + 1] - at[s]);
            return Enumerable.Range(0, 3).Select(k => Stops[s][k] + (Stops[s + 1][k] - Stops[s][k]) * (p - s)).ToArray();
        }

        /// <summary>The color of a temperature as the screen shows it.</summary>
        public static int StepColor(float temp) { double[] c = Heat(temp); return ((int)Math.Round(c[0]) << 16) | ((int)Math.Round(c[1]) << 8) | (int)Math.Round(c[2]); }

        /// <summary>The color of light number i in a row or ring of n.</summary>
        public static int At(Light light, float? temp, double seconds, int i, int n, Pace pace = null)
        {
            int speed = Math.Max(1, Math.Min(3, light.Speed)) - 1;
            pace = pace ?? PaceOf(light.Mode, speed + 1);
            // Whole at the moment that is easy to see: all red, brightest, or the light at the left end.
            double round = pace == null ? 0 : seconds * pace.Turns + pace.Offset, t = seconds * Speeds[speed], x = (double)i / n, share = 1;
            double[] rgb;
            switch (light.Mode)
            {
                case "Off": return 0;
                case "Cycle": rgb = Hue(-round); break;
                case "Rainbow": rgb = Hue(x * RainbowSpread - round); break;
                case "Aurora":   // Green, blue and violet, drifting over each other.
                    double drift = Wave(t / 9 + x * 0.6), veil = Wave(t / 5 - x * 0.9);
                    rgb = new[] { 20 + 110 * drift * (1 - veil), 40 + 190 * veil, 90 + 150 * drift };
                    break;
                case "Embers":
                    double heat = 0.6 * Wave(t * 0.45 + Chance(i)) + 0.4 * Wave(t * 0.8 + Chance(i + 50));
                    rgb = new[] { 255, 50 + 95 * heat, 20 * heat };
                    share = 0.35 + 0.65 * heat;
                    break;
                default:
                    int c = Convert.ToInt32(light.Color.Substring(1), 16);
                    rgb = light.ByTemperature ? Heat(temp ?? TemperatureSteps.Shown[0]) : new double[] { c >> 16, (c >> 8) & 0xff, c & 0xff };
                    if (light.Mode == "Breathing") share = 0.08 + 0.92 * Math.Abs(Math.Cos(round * Math.PI));
                    else if (light.Mode == "Comet") share = n < 2 ? 0.2 + 0.8 * Wave(round + 0.25) : Math.Pow(Math.Max(0, 1 - Part(round - x) * 1.8), 1.5);
                    else if (light.Mode == "Wave") share = 0.1 + 0.9 * Wave(round - x + 0.25);
                    else if (light.Mode == "Scanner")
                    {
                        double at = Part(round) * 2, place = n < 2 ? 0 : (double)i / (n - 1);
                        share = n < 2 ? 0.2 + 0.8 * Wave(round + 0.25) : Math.Pow(Math.Max(0, 1 - Math.Abs(place - (at > 1 ? 2 - at : at)) * 2.2), 1.5);
                    }
                    else if (light.Mode == "Sparkle") share = 0.06 + 0.94 * Math.Pow(Wave(t * 0.4 + Chance(i)), 3);
                    break;
            }
            int[] scaled = rgb.Select(v => (int)Math.Round(ForLed(v) * share * light.Brightness / 100)).ToArray();
            return (scaled[0] << 16) | (scaled[1] << 8) | scaled[2];
        }

        /// <summary>
        /// A screen shows a middle value much darker than an LED does, so a red with a trace of white would come out pink and an orange nearly white.
        /// This curve makes an LED look like the color that was chosen on the screen. 0 and 255 stay as they are.
        /// </summary>
        public static double ForLed(double value) { return 255 * Math.Pow(Math.Max(0, Math.Min(255, value)) / 255, 2.2); }

        public static int[] Row(Light light, float? temp, double seconds, int n, Pace pace = null) { return Enumerable.Range(0, n).Select(i => At(light, temp, seconds, i, n, pace)).ToArray(); }

        /// <summary>What stays on a board when the app lets go of it.</summary>
        public static int Rest(Light light, float? temp)
        {
            if (!Moves(light.Mode)) return At(light, temp, 0, 0, 1);
            Light still = light.Copy();
            still.Mode = "Static";
            return At(still, temp, 0, 0, 1);
        }
    }
}

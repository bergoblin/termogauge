using System;
using System.Collections.Generic;

namespace TermoGauge
{
    /// <summary>
    /// Names for boards that the sensor library reads but does not label yet.
    /// The B550M DS3H family shares one layout, which the library publishes for the B550M DS3H and B550M DS3H AC.
    /// </summary>
    public static class BoardNames
    {
        private const string Family = "B550M DS3H";
        private static readonly Dictionary<int, string> Temperatures = new Dictionary<int, string>
        {
            { 0, "System" }, { 1, "SoC power stage" }, { 2, "CPU socket" }, { 4, "CPU power stage" }, { 5, "Chipset" }
        };
        private static readonly string[] Fans = { "CPU cooler", "Case fans 1", "Case fans 2" };

        private static bool Applies(string board, string sensor)
        {
            // Once the library labels the board itself, its own names win.
            return board != null && board.IndexOf(Family, StringComparison.OrdinalIgnoreCase) >= 0 && sensor.IndexOf('#') >= 0;
        }

        /// <summary>Returns null for a probe that the board does not use.</summary>
        public static string Temperature(string board, int index, string sensor)
        {
            if (!Applies(board, sensor)) return sensor;
            string name;
            return Temperatures.TryGetValue(index, out name) ? name : null;
        }

        public static string Fan(string board, int index, string sensor)
        {
            return Applies(board, sensor) && index < Fans.Length ? Fans[index] : sensor;
        }
    }
}

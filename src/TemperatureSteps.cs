namespace TermoGauge
{
    /// <summary>
    /// Turns the temperature into one of four steps for a device that stores every change.
    /// A step has to last and changes are spaced out and limited, so that following the temperature does not wear the device out.
    /// </summary>
    public sealed class TemperatureSteps
    {
        public static readonly int[] Shown = { 40, 60, 75, 85 };              // The temperature whose color stands for each step.
        private static readonly float[] Starts = { 50, 67.5f, 80 };
        private const float Margin = 2.5f;
        public const double HoldSeconds = 15, SpaceSeconds = 180, DaySeconds = 86400;
        public const int MostPerDay = 40;

        private int _candidate = -1, _today;
        private double _since, _changed = double.NegativeInfinity, _dayStart = double.NegativeInfinity;

        public int Step { get; private set; }
        public TemperatureSteps() { Step = -1; }

        private static int Plain(float t) { int s = 0; while (s < Starts.Length && t >= Starts[s]) s++; return s; }

        /// <summary>The nearest step, at once. For a choice of the person or the first reading.</summary>
        public void Set(float temp) { Step = _candidate = Plain(temp); }

        /// <summary>Follows slowly. True if the step changed.</summary>
        public bool Follow(float temp, double now)
        {
            if (Step < 0) { Set(temp); return true; }
            int next = Plain(temp);
            if (next > Step && temp < Starts[Step] + Margin) next = Step;
            if (next < Step && temp > Starts[Step - 1] - Margin) next = Step;
            if (next != _candidate) { _candidate = next; _since = now; }
            if (next == Step || now - _since < HoldSeconds || now - _changed < SpaceSeconds) return false;
            if (now - _dayStart >= DaySeconds) { _dayStart = now; _today = 0; }
            if (_today >= MostPerDay) return false;
            _today++;
            _changed = now;
            Step = next;
            return true;
        }
    }
}

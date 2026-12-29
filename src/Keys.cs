using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TermoGauge
{
    /// <summary>
    /// Whether any key is down. The S98 may lose the release of a key while it stores a change, and Windows then believes that the key is still held.
    /// </summary>
    public static class Keys
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        private const int FirstAfterMouse = 8;

        public static bool AnyHeld()
        {
            for (int key = FirstAfterMouse; key < 255; key++) if (GetAsyncKeyState(key) < 0) return true;
            return false;
        }

        /// <summary>True if no key is down for a moment.</summary>
        public static bool Quiet(Func<bool> held, int ms)
        {
            for (int waited = 0; ; waited += 25)
            {
                if (held()) return false;
                if (waited >= ms) return true;
                Thread.Sleep(25);
            }
        }
    }
}

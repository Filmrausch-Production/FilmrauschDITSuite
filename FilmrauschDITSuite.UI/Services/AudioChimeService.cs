using System;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.UI.Services
{
    /// <summary>
    /// Lightweight, zero-dependency studio audio chimes for verified offload completion & error alerts.
    /// Runs asynchronously off the UI thread and fails silently on headless/muted systems.
    /// </summary>
    public static class AudioChimeService
    {
        public static void PlaySuccessChime(bool enabled)
        {
            if (!enabled) return;
            _ = Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows()) return;
                try
                {
                    Console.Beep(659, 95);  // E5
                    Console.Beep(880, 140); // A5
                }
                catch { }
            });
        }

        public static void PlayErrorChime(bool enabled)
        {
            if (!enabled) return;
            _ = Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows()) return;
                try
                {
                    Console.Beep(311, 160); // Eb4
                    Console.Beep(233, 240); // Bb3
                }
                catch { }
            });
        }
    }
}

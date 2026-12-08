using System;
using System.IO;
using System.Threading.Tasks;
using FilmrauschDITSuite.Hardware;

namespace FilmrauschDITSuite.TestRunner
{
    class Program
    {
        static async Task Main(string[] args)
        {
            Console.WriteLine("--- DIT SUITE WATCHDOG TEST ---\n");

            string testPath = Path.Combine(Path.GetTempPath(), "PingPong_WatchdogTest");
            Directory.CreateDirectory(testPath);

            var manager = new WatchdogManager();

            // Hook up the trigger event
            manager.OnAutoSyncTriggered += (profileName) =>
            {
                Console.WriteLine($"\n>>> [TRIGGERED] Auto-Sync queued for profile: {profileName} <<<");
            };

            Console.WriteLine($"Created test folder: {testPath}");

            // Turn the watchdog ON
            manager.ToggleWatchdog("Test Project", testPath, testPath);

            Console.WriteLine("\nSimulating a file being written over 3 seconds...");
            string dummyFile = Path.Combine(testPath, "recording.braw");

            // Simulate file changes every 1 second (which should constantly reset our 5-second timer)
            for (int i = 0; i < 3; i++)
            {
                File.AppendAllText(dummyFile, "Data...");
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] File changed...");
                await Task.Delay(1000);
            }

            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Done writing! Waiting for the 5-second settling delay to finish...");

            // Wait 6 seconds to let the timer elapse
            await Task.Delay(6000);

            Console.WriteLine("Test complete. Press Enter to clean up and exit.");
            Console.ReadLine();

            manager.ToggleWatchdog("Test Project", testPath, testPath); // Turn off
            Directory.Delete(testPath, true);
        }
    }
}
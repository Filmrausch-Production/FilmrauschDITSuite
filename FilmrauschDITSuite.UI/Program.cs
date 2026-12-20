using Avalonia;
using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FilmrauschDITSuite.Hardware;
using Velopack;

namespace FilmrauschDITSuite.UI;

sealed class Program
{
    private const string SingleInstanceMutexName = @"Local\FilmrauschDITSuite_SingleInstance_Mutex_v1";
    private const string ActivateEventName = @"Local\FilmrauschDITSuite_ActivateWindow_Event_v1";
    private const string DeepLinkPipeName = "FilmrauschDITSuite_DeepLink_Pipe_v1";

    private static EventWaitHandle? _activateEvent;
    private static CancellationTokenSource? _listenerCts;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack MUST run first so install/update/uninstall hooks execute cleanly before single-instance mutex
        VelopackApp.Build().Run();

        // On-demand elevated CLI helper for Parashoot Fake-Format / Restore (runs for ~0.2s via UAC 'runas' and exits)
        if (TryRunElevatedCardHelper(args))
        {
            return;
        }

        using var singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running (possibly minimized to the System Tray).
            // Signal it to restore & focus its window (unless this duplicate launch is --background), then exit!
            bool isBackgroundLaunch = args.Any(a =>
                string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));

            if (!isBackgroundLaunch && OperatingSystem.IsWindows())
            {
                string? deepLinkArg = args.FirstOrDefault(a =>
                    a.StartsWith($"{UriSchemeRegistrar.SchemeName}://", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(deepLinkArg))
                {
                    TrySendDeepLinkToRunningInstance(deepLinkArg);
                }

                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                    existingEvent.Set();
                }
                catch
                {
                    // Existing instance may still be initializing or shutting down
                }
            }
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                UriSchemeRegistrar.EnsureRegistered();
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            }
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            StopActivationListener();
            _activateEvent?.Dispose();
            _activateEvent = null;
            try { singleInstanceMutex.ReleaseMutex(); } catch { }
        }
    }

    private static void TrySendDeepLinkToRunningInstance(string deepLinkUri)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", DeepLinkPipeName, PipeDirection.Out);
            client.Connect(800);
            byte[] payload = Encoding.UTF8.GetBytes(deepLinkUri);
            client.Write(payload, 0, payload.Length);
            client.Flush();
        }
        catch { }
    }

    public static void StartActivationListener(Action onActivateRequested, Action<string>? onDeepLinkReceived = null)
    {
        if (_activateEvent == null) return;
        StopActivationListener();

        var cts = new CancellationTokenSource();
        _listenerCts = cts;
        var waitHandles = new WaitHandle[] { _activateEvent, cts.Token.WaitHandle };

        var thread = new Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    int signaled = WaitHandle.WaitAny(waitHandles);
                    if (signaled == 0)
                    {
                        onActivateRequested();
                    }
                    else
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "FilmrauschSingleInstanceListener"
        };
        thread.Start();

        if (onDeepLinkReceived != null && OperatingSystem.IsWindows())
        {
            var pipeThread = new Thread(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(DeepLinkPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        server.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        string received = reader.ReadToEnd().Trim();
                        if (!string.IsNullOrWhiteSpace(received))
                        {
                            onDeepLinkReceived(received);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { Thread.Sleep(250); }
                }
            })
            {
                IsBackground = true,
                Name = "FilmrauschDeepLinkPipeListener"
            };
            pipeThread.Start();
        }
    }

    public static void StopActivationListener()
    {
        try
        {
            _listenerCts?.Cancel();
            _listenerCts?.Dispose();
        }
        catch { }
        _listenerCts = null;
    }

    private static bool TryRunElevatedCardHelper(string[] args)
    {
        if (args == null || args.Length < 3) return false;

        bool isFakeFormat = string.Equals(args[0], "--fake-format", StringComparison.OrdinalIgnoreCase);
        bool isRestore = string.Equals(args[0], "--restore-fake-format", StringComparison.OrdinalIgnoreCase);
        if (!isFakeFormat && !isRestore) return false;

        string driveLetter = args[1];
        string resultFile = args[2];
        string? explicitRecoveryDir = args.Length > 6 ? args[6] : null;
        var formatter = new CardFakeFormatter(explicitRecoveryDir);

        FakeFormatResult res = isFakeFormat
            ? formatter.FakeFormatCard(
                driveLetter,
                args.Length > 3 ? args[3] : "UNKNOWN",
                args.Length > 4 ? args[4] : string.Empty,
                args.Length > 5 ? args[5] : string.Empty)
            : formatter.RestoreFakeFormattedCard(driveLetter);

        try
        {
            // Security guard: only write result JSON into a non-symlinked .json path under Temp or LocalAppData
            string fullOut = Path.GetFullPath(resultFile);
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            if (fullOut.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                fullOut.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                (!File.Exists(fullOut) || !new FileInfo(fullOut).Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                using var fs = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.Read);
                using var sw = new StreamWriter(fs, System.Text.Encoding.UTF8);
                sw.Write(JsonSerializer.Serialize(res));
            }
        }
        catch { }

        return true;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}

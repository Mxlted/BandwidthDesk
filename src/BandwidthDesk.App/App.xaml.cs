using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.Views;
using BandwidthDesk.Core.Logging;
using Serilog;

namespace BandwidthDesk.App;

public partial class App : System.Windows.Application
{
    public static AppServices Services { get; private set; } = null!;

    // Global\ prefix so the mutex is visible across sessions — relevant because the app runs
    // elevated and a second normal-token launch would otherwise get a different namespace.
    private const string SingleInstanceMutexName = @"Global\BandwidthDesk.SingleInstance.{8F2A6B1E-7C4D-4F9A-B3E1-2D5A9C8B7F03}";
    // Local\ because a second launch can only bring up a window in its own Windows session.
    private const string ShowWindowEventName = @"Local\BandwidthDesk.ShowWindow.{8F2A6B1E-7C4D-4F9A-B3E1-2D5A9C8B7F03}";
    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _showWindowRequested;
    private static RegisteredWaitHandle? _showWindowWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!ClaimSingleInstance())
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            ThemedDialog.Show(MainWindow, "BandwidthDesk error", args.Exception.Message,
                ThemedDialogKind.Error, ThemedDialogButtons.Ok);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                Log.Fatal(ex, "Unhandled domain exception");
        };

        try
        {
            Logging.Configure();
            Log.Information("BandwidthDesk starting; elevated={Elevated}", IsElevated());

            // Apply persisted theme before any window opens.
            ThemeManager.Apply(UserSettingsStore.Load().Theme);
            Services = new AppServices();
            Services.Initialize();
            new MainWindow().Show();
        }
        catch (Exception ex)
        {
            // Without a window the app would keep running unseen and block every later launch.
            Log.Fatal(ex, "BandwidthDesk could not start");
            ShutdownMode = ShutdownMode.OnExplicitShutdown; // Otherwise closing the dialog ends the app with exit code 0.
            ThemedDialog.Show(null, "BandwidthDesk could not start", ex.Message, ThemedDialogKind.Error);
            Shutdown(1);
            return;
        }

        _showWindowWait = ThreadPool.RegisterWaitForSingleObject(_showWindowRequested!, (_, _) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is Views.MainWindow { IsLoaded: true } window) window.RestoreFromTray();
            }), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWindowWait?.Unregister(null);
        try { Services?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        Logging.Shutdown();
        base.OnExit(e);
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>Returns false if BandwidthDesk is already running, after asking that copy to show its window.</summary>
    private static bool ClaimSingleInstance()
    {
        try
        {
            // Created before the mutex, so a running copy in this session always has the event ready.
            _showWindowRequested = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName, out bool firstInSession);
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool firstOnPc);
            if (firstOnPc) return true;
            if (!firstInSession)
            {
                // The user just started this process, so it may let the running copy take the foreground.
                AllowSetForegroundWindow(ASFW_ANY);
                _showWindowRequested.Set();
                return false;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // The running copy has rights that this one lacks.
        }

        ThemeManager.Apply(UserSettingsStore.Load().Theme);
        ThemedDialog.Show(null, "BandwidthDesk is already running",
            "It was started as administrator or from another Windows account. Only one copy can run at a time.");
        return false;
    }

    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}

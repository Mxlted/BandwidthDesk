using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.ViewModels;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Throttling;

namespace BandwidthDesk.RegressionTests;

internal static class DashboardChecks
{
    public static void Run()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var app = new Application();
            try { CheckDashboard(); }
            catch (Exception ex) { error = ex; }
            finally { app.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(15))) throw new TimeoutException("Dashboard checks timed out");
        if (error is not null) throw new InvalidOperationException("Dashboard checks failed", error);
        Console.WriteLine("PASS dashboard totals, live sorting, cached search, and disposed callbacks");
    }

    private static void CheckDashboard()
    {
        var engine = new FakeEngine();
        var services = new AppServices();
        // Bypass composition startup so no real driver, tray, or user data is touched.
        typeof(AppServices).GetProperty(nameof(AppServices.Engine))!.SetValue(services, engine);
        typeof(AppServices).GetProperty(nameof(AppServices.RuleManager))!.SetValue(services,
            new RuleManager(null!, engine));
        using var vm = new MainViewModel(services, new UserSettings
        {
            ProcessSort = ProcessSortKey.Download,
            ProcessSortDescending = true,
        });
        var snapshot = new[]
        {
            new ProcessInfo(101, "alpha", null, null, null, 0, false),
            new ProcessInfo(102, "beta", null, null, null, 0, false),
        };
        typeof(MainViewModel).GetField("_lastProcessSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, snapshot);
        vm.ProcessFilter = " ";
        var alpha = vm.ProcessGroups.Single(g => g.Name == "alpha");
        var beta = vm.ProcessGroups.Single(g => g.Name == "beta");
        engine.SetStatus(EngineStatus.Running);
        engine.Emit(new(101, 100, 10), new(102, 200, 20), new(103, 300, 30));
        Check(vm.TotalDownloadBps == 600 && vm.TotalUploadBps == 60, "Totals must include hidden applications");
        Check(vm.ProcessGroups[0] == beta, "Live traffic must reorder the process list");
        engine.Emit(new(101, 400, 10), new(102, 200, 20));
        Check(vm.ProcessGroups[0] == alpha, "Sorting must follow each throughput tick");

        vm.SelectedProcessNode = alpha;
        vm.ProcessFilter = "not found";
        Check(vm.ProcessGroups.Count == 0 && vm.SelectedProcessNode is null && !vm.IsRefreshingProcesses,
            "Search must filter the cached snapshot and clear stale selection without a scan");
        Check(vm.TotalDownloadBps == 600, "Filtering must not alter totals");
        vm.ProcessFilter = "alpha";
        Check(vm.ProcessGroups.Count == 1 && vm.ProcessGroups[0].Name == "alpha",
            "Changing search must restore matching cached processes immediately");

        Check(Task.Run(() => engine.SetStatus(EngineStatus.Faulted)).Wait(TimeSpan.FromSeconds(2)),
            "Engine status notifications must not block workers on the UI");
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        engine.Emit(new ProcessThroughputSample(101, 999, 999));
        Check(vm.TotalDownloadBps == 0, "Late samples must not revive faulted engine activity");
        engine.SetStatus(EngineStatus.Running);
        engine.Emit(new ProcessThroughputSample(101, 600, 60));

        // Queue a worker callback before disposal, then drain the WPF dispatcher.
        Task.Run(() => engine.Emit(new ProcessThroughputSample(101, 999, 999))).GetAwaiter().GetResult();
        vm.Dispose();
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(vm.TotalDownloadBps == 600, "Already-queued callbacks must be ignored after disposal");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeEngine : IThrottlingEngine
    {
        public EngineStatus Status { get; private set; }
        public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;
        public event EventHandler<ProcessThroughputEventArgs>? ProcessThroughput;
        public event EventHandler<EngineThroughputEventArgs>? Throughput { add { } remove { } }
        public void SetStatus(EngineStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, new(status, null));
        }
        public void Emit(params ProcessThroughputSample[] samples) => ProcessThroughput?.Invoke(this, new(samples));
        public void Start() => throw new InvalidOperationException("Tests must not start capture");
        public void Stop() { }
        public void UpdateRules(IReadOnlyList<BandwidthRule> rules) { }
        public void Dispose() { }
    }
}

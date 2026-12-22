using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.ViewModels;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Processes;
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
        Console.WriteLine("PASS dashboard totals, traffic history, enforcement status, live sorting, cached search, and disposed callbacks");
        Console.WriteLine("PASS engine retry, paused scans, and accessible names");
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
        var sharedName = new ProcessGroupViewModel("editor") { ExecutablePath = @"C:\One\editor.exe" };
        sharedName.Children.Add(new(new ProcessInfo(201, "editor", sharedName.ExecutablePath, null, null, 0, false)));
        var pathRule = new RuleRowViewModel(new BandwidthRule { MatchKind = RuleMatchKind.ExecutablePath, MatchValue = sharedName.ExecutablePath });
        vm.Rules.Add(pathRule);
        Check(vm.FindRuleForProcess(sharedName) == pathRule, "A group with one common path can match a path rule");
        sharedName.Children.Add(new(new ProcessInfo(202, "editor", @"C:\Two\editor.exe", null, null, 0, false)));
        Check(vm.FindRuleForProcess(sharedName) is null && vm.FindRuleForProcess(sharedName.Children[0]) == pathRule,
            "A path-specific limit must not appear to cover a group from multiple installations");
        var instanceRule = new RuleRowViewModel(new BandwidthRule
        {
            Name = "Editor instance", MatchKind = RuleMatchKind.ProcessId, MatchValue = "201", DownloadBytesPerSecond = 2048,
        }) { Priority = 2 };
        vm.Rules.Add(instanceRule);
        vm.SelectedProcessNode = sharedName;
        Check(vm.SelectedRuleSummary.Contains("differ by instance"), "A grouped app must disclose differing effective limits");
        vm.SelectedProcessNode = sharedName.Children[0];
        Check(vm.SelectedRuleSummary.Contains("#2 Editor instance") && vm.FindRuleForProcess(vm.SelectedProcessNode) == instanceRule,
            "The preview and edit action prefer the effective rule over a higher uncapped match");
        vm.Rules.Remove(instanceRule);
        vm.Rules.Add(new(new BandwidthRule { MatchValue = "alpha", DownloadBytesPerSecond = 1024 }));
        vm.Rules.Add(new(new BandwidthRule { MatchValue = "beta" }));
        vm.Rules.Add(new(new BandwidthRule { MatchValue = "gamma", UploadBytesPerSecond = 2048, Enabled = false }));
        Check(vm.ActiveRuleCount == 0, "Saved limits must not appear active when the engine is stopped");
        engine.SetStatus(EngineStatus.Running);
        Check(vm.ActiveRuleCount == 1, "Only enabled rules with a cap count while running");
        engine.Emit(new(101, 100, 10), new(102, 200, 20), new(103, 300, 30));
        Check(vm.TotalDownloadBps == 600 && vm.TotalUploadBps == 60, "Totals must include hidden applications");
        Check(vm.TrafficHistory.PeakBytesPerSecond == 600 && vm.TrafficHistory.Download.Single().Y == 0
            && Math.Abs(vm.TrafficHistory.Upload.Single().Y - TrafficHistory.PlotHeight * 0.9) < 0.001,
            "Download and upload histories must share a scale and include filtered traffic");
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
        Check(vm.ProcessGroups[0].CurrentDownloadBps == 400 && vm.TrafficHistory.Download.Count == 2,
            "Restoring a hidden process must restore its latest rate without inventing a history sample");
        for (int i = 0; i < 80; i++) engine.Emit(new ProcessThroughputSample(101, 0, 0));
        Check(vm.TrafficHistory.Download.Count == 61 && vm.TrafficHistory.Upload.Last().Y == TrafficHistory.PlotHeight,
            "The rolling chart must stay bounded and record idle samples");

        Check(Task.Run(() => engine.SetStatus(EngineStatus.Faulted)).Wait(TimeSpan.FromSeconds(2)),
            "Engine status notifications must not block workers on the UI");
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        engine.Emit(new ProcessThroughputSample(101, 999, 999));
        Check(vm.TotalDownloadBps == 0, "Late samples must not revive faulted engine activity");
        Check(vm.ActiveRuleCount == 0 && vm.TrafficHistory.PeakBytesPerSecond == 0
            && vm.TrafficHistory.Download.Count == 0 && vm.TrafficHistory.Upload.Count == 0,
            "Engine failure must clear both traces and the active rule count");

        CheckEngineRetry(vm, engine);
        CheckPausedScans(vm, services);
        CheckAccessibleNames();
        engine.Emit(new ProcessThroughputSample(101, 600, 60));

        // Queue a worker callback before disposal, then drain the WPF dispatcher.
        Task.Run(() => engine.Emit(new ProcessThroughputSample(101, 999, 999))).GetAwaiter().GetResult();
        vm.Dispose();
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(vm.TotalDownloadBps == 600, "Already-queued callbacks must be ignored after disposal");
    }

    private static void CheckEngineRetry(MainViewModel vm, FakeEngine engine)
    {
        Check(vm.StartEngineCommand.CanExecute(null), "A failed engine must offer another try");
        engine.OnStart = () => throw new DllNotFoundException();
        vm.StartEngineCommand.Execute(null);
        Check(vm.EngineStatus == EngineStatus.Faulted && vm.EngineStatusMessage.Contains("WinDivert.dll"),
            "A failed retry must say what is missing");
        engine.OnStart = () => engine.SetStatus(EngineStatus.Running);
        vm.StartEngineCommand.Execute(null);
        Check(vm.IsEngineRunning && !vm.StartEngineCommand.CanExecute(null), "A running engine must not offer a retry");
    }

    private static void CheckPausedScans(MainViewModel vm, AppServices services)
    {
        typeof(AppServices).GetProperty(nameof(AppServices.ProcessService))!.SetValue(services, new ProcessService());
        typeof(MainViewModel).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, true);
        var timer = (DispatcherTimer)typeof(MainViewModel)
            .GetField("_processTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        timer.Start();
        vm.SetViewVisible(false);
        Check(!timer.IsEnabled, "A hidden window must not scan processes");
        var lastRefresh = vm.LastRefreshMessage;
        vm.SetViewVisible(true);
        Check(timer.IsEnabled && vm.IsRefreshingProcesses && vm.RefreshProcessesCommand.CanExecute(null),
            "A window that is shown again must scan at once and keep Refresh available");
        EngineChecks.WaitFor(() =>
        {
            Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            return !vm.IsRefreshingProcesses;
        }, "The scan must finish");
        Check(vm.LastRefreshMessage != lastRefresh, "The scan must report when it ran");
        timer.Stop();
    }

    private static void CheckAccessibleNames()
    {
        var group = new ProcessGroupViewModel("chrome");
        group.Children.Add(new(new ProcessInfo(301, "chrome", null, null, null, 0, false)));
        Check(group.ToString() == "chrome, 1 process" && group.Children[0].ToString() == "chrome, PID 301",
            "Processes must have a readable name");
        group.Children.Add(new(new ProcessInfo(302, "chrome", null, null, null, 0, false)));
        Check(group.ToString() == "chrome, 2 processes", "A group must say how many processes it holds");
        var rule = new RuleRowViewModel(new BandwidthRule { Name = "Browser", MatchValue = "chrome.exe", UploadBytesPerSecond = 2048 }) { Priority = 3 };
        Check(rule.ToString() == "Browser, priority 3, App name · chrome.exe, download unlimited, upload 2 KB/s, on",
            "A rule must be described by its target, limits, and state");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeEngine : IThrottlingEngine
    {
        public EngineStatus Status { get; private set; }
        public Action OnStart { get; set; } = () => throw new InvalidOperationException("Tests must not start capture");
        public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;
        public event EventHandler<ProcessThroughputEventArgs>? ProcessThroughput;
        public event EventHandler<EngineThroughputEventArgs>? Throughput { add { } remove { } }
        public void SetStatus(EngineStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, new(status, null));
        }
        public void Emit(params ProcessThroughputSample[] samples) => ProcessThroughput?.Invoke(this, new(samples));
        public void Start() => OnStart();
        public void Stop() { }
        public void UpdateRules(IReadOnlyList<BandwidthRule> rules) { }
        public void Dispose() { }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.Views;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Throttling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using WpfApplication = System.Windows.Application;

namespace BandwidthDesk.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _processTimer;
    private readonly DispatcherTimer _clockTimer;
    private readonly Dispatcher _ui;
    private readonly EventHandler<AppTheme> _themeChangedHandler;
    private bool _processRefreshPending;
    private bool _initialized;
    private bool _viewVisible = true;
    private bool _disposed;
    private IReadOnlyList<ProcessInfo> _lastProcessSnapshot = Array.Empty<ProcessInfo>();
    private Dictionary<int, ProcessThroughputSample> _lastProcessRates = new();

    public ObservableCollection<ProcessGroupViewModel> ProcessGroups { get; } = new();
    public ObservableCollection<RuleRowViewModel> Rules { get; } = new();
    public TrafficHistory TrafficHistory { get; } = new();

    [ObservableProperty] private string _processFilter = string.Empty;
    [ObservableProperty] private object? _selectedProcessNode;
    [ObservableProperty] private RuleRowViewModel? _selectedRule;
    [ObservableProperty] private EngineStatus _engineStatus = EngineStatus.Stopped;
    [ObservableProperty] private string _engineStatusMessage = "Stopped";
    [ObservableProperty] private bool _isElevated;
    [ObservableProperty] private AppTheme _theme;
    [ObservableProperty] private long _totalDownloadBps;
    [ObservableProperty] private long _totalUploadBps;
    [ObservableProperty] private bool _hideMicrosoftProcesses = true;
    [ObservableProperty] private ProcessSortKey _sortKey = ProcessSortKey.Name;
    [ObservableProperty] private bool _sortDescending;
    [ObservableProperty] private bool _isRefreshingProcesses;
    [ObservableProperty] private int _visibleApplicationCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleProcessSummary))] private int _visibleProcessCount;
    [ObservableProperty] private int _savedRuleCount;
    public string VisibleProcessSummary => VisibleProcessCount == 1 ? "1 process" : $"{VisibleProcessCount} processes";
    public bool IsEngineRunning => EngineStatus == EngineStatus.Running;
    public int ActiveRuleCount => IsEngineRunning ? Rules.Count(r => r.IsActivelyLimited) : 0;
    [ObservableProperty] private string _lastRefreshMessage = "Waiting for first scan";

    public bool IsThemeDark
    {
        get => Theme == AppTheme.Dark;
        set { if (value) SetTheme(AppTheme.Dark); }
    }
    public bool IsThemeLight
    {
        get => Theme == AppTheme.Light;
        set { if (value) SetTheme(AppTheme.Light); }
    }
    public bool IsThemeOled
    {
        get => Theme == AppTheme.Oled;
        set { if (value) SetTheme(AppTheme.Oled); }
    }

    private UserSettings _settings;

    public MainViewModel(AppServices services) : this(services, UserSettingsStore.Load()) { }

    public MainViewModel(AppServices services, UserSettings settings)
    {
        _services = services;
        _ui = WpfApplication.Current.Dispatcher;
        IsElevated = App.IsElevated();
        _theme = ThemeManager.Current;

        _settings = settings;
        _hideMicrosoftProcesses = _settings.HideMicrosoftProcesses;
        _sortKey = _settings.ProcessSort;
        _sortDescending = _settings.ProcessSortDescending;

        _services.Engine.StatusChanged += OnEngineStatusChanged;
        _services.Engine.Throughput += OnThroughput;
        _services.Engine.ProcessThroughput += OnProcessThroughput;

        _themeChangedHandler = (_, t) => _ui.Invoke(() =>
        {
            Theme = t;
            OnPropertyChanged(nameof(IsThemeDark));
            OnPropertyChanged(nameof(IsThemeLight));
            OnPropertyChanged(nameof(IsThemeOled));
        });
        ThemeManager.Changed += _themeChangedHandler;
        ToggleRuleCommand.CanExecuteChanged += (_, _) => ToggleSelectedRuleCommand.NotifyCanExecuteChanged();

        _processTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ClampRefreshSeconds(_settings.ProcessRefreshSeconds)) };
        _processTimer.Tick += (_, _) => _ = RefreshProcessesAsync();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += ClockTick;
        _services.ProfileApplied += OnProfileApplied;
    }

    private static int ClampRefreshSeconds(int seconds) => Math.Clamp(seconds, 1, 30);

    /// <summary>Called by the Settings dialog when the user picks a new polling interval.</summary>
    public void ApplyRefreshInterval(int seconds)
    {
        seconds = ClampRefreshSeconds(seconds);
        _processTimer.Interval = TimeSpan.FromSeconds(seconds);
    }

    public async Task InitializeAsync()
    {
        if (_initialized || _disposed) return;
        _initialized = true;

        await _services.RuleManager.LoadAsync();
        if (_disposed) return;
        SyncRulesFromManager();
        _services.RuleManager.RulesChanged += RuleManagerOnRulesChanged;
        ShowStartupPersistenceWarnings();
        if (_disposed) return;
        await CheckScheduleAsync();
        if (_disposed) return;
        _clockTimer.Start();

        if (IsElevated) StartEngine();
        else EngineStatusMessage = "Not elevated — restart as Administrator to apply limits.";

        await RefreshProcessesAsync();
        if (!_disposed && _viewVisible) _processTimer.Start();
    }

    private bool CanStartEngine() => EngineStatus == EngineStatus.Faulted;

    /// <summary>Starts capture. Also bound to "Try again" after the engine could not start or stopped by itself.</summary>
    [RelayCommand(CanExecute = nameof(CanStartEngine))]
    private void StartEngine()
    {
        try
        {
            _services.Engine.Start();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start engine");
            EngineStatus = EngineStatus.Faulted;
            EngineStatusMessage = ex switch
            {
                DllNotFoundException => "Place WinDivert.dll and WinDivert64.sys next to BandwidthDesk.exe, then try again.",
                BadImageFormatException => "Use the x64 WinDivert files next to BandwidthDesk.exe, then try again.",
                _ => ex.Message,
            };
        }
    }

    /// <summary>Stops process scans while the window is hidden, and catches up as soon as it is shown.</summary>
    public void SetViewVisible(bool visible)
    {
        if (_viewVisible == visible) return;
        _viewVisible = visible;
        if (!visible) _processTimer.Stop();
        else if (_initialized && !_disposed)
        {
            _processTimer.Start();
            _ = RefreshProcessesAsync();
        }
    }

    private void RuleManagerOnRulesChanged(object? sender, EventArgs e) => SyncRulesFromManager();

    private async void ClockTick(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        bool expired = false;
        foreach (var row in Rules)
            if (row.Rule.IsExpired(now) != row.IsExpired) expired |= row.RefreshLifetime(now);
        if (expired)
        {
            OnPropertyChanged(nameof(ActiveRuleCount));
            OnPropertyChanged(nameof(SelectedRuleSummary));
        }
        await CheckScheduleAsync();
    }

    private async Task CheckScheduleAsync()
    {
        if (_services.Scheduler is { } scheduler)
            await scheduler.CheckDueAsync();
    }

    private void OnProfileApplied(object? sender, UserSettings settings)
    {
        _settings = settings;
        HideMicrosoftProcesses = settings.HideMicrosoftProcesses;
    }

    private void ShowStartupPersistenceWarnings()
    {
        var owner = WpfApplication.Current.MainWindow;
        if (!string.IsNullOrWhiteSpace(_services.RuleManager.LastLoadWarningMessage))
        {
            ThemedDialog.Show(owner,
                "Rules could not be loaded",
                _services.RuleManager.LastLoadWarningMessage,
                ThemedDialogKind.Warning,
                ThemedDialogButtons.Ok);
        }

        var settingsWarning = UserSettingsStore.ConsumeLastLoadWarning();
        if (!string.IsNullOrWhiteSpace(settingsWarning))
        {
            ThemedDialog.Show(owner,
                "Settings could not be loaded",
                settingsWarning,
                ThemedDialogKind.Warning,
                ThemedDialogButtons.Ok);
        }
    }

    private void SetTheme(AppTheme theme)
    {
        if (Theme == theme) return;
        ThemeManager.Apply(theme);
        _settings.Theme = theme;
        UserSettingsStore.Save(_settings);
    }

    partial void OnHideMicrosoftProcessesChanged(bool value)
    {
        if (_settings.HideMicrosoftProcesses != value)
        {
            _settings.HideMicrosoftProcesses = value;
            UserSettingsStore.Save(_settings);
        }
        RebuildGroups(_lastProcessSnapshot);
    }

    partial void OnSelectedProcessNodeChanged(object? value)
    {
        NewRuleFromSelectedProcessCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedRuleSummary));
    }

    partial void OnSelectedRuleChanged(RuleRowViewModel? value)
    {
        EditRuleCommand.NotifyCanExecuteChanged();
        DeleteRuleCommand.NotifyCanExecuteChanged();
        ToggleSelectedRuleCommand.NotifyCanExecuteChanged();
        NotifyMoveCommands();
    }

    partial void OnSortKeyChanged(ProcessSortKey value)
    {
        _settings.ProcessSort = value;
        UserSettingsStore.Save(_settings);
        _ui.Invoke(ApplySortInPlace);
    }

    partial void OnSortDescendingChanged(bool value)
    {
        _settings.ProcessSortDescending = value;
        UserSettingsStore.Save(_settings);
        _ui.Invoke(ApplySortInPlace);
    }

    [RelayCommand]
    private void SetSort(string keyName)
    {
        if (!Enum.TryParse<ProcessSortKey>(keyName, out var key)) return;
        if (SortKey == key)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortKey = key;
            // Memory / Download / Upload default to descending — that's what users want.
            SortDescending = key is ProcessSortKey.Memory or ProcessSortKey.Download
                                  or ProcessSortKey.Upload or ProcessSortKey.Instances;
        }
    }

    // Overlapping requests are merged below, so Refresh stays available instead of flickering on every scan.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshProcessesAsync()
    {
        if (_disposed) return;
        if (IsRefreshingProcesses)
        {
            _processRefreshPending = true;
            return;
        }

        IsRefreshingProcesses = true;
        try
        {
            do
            {
                _processRefreshPending = false;
                var procs = await Task.Run(() => _services.ProcessService.GetProcesses(includeSystem: false));
                if (_disposed) return;
                _lastProcessSnapshot = procs;
                RebuildGroups(procs);
                LastRefreshMessage = $"Updated {DateTime.Now:T}";
            }
            while (_processRefreshPending && !_disposed);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Process refresh failed");
            LastRefreshMessage = "Process scan failed — check logs";
        }
        finally
        {
            IsRefreshingProcesses = false;
        }
    }

    private void RebuildGroups(IReadOnlyList<ProcessInfo> procs)
    {
        var filter = ProcessFilter?.Trim();

        // Bucket incoming processes by exe name, applying filters first.
        var incoming = new Dictionary<string, List<ProcessInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs)
        {
            if (HideMicrosoftProcesses && p.IsMicrosoft) continue;
            if (!string.IsNullOrEmpty(filter)
                && !p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && (p.Description is null || !p.Description.Contains(filter, StringComparison.OrdinalIgnoreCase))
                && (p.CompanyName is null || !p.CompanyName.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (!incoming.TryGetValue(p.Name, out var list))
                incoming[p.Name] = list = new List<ProcessInfo>();
            list.Add(p);
        }

        // Reconcile groups in place. Updating existing VMs (instead of recreating them) is what
        // keeps TreeView selection alive across the 3s refresh.
        var existingGroups = ProcessGroups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);

        // Remove groups that no longer have any matching process.
        foreach (var name in existingGroups.Keys.ToList())
        {
            if (!incoming.ContainsKey(name))
            {
                ProcessGroups.Remove(existingGroups[name]);
                existingGroups.Remove(name);
            }
        }

        // Add or update each surviving / new group.
        foreach (var (name, items) in incoming)
        {
            if (!existingGroups.TryGetValue(name, out var group))
            {
                var first = items[0];
                group = new ProcessGroupViewModel(name)
                {
                    Description = string.IsNullOrWhiteSpace(first.Description) ? "—" : first.Description!,
                    ExecutablePath = first.ExecutablePath ?? "—",
                    IsMicrosoft = first.IsMicrosoft,
                };
                existingGroups.Add(name, group);
                ProcessGroups.Add(group);
            }
            else
            {
                // Refresh group-level metadata in case it improved between scans.
                var first = items[0];
                var desc = string.IsNullOrWhiteSpace(first.Description) ? "—" : first.Description!;
                if (group.Description != desc) group.Description = desc;
                var path = first.ExecutablePath ?? "—";
                if (group.ExecutablePath != path) group.ExecutablePath = path;
            }

            // Reconcile children by PID.
            var existingChildren = group.Children.ToDictionary(c => c.ProcessId);
            var seenPids = new HashSet<int>();
            foreach (var p in items)
            {
                seenPids.Add(p.ProcessId);
                if (existingChildren.TryGetValue(p.ProcessId, out var row))
                    row.UpdateInfo(p);
                else
                {
                    row = new ProcessRowViewModel(p);
                    if (_lastProcessRates.TryGetValue(p.ProcessId, out var rate))
                    {
                        row.CurrentDownloadBps = rate.DownloadBytesPerSecond;
                        row.CurrentUploadBps = rate.UploadBytesPerSecond;
                    }
                    group.Children.Add(row);
                }
            }
            for (int i = group.Children.Count - 1; i >= 0; i--)
            {
                if (!seenPids.Contains(group.Children[i].ProcessId))
                    group.Children.RemoveAt(i);
            }
            group.RecalcMemory();
            group.RecalcThroughput();
        }

        ApplySortInPlace();
        VisibleApplicationCount = ProcessGroups.Count;
        VisibleProcessCount = ProcessGroups.Sum(g => g.InstanceCount);
        if (SelectedProcessNode is ProcessGroupViewModel selectedGroup && !ProcessGroups.Contains(selectedGroup)
            || SelectedProcessNode is ProcessRowViewModel selectedRow && !ProcessGroups.Any(g => g.Children.Contains(selectedRow)))
            SelectedProcessNode = null;
        OnPropertyChanged(nameof(SelectedRuleSummary));
    }

    private IEnumerable<ProcessGroupViewModel> SortGroups(IEnumerable<ProcessGroupViewModel> groups)
    {
        IOrderedEnumerable<ProcessGroupViewModel> sorted = SortKey switch
        {
            ProcessSortKey.Instances => SortDescending
                ? groups.OrderByDescending(g => g.InstanceCount)
                : groups.OrderBy(g => g.InstanceCount),
            ProcessSortKey.Memory => SortDescending
                ? groups.OrderByDescending(g => g.TotalWorkingSetBytes)
                : groups.OrderBy(g => g.TotalWorkingSetBytes),
            ProcessSortKey.Download => SortDescending
                ? groups.OrderByDescending(g => g.CurrentDownloadBps)
                : groups.OrderBy(g => g.CurrentDownloadBps),
            ProcessSortKey.Upload => SortDescending
                ? groups.OrderByDescending(g => g.CurrentUploadBps)
                : groups.OrderBy(g => g.CurrentUploadBps),
            _ => SortDescending
                ? groups.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase)
                : groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
        };
        return sorted.ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase);
    }

    private void ApplySortInPlace()
    {
        // Reorder via Move() so we don't drop the TreeView selection.
        var sorted = SortGroups(ProcessGroups.ToList()).ToList();
        for (int target = 0; target < sorted.Count; target++)
        {
            var current = ProcessGroups.IndexOf(sorted[target]);
            if (current < 0) continue;
            if (current != target) ProcessGroups.Move(current, target);
        }
    }

    partial void OnProcessFilterChanged(string value) => RebuildGroups(_lastProcessSnapshot);

    /// <summary>
    /// Returns the first existing rule (if any) that matches the given process node.
    /// Collection order is preserved because the engine also uses first-match-wins semantics.
    /// </summary>
    public RuleRowViewModel? FindRuleForProcess(object? node) =>
        FirstMatchingRule(node, effectiveOnly: true) ?? FirstMatchingRule(node, effectiveOnly: false);

    private RuleRowViewModel? FirstMatchingRule(object? node, bool effectiveOnly)
    {
        string? exeName = node switch
        {
            ProcessGroupViewModel g => g.Name,
            ProcessRowViewModel r => r.Name,
            _ => null,
        };
        int pid = node is ProcessRowViewModel pr ? pr.ProcessId : 0;
        string? executablePath = node switch
        {
            ProcessGroupViewModel g => g.CommonExecutablePath,
            ProcessRowViewModel r => r.Info.ExecutablePath,
            _ => null,
        };
        if (exeName is null && pid == 0 && executablePath is null) return null;
        if (effectiveOnly && node is ProcessRowViewModel { ProcessId: <= 0 or 4 }) return null;

        foreach (var rule in Rules)
        {
            var r = rule.Rule;
            if (effectiveOnly && !rule.IsActivelyLimited) continue;
            if (exeName is not null
                && r.MatchKind == RuleMatchKind.ExecutableName
                && RuleMatchNormalizer.MatchValuesEqual(RuleMatchKind.ExecutableName, r.MatchValue, exeName))
                return rule;
            if (pid != 0
                && r.MatchKind == RuleMatchKind.ProcessId
                && int.TryParse(RuleMatchNormalizer.NormalizeForComparison(RuleMatchKind.ProcessId, r.MatchValue), out var rpid)
                && rpid == pid)
                return rule;
            if (executablePath is not null
                && r.MatchKind == RuleMatchKind.ExecutablePath
                && RuleMatchNormalizer.MatchValuesEqual(RuleMatchKind.ExecutablePath, r.MatchValue, executablePath))
                return rule;
        }
        return null;
    }

    public string SelectedRuleSummary
    {
        get
        {
            RuleRowViewModel? winner;
            if (SelectedProcessNode is ProcessGroupViewModel group && group.Children.Count > 0)
            {
                winner = FirstMatchingRule(group.Children[0], true);
                if (group.Children.Skip(1).Any(child => FirstMatchingRule(child, true) != winner))
                    return "Rules differ by instance. Expand the app to see which rule wins.";
            }
            else if (SelectedProcessNode is ProcessRowViewModel row)
                winner = FirstMatchingRule(row, true);
            else return "Select an app, or expand it to limit one instance.";
            return winner is null ? "No enabled limit matches this selection."
                : $"First match · #{winner.Priority} {winner.Name}";
        }
    }

    private bool CanMoveRuleUp() => SelectedRule is { } row && Rules.IndexOf(row) > 0;
    private bool CanMoveRuleDown() => SelectedRule is { Priority: > 0 } row && row.Priority < Rules.Count;

    private void NotifyMoveCommands()
    {
        MoveRuleUpCommand.NotifyCanExecuteChanged();
        MoveRuleDownCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanMoveRuleUp))]
    private Task MoveRuleUp() => MoveSelectedRuleAsync(-1);

    [RelayCommand(CanExecute = nameof(CanMoveRuleDown))]
    private Task MoveRuleDown() => MoveSelectedRuleAsync(1);

    private async Task MoveSelectedRuleAsync(int offset)
    {
        if (SelectedRule is not { } row) return;
        try { await _services.RuleManager.MoveAsync(row.Id, offset); }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to reorder rule");
            ThemedDialog.Show(WpfApplication.Current.MainWindow, "Could not reorder rule", ex.Message,
                ThemedDialogKind.Error, ThemedDialogButtons.Ok);
        }
    }

    private bool HasMatchingRule(object? node) => FindRuleForProcess(node) is not null;

    [RelayCommand(CanExecute = nameof(HasMatchingRule))]
    private async Task EditRuleForProcess(object? node)
    {
        var rule = FindRuleForProcess(node);
        if (rule is null) return;
        SelectedRule = rule;
        await EditRule();
    }

    [RelayCommand]
    private async Task EditRuleForRow(RuleRowViewModel? row)
    {
        if (row is null) return;
        SelectedRule = row;
        await EditRule();
    }

    [RelayCommand]
    private async Task NewRuleFromProcessNode(object? node)
    {
        SelectedProcessNode = node;
        await NewRuleFromSelectedProcess();
    }

    private bool CanCreateRuleFromSelectedProcess() =>
        SelectedProcessNode is ProcessRowViewModel or ProcessGroupViewModel;

    [RelayCommand(CanExecute = nameof(CanCreateRuleFromSelectedProcess))]
    private async Task NewRuleFromSelectedProcess()
    {
        BandwidthRule rule;
        string? path;
        switch (SelectedProcessNode)
        {
            case ProcessRowViewModel row:
                path = row.Info.ExecutablePath;
                rule = new BandwidthRule
                {
                    Name = row.Name,
                    MatchKind = RuleMatchKind.ProcessId,
                    MatchValue = row.ProcessId.ToString(CultureInfo.InvariantCulture),
                };
                break;
            case ProcessGroupViewModel group:
                path = group.CommonExecutablePath;
                rule = new BandwidthRule
                {
                    Name = group.Name,
                    MatchKind = RuleMatchKind.ExecutableName,
                    MatchValue = group.Name,
                };
                break;
            default: return;
        }
        var targets = new Dictionary<RuleMatchKind, string> { [RuleMatchKind.ExecutableName] = rule.Name };
        if (!string.IsNullOrWhiteSpace(path)) targets[RuleMatchKind.ExecutablePath] = path;
        await OpenEditorAsync(rule, targets);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var window = new Views.SettingsWindow(_services)
        {
            Owner = WpfApplication.Current.MainWindow,
        };
        window.ShowDialog();

        // Pick up any settings changes the dialog persisted to disk.
        _settings = UserSettingsStore.Load();
        if (HideMicrosoftProcesses != _settings.HideMicrosoftProcesses)
            HideMicrosoftProcesses = _settings.HideMicrosoftProcesses;
        ApplyRefreshInterval(_settings.ProcessRefreshSeconds);
        _services.TrayIcon.ApplySettings(_settings);
    }

    [RelayCommand]
    private async Task NewBlankRule()
    {
        var rule = new BandwidthRule
        {
            Name = "",
            MatchKind = RuleMatchKind.ExecutableName,
            MatchValue = "",
        };
        await OpenEditorAsync(rule);
    }

    private bool CanEditRule() => SelectedRule is not null;

    [RelayCommand(CanExecute = nameof(CanEditRule))]
    private async Task EditRule()
    {
        if (SelectedRule is null) return;
        await OpenEditorAsync(SelectedRule.Rule.Copy());
    }

    private bool CanDeleteRule() => SelectedRule is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteRule))]
    private async Task DeleteRuleAsync()
    {
        var selected = SelectedRule;
        if (selected is null) return;
        var result = ThemedDialog.Show(WpfApplication.Current.MainWindow,
            $"Delete rule '{selected.Name}'?",
            "The rule will be removed and no longer applied.",
            ThemedDialogKind.Question, ThemedDialogButtons.YesNo);
        if (result != ThemedDialogResult.Yes) return;
        try
        {
            await _services.RuleManager.RemoveAsync(selected.Id);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to delete rule");
            ThemedDialog.Show(WpfApplication.Current.MainWindow,
                "Could not delete rule",
                ex.Message,
                ThemedDialogKind.Error,
                ThemedDialogButtons.Ok);
        }
    }

    [RelayCommand]
    private async Task ToggleRuleAsync(RuleRowViewModel? vm)
    {
        if (vm is null || vm.Enabled == (vm.Rule.Enabled && !vm.IsExpired)) return;
        var requested = vm.Enabled;
        try
        {
            await _services.RuleManager.ToggleAsync(vm.Id, requested);
        }
        catch (Exception ex)
        {
            vm.RefreshLifetime(DateTimeOffset.UtcNow);
            Log.Error(ex, "Failed to toggle rule");
            ThemedDialog.Show(WpfApplication.Current.MainWindow,
                "Could not update rule",
                ex.Message,
                ThemedDialogKind.Error,
                ThemedDialogButtons.Ok);
        }
    }

    private bool CanToggleSelectedRule() => SelectedRule is not null && !ToggleRuleCommand.IsRunning;

    [RelayCommand(CanExecute = nameof(CanToggleSelectedRule))]
    private async Task ToggleSelectedRuleAsync()
    {
        var selected = SelectedRule;
        if (selected is null || !ToggleRuleCommand.CanExecute(selected)) return;
        selected.Enabled = !selected.Enabled;
        await ToggleRuleCommand.ExecuteAsync(selected);
    }

    private async Task OpenEditorAsync(BandwidthRule rule, IReadOnlyDictionary<RuleMatchKind, string>? targets = null)
    {
        var existing = _services.RuleManager.Rules.ToList();
        var dialog = new Views.RuleEditorWindow(rule, existing, _settings.DefaultRateUnit, targets)
        {
            Owner = WpfApplication.Current.MainWindow,
        };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                await _services.RuleManager.AddOrUpdateAsync(dialog.Result!, existing.Any(r => r.Id == rule.Id));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to save rule");
                ThemedDialog.Show(WpfApplication.Current.MainWindow,
                    "Could not save rule",
                    ex.Message,
                    ThemedDialogKind.Error,
                    ThemedDialogButtons.Ok);
            }
        }
    }

    private void SyncRulesFromManager()
    {
        _ui.Invoke(() =>
        {
            var selectedId = SelectedRule?.Id;
            var incoming = _services.RuleManager.Rules.ToList();
            var existing = Rules.ToDictionary(r => r.Id);
            var incomingIds = incoming.Select(r => r.Id).ToHashSet();

            for (int i = Rules.Count - 1; i >= 0; i--)
            {
                if (!incomingIds.Contains(Rules[i].Id))
                    Rules.RemoveAt(i);
            }

            for (int target = 0; target < incoming.Count; target++)
            {
                var rule = incoming[target];
                if (existing.TryGetValue(rule.Id, out var row) && Rules.Contains(row))
                {
                    row.UpdateRule(rule);
                    var current = Rules.IndexOf(row);
                    if (current != target) Rules.Move(current, target);
                }
                else
                {
                    Rules.Insert(target, new RuleRowViewModel(rule));
                }
                Rules[target].Priority = target + 1;
            }

            SavedRuleCount = Rules.Count;
            OnPropertyChanged(nameof(ActiveRuleCount));
            EditRuleForProcessCommand.NotifyCanExecuteChanged();
            SelectedRule = selectedId is Guid id ? Rules.FirstOrDefault(r => r.Id == id) : null;
            NotifyMoveCommands();
            OnPropertyChanged(nameof(SelectedRuleSummary));
        });
    }

    partial void OnEngineStatusChanged(EngineStatus value)
    {
        OnPropertyChanged(nameof(IsEngineRunning));
        OnPropertyChanged(nameof(ActiveRuleCount));
        StartEngineCommand.NotifyCanExecuteChanged();
    }

    private void OnEngineStatusChanged(object? sender, EngineStatusChangedEventArgs e)
    {
        // Never block a packet worker waiting for the UI during shutdown.
        DispatchEngineUpdate(() =>
        {
            EngineStatus = e.Status;
            EngineStatusMessage = e.Message ?? DescribeEngineStatus(e.Status);
            if (e.Status is not EngineStatus.Running and not EngineStatus.Starting)
                ResetLiveActivity();
        });
    }

    private static string DescribeEngineStatus(EngineStatus status) => status switch
    {
        EngineStatus.Running => "Traffic shaping active",
        EngineStatus.Starting => "Starting packet engine",
        EngineStatus.Faulted => "Traffic shaping unavailable",
        _ => "Traffic shaping stopped",
    };

    private void ResetLiveActivity()
    {
        _lastProcessRates.Clear();
        TrafficHistory.Clear();
        TotalDownloadBps = 0;
        TotalUploadBps = 0;
        foreach (var group in ProcessGroups)
        {
            foreach (var child in group.Children)
            {
                child.CurrentDownloadBps = 0;
                child.CurrentUploadBps = 0;
            }
            group.RecalcThroughput();
        }
        foreach (var rule in Rules)
        {
            rule.CurrentDownloadBps = 0;
            rule.CurrentUploadBps = 0;
        }
    }

    private void OnThroughput(object? sender, EngineThroughputEventArgs e)
    {
        DispatchEngineUpdate(() =>
        {
            if (EngineStatus != EngineStatus.Running) return;
            var row = Rules.FirstOrDefault(r => r.Id == e.RuleId);
            if (row is null || !row.IsActivelyLimited) return;
            row.CurrentDownloadBps = e.DownloadBytesPerSecond;
            row.CurrentUploadBps = e.UploadBytesPerSecond;
        });
    }

    private void OnProcessThroughput(object? sender, ProcessThroughputEventArgs e)
    {
        var sampledAt = Stopwatch.GetTimestamp();
        // Build a quick pid -> sample lookup, then walk the tree once.
        var lookup = new Dictionary<int, ProcessThroughputSample>(e.Samples.Count);
        foreach (var s in e.Samples) lookup[s.ProcessId] = s;

        DispatchEngineUpdate(() =>
        {
            if (EngineStatus != EngineStatus.Running) return;
            _lastProcessRates = lookup;
            foreach (var group in ProcessGroups)
            {
                foreach (var child in group.Children)
                {
                    if (lookup.TryGetValue(child.ProcessId, out var sample))
                    {
                        child.CurrentDownloadBps = sample.DownloadBytesPerSecond;
                        child.CurrentUploadBps = sample.UploadBytesPerSecond;
                    }
                    else
                    {
                        // No samples this tick = zero throughput.
                        child.CurrentDownloadBps = 0;
                        child.CurrentUploadBps = 0;
                    }
                }
                group.RecalcThroughput();
            }
            // Search and visibility filters must not change dashboard traffic totals.
            TotalDownloadBps = lookup.Values.Sum(s => s.DownloadBytesPerSecond);
            TotalUploadBps = lookup.Values.Sum(s => s.UploadBytesPerSecond);
            TrafficHistory.Append(sampledAt, TotalDownloadBps, TotalUploadBps);
            if (SortKey is ProcessSortKey.Download or ProcessSortKey.Upload)
                ApplySortInPlace();
        });
    }

    private void DispatchEngineUpdate(Action update)
    {
        if (_disposed || _ui.HasShutdownStarted) return;
        void Apply()
        {
            if (!_disposed) update();
        }
        if (_ui.CheckAccess()) Apply();
        else _ui.BeginInvoke((Action)Apply);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _processTimer.Stop();
        _clockTimer.Stop();
        _clockTimer.Tick -= ClockTick;
        _services.ProfileApplied -= OnProfileApplied;
        _services.Engine.StatusChanged -= OnEngineStatusChanged;
        _services.Engine.Throughput -= OnThroughput;
        _services.Engine.ProcessThroughput -= OnProcessThroughput;
        _services.RuleManager.RulesChanged -= RuleManagerOnRulesChanged;
        ThemeManager.Changed -= _themeChangedHandler;
    }
}

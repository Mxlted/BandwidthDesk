using System;
using System.IO;
using BandwidthDesk.Core;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Processes;
using BandwidthDesk.Core.Throttling;
using BandwidthDesk.Engine.WinDivert;

namespace BandwidthDesk.App.Services;

/// <summary>
/// Tiny hand-rolled container. WPF + DI hosts are overkill for an app this size.
/// </summary>
public sealed class AppServices : IDisposable
{
    public IRuleStore RuleStore { get; private set; } = null!;
    public ProcessService ProcessService { get; private set; } = null!;
    public IThrottlingEngine Engine { get; private set; } = null!;
    public RuleManager RuleManager { get; private set; } = null!;
    public ProfileStore ProfileStore { get; private set; } = null!;
    public ProfileScheduler Scheduler { get; private set; } = null!;
    public event EventHandler<UserSettings>? ProfileApplied;
    private readonly SemaphoreSlim _profileGate = new(1, 1);
    public TrayIconService TrayIcon { get; private set; } = null!;

    public void Initialize()
    {
        RuleStore = new JsonRuleStore();
        ProcessService = new ProcessService();
        Engine = new WinDivertThrottlingEngine();
        RuleManager = new RuleManager(RuleStore, Engine);
        ProfileStore = new ProfileStore();
        Scheduler = new ProfileScheduler(Path.Combine(AppPaths.DataDirectory, "schedules.json"), async key =>
        {
            var profile = await ProfileStore.LoadAsync(key) ?? throw new IOException($"Could not load profile '{key}'.");
            await ApplyProfileAsync(profile, UserSettingsStore.Load, UserSettingsStore.SaveOrThrow);
        });
        TrayIcon = new TrayIconService();
        TrayIcon.Initialize();
    }

    public async Task ApplyProfileAsync(Profile profile, Func<UserSettings> loadSettings, Action<UserSettings> saveSettings)
    {
        await _profileGate.WaitAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var rules = profile.Rules.Select(r =>
            {
                var rule = r.CopyForProfile(now);
                rule.StartDuration(now);
                return rule;
            }).ToList();
            UserSettings settings = null!;
            await RuleManager.ReplaceAllAsync(rules, () =>
            {
                settings = loadSettings();
                settings.Theme = profile.Theme;
                settings.HideMicrosoftProcesses = profile.HideMicrosoftProcesses;
                saveSettings(settings);
            });
            ThemeManager.Apply(profile.Theme);
            ProfileApplied?.Invoke(this, settings);
        }
        finally { _profileGate.Release(); }
    }

    public void Dispose()
    {
        try { Engine?.Dispose(); } catch { }
        try { TrayIcon?.Dispose(); } catch { }
    }
}

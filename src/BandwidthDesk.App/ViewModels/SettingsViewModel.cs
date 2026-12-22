using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.Views;
using BandwidthDesk.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using WpfApplication = System.Windows.Application;
using Win32OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Win32SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace BandwidthDesk.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Func<UserSettings> _getSettings;
    private readonly Action<UserSettings> _saveSettings;

    public ObservableCollection<string> Profiles { get; } = new();
    public ProfileScheduler Scheduler => _services.Scheduler;
    [ObservableProperty] private ProfileSchedule? _selectedSchedule;

    [ObservableProperty] private string? _selectedProfile;
    [ObservableProperty] private string _newProfileName = "";
    [ObservableProperty] private AppTheme _theme;
    [ObservableProperty] private bool _hideMicrosoftProcesses;
    [ObservableProperty] private RateUnit _defaultRateUnit;
    [ObservableProperty] private int _processRefreshSeconds;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _showTrayNotifications;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _profilesDirectory = ProfileStore.Directory;
    [ObservableProperty] private string _dataDirectory = BandwidthDesk.Core.AppPaths.DataDirectory;
    [ObservableProperty] private string _logsDirectory = BandwidthDesk.Core.AppPaths.LogDirectory;

    public bool IsThemeDark
    {
        get => Theme == AppTheme.Dark;
        set { if (value) Theme = AppTheme.Dark; }
    }
    public bool IsThemeLight
    {
        get => Theme == AppTheme.Light;
        set { if (value) Theme = AppTheme.Light; }
    }
    public bool IsThemeOled
    {
        get => Theme == AppTheme.Oled;
        set { if (value) Theme = AppTheme.Oled; }
    }

    public bool IsUnitBps
    {
        get => DefaultRateUnit == RateUnit.Bps;
        set { if (value) DefaultRateUnit = RateUnit.Bps; }
    }
    public bool IsUnitKBps
    {
        get => DefaultRateUnit == RateUnit.KBps;
        set { if (value) DefaultRateUnit = RateUnit.KBps; }
    }
    public bool IsUnitMBps
    {
        get => DefaultRateUnit == RateUnit.MBps;
        set { if (value) DefaultRateUnit = RateUnit.MBps; }
    }

    public SettingsViewModel(AppServices services, Func<UserSettings> getSettings, Action<UserSettings> saveSettings)
    {
        _services = services;
        _getSettings = getSettings;
        _saveSettings = saveSettings;

        var s = _getSettings();
        _theme = s.Theme;
        _hideMicrosoftProcesses = s.HideMicrosoftProcesses;
        _defaultRateUnit = s.DefaultRateUnit;
        _processRefreshSeconds = Math.Clamp(s.ProcessRefreshSeconds, 1, 30);
        _minimizeToTray = s.MinimizeToTray;
        _closeToTray = s.CloseToTray;
        _showTrayNotifications = s.ShowTrayNotifications;

        RefreshProfileList();
        _services.ProfileApplied += OnProfileApplied;
    }

    public void Dispose() => _services.ProfileApplied -= OnProfileApplied;

    private void OnProfileApplied(object? sender, UserSettings settings)
    {
        Theme = settings.Theme;
        HideMicrosoftProcesses = settings.HideMicrosoftProcesses;
    }

    public bool IsRefreshFast    { get => ProcessRefreshSeconds == 1; set { if (value) ProcessRefreshSeconds = 1; } }
    public bool IsRefreshNormal  { get => ProcessRefreshSeconds == 3; set { if (value) ProcessRefreshSeconds = 3; } }
    public bool IsRefreshSlow    { get => ProcessRefreshSeconds == 10; set { if (value) ProcessRefreshSeconds = 10; } }

    partial void OnSelectedProfileChanged(string? value)
    {
        ApplyProfileCommand.NotifyCanExecuteChanged();
        DeleteProfileCommand.NotifyCanExecuteChanged();
        ExportProfileCommand.NotifyCanExecuteChanged();
    }

    partial void OnNewProfileNameChanged(string value) =>
        SaveCurrentAsProfileCommand.NotifyCanExecuteChanged();

    partial void OnProcessRefreshSecondsChanged(int value)
    {
        var s = _getSettings();
        s.ProcessRefreshSeconds = value;
        _saveSettings(s);
        OnPropertyChanged(nameof(IsRefreshFast));
        OnPropertyChanged(nameof(IsRefreshNormal));
        OnPropertyChanged(nameof(IsRefreshSlow));
    }

    partial void OnThemeChanged(AppTheme value)
    {
        if (ThemeManager.Current != value) ThemeManager.Apply(value);
        var s = _getSettings();
        if (s.Theme != value)
        {
            s.Theme = value;
            _saveSettings(s);
        }
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeOled));
    }

    partial void OnHideMicrosoftProcessesChanged(bool value)
    {
        var s = _getSettings();
        if (s.HideMicrosoftProcesses == value) return;
        s.HideMicrosoftProcesses = value;
        _saveSettings(s);
    }

    partial void OnDefaultRateUnitChanged(RateUnit value)
    {
        var s = _getSettings();
        s.DefaultRateUnit = value;
        _saveSettings(s);
        OnPropertyChanged(nameof(IsUnitBps));
        OnPropertyChanged(nameof(IsUnitKBps));
        OnPropertyChanged(nameof(IsUnitMBps));
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        var s = _getSettings();
        s.MinimizeToTray = value;
        _saveSettings(s);
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        var s = _getSettings();
        s.CloseToTray = value;
        _saveSettings(s);
    }

    partial void OnShowTrayNotificationsChanged(bool value)
    {
        var s = _getSettings();
        s.ShowTrayNotifications = value;
        _saveSettings(s);
    }

    private bool CanSaveCurrentAsProfile() => !string.IsNullOrWhiteSpace(NewProfileName);

    [RelayCommand(CanExecute = nameof(CanSaveCurrentAsProfile))]
    private async Task SaveCurrentAsProfile()
    {
        var name = (NewProfileName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Status("Enter a name for the new profile first.");
            return;
        }

        var storageKey = ProfileStore.StorageKeyForName(name);
        var existingProfile = Profiles.FirstOrDefault(profile =>
            string.Equals(ProfileStore.StorageKeyForName(profile), storageKey, StringComparison.OrdinalIgnoreCase));
        if (existingProfile is not null)
        {
            var ok = ThemedDialog.Show(
                WpfApplication.Current.Windows.OfType<Views.SettingsWindow>().FirstOrDefault(),
                "Overwrite profile?",
                $"A profile named '{existingProfile}' already uses this storage name. Overwrite it?",
                ThemedDialogKind.Question, ThemedDialogButtons.YesNo);
            if (ok != ThemedDialogResult.Yes) return;
        }

        var settings = _getSettings();
        var now = DateTimeOffset.UtcNow;
        var profile = new Profile
        {
            Name = name,
            Theme = settings.Theme,
            HideMicrosoftProcesses = settings.HideMicrosoftProcesses,
            Rules = _services.RuleManager.Rules.Select(r => r.CopyForProfile(now)).ToList(),
        };

        try
        {
            await _services.ProfileStore.SaveAsync(profile);
            NewProfileName = "";
            RefreshProfileList();
            SelectedProfile = Profiles.FirstOrDefault(p =>
                string.Equals(ProfileStore.StorageKeyForName(p), storageKey, StringComparison.OrdinalIgnoreCase));
            Status($"Saved profile '{name}'.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save profile");
            Status("Failed to save: " + ex.Message);
        }
    }

    private bool HasSelectedProfile() => !string.IsNullOrWhiteSpace(SelectedProfile);

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task ApplyProfile()
    {
        if (string.IsNullOrEmpty(SelectedProfile)) return;

        var profile = await _services.ProfileStore.LoadAsync(SelectedProfile);
        if (profile is null)
        {
            Status($"Could not load profile '{SelectedProfile}'.");
            return;
        }

        var confirm = ThemedDialog.Show(
            WpfApplication.Current.Windows.OfType<Views.SettingsWindow>().FirstOrDefault(),
            $"Apply profile '{profile.Name}'?",
            $"This replaces your current rules with {profile.Rules.Count} rule(s) from the profile and switches the theme.",
            ThemedDialogKind.Question, ThemedDialogButtons.OkCancel);
        if (confirm != ThemedDialogResult.Ok) return;

        try
        {
            await _services.ApplyProfileAsync(profile, _getSettings, _saveSettings);

            Status($"Applied profile '{profile.Name}' ({profile.Rules.Count} rules).");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to apply profile");
            Status("Failed to apply: " + ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task DeleteProfile()
    {
        if (string.IsNullOrEmpty(SelectedProfile)) return;

        var confirm = ThemedDialog.Show(
            WpfApplication.Current.Windows.OfType<Views.SettingsWindow>().FirstOrDefault(),
            $"Delete profile '{SelectedProfile}'?",
            "This removes the saved profile and its scheduled switches.",
            ThemedDialogKind.Warning, ThemedDialogButtons.YesNo);
        if (confirm != ThemedDialogResult.Yes) return;

        try
        {
            var deleted = SelectedProfile;
            await Scheduler.DeleteProfileAsync(deleted, _services.ProfileStore);
            RefreshProfileList();
            SelectedProfile = null;
            Status($"Deleted profile '{deleted}'.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to delete profile");
            Status("Failed to delete: " + ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task ExportProfile()
    {
        if (string.IsNullOrEmpty(SelectedProfile)) return;

        var profile = await _services.ProfileStore.LoadAsync(SelectedProfile);
        if (profile is null)
        {
            Status($"Could not load profile '{SelectedProfile}'.");
            return;
        }

        var dlg = new Win32SaveFileDialog
        {
            Title = "Export profile",
            FileName = SelectedProfile + ".bwprofile.json",
            DefaultExt = ".json",
            Filter = "BandwidthDesk profile (*.json)|*.json|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            await _services.ProfileStore.ExportAsync(profile, dlg.FileName);
            Status($"Exported to {dlg.FileName}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to export profile");
            Status("Export failed: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task ImportProfile()
    {
        var dlg = new Win32OpenFileDialog
        {
            Title = "Import profile",
            Filter = "BandwidthDesk profile (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var profile = await _services.ProfileStore.ImportAsync(dlg.FileName);
            if (profile is null)
            {
                Status("Import failed: file is not a valid BandwidthDesk profile.");
                return;
            }
            RefreshProfileList();
            var importedKey = ProfileStore.StorageKeyForName(profile.Name);
            SelectedProfile = Profiles.FirstOrDefault(p =>
                string.Equals(ProfileStore.StorageKeyForName(p), importedKey, StringComparison.OrdinalIgnoreCase));
            Status($"Imported as '{profile.Name}'. Click Apply to use it.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to import profile");
            Status("Import failed: " + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenProfilesFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = ProfileStore.Directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Status("Could not open folder: " + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = BandwidthDesk.Core.AppPaths.DataDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Status("Could not open folder: " + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = BandwidthDesk.Core.AppPaths.LogDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Status("Could not open folder: " + ex.Message);
        }
    }

    private void RefreshProfileList()
    {
        var names = _services.ProfileStore.ListProfileNames();
        Profiles.Clear();
        foreach (var n in names) Profiles.Add(n);
        AddScheduleCommand.NotifyCanExecuteChanged();
    }

    private void Status(string message)
    {
        StatusMessage = message;
        Log.Information("Settings: {Status}", message);
    }

    private bool CanAddSchedule() => Profiles.Count != 0;
    private bool HasSelectedSchedule() => SelectedSchedule is not null;
    partial void OnSelectedScheduleChanged(ProfileSchedule? value)
    {
        EditScheduleCommand.NotifyCanExecuteChanged();
        RemoveScheduleCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanAddSchedule))]
    private void AddSchedule() => OpenScheduleEditor(null);

    [RelayCommand(CanExecute = nameof(HasSelectedSchedule))]
    private void EditSchedule() => OpenScheduleEditor(SelectedSchedule);

    private void OpenScheduleEditor(ProfileSchedule? entry)
    {
        var editor = new ScheduleEditorWindow(Profiles, SelectedProfile, entry, Scheduler)
        {
            Owner = WpfApplication.Current.Windows.OfType<SettingsWindow>().FirstOrDefault(),
        };
        if (editor.ShowDialog() == true)
        {
            SelectedSchedule = Scheduler.Entries.FirstOrDefault(s => s.Id == editor.ScheduleId);
            Status("Schedule saved.");
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSchedule))]
    private async Task RemoveSchedule()
    {
        if (SelectedSchedule is not { } entry) return;
        try
        {
            await Scheduler.RemoveAsync(entry.Id);
            SelectedSchedule = null;
            Status("Schedule removed.");
        }
        catch (Exception ex) { Status("Could not remove schedule. " + ex.Message); }
    }
}

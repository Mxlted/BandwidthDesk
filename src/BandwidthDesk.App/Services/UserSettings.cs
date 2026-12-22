using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BandwidthDesk.Core;
using Serilog;

namespace BandwidthDesk.App.Services;

public sealed class UserSettings
{
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool HideMicrosoftProcesses { get; set; } = true;
    public ProcessSortKey ProcessSort { get; set; } = ProcessSortKey.Name;
    public bool ProcessSortDescending { get; set; }

    /// <summary>Default unit pre-selected in the rule editor for new rules.</summary>
    public RateUnit DefaultRateUnit { get; set; } = RateUnit.KBps;

    /// <summary>How often the process list refreshes, in seconds. Clamped to 1..30 at use sites.</summary>
    public int ProcessRefreshSeconds { get; set; } = 3;

    /// <summary>Hide the main window and keep the app available from the tray when minimized.</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>Hide the main window instead of exiting when the user clicks the close button.</summary>
    public bool CloseToTray { get; set; }

    /// <summary>Show a one-time tray hint when the app first hides to the notification area.</summary>
    public bool ShowTrayNotifications { get; set; } = true;

    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }
}

public enum ProcessSortKey
{
    Name,
    Instances,
    Memory,
    Download,
    Upload,
}

public enum RateUnit
{
    Bps,
    KBps,
    MBps,
}

/// <summary>The current user's settings.json.</summary>
public static class UserSettingsStore
{
    private static readonly UserSettingsFile Settings = new(Path.Combine(AppPaths.DataDirectory, "settings.json"));

    public static UserSettings Load() => Settings.Load();

    public static string? ConsumeLastLoadWarning() => Settings.ConsumeLoadWarning();

    public static void Save(UserSettings settings)
    {
        try
        {
            SaveOrThrow(settings);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to save user settings");
        }
    }

    public static void SaveOrThrow(UserSettings settings) => Settings.Save(settings);
}

/// <summary>
/// Stores settings as JSON on disk. Settings are loaded again before almost every change, so a file that
/// is only locked for a moment must be neither replaced nor set aside as corrupt.
/// </summary>
public sealed class UserSettingsFile(string path)
{
    private string? _lastGoodText;
    private bool _saveBlocked;
    private string? _loadWarning;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public UserSettings Load()
    {
        try
        {
            string? text = File.Exists(path) ? File.ReadAllText(path) : null;
            var settings = Parse(text);
            _lastGoodText = text;
            _saveBlocked = false;
            return settings;
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "Settings file is corrupt; using defaults");
            var backupPath = PreserveCorruptFile(path, ex);
            _lastGoodText = null;
            _saveBlocked = backupPath is null;
            _loadWarning = backupPath is null
                ? "BandwidthDesk could not read settings.json and used default settings. The original file could not be moved, so changes to settings are not saved."
                : $"BandwidthDesk could not read settings.json and used default settings. The unreadable file was preserved as {backupPath}.";
            return Parse(null);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open the settings file; using the last known settings");
            _saveBlocked = true;
            _loadWarning = "BandwidthDesk could not open settings.json. Changes to settings are not saved until it can be read again.";
            return Parse(_lastGoodText);
        }
    }

    public string? ConsumeLoadWarning()
    {
        var warning = _loadWarning;
        _loadWarning = null;
        return warning;
    }

    public void Save(UserSettings settings)
    {
        if (_saveBlocked)
            throw new IOException("Settings were not saved, because settings.json could not be read and might be overwritten.");

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var text = JsonSerializer.Serialize(settings, Json);
            File.WriteAllText(tempPath, text);
            File.Move(tempPath, path, overwrite: true);
            _lastGoodText = text;
        }
        finally { File.Delete(tempPath); }
    }

    private static UserSettings Parse(string? text) =>
        text is null ? new UserSettings { Theme = AppTheme.Light }
            : JsonSerializer.Deserialize<UserSettings>(text, Json) ?? new UserSettings();

    private static string? PreserveCorruptFile(string path, Exception cause)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var dir = Path.GetDirectoryName(path) ?? string.Empty;
            var name = Path.GetFileNameWithoutExtension(path);
            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var backupPath = Path.Combine(dir, $"{name}.corrupt-{timestamp}.json");
            int suffix = 2;
            while (File.Exists(backupPath))
                backupPath = Path.Combine(dir, $"{name}.corrupt-{timestamp}-{suffix++}.json");

            File.Move(path, backupPath);
            Log.Warning(cause, "Preserved unreadable settings file at {BackupPath}", backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to preserve unreadable settings file; path={Path}", path);
            return null;
        }
    }
}

using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;

namespace BandwidthDesk.App.Services;

[Flags]
public enum ScheduleDays
{
    Sunday = 1, Monday = 2, Tuesday = 4, Wednesday = 8, Thursday = 16, Friday = 32, Saturday = 64,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekend = Saturday | Sunday,
    EveryDay = Weekdays | Weekend,
}

public sealed record ProfileSchedule(Guid Id, string ProfileKey, ScheduleDays Days, TimeOnly Time, DateTimeOffset CreatedOrEditedUtc)
{
    [JsonIgnore] public string TimeLabel => Time.ToString("t", CultureInfo.CurrentCulture);
    [JsonIgnore] public string DaysLabel => Days switch
    {
        ScheduleDays.EveryDay => "Every day",
        ScheduleDays.Weekdays => "Weekdays",
        ScheduleDays.Weekend => "Weekends",
        _ => string.Join(", ", Enumerable.Range(1, 7).Select(n => (DayOfWeek)(n % 7))
            .Where(Includes).Select(d => CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(d))),
    };

    public bool Includes(DayOfWeek day) => (Days & (ScheduleDays)(1 << (int)day)) != 0;

    public DateTimeOffset? LatestOccurrence(DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (int i = 0; i <= 7; i++)
        {
            var date = today.AddDays(-i);
            if (!Includes(date.DayOfWeek)) continue;
            var local = date.ToDateTime(Time);
            // A skipped time runs at the first valid minute. A repeated time runs on its first occurrence.
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            var occurrence = new DateTimeOffset(local, offset).ToUniversalTime();
            if (occurrence <= now) return occurrence >= CreatedOrEditedUtc ? occurrence : null;
        }
        return null;
    }
}

public sealed partial class ProfileScheduler : ObservableObject
{
    private sealed record ScheduleFile(List<ProfileSchedule> Entries, DateTimeOffset? LastAppliedUtc);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly string _path;
    private readonly Func<string, Task> _applyProfile;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ScheduleFile _file = new([], null);
    private bool _loadFailed;
    private bool _checkpointPending;
    private DateTimeOffset _retryAfter;
    [ObservableProperty] private string _status = "";

    public IReadOnlyList<ProfileSchedule> Entries => _file.Entries;

    public ProfileScheduler(string path, Func<string, Task> applyProfile, TimeProvider? clock = null)
    {
        _path = path;
        _applyProfile = applyProfile;
        _clock = clock ?? TimeProvider.System;
        try
        {
            var saved = JsonSerializer.Deserialize<ScheduleFile>(File.ReadAllText(path), Json);
            if (saved?.Entries is null || saved.Entries.Any(s => s is null || !IsValid(s) || s.CreatedOrEditedUtc == default)
                || saved.Entries.Select(s => s.Id).Distinct().Count() != saved.Entries.Count)
                throw new JsonException("Invalid profile schedule.");
            var times = new Dictionary<TimeOnly, ScheduleDays>();
            foreach (var entry in saved.Entries)
            {
                var days = times.GetValueOrDefault(entry.Time);
                if ((days & entry.Days) != 0) throw new JsonException("Overlapping profile switches.");
                times[entry.Time] = days | entry.Days;
            }
            _file = saved;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex)
        {
            _loadFailed = true;
            Status = "Schedules could not be loaded. Check schedules.json and reopen BandwidthDesk.";
            Log.Warning(ex, "Could not load the profile schedule; preserving {Path}", path);
        }
    }

    private static bool IsValid(ProfileSchedule s) =>
        s.Id != Guid.Empty && !string.IsNullOrWhiteSpace(s.ProfileKey)
        && s.ProfileKey == ProfileStore.StorageKeyForName(s.ProfileKey)
        && s.Days != 0 && (s.Days & ~ScheduleDays.EveryDay) == 0 && s.Time.Ticks % TimeSpan.TicksPerMinute == 0;

    public async Task SaveAsync(ProfileSchedule entry)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsValid(entry)) throw new ArgumentException("Choose a profile, at least one day, and a time to the minute.");
            var entries = Entries.Where(s => s.Id != entry.Id).ToList();
            if (entries.Any(s => s.Time == entry.Time && (s.Days & entry.Days) != 0))
                throw new InvalidOperationException("Another profile already switches at this time on one of those days.");
            entries.Add(entry with { CreatedOrEditedUtc = _clock.GetUtcNow() });
            CommitEntries(entries);
        }
        finally { _gate.Release(); }
    }

    public Task RemoveAsync(Guid id) => RemoveWhereAsync(s => s.Id == id);
    public Task DeleteProfileAsync(string key, ProfileStore store) => RemoveWhereAsync(
        s => string.Equals(s.ProfileKey, key, StringComparison.OrdinalIgnoreCase), () => store.Delete(key));

    private async Task RemoveWhereAsync(Func<ProfileSchedule, bool> matches, Action? deleteProfile = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (_loadFailed) throw new IOException(Status);
            var original = _file.Entries;
            var entries = original.Where(s => !matches(s)).ToList();
            bool changed = entries.Count != original.Count;
            if (changed) CommitEntries(entries);
            try { deleteProfile?.Invoke(); }
            catch
            {
                if (changed) CommitEntries(original);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private void CommitEntries(List<ProfileSchedule> entries)
    {
        var updated = _file with { Entries = entries.OrderBy(s => s.Time).ThenBy(s => s.ProfileKey).ToList() };
        Write(updated);
        _file = updated;
        _checkpointPending = false;
        _retryAfter = default;
        Status = "";
        OnPropertyChanged(nameof(Entries));
    }

    public async Task CheckDueAsync()
    {
        var now = _clock.GetUtcNow();
        if (_loadFailed || now < _retryAfter || !await _gate.WaitAsync(0)) return;
        try
        {
            if (_checkpointPending)
            {
                Write(_file);
                _checkpointPending = false;
                Status = "The last scheduled switch was saved.";
            }
            var last = _file.LastAppliedUtc ?? DateTimeOffset.MinValue;
            // Only the latest missed switch is relevant after sleep or a restart.
            ProfileSchedule? due = null;
            foreach (var entry in Entries)
            {
                var occurrence = entry.LatestOccurrence(now, _clock.LocalTimeZone);
                if (occurrence is { } at && (at > last || (at == last && due is not null && entry.Time > due.Time)))
                {
                    due = entry;
                    last = at;
                }
            }
            if (due is null) return;
            await _applyProfile(due.ProfileKey);
            _file = _file with { LastAppliedUtc = last };
            _checkpointPending = true;
            Write(_file);
            _checkpointPending = false;
            Status = $"Applied {due.ProfileKey} at {TimeZoneInfo.ConvertTime(now, _clock.LocalTimeZone):g}.";
            Log.Information("Scheduled profile applied: {Profile}", due.ProfileKey);
        }
        catch (Exception ex)
        {
            _retryAfter = now.AddMinutes(1);
            Status = $"Schedule will retry in one minute. {ex.Message}";
            Log.Warning(ex, "Scheduled profile switch could not be completed");
        }
        finally { _gate.Release(); }
    }

    private void Write(ScheduleFile file)
    {
        if (_loadFailed) throw new IOException(Status);
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, Json));
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

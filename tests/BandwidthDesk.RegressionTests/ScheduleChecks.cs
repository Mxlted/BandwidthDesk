using System.IO;
using BandwidthDesk.App.Services;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Engine.WinDivert;

namespace BandwidthDesk.RegressionTests;

internal static class ScheduleChecks
{
    public static async Task Run(string root)
    {
        var profiles = new ProfileStore(Path.Combine(root, "schedule-profiles"));
        var work = new Profile
        {
            Name = "Work", Theme = AppTheme.Light, HideMicrosoftProcesses = false,
            Rules = [new() { MatchValue = "first", DurationMinutes = 30, UploadBytesPerSecond = 1024 }, new() { MatchValue = "second" }],
        };
        var night = new Profile { Name = "Night", Theme = AppTheme.Oled, Rules = [new() { MatchValue = "night" }] };
        await profiles.SaveAsync(work);
        await profiles.SaveAsync(night);
        var portable = Path.Combine(root, "timed-profile.json");
        await profiles.ExportAsync(work, portable);
        var imported = await profiles.ImportAsync(portable);
        Check(imported?.SchemaVersion == "2" && imported.Rules[0].DurationMinutes == 30 && imported.Rules[0].ExpiresAtUtc is null
            && (await profiles.LoadAsync("Night"))?.SchemaVersion == "1", "Timed profiles round-trip; ordinary profiles keep the legacy format");
        using var engine = new WinDivertThrottlingEngine();
        var manager = new RuleManager(new JsonRuleStore(Path.Combine(root, "scheduled-rules.json")), engine);
        var services = new AppServices();
        typeof(AppServices).GetProperty(nameof(AppServices.RuleManager))!.SetValue(services, manager);
        var applied = new List<string>();
        var settings = new UserSettings { MinimizeToTray = true };
        bool failNext = false;
        async Task Apply(string key)
        {
            if (failNext) { failNext = false; throw new IOException("Test file is busy"); }
            var profile = await profiles.LoadAsync(key) ?? throw new IOException("Profile is missing");
            await services.ApplyProfileAsync(profile, () => settings, s => settings = s);
            applied.Add(key);
        }
        var clock = new TestClock(new DateTimeOffset(2026, 2, 2, 8, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(root, "switches.json");
        var service = new ProfileScheduler(path, Apply, clock);
        var morning = new ProfileSchedule(Guid.NewGuid(), "Work", ScheduleDays.Weekdays, new(9, 0), default);
        var evening = new ProfileSchedule(Guid.NewGuid(), "Night", ScheduleDays.EveryDay, new(18, 0), default);
        await service.SaveAsync(morning);
        await service.SaveAsync(evening);
        await service.CheckDueAsync();
        Check(applied.Count == 0, "New schedules do not replay times before creation");
        try
        {
            await service.SaveAsync(evening with { Time = morning.Time });
            throw new Exception("Schedules with a conflicting weekday were accepted");
        }
        catch (InvalidOperationException) { }
        Check(service.Entries.Single(s => s.Id == evening.Id).Time == evening.Time, "Rejected edit leaves existing switch intact");
        clock.Now = clock.Now.AddHours(1);
        await Task.WhenAll(service.CheckDueAsync(), service.CheckDueAsync());
        var timed = manager.Rules[0];
        Check(applied.SequenceEqual(["Work"]) && manager.Rules.Select(r => r.MatchValue).SequenceEqual(["first", "second"]),
            "One due switch applies ordered rules exactly once across overlapping checks");
        Check(settings.Theme == AppTheme.Light && !settings.HideMicrosoftProcesses && settings.MinimizeToTray,
            "A scheduled profile applies saved preferences and preserves other settings");
        Check(timed.Id != work.Rules[0].Id && timed.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(29),
            "A profile application gives timed rules fresh deadlines and IDs");
        try
        {
            await services.ApplyProfileAsync(night, () => new UserSettings(), _ => throw new IOException("Settings file is locked"));
            throw new Exception("Unwritable preferences were reported as a successful profile application");
        }
        catch (IOException) { }
        await manager.LoadAsync();
        Check(manager.Rules[0].Id == timed.Id && settings.Theme == AppTheme.Light,
            "A preferences write failure preserves the previous rules and checkpoint");

        await manager.ReplaceAllAsync([new() { MatchValue = "manual" }]);
        service = new ProfileScheduler(path, Apply, clock);
        await service.CheckDueAsync();
        Check(manager.Rules.Single().MatchValue == "manual", "Restart preserves a manual override until the next scheduled switch");
        clock.Now = clock.Now.AddDays(5).AddHours(3); // Saturday noon, latest switch was Friday evening.
        await service.CheckDueAsync();
        Check(applied.SequenceEqual(["Work", "Night"]) && settings.Theme == AppTheme.Oled, "Resume catches only the latest missed switch");
        await service.CheckDueAsync();
        Check(applied.Count == 2, "Repeated ticks leave the applied profile alone");
        var weekend = evening with { Time = new(14, 0), Days = ScheduleDays.Weekend };
        await service.SaveAsync(weekend);
        clock.Now = clock.Now.AddHours(2);
        failNext = true;
        await service.CheckDueAsync();
        Check(applied.Count == 2 && service.Status.Contains("retry"), "A transient error keeps the switch pending");
        clock.Now = clock.Now.AddMinutes(1);
        await service.CheckDueAsync();
        Check(applied.Count == 3, "Retry applies the pending switch");
        var savedNight = Path.Combine(root, "schedule-profiles", "Night.json");
        using (File.Open(savedNight, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { await service.DeleteProfileAsync("Night", profiles); throw new Exception("Deleted a locked profile"); }
            catch (IOException) { }
        }
        Check(service.Entries.Count == 2, "Failed deletion restores the original schedule");
        await service.DeleteProfileAsync("night", profiles);
        Check(service.Entries.Count == 1 && !File.Exists(savedNight), "Removing a profile removes its switches case-insensitively");
        await service.RemoveAsync(morning.Id);
        Check(new ProfileScheduler(path, Apply, clock).Entries.Count == 0, "Schedule removal survives a restart");

        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var spring = morning with { Days = ScheduleDays.Sunday, Time = new(2, 30) };
        var jump = new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero);
        Check(spring.LatestOccurrence(jump, eastern) == jump, "A nonexistent local time fires at the first valid minute");
        var fall = spring with { Time = new(1, 30) };
        var first = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);
        Check(fall.LatestOccurrence(first, eastern) == first && fall.LatestOccurrence(first.AddHours(1), eastern) == first,
            "A repeated local time has one occurrence");
        var invalid = Path.Combine(root, "invalid-schedules.json");
        await File.WriteAllTextAsync(invalid, "broken");
        var unreadable = new ProfileScheduler(invalid, Apply, clock);
        await unreadable.CheckDueAsync();
        try { await unreadable.SaveAsync(morning); throw new Exception("Unreadable schedule file was replaced"); }
        catch (IOException) { }
        Check(await File.ReadAllTextAsync(invalid) == "broken", "Malformed schedule data is preserved");
        Console.WriteLine("PASS recurring switches, conflicts, manual overrides, catch-up, retry, profile deletion, DST, and schedule recovery");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}

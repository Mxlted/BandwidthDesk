using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BandwidthDesk.App.Services;
using BandwidthDesk.App.ViewModels;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Engine.WinDivert;

namespace BandwidthDesk.RegressionTests;

internal static class RuleFeatureChecks
{
    public static async Task Run(string root)
    {
        var store = new JsonRuleStore(Path.Combine(root, "priorities.json"));
        using var process = Process.GetCurrentProcess();
        using var engine = new WinDivertThrottlingEngine();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var manager = new RuleManager(store, engine, clock);
        var byName = new BandwidthRule { MatchValue = process.ProcessName + ".exe", UploadBytesPerSecond = 2048 };
        var byPid = new BandwidthRule { MatchKind = RuleMatchKind.ProcessId, MatchValue = process.Id.ToString(), DownloadBytesPerSecond = 4096 };
        var byPath = new BandwidthRule { MatchKind = RuleMatchKind.ExecutablePath, MatchValue = Environment.ProcessPath!, UploadBytesPerSecond = 8192 };
        await manager.ReplaceAllAsync([byName, byPath, byPid]);
        Guid? Winner() => CompiledRules.Build(manager.Rules).MatchByPid(process.Id)?.RuleId;
        Check(Winner() == byName.Id, "Name wins initially");
        await manager.MoveAsync(byPath.Id, -1);
        Check(Winner() == byPath.Id, "Path wins after moving up");
        await manager.MoveAsync(byName.Id, 1);
        await manager.MoveAsync(byPath.Id, 1);
        Check(Winner() == byPid.Id, "PID wins after moving the higher rules down");
        await manager.MoveAsync(byPid.Id, -1);
        await manager.MoveAsync(byName.Id, 1);
        await manager.MoveAsync(Guid.NewGuid(), 1);
        await manager.LoadAsync();
        Check(manager.Rules.Select(r => r.Id).SequenceEqual([byPid.Id, byPath.Id, byName.Id]), "Priority and bounds survive a reload");
        await Task.WhenAll(manager.ToggleAsync(byPid.Id, false), manager.MoveAsync(byName.Id, -1));
        Check(Winner() == byName.Id && !manager.Rules[0].Enabled, "Concurrent toggle and move both persist");
        byName.UploadBytesPerSecond = 0;
        await manager.AddOrUpdateAsync(byName);
        Check(Winner() == byPath.Id, "Disabled and uncapped rules yield to the next match");
        Console.WriteLine("PASS ordered PID, path, and name matches; boundary moves; concurrent toggle; disk reload");

        var timed = byPath.Copy();
        timed.DurationMinutes = 15;
        await manager.AddOrUpdateAsync(timed);
        var deadline = clock.Now.AddMinutes(15);
        timed = manager.Rules.Single(r => r.Id == timed.Id).Copy();
        Check(timed.ExpiresAtUtc == deadline, "Saving a duration starts it");
        clock.Now = clock.Now.AddMinutes(2);
        timed.Name = "Renamed";
        await manager.AddOrUpdateAsync(timed, requireExisting: true);
        await manager.LoadAsync();
        timed = manager.Rules.Single(r => r.Id == timed.Id).Copy();
        Check(timed.ExpiresAtUtc == deadline && !timed.IsExpired(deadline.AddTicks(-1)) && timed.IsExpired(deadline),
            "Editing, loading, and the exact expiry boundary preserve the deadline");
        var row = new RuleRowViewModel(timed) { CurrentUploadBps = 12345 };
        row.RefreshLifetime(deadline);
        Check(row.IsExpired && !row.Enabled && !row.IsActivelyLimited && row.CurrentUploadBps == 0,
            "Expired card turns off and clears activity");
        Check(!timed.CopyForProfile(deadline).Enabled, "Saving an expired setup does not revive it");
        var template = timed.CopyForProfile(clock.Now);
        Check(template.DurationMinutes == 15 && template.ExpiresAtUtc is null && template.Enabled && template.Id != timed.Id,
            "Active profile template stores duration without a stale deadline");
        clock.Now = deadline.AddHours(2);
        await manager.ToggleAsync(timed.Id, true);
        Check(manager.Rules.Single(r => r.Id == timed.Id).ExpiresAtUtc == clock.Now.AddMinutes(15), "Re-enabling starts a full duration");
        await manager.ToggleAsync(timed.Id, false);
        Check(manager.Rules.Single(r => r.Id == timed.Id).ExpiresAtUtc is null, "Disabling cancels the timer");
        timed.DurationMinutes = null;
        await manager.AddOrUpdateAsync(timed);
        Check(manager.Rules.Single(r => r.Id == timed.Id).ExpiresAtUtc is null, "Changing to permanent clears the deadline");
        await manager.RemoveAsync(timed.Id);
        try { await manager.AddOrUpdateAsync(timed, requireExisting: true); throw new Exception("Stale editor resurrected a removed rule"); }
        catch (InvalidOperationException) { }

        byName.UploadBytesPerSecond = 1024;
        byPid.Enabled = true;
        byPid.DurationMinutes = 1;
        byPid.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
        var compiled = CompiledRules.Build([byPid, byName]);
        var state = compiled.MatchByPid(process.Id)!;
        Check(state.RuleId == byPid.Id && state.UploadBucket is null && state.DownloadBucket?.RatePerSecond == 4096,
            "Winning temporary rule retains independent directional caps");
        var farFuture = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
        var cutoff = state.LimitDelay(farFuture);
        Check(state.LimitDelay(farFuture + Stopwatch.Frequency) == cutoff, "Queued packets share a stable deadline to preserve FIFO order");
        var delay = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), cutoff);
        Check(delay.TotalSeconds is >= 0 and < 1.1, "A reservation cannot hold a packet beyond expiry");
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        Check(compiled.MatchByPid(process.Id)?.RuleId == byName.Id, "A cached PID falls through immediately after expiry without a UI tick");
        Check(CompiledRules.Build([byPid]).IsEmpty, "Restart skips an expired rule");
        Check(compiled.MatchByPid(0) is null && compiled.MatchByPid(4) is null, "System PIDs stay excluded");
        try { await store.SaveAsync([new BandwidthRule { MatchValue = "invalid", DurationMinutes = 0 }]); throw new Exception("Invalid duration was saved"); }
        catch (JsonException) { }
        Console.WriteLine("PASS temporary limits, preserved and renewed timers, expiry, cached fallback, and queued deadlines");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}

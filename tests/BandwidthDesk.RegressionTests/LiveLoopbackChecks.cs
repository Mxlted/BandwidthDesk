using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BandwidthDesk.App.Services;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Engine.WinDivert;

namespace BandwidthDesk.RegressionTests;

// Opt-in Windows driver integration check. All test datagrams use two IPv4 loopback sockets.
internal static class LiveLoopbackChecks
{
    public static async Task Run(string root)
    {
        using var process = Process.GetCurrentProcess();
        if (!App.App.IsElevated() || !process.ProcessName.Equals("BandwidthDesk.RegressionTests", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the regression test executable as administrator for the loopback check.");
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveBufferSize = 1 << 20;
        sender.Connect((IPEndPoint)receiver.Client.LocalEndPoint!);
        using var engine = new WinDivertThrottlingEngine();
        var manager = new RuleManager(new JsonRuleStore(Path.Combine(root, "live-rules.json")), engine);
        var slow = new BandwidthRule { MatchKind = RuleMatchKind.ProcessId, MatchValue = process.Id.ToString(), UploadBytesPerSecond = 48 * 1024 };
        var fast = new BandwidthRule { MatchKind = RuleMatchKind.ExecutablePath, MatchValue = Environment.ProcessPath!, UploadBytesPerSecond = 384 * 1024 };
        await manager.ReplaceAllAsync([slow, fast]);
        engine.Start();
        try
        {
            await Task.Delay(800); // Allow the IP Helper table to include both bound sockets.
            var slowSeconds = await BurstSeconds();
            await manager.MoveAsync(fast.Id, -1);
            var fastSeconds = await BurstSeconds();
            Console.WriteLine($"Live priority: 48 KiB/s took {slowSeconds:F2}s; 384 KiB/s took {fastSeconds:F2}s.");
            Check(slowSeconds > 1.5 && slowSeconds < 4 && fastSeconds < slowSeconds / 3, "Priority must change measured pacing");

            // Restore a one-minute rule shortly before its deadline. At 1 KiB/s this burst would otherwise take over 90s.
            slow.UploadBytesPerSecond = 1024;
            slow.DurationMinutes = 1;
            slow.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(1.5);
            await manager.ReplaceAllAsync([slow]);
            var queuedSeconds = await BurstSeconds();
            var freeSeconds = await BurstSeconds();
            Console.WriteLine($"Live expiry: queued burst took {queuedSeconds:F2}s; next burst took {freeSeconds:F2}s.");
            Check(queuedSeconds is > 0.8 and < 3.5 && freeSeconds < 0.8, "Expiry must release queued and new traffic");

            var profiles = new ProfileStore(Path.Combine(root, "live-profiles"));
            await profiles.SaveAsync(new Profile { Name = "Morning", Rules = [fast] });
            var clock = new TestClock(new DateTimeOffset(2026, 2, 2, 8, 59, 0, TimeSpan.Zero));
            var services = new AppServices();
            typeof(AppServices).GetProperty(nameof(AppServices.RuleManager))!.SetValue(services, manager);
            var settings = new UserSettings();
            var scheduler = new ProfileScheduler(Path.Combine(root, "live-schedules.json"), async key =>
                await services.ApplyProfileAsync((await profiles.LoadAsync(key))!, () => settings, s => settings = s), clock);
            await scheduler.SaveAsync(new(Guid.NewGuid(), "Morning", ScheduleDays.Monday, new(9, 0), default));
            clock.Now = clock.Now.AddMinutes(1);
            await scheduler.CheckDueAsync();
            var scheduledSeconds = await BurstSeconds();
            Console.WriteLine($"Live schedule: scheduled 384 KiB/s burst took {scheduledSeconds:F2}s.");
            Check(manager.Rules.Single().MatchKind == RuleMatchKind.ExecutablePath && scheduledSeconds is > 0.12 and < 1,
                "Scheduled profile must reach the driver");
        }
        finally { engine.Stop(); }
        Check(engine.Status == Core.Throttling.EngineStatus.Stopped, "Driver must stop cleanly");
        Console.WriteLine("PASS all live loopback checks");

        async Task<double> BurstSeconds()
        {
            const int count = 96;
            var packet = new byte[1024];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                packet[0] = (byte)i;
                await sender.SendAsync(packet, timeout.Token);
            }
            for (int i = 0; i < count; i++)
            {
                var received = await receiver.ReceiveAsync(timeout.Token);
                Check(received.Buffer.Length == packet.Length && received.Buffer[0] == i, "Loopback datagrams arrived out of order or incomplete");
            }
            return watch.Elapsed.TotalSeconds;
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

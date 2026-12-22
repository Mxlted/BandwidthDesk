using BandwidthDesk.App.Services;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using System.Text.Json;
using System.Globalization;
using System.IO;

namespace BandwidthDesk.RegressionTests;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args is ["--wait"])
        {
            // EngineChecks starts a copy like this to have another process to look up.
            Console.WriteLine("ready");
            Console.In.ReadToEnd();
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "BandwidthDesk-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            if (args is ["--live-loopback"] or ["--live-loopback", _])
            {
                using var log = args.Length == 2 ? new StreamWriter(args[1]) { AutoFlush = true } : null;
                if (log is not null) Console.SetOut(log);
                try { await LiveLoopbackChecks.Run(root); }
                catch (Exception ex) { Console.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }
            await CheckProfileImports(root);
            await CheckRulePersistence(root);
            CheckSettingsFile(root);
            await RuleFeatureChecks.Run(root);
            await ScheduleChecks.Run(root);
            CheckRateInputs();
            EngineChecks.Run();
            DashboardChecks.Run();
            Console.WriteLine("All regression checks passed.");
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckProfileImports(string root)
    {
        var store = new ProfileStore(Path.Combine(root, "profiles"));
        var source = Path.Combine(root, "source.json");
        var longName = new string('a', 120);
        await store.ExportAsync(new Profile { Name = longName }, source);
        var first = await store.ImportAsync(source);
        var second = await store.ImportAsync(source).WaitAsync(TimeSpan.FromSeconds(5));
        Check(first is not null && second is not null && first.Name != second.Name,
            "Duplicate long profile names must terminate with unique names");
        Check(store.ListProfileNames().Count == 2, "Duplicate import must preserve both files");

        var imports = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            store.ImportAsync(source))).WaitAsync(TimeSpan.FromSeconds(10));
        Check(imports.Select(p => ProfileStore.StorageKeyForName(p!.Name)).Distinct().Count() == 6,
            "Concurrent imports must reserve distinct names");
        Check(store.ListProfileNames().Count == 8, "Concurrent imports must not overwrite files");
        Check(!System.IO.Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(),
            "Imports must clean temporary files");

        foreach (var name in new[] { "CON", "work:home", new string('x', 79) + ".tail", "CON." + new string('x', 100) })
        {
            var key = ProfileStore.StorageKeyForName(name);
            Check(key.Length <= 80 && !key.EndsWith('.') && key == ProfileStore.StorageKeyForName(key),
                "Profile storage keys must be bounded and stable");
        }
        Console.WriteLine("PASS profile import collisions, concurrent imports, and filename normalization");
    }

    private static async Task CheckRulePersistence(string root)
    {
        var path = Path.Combine(root, "rules.json");
        var store = new JsonRuleStore(path);
        var id = Guid.NewGuid();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new[]
        {
            new BandwidthRule { Id = id, MatchValue = "first", DownloadBytesPerSecond = 1024 },
            new BandwidthRule { Id = id, MatchValue = "second", UploadBytesPerSecond = 2048 },
        }));
        var loaded = await store.LoadAsync();
        Check(loaded.Count == 2 && loaded.Select(r => r.Id).Distinct().Count() == 2,
            "Duplicate rule IDs must be repaired without losing rules");
        await store.SaveAsync(loaded);
        var original = await File.ReadAllTextAsync(path);

        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check((await store.LoadAsync()).Count == 0 && store.LastLoadWarningMessage is not null,
                "Locked rules must produce a warning");
        }
        await ExpectThrows<IOException>(() => store.SaveAsync(Array.Empty<BandwidthRule>()));
        Check(await File.ReadAllTextAsync(path) == original, "Failed load must block accidental overwrite");
        Check(!System.IO.Directory.EnumerateFiles(root, "rules.corrupt-*.json").Any(),
            "Access errors must not quarantine valid rules");
        await store.LoadAsync();
        await store.SaveAsync(loaded);

        using (var cts = new CancellationTokenSource())
        {
            IEnumerable<BandwidthRule> CancelDuringSave()
            {
                cts.Cancel();
                yield return loaded[0];
            }
            await ExpectThrows<OperationCanceledException>(() => store.SaveAsync(CancelDuringSave(), cts.Token));
        }
        Check(await File.ReadAllTextAsync(path) == original, "Cancelled save must preserve existing data");
        Check(!System.IO.Directory.EnumerateFiles(root, "*.tmp").Any(), "Cancelled save must clean temporary files");

        await File.WriteAllTextAsync(path, new string(' ', 8 * 1024 * 1024) + "[]");
        using (var cts = new CancellationTokenSource())
        {
            var loading = store.LoadAsync(cts.Token);
            cts.Cancel();
            await ExpectThrows<OperationCanceledException>(() => loading);
        }
        Check(File.Exists(path) && store.LastLoadWarningMessage is null,
            "Cancelled load must not quarantine valid JSON");

        await File.WriteAllTextAsync(path, "[{\"MatchValue\":\"broken\",\"DownloadBytesPerSecond\":-1}]");
        Check((await store.LoadAsync()).Count == 0 && store.LastLoadWarningMessage is not null,
            "Invalid persisted rules must be rejected");
        Check(System.IO.Directory.EnumerateFiles(root, "rules.corrupt-*.json").Count() == 1,
            "Invalid data must be preserved for recovery");
        await store.SaveAsync(loaded);
        await ExpectThrows<JsonException>(() => store.SaveAsync(new[]
        {
            new BandwidthRule { MatchValue = "chrome" },
            new BandwidthRule { MatchValue = "CHROME.exe" },
        }));
        Check((await store.LoadAsync()).Count == 2, "Rejected duplicate targets must not replace stored rules");
        Console.WriteLine("PASS rule validation, ID repair, access failures, cancellation, and corruption recovery");
    }

    private static void CheckSettingsFile(string root)
    {
        var path = Path.Combine(root, "settings.json");
        var file = new UserSettingsFile(path);
        Check(file.Load().Theme == AppTheme.Light, "A new install must start with the Light theme");
        file.Save(new UserSettings { Theme = AppTheme.Oled, CloseToTray = true });
        var original = File.ReadAllText(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var settings = file.Load();
            Check(settings.Theme == AppTheme.Oled && settings.CloseToTray, "A locked file must not reset the settings in use");
            try { file.Save(settings); throw new InvalidOperationException("Unread settings must not be overwritten"); }
            catch (IOException) { }
            Check(new UserSettingsFile(path).Load().Theme == AppTheme.Light, "Defaults apply when nothing was read yet");
        }
        Check(File.ReadAllText(path) == original && file.ConsumeLoadWarning() is not null
            && !System.IO.Directory.EnumerateFiles(root, "settings.corrupt-*.json").Any(),
            "A locked file must stay in place and produce a warning");
        file.Save(file.Load());

        File.WriteAllText(path, "{ \"Theme\": ");
        Check(file.Load().Theme == AppTheme.Light && file.ConsumeLoadWarning() is not null && file.ConsumeLoadWarning() is null,
            "Corrupt settings must fall back to a new install's defaults and warn once");
        Check(System.IO.Directory.EnumerateFiles(root, "settings.corrupt-*.json").Count() == 1 && !File.Exists(path),
            "Corrupt settings must be set aside for recovery");
        file.Save(new UserSettings { Theme = AppTheme.Dark });
        Check(file.Load().Theme == AppTheme.Dark, "Settings must save again after recovery");
        Console.WriteLine("PASS settings defaults, locked files, corruption recovery, and warnings");
    }

    private static void CheckRateInputs()
    {
        foreach (var rate in new long[] { 1024, 1025, 1536, 1048577, 123456789, long.MaxValue })
        {
            var multiplier = new long[] { 1048576, 1024, 1 }.First(m => RateInput.CanDisplayCompactly(rate, m));
            Check(RateInput.Parse(RateInput.Format(rate, multiplier), multiplier) == rate,
                "Opening and saving a rule must preserve its exact cap");
        }
        foreach (var text in new[] { "0.0001", "0.9999", "-1", "NaN", "Infinity", "1e100", "9223372036854775808" })
            Check(RateInput.Parse(text, 1024) == -1, "Invalid or sub-minimum rates must be rejected");
        Check(RateInput.Parse("0.000000000000000000000000000000000001", 1) == -1,
            "Underflow must not silently disable a limit");
        Check(RateInput.Parse("0", 1024) == 0 && RateInput.Parse("", 1) == 0,
            "Zero and empty values must remain unlimited");
        Check(RateInput.Parse(long.MaxValue.ToString(CultureInfo.InvariantCulture), 1) == long.MaxValue,
            "Maximum byte rate must not overflow");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Check(RateInput.Parse("1,5", 1024) == 1536 && RateInput.Parse("1.5", 1024) == 1536,
                "Local and invariant decimal separators must work");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        Console.WriteLine("PASS exact rate round trips, tiny caps, overflow, and decimal separators");
    }

    private static async Task ExpectThrows<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using BandwidthDesk.App.Services;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using System.Text.Json;

namespace BandwidthDesk.RegressionTests;

internal static class Program
{
    private static async Task Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "BandwidthDesk-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            await CheckProfileImports(root);
            await CheckRulePersistence(root);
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

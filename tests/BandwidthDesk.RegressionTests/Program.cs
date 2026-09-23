using BandwidthDesk.App.Services;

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

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

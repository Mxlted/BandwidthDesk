using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BandwidthDesk.Core.Models;
using Serilog;

namespace BandwidthDesk.Core.Configuration;

/// <summary>
/// Stores rules as JSON on disk. Atomic writes via temp-file + replace.
/// </summary>
public sealed class JsonRuleStore : IRuleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _saveBlocked;

    public string? LastLoadWarningMessage { get; private set; }

    public JsonRuleStore() : this(AppPaths.RulesFilePath) { }

    public JsonRuleStore(string path)
    {
        _path = path;
    }

    public async Task<IReadOnlyList<BandwidthRule>> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                Log.Information("Rules file not found, starting empty; path={Path}", _path);
                LastLoadWarningMessage = null;
                _saveBlocked = false;
                return Array.Empty<BandwidthRule>();
            }

            await using var stream = File.OpenRead(_path);
            var rules = await JsonSerializer.DeserializeAsync<List<BandwidthRule?>>(stream, JsonOptions, ct).ConfigureAwait(false);
            var normalized = NormalizeRules(rules);
            LastLoadWarningMessage = null;
            _saveBlocked = false;
            return normalized;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load rules; path={Path}", _path);
            // A sharing violation or access error does not mean the file is corrupt.
            var backupPath = ex is JsonException ? PreserveCorruptFile(_path, ex) : null;
            _saveBlocked = backupPath is null;
            LastLoadWarningMessage = backupPath is null
                ? "BandwidthDesk could not read rules.json and started with an empty rule list. Saving rules is blocked to protect the original file. Resolve the file access problem and restart BandwidthDesk."
                : $"BandwidthDesk could not read rules.json and started with an empty rule list. The unreadable file was preserved as {backupPath}.";
            return Array.Empty<BandwidthRule>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IEnumerable<BandwidthRule> rules, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            if (_saveBlocked)
                throw new IOException("Rules could not be loaded safely. Resolve the rules file problem and restart BandwidthDesk before saving changes.");

            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var list = NormalizeRules(rules);
            await using (var fs = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(fs, list, JsonOptions, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, _path, overwrite: true);
            Log.Debug("Saved {Count} rules to {Path}", list.Count, _path);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save rules; path={Path}", _path);
            throw;
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { Log.Warning(ex, "Failed to clean up temporary rules file"); }
            }
            _gate.Release();
        }
    }

    private static List<BandwidthRule> NormalizeRules(IEnumerable<BandwidthRule?>? rules)
    {
        var normalized = new List<BandwidthRule>();
        var ids = new HashSet<Guid>();
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rules is null) return normalized;

        foreach (var rule in rules)
        {
            if (rule is null) continue;
            if (!Enum.IsDefined(rule.MatchKind)
                || string.IsNullOrWhiteSpace(rule.MatchValue)
                || rule.DownloadBytesPerSecond < 0 || rule.UploadBytesPerSecond < 0
                || rule.DurationMinutes is <= 0
                || (rule.ExpiresAtUtc.HasValue != (rule.Enabled && rule.DurationMinutes.HasValue))
                || (rule.MatchKind == RuleMatchKind.ProcessId
                    && (!int.TryParse(rule.MatchValue, out var pid) || pid <= 0)))
                throw new JsonException("The rules file contains an invalid target or limit.");

            var matchKey = $"{rule.MatchKind}:{RuleMatchNormalizer.NormalizeForComparison(rule.MatchKind, rule.MatchValue)}";
            if (!matches.Add(matchKey))
                throw new JsonException("The rules file contains duplicate match targets.");

            if (rule.Id == Guid.Empty || !ids.Add(rule.Id))
            {
                do { rule.Id = Guid.NewGuid(); } while (!ids.Add(rule.Id));
            }
            rule.Name ??= string.Empty;
            rule.MatchValue = rule.MatchValue.Trim();
            normalized.Add(rule);
        }

        return normalized;
    }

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
            Log.Warning(cause, "Preserved unreadable rules file at {BackupPath}", backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to preserve unreadable rules file; path={Path}", path);
            return null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BandwidthDesk.Core.Configuration;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Throttling;
using Serilog;

namespace BandwidthDesk.App.Services;

/// <summary>
/// Owns the in-memory rule set, persists changes to disk, and pushes updates into the engine.
/// </summary>
public sealed class RuleManager
{
    private readonly IRuleStore _store;
    private readonly IThrottlingEngine _engine;
    private readonly SemaphoreSlim _changeGate = new(1, 1);
    private readonly TimeProvider _clock;
    public ObservableCollection<BandwidthRule> Rules { get; } = new();
    public string? LastLoadWarningMessage { get; private set; }
    public event EventHandler? RulesChanged;

    public RuleManager(IRuleStore store, IThrottlingEngine engine, TimeProvider? clock = null)
    {
        _store = store;
        _engine = engine;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task LoadAsync()
    {
        await _changeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var loaded = await _store.LoadAsync().ConfigureAwait(true);
            LastLoadWarningMessage = _store is JsonRuleStore jsonStore
                ? jsonStore.LastLoadWarningMessage
                : null;
            ReplaceInMemory(loaded);
            Log.Information("Loaded {Count} rules", Rules.Count);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public async Task AddOrUpdateAsync(BandwidthRule rule, bool requireExisting = false)
    {
        await _changeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var now = _clock.GetUtcNow();
            var snapshot = Rules.Select(r => r.Copy()).ToList();
            var idx = snapshot.FindIndex(r => r.Id == rule.Id);
            if (requireExisting && idx < 0)
                throw new InvalidOperationException("The active rule set changed while this rule was open. Select a rule from the current list.");
            var updated = rule.Copy();
            updated.UpdatedUtc = now.UtcDateTime;
            var previous = idx >= 0 ? snapshot[idx] : null;
            // An expired rule explicitly re-enabled in the editor has its old deadline cleared.
            if (previous is { Enabled: true } && updated.Enabled && updated.DurationMinutes == previous.DurationMinutes
                && (!previous.IsExpired(now) || updated.ExpiresAtUtc.HasValue))
                updated.ExpiresAtUtc = previous.ExpiresAtUtc;
            else
                updated.StartDuration(now);
            if (idx < 0)
                snapshot.Add(updated);
            else
                snapshot[idx] = updated;

            await PersistAsync(snapshot).ConfigureAwait(true);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public async Task RemoveAsync(Guid id)
    {
        await _changeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var snapshot = Rules.Where(r => r.Id != id).Select(r => r.Copy()).ToList();
            if (snapshot.Count == Rules.Count) return;
            await PersistAsync(snapshot).ConfigureAwait(true);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public async Task MoveAsync(Guid id, int offset)
    {
        if (offset is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(offset));
        await _changeGate.WaitAsync();
        try
        {
            var snapshot = Rules.Select(r => r.Copy()).ToList();
            var from = snapshot.FindIndex(r => r.Id == id);
            var to = from + offset;
            if (from < 0 || to < 0 || to >= snapshot.Count) return;
            (snapshot[from], snapshot[to]) = (snapshot[to], snapshot[from]);
            await PersistAsync(snapshot);
        }
        finally { _changeGate.Release(); }
    }

    public async Task ReplaceAllAsync(IEnumerable<BandwidthRule> rules, Action? persistPreferences = null)
    {
        await _changeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var snapshot = rules.Select(r => r.Copy()).ToList();
            await _store.SaveAsync(snapshot).ConfigureAwait(true);
            try { persistPreferences?.Invoke(); }
            catch (Exception preferenceError)
            {
                // Keep both files on the old profile when preferences cannot be replaced.
                try { await _store.SaveAsync(Rules.ToList()).ConfigureAwait(true); }
                catch (Exception restoreError)
                {
                    ReplaceInMemory(snapshot);
                    throw new AggregateException("The new rules were saved. Preferences could not be saved and the previous rules could not be restored.",
                        preferenceError, restoreError);
                }
                throw;
            }
            ReplaceInMemory(snapshot);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public async Task ToggleAsync(Guid id, bool enabled)
    {
        await _changeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var snapshot = Rules.Select(r => r.Copy()).ToList();
            var existing = snapshot.FirstOrDefault(r => r.Id == id);
            if (existing is null) return;
            existing.Enabled = enabled;
            var now = _clock.GetUtcNow();
            existing.StartDuration(now);
            existing.UpdatedUtc = now.UtcDateTime;
            await PersistAsync(snapshot).ConfigureAwait(true);
        }
        finally
        {
            _changeGate.Release();
        }
    }

    private async Task PersistAsync(IReadOnlyList<BandwidthRule> rules)
    {
        await _store.SaveAsync(rules).ConfigureAwait(true);
        ReplaceInMemory(rules);
    }

    private void ReplaceInMemory(IEnumerable<BandwidthRule> rules)
    {
        Rules.Clear();
        foreach (var r in rules) Rules.Add(r.Copy());
        PushToEngine();
        try { RulesChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Warning(ex, "RulesChanged handler threw"); }
    }

    private void PushToEngine()
    {
        try { _engine.UpdateRules(Rules.ToList()); }
        catch (Exception ex) { Log.Warning(ex, "Engine.UpdateRules threw"); }
    }

}

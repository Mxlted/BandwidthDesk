using System;
using BandwidthDesk.App.Converters;
using BandwidthDesk.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BandwidthDesk.App.ViewModels;

public sealed partial class RuleRowViewModel : ObservableObject
{
    public BandwidthRule Rule { get; private set; }

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _isExpired;
    [ObservableProperty] private int _priority;
    [ObservableProperty] private long _currentDownloadBps;
    [ObservableProperty] private long _currentUploadBps;

    public RuleRowViewModel(BandwidthRule rule)
    {
        Rule = rule;
        RefreshLifetime(DateTimeOffset.UtcNow);
    }

    public Guid Id => Rule.Id;
    public string Name => string.IsNullOrWhiteSpace(Rule.Name) ? Rule.MatchValue : Rule.Name;
    public string MatchSummary => Rule.MatchKind switch
    {
        RuleMatchKind.ExecutableName => $"App name · {Rule.MatchValue}",
        RuleMatchKind.ProcessId => $"Process ID · {Rule.MatchValue}",
        RuleMatchKind.ExecutablePath => $"File · {Rule.MatchValue}",
        _ => Rule.MatchValue,
    };
    public long DownloadBytesPerSecond => Rule.DownloadBytesPerSecond;
    public long UploadBytesPerSecond => Rule.UploadBytesPerSecond;
    public bool HasDownloadLimit => Rule.DownloadBytesPerSecond > 0;
    public bool HasUploadLimit => Rule.UploadBytesPerSecond > 0;
    public bool IsActivelyLimited => Enabled && (HasDownloadLimit || HasUploadLimit);
    public bool IsTemporary => Rule.DurationMinutes.HasValue;
    public string LifetimeText => Rule.ExpiresAtUtc is { } end
        ? $"{(IsExpired ? "Ended" : "Ends")} {end.ToLocalTime():g}"
        : $"{Rule.DurationMinutes} min when enabled";

    /// <summary>What a screen reader announces for this card.</summary>
    public override string ToString() =>
        $"{Name}, priority {Priority}, {MatchSummary}, download {DescribeLimit(DownloadBytesPerSecond)}, "
        + $"upload {DescribeLimit(UploadBytesPerSecond)}, {(IsExpired ? "expired" : Enabled ? "on" : "off")}";

    private static string DescribeLimit(long bytesPerSecond) =>
        bytesPerSecond > 0 ? ByteRateConverter.Format(bytesPerSecond) : "unlimited";

    public bool RefreshLifetime(DateTimeOffset now)
    {
        var expired = Rule.IsExpired(now);
        var changed = expired != IsExpired;
        IsExpired = expired;
        Enabled = Rule.Enabled && !expired;
        if (changed)
        {
            CurrentDownloadBps = CurrentUploadBps = 0;
            OnPropertyChanged(nameof(LifetimeText));
        }
        return changed;
    }

    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(IsActivelyLimited));

    public void UpdateRule(BandwidthRule rule)
    {
        Rule = rule;
        RefreshLifetime(DateTimeOffset.UtcNow);
        if (!IsActivelyLimited)
        {
            CurrentDownloadBps = 0;
            CurrentUploadBps = 0;
        }

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(MatchSummary));
        OnPropertyChanged(nameof(DownloadBytesPerSecond));
        OnPropertyChanged(nameof(UploadBytesPerSecond));
        OnPropertyChanged(nameof(HasDownloadLimit));
        OnPropertyChanged(nameof(HasUploadLimit));
        OnPropertyChanged(nameof(IsActivelyLimited));
        OnPropertyChanged(nameof(IsTemporary));
        OnPropertyChanged(nameof(LifetimeText));
    }
}

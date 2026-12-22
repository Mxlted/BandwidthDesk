using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using BandwidthDesk.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BandwidthDesk.App.ViewModels;

/// <summary>
/// Groups all running instances of one executable. Top-level row in the process tree.
/// Aggregates memory, download, and upload from its child PIDs.
/// </summary>
public sealed partial class ProcessGroupViewModel : ObservableObject
{
    public string Name { get; }

    /// <summary>Best-effort path/description sample from the first child.</summary>
    [ObservableProperty] private string _description = "—";
    [ObservableProperty] private string _executablePath = "—";

    /// <summary>Small icon extracted from <see cref="ExecutablePath"/>, or null if unavailable.</summary>
    public ImageSource? Icon => ExecutablePath == "—" ? null : IconService.GetIconForPath(ExecutablePath);

    partial void OnExecutablePathChanged(string value) => OnPropertyChanged(nameof(Icon));

    public ObservableCollection<ProcessRowViewModel> Children { get; } = new();

    [ObservableProperty] private long _totalWorkingSetBytes;
    [ObservableProperty] private long _currentDownloadBps;
    [ObservableProperty] private long _currentUploadBps;
    [ObservableProperty] private bool _isExpanded;

    public bool IsMicrosoft { get; set; }

    public ProcessGroupViewModel(string name)
    {
        Name = name;
    }

    public int InstanceCount => Children.Count;

    /// <summary>What a screen reader announces for this row.</summary>
    public override string ToString() => $"{Name}, {InstanceCount} {(InstanceCount == 1 ? "process" : "processes")}";

    // A name can group executables from different installations.
    public string? CommonExecutablePath =>
        ExecutablePath != "—" && Children.Count > 0
        && Children.All(c => string.Equals(c.Info.ExecutablePath, ExecutablePath, StringComparison.OrdinalIgnoreCase))
            ? ExecutablePath : null;

    public void RecalcMemory()
    {
        TotalWorkingSetBytes = Children.Sum(c => c.WorkingSetBytes);
        OnPropertyChanged(nameof(InstanceCount));
    }

    public void RecalcThroughput()
    {
        long d = 0, u = 0;
        foreach (var c in Children)
        {
            d += c.CurrentDownloadBps;
            u += c.CurrentUploadBps;
        }
        CurrentDownloadBps = d;
        CurrentUploadBps = u;
    }
}

using System.Diagnostics;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Point = System.Windows.Point;

namespace BandwidthDesk.App.ViewModels;

/// <summary>Two traces on a shared scale, right-aligned to the latest one-second engine sample.</summary>
public sealed class TrafficHistory : ObservableObject
{
    public const double PlotWidth = 160;
    public const double PlotHeight = 32;
    private const int Seconds = 60;
    private readonly Queue<(long Time, long Down, long Up)> _samples = new();
    private long _peakBytesPerSecond;

    public PointCollection Download { get; private set; } = new();
    public PointCollection Upload { get; private set; } = new();
    public long PeakBytesPerSecond
    {
        get => _peakBytesPerSecond;
        private set => SetProperty(ref _peakBytesPerSecond, value);
    }

    internal void Append(long time, long down, long up)
    {
        _samples.Enqueue((time, down, up));
        while (_samples.Count > Seconds + 1 || Stopwatch.GetElapsedTime(_samples.Peek().Time, time).TotalSeconds > Seconds)
            _samples.Dequeue();

        PeakBytesPerSecond = _samples.Max(s => Math.Max(s.Down, s.Up));
        double scale = Math.Max(1, PeakBytesPerSecond);
        var download = new PointCollection(_samples.Count);
        var upload = new PointCollection(_samples.Count);
        foreach (var sample in _samples)
        {
            double age = Stopwatch.GetElapsedTime(sample.Time, time).TotalSeconds;
            double x = PlotWidth * (1 - age / Seconds);
            download.Add(new Point(x, PlotHeight * (1 - sample.Down / scale)));
            upload.Add(new Point(x, PlotHeight * (1 - sample.Up / scale)));
        }
        SetTraces(download, upload);
    }

    internal void Clear()
    {
        _samples.Clear();
        PeakBytesPerSecond = 0;
        SetTraces(new(), new());
    }

    private void SetTraces(PointCollection download, PointCollection upload)
    {
        download.Freeze();
        upload.Freeze();
        Download = download;
        Upload = upload;
        OnPropertyChanged(nameof(Download));
        OnPropertyChanged(nameof(Upload));
    }
}

using System.Globalization;

namespace BandwidthDesk.App.Services;

/// <summary>Lossless display and bounded conversion of rule-editor rate inputs.</summary>
public static class RateInput
{
    public static bool CanDisplayCompactly(long bytesPerSecond, long multiplier) =>
        bytesPerSecond >= multiplier && (bytesPerSecond % multiplier) * 1000 % multiplier == 0;

    public static string Format(long bytesPerSecond, long multiplier) =>
        ((decimal)bytesPerSecond / multiplier).ToString("0.###", CultureInfo.InvariantCulture);

    public static long Parse(string text, long multiplier)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        const NumberStyles styles = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite
            | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out var value)
            && !decimal.TryParse(text, styles, CultureInfo.CurrentCulture, out value))
            return -1;
        if (value < 0) return -1;
        // Decimal parsing can round extremely small nonzero inputs to zero.
        if (value == 0) return text.Any(c => c is >= '1' and <= '9') ? -1 : 0;
        if (multiplier <= 0 || value > (decimal)long.MaxValue / multiplier) return -1;

        var bytes = value * multiplier;
        if (bytes < 1024) return -1; // Never turn a tiny positive cap into unlimited.
        return checked((long)decimal.Round(bytes));
    }
}

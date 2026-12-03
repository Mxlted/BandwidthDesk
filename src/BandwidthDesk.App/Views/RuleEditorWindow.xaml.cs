using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BandwidthDesk.App.Services;
using BandwidthDesk.Core.Models;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace BandwidthDesk.App.Views;

public partial class RuleEditorWindow : Window
{
    private readonly BandwidthRule _draft;
    private readonly IReadOnlyList<BandwidthRule> _existingRules;
    private readonly RateUnit _defaultUnit;
    private readonly Dictionary<RuleMatchKind, string> _targets;
    private RuleMatchKind? _shownKind;
    private readonly bool _expiredAtOpen;
    public BandwidthRule? Result { get; private set; }

    // Order is significant: indexes into Units[] are persisted in unit ComboBoxes,
    // and the index used as default in ApplyValueAndUnit() depends on RateUnit.
    private static readonly (string Label, long Multiplier, RateUnit Unit)[] Units =
    {
        ("KB/s", 1024L, RateUnit.KBps),
        ("MB/s", 1024L * 1024, RateUnit.MBps),
        ("B/s",  1L, RateUnit.Bps),
    };

    public RuleEditorWindow(BandwidthRule draft)
        : this(draft, Array.Empty<BandwidthRule>(), RateUnit.KBps)
    {
    }

    public RuleEditorWindow(BandwidthRule draft, IReadOnlyList<BandwidthRule> existingRules, RateUnit defaultUnit,
        IReadOnlyDictionary<RuleMatchKind, string>? targets = null)
    {
        _targets = targets is null ? new() : new(targets);
        _targets[draft.MatchKind] = draft.MatchValue;
        InitializeComponent();
        _draft = draft;
        _existingRules = existingRules;
        _defaultUnit = defaultUnit;
        HeaderText.Text = existingRules.Any(r => r.Id == draft.Id)
            ? "Edit bandwidth rule"
            : "New bandwidth rule";
        Title = HeaderText.Text;

        NameBox.Text = draft.Name;
        _expiredAtOpen = draft.IsExpired(DateTimeOffset.UtcNow);
        EnabledBox.IsChecked = draft.Enabled && !_expiredAtOpen;
        TimedBox.IsChecked = draft.DurationMinutes.HasValue;
        if (draft.DurationMinutes is { } minutes) DurationBox.Text = minutes.ToString(CultureInfo.CurrentCulture);
        if (draft.ExpiresAtUtc is { } end)
            DeadlineHint.Text = _expiredAtOpen ? "This limit ended. Enable it to start a new timer."
                : $"Current timer ends {end.ToLocalTime():g}. Changing the duration starts a new timer.";
        else DeadlineHint.Visibility = Visibility.Collapsed;

        foreach (ComboBoxItem item in MatchKindBox.Items)
        {
            if ((string)item.Tag == draft.MatchKind.ToString())
            {
                MatchKindBox.SelectedItem = item;
                break;
            }
        }
        if (MatchKindBox.SelectedItem is null) MatchKindBox.SelectedIndex = 0;

        foreach (var (label, _, _) in Units)
        {
            DownloadUnitBox.Items.Add(label);
            UploadUnitBox.Items.Add(label);
        }
        ApplyValueAndUnit(DownloadValueBox, DownloadUnitBox, draft.DownloadBytesPerSecond);
        ApplyValueAndUnit(UploadValueBox, UploadUnitBox, draft.UploadBytesPerSecond);

        WindowChrome.ApplyTheme(this, ThemeManager.Current);
        void ThemeChanged(object? sender, AppTheme theme) => WindowChrome.ApplyTheme(this, theme);
        ThemeManager.Changed += ThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= ThemeChanged;
        ContentRendered += (_, _) =>
        {
            var firstField = string.IsNullOrWhiteSpace(MatchValueBox.Text) ? MatchValueBox : DownloadValueBox;
            firstField.Focus();
            firstField.SelectAll();
        };
    }

    private void ApplyValueAndUnit(WpfTextBox valueBox, WpfComboBox unitBox, long bps)
    {
        if (bps <= 0)
        {
            valueBox.Text = "0";
            unitBox.SelectedIndex = IndexOfUnit(_defaultUnit);
            return;
        }
        // Use a compact unit only when it preserves the exact stored byte rate.
        for (int i = 1; i >= 0; i--)
        {
            long mult = Units[i].Multiplier;
            if (RateInput.CanDisplayCompactly(bps, mult))
            {
                valueBox.Text = RateInput.Format(bps, mult);
                unitBox.SelectedIndex = i;
                return;
            }
        }
        valueBox.Text = bps.ToString(CultureInfo.InvariantCulture);
        unitBox.SelectedIndex = 2;
    }

    private static int IndexOfUnit(RateUnit unit)
    {
        for (int i = 0; i < Units.Length; i++)
            if (Units[i].Unit == unit) return i;
        return 0;
    }

    private void MatchKindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MatchValueBox is null || MatchKindBox.SelectedItem is not ComboBoxItem item) return;
        var kind = Enum.Parse<RuleMatchKind>((string)item.Tag);
        if (_shownKind is { } previous) _targets[previous] = MatchValueBox.Text;
        _shownKind = kind;
        MatchValueBox.Text = _targets.GetValueOrDefault(kind, "");
        (MatchValueLabel.Text, TargetHint.Text) = kind switch
        {
            RuleMatchKind.ProcessId => ("PROCESS ID", "Applies to this process ID. Windows can reuse it after the process exits."),
            RuleMatchKind.ExecutablePath => ("EXECUTABLE PATH", "Choose a program file or enter its full path."),
            _ => ("EXECUTABLE NAME", "Matches every instance of this name, for example chrome.exe."),
        };
        BrowseButton.Visibility = kind == RuleMatchKind.ExecutablePath ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearValidation(object sender, RoutedEventArgs e)
    {
        if (ErrorText is not null) ErrorText.Text = "";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a program",
            Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true) MatchValueBox.Text = dialog.FileName;
    }

    private void ShowFieldError(string message, WpfTextBox field)
    {
        ErrorText.Text = message;
        field.Focus();
        field.SelectAll();
        field.BringIntoView();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        try
        {
            var kind = Enum.Parse<RuleMatchKind>((string)((ComboBoxItem)MatchKindBox.SelectedItem!).Tag);
            var value = MatchValueBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                ShowFieldError("Enter a target for this rule.", MatchValueBox);
                return;
            }
            if (kind == RuleMatchKind.ProcessId
                && (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0))
            {
                ShowFieldError("Enter a positive process ID.", MatchValueBox);
                return;
            }

            // Disallow duplicate rules (same MatchKind + MatchValue). A rule editing itself is fine.
            var dup = _existingRules.FirstOrDefault(r =>
                r.Id != _draft.Id &&
                r.MatchKind == kind &&
                RuleMatchNormalizer.MatchValuesEqual(kind, r.MatchValue, value));
            if (dup is not null)
            {
                ShowFieldError($"“{dup.Name}” already uses this {DescribeKind(kind)}.", MatchValueBox);
                return;
            }

            long down = ParseRate(DownloadValueBox.Text, DownloadUnitBox.SelectedIndex);
            long up = ParseRate(UploadValueBox.Text, UploadUnitBox.SelectedIndex);
            if (down < 0 || up < 0)
            {
                ShowFieldError("Enter 0 or a supported rate of at least 1 KB/s.", down < 0 ? DownloadValueBox : UploadValueBox);
                return;
            }
            int? duration = null;
            if (TimedBox.IsChecked == true)
            {
                if (!int.TryParse(DurationBox.Text, out int minutes) || minutes <= 0)
                {
                    ShowFieldError("Enter a whole number of minutes greater than zero.", DurationBox);
                    return;
                }
                duration = minutes;
            }
            _draft.DurationMinutes = duration;
            if (_expiredAtOpen) _draft.ExpiresAtUtc = null;
            _draft.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? value : NameBox.Text.Trim();
            _draft.MatchKind = kind;
            _draft.MatchValue = NormalizeForStorage(kind, value);
            _draft.DownloadBytesPerSecond = down;
            _draft.UploadBytesPerSecond = up;
            _draft.Enabled = EnabledBox.IsChecked == true;
            _draft.UpdatedUtc = DateTime.UtcNow;

            Result = _draft;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private static string NormalizeForStorage(RuleMatchKind kind, string value)
    {
        return kind == RuleMatchKind.ProcessId
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            ? pid.ToString(CultureInfo.InvariantCulture)
            : value;
    }

    private static string DescribeKind(RuleMatchKind kind) => kind switch
    {
        RuleMatchKind.ExecutableName => "executable name",
        RuleMatchKind.ProcessId => "process id",
        RuleMatchKind.ExecutablePath => "executable path",
        _ => "value",
    };

    private static long ParseRate(string text, int unitIndex)
    {
        if (unitIndex < 0 || unitIndex >= Units.Length) unitIndex = 0;
        return RateInput.Parse(text, Units[unitIndex].Multiplier);
    }

    // Numeric-only input: digits + a single decimal separator.
    private void NumericOnly_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not WpfTextBox tb) { e.Handled = true; return; }
        e.Handled = !IsValidNumericInsertion(tb, e.Text);
    }

    private void NumericOnly_OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not WpfTextBox tb) { e.CancelCommand(); return; }
        if (!e.SourceDataObject.GetDataPresent(System.Windows.DataFormats.UnicodeText, true))
        {
            e.CancelCommand();
            return;
        }
        var text = (string)e.SourceDataObject.GetData(System.Windows.DataFormats.UnicodeText, true);
        if (!IsValidNumericInsertion(tb, text))
            e.CancelCommand();
    }

    private static bool IsValidNumericInsertion(WpfTextBox tb, string insertion)
    {
        if (string.IsNullOrEmpty(insertion)) return false;
        var current = tb.Text ?? string.Empty;
        int selStart = tb.SelectionStart;
        int selLen = tb.SelectionLength;
        var candidate = current.Remove(selStart, selLen).Insert(selStart, insertion);

        // Allow empty result through (caller will treat as 0), but everything inserted must be numeric.
        var sep = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        int dots = 0;
        foreach (var ch in candidate)
        {
            if (ch >= '0' && ch <= '9') continue;
            if (ch == '.' || ch == ',' || (sep.Length == 1 && ch == sep[0])) { dots++; continue; }
            return false;
        }
        return dots <= 1;
    }
}

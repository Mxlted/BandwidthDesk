using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using BandwidthDesk.App.Services;
using CheckBox = System.Windows.Controls.CheckBox;

namespace BandwidthDesk.App.Views;

public partial class ScheduleEditorWindow : Window
{
    private readonly ProfileScheduler _scheduler;
    public Guid ScheduleId { get; }

    public ScheduleEditorWindow(IEnumerable<string> profiles, string? selectedProfile, ProfileSchedule? entry, ProfileScheduler scheduler)
    {
        InitializeComponent();
        _scheduler = scheduler;
        ScheduleId = entry?.Id ?? Guid.NewGuid();
        Title = Heading.Text = entry is null ? "New profile schedule" : "Edit profile schedule";
        ProfileBox.ItemsSource = profiles;
        ProfileBox.SelectedItem = entry?.ProfileKey ?? selectedProfile;
        if (ProfileBox.SelectedIndex < 0) ProfileBox.SelectedIndex = 0;
        TimeBox.Text = (entry?.Time ?? new TimeOnly(9, 0)).ToString("HH:mm", CultureInfo.InvariantCulture);
        var days = entry?.Days ?? ScheduleDays.EveryDay;
        for (int i = 1; i <= 7; i++)
        {
            var day = (DayOfWeek)(i % 7);
            var flag = (ScheduleDays)(1 << (int)day);
            var choice = new CheckBox
            {
                Content = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day),
                Tag = flag, IsChecked = days.HasFlag(flag), Margin = new Thickness(0, 4, 12, 4),
            };
            choice.SetResourceReference(CheckBox.BackgroundProperty, "Brush.Settings");
            AutomationProperties.SetName(choice, CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day));
            DayChoices.Children.Add(choice);
        }
        WindowChrome.ApplyTheme(this, ThemeManager.Current);
        ThemeManager.Changed += ThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= ThemeChanged;
    }

    private void ThemeChanged(object? sender, AppTheme theme) => WindowChrome.ApplyTheme(this, theme);

    private void ClearValidation(object sender, RoutedEventArgs e)
    {
        if (ErrorText is not null) ErrorText.Text = "";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not string key) { ErrorText.Text = "Choose a saved profile."; return; }
        if (!TimeOnly.TryParseExact(TimeBox.Text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            ErrorText.Text = "Enter a time from 00:00 to 23:59.";
            TimeBox.Focus();
            TimeBox.SelectAll();
            return;
        }
        ScheduleDays days = 0;
        foreach (CheckBox day in DayChoices.Children)
            if (day.IsChecked == true) days |= (ScheduleDays)day.Tag;
        if (days == 0) { ErrorText.Text = "Select at least one day."; return; }
        SaveButton.IsEnabled = false;
        try
        {
            await _scheduler.SaveAsync(new ProfileSchedule(ScheduleId, key, days, time, default));
            if (IsVisible) DialogResult = true;
        }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
        finally { SaveButton.IsEnabled = true; }
    }
}

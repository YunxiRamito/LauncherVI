using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SavePickerRow : UserControl
{
    public SavePickerRow() => InitializeComponent();

    internal void Populate(LauncherSavePickerPanel.Entry entry, Button owner, Brush accent, Brush muted)
    {
        void UpdateHint() => ToolTipService.SetToolTip(owner, Headline.IsTextTrimmed || NumberLabel.IsTextTrimmed ? entry.Label : null);
        Headline.IsTextTrimmedChanged += (_, _) => UpdateHint();
        NumberLabel.IsTextTrimmedChanged += (_, _) => UpdateHint();
        Headline.Text = entry.Heading;
        NumberLabel.Text = entry.Subtitle;
        NumberLabel.Visibility = entry.Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (entry.IsAuto)
        {
            AutoGlyph.Visibility = Visibility.Visible;
            AutoGlyph.Foreground = accent;
            HeadlineColumn.Width = GridLength.Auto;
            SubtitleColumn.Width = new GridLength(1, GridUnitType.Star);
        }
        Timestamp.Text = entry.Time;
        Timestamp.Foreground = NumberLabel.Foreground = muted;
        Indicator.Background = CheckIcon.Foreground = accent;
        Indicator.Visibility = Check.Visibility = entry.SelectedStatus is null ? Visibility.Collapsed : Visibility.Visible;
        if (entry.Percent is double percent)
        {
            Progress.Children.Add(new ProgressRing
            {
                IsIndeterminate = false, Minimum = 0, Maximum = 100, Value = percent, IsActive = true,
                Width = 14, Height = 14, MinWidth = 0, MinHeight = 0, Foreground = accent,
                Background = muted is SolidColorBrush track ? new SolidColorBrush(LauncherPalette.WithAlpha(track.Color, 80)) : muted
            });
            Progress.Children.Add(new TextBlock { Text = entry.ProgressLabel, FontSize = 12, Foreground = muted });
        }
        else Progress.Visibility = Visibility.Collapsed;
    }
}

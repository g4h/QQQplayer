using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QQPlayer.App.Controls;

public sealed partial class InteractiveSubtitleControl : UserControl
{
    private static readonly Regex TokenRegex = new(@"([a-zA-Z]+(?:'[a-zA-Z]+)?)", RegexOptions.Compiled);
    private static readonly Regex AssTagRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);

    public event Action<string, FrameworkElement>? WordHoverStarted;
    public event Action? WordHoverEnded;
    public event Action<Size>? DesiredSizeChanged;

    public static readonly DependencyProperty SubtitleTextProperty =
        DependencyProperty.Register(nameof(SubtitleText), typeof(string), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(string.Empty, (d, e) => ((InteractiveSubtitleControl)d).OnSubtitleTextChanged((string?)e.NewValue)));

    public static readonly DependencyProperty SubtitleFontSizeProperty =
        DependencyProperty.Register(nameof(SubtitleFontSize), typeof(int), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(44, (d, e) => ((InteractiveSubtitleControl)d).OnSubtitleFontSizeChanged((int)e.NewValue)));

    public static readonly DependencyProperty IsLookupEnabledProperty =
        DependencyProperty.Register(nameof(IsLookupEnabled), typeof(bool), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(true));

    public static readonly DependencyProperty AutoPauseOnHoverProperty =
        DependencyProperty.Register(nameof(AutoPauseOnHover), typeof(bool), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(true));

    public string SubtitleText
    {
        get => (string)GetValue(SubtitleTextProperty);
        set => SetValue(SubtitleTextProperty, value);
    }

    public int SubtitleFontSize
    {
        get => (int)GetValue(SubtitleFontSizeProperty);
        set => SetValue(SubtitleFontSizeProperty, value);
    }

    public bool IsLookupEnabled
    {
        get => (bool)GetValue(IsLookupEnabledProperty);
        set => SetValue(IsLookupEnabledProperty, value);
    }

    public bool AutoPauseOnHover
    {
        get => (bool)GetValue(AutoPauseOnHoverProperty);
        set => SetValue(AutoPauseOnHoverProperty, value);
    }

    public InteractiveSubtitleControl()
    {
        InitializeComponent();
    }

    private void OnSubtitleTextChanged(string? newText)
    {
        RebuildSubtitleUi(newText);
    }

    private void OnSubtitleFontSizeChanged(int newSize)
    {
        RebuildSubtitleUi(SubtitleText);
    }

    public Size MeasureContentSize(double maxAvailableWidth = 1000)
    {
        if (string.IsNullOrWhiteSpace(SubtitleText)) return new Size(0, 0);

        LinesStackPanel.Measure(new Size(maxAvailableWidth, 800));
        var contentW = LinesStackPanel.DesiredSize.Width;
        var contentH = LinesStackPanel.DesiredSize.Height;

        // Add container padding (14*2=28) and borders (2) + margin safety
        var width = Math.Max(120, Math.Min(maxAvailableWidth, Math.Ceiling(contentW + 36)));
        var height = Math.Max(36, Math.Ceiling(contentH + 16));
        return new Size(width, height);
    }

    private void RebuildSubtitleUi(string? text)
    {
        LinesStackPanel.Children.Clear();

        if (string.IsNullOrWhiteSpace(text))
        {
            SubtitleContainer.Visibility = Visibility.Collapsed;
            DesiredSizeChanged?.Invoke(new Size(0, 0));
            return;
        }

        SubtitleContainer.Visibility = Visibility.Visible;

        // Clean ASS tags and normalize newlines
        var cleaned = AssTagRegex.Replace(text, "");
        cleaned = cleaned.Replace("\\N", "\n").Replace("\\n", "\n");

        var lines = cleaned.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var fontSize = SubtitleFontSize > 0 ? SubtitleFontSize : 44;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var linePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 0
            };

            var parts = TokenRegex.Split(line);
            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;

                var firstChar = part[0];
                var isAsciiLetter = (firstChar >= 'a' && firstChar <= 'z') || (firstChar >= 'A' && firstChar <= 'Z');

                if (isAsciiLetter && IsLookupEnabled)
                {
                    // Interactive English Word Button
                    var wordBtn = new Button
                    {
                        Content = part,
                        FontSize = fontSize,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Colors.White),
                        Background = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(2, 1, 2, 1),
                        Margin = new Thickness(1, 0, 1, 0),
                        CornerRadius = new CornerRadius(4),
                        VerticalAlignment = VerticalAlignment.Center
                    };

                    var word = part;
                    wordBtn.PointerEntered += (s, e) =>
                    {
                        if (IsLookupEnabled)
                            WordHoverStarted?.Invoke(word, wordBtn);
                    };
                    wordBtn.PointerExited += (s, e) =>
                    {
                        if (IsLookupEnabled)
                            WordHoverEnded?.Invoke();
                    };
                    linePanel.Children.Add(wordBtn);
                }
                else
                {
                    // Plain text / punctuation / non-interactive CJK characters / spaces
                    var textBlock = new TextBlock
                    {
                        Text = part,
                        FontSize = fontSize,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Colors.White),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    linePanel.Children.Add(textBlock);
                }
            }

            LinesStackPanel.Children.Add(linePanel);
        }

        var size = MeasureContentSize();
        DesiredSizeChanged?.Invoke(size);
    }
}

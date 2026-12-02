using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.Text;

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

    public static readonly DependencyProperty TranslationTextProperty =
        DependencyProperty.Register(nameof(TranslationText), typeof(string), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(string.Empty, (d, e) => ((InteractiveSubtitleControl)d).RebuildSubtitleUi(((InteractiveSubtitleControl)d).SubtitleText)));

    public static readonly DependencyProperty IsTranslationPendingProperty =
        DependencyProperty.Register(nameof(IsTranslationPending), typeof(bool), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(false, (d, e) => ((InteractiveSubtitleControl)d).RebuildSubtitleUi(((InteractiveSubtitleControl)d).SubtitleText)));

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

    public string TranslationText
    {
        get => (string)GetValue(TranslationTextProperty);
        set => SetValue(TranslationTextProperty, value);
    }

    public bool IsTranslationPending
    {
        get => (bool)GetValue(IsTranslationPendingProperty);
        set => SetValue(IsTranslationPendingProperty, value);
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

                if (IsWhitespaceOnly(part))
                {
                    linePanel.Children.Add(CreateSpace(part.Length, fontSize));
                    continue;
                }

                var display = part.Replace(' ', '\u00A0');
                var firstChar = part[0];
                var isAsciiLetter = (firstChar >= 'a' && firstChar <= 'z') || (firstChar >= 'A' && firstChar <= 'Z');

                if (isAsciiLetter && IsLookupEnabled)
                {
                    var wordBtn = new Button
                    {
                        Content = CreateOutlinedText(display, fontSize, FontWeights.Bold, Colors.White),
                        FontSize = fontSize,
                        MinWidth = 0,
                        MinHeight = 0,
                        Background = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(0),
                        Margin = new Thickness(0),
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
                    linePanel.Children.Add(CreateOutlinedText(display, fontSize, FontWeights.SemiBold, Colors.White));
                }
            }

            LinesStackPanel.Children.Add(linePanel);
        }

        var translation = TranslationText?.Trim();
        if (IsTranslationPending && string.IsNullOrWhiteSpace(translation))
            translation = "翻译中…";
        if (!string.IsNullOrWhiteSpace(translation))
        {
            var translationBlock = CreateOutlinedText(
                translation,
                Math.Max(14, fontSize * 0.78),
                FontWeights.SemiBold,
                ColorHelper.FromArgb(0xFF, 0xFD, 0xBA, 0x74));
            translationBlock.Margin = new Thickness(0, 6, 0, 0);
            translationBlock.HorizontalAlignment = HorizontalAlignment.Center;
            LinesStackPanel.Children.Add(translationBlock);
        }

        var size = MeasureContentSize();
        DesiredSizeChanged?.Invoke(size);
    }

    private static bool IsWhitespaceOnly(string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch)) return false;
        }
        return text.Length > 0;
    }

    private static FrameworkElement CreateSpace(int count, double fontSize)
    {
        var width = Math.Max(6, fontSize * 0.31 * Math.Max(1, count));
        return new Border
        {
            Width = width,
            Height = Math.Max(1, fontSize * 0.35),
            Background = new SolidColorBrush(Colors.Transparent),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static Grid CreateOutlinedText(string text, double fontSize, FontWeight weight, Windows.UI.Color color)
    {
        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var outline = ColorHelper.FromArgb(0xE6, 0x00, 0x00, 0x00);
        foreach (var (dx, dy) in new[] { (0.0, 1.2), (0.0, -1.2), (1.2, 0.0), (-1.2, 0.0) })
        {
            grid.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = weight,
                Foreground = new SolidColorBrush(outline),
                Margin = new Thickness(dx, dy, -dx, -dy),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                IsHitTestVisible = false
            });
        }
        grid.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = new SolidColorBrush(color),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        });
        return grid;
    }
}

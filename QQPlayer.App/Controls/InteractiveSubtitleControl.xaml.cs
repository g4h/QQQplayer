using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using QQPlayer.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace QQPlayer.App.Controls;

public sealed partial class InteractiveSubtitleControl : UserControl
{
    private static readonly Regex TokenRegex = new(@"([a-zA-Z]+(?:'[a-zA-Z]+)?)", RegexOptions.Compiled);
    private static SpeechSynthesizer? _speechSynth;
    private static MediaPlayer? _speechPlayer;
    private static readonly object _synthLock = new();

    private IDictionaryService? _dictionary;
    private string _currentWord = string.Empty;
    private string? _currentAudioUrl;
    private bool _pausedForLookup;
    private CancellationTokenSource? _lookupCts;

    private readonly Flyout _wordCardFlyout = new();
    private readonly TextBlock _flyoutWordText = new() { FontSize = 16, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White) };
    private readonly Border _flyoutBaseBadge = new() { Background = new SolidColorBrush(ColorHelper.FromArgb(0x33, 0x63, 0x66, 0xF1)), CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 2, 6, 2), Visibility = Visibility.Collapsed };
    private readonly TextBlock _flyoutBaseText = new() { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x81, 0x8C, 0xF8)) };
    private readonly TextBlock _flyoutPhoneticText = new() { FontSize = 12, Foreground = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xA1, 0xA1, 0xAA)) };
    private readonly TextBlock _flyoutTranslationText = new() { FontSize = 13, Foreground = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xF4, 0xF4, 0xF5)), TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
    private readonly ProgressBar _flyoutLoadingBar = new() { IsIndeterminate = true, Height = 2, Visibility = Visibility.Collapsed };

    public event Action? PauseRequested;
    public event Action? ResumeRequested;

    public static readonly DependencyProperty SubtitleTextProperty =
        DependencyProperty.Register(nameof(SubtitleText), typeof(string), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(string.Empty, (d, e) => ((InteractiveSubtitleControl)d).OnSubtitleTextChanged((string?)e.NewValue)));

    public static readonly DependencyProperty SubtitleFontSizeProperty =
        DependencyProperty.Register(nameof(SubtitleFontSize), typeof(int), typeof(InteractiveSubtitleControl),
            new PropertyMetadata(22, (d, e) => ((InteractiveSubtitleControl)d).OnSubtitleFontSizeChanged((int)e.NewValue)));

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
        BuildFlyout();
        _wordCardFlyout.Closed += OnFlyoutClosed;
    }

    private void BuildFlyout()
    {
        _wordCardFlyout.Placement = FlyoutPlacementMode.Top;

        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(ColorHelper.FromArgb(0xF2, 0x1E, 0x29, 0x3B))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(ColorHelper.FromArgb(0x4D, 0xFF, 0xFF, 0xFF))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 12, 16, 12)));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 380.0));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 240.0));
        _wordCardFlyout.FlyoutPresenterStyle = style;

        var root = new StackPanel { Spacing = 8 };

        var headerGrid = new Grid { ColumnSpacing = 8 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(_flyoutWordText);
        _flyoutBaseBadge.Child = _flyoutBaseText;
        titleRow.Children.Add(_flyoutBaseBadge);
        leftStack.Children.Add(titleRow);
        leftStack.Children.Add(_flyoutPhoneticText);
        Grid.SetColumn(leftStack, 0);
        headerGrid.Children.Add(leftStack);

        var speakBtn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(ColorHelper.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            Content = new FontIcon
            {
                Glyph = "\uE767",
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                FontSize = 14,
                Foreground = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x60, 0xA5, 0xFA))
            }
        };
        ToolTipService.SetToolTip(speakBtn, "朗读发音");
        speakBtn.Click += OnSpeakClick;
        Grid.SetColumn(speakBtn, 1);
        headerGrid.Children.Add(speakBtn);

        root.Children.Add(headerGrid);
        root.Children.Add(new Rectangle { Height = 1, Fill = new SolidColorBrush(ColorHelper.FromArgb(0x26, 0xFF, 0xFF, 0xFF)) });
        root.Children.Add(_flyoutTranslationText);
        root.Children.Add(_flyoutLoadingBar);

        _wordCardFlyout.Content = root;
    }

    private void EnsureServices()
    {
        _dictionary ??= App.Services.Resolve<IDictionaryService>();
    }

    private void OnSubtitleTextChanged(string? newText)
    {
        RebuildSubtitleUi(newText);
    }

    private void OnSubtitleFontSizeChanged(int newSize)
    {
        RebuildSubtitleUi(SubtitleText);
    }

    private void RebuildSubtitleUi(string? text)
    {
        LinesStackPanel.Children.Clear();

        if (string.IsNullOrWhiteSpace(text))
        {
            SubtitleContainer.Visibility = Visibility.Collapsed;
            return;
        }

        SubtitleContainer.Visibility = Visibility.Visible;
        var lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var fontSize = SubtitleFontSize > 0 ? SubtitleFontSize : 22;

        foreach (var line in lines)
        {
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

                if (char.IsLetter(part[0]))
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
                    wordBtn.PointerEntered += (s, e) => OnWordPointerEntered(word, wordBtn);
                    linePanel.Children.Add(wordBtn);
                }
                else
                {
                    // Plain text / punctuation / spaces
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
    }

    private void OnWordPointerEntered(string word, FrameworkElement target)
    {
        if (!IsLookupEnabled) return;

        EnsureServices();
        _currentWord = word;
        _currentAudioUrl = null;

        if (AutoPauseOnHover)
        {
            _pausedForLookup = true;
            PauseRequested?.Invoke();
        }

        _flyoutWordText.Text = word;
        _flyoutBaseBadge.Visibility = Visibility.Collapsed;
        _flyoutPhoneticText.Text = string.Empty;
        _flyoutTranslationText.Text = "查询中…";
        _flyoutLoadingBar.Visibility = Visibility.Visible;

        _wordCardFlyout.ShowAt(target);

        _lookupCts?.Cancel();
        _lookupCts = new CancellationTokenSource();
        var ct = _lookupCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var def = await _dictionary!.LookupAsync(word, ct).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested || !string.Equals(_currentWord, word, StringComparison.OrdinalIgnoreCase))
                        return;

                    _flyoutLoadingBar.Visibility = Visibility.Collapsed;
                    if (def is not null)
                    {
                        _flyoutWordText.Text = def.Word;
                        if (!string.IsNullOrEmpty(def.BaseWord))
                        {
                            _flyoutBaseBadge.Visibility = Visibility.Visible;
                            _flyoutBaseText.Text = $"原形: {def.BaseWord}";
                        }
                        else
                        {
                            _flyoutBaseBadge.Visibility = Visibility.Collapsed;
                        }

                        _flyoutPhoneticText.Text = string.IsNullOrEmpty(def.Phonetic) ? string.Empty : $"[{def.Phonetic.Trim('/')}]";
                        _flyoutTranslationText.Text = string.IsNullOrEmpty(def.Translation) ? "暂无中文释义" : def.Translation;
                        _currentAudioUrl = def.AudioUrl;
                    }
                    else
                    {
                        _flyoutTranslationText.Text = "未找到该单词的释义";
                    }
                });
            }
            catch
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    _flyoutLoadingBar.Visibility = Visibility.Collapsed;
                    _flyoutTranslationText.Text = "释义获取失败";
                });
            }
        }, ct);
    }

    private void OnFlyoutClosed(object? sender, object e)
    {
        _lookupCts?.Cancel();
        if (_pausedForLookup)
        {
            _pausedForLookup = false;
            ResumeRequested?.Invoke();
        }
    }

    private async void OnSpeakClick(object sender, RoutedEventArgs e)
    {
        var wordToSpeak = _flyoutWordText.Text;
        if (string.IsNullOrWhiteSpace(wordToSpeak)) return;

        try
        {
            lock (_synthLock)
            {
                _speechSynth ??= new SpeechSynthesizer();
                _speechPlayer ??= new MediaPlayer();
            }

            var stream = await _speechSynth.SynthesizeTextToStreamAsync(wordToSpeak);
            _speechPlayer.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _speechPlayer.Play();
        }
        catch
        {
            // If offline speech synth fails and audio URL exists, try audio source
            if (!string.IsNullOrEmpty(_currentAudioUrl))
            {
                try
                {
                    _speechPlayer ??= new MediaPlayer();
                    _speechPlayer.Source = MediaSource.CreateFromUri(new Uri(_currentAudioUrl));
                    _speechPlayer.Play();
                }
                catch { }
            }
        }
    }
}

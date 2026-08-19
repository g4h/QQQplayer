using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private bool _isHoveringWord;
    private bool _isHoveringCard;
    private CancellationTokenSource? _lookupCts;
    private readonly DispatcherTimer _leaveTimer;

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
        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _leaveTimer.Tick += OnLeaveTimerTick;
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
            WordCardPopup.IsOpen = false;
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
                    wordBtn.PointerExited += (s, e) => OnWordPointerExited();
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
        _leaveTimer.Stop();
        _isHoveringWord = true;
        _currentWord = word;
        _currentAudioUrl = null;

        if (AutoPauseOnHover && !_pausedForLookup)
        {
            _pausedForLookup = true;
            PauseRequested?.Invoke();
        }

        FlyoutWordText.Text = word;
        FlyoutBaseBadge.Visibility = Visibility.Collapsed;
        FlyoutPhoneticText.Text = string.Empty;
        FlyoutTranslationText.Text = "查询中…";
        FlyoutLoadingBar.Visibility = Visibility.Visible;

        WordCardPopup.IsOpen = true;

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

                    FlyoutLoadingBar.Visibility = Visibility.Collapsed;
                    if (def is not null)
                    {
                        FlyoutWordText.Text = def.Word;
                        if (!string.IsNullOrEmpty(def.BaseWord))
                        {
                            FlyoutBaseBadge.Visibility = Visibility.Visible;
                            FlyoutBaseText.Text = $"原形: {def.BaseWord}";
                        }
                        else
                        {
                            FlyoutBaseBadge.Visibility = Visibility.Collapsed;
                        }

                        FlyoutPhoneticText.Text = string.IsNullOrEmpty(def.Phonetic) ? string.Empty : $"[{def.Phonetic.Trim('/')}]";
                        FlyoutTranslationText.Text = string.IsNullOrEmpty(def.Translation) ? "暂无中文释义" : def.Translation;
                        _currentAudioUrl = def.AudioUrl;
                    }
                    else
                    {
                        FlyoutTranslationText.Text = "未找到该单词的释义";
                    }
                });
            }
            catch
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    FlyoutLoadingBar.Visibility = Visibility.Collapsed;
                    FlyoutTranslationText.Text = "释义获取失败";
                });
            }
        }, ct);
    }

    private void OnWordPointerExited()
    {
        _isHoveringWord = false;
        _leaveTimer.Stop();
        _leaveTimer.Start();
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHoveringCard = true;
        _leaveTimer.Stop();
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHoveringCard = false;
        _leaveTimer.Stop();
        _leaveTimer.Start();
    }

    private void OnLeaveTimerTick(object? sender, object e)
    {
        _leaveTimer.Stop();
        if (!_isHoveringWord && !_isHoveringCard)
        {
            WordCardPopup.IsOpen = false;
            _lookupCts?.Cancel();
            if (_pausedForLookup)
            {
                _pausedForLookup = false;
                ResumeRequested?.Invoke();
            }
        }
    }

    private async void OnSpeakClick(object sender, RoutedEventArgs e)
    {
        var wordToSpeak = FlyoutWordText.Text;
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

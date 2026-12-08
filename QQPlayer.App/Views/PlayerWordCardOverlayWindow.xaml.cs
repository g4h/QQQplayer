using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.Services;
using QQPlayer.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class PlayerWordCardOverlayWindow : Window
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_HIDE = 0;

    private static SpeechSynthesizer? _speechSynth;
    private static MediaPlayer? _speechPlayer;
    private static readonly object _synthLock = new();

    private readonly IntPtr _hwnd;
    private IDictionaryService? _dictionary;
    private string _currentWord = string.Empty;
    private string? _currentAudioUrl;
    private CancellationTokenSource? _lookupCts;
    private readonly DispatcherTimer _leaveTimer;
    private bool _isHoveringWord;
    private bool _isHoveringCard;
    private bool _isVisible;

    public event Action? LeaveExpired;

    public PlayerWordCardOverlayWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = false;
        }

        _ = SetWindowLongPtr(_hwnd, GWL_STYLE, (IntPtr)unchecked((int)(WS_POPUP | WS_CLIPSIBLINGS)));
        _ = SetWindowLongPtr(_hwnd, GWL_EXSTYLE, (IntPtr)unchecked((int)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)));
        OverlayZOrder.ClearTopmost(_hwnd);

        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _leaveTimer.Tick += OnLeaveTimerTick;

        SetWindowPos(_hwnd, OverlayZOrder.Top, -32000, -32000, 320, 135, SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    public void SetOwner(IntPtr ownerHwnd)
    {
        if (ownerHwnd != IntPtr.Zero)
            _ = SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd);
    }

    public void ShowWord(string word, int wordCenterScreenX, int wordTopScreenY, double scale)
    {
        if (string.IsNullOrWhiteSpace(word)) return;

        _dictionary ??= App.Services.Resolve<IDictionaryService>();
        _leaveTimer.Stop();
        _isHoveringWord = true;
        _currentWord = word;
        _currentAudioUrl = null;

        FlyoutWordText.Text = word;
        FlyoutBaseBadge.Visibility = Visibility.Collapsed;
        FlyoutPhoneticText.Text = string.Empty;
        FlyoutTranslationText.Text = "查询中…";
        FlyoutLoadingBar.Visibility = Visibility.Visible;

        var cardWidthDip = 320;
        var cardHeightDip = 135;
        var cardPixelW = (int)(cardWidthDip * scale);
        var cardPixelH = (int)(cardHeightDip * scale);

        var screenX = wordCenterScreenX - cardPixelW / 2;
        var screenY = wordTopScreenY - cardPixelH - (int)(10 * scale);
        if (screenX < 20) screenX = 20;

        var already = _isVisible;
        _isVisible = true;
        var (after, flags) = OverlayZOrder.Place(already, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        SetWindowPos(_hwnd, after, screenX, screenY, cardPixelW, cardPixelH, flags);

        var cts = new CancellationTokenSource();
        var prevCts = System.Threading.Interlocked.Exchange(ref _lookupCts, cts);
        try { prevCts?.Cancel(); } catch (ObjectDisposedException) { }
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var def = await _dictionary!.LookupAsync(word, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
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
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (ct.IsCancellationRequested) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested || !string.Equals(_currentWord, word, StringComparison.OrdinalIgnoreCase))
                        return;
                    FlyoutLoadingBar.Visibility = Visibility.Collapsed;
                    FlyoutTranslationText.Text = "释义获取失败";
                });
            }
            finally
            {
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    public void NotifyWordPointerEntered()
    {
        _isHoveringWord = true;
        _leaveTimer.Stop();
    }

    public void NotifyWordPointerExited()
    {
        _isHoveringWord = false;
        _leaveTimer.Stop();
        _leaveTimer.Start();
    }

    public void HideCard()
    {
        _isHoveringWord = false;
        _isHoveringCard = false;
        _leaveTimer.Stop();
        var prevCts = System.Threading.Interlocked.Exchange(ref _lookupCts, null);
        try { prevCts?.Cancel(); } catch (ObjectDisposedException) { }
        if (_hwnd != IntPtr.Zero && _isVisible)
        {
            _isVisible = false;
            ShowWindow(_hwnd, SW_HIDE);
            SetWindowPos(_hwnd, IntPtr.Zero, -32000, -32000, 10, 10, SWP_NOACTIVATE | SWP_HIDEWINDOW);
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHoveringCard = true;
        _leaveTimer.Stop();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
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
            HideCard();
            LeaveExpired?.Invoke();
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

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}

using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using Windows.Foundation;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class PlayerSubtitleOverlayWindow : Window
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

    private readonly IntPtr _hwnd;
    private readonly PlayerWordCardOverlayWindow _wordCardWindow;
    private bool _isVisible;
    private PlayerViewModel? _vm;

    private int _videoScreenX, _videoScreenY, _videoPixelW, _videoPixelH;
    private double _scale = 1.0;
    private double _bottomMargin = 92;
    private int _lastX = -32000, _lastY = -32000, _lastW = 400, _lastH = 50;

    public PlayerSubtitleOverlayWindow()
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
        OverlayZOrder.ClearWindowBorder(_hwnd);

        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        try { _ = DwmExtendFrameIntoClientArea(_hwnd, ref margins); } catch { }
        try { SystemBackdrop = new ClearWindowBackdrop(); } catch { }

        _wordCardWindow = new PlayerWordCardOverlayWindow();
        _wordCardWindow.LeaveExpired += OnWordCardLeaveExpired;

        SubtitleControl.WordHoverStarted += OnWordHoverStarted;
        SubtitleControl.WordHoverEnded += OnWordHoverEnded;
        SubtitleControl.DesiredSizeChanged += OnSubtitleDesiredSizeChanged;

        SetWindowPos(_hwnd, OverlayZOrder.Top, -32000, -32000, 400, 50, SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    public void SetOwner(IntPtr ownerHwnd)
    {
        if (ownerHwnd != IntPtr.Zero)
        {
            _ = SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd);
            _wordCardWindow.SetOwner(ownerHwnd);
        }
    }

    public void SetTopmost(bool topmost) => OverlayZOrder.ClearTopmost(_hwnd);

    public void Initialize(PlayerViewModel vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = vm;
        OverlayRoot.DataContext = vm;
        UpdateSubtitleProperties();

        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.CurrentSubtitleText):
            case nameof(PlayerViewModel.CurrentSubtitleTranslation):
            case nameof(PlayerViewModel.IsSubtitleTranslationPending):
            case nameof(PlayerViewModel.SubtitleFontSize):
            case nameof(PlayerViewModel.IsSubtitleLookupEnabled):
            case nameof(PlayerViewModel.IsSubtitleTranslationEnabled):
            case nameof(PlayerViewModel.IsSubtitleOverlayActive):
            case nameof(PlayerViewModel.EnableSubtitleAsr):
            case nameof(PlayerViewModel.IsSubtitleAsrRunning):
            case nameof(PlayerViewModel.SubtitleLookupAutoPause):
            case nameof(PlayerViewModel.HasMedia):
            case nameof(PlayerViewModel.IsFlashActive):
                UpdateSubtitleProperties();
                break;
        }
    }

    private void UpdateSubtitleProperties()
    {
        if (_vm is null) return;
        SubtitleControl.SubtitleText = _vm.CurrentSubtitleText;
        SubtitleControl.SubtitleFontSize = _vm.SubtitleFontSize;
        SubtitleControl.IsLookupEnabled = _vm.IsSubtitleLookupEnabled;
        SubtitleControl.AutoPauseOnHover = _vm.SubtitleLookupAutoPause;
        SubtitleControl.TranslationText = _vm.IsSubtitleTranslationEnabled ? _vm.CurrentSubtitleTranslation : string.Empty;
        SubtitleControl.IsTranslationPending = _vm.IsSubtitleTranslationEnabled && _vm.IsSubtitleTranslationPending;

        if (!_vm.IsSubtitleOverlayActive)
        {
            HideOverlay();
        }
        else
        {
            RepositionSubtitlePill();
        }
    }

    private void OnSubtitleDesiredSizeChanged(Size desiredSize)
    {
        if (_vm?.IsSubtitleOverlayActive != true)
        {
            HideOverlay();
            return;
        }
        RepositionSubtitlePill();
    }

    public void SetViewport(int screenX, int screenY, int videoPixelW, int videoPixelH, double scale, double bottomMargin = 92)
    {
        _videoScreenX = screenX;
        _videoScreenY = screenY;
        _videoPixelW = videoPixelW;
        _videoPixelH = videoPixelH;
        _scale = scale > 0 ? scale : 1.0;
        _bottomMargin = bottomMargin;

        if (_isVisible && _vm?.IsSubtitleOverlayActive == true)
        {
            RepositionSubtitlePill();
        }
    }

    private void RepositionSubtitlePill()
    {
        if (_hwnd == IntPtr.Zero || _videoPixelW <= 0 || _videoPixelH <= 0) return;
        if (_vm is null || !_vm.IsSubtitleOverlayActive)
        {
            HideOverlay();
            return;
        }

        var maxAvailW = Math.Max(200, (_videoPixelW / _scale) - 40);
        var size = SubtitleControl.MeasureContentSize(maxAvailW);

        var pillWidthDip = Math.Max(100, Math.Min(maxAvailW, size.Width));
        var pillHeightDip = Math.Max(34, size.Height);

        var pillPixelW = (int)(pillWidthDip * _scale);
        var pillPixelH = (int)(pillHeightDip * _scale);

        var pillScreenX = _videoScreenX + (_videoPixelW - pillPixelW) / 2;
        var pillScreenY = _videoScreenY + _videoPixelH - pillPixelH - (int)(_bottomMargin * _scale);

        _lastX = pillScreenX;
        _lastY = pillScreenY;
        _lastW = pillPixelW;
        _lastH = pillPixelH;
        var already = _isVisible;
        _isVisible = true;
        var (after, flags) = OverlayZOrder.Place(already, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        SetWindowPos(_hwnd, after, pillScreenX, pillScreenY, pillPixelW, pillPixelH, flags);
    }

    private void OnWordHoverStarted(string word, FrameworkElement target)
    {
        if (_vm is null || !_vm.IsSubtitleLookupEnabled) return;

        try
        {
            var transform = target.TransformToVisual(null);
            var localPoint = transform.TransformPoint(new Point(target.ActualWidth / 2, 0));
            var wordScreenX = _lastX + (int)(localPoint.X * _scale);
            var wordScreenY = _lastY + (int)(localPoint.Y * _scale);

            if (_vm.SubtitleLookupAutoPause)
            {
                _vm.OnSubtitleHoverStarted();
            }

            _wordCardWindow.ShowWord(word, wordScreenX, wordScreenY, _scale);
        }
        catch
        {
        }
    }

    private void OnWordHoverEnded()
    {
        _wordCardWindow.NotifyWordPointerExited();
    }

    private void OnWordCardLeaveExpired()
    {
        if (_vm?.SubtitleLookupAutoPause == true)
        {
            _vm.OnSubtitleHoverEnded();
        }
    }

    public void ShowOverlay()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_vm is null || !_vm.IsSubtitleOverlayActive)
        {
            HideOverlay();
            return;
        }

        OverlayZOrder.ClearWindowBorder(_hwnd);
        RepositionSubtitlePill();
    }

    public void HideOverlay()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isVisible = false;
        _wordCardWindow.HideCard();
        ShowWindow(_hwnd, SW_HIDE);
        SetWindowPos(_hwnd, IntPtr.Zero, -32000, -32000, 10, 10, SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    public void CloseOverlays()
    {
        try { HideOverlay(); } catch { }
        try { _wordCardWindow.Close(); } catch { }
        try { Close(); } catch { }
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }
}

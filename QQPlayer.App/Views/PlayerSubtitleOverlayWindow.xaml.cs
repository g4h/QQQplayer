using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using QQPlayer.App.ViewModels;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_BLURBEHIND
    {
        public uint dwFlags;
        public bool fEnable;
        public IntPtr hRgnBlur;
        public bool fTransitionOnMaximized;
    }

    private const uint DWM_BB_ENABLE = 0x00000001;
    private const uint DWM_BB_BLURREGION = 0x00000002;

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hWnd, ref DWM_BLURBEHIND pBlurBehind);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private readonly IntPtr _hwnd;
    private bool _isVisible;
    private bool _topmost;
    private PlayerViewModel? _vm;

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    public PlayerSubtitleOverlayWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        _ = SetWindowLongPtr(_hwnd, GWL_STYLE, (IntPtr)unchecked((int)(WS_POPUP | WS_CLIPSIBLINGS)));
        _ = SetWindowLongPtr(_hwnd, GWL_EXSTYLE, (IntPtr)unchecked((int)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)));

        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        DwmExtendFrameIntoClientArea(_hwnd, ref margins);

        var hRgn = CreateRectRgn(0, 0, 0, 0);
        var bb = new DWM_BLURBEHIND { dwFlags = DWM_BB_ENABLE | DWM_BB_BLURREGION, fEnable = true, hRgnBlur = hRgn };
        DwmEnableBlurBehindWindow(_hwnd, ref bb);
        DeleteObject(hRgn);

        SetWindowPos(_hwnd, HWND_TOPMOST, -32000, -32000, 800, 100, SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    public void SetOwner(IntPtr ownerHwnd)
    {
        if (ownerHwnd != IntPtr.Zero)
            _ = SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd);
    }

    public void SetTopmost(bool topmost) => _topmost = topmost;

    private int _lastX = -32000, _lastY = -32000, _lastW = 800, _lastH = 100;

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
        SubtitleControl.PauseRequested -= _vm.OnSubtitleHoverStarted;
        SubtitleControl.PauseRequested += _vm.OnSubtitleHoverStarted;
        SubtitleControl.ResumeRequested -= _vm.OnSubtitleHoverEnded;
        SubtitleControl.ResumeRequested += _vm.OnSubtitleHoverEnded;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.CurrentSubtitleText):
            case nameof(PlayerViewModel.SubtitleFontSize):
            case nameof(PlayerViewModel.IsSubtitleLookupEnabled):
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

        if (string.IsNullOrWhiteSpace(_vm.CurrentSubtitleText) || !_vm.IsSubtitleLookupEnabled || !_vm.HasMedia || _vm.IsFlashActive)
        {
            HideOverlay();
        }
        else
        {
            ShowOverlay();
        }
    }

    public void PositionOverlay(int screenX, int screenY, int width, int height)
    {
        if (_hwnd == IntPtr.Zero) return;
        _lastX = screenX;
        _lastY = screenY;
        _lastW = width;
        _lastH = height;
        var flags = SWP_NOACTIVATE;
        if (_isVisible) flags |= SWP_SHOWWINDOW;
        SetWindowPos(_hwnd, HWND_TOPMOST, screenX, screenY, width, height, flags);
    }

    public void ShowOverlay()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_vm is null || string.IsNullOrWhiteSpace(_vm.CurrentSubtitleText) || !_vm.IsSubtitleLookupEnabled || !_vm.HasMedia || _vm.IsFlashActive)
        {
            HideOverlay();
            return;
        }

        _isVisible = true;
        if (_lastX > -10000 && _lastY > -10000)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, _lastX, _lastY, _lastW, _lastH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }
    }

    public void HideOverlay()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isVisible = false;
        ShowWindow(_hwnd, SW_HIDE);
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

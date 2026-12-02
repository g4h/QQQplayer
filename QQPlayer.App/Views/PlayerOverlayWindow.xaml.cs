using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class PlayerOverlayWindow : Window
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_HIDE = 0;

    private readonly IntPtr _hwnd;
    private bool _isVisible;
    private bool _barHooked;

    public event Action? BackRequested;
    public event Action? UserActivity;
    public event Action? DismissRequested;
    public event Action<int, int>? RightClick;
    public event Action<int>? KeyDown;

    public PlayerOverlayWindow()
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

        SetWindowPos(_hwnd, OverlayZOrder.Top, -32000, -32000, 640, 76, SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    /// <summary>Owns this window to the app window so it stays above it but not other apps.</summary>
    public void SetOwner(IntPtr ownerHwnd)
    {
        if (ownerHwnd != IntPtr.Zero)
            _ = SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd);
    }

    public void SetTopmost(bool topmost) => OverlayZOrder.ClearTopmost(_hwnd);

    private int _lastX = -32000, _lastY = -32000, _lastW = 640, _lastH = 76;

    public void Initialize(PlayerViewModel vm, IntPtr videoHwnd)
    {
        OverlayRoot.DataContext = vm;
        Bar.DataContext = vm;
        if (_barHooked) return;
        _barHooked = true;
        Bar.BackRequested += () => BackRequested?.Invoke();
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
        var (after, placed) = OverlayZOrder.Place(_isVisible, flags);
        SetWindowPos(_hwnd, after, screenX, screenY, width, height, placed);
    }

    public void ShowOverlay()
    {
        if (_hwnd == IntPtr.Zero) return;
        var already = _isVisible;
        _isVisible = true;
        if (_lastX > -10000 && _lastY > -10000)
        {
            var (after, flags) = OverlayZOrder.Place(already, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            SetWindowPos(_hwnd, after, _lastX, _lastY, _lastW, _lastH, flags);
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
        SetWindowPos(_hwnd, IntPtr.Zero, -32000, -32000, 10, 10, SWP_NOACTIVATE | SWP_HIDEWINDOW | SWP_NOZORDER);
    }

    public bool IsOverlayVisible => _isVisible;

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e) => UserActivity?.Invoke();

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(OverlayRoot);
        if (pt.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.LeftButtonPressed)
            DismissRequested?.Invoke();
    }

    private void OnOverlayContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (GetCursorPos(out var pt))
        {
            RightClick?.Invoke(pt.X, pt.Y);
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        KeyDown?.Invoke((int)e.Key);
        e.Handled = true;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, index, value) : new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));
}

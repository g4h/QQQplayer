using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class PlayerTopBarWindow : Window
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
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCLBUTTONUP = 0x00A2;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int MA_NOACTIVATE = 3;
    private const int GWL_WNDPROC = -4;
    private const int IDC_HAND = 32649;

    private readonly IntPtr _hwnd;
    private bool _isVisible;
    private WndProcDelegate? _proc;
    private IntPtr _baseProc;
    private IntPtr _handCursor;

    public event Action? BackRequested;
    public event Action? UserActivity;
    public event Action<int>? KeyDown;



    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public PlayerTopBarWindow()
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

        _handCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_HAND));
        _proc = TopBarWndProc;
        _baseProc = GetWindowLongPtr(_hwnd, GWL_WNDPROC);
        _ = SetWindowLongPtr(_hwnd, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));

        SetWindowPos(_hwnd, OverlayZOrder.Top, -32000, -32000, 320, 42, SWP_NOACTIVATE | SWP_HIDEWINDOW);
        Closed += (_, _) =>
        {
            if (_hwnd != IntPtr.Zero && _baseProc != IntPtr.Zero)
            {
                try { _ = SetWindowLongPtr(_hwnd, GWL_WNDPROC, _baseProc); } catch { }
            }
        };
    }

    /// <summary>Owns this window to the app window so it stays above it but not other apps.</summary>
    public void SetOwner(IntPtr ownerHwnd)
    {
        if (ownerHwnd != IntPtr.Zero)
            _ = SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd);
    }

    /// <summary>True keeps the top bar topmost (fullscreen).</summary>
    public void SetTopmost(bool topmost) => OverlayZOrder.ClearTopmost(_hwnd);

    private IntPtr TopBarWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_NCHITTEST) return new IntPtr(HTCLIENT);
        if (msg == WM_MOUSEACTIVATE) return new IntPtr(MA_NOACTIVATE);

        if (msg == WM_SETCURSOR)
        {
            if (_handCursor != IntPtr.Zero)
            {
                SetCursor(_handCursor);
                return new IntPtr(1);
            }
        }

        switch (msg)
        {
            case WM_MOUSEMOVE:
                UserActivity?.Invoke();
                break;
            case WM_LBUTTONUP:
            case WM_LBUTTONDOWN:
            case WM_NCLBUTTONUP:
            case WM_NCLBUTTONDOWN:
                if (msg == WM_LBUTTONUP || msg == WM_NCLBUTTONUP)
                {
                    BackRequested?.Invoke();
                }
                return IntPtr.Zero;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            {
                var vk = (int)(long)wParam;
                KeyDown?.Invoke(vk);
                return IntPtr.Zero;
            }
        }

        return CallWindowProc(_baseProc, hWnd, msg, wParam, lParam);
    }

    public void Initialize(PlayerViewModel vm, IntPtr videoHwnd)
    {
        TopRoot.DataContext = vm;
    }

    public void SetFullscreenMode(bool isFullscreen)
    {
        if (isFullscreen)
        {
            TopRoot.CornerRadius = new CornerRadius(0, 0, 0, 8);
            TopRoot.BorderThickness = new Thickness(1, 0, 0, 1);
            TopRoot.Padding = new Thickness(0);
            Grid.SetColumn(BackButton, 0);
            Grid.SetColumnSpan(BackButton, 2);
            BackButton.CornerRadius = new CornerRadius(0, 0, 0, 8);
            BackButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            BackButton.VerticalAlignment = VerticalAlignment.Stretch;
            BackButton.Padding = new Thickness(16, 8, 16, 8);
            BackLabel.Text = "返回媒体库";
            TitleBlock.Visibility = Visibility.Collapsed;
        }
        else
        {
            TopRoot.CornerRadius = new CornerRadius(8);
            TopRoot.BorderThickness = new Thickness(1);
            TopRoot.Padding = new Thickness(8, 4, 12, 4);
            Grid.SetColumn(BackButton, 1);
            Grid.SetColumnSpan(BackButton, 1);
            BackButton.CornerRadius = new CornerRadius(6);
            BackButton.HorizontalAlignment = HorizontalAlignment.Right;
            BackButton.VerticalAlignment = VerticalAlignment.Center;
            BackButton.Padding = new Thickness(12, 6, 12, 6);
            BackLabel.Text = "媒体库";
            TitleBlock.Visibility = Visibility.Visible;
        }
    }

    private int _lastX = -32000, _lastY = -32000, _lastW = 320, _lastH = 48;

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

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e) => UserActivity?.Invoke();

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        KeyDown?.Invoke((int)e.Key);
        e.Handled = true;
    }

    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, index) : GetWindowLong32(hWnd, index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, index, value) : new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));
}

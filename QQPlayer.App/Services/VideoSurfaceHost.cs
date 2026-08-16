using System.Runtime.InteropServices;
using QQPlayer.Playback;

namespace QQPlayer.App.Services;

/// <summary>
/// Owns the window libmpv renders into (wid embedding, per design §2: video frames
/// never enter the UI process). WinUI 3 does not support child HWNDs (they end up
/// behind the DComp XAML surface), so the video window is a borderless top-level
/// popup owned by the app window, positioned over the video area.
/// </summary>
public sealed class VideoSurfaceHost : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int GWL_WNDPROC = -4;
    private const int GWLP_HWNDPARENT = -8;

    private IntPtr _owner;
    private IntPtr _video;
    private WndProcDelegate? _proc;
    private IntPtr _baseProc;
    private bool _attached;
    private bool _visible;

    public event Action? MouseMove;
    public event Action? Click;
    public event Action? DoubleClick;
    public event Action<int>? MouseWheel;

    public bool IsCreated => _video != IntPtr.Zero;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public void Create(IntPtr ownerHwnd)
    {
        if (_video != IntPtr.Zero) return;
        _owner = ownerHwnd;

        _video = CreateWindowEx(
            WS_EX_NOACTIVATE, "STATIC", null, WS_POPUP,
            0, 0, 640, 360, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_video == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowEx failed for video surface");

        // Owned by the app window: stays above it, minimizes with it, no taskbar entry.
        _ = SetWindowLongPtr(_video, GWLP_HWNDPARENT, ownerHwnd);

        _proc = VideoWndProc;
        _baseProc = GetWindowLongPtr(_video, GWL_WNDPROC);
        _ = SetWindowLongPtr(_video, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));

        // Start offscreen so a not-yet-positioned window is never visible at (0,0).
        SetWindowPos(_video, IntPtr.Zero, -32000, -32000, 640, 360, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public void Attach(MpvPlayer player)
    {
        if (_video == IntPtr.Zero || _attached) return;
        player.AttachWindow(_video);
        _attached = true;
    }

    /// <summary>Positions the video window at screen coordinates (physical pixels).</summary>
    public void PositionOnScreen(int screenX, int screenY, int width, int height)
    {
        if (_video == IntPtr.Zero) return;
        SetWindowPos(_video, IntPtr.Zero, screenX, screenY, width, height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        _visible = true;
    }

    public void Show()
    {
        if (_video == IntPtr.Zero) return;
        ShowWindow(_video, 5);
        _visible = true;
    }

    /// <summary>Moves offscreen (hiding would invalidate mpv's swapchain → black box).</summary>
    public void Hide()
    {
        if (_video == IntPtr.Zero) return;
        SetWindowPos(_video, IntPtr.Zero, -32000, -32000, 640, 360, SWP_NOZORDER | SWP_NOACTIVATE);
        _visible = false;
    }

    public bool IsVisible => _visible;

    /// <summary>Screen position of an owner-window client point (ClientToScreen).</summary>
    public static (int X, int Y) ClientToScreen(IntPtr hwnd, int clientX, int clientY)
    {
        var pt = new POINT { X = clientX, Y = clientY };
        _ = ClientToScreenNative(hwnd, ref pt);
        return (pt.X, pt.Y);
    }

    private IntPtr VideoWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_MOUSEACTIVATE) return new IntPtr(MA_NOACTIVATE);

        switch (msg)
        {
            case WM_MOUSEMOVE:
                MouseMove?.Invoke();
                break;
            case WM_LBUTTONDOWN:
                Click?.Invoke();
                break;
            case WM_LBUTTONDBLCLK:
                DoubleClick?.Invoke();
                break;
            case WM_MOUSEWHEEL:
                MouseWheel?.Invoke(unchecked((short)((long)wParam >> 16)));
                break;
        }
        return CallWindowProc(_baseProc, hWnd, msg, wParam, lParam);
    }

    private IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value)
    {
        if (IntPtr.Size == 8) return SetWindowLongPtr64(hWnd, index, value);
        return new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));
    }

    [DllImport("user32.dll", EntryPoint = "ClientToScreen")]
    private static extern bool ClientToScreenNative(IntPtr hWnd, ref POINT point);
    public void Dispose()
    {
        if (_video != IntPtr.Zero && _baseProc != IntPtr.Zero)
        {
            _ = SetWindowLongPtr(_video, GWL_WNDPROC, _baseProc);
        }
        if (_video != IntPtr.Zero)
        {
            DestroyWindow(_video);
            _video = IntPtr.Zero;
        }
        _proc = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string? windowName,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);


    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr prevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int index, int value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
}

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
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int MA_NOACTIVATE = 3;
    private const int HTCLIENT = 1;
    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_DBLCLKS = 0x0008;
    private const int IDC_ARROW = 32512;
    private const int BLACK_BRUSH = 4;
    private const string VideoClassName = "QplayerVideoSurface";
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int GWL_WNDPROC = -4;
    private const int GWLP_HWNDPARENT = -8;

    private IntPtr _owner;
    private IntPtr _video;
    private WndProcDelegate? _proc;
    private IntPtr _baseProc;
    private IntPtr _arrowCursor;
    private bool _attached;
    private bool _visible;
    private int _x, _y, _w, _h;
    private int _lastMouseX = int.MinValue, _lastMouseY = int.MinValue;
    private int _lastScreenX = int.MinValue, _lastScreenY = int.MinValue;
    private bool _cursorHidden;
    private static bool _classRegistered;
    private static WndProcDelegate? _classProc;

    public event Action<int, int>? MouseMove;
    public event Action? Click;
    public event Action<int, int>? ClickWithCoords;
    public event Action? DoubleClick;
    public event Action<int>? MouseWheel;
    public event Action<int>? KeyDown;

    public bool IsCreated => _video != IntPtr.Zero;
    public IntPtr Hwnd => _video;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public void SetCursorVisible(bool visible)
    {
        _cursorHidden = !visible;
        if (_video != IntPtr.Zero)
        {
            if (_cursorHidden)
                SetCursor(IntPtr.Zero);
            else if (_arrowCursor != IntPtr.Zero)
                SetCursor(_arrowCursor);
        }
    }

    public void Create(IntPtr ownerHwnd)
    {
        if (_video != IntPtr.Zero) return;
        _owner = ownerHwnd;

        EnsureVideoClass();
        _arrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW));
        _video = CreateWindowEx(
            WS_EX_NOACTIVATE, VideoClassName, null, WS_POPUP,
            0, 0, 640, 360, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (_video == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowEx failed for video surface");

        // Owned by the app window: stays above it, minimizes with it, no taskbar entry.
        _ = SetWindowLongPtr(_video, GWLP_HWNDPARENT, ownerHwnd);

        _proc = VideoWndProc;
        _baseProc = GetWindowLongPtr(_video, GWL_WNDPROC);
        _ = SetWindowLongPtr(_video, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));

        // Start offscreen and hidden so a not-yet-positioned window is never visible at (0,0).
        SetWindowPos(_video, IntPtr.Zero, -32000, -32000, 640, 360, SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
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
        if (_visible && _x == screenX && _y == screenY && _w == width && _h == height)
            return;
        _x = screenX;
        _y = screenY;
        _w = width;
        _h = height;
        var flags = SWP_NOZORDER | SWP_NOACTIVATE;
        if (!_visible) flags |= SWP_SHOWWINDOW;
        SetWindowPos(_video, IntPtr.Zero, screenX, screenY, width, height, flags);
        _visible = true;
    }

    public void Show()
    {
        if (_video == IntPtr.Zero || _visible) return;
        ShowWindow(_video, SW_SHOWNOACTIVATE);
        _visible = true;
    }

    /// <summary>Instantly hides the video window.</summary>
    public void Hide()
    {
        if (_video == IntPtr.Zero) return;
        ShowWindow(_video, SW_HIDE);
        SetWindowPos(_video, IntPtr.Zero, -32000, -32000, 640, 360, SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
        _visible = false;
        _x = _y = _w = _h = int.MinValue;
    }

    public bool IsVisible => _visible;

    /// <summary>Screen position of an owner-window client point (ClientToScreen).</summary>
    public static (int X, int Y) ClientToScreen(IntPtr hwnd, int clientX, int clientY)
    {
        var pt = new POINT { X = clientX, Y = clientY };
        _ = ClientToScreenNative(hwnd, ref pt);
        return (pt.X, pt.Y);
    }

    private static void EnsureVideoClass()
    {
        if (_classRegistered) return;
        _classProc = (hWnd, msg, wParam, lParam) => DefWindowProc(hWnd, msg, wParam, lParam);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = CS_DBLCLKS | CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_classProc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW)),
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = VideoClassName
        };
        if (RegisterClassEx(ref wc) == 0)
        {
            var err = Marshal.GetLastWin32Error();
            if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS
                throw new InvalidOperationException($"RegisterClassEx failed for video surface ({err})");
        }
        _classRegistered = true;
    }

    private IntPtr VideoWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_MOUSEACTIVATE) return new IntPtr(MA_NOACTIVATE);
        if (msg == WM_SETCURSOR && (unchecked((short)(long)lParam) == HTCLIENT))
        {
            if (_cursorHidden)
            {
                SetCursor(IntPtr.Zero);
                return new IntPtr(1);
            }
            if (_arrowCursor != IntPtr.Zero) SetCursor(_arrowCursor);
            return new IntPtr(1);
        }

        switch (msg)
        {
            case WM_MOUSEMOVE:
            {
                if (GetCursorPos(out var pt))
                {
                    if (pt.X == _lastScreenX && pt.Y == _lastScreenY)
                        break;
                    _lastScreenX = pt.X;
                    _lastScreenY = pt.Y;
                }
                var mx = unchecked((short)(long)lParam);
                var my = unchecked((short)((long)lParam >> 16));
                _lastMouseX = mx;
                _lastMouseY = my;
                MouseMove?.Invoke(mx, my);
                break;
            }
            case WM_NCHITTEST:
                return (IntPtr)HTCLIENT;
            case WM_NCLBUTTONDOWN:
            case WM_LBUTTONDOWN:
            {
                var mx = unchecked((short)(long)lParam);
                var my = unchecked((short)((long)lParam >> 16));
                ClickWithCoords?.Invoke(mx, my);
                Click?.Invoke();
                break;
            }
            case WM_LBUTTONDBLCLK:
                DoubleClick?.Invoke();
                break;
            case WM_MOUSEWHEEL:
                MouseWheel?.Invoke(unchecked((short)((long)wParam >> 16)));
                break;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            {
                var vk = (int)(long)wParam;
                KeyDown?.Invoke(vk);
                break;
            }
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

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}

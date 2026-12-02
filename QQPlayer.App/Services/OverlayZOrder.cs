using System.Runtime.InteropServices;

namespace QQPlayer.App.Services;

/// <summary>
/// Owned overlay popups must sit above the player, never globally topmost,
/// and must not restack when already visible (that would jump over other apps).
/// </summary>
internal static class OverlayZOrder
{
    public static readonly IntPtr Top = IntPtr.Zero;
    public static readonly IntPtr Notopmost = new(-2);

    public const uint SwpNosize = 0x0001;
    public const uint SwpNomove = 0x0002;
    public const uint SwpNozorder = 0x0004;
    public const uint SwpNoactivate = 0x0010;

    public static void ClearTopmost(IntPtr hwnd) =>
        SetWindowPos(hwnd, Notopmost, 0, 0, 0, 0, SwpNoactivate | SwpNomove | SwpNosize);

    /// <summary>Removes the Windows 11 1px HWND border and rounded outline.</summary>
    public static void ClearWindowBorder(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var none = DwmColorNone;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(uint));
            var corners = DwmwcpDonotround;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corners, sizeof(uint));
        }
        catch
        {
        }
    }

    public static (IntPtr After, uint Flags) Place(bool alreadyVisible, uint flags) =>
        alreadyVisible ? (IntPtr.Zero, flags | SwpNozorder) : (Top, flags);

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const uint DwmColorNone = 0xFFFFFFFE;
    private const uint DwmwcpDonotround = 1;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);
}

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

    public static (IntPtr After, uint Flags) Place(bool alreadyVisible, uint flags) =>
        alreadyVisible ? (IntPtr.Zero, flags | SwpNozorder) : (Top, flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}

using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace QQPlayer.App.Services;

/// <summary>
/// Fully transparent system backdrop. Uses <see cref="Windows.UI.Composition.Compositor"/>
/// (not Microsoft.UI.Composition) so the brush type matches WinUI's SystemBackdrop slot.
/// </summary>
internal sealed class ClearWindowBackdrop : SystemBackdrop
{
    private Windows.UI.Composition.Compositor? _compositor;
    private Windows.UI.Composition.CompositionColorBrush? _brush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        WindowsSystemDispatcherQueueHelper.Ensure();
        _compositor ??= new Windows.UI.Composition.Compositor();
        _brush ??= _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        connectedTarget.SystemBackdrop = _brush;
        base.OnTargetConnected(connectedTarget, xamlRoot);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
        _brush?.Dispose();
        _brush = null;
        _compositor?.Dispose();
        _compositor = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }
}

internal static class WindowsSystemDispatcherQueueHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int DwSize;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr dispatcherQueueController);

    private static IntPtr _controller;

    public static void Ensure()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null)
            return;
        if (_controller != IntPtr.Zero)
            return;

        var options = new DispatcherQueueOptions
        {
            DwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            ThreadType = 2,
            ApartmentType = 2
        };
        _ = CreateDispatcherQueueController(options, out _controller);
    }
}

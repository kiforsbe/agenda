using System.Runtime.InteropServices;

namespace Agenda.App.Shell;

internal sealed class FlyoutTopResize(nint window, NativeRect bounds, int pointerY, int workAreaTop,
    uint dpi, int baseHeightDip)
{
    private readonly int _minimumHeight = ShellGeometry.DipsToPixels(baseHeightDip, dpi);
    private int _top = bounds.Top;

    internal static FlyoutTopResize? Begin(nint window, int baseHeightDip)
    {
        var monitor = NativeMethods.MonitorFromWindow(window, NativeMethods.MonitorDefaulttonearest);
        var info = new NativeMethods.MonitorInfo { Size = (uint)Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (monitor == 0 || !NativeMethods.GetMonitorInfo(monitor, ref info) ||
            !NativeMethods.GetWindowRect(window, out var bounds) || !NativeMethods.GetCursorPos(out var pointer))
            return null;

        var dpi = ShellGeometry.SelectDpi(0, NativeMethods.GetDpiForWindow(window), NativeMethods.GetDpiForSystem());
        return new FlyoutTopResize(window, bounds.ToNative(), pointer.Y, info.Work.Top, dpi, baseHeightDip);
    }

    internal void Update()
    {
        if (NativeMethods.GetCursorPos(out var pointer)) MoveEdge(pointer.Y);
    }

    internal void MoveEdge(int screenY)
    {
        // Screen coordinates stay stable as the client origin moves with the top edge.
        var next = ShellGeometry.ResizeFlyoutTop(bounds, screenY - pointerY, workAreaTop, _minimumHeight);
        if (next.Top != _top && NativeMethods.SetWindowPos(window, 0, next.Left, next.Top, next.Width, next.Height,
            NativeMethods.SwpNozorder | NativeMethods.SwpNoactivate))
            _top = next.Top;
    }

    internal int? ExtraHeightDip => _top == bounds.Top ? null : Math.Max(0,
        (int)Math.Round((bounds.Bottom - _top) * 96d / dpi, MidpointRounding.AwayFromZero) - baseHeightDip);
}

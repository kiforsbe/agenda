using Agenda.App.Shell;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Agenda.App;

public sealed partial class MainWindow
{
    private readonly ResizeGrip _resizeGrip = new();
    private FlyoutTopResize? _topResize;
    private uint? _resizePointerId;

    private int BaseFlyoutHeight => _collapsed && (_panel is "agenda" or "calendars") ? 470 : 780;

    private void InitializeResizeGrip()
    {
        Root.Children.Add(_resizeGrip);
        _resizeGrip.PointerPressed += ResizeGrip_PointerPressed;
        _resizeGrip.PointerMoved += ResizeGrip_PointerMoved;
        _resizeGrip.PointerReleased += ResizeGrip_PointerReleased;
        _resizeGrip.PointerCanceled += (_, e) => EndTopResize(e.Pointer);
        _resizeGrip.PointerCaptureLost += (_, e) => EndTopResize(e.Pointer);
    }

    private void ResizeGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_topResize is not null || _dialogOpen || _feedDragActive ||
            !e.GetCurrentPoint(_resizeGrip).Properties.IsLeftButtonPressed) return;

        var resize = FlyoutTopResize.Begin(WinRT.Interop.WindowNative.GetWindowHandle(this), BaseFlyoutHeight);
        if (resize is null || !_resizeGrip.CapturePointer(e.Pointer)) return;
        _topResize = resize;
        _resizePointerId = e.Pointer.PointerId;
        e.Handled = true;
    }

    private void ResizeGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resizePointerId != e.Pointer.PointerId) return;
        _topResize?.Update();
        e.Handled = true;
    }

    private void ResizeGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_resizePointerId != e.Pointer.PointerId) return;
        EndTopResize(e.Pointer);
        e.Handled = true;
    }

    private void EndTopResize(Pointer pointer)
    {
        if (_resizePointerId != pointer.PointerId) return;
        var extraHeight = _topResize?.ExtraHeightDip;
        _topResize = null;
        _resizePointerId = null;
        _resizeGrip.ReleasePointerCapture(pointer);
        if (extraHeight is { } height && height != _settings.FlyoutExtraHeight)
        {
            _settings.FlyoutExtraHeight = height;
            _settings.Save(App.DataDirectory);
        }
    }

    private sealed class ResizeGrip : Grid
    {
        internal ResizeGrip()
        {
            Height = 8;
            Margin = new Thickness(8, 0, 8, 0);
            VerticalAlignment = VerticalAlignment.Top;
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
        }
    }
}

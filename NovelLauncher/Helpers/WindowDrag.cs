using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace NovelLauncher.Helpers;

/// <summary>
/// Ручной драг окна за произвольную область: нативный BeginMoveDrag
/// на безрамочном окне (WindowDecorations=None) сдвигает его на высоту
/// «скрытой» шапки, поэтому Position двигаем сами по PointerMoved.
/// </summary>
public static class WindowDrag
{
    /// <summary>Начать драг: вызывать из PointerPressed на области-ручке.</summary>
    public static void Begin(Window window, Control grip, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            return;

        var last = window.PointToScreen(e.GetPosition(window));

        void Moved(object? _, PointerEventArgs ev)
        {
            if (!ev.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
            {
                Stop();
                return;
            }
            var pos = window.PointToScreen(ev.GetPosition(window));
            window.Position = new PixelPoint(
                window.Position.X + pos.X - last.X,
                window.Position.Y + pos.Y - last.Y);
            last = pos;
        }

        void Up(object? _, PointerReleasedEventArgs ev) => Stop();
        void Lost(object? _, PointerCaptureLostEventArgs ev) => Stop();

        void Stop()
        {
            grip.PointerMoved -= Moved;
            grip.PointerReleased -= Up;
            grip.PointerCaptureLost -= Lost;
        }

        grip.PointerMoved += Moved;
        grip.PointerReleased += Up;
        grip.PointerCaptureLost += Lost;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }
}

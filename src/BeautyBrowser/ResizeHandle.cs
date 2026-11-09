using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BeautyBrowser;

/// <summary>
/// Divisor vertical arrastrable (entre la página y DevTools). Muestra el cursor ↔ y avisa cuánto
/// se movió el mouse en DIPs mientras se arrastra.
/// </summary>
public sealed partial class ResizeHandle : Grid
{
    private double? _lastX;

    public ResizeHandle()
    {
        Width = 8;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); // que reciba el mouse
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        PointerPressed += (_, e) =>
        {
            CapturePointer(e.Pointer);
            _lastX = e.GetCurrentPoint(null).Position.X;
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (_lastX is not { } last) return;
            var x = e.GetCurrentPoint(null).Position.X;
            _lastX = x;
            Dragged?.Invoke(this, x - last);
        };
        PointerReleased += (_, e) => { _lastX = null; ReleasePointerCapture(e.Pointer); };
        PointerCaptureLost += (_, _) => _lastX = null;
    }

    /// <summary>Desplazamiento horizontal (DIPs) desde el último movimiento.</summary>
    public event EventHandler<double>? Dragged;
}

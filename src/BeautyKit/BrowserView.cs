using CefSharp;
using CefSharp.Enums;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace BeautyKit;

/// <summary>
/// Muestra la pestaña activa dentro de la UI y le reenvía mouse, teclado y foco.
/// Se usa en XAML como cualquier control: &lt;kit:BrowserView CornerRadius="10" /&gt;.
/// </summary>
public sealed partial class BrowserView : ContentControl
{
    // Atajos que maneja la app (KeyboardAccelerators), no la página.
    // Con AltGr (Windows lo manda como Ctrl+Alt) no es un atajo: es un carácter, ej. @ o \.
    private static bool IsAppShortcut(VirtualKey key, bool ctrl, bool shift, bool alt) =>
        (ctrl && !alt && key is VirtualKey.T or VirtualKey.W or VirtualKey.L or VirtualKey.R or VirtualKey.H) ||
        (ctrl && !alt && key is VirtualKey.Tab or VirtualKey.PageUp or VirtualKey.PageDown) ||   // cambiar de pestaña
        (ctrl && !alt && !shift && key is >= VirtualKey.Number1 and <= VirtualKey.Number9) ||    // ir a la pestaña N
        (ctrl && shift && !alt && key == VirtualKey.I) ||   // DevTools
        (!ctrl && key is VirtualKey.F5 or VirtualKey.F12);

    private readonly Grid _layers;
    private readonly Border _clip;
    private readonly Image _page;
    private readonly Image _popup;
    private readonly ClickCounter _clicks = new();
    private BrowserTab? _tab;

    public BrowserView()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        // El frame se muestra a su tamaño real, anclado arriba a la izquierda (lo dimensiona RefreshVisual).
        // Si se estirara al tamaño del control, al cambiar el tamaño de la página el frame viejo se vería
        // deformado hasta que Chromium entrega el nuevo. Así, como en Chrome, queda quieto un instante.
        _page = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _popup = new Image { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };
        var overlay = new Canvas();
        overlay.Children.Add(_popup);

        _layers = new Grid();
        _layers.Children.Add(_page);
        _layers.Children.Add(overlay);
        if (BrowserTab.UseGpu) CreateGpuPanel(_layers); // los frames van por la GPU (ver BrowserView.Gpu)

        // Fondo blanco: además de verse bien mientras carga, hace que toda el área reciba el mouse.
        _clip = new Border { Child = _layers, Background = new SolidColorBrush(Colors.White) };
        Content = _clip;

        RegisterPropertyChangedCallback(CornerRadiusProperty, (_, _) => _clip.CornerRadius = CornerRadius);

        SizeChanged += (_, _) => UpdateSize();
        Loaded += (_, _) =>
        {
            XamlRoot.Changed += (_, _) => UpdateSize(); // DPI, maximizar, etc.
            UpdateSize();
        };

        PointerMoved += OnPointerMoved;
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerWheelChanged += OnPointerWheelChanged;
        PointerExited += OnPointerExited;
        PointerCaptureLost += (_, _) => _tab?.SendCaptureLost();

        KeyDown += (_, e) => OnKey(e, up: false);
        KeyUp += (_, e) => OnKey(e, up: true);
        CharacterReceived += OnCharacterReceived;
        GotFocus += (_, _) => _tab?.SendFocus(true);
        LostFocus += (_, _) => _tab?.SendFocus(false);

        SetupDragAndDrop();
    }

    /// <summary>La pestaña que se muestra. Las demás quedan ocultas (y Chromium deja de dibujarlas).</summary>
    public BrowserTab? Tab
    {
        get => _tab;
        set
        {
            if (_tab == value) return;

            if (_tab is not null)
            {
                _tab.VisualChanged -= RefreshVisual;
                _tab.GpuFrameArrived -= PresentGpu;
                _tab.CursorChanged -= OnCursorChanged;
                _tab.ContextMenuRequested -= ShowContextMenu;
                _tab.SendFocus(false);
                _tab.SetHidden(true);
            }

            _tab = value;

            if (_tab is not null)
            {
                _tab.VisualChanged += RefreshVisual;
                _tab.GpuFrameArrived += PresentGpu;
                _tab.CursorChanged += OnCursorChanged;
                _tab.ContextMenuRequested += ShowContextMenu;
                _tab.SetHidden(false);
                UpdateSize();
                if (FocusState != FocusState.Unfocused) _tab.SendFocus(true);
            }

            RefreshVisual();
        }
    }

    private void UpdateSize()
    {
        if (_tab is null || XamlRoot is null) return;

        var scale = XamlRoot.RasterizationScale;
        var origin = TransformToVisual(null).TransformPoint(default);
        _tab.Resize(
            (int)Math.Round(ActualWidth), (int)Math.Round(ActualHeight), scale,
            ((int)Math.Round(origin.X * scale), (int)Math.Round(origin.Y * scale)));
        RefreshVisual(); // por si cambió la escala de pantalla (el frame se mide en píxeles físicos)
    }

    private void RefreshVisual()
    {
        if (_gpuPanel is null && BrowserTab.UseGpu) CreateGpuPanel(_layers);

        // Por GPU, salvo que Chromium haya caído al camino por CPU (ej. si se cayó su proceso de GPU):
        // entonces se muestra el bitmap como siempre, para no quedar en blanco.
        if (_gpuPanel is not null)
        {
            if (_tab?.GpuFrame is not null || _tab?.Frame is null)
            {
                _page.Visibility = Visibility.Collapsed;
                PresentGpu();
                return;
            }
            _gpuPanel.Visibility = Visibility.Collapsed;
            _page.Visibility = Visibility.Visible;
        }

        var frame = _tab?.Frame;
        _page.Source = frame;

        // Tamaño real del frame en DIPs (los frames vienen en píxeles físicos).
        var scale = XamlRoot?.RasterizationScale ?? 1;
        _page.Width = frame is null ? double.NaN : frame.PixelWidth / scale;
        _page.Height = frame is null ? double.NaN : frame.PixelHeight / scale;

        if (_tab?.PopupBounds is { } bounds && _tab.PopupFrame is { } popupFrame)
        {
            _popup.Source = popupFrame;
            _popup.Width = bounds.Width;
            _popup.Height = bounds.Height;
            Canvas.SetLeft(_popup, bounds.X);
            Canvas.SetTop(_popup, bounds.Y);
            _popup.Visibility = Visibility.Visible;
        }
        else
        {
            _popup.Source = null;
            _popup.Visibility = Visibility.Collapsed;
        }
    }

    // ===== Mouse =====

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_tab is null) return;
        var point = e.GetCurrentPoint(this);
        _tab.SendMouseMove((int)point.Position.X, (int)point.Position.Y, Flags(point.Properties), leave: false);
        e.Handled = true;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_tab is null) return;
        var point = e.GetCurrentPoint(this);
        _tab.SendMouseMove((int)point.Position.X, (int)point.Position.Y, Flags(point.Properties), leave: true);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_tab is null) return;
        var point = e.GetCurrentPoint(this);

        switch (point.Properties.PointerUpdateKind)
        {
            case PointerUpdateKind.XButton1Pressed: _tab.GoBack(); e.Handled = true; return;
            case PointerUpdateKind.XButton2Pressed: _tab.GoForward(); e.Handled = true; return;
        }

        if (ButtonOf(point.Properties.PointerUpdateKind) is not { } button) return;

        Focus(FocusState.Pointer);
        CapturePointer(e.Pointer);

        var clickCount = _clicks.Press(button, point.Position);
        _tab.SendMouseClick((int)point.Position.X, (int)point.Position.Y, Flags(point.Properties), button, up: false, clickCount);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_tab is null) return;
        var point = e.GetCurrentPoint(this);
        if (ButtonOf(point.Properties.PointerUpdateKind) is not { } button) return;

        _tab.SendMouseClick((int)point.Position.X, (int)point.Position.Y, Flags(point.Properties), button, up: true, _clicks.Count);
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_tab is null) return;
        var point = e.GetCurrentPoint(this);
        var delta = point.Properties.MouseWheelDelta;
        var horizontal = point.Properties.IsHorizontalMouseWheel;
        _tab.SendMouseWheel((int)point.Position.X, (int)point.Position.Y, Flags(point.Properties),
            horizontal ? delta : 0, horizontal ? 0 : delta);
        e.Handled = true;
    }

    private static MouseButtonType? ButtonOf(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => MouseButtonType.Left,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => MouseButtonType.Right,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => MouseButtonType.Middle,
        _ => null,
    };

    private static CefEventFlags Flags(PointerPointProperties props)
    {
        var flags = KeyboardFlags();
        if (props.IsLeftButtonPressed) flags |= CefEventFlags.LeftMouseButton;
        if (props.IsRightButtonPressed) flags |= CefEventFlags.RightMouseButton;
        if (props.IsMiddleButtonPressed) flags |= CefEventFlags.MiddleMouseButton;
        return flags;
    }

    // ===== Teclado =====

    private void OnKey(KeyRoutedEventArgs e, bool up)
    {
        if (_tab is null) return;

        // Esc sale de pantalla completa (en Chrome lo maneja el navegador, no la página).
        if (!up && e.Key == VirtualKey.Escape && _tab.IsFullscreen)
        {
            _tab.ExitFullscreen();
            e.Handled = true;
            return;
        }

        if (IsAppShortcut(e.Key, IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift), IsDown(VirtualKey.Menu))) return; // lo maneja la app

        var status = e.KeyStatus;
        // NativeKeyCode = el lParam de WM_KEYDOWN/WM_KEYUP.
        var native = 1 | ((int)status.ScanCode << 16) | (status.IsExtendedKey ? 1 << 24 : 0)
                     | (status.IsMenuKeyDown ? 1 << 29 : 0)
                     | (up ? (1 << 30) | (1 << 31) : status.WasKeyDown ? 1 << 30 : 0);

        var flags = KeyboardFlags();
        if (status.WasKeyDown && !up) flags |= CefEventFlags.IsRepeat;
        if (e.Key is >= VirtualKey.NumberPad0 and <= VirtualKey.Divide) flags |= CefEventFlags.IsKeyPad;

        _tab.SendKey(new KeyEvent
        {
            Type = up ? KeyEventType.KeyUp : KeyEventType.RawKeyDown,
            WindowsKeyCode = (int)e.Key,
            NativeKeyCode = native,
            Modifiers = flags,
            // Con AltGr Windows manda WM_KEYDOWN, no WM_SYSKEYDOWN: no es una tecla de sistema.
            IsSystemKey = status.IsMenuKeyDown && !IsAltGr(),
        });

        // Solo marcamos como manejadas las teclas que XAML usa para mover el foco (Tab/flechas).
        // Si marcamos todas, WinUI no genera CharacterReceived y no se puede escribir texto.
        if (e.Key is VirtualKey.Tab or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
            e.Handled = true;
    }

    private void OnCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (_tab is null) return;

        // AltGr (@, \, #, [, ], {, }, ~, €… en teclados en español) llega como Ctrl+Alt. Si se lo mandamos a
        // Chromium así, lo toma como un atajo y no escribe nada: va como texto común, marcado AltGr.
        var altGr = IsAltGr();
        var modifiers = KeyboardFlags();
        if (altGr) modifiers = (modifiers & ~(CefEventFlags.ControlDown | CefEventFlags.AltDown)) | CefEventFlags.AltGrDown;

        _tab.SendKey(new KeyEvent
        {
            Type = KeyEventType.Char,
            WindowsKeyCode = e.Character,
            NativeKeyCode = 1 | ((int)e.KeyStatus.ScanCode << 16),
            Modifiers = modifiers,
            IsSystemKey = e.KeyStatus.IsMenuKeyDown && !altGr,
        });
        e.Handled = true;
    }

    private static CefEventFlags KeyboardFlags()
    {
        var flags = CefEventFlags.None;
        if (IsDown(VirtualKey.Shift)) flags |= CefEventFlags.ShiftDown;
        if (IsDown(VirtualKey.Control)) flags |= CefEventFlags.ControlDown;
        if (IsDown(VirtualKey.Menu)) flags |= CefEventFlags.AltDown;
        return flags;
    }

    private static bool IsAltGr() => IsDown(VirtualKey.Control) && IsDown(VirtualKey.Menu);

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // ===== Cursor =====

    private void OnCursorChanged(CursorType type)
    {
        var shape = type.ToString() switch
        {
            "Hand" => InputSystemCursorShape.Hand,
            "IBeam" or "VerticalText" => InputSystemCursorShape.IBeam,
            "Cross" or "Cell" => InputSystemCursorShape.Cross,
            "Wait" => InputSystemCursorShape.Wait,
            "Progress" => InputSystemCursorShape.AppStarting,
            "Help" => InputSystemCursorShape.Help,
            "Move" or "Grab" or "Grabbing" => InputSystemCursorShape.SizeAll,
            "NotAllowed" or "NoDrop" => InputSystemCursorShape.UniversalNo,
            "EastResize" or "WestResize" or "EastWestResize" or "ColumnResize" => InputSystemCursorShape.SizeWestEast,
            "NorthResize" or "SouthResize" or "NorthSouthResize" or "RowResize" => InputSystemCursorShape.SizeNorthSouth,
            "NortheastResize" or "SouthwestResize" or "NortheastSouthwestResize" => InputSystemCursorShape.SizeNortheastSouthwest,
            "NorthwestResize" or "SoutheastResize" or "NorthwestSoutheastResize" => InputSystemCursorShape.SizeNorthwestSoutheast,
            _ => InputSystemCursorShape.Arrow,
        };
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    /// <summary>Cuenta clics consecutivos (doble/triple clic) como lo hace Windows.</summary>
    private sealed class ClickCounter
    {
        private const double MaxDistance = 4;
        private long _lastTime;
        private Windows.Foundation.Point _lastPoint;
        private MouseButtonType _lastButton;

        public int Count { get; private set; }

        public int Press(MouseButtonType button, Windows.Foundation.Point point)
        {
            var now = Environment.TickCount64;
            var isSequence = Count > 0 && button == _lastButton &&
                             now - _lastTime <= DoubleClickTimeMs &&
                             Math.Abs(point.X - _lastPoint.X) <= MaxDistance &&
                             Math.Abs(point.Y - _lastPoint.Y) <= MaxDistance;

            Count = isSequence ? Math.Min(Count + 1, 3) : 1;
            _lastTime = now;
            _lastPoint = point;
            _lastButton = button;
            return Count;
        }

        private static readonly uint DoubleClickTimeMs = GetDoubleClickTime();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDoubleClickTime();
    }
}

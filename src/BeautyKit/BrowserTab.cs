using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using CefSharp;
using CefSharp.Enums;
using CefSharp.OffScreen;
using CefSharp.Structs;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace BeautyKit;

/// <summary>
/// Una pestaña: un navegador Chromium que dibuja "offscreen" (sin ventana propia).
/// Cada frame se copia a un bitmap que <see cref="BrowserView"/> muestra dentro de la UI,
/// y BrowserView le reenvía el mouse y el teclado. Así trabaja también WebView2 dentro de WinUI.
/// Todo el estado observable se publica en el hilo de UI.
/// </summary>
public sealed partial class BrowserTab : INotifyPropertyChanged, IDisposable
{
    private readonly ChromiumWebBrowser _browser;
    private readonly DispatcherQueue _ui;
    private readonly nint _hostWindow;
    private bool _disposed;

    // Geometría de la vista (en DIPs) y escala de pantalla.
    private int _viewWidth = 1;
    private int _viewHeight = 1;
    private double _scale = 1;
    private (int X, int Y) _viewOffsetPx; // posición de la vista dentro de la ventana, en píxeles

    private string _title = "Nueva pestaña";
    private string _url;
    private ImageSource? _favicon;
    private string? _faviconUrl;
    private int _faviconRequest;
    private bool _isLoading;
    private bool _canGoBack;
    private bool _canGoForward;

    internal BrowserTab(nint hostWindow, DispatcherQueue ui, string url)
    {
        _hostWindow = hostWindow;
        _ui = ui;
        _url = url;

        var browserSettings = CefSharp.Core.ObjectFactory.CreateBrowserSettings(autoDispose: true);
        browserSettings.WindowlessFrameRate = FrameRate;
        _zoomLevel = ZoomLevelFor(DefaultZoomPercent);

        _browser = new ChromiumWebBrowser(url, browserSettings, automaticallyCreateBrowser: false)
        {
            DisplayHandler = new TabDisplayHandler(this),
            LifeSpanHandler = new TabLifeSpanHandler(this),
            MenuHandler = new TabContextMenuHandler(this),
            DownloadHandler = new TabDownloadHandler(this),
            RequestHandler = new TabRequestHandler(),
        };
        _browser.RenderHandler = new TabRenderHandler(this);

        _browser.TitleChanged += (_, e) => OnUi(() => Title = string.IsNullOrWhiteSpace(e.Title) ? Url : e.Title);
        _browser.AddressChanged += (_, e) => OnUi(() => Url = e.Address);
        _browser.LoadingStateChanged += (_, e) => OnUi(() =>
        {
            IsLoading = e.IsLoading;
            CanGoBack = e.CanGoBack;
            CanGoForward = e.CanGoForward;
        });
        // Zoom de la pestaña (el predeterminado o el que elegiste): Chromium lo guarda por sitio,
        // así que se vuelve a aplicar cada vez que empieza a cargar una página.
        _browser.FrameLoadStart += (_, e) =>
        {
            if (e.Frame.IsMain) OnUi(() => Host()?.SetZoomLevel(_zoomLevel));
        };

        var windowInfo = CefSharp.Core.ObjectFactory.CreateWindowInfo();
        windowInfo.SetAsWindowless(hostWindow); // la ventana principal se usa como dueña de diálogos/menús
        windowInfo.SharedTextureEnabled = UseGpu; // frames en la GPU (OnAcceleratedPaint), sin pasar por la CPU
        _browser.CreateBrowser(windowInfo, browserSettings);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>La página quiere abrir una ventana nueva (target=_blank, window.open…).</summary>
    public event EventHandler<string>? NewTabRequested;

    public string Title { get => _title; private set => Set(ref _title, value); }
    public string Url { get => _url; private set => Set(ref _url, value); }
    public ImageSource? Favicon { get => _favicon; private set => Set(ref _favicon, value); }
    public string? FaviconUrl { get => _faviconUrl; private set => Set(ref _faviconUrl, value); }
    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }

    /// <summary>Progreso real de carga de la página (0 a 1), según Chromium.</summary>
    public double LoadProgress { get => _loadProgress; private set => Set(ref _loadProgress, value); }
    private double _loadProgress = 1;

    public bool CanGoBack { get => _canGoBack; private set => Set(ref _canGoBack, value); }
    public bool CanGoForward { get => _canGoForward; private set => Set(ref _canGoForward, value); }

    // ===== Navegación =====

    /// <summary>Navega a una URL o, si el texto no parece una URL, lo busca.</summary>
    public void Navigate(string input) => _browser.LoadUrl(InputToUrl(input));

    public void GoBack() { if (_browser.IsBrowserInitialized) _browser.Back(); }
    public void GoForward() { if (_browser.IsBrowserInitialized) _browser.Forward(); }
    public void Reload() { if (_browser.IsBrowserInitialized) _browser.Reload(); }

    public static string SearchUrlTemplate { get; set; } = "https://www.google.com/search?q={0}";
    public static string DefaultHomePage { get; set; } = "https://www.google.com";

    public static string InputToUrl(string input)
    {
        input = input.Trim();

        if (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
            return "http://" + input;

        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "file" or "about" or "chrome" or "view-source")
            return uri.ToString();

        if (!input.Contains(' ') && input.Contains('.'))
            return "https://" + input;

        return string.Format(SearchUrlTemplate, Uri.EscapeDataString(input));
    }

    // ===== Render (lo consume BrowserView) =====

    /// <summary>Último frame de la página.</summary>
    internal WriteableBitmap? Frame { get; private set; }

    /// <summary>Último frame del popup (menús desplegables de &lt;select&gt;, etc.).</summary>
    internal WriteableBitmap? PopupFrame { get; private set; }

    /// <summary>Posición y tamaño del popup, en DIPs relativos a la vista. Null si está cerrado.</summary>
    internal Windows.Foundation.Rect? PopupBounds { get; private set; }

    /// <summary>Cambió el bitmap del frame/popup (no su contenido) o el estado del popup.</summary>
    internal event Action? VisualChanged;

    /// <summary>La página pidió otro cursor (mano sobre links, I-beam sobre texto…).</summary>
    internal event Action<CursorType>? CursorChanged;

    internal void Resize(int widthDip, int heightDip, double scale, (int X, int Y) offsetPx)
    {
        _viewOffsetPx = offsetPx;
        widthDip = Math.Max(widthDip, 1);
        heightDip = Math.Max(heightDip, 1);

        var scaleChanged = Math.Abs(scale - _scale) > 0.001;
        var sizeChanged = widthDip != _viewWidth || heightDip != _viewHeight;
        _viewWidth = widthDip;
        _viewHeight = heightDip;
        _scale = scale;

        if (!_browser.IsBrowserInitialized) return;
        var host = _browser.GetBrowserHost();
        if (scaleChanged) host.NotifyScreenInfoChanged();
        if (sizeChanged || scaleChanged) host.WasResized();
    }

    internal void SetHidden(bool hidden)
    {
        if (_browser.IsBrowserInitialized) _browser.GetBrowserHost().WasHidden(hidden);
    }

    // ===== Input (lo envía BrowserView) =====

    internal void SendMouseMove(int x, int y, CefEventFlags flags, bool leave)
    {
        if (!leave && TryContinueInternalDrag(x, y, flags)) return;
        Host()?.SendMouseMoveEvent(new MouseEvent(x, y, flags), leave);
    }

    internal void SendMouseClick(int x, int y, CefEventFlags flags, MouseButtonType button, bool up, int clickCount)
    {
        if (up && button == MouseButtonType.Left && TryEndInternalDrag(x, y, flags)) return;
        Host()?.SendMouseClickEvent(new MouseEvent(x, y, flags), button, up, clickCount);
    }

    internal void SendMouseWheel(int x, int y, CefEventFlags flags, int deltaX, int deltaY) =>
        Host()?.SendMouseWheelEvent(new MouseEvent(x, y, flags), deltaX, deltaY);

    internal void SendKey(KeyEvent keyEvent) => Host()?.SendKeyEvent(keyEvent);

    internal void SendFocus(bool focused) => Host()?.SendFocusEvent(focused);

    internal void SendCaptureLost()
    {
        TryEndInternalDrag(0, 0, CefEventFlags.None, cancelled: true);
        Host()?.SendCaptureLostEvent();
    }

    private IBrowserHost? Host() => _browser.IsBrowserInitialized && !_disposed ? _browser.GetBrowserHost() : null;

    // ===== Paint =====

    private unsafe void Paint(bool popup, nint buffer, int width, int height)
    {
        if (_disposed || width <= 0 || height <= 0) return;

        var bitmap = popup ? PopupFrame : Frame;
        var replaced = false;
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
        {
            bitmap = new WriteableBitmap(width, height);
            if (popup) PopupFrame = bitmap; else Frame = bitmap;
            replaced = true;
        }

        // CEF entrega BGRA, el mismo formato que WriteableBitmap.
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(new ReadOnlySpan<byte>((void*)buffer, width * height * 4));
        bitmap.Invalidate();

        if (replaced) VisualChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _browser.Dispose();
        DisposeGpu();
    }

    // ===== Internos =====

    private void OnUi(Action action)
    {
        if (_ui.HasThreadAccess) action();
        else _ui.TryEnqueue(() => { if (!_disposed) action(); });
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(nint hWnd, ref NativePoint point);

    private struct NativePoint { public int X, Y; }

    // ===== Handlers de CEF =====
    // Con el "external message pump" CEF corre en el hilo de UI; OnUi igual protege por si cambia.

    private sealed class TabRenderHandler(BrowserTab tab) : IRenderHandler
    {
        public ScreenInfo? GetScreenInfo() => new ScreenInfo { DeviceScaleFactor = (float)tab._scale };

        public Rect GetViewRect() => new(0, 0, tab._viewWidth, tab._viewHeight);

        // Para ubicar menús contextuales y diálogos nativos en la pantalla.
        public bool GetScreenPoint(int viewX, int viewY, out int screenX, out int screenY)
        {
            var origin = new NativePoint();
            ClientToScreen(tab._hostWindow, ref origin);
            screenX = origin.X + tab._viewOffsetPx.X + (int)Math.Round(viewX * tab._scale);
            screenY = origin.Y + tab._viewOffsetPx.Y + (int)Math.Round(viewY * tab._scale);
            return true;
        }

        public void OnPaint(PaintElementType type, Rect dirtyRect, nint buffer, int width, int height) =>
            tab.Paint(type == PaintElementType.Popup, buffer, width, height);

        public void OnAcceleratedPaint(PaintElementType type, Rect dirtyRect, AcceleratedPaintInfo acceleratedPaintInfo) =>
            tab.AcceleratedPaint(type == PaintElementType.Popup, acceleratedPaintInfo.SharedTextureHandle);

        public void OnCursorChange(nint cursor, CursorType type, CursorInfo customCursorInfo) =>
            tab.OnUi(() => tab.CursorChanged?.Invoke(type));

        // Arrastre que empieza en la página: lo resolvemos dentro de la página (ver BrowserTab.Features).
        public bool StartDragging(IDragData dragData, DragOperationsMask mask, int x, int y) =>
            tab.BeginInternalDrag(mask, dragData, x, y);

        // CEF avisa qué operación aceptaría la página en el punto actual.
        public void UpdateDragCursor(DragOperationsMask operation) => tab._dragOperation = operation;

        public void OnPopupShow(bool show) => tab.OnUi(() =>
        {
            if (show) return; // el tamaño llega en OnPopupSize
            tab.PopupBounds = null;
            tab.PopupFrame = null;
            tab._gpuPopup?.Dispose();
            tab._gpuPopup = null;
            tab.VisualChanged?.Invoke();
        });

        public void OnPopupSize(Rect rect) => tab.OnUi(() =>
        {
            tab.PopupBounds = new Windows.Foundation.Rect(rect.X, rect.Y, rect.Width, rect.Height);
            tab.VisualChanged?.Invoke();
        });

        public void OnImeCompositionRangeChanged(CefSharp.Structs.Range selectedRange, Rect[] characterBounds) { }

        public void OnVirtualKeyboardRequested(IBrowser browser, TextInputMode inputMode) { }

        public void Dispose() { }
    }

    private sealed class TabDisplayHandler(BrowserTab tab) : CefSharp.Handler.DisplayHandler
    {
        protected override void OnFullscreenModeChange(IWebBrowser chromiumWebBrowser, IBrowser browser, bool fullscreen) =>
            tab.OnUi(() => tab.IsFullscreen = fullscreen);

        protected override void OnLoadingProgressChange(IWebBrowser chromiumWebBrowser, IBrowser browser, double progress) =>
            tab.OnUi(() => tab.LoadProgress = Math.Clamp(progress, 0, 1));

        protected override void OnFaviconUrlChange(IWebBrowser chromiumWebBrowser, IBrowser browser, IList<string> urls)
        {
            // La página puede declarar varios (16 px, 32 px, SVG…): se queda con el que mejor se ve, no con el primero.
            var candidates = urls.ToList();
            tab.OnUi(async () =>
            {
                var request = ++tab._faviconRequest;
                var url = await Favicons.PickBestAsync(candidates);
                if (request != tab._faviconRequest || tab._disposed) return; // ya cambió de página
                tab.Favicon = Favicons.FromUrl(url);
                tab.FaviconUrl = tab.Favicon is null ? null : url;
            });
        }
    }

    private sealed class TabLifeSpanHandler(BrowserTab tab) : CefSharp.Handler.LifeSpanHandler
    {
        protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture,
            IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings,
            ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
        {
            newBrowser = null;
            // Ventanas emergentes que la página abre sola (sin un clic tuyo): bloqueadas si así lo elegiste.
            if (BlockPopups && !userGesture) return true;
            tab.OnUi(() => tab.NewTabRequested?.Invoke(tab, targetUrl));
            return true; // cancelamos el popup: lo abre la app como pestaña
        }
    }
}

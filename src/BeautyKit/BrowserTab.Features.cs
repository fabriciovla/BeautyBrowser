using System.ComponentModel;
using CefSharp;
using CefSharp.Enums;

namespace BeautyKit;

/// <summary>Estado de una descarga (lo publica BrowserTab en el hilo de UI).</summary>
public sealed record BrowserDownload(
    int Id, string Url, string FileName, string FullPath,
    long TotalBytes, long ReceivedBytes, bool IsComplete, bool IsCancelled);

// Pantalla completa, menú contextual, comandos de edición, descargas y drag & drop.
public sealed partial class BrowserTab
{
    private bool _isFullscreen;

    // Drag & drop: arrastre que empezó DENTRO de la página (texto, links, elementos draggable).
    private bool _internalDrag;
    private DragOperationsMask _dragAllowed;
    private DragOperationsMask _dragOperation;

    /// <summary>La página entró o salió de pantalla completa (por ejemplo, un video de YouTube).</summary>
    public event EventHandler<bool>? FullscreenChanged;

    /// <summary>Clic derecho en la página: BrowserView arma el menú.</summary>
    internal event Action<ContextMenuInfo>? ContextMenuRequested;

    /// <summary>Empezó una descarga (ya tiene ruta asignada en la carpeta Descargas).</summary>
    public event EventHandler<BrowserDownload>? DownloadStarted;

    /// <summary>Progreso, fin o cancelación de una descarga.</summary>
    public event EventHandler<BrowserDownload>? DownloadUpdated;

    // ===== Zoom =====

    private double _zoomLevel;

    /// <summary>Zoom actual en porcentaje (Chromium: cada nivel es ×1.2).</summary>
    public int ZoomPercent => (int)Math.Round(Math.Pow(1.2, _zoomLevel) * 100);

    public void ZoomIn() => SetZoomLevel(_zoomLevel + 0.5);
    public void ZoomOut() => SetZoomLevel(_zoomLevel - 0.5);
    public void ResetZoom() => SetZoomLevel(ZoomLevelFor(DefaultZoomPercent));

    private void SetZoomLevel(double level)
    {
        _zoomLevel = Math.Clamp(level, -4, 6);
        Host()?.SetZoomLevel(_zoomLevel);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ZoomPercent)));
    }

    public bool IsFullscreen
    {
        get => _isFullscreen;
        private set
        {
            if (_isFullscreen == value) return;
            _isFullscreen = value;
            FullscreenChanged?.Invoke(this, value);
        }
    }

    public void ExitFullscreen()
    {
        if (_isFullscreen && _browser.IsBrowserInitialized)
            _browser.ExecuteScriptAsync("if (document.fullscreenElement) document.exitFullscreen();");
    }

    // ===== Comandos (los usa el menú contextual) =====

    internal void OpenInNewTab(string url) => NewTabRequested?.Invoke(this, url);
    internal void ViewSource() => OpenInNewTab("view-source:" + Url);
    internal void Download(string url) => Host()?.StartDownload(url);
    internal void Print() => Host()?.Print();
    internal void ReplaceMisspelling(string word) => Host()?.ReplaceMisspelling(word);

    internal void Undo() => _browser.Undo();
    internal void Redo() => _browser.Redo();
    internal void Cut() => _browser.Cut();
    internal void Copy() => _browser.Copy();
    internal void Paste() => _browser.Paste();
    internal void Delete() => _browser.Delete();
    internal void SelectAll() => _browser.SelectAll();

    /// <summary>
    /// Se pidió inspeccionar el elemento en (x, y). La app abre las DevTools acopladas dentro de
    /// la ventana (ver <see cref="BrowserEngine.OpenDevTools"/>).
    /// </summary>
    public event EventHandler<(int X, int Y)>? InspectRequested;

    internal void Inspect(int x, int y) => InspectRequested?.Invoke(this, (x, y));

    /// <summary>Acceso al protocolo de DevTools de esta pestaña (lo usa DevToolsSession).</summary>
    internal IBrowserHost? DevToolsHost() => Host();

    // ===== Drag & drop dentro de la página =====

    private bool BeginInternalDrag(DragOperationsMask allowed, IDragData data, int x, int y)
    {
        var host = Host();
        if (host is null) return false;

        _internalDrag = true;
        _dragAllowed = allowed;
        _dragOperation = DragOperationsMask.None;

        var mouse = new MouseEvent(x, y, CefEventFlags.LeftMouseButton);
        host.DragTargetDragEnter(data, mouse, allowed);
        host.DragTargetDragOver(mouse, allowed);
        return true;
    }

    /// <summary>Mientras hay un arrastre interno, los movimientos del mouse se reportan como "drag over".</summary>
    private bool TryContinueInternalDrag(int x, int y, CefEventFlags flags)
    {
        if (!_internalDrag) return false;
        Host()?.DragTargetDragOver(new MouseEvent(x, y, flags), _dragAllowed);
        return true;
    }

    /// <summary>Soltar el botón termina el arrastre interno: drop sobre la página.</summary>
    private bool TryEndInternalDrag(int x, int y, CefEventFlags flags, bool cancelled = false)
    {
        if (!_internalDrag) return false;
        _internalDrag = false;

        var host = Host();
        if (host is null) return true;

        if (cancelled)
        {
            host.DragTargetDragLeave();
            host.DragSourceEndedAt(x, y, DragOperationsMask.None);
        }
        else
        {
            host.DragTargetDragDrop(new MouseEvent(x, y, flags));
            host.DragSourceEndedAt(x, y, _dragOperation);
        }
        host.DragSourceSystemDragEnded();
        return true;
    }

    // ===== Drag & drop desde afuera (archivos del Explorador, links, texto) =====

    internal void ExternalDragEnter(IDragData data, int x, int y)
    {
        _dragOperation = DragOperationsMask.None;
        Host()?.DragTargetDragEnter(data, new MouseEvent(x, y, CefEventFlags.None), DragOperationsMask.Every);
    }

    /// <summary>Devuelve la operación que la página acepta en este punto (según el último aviso de CEF).</summary>
    internal DragOperationsMask ExternalDragOver(int x, int y)
    {
        Host()?.DragTargetDragOver(new MouseEvent(x, y, CefEventFlags.None), DragOperationsMask.Every);
        return _dragOperation;
    }

    internal void ExternalDragLeave() => Host()?.DragTargetDragLeave();

    internal void ExternalDrop(int x, int y) => Host()?.DragTargetDragDrop(new MouseEvent(x, y, CefEventFlags.None));

    // ===== Handlers de CEF =====

    private sealed class TabContextMenuHandler(BrowserTab tab) : IContextMenuHandler
    {
        public void OnBeforeContextMenu(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model) { }

        public bool OnContextMenuCommand(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, CefMenuCommand commandId, CefEventFlags eventFlags) => false;

        public void OnContextMenuDismissed(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame) { }

        // Reemplazamos el menú de CEF por uno propio (WinUI) con las opciones de Chrome.
        public bool RunContextMenu(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback)
        {
            var info = new ContextMenuInfo(
                parameters.XCoord, parameters.YCoord,
                parameters.LinkUrl ?? "", parameters.SourceUrl ?? "",
                parameters.MediaType, parameters.HasImageContents,
                parameters.SelectionText ?? "",
                parameters.IsEditable, parameters.EditStateFlags,
                parameters.MisspelledWord ?? "",
                parameters.DictionarySuggestions?.ToArray() ?? []);

            callback.Cancel(); // el menú de CEF no se muestra; las acciones las ejecutamos nosotros
            tab.OnUi(() => tab.ContextMenuRequested?.Invoke(info));
            return true;
        }
    }

    private sealed class TabDownloadHandler(BrowserTab tab) : IDownloadHandler
    {
        // Rutas asignadas por id de descarga (CEF a veces no informa FullPath hasta avanzar).
        private readonly Dictionary<int, string> _paths = [];

        public bool CanDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, string url, string requestMethod) => true;

        // Todo va directo a la carpeta Descargas, sin diálogo; si el nombre existe se numera.
        public bool OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem,
            IBeforeDownloadCallback callback)
        {
            Directory.CreateDirectory(DownloadsDirectory);
            var name = string.IsNullOrWhiteSpace(downloadItem.SuggestedFileName) ? "descarga" : downloadItem.SuggestedFileName;
            var path = UniquePath(Path.Combine(DownloadsDirectory, name));
            _paths[downloadItem.Id] = path;

            // Con "preguntar dónde guardar", Chromium muestra el diálogo de Guardar como (arranca en esa ruta).
            callback.Continue(path, showDialog: AskWhereToSave);

            var info = ToInfo(downloadItem, path);
            tab.OnUi(() => tab.DownloadStarted?.Invoke(tab, info));
            return true;
        }

        public void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem,
            IDownloadItemCallback callback)
        {
            if (!_paths.TryGetValue(downloadItem.Id, out var path)) return;
            // Si elegiste otra ruta en "Guardar como", Chromium informa la real.
            if (!string.IsNullOrEmpty(downloadItem.FullPath)) path = _paths[downloadItem.Id] = downloadItem.FullPath;
            var info = ToInfo(downloadItem, path);
            if (info.IsComplete || info.IsCancelled) _paths.Remove(downloadItem.Id);
            tab.OnUi(() => tab.DownloadUpdated?.Invoke(tab, info));
        }

        private static BrowserDownload ToInfo(DownloadItem item, string path) => new(
            item.Id, item.Url ?? "", Path.GetFileName(path), path,
            item.TotalBytes, item.ReceivedBytes, item.IsComplete, item.IsCancelled);

        private static string UniquePath(string path)
        {
            if (!File.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path)!;
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
                if (!File.Exists(candidate)) return candidate;
            }
        }
    }
}

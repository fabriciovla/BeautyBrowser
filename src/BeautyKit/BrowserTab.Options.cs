using CefSharp;

namespace BeautyKit;

// Opciones de navegación que valen para todas las pestañas (las fija la configuración de la app).
// Varias se leen desde el hilo de red de Chromium: por eso son campos volátiles.
public sealed partial class BrowserTab
{
    private static volatile bool _sendDoNotTrack;
    private static volatile bool _blockThirdPartyCookies;
    private static volatile bool _blockPopups = true;
    private static volatile bool _askWhereToSave;
    private static volatile string _downloadsDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Carpeta donde se guardan las descargas.</summary>
    public static string DownloadsDirectory
    {
        get => _downloadsDirectory;
        set => _downloadsDirectory = string.IsNullOrWhiteSpace(value) ? _downloadsDirectory : value;
    }

    /// <summary>Preguntar dónde guardar cada archivo (diálogo de "Guardar como").</summary>
    public static bool AskWhereToSave { get => _askWhereToSave; set => _askWhereToSave = value; }

    /// <summary>Bloquear ventanas emergentes que la página abre sola (sin un clic tuyo).</summary>
    public static bool BlockPopups { get => _blockPopups; set => _blockPopups = value; }

    /// <summary>Enviar la señal "No rastrear" (encabezado DNT: 1) en cada pedido.</summary>
    public static bool SendDoNotTrack { get => _sendDoNotTrack; set => _sendDoNotTrack = value; }

    /// <summary>Bloquear cookies de terceros (de sitios distintos al de la página que estás viendo).</summary>
    public static bool BlockThirdPartyCookies { get => _blockThirdPartyCookies; set => _blockThirdPartyCookies = value; }

    /// <summary>Zoom predeterminado de las páginas (%). Se aplica al cargar cada página.</summary>
    public static int DefaultZoomPercent { get; set; } = 100;

    /// <summary>Vuelve esta pestaña al zoom predeterminado (cuando cambia en la configuración).</summary>
    public void ApplyDefaultZoom()
    {
        _zoomLevel = ZoomLevelFor(DefaultZoomPercent);
        Host()?.SetZoomLevel(_zoomLevel);
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ZoomPercent)));
    }

    private static double ZoomLevelFor(int percent) => Math.Log(Math.Max(percent, 25) / 100.0) / Math.Log(1.2);

    // ===== Pedidos: "No rastrear" y cookies de terceros =====

    private sealed class TabRequestHandler : CefSharp.Handler.RequestHandler
    {
        private static readonly TabResourceHandler Resources = new();

        protected override IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser chromiumWebBrowser,
            IBrowser browser, IFrame frame, IRequest request, bool isNavigation, bool isDownload,
            string requestInitiator, ref bool disableDefaultHandling) =>
            _sendDoNotTrack || _blockThirdPartyCookies ? Resources : null;
    }

    private sealed class TabResourceHandler : CefSharp.Handler.ResourceRequestHandler
    {
        private static readonly ThirdPartyCookieFilter CookieFilter = new();

        protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser chromiumWebBrowser, IBrowser browser,
            IFrame frame, IRequest request, IRequestCallback callback)
        {
            if (_sendDoNotTrack) request.SetHeaderByName("DNT", "1", overwrite: true);
            return CefReturnValue.Continue;
        }

        protected override ICookieAccessFilter? GetCookieAccessFilter(IWebBrowser chromiumWebBrowser,
            IBrowser browser, IFrame frame, IRequest request) =>
            _blockThirdPartyCookies ? CookieFilter : null;
    }

    private sealed class ThirdPartyCookieFilter : ICookieAccessFilter
    {
        public bool CanSendCookie(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, Cookie cookie) =>
            IsFirstParty(browser, request);

        public bool CanSaveCookie(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request,
            IResponse response, Cookie cookie) =>
            IsFirstParty(browser, request);

        /// <summary>¿El pedido es del mismo sitio que la página principal de la pestaña?</summary>
        private static bool IsFirstParty(IBrowser browser, IRequest request)
        {
            if (request.ResourceType == ResourceType.MainFrame) return true; // la página en sí
            var topLevel = browser?.MainFrame?.Url;
            if (string.IsNullOrEmpty(topLevel)) return true;
            return Site(request.Url) == Site(topLevel);
        }

        /// <summary>
        /// "Sitio" aproximado (dominio registrable): "a.b.google.com" → "google.com",
        /// "www.mercadolibre.com.ar" → "mercadolibre.com.ar".
        /// </summary>
        private static string Site(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
            var labels = uri.Host.Split('.');
            if (labels.Length <= 2 || uri.HostNameType != UriHostNameType.Dns) return uri.Host;

            // Sufijos de dos partes comunes (com.ar, co.uk, gob.ar…): el sitio son las últimas tres.
            var second = labels[^2];
            var twoPartSuffix = labels[^1].Length == 2 &&
                                second is "com" or "co" or "org" or "net" or "gov" or "gob" or "edu" or "ac" or "or" or "ne";
            var take = twoPartSuffix ? 3 : 2;
            return string.Join('.', labels[^Math.Min(take, labels.Length)..]);
        }
    }
}

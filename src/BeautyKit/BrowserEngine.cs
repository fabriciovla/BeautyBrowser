using CefSharp;
using Microsoft.UI.Dispatching;

namespace BeautyKit;

/// <summary>
/// Punto de entrada al motor (Chromium vía CEF). Hay uno solo por proceso:
/// todas las pestañas comparten el perfil (cookies, caché, sesiones).
/// </summary>
/// <remarks>
/// Chromium dibuja "offscreen" (sin ventanas propias) y corre en el MISMO hilo que la UI
/// ("external message pump"): los frames llegan directo al hilo de UI y BrowserView los muestra.
/// No usamos ventanas hijas porque WinUI 3 se queda con el input de toda su ventana y
/// las ventanas hijas nunca reciben el mouse.
/// </remarks>
public sealed class BrowserEngine : IDisposable
{
    public const string HomeUrl = "https://www.google.com";

    private readonly nint _hostWindow;
    private readonly DispatcherQueue _ui;
    private readonly MessagePump _pump;

    private BrowserEngine(nint hostWindow, DispatcherQueue ui, MessagePump pump)
    {
        _hostWindow = hostWindow;
        _ui = ui;
        _pump = pump;
    }

    public static string DefaultProfileDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BeautyBrowser", "Profiles", "Default");

    /// <summary>Versión de Chromium que trae el motor.</summary>
    public static string ChromiumVersion => Cef.ChromiumVersion;

    /// <summary>
    /// Inicia Chromium. Llamar una sola vez, desde el hilo de UI, antes de crear pestañas.
    /// </summary>
    /// <param name="hostWindow">HWND de la ventana principal: las pestañas se dibujan dentro de ella.</param>
    /// <param name="ui">Cola del hilo de UI: Chromium hace su trabajo ahí.</param>
    /// <param name="hardwareAcceleration">Usar la GPU para dibujar páginas (se decide al iniciar).</param>
    /// <param name="pageLanguages">Idiomas preferidos para las páginas, ej. "es-419,es,en".</param>
    public static BrowserEngine Initialize(nint hostWindow, DispatcherQueue ui, string? profileDirectory = null,
        bool hardwareAcceleration = true, string pageLanguages = "es-419,es,en")
    {
        profileDirectory ??= DefaultProfileDirectory;
        Directory.CreateDirectory(profileDirectory);

        var settings = new EngineSettings
        {
            CachePath = profileDirectory,
            Locale = "es-419",
            AcceptLanguageList = pageLanguages,
            PersistSessionCookies = true,
            MultiThreadedMessageLoop = false,
            ExternalMessagePump = true,
            WindowlessRenderingEnabled = true,
            // Los procesos auxiliares de Chromium son este mismo .exe (ver RunSubprocessIfRequested):
            // usan el .NET que trae la app, así funciona en PCs sin .NET instalado.
            BrowserSubprocessPath = Environment.ProcessPath!,
        };

        if (!hardwareAcceleration)
        {
            settings.CefCommandLineArgs.Add("disable-gpu");
            settings.CefCommandLineArgs.Add("disable-gpu-compositing");
        }

        // Con aceleración por hardware, los frames viajan por la GPU (texturas compartidas) y Chromium dibuja
        // a la frecuencia del monitor. Sin ella, por la CPU a 60 cuadros por segundo.
        BrowserTab.UseGpu = hardwareAcceleration && Gpu.TryInitialize();
        BrowserTab.FrameRate = BrowserTab.UseGpu ? Math.Clamp(DisplayRefreshRate(), 60, 240) : 60;
        Gpu.WriteLog(BrowserTab.FrameRate);

        // Windows despierta los temporizadores cada ~15,6 ms: Chromium pide trabajo cada pocos ms (más a 144 Hz),
        // y con ese redondeo el scroll se traba. Como Chrome, pedimos precisión de 1 ms mientras está abierto.
        TimeBeginPeriod(1);

        var pump = new MessagePump(ui);
        if (!Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: pump))
            throw new InvalidOperationException("No se pudo iniciar Chromium (CEF).");

        pump.Start();
        return new BrowserEngine(hostWindow, ui, pump);
    }

    /// <summary>
    /// Si Chromium lanzó este .exe como proceso auxiliar (llega "--type=renderer", "--type=gpu-process"…),
    /// lo corre y devuelve el código de salida. Si es el arranque normal del navegador, devuelve -1.
    /// Llamar al principio de Main, antes de crear cualquier ventana.
    /// </summary>
    public static int RunSubprocessIfRequested(string[] args)
    {
        if (!args.Any(a => a.StartsWith("--type=", StringComparison.Ordinal))) return -1;

        return CefSharp.BrowserSubprocess.SelfHost.Main(args);
    }

    /// <summary>Pestaña nueva: sin URL abre la página de inicio que elegiste en la configuración.</summary>
    public BrowserTab CreateTab(string? url = null) => new(_hostWindow, _ui, url ?? BrowserTab.DefaultHomePage);

    /// <summary>
    /// Idiomas preferidos para las páginas (encabezado Accept-Language), ej. "es-419,es,en".
    /// Se aplica en el momento a lo que se cargue de ahora en más. Llamar desde el hilo de UI.
    /// </summary>
    public static bool SetPageLanguages(string languages)
    {
        if (!Cef.IsInitialized.GetValueOrDefault()) return false;
        return Cef.GetGlobalRequestContext().SetPreference("intl.accept_languages", languages, out _);
    }

    /// <summary>
    /// Tamaño de letra de las páginas, en vivo para todas las pestañas: el predeterminado (texto sin tamaño
    /// propio) y el mínimo (agranda los textos chicos, que es lo que se nota en la mayoría de los sitios).
    /// Llamar desde el hilo de UI.
    /// </summary>
    public static bool SetFontSizes(int defaultSize, int minimumSize)
    {
        if (!Cef.IsInitialized.GetValueOrDefault()) return false;
        var context = Cef.GetGlobalRequestContext();
        var ok = context.SetPreference("webkit.webprefs.default_font_size", defaultSize, out _);
        ok &= context.SetPreference("webkit.webprefs.minimum_font_size", minimumSize, out _);
        return ok;
    }

    private DevTools.DevToolsBridge? _devToolsBridge;

    /// <summary>
    /// Crea las DevTools de una pestaña para mostrarlas dentro de la app (acopladas), señalando
    /// el elemento en (x, y). La interfaz de DevTools es otra pestaña offscreen: se muestra con un BrowserView.
    /// </summary>
    public DevTools.DevToolsSession OpenDevTools(BrowserTab tab, int x = 0, int y = 0)
    {
        _devToolsBridge ??= new DevTools.DevToolsBridge();
        return new DevTools.DevToolsSession(this, tab, _devToolsBridge, _ui, x, y);
    }

    /// <summary>Apaga Chromium. Llamar desde el hilo de UI después de cerrar todas las pestañas.</summary>
    public void Dispose()
    {
        _devToolsBridge?.Dispose();
        _pump.Stop();
        Gpu.WriteLog(BrowserTab.FrameRate);
        Cef.Shutdown();
        Gpu.Shutdown();
        TimeEndPeriod(1);
    }

    /// <summary>Configuración de Chromium. (No usamos la de CefSharp.OffScreen porque silencia el audio.)</summary>
    private sealed class EngineSettings : CefSettingsBase;

    /// <summary>
    /// Le da tiempo de procesamiento a Chromium desde el hilo de UI: cuando CEF lo pide
    /// (OnScheduleMessagePumpWork) y, por las dudas, con un timer a ~60 Hz.
    /// </summary>
    /// <summary>Frecuencia del monitor principal en Hz (60, 144…).</summary>
    private static int DisplayRefreshRate()
    {
        // DEVMODEW: dmSize en el byte 68, dmDisplayFrequency en el 184; 220 bytes en total.
        var devMode = new byte[220];
        BitConverter.TryWriteBytes(devMode.AsSpan(68), (ushort)devMode.Length);
        return EnumDisplaySettingsW(null, -1 /* ENUM_CURRENT_SETTINGS */, devMode)
            ? Math.Max(1, BitConverter.ToInt32(devMode, 184))
            : 60;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, byte[] devMode);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    private sealed class MessagePump : CefSharp.Handler.BrowserProcessHandler
    {
        private const int MaxIntervalMs = 1000 / 60;

        private readonly DispatcherQueue _ui;
        private readonly DispatcherQueueTimer _timer;
        private readonly Timer _delayTimer;
        private bool _running;
        private bool _inWork;

        public MessagePump(DispatcherQueue ui)
        {
            _ui = ui;
            _timer = ui.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(MaxIntervalMs);
            _timer.Tick += (_, _) => DoWork();
            _delayTimer = new Timer(_ => _ui.TryEnqueue(DispatcherQueuePriority.High, DoWork));
        }

        public void Start()
        {
            _running = true;
            _timer.Start();
        }

        public void Stop()
        {
            _running = false;
            _timer.Stop();
            _delayTimer.Dispose();
        }

        // Lo llama CEF desde cualquier hilo (reemplaza el pedido anterior, como en cefclient).
        protected override void OnScheduleMessagePumpWork(long delay)
        {
            if (!_running) return;
            if (delay <= 0)
            {
                _delayTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _ui.TryEnqueue(DispatcherQueuePriority.High, DoWork);
            }
            else if (delay < MaxIntervalMs)
            {
                _delayTimer.Change((int)delay, Timeout.Infinite);
            }
            // Si el delay es más largo, el timer lo cubre.
        }

        private void DoWork()
        {
            if (!_running || _inWork) return; // DoMessageLoopWork no es reentrante
            _inWork = true;
            try { Cef.DoMessageLoopWork(); }
            finally { _inWork = false; }
        }
    }
}

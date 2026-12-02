using CefSharp;
using Microsoft.UI.Dispatching;

namespace BeautyKit;

/// <summary>
/// Entry point to the engine (Chromium through CEF). There is one per process and every tab shares its profile.
/// </summary>
/// <remarks>
/// Chromium renders offscreen and runs on the UI thread (external message pump), so frames arrive straight on the
/// UI thread. Child windows are not used because WinUI 3 captures input for its whole window and they would never
/// receive the mouse.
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

    public static string ChromiumVersion => Cef.ChromiumVersion;

    /// <summary>Starts Chromium. Call it once, on the UI thread, before creating tabs.</summary>
    /// <param name="hostWindow">The main window; tabs render inside it.</param>
    /// <param name="ui">The UI thread's queue, where Chromium does its work.</param>
    /// <param name="hardwareAcceleration">Render pages on the GPU. Decided at startup.</param>
    /// <param name="pageLanguages">Preferred page languages, such as "en-US,en".</param>
    public static BrowserEngine Initialize(nint hostWindow, DispatcherQueue ui, string? profileDirectory = null,
        bool hardwareAcceleration = true, string? pageLanguages = null)
    {
        profileDirectory ??= DefaultProfileDirectory;
        Directory.CreateDirectory(profileDirectory);

        var settings = new EngineSettings
        {
            CachePath = profileDirectory,
            Locale = L.T("en-US", "es-419"),
            AcceptLanguageList = pageLanguages ?? L.T("en-US,en", "es-419,es,en"),
            PersistSessionCookies = true,
            MultiThreadedMessageLoop = false,
            ExternalMessagePump = true,
            WindowlessRenderingEnabled = true,
            // Opaque white background, like Chrome. Offscreen, Chromium otherwise leaves whatever the page does not
            // paint transparent, which showed up black (chrome://gpu) or as a thin line above YouTube videos.
            BackgroundColor = 0xFFFFFFFF,
            // Chromium's helper processes are this same executable (see RunSubprocessIfRequested), so they use the
            // .NET runtime bundled with the app.
            BrowserSubprocessPath = Environment.ProcessPath!,
            // Chromium switches come only from CefCommandLineArgs below, never from this process's command line. A link
            // from another app arrives in it (as the default browser), and one carrying a quote could otherwise add
            // switches such as --renderer-cmd-prefix, which runs any program.
            CommandLineArgsDisabled = true,
        };

        StartPage.Register(settings); // beauty://newtab

        // Secret of the password manager's messages: render processes inherit it as an environment variable (Chromium
        // does not forward custom switches) and only the main frame's script holds it, so an iframe cannot pass itself
        // off as the top page (see BrowserTab.OnJavascriptMessage).
        Environment.SetEnvironmentVariable(PageTokenVariable, PageToken);

        // Chromium's own popup blocker drops a popup before OnBeforePopup runs, so the browser could neither show the
        // "popup blocked" notice nor let the user allow the site. With it off, TabLifeSpanHandler decides (see
        // BrowserTab.Notices): user-initiated popups open, the rest are blocked and reported.
        settings.CefCommandLineArgs.Add("disable-popup-blocking");
        // TEMP-PERF (never commit)
        if (Environment.GetEnvironmentVariable("BB_CDP") is { } cdp) settings.RemoteDebuggingPort = int.Parse(cdp);

        if (!hardwareAcceleration)
        {
            settings.CefCommandLineArgs.Add("disable-gpu");
            settings.CefCommandLineArgs.Add("disable-gpu-compositing");
        }
        else
        {
            // Pages are rasterized on the CPU (several threads) and composited on the GPU. Chrome rasterizes on the GPU
            // with Skia Graphite, but offscreen CEF cannot hand over Graphite's frames, and the older GPU rasterizer
            // (Ganesh) blocks the GPU's main thread on heavy content: WhatsApp's blurred media previews dropped
            // scrolling to ~60 fps with constant stutter. On the CPU it stays at the monitor's rate (measured on a
            // 200 Hz display: WhatsApp 56-68 -> 198 fps; Wikipedia, YouTube, Reddit and news sites equal or better).
            settings.CefCommandLineArgs.Add("disable-gpu-rasterization");
        }

        if (Environment.GetEnvironmentVariable("BB_GPURASTER") == "1") settings.CefCommandLineArgs.Remove("disable-gpu-rasterization");
        foreach (var f in (Environment.GetEnvironmentVariable("BB_FLAGS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)) // TEMP-PERF
        { var kv = f.Split('=', 2); settings.CefCommandLineArgs[kv[0]] = kv.Length > 1 ? kv[1] : ""; }

        // With hardware acceleration frames travel as shared GPU textures at the monitor's refresh rate; without it
        // they go through the CPU at 60 fps.
        BrowserTab.UseGpu = hardwareAcceleration && Gpu.TryInitialize();
        BrowserTab.FrameRate = BrowserTab.UseGpu ? Math.Clamp(DisplayRefreshRate(), 60, 240) : 60;
        if (int.TryParse(Environment.GetEnvironmentVariable("BB_FPS"), out var fps)) BrowserTab.FrameRate = fps; // TEMP-PERF
        Gpu.WriteLog(BrowserTab.FrameRate);
        BrowserTab.ExternalBeginFrames = BrowserTab.UseGpu && Environment.GetEnvironmentVariable("BB_EBF") == "1"; // TEMP-PERF

        // Windows wakes timers every ~15.6 ms, while Chromium asks for work every few ms (more at 144 Hz) and scrolling
        // stutters with that rounding. Like Chrome, request 1 ms timer resolution while running.
        TimeBeginPeriod(1);

        var pump = new MessagePump(ui);
        if (!Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: pump))
            throw new InvalidOperationException("Could not start Chromium (CEF).");

        pump.Start();
        BrowserTab.StartBeginFrames();
        Blocking.ContentBlocker.Initialize(ui); // loads the saved filter lists and updates them
        return new BrowserEngine(hostWindow, ui, pump);
    }

    // TEMP-PERF: Windows 11 ignores timeBeginPeriod for processes without visible windows (the GPU process) unless
    // they opt out of timer-resolution power throttling.
    private static void HighResTimerInHelper()
    {
        var state = new int[] { 1, 4 /* PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION */, 0 /* StateMask: off */ };
        SetProcessInformation(System.Diagnostics.Process.GetCurrentProcess().Handle, 4 /* ProcessPowerThrottling */, state, 12);
        TimeBeginPeriod(1);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(nint process, int infoClass, int[] info, int size);

    internal const string PageTokenVariable = "BEAUTYBROWSER_PAGE_TOKEN";

    /// <summary>Random per run; shared with the render processes through <see cref="PageTokenVariable"/>.</summary>
    internal static string PageToken { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// When Chromium launched this executable as a helper process ("--type=renderer", "--type=gpu-process"…), runs it
    /// and returns its exit code; returns -1 for a normal browser start. Call it first thing in Main.
    /// </summary>
    public static int RunSubprocessIfRequested(string[] args)
    {
        // Chromium always puts --type first when it starts a helper. Anywhere else it came from somewhere else, such as
        // a link passed on the command line.
        var type = args.Length > 0 && args[0].StartsWith("--type=", StringComparison.Ordinal) ? args[0][7..] : null;
        if (type is null) return -1;

        SuppressCrashDialogs();
        if (Environment.GetEnvironmentVariable("BB_SUBTIMER") == "1") HighResTimerInHelper(); // TEMP-PERF

        // Render processes carry our injector (blocker scriptlets, cosmetic filters and the media detector), which has
        // to act before the site's scripts. This is SelfHost.Main with a render process handler.
        if (type == "renderer")
        {
            try
            {
                var folder = Path.GetDirectoryName(typeof(CefSharp.Core.ObjectFactory).Assembly.Location)!;
                var core = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(
                    Path.Combine(folder, "CefSharp.BrowserSubprocess.Core.dll"));
                var executable = core.GetType("CefSharp.BrowserSubprocess.BrowserSubprocessExecutable", throwOnError: true)!;
                var main = executable.GetMethod("Main", [typeof(IEnumerable<string>), typeof(CefSharp.RenderProcess.IRenderProcessHandler)])!;
                var instance = main.IsStatic ? null : Activator.CreateInstance(executable);
                return (int)main.Invoke(instance, [args, new Blocking.PageInjector(Environment.GetEnvironmentVariable(PageTokenVariable))])!;
            }
            catch (Exception ex)
            {
                Blocking.ContentBlocker.Log("Render process without injector: " + ex.Message);
            }
        }

        return CefSharp.BrowserSubprocess.SelfHost.Main(args);
    }

    /// <summary>A new tab; without a URL it opens the start page chosen in settings.</summary>
    public BrowserTab CreateTab(string? url = null, TabCreation mode = TabCreation.Now, bool isPrivate = false) =>
        new(_hostWindow, _ui, url ?? BrowserTab.DefaultHomePage, mode == TabCreation.Popup ? TabCreation.Now : mode,
            isPrivate ? PrivateContext() : null);

    // The profile of private tabs: with no cache path Chromium keeps it in memory (incognito). One for all of them, as
    // Chrome does, until the last private tab closes.
    private static IRequestContext? _privateContext;
    private static string? _pageLanguages;
    private static (int Default, int Minimum)? _fontSizes;

    private static IRequestContext PrivateContext()
    {
        if (_privateContext is not null) return _privateContext;
        _privateContext = new RequestContext(new RequestContextSettings());
        StartPage.Register(_privateContext);
        if (_pageLanguages is { } languages) _privateContext.SetPreference("intl.accept_languages", languages, out _);
        if (_fontSizes is { } sizes) ApplyFontSizes(_privateContext, sizes.Default, sizes.Minimum);
        return _privateContext;
    }

    /// <summary>The last private tab closed: forget its cookies, cache and storage.</summary>
    public static void ForgetPrivateData() => _privateContext = null;

    /// <summary>
    /// Preferred page languages (Accept-Language), such as "en-US,en". Applies right away to whatever loads next.
    /// Call it on the UI thread.
    /// </summary>
    public static bool SetPageLanguages(string languages)
    {
        if (!Cef.IsInitialized.GetValueOrDefault()) return false;
        _pageLanguages = languages;
        _privateContext?.SetPreference("intl.accept_languages", languages, out _);
        return Cef.GetGlobalRequestContext().SetPreference("intl.accept_languages", languages, out _);
    }

    /// <summary>
    /// Page font sizes, live for every tab: the default (text without its own size) and the minimum, which enlarges
    /// small text and is what most sites notice. Call it on the UI thread.
    /// </summary>
    public static bool SetFontSizes(int defaultSize, int minimumSize)
    {
        if (!Cef.IsInitialized.GetValueOrDefault()) return false;
        _fontSizes = (defaultSize, minimumSize);
        if (_privateContext is not null) ApplyFontSizes(_privateContext, defaultSize, minimumSize);
        return ApplyFontSizes(Cef.GetGlobalRequestContext(), defaultSize, minimumSize);
    }

    private static bool ApplyFontSizes(IRequestContext context, int defaultSize, int minimumSize) =>
        context.SetPreference("webkit.webprefs.default_font_size", defaultSize, out _)
        & context.SetPreference("webkit.webprefs.minimum_font_size", minimumSize, out _);

    private DevTools.DevToolsBridge? _devToolsBridge;

    /// <summary>
    /// Creates DevTools for a tab, shown docked inside the app and pointing at the element at (x, y). The frontend is
    /// another offscreen tab shown with a BrowserView.
    /// </summary>
    public DevTools.DevToolsSession OpenDevTools(BrowserTab tab, int x = 0, int y = 0)
    {
        _devToolsBridge ??= new DevTools.DevToolsBridge();
        return new DevTools.DevToolsSession(this, tab, _devToolsBridge, _ui, x, y);
    }

    /// <summary>Shuts Chromium down. Call it on the UI thread after closing every tab.</summary>
    public void Dispose()
    {
        _devToolsBridge?.Dispose();
        BrowserTab.DisposeLingering();
        _pump.Stop();
        Gpu.WriteLog(BrowserTab.FrameRate);
        Cef.Shutdown();
        Gpu.Shutdown();
        TimeEndPeriod(1);
    }

    /// <summary>Chromium settings. CefSharp.OffScreen's own settings class is not used because it mutes audio.</summary>
    private sealed class EngineSettings : CefSettingsBase;

    /// <summary>
    /// A helper process that dies on a CHECK or breakpoint (0x80000003) would make Windows show "A breakpoint has been
    /// reached" and keep the process alive behind the dialog. Like Chrome, helpers exit silently; the tab reports the crash.
    /// </summary>
    private static void SuppressCrashDialogs()
    {
        const uint SEM_FAILCRITICALERRORS = 0x0001, SEM_NOGPFAULTERRORBOX = 0x0002;
        const uint WER_FAULT_REPORTING_NO_UI = 0x0020;
        try
        {
            SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
            WerSetFlags(WER_FAULT_REPORTING_NO_UI);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int WerSetFlags(uint flags);

    private static int DisplayRefreshRate()
    {
        // DEVMODEW: dmSize at byte 68 and dmDisplayFrequency at byte 184; 220 bytes in total.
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
        private bool _inWork; // TEMP-PERF
        private long _due; // TEMP-PERF
        private long _last, _lastLog; private int _calls, _slow, _gaps; private double _max;

        public MessagePump(DispatcherQueue ui)
        {
            _ui = ui;
            _timer = ui.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(MaxIntervalMs);
            _timer.Tick += (_, _) => DoWork();
            // High priority: every page and video frame comes out of this work, and video stutters if it waits
            // behind the UI.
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

        // CEF calls this from any thread; each call replaces the previous request, as in cefclient.
        protected override void OnScheduleMessagePumpWork(long delay)
        {
            if (!_running) return;
            System.Threading.Interlocked.Exchange(ref _due, System.Diagnostics.Stopwatch.GetTimestamp() + Math.Max(delay, 0) * System.Diagnostics.Stopwatch.Frequency / 1000); // TEMP-PERF
            if (delay <= 0)
            {
                _delayTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _ui.TryEnqueue(DispatcherQueuePriority.High, DoWork);
            }
            else if (delay < MaxIntervalMs)
            {
                _delayTimer.Change((int)delay, Timeout.Infinite);
            }
            // Longer delays are covered by the timer.
        }

        private void DoWork()
        {
            if (!_running || _inWork) return; // DoMessageLoopWork is not reentrant
            _inWork = true;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_last != 0 && (now - _last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency > 20) _gaps++;
            _last = now; _calls++;
            var due = System.Threading.Interlocked.Exchange(ref _due, 0);
            if (due != 0 && now - due > System.Diagnostics.Stopwatch.Frequency * 3 / 1000) FrameLog.Add('Q', ((now - due) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1"));
            try { Cef.DoMessageLoopWork(); }
            finally
            {
                _inWork = false;
                var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - now) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (ms > 10) _slow++;
                if (ms > 3) FrameLog.Add('D', ms.ToString("F1"));
                if (ms > _max) _max = ms;
                if (Environment.TickCount64 - _lastLog > 2000)
                {
                    _lastLog = Environment.TickCount64;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "bb-pump.log"), $"calls={_calls} slow(>10ms)={_slow} gaps(>20ms)={_gaps} maxWork={_max:F1}\n");
                    _calls = _slow = _gaps = 0; _max = 0;
                }
            }
        }
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using BeautyBrowser.Controls;
using BeautyBrowser.Shell;
using BeautyKit;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace BeautyBrowser;

public sealed partial class MainWindow : Window
{
    // Medidas del diseño (ver Theme/Beauty.xaml).
    private const double Frame = 8;
    private const double SidebarWidth = 264;
    private const float SidebarHiddenOffset = -(264 + 32);
    private const double LibraryListEdge = 112 + 320; // riel + lista: a la derecha está la página esmerilada
    private const float LibraryHiddenOffset = -40;        // entra deslizándose apenas desde la izquierda
    private const float ShadowDepth = 32;

    // La sidebar y los botones de Windows se abren cuando el mouse va HACIA el borde y cruza una línea
    // un poquito adentro de la ventana (EdgeMargin), o sale por ese borde. Entrar desde afuera no abre nada.
    private const double EdgeMargin = 6;        // la línea de disparo: en el borde de la ventana (dentro del marco de vidrio)
    private const double OutsideZone = 48;      // margen afuera de arriba/abajo (sidebar) o de los costados (botones)
    private const double StripHeight = 31;      // vidrio visible arriba cuando aparecen los botones de Windows
    private const double DragZoneHeight = 28;   // marco + borde de arriba de la página: arrastra la ventana
    private const int LeaveDelayMs = 350;       // al alejarse
    private const int IdleHideMs = 3000;        // mouse quieto: se esconden solos

    // DevTools acopladas.
    private const double DevToolsMinWidth = 320;
    private const double PageMinWidth = 360;

    private readonly nint _hwnd;
    private readonly BrowserEngine _engine;
    private readonly BrowserShell _shell;
    private readonly DispatcherQueueTimer _hoverTimer;
    private readonly DispatcherQueueTimer _floatingLibraryTimer;

    private bool _sidebarShown;
    private bool _sidebarDocked;
    private bool _libraryShown;
    private bool _captionShown;
    private bool _fullscreen;
    private double _devToolsWidth = 560;

    // Seguimiento del mouse.
    private Point _lastCursor;
    private long _lastMoveAt;
    private long _sidebarHideAt;
    private long _captionHideAt;
    private bool _sidebarArmed = true;  // tras esconderse por inactividad, espera a que el mouse se mueva
    private bool _captionArmed = true;

    public MainWindow()
    {
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        // Lo que Chromium necesita saber ANTES de arrancar (aceleración por hardware, idioma de las páginas).
        // Va antes de InitializeComponent para que BrowserView ya conozca BrowserTab.UseGpu al crearse.
        var database = new Services.DatabaseService();
        var startupSettings = new Services.SettingsService(database);
        _engine = BrowserEngine.Initialize(_hwnd, DispatcherQueue,
            hardwareAcceleration: startupSettings.HardwareAcceleration,
            pageLanguages: startupSettings.PageLanguages);

        InitializeComponent();
        SetupWindowChrome();
        SetupOverlays();

        _shell = new BrowserShell(_engine, DispatcherQueue, database);
        Title = $"BeautyBrowser · Chromium {BrowserEngine.ChromiumVersion}";

        Sidebar.Attach(_shell);
        Sidebar.PaletteRequested += (_, mode) => OpenPalette(mode);
        Sidebar.DockToggled += (_, _) => SetDocked(!_sidebarDocked);
        Sidebar.LibraryRequested += (_, section) => OpenLibrary(section);
        Library.Attach(_shell);
        Library.CloseRequested += (_, _) => CloseLibrary(returnToSidebar: true);
        Palette.Closed += (_, _) => WebView.Focus(FocusState.Programmatic);
        DevToolsSplitter.Dragged += (_, dx) => ResizeDevTools(_devToolsWidth - dx);

        _shell.CurrentTabChanged += (_, _) =>
        {
            WebView.Tab = _shell.CurrentTab;
            RefreshDevTools();
            WatchLoading(_shell.CurrentTab);
        };
        PageArea.SizeChanged += (_, _) => LayoutLoadBar();
        _shell.DevToolsChanged += (_, _) => RefreshDevTools();
        _shell.FullscreenChanged += (_, fullscreen) => SetFullscreen(fullscreen);
        _shell.DownloadStarted += (_, _) => PlayDownloadAnimation();

        // Revisamos dónde está el mouse ~40 veces por segundo (también sobre la página y fuera de la ventana).
        _hoverTimer = DispatcherQueue.CreateTimer();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(25);
        _hoverTimer.Tick += (_, _) => OnHoverTick();
        _hoverTimer.Start();

        _floatingLibraryTimer = DispatcherQueue.CreateTimer();
        _floatingLibraryTimer.IsRepeating = false;
        _floatingLibraryTimer.Interval = TimeSpan.FromSeconds(2.5);
        _floatingLibraryTimer.Tick += (_, _) => HideFloatingLibrary();

        Root.Loaded += (_, _) =>
        {
            // Al iniciar: continuar donde lo dejaste (si así lo elegiste y hay algo guardado) o la página de inicio.
            var restored = _shell.Settings.Startup == Services.StartupMode.RestoreTabs && _shell.TryRestoreSession();
            if (!restored && _shell.CurrentTab is null) _shell.NewTab();
            ApplyLayout();
        };
        Closed += (_, _) => Shutdown();
    }

    /// <summary>Vidrio de Windows, sin barra de título ni botones del sistema.</summary>
    private void SetupWindowChrome()
    {
        SystemBackdrop = MicaController.IsSupported()
            ? new MicaBackdrop { Kind = MicaKind.BaseAlt }
            : new DesktopAcrylicBackdrop();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // Botones de Windows (minimizar/maximizar/cerrar) con fondo transparente: se dibujan encima
        // de la página. Empiezan escondidos; aparecen al acercar el mouse arriba (SetCaptionShown).
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

        AppWindow.Resize(new SizeInt32(1400, 900));
        var icon = Path.Combine(AppContext.BaseDirectory, "BeautyBrowser.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon); // barra de tareas y Alt+Tab
    }

    /// <summary>
    /// La sidebar se mueve con transiciones de composición: la GPU desliza lo ya dibujado,
    /// así el texto y los íconos quedan nítidos (no se "reescalan" durante la animación).
    /// </summary>
    private void SetupOverlays()
    {
        Sidebar.Translation = new Vector3(SidebarHiddenOffset, 0, ShadowDepth);
        Sidebar.Shadow = new ThemeShadow();
        Sidebar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        Sidebar.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };

        Library.Translation = new Vector3(LibraryHiddenOffset, 0, ShadowDepth);
        Library.Shadow = new ThemeShadow();
        Library.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        Library.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(220) };

        // Recorte de la página (GPU): cuando aparecen los botones de Windows, se "esconde" la parte de
        // arriba de la página y se ve el vidrio de la ventana. La página no se mueve ni se achica.
        var pageVisual = ElementCompositionPreview.GetElementVisual(PageArea);
        var radius = new Vector2((float)ContentRadius);
        _pageClip = pageVisual.Compositor.CreateRectangleClip(0, 0, 10_000, 10_000, radius, radius, radius, radius);
        pageVisual.Clip = _pageClip;
        PageArea.SizeChanged += (_, e) =>
        {
            _pageClip.Right = (float)e.NewSize.Width;
            _pageClip.Bottom = (float)e.NewSize.Height;
        };
    }

    private const double ContentRadius = 8; // = BeautyContentCornerRadius
    private RectangleClip _pageClip = null!;

    /// <summary>Anima cuánto de arriba de la página se esconde (0 = nada).</summary>
    private void AnimatePageTopClip(double top)
    {
        var compositor = _pageClip.Compositor;
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1, (float)top, compositor.CreateCubicBezierEasingFunction(new(0.2f, 0.8f), new(0.2f, 1f)));
        animation.Duration = TimeSpan.FromMilliseconds(180);
        _pageClip.StartAnimation(nameof(RectangleClip.Top), animation);
    }

    private void Shutdown()
    {
        _hoverTimer.Stop();
        WebView.Tab = null;
        DevToolsView.Tab = null;
        _shell.Shutdown();
        _engine.Dispose();

        // Reinicio pedido: recién ahora (Chromium ya soltó el perfil) abrimos la app de nuevo.
        if (App.RestartRequested && Environment.ProcessPath is { } exe)
        {
            App.ReleaseSingleInstance(); // si no, la app nueva vería "ya hay uno abierto" y se cerraría
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        }
    }

    // ===== Layout =====

    private double _pageLeft = Frame;

    /// <summary>
    /// Dónde empieza la página: pegada al marco, después de la sidebar fija, o a la derecha de la
    /// biblioteca (así se ve y se usa la página mientras navegás el historial o los spaces).
    /// </summary>
    private void ApplyLayout(bool animate = false)
    {
        if (_fullscreen) return;
        var target = _libraryShown ? LibraryListEdge + Frame
            : _sidebarDocked ? SidebarWidth + Frame
            : Frame;

        Motion.Cancel("page-left");
        if (!animate)
        {
            SetPageLeft(target);
            return;
        }
        var from = _pageLeft;
        Motion.Animate("page-left", TimeSpan.FromMilliseconds(200), t => SetPageLeft(Motion.Lerp(from, target, t)));
    }

    private void SetPageLeft(double left)
    {
        _pageLeft = left;
        PageArea.Margin = new Thickness(left, Frame, Frame, Frame);
        LayoutLoadBar();
    }

    // ===== Loader: barrita en el marco de arriba con el progreso real de carga =====

    private BrowserTab? _loadingTab;
    private double _loadValue;   // 0 a 1, lo que muestra la barra
    private bool _loadVisible;

    private void WatchLoading(BrowserTab? tab)
    {
        if (_loadingTab == tab) return;
        if (_loadingTab is not null) _loadingTab.PropertyChanged -= LoadingTab_PropertyChanged;
        _loadingTab = tab;
        if (tab is not null) tab.PropertyChanged += LoadingTab_PropertyChanged;

        // Otra pestaña: la barra arranca de cero según su estado.
        Motion.Cancel("load-bar");
        Motion.Cancel("load-bar-fade");
        _loadVisible = false;
        _loadValue = 0;
        LoadBar.Opacity = 0;
        LayoutLoadBar();
        UpdateLoadBar();
    }

    private void LoadingTab_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BrowserTab.IsLoading) or nameof(BrowserTab.LoadProgress)) UpdateLoadBar();
    }

    private void UpdateLoadBar()
    {
        var tab = _loadingTab;
        if (tab is null || _fullscreen) return;

        if (tab.IsLoading)
        {
            Motion.Cancel("load-bar-fade");
            if (!_loadVisible || _loadValue >= 1)
            {
                _loadVisible = true;
                _loadValue = 0;
            }
            LoadBar.Opacity = 1;
            AnimateLoadTo(Math.Max(0.08, tab.LoadProgress)); // apenas arranca ya se ve un poquito
        }
        else if (_loadVisible)
        {
            // Terminó: se completa y se desvanece.
            AnimateLoadTo(1, () => Motion.Animate("load-bar-fade", TimeSpan.FromMilliseconds(260),
                t => LoadBar.Opacity = 1 - t,
                completed: () =>
                {
                    _loadVisible = false;
                    _loadValue = 0;
                    LayoutLoadBar();
                }));
        }
    }

    private void AnimateLoadTo(double target, Action? completed = null)
    {
        var from = _loadValue;
        target = Math.Max(target, from); // en una misma carga, la barra nunca retrocede
        Motion.Animate("load-bar", TimeSpan.FromMilliseconds(220), t =>
        {
            _loadValue = Motion.Lerp(from, target, t);
            LayoutLoadBar();
        }, completed: completed);
    }

    private void LayoutLoadBar()
    {
        var inset = 8.0;
        var track = Math.Max(0, PageArea.ActualWidth - inset * 2);
        LoadBar.Margin = new Thickness(_pageLeft + inset, 2.5, 0, 0);
        LoadBar.Width = track * _loadValue;
    }

    /// <summary>
    /// Botones de Windows: aparecen sobre el vidrio de la ventana. La página no se mueve: se esconde
    /// su parte de arriba para que se vea el vidrio detrás de los botones.
    /// Mientras están visibles, toda esa franja de vidrio sirve para arrastrar la ventana.
    /// </summary>
    private void SetCaptionShown(bool shown)
    {
        if (_captionShown == shown) return;
        _captionShown = shown;
        _captionHideAt = 0;
        AppWindow.TitleBar.PreferredHeightOption = shown ? TitleBarHeightOption.Standard : TitleBarHeightOption.Collapsed;
        AnimatePageTopClip(shown ? StripHeight - Frame : 0);
        UpdateDragZone();
    }

    /// <summary>
    /// Zona de arrastre: el marco + el borde de arriba de la página (o toda la franja si está visible).
    /// No pisa la sidebar, para que sus botones sigan respondiendo.
    /// </summary>
    private void UpdateDragZone()
    {
        AppTitleBar.Height = _captionShown ? StripHeight : DragZoneHeight;
        var left = _libraryShown ? LibraryListEdge
            : _sidebarShown || _sidebarDocked ? SidebarWidth
            : 0;
        AppTitleBar.Margin = new Thickness(left, 0, 0, 0);
    }

    // ===== Biblioteca: historial, descargas y ajustes en el mismo costado =====

    /// <summary>
    /// La biblioteca entra desde la izquierda, en el lugar de la sidebar (mismo vidrio, mismo borde).
    /// Se cierra con la flecha, con Esc, al abrir una página del historial o con un clic en la página.
    /// </summary>
    private void OpenLibrary(LibrarySection section)
    {
        if (_fullscreen) _shell.CurrentTab?.ExitFullscreen();
        Library.Show(section);
        if (_libraryShown) return;

        _libraryShown = true;
        Library.IsHitTestVisible = true;
        Library.Opacity = 1;
        Library.Translation = new Vector3(0, 0, ShadowDepth);
        if (!_sidebarDocked) SetSidebarShown(false);
        UpdateDragZone();
        ApplyLayout(animate: true);
    }

    private void CloseLibrary(bool returnToSidebar)
    {
        if (!_libraryShown) return;

        _libraryShown = false;
        Library.IsHitTestVisible = false;
        Library.Opacity = 0;
        Library.Translation = new Vector3(LibraryHiddenOffset, 0, ShadowDepth);
        if (returnToSidebar && !_sidebarDocked)
        {
            _sidebarArmed = true;
            SetSidebarShown(true); // vuelve a las pestañas; se esconde sola si el mouse se aleja
        }
        UpdateDragZone();
        ApplyLayout(animate: true);
        WebView.Focus(FocusState.Programmatic);
    }

    /// <summary>Sidebar flotante: entra deslizándose desde la izquierda, por encima de la página.</summary>
    private void SetSidebarShown(bool shown)
    {
        if (_sidebarShown == shown) return;
        _sidebarShown = shown;
        _sidebarHideAt = 0;
        Sidebar.IsHitTestVisible = shown;
        Sidebar.Opacity = shown ? 1 : 0;
        Sidebar.Translation = new Vector3(shown ? 0 : SidebarHiddenOffset, 0, ShadowDepth);
        UpdateDragZone();
    }

    /// <summary>Sidebar fija: la página se corre a la derecha y la sidebar queda siempre visible.</summary>
    private void SetDocked(bool docked)
    {
        _sidebarDocked = docked;
        Sidebar.IsDocked = docked;
        SetSidebarShown(true);
        UpdateDragZone();
        ApplyLayout();
    }

    // ===== Mouse: abrir al ir hacia el borde, esconder al volver o al quedar quieto =====

    /// <summary>Dónde está el mouse respecto de la ventana (en DIPs, relativo al área de la ventana).</summary>
    private readonly record struct CursorState(
        Point Point,          // puede ser negativo: el mouse está afuera, a la izquierda / arriba
        bool OverWindow,      // está encima de esta ventana
        bool AtScreenLeft,    // tocando el borde izquierdo del monitor (ventana maximizada)
        bool AtScreenTop);    // tocando el borde de arriba del monitor

    private CursorState _previous;

    private void OnHoverTick()
    {
        if (_fullscreen || Root.XamlRoot is null) return;
        if (!TryGetCursor(out var cursor)) return;

        var point = cursor.Point;
        var now = Environment.TickCount64;
        if (Math.Abs(point.X - _lastCursor.X) > 3 || Math.Abs(point.Y - _lastCursor.Y) > 3)
        {
            _lastCursor = point;
            _lastMoveAt = now;
            _sidebarArmed = _captionArmed = true; // al moverse, se pueden volver a mostrar
        }
        var idle = now - _lastMoveAt > IdleHideMs;
        var previous = _previous;
        _previous = cursor;

        UpdateSidebarHover(cursor, previous, idle, now);
        UpdateCaptionHover(cursor, previous, idle, now);
    }

    /// <summary>
    /// ¿El mouse fue HACIA el borde izquierdo y cruzó la línea de disparo (EdgeMargin, un poquito
    /// adentro de la ventana) desde la última lectura? Se calcula sobre el trayecto entre las dos
    /// lecturas, así funciona aunque pase muy rápido o salga de la ventana de un salto.
    /// Entrar desde afuera no cuenta (el trayecto va en la dirección contraria).
    /// </summary>
    private bool ReachedLeftEdge(CursorState now, CursorState before)
    {
        if (!before.OverWindow) return false;
        if (now.AtScreenLeft && !before.AtScreenLeft) return true; // maximizada: borde del monitor

        var (a, b) = (before.Point, now.Point);
        if (!(a.X >= EdgeMargin && b.X < EdgeMargin)) return false;
        var yAtLine = a.Y + (b.Y - a.Y) * ((a.X - EdgeMargin) / (a.X - b.X));
        return yAtLine >= 0 && yAtLine <= Root.ActualHeight;
    }

    /// <summary>Igual que <see cref="ReachedLeftEdge"/>, hacia el borde de arriba.</summary>
    private bool ReachedTopEdge(CursorState now, CursorState before)
    {
        if (!before.OverWindow) return false;
        if (now.AtScreenTop && !before.AtScreenTop) return true;

        var (a, b) = (before.Point, now.Point);
        if (!(a.Y >= EdgeMargin && b.Y < EdgeMargin)) return false;
        var xAtLine = a.X + (b.X - a.X) * ((a.Y - EdgeMargin) / (a.Y - b.Y));
        return xAtLine >= 0 && xAtLine <= Root.ActualWidth;
    }

    private void UpdateSidebarHover(CursorState cursor, CursorState previous, bool idle, long now)
    {
        if (_sidebarDocked || _libraryShown) return;

        if (!_sidebarShown)
        {
            if (_sidebarArmed && !Palette.IsOpen && ReachedLeftEdge(cursor, previous)) SetSidebarShown(true);
            return;
        }

        // Abierta: queda mientras el mouse esté afuera a la izquierda o sobre la sidebar.
        // Se va al volver a la página (más allá de la sidebar), al irse muy arriba/abajo o al quedar quieto.
        var p = cursor.Point;
        var height = Root.ActualHeight;
        var away = p.X > SidebarWidth + 24 || p.Y < -OutsideZone || p.Y > height + OutsideZone;
        if (Sidebar.IsBusy)
        {
            _sidebarHideAt = 0;
        }
        else if (idle)
        {
            SetSidebarShown(false);
            _sidebarArmed = false;
        }
        else if (away)
        {
            if (_sidebarHideAt == 0) _sidebarHideAt = now + LeaveDelayMs;
            else if (now >= _sidebarHideAt) SetSidebarShown(false);
        }
        else
        {
            _sidebarHideAt = 0;
        }
    }

    private void UpdateCaptionHover(CursorState cursor, CursorState previous, bool idle, long now)
    {
        if (!_captionShown)
        {
            if (_captionArmed && ReachedTopEdge(cursor, previous)) SetCaptionShown(true);
            return;
        }

        // Abierta: queda mientras el mouse esté afuera arriba o sobre la franja.
        var p = cursor.Point;
        var width = Root.ActualWidth;
        var onStrip = p.Y <= StripHeight && p.X >= 0 && p.X <= width;
        var away = p.Y > StripHeight + 24 || p.X < -OutsideZone || p.X > width + OutsideZone;
        if (idle && !onStrip)
        {
            SetCaptionShown(false);
            _captionArmed = false;
        }
        else if (away)
        {
            if (_captionHideAt == 0) _captionHideAt = now + LeaveDelayMs;
            else if (now >= _captionHideAt) SetCaptionShown(false);
        }
        else
        {
            _captionHideAt = 0;
        }
    }

    private bool TryGetCursor(out CursorState cursor)
    {
        cursor = default;
        if (!GetCursorPos(out var screen)) return false;

        var under = GetAncestor(WindowFromPoint(screen), GA_ROOT);
        var client = screen;
        ScreenToClient(_hwnd, ref client);

        var scale = Root.XamlRoot?.RasterizationScale ?? 1;
        var point = new Point(client.X / scale, client.Y / scale);
        var overWindow = under == _hwnd &&
                         point.X >= 0 && point.Y >= 0 && point.X <= Root.ActualWidth && point.Y <= Root.ActualHeight;

        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var hasMonitor = GetMonitorInfo(MonitorFromPoint(screen, MONITOR_DEFAULTTONEAREST), ref monitor);

        cursor = new CursorState(
            point, overWindow,
            hasMonitor && screen.X <= monitor.Monitor.Left + 1,
            hasMonitor && screen.Y <= monitor.Monitor.Top + 1);
        return true;
    }

    // ===== DevTools acopladas =====

    private void RefreshDevTools()
    {
        var session = _fullscreen ? null : _shell.CurrentDevTools;
        DevToolsView.Tab = session?.Frontend;

        var visible = session is not null ? Visibility.Visible : Visibility.Collapsed;
        DevToolsPanel.Visibility = visible;
        DevToolsSplitter.Visibility = visible;
        SplitterColumn.Width = new GridLength(session is not null ? DevToolsSplitter.Width : 0);
        if (session is not null) ResizeDevTools(_devToolsWidth);
        else DevToolsColumn.Width = new GridLength(0);
    }

    private void ResizeDevTools(double width)
    {
        var max = Math.Max(DevToolsMinWidth, PageArea.ActualWidth - PageMinWidth);
        _devToolsWidth = Math.Clamp(width, DevToolsMinWidth, max);
        DevToolsColumn.Width = new GridLength(_devToolsWidth);
    }

    private void CloseDevTools_Click(object sender, RoutedEventArgs e)
    {
        if (_shell.CurrentTab is { } tab) _shell.CloseDevTools(tab);
    }

    // ===== Pantalla completa (pedida por la página) =====

    private void SetFullscreen(bool fullscreen)
    {
        if (_fullscreen == fullscreen) return;
        _fullscreen = fullscreen;
        AppWindow.SetPresenter(fullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);

        // En pantalla completa, sin esquinas redondeadas (ni en la página ni en su recorte).
        var radius = new Vector2(fullscreen ? 0 : (float)ContentRadius);
        _pageClip.TopLeftRadius = _pageClip.TopRightRadius = _pageClip.BottomLeftRadius = _pageClip.BottomRightRadius = radius;

        if (fullscreen)
        {
            CloseLibrary(returnToSidebar: false);
            SetCaptionShown(false);
            SetSidebarShown(false);
            Motion.Cancel("page-left"); // que una animación en curso no pise el margen 0
            LoadBar.Opacity = 0;
            PageArea.Margin = new Thickness(0);
            WebView.CornerRadius = new CornerRadius(0);
        }
        else
        {
            WebView.CornerRadius = (CornerRadius)Application.Current.Resources["BeautyContentCornerRadius"];
            if (_sidebarDocked) SetSidebarShown(true);
            ApplyLayout();
            UpdateLoadBar();
        }
        RefreshDevTools();
    }

    // ===== Buscador =====

    private void OpenPalette(PaletteMode mode)
    {
        if (_fullscreen) _shell.CurrentTab?.ExitFullscreen();
        CloseLibrary(returnToSidebar: false);
        if (!_sidebarDocked) SetSidebarShown(false);
        var initial = mode == PaletteMode.Navigate ? _shell.CurrentTab?.Url ?? "" : "";
        Palette.Open(_shell, mode, initial);
    }

    // ===== Descargas: la bolita que vuela a la biblioteca =====

    private void PlayDownloadAnimation()
    {
        if (_fullscreen) return;

        var start = TryGetCursor(out var cursor) && cursor.OverWindow
            ? cursor.Point
            : new Point(Root.ActualWidth / 2, Root.ActualHeight / 2);

        FrameworkElement target;
        Action arrive;
        if (_libraryShown)
        {
            target = Library.DownloadsTarget;
            arrive = Library.PlayDownloadsBounce;
        }
        else if (_sidebarShown || _sidebarDocked)
        {
            target = Sidebar.LibraryTarget;
            arrive = Sidebar.PlayLibraryBounce;
        }
        else
        {
            ShowFloatingLibrary();
            target = FloatingLibrary;
            arrive = BounceFloatingLibrary;
        }

        var end = target.TransformToVisual(Root).TransformPoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
        var control = new Point((start.X + end.X) / 2, Math.Min(start.Y, end.Y) - 140); // arco hacia arriba

        const double size = 38;
        var scale = new ScaleTransform();
        var dot = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = (Brush)Application.Current.Resources["BeautyAccentBrush"],
            BorderBrush = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(2.5),
            RenderTransform = scale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Child = new FontIcon { Glyph = "", FontSize = 15, Foreground = new SolidColorBrush(Colors.White) },
            Shadow = new ThemeShadow(),
            Translation = new Vector3(0, 0, 16),
        };
        EffectsLayer.Children.Add(dot);

        Motion.Animate($"download-{Guid.NewGuid()}", TimeSpan.FromMilliseconds(850), t =>
        {
            var u = 1 - t;
            var x = u * u * start.X + 2 * u * t * control.X + t * t * end.X;
            var y = u * u * start.Y + 2 * u * t * control.Y + t * t * end.Y;
            Canvas.SetLeft(dot, x - size / 2);
            Canvas.SetTop(dot, y - size / 2);

            // Aparece con un "pop", viaja y se achica al llegar.
            var s = t < 0.15 ? Motion.Lerp(0.4, 1, t / 0.15) : Motion.Lerp(1, 0.5, (t - 0.15) / 0.85);
            scale.ScaleX = scale.ScaleY = s;
            dot.Opacity = t > 0.88 ? (1 - t) / 0.12 : 1;
        }, Motion.EaseInOutCubic, () =>
        {
            EffectsLayer.Children.Remove(dot);
            arrive();
        });
    }

    private void ShowFloatingLibrary()
    {
        _floatingLibraryTimer.Stop();
        FloatingLibrary.IsHitTestVisible = true;
        var from = FloatingLibrary.Opacity;
        Motion.Animate("floating-library", TimeSpan.FromMilliseconds(180), t => FloatingLibrary.Opacity = Motion.Lerp(from, 1, t));
    }

    private void BounceFloatingLibrary()
    {
        Motion.Animate("floating-library-bounce", TimeSpan.FromMilliseconds(420),
            t => FloatingLibraryScale.ScaleX = FloatingLibraryScale.ScaleY = 1 + 0.25 * Math.Sin(Math.PI * t),
            ease: t => t);
        _floatingLibraryTimer.Start();
    }

    private void HideFloatingLibrary()
    {
        _floatingLibraryTimer.Stop();
        FloatingLibrary.IsHitTestVisible = false;
        var from = FloatingLibrary.Opacity;
        Motion.Animate("floating-library", TimeSpan.FromMilliseconds(250), t => FloatingLibrary.Opacity = Motion.Lerp(from, 0, t));
    }

    /// <summary>El botón flotante lleva directo a las descargas, en el costado.</summary>
    private void FloatingLibrary_Click(object sender, RoutedEventArgs e)
    {
        HideFloatingLibrary();
        OpenLibrary(LibrarySection.Downloads);
    }

    // ===== Atajos de teclado (funcionan también con el foco en la página) =====

    private void NewTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OpenPalette(PaletteMode.NewTab);
    }

    private void CloseTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_shell.CurrentTab is { } tab) _shell.CloseTab(tab);
    }

    private void FocusAddress_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OpenPalette(PaletteMode.Navigate);
    }

    private void History_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_libraryShown && Library.Section == LibrarySection.History) CloseLibrary(returnToSidebar: false);
        else OpenLibrary(LibrarySection.History);
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_libraryShown) return; // sin biblioteca abierta, Esc le llega a la página
        args.Handled = true;
        CloseLibrary(returnToSidebar: true);
    }

    private void Reload_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _shell.CurrentTab?.Reload();
    }

    private void DevTools_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _shell.ToggleDevTools();
    }

    private void NextTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _shell.SelectRelativeTab(+1);
    }

    private void PreviousTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _shell.SelectRelativeTab(-1);
    }

    private void TabNumber_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _shell.SelectTabNumber(sender.Key - Windows.System.VirtualKey.Number0);
    }

    // ===== Win32 =====

    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ScreenToClient(nint hWnd, ref NativePoint point);

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(NativePoint point);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hWnd, uint flags);

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(NativePoint point, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}

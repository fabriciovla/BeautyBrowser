using System.Collections.ObjectModel;
using System.ComponentModel;
using BeautyBrowser.Services;
using BeautyKit;
using BeautyKit.DevTools;
using Microsoft.UI.Dispatching;

namespace BeautyBrowser.Shell;

/// <summary>
/// El "cerebro" del navegador: spaces, pestañas, favoritos, historial y descargas.
/// La UI (ventana, sidebar, buscador) solo lee este estado y llama a sus métodos.
/// </summary>
public sealed class BrowserShell
{
    private readonly BrowserEngine _engine;

    public BrowserShell(BrowserEngine engine, DispatcherQueue ui, DatabaseService? database = null)
    {
        _engine = engine;
        Database = database ?? new DatabaseService();
        History = new HistoryService(ui, Database);
        Settings = new SettingsService(Database);

        CurrentSpace = new Space("Space");
        Spaces.Add(CurrentSpace);

        // Sesión: cualquier cambio de pestañas/spaces se guarda (con un respiro, no en cada letra).
        _sessionTimer = ui.CreateTimer();
        _sessionTimer.Interval = TimeSpan.FromSeconds(1.5);
        _sessionTimer.IsRepeating = false;
        _sessionTimer.Tick += (_, _) => SaveSession();
        TrackSpace(CurrentSpace);
        Spaces.CollectionChanged += (_, e) =>
        {
            foreach (var space in e.NewItems?.OfType<Space>() ?? []) TrackSpace(space);
            ScheduleSessionSave();
        };
        CurrentTabChanged += (_, _) => ScheduleSessionSave();
        CurrentSpaceChanged += (_, _) => ScheduleSessionSave();
        SpaceRenamed += (_, _) => ScheduleSessionSave();
    }

    public ObservableCollection<Space> Spaces { get; } = [];
    public Space CurrentSpace { get; private set; }
    public BrowserTab? CurrentTab => CurrentSpace.ActiveTab;

    public DatabaseService Database { get; }
    public HistoryService History { get; }
    public SettingsService Settings { get; }
    public FavoritesService Favorites { get; } = new();
    public DownloadsService Downloads { get; } = new();

    /// <summary>Cambió la pestaña visible (por selección, cierre o cambio de space).</summary>
    public event EventHandler? CurrentTabChanged;

    /// <summary>Cambió el space actual (la sidebar muestra otra lista de pestañas).</summary>
    public event EventHandler? CurrentSpaceChanged;

    /// <summary>La pestaña visible entró o salió de pantalla completa.</summary>
    public event EventHandler<bool>? FullscreenChanged;

    /// <summary>Empezó una descarga (para la animación hacia la biblioteca).</summary>
    public event EventHandler<DownloadEntry>? DownloadStarted;

    /// <summary>Se abrieron o cerraron las DevTools de alguna pestaña.</summary>
    public event EventHandler? DevToolsChanged;

    // ===== DevTools (acopladas dentro de la ventana) =====

    private readonly Dictionary<BrowserTab, DevToolsSession> _devTools = [];

    /// <summary>DevTools de la pestaña visible, si están abiertas.</summary>
    public DevToolsSession? CurrentDevTools =>
        CurrentTab is { } tab && _devTools.TryGetValue(tab, out var session) ? session : null;

    /// <summary>Abre las DevTools de la pestaña (o, si ya están abiertas, señala el elemento en x, y).</summary>
    public void OpenDevTools(BrowserTab tab, int x = 0, int y = 0)
    {
        if (_devTools.TryGetValue(tab, out var existing))
        {
            existing.InspectAt(x, y);
            return;
        }

        var session = _engine.OpenDevTools(tab, x, y);
        session.Frontend.NewTabRequested += (_, url) => NewTab(url); // links dentro de DevTools
        _devTools[tab] = session;
        DevToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CloseDevTools(BrowserTab tab)
    {
        if (!_devTools.Remove(tab, out var session)) return;
        DevToolsChanged?.Invoke(this, EventArgs.Empty);
        session.Dispose();
    }

    public void ToggleDevTools()
    {
        if (CurrentTab is not { } tab) return;
        if (_devTools.ContainsKey(tab)) CloseDevTools(tab);
        else OpenDevTools(tab);
    }

    // ===== Pestañas =====

    public BrowserTab NewTab(string? url = null, bool activate = true)
    {
        var tab = _engine.CreateTab(url);
        Wire(tab);

        // Las pestañas nuevas van arriba de la lista, como en Arc.
        CurrentSpace.Tabs.Insert(0, tab);
        if (activate || CurrentSpace.ActiveTab is null) SelectTab(tab);
        return tab;
    }

    public void SelectTab(BrowserTab tab)
    {
        var space = Spaces.FirstOrDefault(s => s.Tabs.Contains(tab));
        if (space is null) return;

        var previous = CurrentTab;
        if (space != CurrentSpace)
        {
            CurrentSpace = space;
            CurrentSpaceChanged?.Invoke(this, EventArgs.Empty);
        }

        if (previous == tab && space.ActiveTab == tab) return;
        if (previous is { IsFullscreen: true }) previous.ExitFullscreen();
        space.ActiveTab = tab;
        CurrentTabChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>La pestaña siguiente (+1) o anterior (-1) del space actual, dando la vuelta (Ctrl+Tab).</summary>
    public void SelectRelativeTab(int delta)
    {
        var tabs = CurrentSpace.Tabs;
        if (tabs.Count < 2) return;
        var index = CurrentTab is { } tab ? tabs.IndexOf(tab) : 0;
        SelectTab(tabs[((index + delta) % tabs.Count + tabs.Count) % tabs.Count]);
    }

    /// <summary>Ctrl+1…8: la pestaña N del space actual. Ctrl+9: la última, como en Chrome.</summary>
    public void SelectTabNumber(int number)
    {
        var tabs = CurrentSpace.Tabs;
        if (tabs.Count == 0) return;
        SelectTab(number >= 9 ? tabs[^1] : tabs[Math.Min(number, tabs.Count) - 1]);
    }

    public void CloseTab(BrowserTab tab)
    {
        if (IsFavoriteTab(tab))
        {
            CloseFavoriteTab(tab);
            return;
        }

        var space = Spaces.FirstOrDefault(s => s.Tabs.Contains(tab));
        if (space is null) return;

        var index = space.Tabs.IndexOf(tab);
        var wasActive = space.ActiveTab == tab;
        space.Tabs.RemoveAt(index);
        if (wasActive) space.ActiveTab = null;

        if (space.Tabs.Count == 0)
        {
            if (space == CurrentSpace) NewTab();
        }
        else if (wasActive)
        {
            var next = space.Tabs[Math.Min(index, space.Tabs.Count - 1)];
            if (space == CurrentSpace) SelectTab(next);
            else space.ActiveTab = next;
        }

        if (wasActive && space == CurrentSpace) CurrentTabChanged?.Invoke(this, EventArgs.Empty);
        CloseDevTools(tab);
        tab.Dispose();
    }

    public void DuplicateTab(BrowserTab tab) => NewTab(tab.Url);

    /// <summary>"Limpiar": cierra todas las pestañas del space salvo la que estás viendo.</summary>
    public void ClearSpace()
    {
        foreach (var tab in CurrentSpace.Tabs.Where(t => t != CurrentTab).ToList())
            CloseTab(tab);
    }

    /// <summary>Navega en la pestaña actual, o abre una nueva.</summary>
    public void Open(string input, bool inNewTab)
    {
        if (inNewTab || CurrentTab is null) NewTab(BrowserTab.InputToUrl(input));
        else CurrentTab.Navigate(input);
    }

    // ===== Spaces =====

    public void AddSpace()
    {
        var space = new Space($"Space {Spaces.Count + 1}");
        Spaces.Add(space);
        SwitchSpace(space);
    }

    public void SwitchSpace(Space space)
    {
        if (space == CurrentSpace) return;
        if (CurrentTab is { IsFullscreen: true } current) current.ExitFullscreen();

        CurrentSpace = space;
        CurrentSpaceChanged?.Invoke(this, EventArgs.Empty);

        if (space.Tabs.Count == 0) NewTab();
        else CurrentTabChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Cambió el nombre de algún space (la lista de spaces avisa sola altas y bajas).</summary>
    public event EventHandler? SpaceRenamed;

    public void RenameSpace(Space space, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == space.Name) return;
        space.Name = name;
        SpaceRenamed?.Invoke(this, EventArgs.Empty);
        if (space == CurrentSpace) CurrentSpaceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Borra un space y cierra sus pestañas. Siempre queda al menos uno.</summary>
    public void RemoveSpace(Space space)
    {
        if (Spaces.Count <= 1 || !Spaces.Contains(space)) return;
        if (space == CurrentSpace) SwitchSpace(Spaces.First(s => s != space));

        foreach (var tab in space.Tabs.ToList())
        {
            CloseDevTools(tab);
            tab.Dispose();
        }
        space.Tabs.Clear();
        space.ActiveTab = null;
        Spaces.Remove(space);
    }

    /// <summary>El zoom predeterminado cambió: lo aplicamos a todas las pestañas abiertas.</summary>
    public void ApplyDefaultZoom()
    {
        foreach (var tab in Spaces.SelectMany(s => s.Tabs).Concat(_favoriteTabs.Values)) tab.ApplyDefaultZoom();
    }

    // ===== Favoritos =====

    // Como en Arc, cada favorito tiene su propia pestaña: vive en el cuadradito, no en la lista de
    // pestañas. Se crea la primera vez que lo tocás y después queda abierta donde la dejaste.
    private readonly Dictionary<FavoriteSite, BrowserTab> _favoriteTabs = [];

    /// <summary>La pestaña del favorito, si ya se abrió.</summary>
    public BrowserTab? FavoriteTabOf(FavoriteSite site) => _favoriteTabs.GetValueOrDefault(site);

    public bool IsFavoriteTab(BrowserTab tab) => _favoriteTabs.ContainsValue(tab);

    /// <summary>Muestra el favorito en su propia pestaña (sin agregar nada a la lista).</summary>
    public void OpenFavorite(FavoriteSite site)
    {
        if (!_favoriteTabs.TryGetValue(site, out var tab))
        {
            tab = _engine.CreateTab(site.Url);
            Wire(tab);
            _favoriteTabs[site] = tab;
        }
        Show(tab);
    }

    /// <summary>"Agregar a favoritos": la pestaña pasa de la lista al cuadradito, tal como está.</summary>
    public void Pin(BrowserTab tab)
    {
        if (IsFavoriteTab(tab) || Favorites.Add(tab.Url, tab.Title, tab.FaviconUrl) is not { } site) return;
        _favoriteTabs[site] = tab;
        var space = Spaces.FirstOrDefault(s => s.Tabs.Contains(tab));
        space?.Tabs.Remove(tab); // sigue siendo la activa: solo deja de estar en la lista
        if (tab == CurrentTab) CurrentTabChanged?.Invoke(this, EventArgs.Empty); // resalta su cuadradito
    }

    /// <summary>"Quitar de favoritos": si su pestaña estaba abierta, vuelve a la lista.</summary>
    public void Unpin(string url)
    {
        foreach (var site in Favorites.Items.Where(f => FavoritesService.SameSite(f.Url, url)).ToList())
        {
            if (_favoriteTabs.Remove(site, out var tab))
            {
                var space = Spaces.FirstOrDefault(s => s.ActiveTab == tab) ?? CurrentSpace;
                space.Tabs.Insert(0, tab);
                if (space == CurrentSpace && CurrentTab == tab) CurrentTabChanged?.Invoke(this, EventArgs.Empty);
            }
            Favorites.Items.Remove(site);
        }
    }

    /// <summary>Muestra una pestaña que no está en la lista (la de un favorito).</summary>
    private void Show(BrowserTab tab)
    {
        if (CurrentTab == tab) return;
        if (CurrentTab is { IsFullscreen: true } previous) previous.ExitFullscreen();
        CurrentSpace.ActiveTab = tab;
        CurrentTabChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Ctrl+W sobre un favorito: cierra su pestaña (el cuadradito queda) y vuelve a la lista.</summary>
    private void CloseFavoriteTab(BrowserTab tab)
    {
        var site = _favoriteTabs.First(p => p.Value == tab).Key;
        _favoriteTabs.Remove(site);
        foreach (var space in Spaces.Where(s => s.ActiveTab == tab))
            space.ActiveTab = space.Tabs.FirstOrDefault();

        if (CurrentSpace.ActiveTab is null) NewTab();
        else CurrentTabChanged?.Invoke(this, EventArgs.Empty);
        CloseDevTools(tab);
        tab.Dispose();
    }

    // ===== Apagado =====

    public void Shutdown()
    {
        SaveSession(); // antes de cerrar las pestañas: así se puede "continuar donde lo dejaste"
        foreach (var session in _devTools.Values.ToList()) session.Dispose();
        _devTools.Clear();
        foreach (var tab in Spaces.SelectMany(s => s.Tabs).Concat(_favoriteTabs.Values).ToList()) tab.Dispose();
        _favoriteTabs.Clear();
        History.Flush();
        Downloads.Save();
    }

    // ===== Sesión: "continuar donde lo dejaste" =====

    private const string SessionFile = "session.json";
    private readonly DispatcherQueueTimer _sessionTimer;
    private bool _restoring;

    public sealed class SessionData
    {
        public int CurrentSpace { get; set; }
        public List<SpaceData> Spaces { get; set; } = [];
    }

    public sealed class SpaceData
    {
        public string Name { get; set; } = "";
        public List<string> Tabs { get; set; } = [];
        public int Active { get; set; }
    }

    /// <summary>
    /// Vuelve a abrir los spaces y pestañas de la última vez. Devuelve false si no había nada guardado.
    /// </summary>
    public bool TryRestoreSession()
    {
        var data = JsonStore.Load<SessionData>(SessionFile);
        if (data.Spaces.Count == 0 || data.Spaces.All(sp => sp.Tabs.Count == 0)) return false;

        _restoring = true;
        Spaces.Clear();
        foreach (var saved in data.Spaces)
        {
            var space = new Space(string.IsNullOrWhiteSpace(saved.Name) ? $"Space {Spaces.Count + 1}" : saved.Name);
            foreach (var url in saved.Tabs.Where(u => !string.IsNullOrWhiteSpace(u)))
            {
                var tab = _engine.CreateTab(url);
                Wire(tab);
                space.Tabs.Add(tab);
            }
            if (space.Tabs.Count > 0) space.ActiveTab = space.Tabs[Math.Clamp(saved.Active, 0, space.Tabs.Count - 1)];
            Spaces.Add(space);
        }
        CurrentSpace = Spaces[Math.Clamp(data.CurrentSpace, 0, Spaces.Count - 1)];
        _restoring = false;

        CurrentSpaceChanged?.Invoke(this, EventArgs.Empty);
        if (CurrentSpace.Tabs.Count == 0) NewTab();
        else CurrentTabChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void TrackSpace(Space space) => space.Tabs.CollectionChanged += (_, _) => ScheduleSessionSave();

    private void ScheduleSessionSave()
    {
        if (_restoring) return;
        _sessionTimer.Stop();
        _sessionTimer.Start();
    }

    private void SaveSession()
    {
        _sessionTimer.Stop();
        JsonStore.Save(SessionFile, new SessionData
        {
            CurrentSpace = Math.Max(0, Spaces.IndexOf(CurrentSpace)),
            Spaces = Spaces.Select(space => new SpaceData
            {
                Name = space.Name,
                Tabs = space.Tabs.Select(t => t.Url).ToList(),
                Active = space.ActiveTab is null ? 0 : Math.Max(0, space.Tabs.IndexOf(space.ActiveTab)),
            }).ToList(),
        });
    }

    // ===== Internos =====

    private void Wire(BrowserTab tab)
    {
        tab.NewTabRequested += (_, url) => NewTab(url);
        tab.FullscreenChanged += (_, fullscreen) => { if (tab == CurrentTab) FullscreenChanged?.Invoke(this, fullscreen); };
        tab.DownloadStarted += (_, download) => DownloadStarted?.Invoke(this, Downloads.Start(download));
        tab.DownloadUpdated += (_, download) => Downloads.Update(download);
        tab.InspectRequested += (_, point) => OpenDevTools(tab, point.X, point.Y);
        tab.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(BrowserTab.Url):
                    History.Visit(tab.Url);
                    ScheduleSessionSave();
                    break;
                case nameof(BrowserTab.Title):
                case nameof(BrowserTab.FaviconUrl):
                    History.Describe(tab.Url, tab.Title, tab.FaviconUrl);
                    break;
            }
        };
    }
}

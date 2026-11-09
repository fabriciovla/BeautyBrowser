using Point = Windows.Foundation.Point;
using System.ComponentModel;
using System.Diagnostics;
using BeautyBrowser.Services;
using BeautyBrowser.Shell;
using BeautyKit;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;

namespace BeautyBrowser.Controls;

/// <summary>
/// La sidebar: navegación, URL, favoritos, pestañas del space y biblioteca.
/// Solo muestra el estado de <see cref="BrowserShell"/> y le pide acciones.
/// </summary>
public sealed partial class Sidebar : UserControl
{
    private BrowserShell? _shell;
    private BrowserTab? _watchedTab;
    private bool _syncingSelection;
    private int _openFlyouts;

    public Sidebar()
    {
        InitializeComponent();
        TrackFlyout(SiteFlyout);
    }

    /// <summary>Pide abrir el buscador (Ctrl+T / Ctrl+L).</summary>
    public event EventHandler<PaletteMode>? PaletteRequested;

    /// <summary>Pide abrir la biblioteca (historial, descargas, ajustes) en este costado.</summary>
    public event EventHandler<LibrarySection>? LibraryRequested;

    /// <summary>El usuario quiere fijar o soltar la sidebar.</summary>
    public event EventHandler? DockToggled;

    /// <summary>Hay un menú o flyout abierto: la ventana no debe esconder la sidebar.</summary>
    public bool IsBusy => _openFlyouts > 0 || _favoriteDrag is { Moving: true };

    /// <summary>Destino de la animación de descarga.</summary>
    public FrameworkElement LibraryTarget => LibraryButton;

    public bool IsDocked
    {
        set
        {
            DockIcon.Glyph = value ? "" : "";
            ToolTipService.SetToolTip(DockButton, value ? "Soltar barra lateral" : "Fijar barra lateral");
        }
    }

    public void Attach(BrowserShell shell)
    {
        _shell = shell;

        shell.Favorites.Items.CollectionChanged += (_, _) => BuildFavorites();
        BuildFavorites();

        shell.CurrentSpaceChanged += (_, _) => RefreshSpace();
        shell.CurrentTabChanged += (_, _) => RefreshCurrentTab();
        shell.Spaces.CollectionChanged += (_, _) => RefreshDots();

        RefreshSpace();
        RefreshCurrentTab();
    }

    /// <summary>"Rebote" de la carpetita cuando llega una descarga.</summary>
    public void PlayLibraryBounce()
    {
        LibraryIcon.Foreground = (Brush)Application.Current.Resources["BeautyAccentBrush"];
        Motion.Animate("library-bounce", TimeSpan.FromMilliseconds(420),
            t => LibraryScale.ScaleX = LibraryScale.ScaleY = 1 + 0.32 * Math.Sin(Math.PI * t),
            ease: t => t,
            completed: () => LibraryIcon.ClearValue(FontIcon.ForegroundProperty));
    }

    // ===== Estado =====

    private void RefreshSpace()
    {
        if (_shell is null) return;
        SpaceName.Text = _shell.CurrentSpace.Name;
        _indicatorSnapNext = true; // otro space: la tarjeta aparece en su lugar, sin viajar
        TabList.ItemsSource = _shell.CurrentSpace.Tabs;
        RefreshDots();
        RefreshCurrentTab();
    }

    private void RefreshCurrentTab()
    {
        if (_shell is null) return;

        // La pestaña de un favorito no está en la lista: entonces no queda ninguna marcada.
        _syncingSelection = true;
        TabList.SelectedItem = _shell.CurrentTab is { } current && _shell.CurrentSpace.Tabs.Contains(current) ? current : null;
        _syncingSelection = false;
        PlaceTabIndicator(animate: true);

        if (_watchedTab is not null) _watchedTab.PropertyChanged -= WatchedTab_PropertyChanged;
        _watchedTab = _shell.CurrentTab;
        if (_watchedTab is not null) _watchedTab.PropertyChanged += WatchedTab_PropertyChanged;
        RefreshNavigation();
        RefreshActiveFavorite();
    }

    private void WatchedTab_PropertyChanged(object? sender, PropertyChangedEventArgs e) => RefreshNavigation();

    private void RefreshNavigation()
    {
        var tab = _watchedTab;
        BackButton.IsEnabled = tab?.CanGoBack ?? false;
        ForwardButton.IsEnabled = tab?.CanGoForward ?? false;
        UrlText.Text = ShortUrl(tab?.Url);
    }

    private void RefreshDots()
    {
        if (_shell is null) return;
        SpaceDots.Children.Clear();
        foreach (var space in _shell.Spaces)
        {
            var current = space == _shell.CurrentSpace;
            var dot = new Button
            {
                Style = (Style)Application.Current.Resources["BeautyIconButton"],
                Padding = new Thickness(6),
                Content = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Fill = (Brush)Application.Current.Resources[current ? "BeautyTextBrush" : "BeautyDividerBrush"],
                },
            };
            ToolTipService.SetToolTip(dot, space.Name);
            dot.Click += (_, _) => _shell.SwitchSpace(space);
            SpaceDots.Children.Add(dot);
        }
    }


    /// <summary>"https://www.google.com/search?q=x" → "google.com".</summary>
    private static string ShortUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.Host.Replace("www.", "")
            : url ?? "";

    private void TrackFlyout(FlyoutBase flyout)
    {
        flyout.Opened += (_, _) => _openFlyouts++;
        flyout.Closed += (_, _) => _openFlyouts = Math.Max(0, _openFlyouts - 1);
    }

    private void ShowMenu(MenuFlyout menu, FrameworkElement target, RightTappedRoutedEventArgs e)
    {
        TrackFlyout(menu);
        menu.ShowAt(target, e.GetPosition(target));
        e.Handled = true;
    }

    // ===== Navegación =====

    private void Back_Click(object sender, RoutedEventArgs e) => _shell?.CurrentTab?.GoBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => _shell?.CurrentTab?.GoForward();
    private void Reload_Click(object sender, RoutedEventArgs e) => _shell?.CurrentTab?.Reload();
    private void Url_Click(object sender, RoutedEventArgs e) => PaletteRequested?.Invoke(this, PaletteMode.Navigate);
    private void NewTab_Click(object sender, RoutedEventArgs e) => PaletteRequested?.Invoke(this, PaletteMode.NewTab);
    private void Dock_Click(object sender, RoutedEventArgs e) => DockToggled?.Invoke(this, EventArgs.Empty);

    private async void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_shell?.CurrentTab is not { } tab) return;
        var package = new DataPackage();
        package.SetText(tab.Url);
        Clipboard.SetContent(package);

        CopyLinkIcon.Glyph = ""; // ✓ por un momento
        await Task.Delay(1200);
        CopyLinkIcon.Glyph = "";
    }

    // ===== Zoom =====

    private void SiteFlyout_Opening(object sender, object e) => RefreshZoom();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) { _shell?.CurrentTab?.ZoomIn(); RefreshZoom(); }
    private void ZoomOut_Click(object sender, RoutedEventArgs e) { _shell?.CurrentTab?.ZoomOut(); RefreshZoom(); }
    private void ZoomReset_Click(object sender, RoutedEventArgs e) { _shell?.CurrentTab?.ResetZoom(); RefreshZoom(); }
    private void RefreshZoom() => ZoomText.Text = $"{_shell?.CurrentTab?.ZoomPercent ?? 100} %";

    // ===== Favoritos =====

    private const double FavoriteHeight = 44;
    private const double FavoriteGap = 8;
    private const int FavoriteColumns = 6;   // grilla de 6: un cuadrado ocupa 2 (tres por fila), 3 (dos por fila) o 6
    private const double DragThreshold = 6;

    private readonly List<(FavoriteSite Site, Border Tile)> _favoriteTiles = [];
    private FavoriteDrag? _favoriteDrag;

    private sealed class FavoriteDrag
    {
        public required FavoriteSite Site;
        public required Border Tile;
        public required CompositeTransform Transform;
        public required Point Start;        // donde se apretó, en coordenadas de la grilla
        public required Point StartOrigin;  // esquina del lugar donde estaba al empezar
        public required List<FavoriteSite> Order;
        public bool Moving;
    }

    /// <summary>
    /// Lugar de cada favorito: filas de tres (de dos si son cuatro) y la última fila, si queda incompleta,
    /// se reparte el ancho: con dos favoritos, cada uno ocupa la mitad; con uno, todo.
    /// </summary>
    private static (int Row, int Column, int Span) FavoriteSlot(int index, int count)
    {
        var perRow = count == 4 ? 2 : 3;
        var row = index / perRow;
        var inRow = row < count / perRow ? perRow : count % perRow;
        var span = FavoriteColumns / inRow;
        return (row, index % perRow * span, span);
    }

    /// <summary>Arma los cuadrados de favoritos (solo el favicon). Se rehace solo si cambia la lista.</summary>
    private void BuildFavorites()
    {
        if (_shell is null) return;
        _favoriteDrag = null;
        FavoritesGrid.Children.Clear();
        _favoriteTiles.Clear();
        if (FavoritesGrid.ColumnDefinitions.Count != FavoriteColumns)
        {
            FavoritesGrid.ColumnDefinitions.Clear();
            for (var i = 0; i < FavoriteColumns; i++) FavoritesGrid.ColumnDefinitions.Add(new ColumnDefinition());
        }

        foreach (var site in _shell.Favorites.Items)
        {
            var tile = FavoriteTile(site);
            FavoritesGrid.Children.Add(tile);
            _favoriteTiles.Add((site, tile));
        }
        PlaceFavorites(_shell.Favorites.Items.ToList());
        FavoritesGrid.Visibility = _favoriteTiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshActiveFavorite();
    }

    private void PlaceFavorites(List<FavoriteSite> order)
    {
        var rows = order.Count == 0 ? 0 : FavoriteSlot(order.Count - 1, order.Count).Row + 1;
        while (FavoritesGrid.RowDefinitions.Count < rows) FavoritesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(FavoriteHeight) });
        while (FavoritesGrid.RowDefinitions.Count > rows) FavoritesGrid.RowDefinitions.RemoveAt(FavoritesGrid.RowDefinitions.Count - 1);

        foreach (var (site, tile) in _favoriteTiles)
        {
            var (row, column, span) = FavoriteSlot(order.IndexOf(site), order.Count);
            Grid.SetRow(tile, row);
            Grid.SetColumn(tile, column);
            Grid.SetColumnSpan(tile, span);
        }
    }

    /// <summary>Esquina superior izquierda y centro de un lugar, calculados (la grilla todavía no se reacomodó).</summary>
    private (Point Origin, Point Center) SlotGeometry(int index, int count)
    {
        var cell = (FavoritesGrid.ActualWidth - FavoriteGap * (FavoriteColumns - 1)) / FavoriteColumns;
        var (row, column, span) = FavoriteSlot(index, count);
        var origin = new Point(column * (cell + FavoriteGap), row * (FavoriteHeight + FavoriteGap));
        var width = span * cell + (span - 1) * FavoriteGap;
        return (origin, new Point(origin.X + width / 2, origin.Y + FavoriteHeight / 2));
    }

    private Border FavoriteTile(FavoriteSite site)
    {
        FrameworkElement icon = site.Icon is { } source
            ? new Image { Source = source, Width = 20, Height = 20 }
            : new FontIcon { Glyph = "\uE774", FontSize = 16, Foreground = TileBrush("BeautyTextSecondaryBrush") };
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;

        var transform = new CompositeTransform();
        var tile = new Border
        {
            Height = FavoriteHeight,
            CornerRadius = (CornerRadius)Application.Current.Resources["BeautyItemCornerRadius"],
            Background = TileBrush("BeautyTileBrush"),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = transform,
            Child = icon,
        };
        var name = string.IsNullOrWhiteSpace(site.Title) ? site.Host : site.Title;
        ToolTipService.SetToolTip(tile, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, name);

        var hovered = false;
        void Paint() => tile.Background = TileBrush(IsActive(site) ? "BeautyTileActiveBrush"
            : hovered ? "BeautyTileHoverBrush" : "BeautyTileBrush");
        void Press(bool down) => transform.ScaleX = transform.ScaleY = down ? 0.95 : 1;

        tile.PointerEntered += (_, _) => { hovered = true; Paint(); };
        tile.PointerExited += (_, _) => { hovered = false; if (_favoriteDrag is null) Press(false); Paint(); };

        // Tocar = abrir. Apretar y arrastrar = cambiarlo de lugar (los demás se corren mientras lo movés).
        tile.PointerPressed += (_, e) =>
        {
            if (_shell is null || !e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
            var order = _shell.Favorites.Items.ToList();
            _favoriteDrag = new FavoriteDrag
            {
                Site = site,
                Tile = tile,
                Transform = transform,
                Start = e.GetCurrentPoint(FavoritesGrid).Position,
                StartOrigin = SlotGeometry(order.IndexOf(site), order.Count).Origin,
                Order = order,
            };
            tile.CapturePointer(e.Pointer);
            Press(true);
            e.Handled = true;
        };
        tile.PointerMoved += (_, e) =>
        {
            if (_favoriteDrag is not { } drag || drag.Tile != tile) return;
            var p = e.GetCurrentPoint(FavoritesGrid).Position;
            if (!drag.Moving)
            {
                if (Math.Abs(p.X - drag.Start.X) < DragThreshold && Math.Abs(p.Y - drag.Start.Y) < DragThreshold) return;
                drag.Moving = true;
                Canvas.SetZIndex(tile, 10);
                tile.Opacity = 0.9;
            }

            // El lugar más cercano al centro del cuadrado que arrastrás.
            var count = drag.Order.Count;
            var grabbed = SlotGeometry(drag.Order.IndexOf(site), count);
            var center = new Point(grabbed.Center.X + p.X - drag.Start.X + (drag.StartOrigin.X - grabbed.Origin.X),
                                   grabbed.Center.Y + p.Y - drag.Start.Y + (drag.StartOrigin.Y - grabbed.Origin.Y));
            var target = Enumerable.Range(0, count)
                .OrderBy(i => { var c = SlotGeometry(i, count).Center; return Math.Pow(c.X - center.X, 2) + Math.Pow(c.Y - center.Y, 2); })
                .First();
            if (target != drag.Order.IndexOf(site))
            {
                drag.Order.Remove(site);
                drag.Order.Insert(target, site);
                PlaceFavorites(drag.Order);
            }

            // Sigue al mouse desde el lugar que ocupa ahora en la grilla.
            var origin = SlotGeometry(drag.Order.IndexOf(site), count).Origin;
            drag.Transform.TranslateX = p.X - drag.Start.X + drag.StartOrigin.X - origin.X;
            drag.Transform.TranslateY = p.Y - drag.Start.Y + drag.StartOrigin.Y - origin.Y;
        };
        tile.PointerReleased += (_, e) =>
        {
            if (_favoriteDrag is not { } drag || drag.Tile != tile) return;
            _favoriteDrag = null;
            tile.ReleasePointerCapture(e.Pointer);
            Press(false);
            e.Handled = true;

            if (!drag.Moving)
            {
                _shell?.OpenFavorite(site);
                return;
            }
            transform.TranslateX = transform.TranslateY = 0;
            tile.Opacity = 1;
            Canvas.SetZIndex(tile, 0);
            _shell?.Favorites.Move(site, drag.Order.IndexOf(site)); // guarda el orden y rearma la grilla
        };
        tile.PointerCaptureLost += (_, _) =>
        {
            if (_favoriteDrag?.Tile != tile) return;
            _favoriteDrag = null;
            Press(false);
            transform.TranslateX = transform.TranslateY = 0;
            tile.Opacity = 1;
            Canvas.SetZIndex(tile, 0);
            if (_shell is not null) PlaceFavorites(_shell.Favorites.Items.ToList()); // vuelve todo a su lugar
        };

        tile.RightTapped += (_, e) =>
        {
            var menu = new MenuFlyout();
            void Add(string text, Action action)
            {
                var item = new MenuFlyoutItem { Text = text };
                item.Click += (_, _) => action();
                menu.Items.Add(item);
            }
            Add("Abrir en pestaña nueva", () => _shell?.NewTab(site.Url));
            Add("Copiar enlace", () =>
            {
                var package = new DataPackage();
                package.SetText(site.Url);
                Clipboard.SetContent(package);
            });
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Quitar de favoritos", () => _shell?.Unpin(site.Url));
            ShowMenu(menu, tile, e);
        };
        return tile;
    }

    /// <summary>El favorito que estás viendo (su propia pestaña) queda resaltado, como la pestaña activa.</summary>
    private void RefreshActiveFavorite()
    {
        foreach (var (site, tile) in _favoriteTiles)
            tile.Background = TileBrush(IsActive(site) ? "BeautyTileActiveBrush" : "BeautyTileBrush");
    }

    private bool IsActive(FavoriteSite site) =>
        _shell?.CurrentTab is { } tab && _shell.FavoriteTabOf(site) == tab;

    private static Brush TileBrush(string key) => (Brush)Application.Current.Resources[key];

    // ===== Pestañas =====

    private void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _shell is null) return;
        PlaceTabIndicator(animate: true);
        if (TabList.SelectedItem is BrowserTab tab) _shell.SelectTab(tab);
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab) _shell?.CloseTab(tab);
    }

    // La X de cerrar aparece al pasar el mouse por la pestaña.
    private void TabItem_PointerEntered(object sender, PointerRoutedEventArgs e) => SetCloseVisible(sender, true);
    private void TabItem_PointerExited(object sender, PointerRoutedEventArgs e) => SetCloseVisible(sender, false);

    private static void SetCloseVisible(object sender, bool visible)
    {
        if (sender is Grid { Children.Count: > 0 } grid && grid.Children[^1] is Button close)
            close.Opacity = visible ? 1 : 0;
    }

    private void TabItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_shell is null || (sender as FrameworkElement)?.DataContext is not BrowserTab tab) return;

        var menu = new MenuFlyout();
        void Add(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        if (_shell.Favorites.Contains(tab.Url)) Add("Quitar de favoritos", () => _shell.Unpin(tab.Url));
        else Add("Agregar a favoritos", () => _shell.Pin(tab));
        Add("Duplicar pestaña", () => _shell.DuplicateTab(tab));
        Add("Copiar enlace", () =>
        {
            var package = new DataPackage();
            package.SetText(tab.Url);
            Clipboard.SetContent(package);
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Cerrar pestaña", () => _shell.CloseTab(tab));

        ShowMenu(menu, (FrameworkElement)sender, e);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _shell?.ClearSpace();

    // ===== Biblioteca y spaces =====

    private void AddSpace_Click(object sender, RoutedEventArgs e) => _shell?.AddSpace();
    private void Library_Click(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke(this, LibrarySection.History);
    private void Downloads_Click(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke(this, LibrarySection.Downloads);

    private void UrlBar_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        UrlBarContainer.Background = (Brush)Application.Current.Resources["BeautySubtleFillHoverBrush"];
    }

    private void UrlBar_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        UrlBarContainer.Background = (Brush)Application.Current.Resources["BeautySubtleFillBrush"];
    }
}

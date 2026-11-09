using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using BeautyBrowser.Shell;
using BeautyKit;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace BeautyBrowser.Controls;

public enum PaletteMode
{
    /// <summary>Ctrl+T: lo que elijas se abre en una pestaña nueva.</summary>
    NewTab,

    /// <summary>Ctrl+L / clic en la URL: navega en la pestaña actual.</summary>
    Navigate,
}

public enum PaletteResultKind { OpenTab, Url, Search, History }

public sealed class PaletteResult
{
    public PaletteResultKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Glyph { get; init; } = ""; // globo
    public ImageSource? Icon { get; init; }
    public string? Url { get; init; }
    public BrowserTab? Tab { get; init; }

    public bool IsOpenTab => Kind == PaletteResultKind.OpenTab;
    public string SubtitleWithDash => string.IsNullOrEmpty(Subtitle) ? "" : "  —  " + Subtitle;
}

/// <summary>
/// El buscador central (Ctrl+T): lo que escribiste, el mejor sitio de tu historial, sugerencias
/// de Google en vivo, pestañas abiertas e historial.
/// </summary>
public sealed partial class CommandPalette : UserControl
{
    private const int MaxResults = 8;
    private const int MaxSuggestions = 4;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private readonly ObservableCollection<PaletteResult> _items = [];
    private BrowserShell? _shell;
    private PaletteMode _mode;
    private bool _userMovedSelection;

    // Últimas sugerencias de Google (se reusan filtradas mientras llegan las nuevas: la lista no "salta").
    private IReadOnlyList<string> _suggestions = [];
    private CancellationTokenSource? _suggestionsRequest;

    public CommandPalette()
    {
        InitializeComponent();
        Results.ItemsSource = _items;
        Card.Shadow = new ThemeShadow();
        Card.Translation = new Vector3(0, 0, 48);
        SizeChanged += (_, _) => Card.Margin = new Thickness(40, ActualHeight * 0.26, 40, 0);
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public event EventHandler? Closed;

    public void Open(BrowserShell shell, PaletteMode mode, string initialText = "")
    {
        _shell = shell;
        _mode = mode;
        _suggestions = [];
        _userMovedSelection = false;

        Visibility = Visibility.Visible;
        Query.Text = initialText;
        Query.SelectAll();
        Refresh();
        Query.Focus(FocusState.Programmatic);

        Motion.Animate("palette", TimeSpan.FromMilliseconds(140), t =>
        {
            Card.Opacity = t;
            CardScale.ScaleX = CardScale.ScaleY = Motion.Lerp(0.97, 1, t);
        });
    }

    public void Close()
    {
        if (!IsOpen) return;
        Motion.Animate("palette", TimeSpan.FromMilliseconds(100), t =>
        {
            Card.Opacity = 1 - t;
            CardScale.ScaleX = CardScale.ScaleY = Motion.Lerp(1, 0.98, t);
        }, completed: () =>
        {
            Visibility = Visibility.Collapsed;
            Closed?.Invoke(this, EventArgs.Empty);
        });
    }

    // ===== Resultados =====

    private void Refresh()
    {
        if (_shell is null) return;
        var query = Query.Text.Trim();
        var results = new List<PaletteResult>();

        // 1) El mejor sitio de tu historial si su dirección empieza con lo que escribiste ("you" → youtube.com).
        var bestSite = query.Length > 0
            ? _shell.History.Search(query, 20).FirstOrDefault(h => HostStartsWith(h.Url, query))
            : null;
        if (bestSite is not null)
        {
            results.Add(new PaletteResult
            {
                Kind = PaletteResultKind.Url,
                Title = ShortUrl(bestSite.Url),
                Subtitle = bestSite.Title,
                Icon = IconFor(bestSite.FaviconUrl),
                Url = new Uri(bestSite.Url).GetLeftPart(UriPartial.Authority), // esquema + host + puerto
            });
        }

        // 2) Lo que escribiste: ir al sitio o buscarlo.
        if (query.Length > 0)
        {
            results.Add(LooksLikeUrl(query)
                ? new PaletteResult { Kind = PaletteResultKind.Url, Title = query, Subtitle = "Ir al sitio", Glyph = "", Url = query }
                : new PaletteResult { Kind = PaletteResultKind.Search, Title = query, Subtitle = $"Buscar con {_shell.Settings.SearchEngine}", Glyph = "", Url = query });

            // 3) Sugerencias de Google (las últimas que llegaron, filtradas por lo que sigue coincidiendo).
            foreach (var suggestion in _suggestions
                         .Where(s => s.StartsWith(query, StringComparison.OrdinalIgnoreCase) &&
                                     !s.Equals(query, StringComparison.OrdinalIgnoreCase))
                         .Take(MaxSuggestions))
            {
                results.Add(new PaletteResult { Kind = PaletteResultKind.Search, Title = suggestion, Glyph = "", Url = suggestion });
            }
        }

        // 4) Pestañas abiertas que coinciden (o, sin texto, las del space actual).
        var tabs = _shell.Spaces.SelectMany(s => s.Tabs)
            .Where(t => t != _shell.CurrentTab || _mode == PaletteMode.NewTab)
            .Where(t => query.Length == 0 || Matches(t.Title, t.Url, query))
            .Take(query.Length == 0 ? 3 : 4);
        foreach (var tab in tabs)
        {
            results.Add(new PaletteResult
            {
                Kind = PaletteResultKind.OpenTab,
                Title = tab.Title,
                Subtitle = query.Length > 0 ? ShortUrl(tab.Url) : "",
                Icon = tab.Favicon,
                Tab = tab,
            });
        }

        // 5) Historial (sin repetir lo que ya está abierto ni el mejor sitio).
        var openUrls = _shell.Spaces.SelectMany(s => s.Tabs).Select(t => t.Url).ToHashSet();
        var history = query.Length == 0 ? _shell.History.Recent(12) : _shell.History.Search(query, 12);
        foreach (var entry in history.Where(h => !openUrls.Contains(h.Url) && h != bestSite))
        {
            if (results.Count >= MaxResults) break;
            results.Add(new PaletteResult
            {
                Kind = PaletteResultKind.History,
                Title = entry.Title,
                Subtitle = ShortUrl(entry.Url, keepPath: true),
                Icon = IconFor(entry.FaviconUrl),
                Url = entry.Url,
            });
        }

        Show(results.Take(MaxResults).ToList());
    }

    /// <summary>
    /// Actualiza la lista EN EL LUGAR: solo cambia las filas distintas, así no parpadea ni se
    /// rearma con cada letra.
    /// </summary>
    private void Show(List<PaletteResult> results)
    {
        var selected = _userMovedSelection ? Results.SelectedItem as PaletteResult : null;

        for (var i = 0; i < results.Count; i++)
        {
            if (i >= _items.Count) _items.Add(results[i]);
            else if (!SameRow(_items[i], results[i])) _items[i] = results[i];
        }
        while (_items.Count > results.Count) _items.RemoveAt(_items.Count - 1);

        var keep = selected is null ? -1 : _items.ToList().FindIndex(r => SameRow(r, selected));
        Results.SelectedIndex = keep >= 0 ? keep : _items.Count > 0 ? 0 : -1;

        var any = _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Results.Visibility = any;
        Divider.Visibility = any;
    }

    private static bool SameRow(PaletteResult a, PaletteResult b) =>
        a.Kind == b.Kind && a.Title == b.Title && a.Subtitle == b.Subtitle && a.Url == b.Url && a.Tab == b.Tab;

    /// <summary>Pide sugerencias a Google (con un pequeño respiro entre teclas) y refresca al llegar.</summary>
    private async void RequestSuggestions(string query)
    {
        _suggestionsRequest?.Cancel();
        if (query.Length == 0 || LooksLikeUrl(query)) return;

        var request = _suggestionsRequest = new CancellationTokenSource();
        try
        {
            await Task.Delay(60, request.Token);
            var url = "https://suggestqueries.google.com/complete/search?client=firefox&hl=es&ie=utf-8&oe=utf-8&q=" +
                      Uri.EscapeDataString(query);
            var json = await Http.GetStringAsync(url, request.Token);

            // Formato: ["consulta", ["sugerencia 1", "sugerencia 2", …]]
            using var doc = JsonDocument.Parse(json);
            var list = doc.RootElement[1].EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();

            if (request.IsCancellationRequested || Query.Text.Trim() != query) return;
            _suggestions = list;
            Refresh();
        }
        catch
        {
            // Sin conexión o cancelada: seguimos con lo local.
        }
    }

    private void Execute(PaletteResult? result)
    {
        if (_shell is null) return;
        var query = Query.Text.Trim();

        if (result?.Tab is { } tab) _shell.SelectTab(tab);
        else if (result?.Url is { } url) _shell.Open(url, inNewTab: _mode == PaletteMode.NewTab);
        else if (query.Length > 0) _shell.Open(query, inNewTab: _mode == PaletteMode.NewTab);
        else return;

        Close();
    }

    // ===== Eventos =====

    private void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        _userMovedSelection = false;
        Refresh();
        RequestSuggestions(Query.Text.Trim());
    }

    private void Query_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var count = _items.Count;
        switch (e.Key)
        {
            case VirtualKey.Down when count > 0:
                _userMovedSelection = true;
                Results.SelectedIndex = (Results.SelectedIndex + 1) % count;
                Results.ScrollIntoView(Results.SelectedItem);
                break;
            case VirtualKey.Up when count > 0:
                _userMovedSelection = true;
                Results.SelectedIndex = (Results.SelectedIndex - 1 + count) % count;
                Results.ScrollIntoView(Results.SelectedItem);
                break;
            case VirtualKey.Enter:
                Execute(Results.SelectedItem as PaletteResult);
                break;
            case VirtualKey.Escape:
                Close();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Results_ItemClick(object sender, ItemClickEventArgs e) => Execute(e.ClickedItem as PaletteResult);

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs e) => Close();

    private void Card_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true; // que no llegue al fondo

    // ===== Utilidades =====

    private static bool Matches(string title, string url, string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(term =>
            title.Contains(term, StringComparison.OrdinalIgnoreCase) || url.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool HostStartsWith(string url, string query) =>
        !query.Contains(' ') &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host.Replace("www.", "").StartsWith(query, StringComparison.OrdinalIgnoreCase);

    private static ImageSource? IconFor(string? faviconUrl) => Favicons.FromUrl(faviconUrl);

    private static bool LooksLikeUrl(string text) =>
        !text.Contains(' ') && (text.Contains('.') || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("://", StringComparison.Ordinal));

    private static string ShortUrl(string url, bool keepPath = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return url;
        var host = uri.Host.Replace("www.", "");
        if (!uri.IsDefaultPort) host += ":" + uri.Port;
        return keepPath && uri.AbsolutePath != "/" ? host + uri.AbsolutePath : host;
    }
}

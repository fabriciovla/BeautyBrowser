using System;
using System.Collections.Generic;
using System.Globalization;
using BeautyKit;
using CefSharp;

namespace BeautyBrowser.Services;

public record SearchEngineOption(string Name, string UrlTemplate);

public record PageLanguageOption(string Name, string Languages);

public enum StartupMode { HomePage, RestoreTabs }

/// <summary>
/// Configuración del navegador (guardada en SQLite). Cada cambio se aplica en el momento a las
/// pestañas (vía las opciones de BrowserTab) salvo la aceleración por hardware, que necesita reiniciar.
/// </summary>
public sealed class SettingsService
{
    private readonly DatabaseService _db;

    public static readonly IReadOnlyList<SearchEngineOption> AvailableSearchEngines =
    [
        new("Google", "https://www.google.com/search?q={0}"),
        new("DuckDuckGo", "https://duckduckgo.com/?q={0}"),
        new("Bing", "https://www.bing.com/search?q={0}"),
        new("Ecosia", "https://www.ecosia.org/search?q={0}"),
    ];

    public static readonly IReadOnlyList<PageLanguageOption> AvailablePageLanguages =
    [
        new("Español (Latinoamérica)", "es-419,es,en"),
        new("Español (España)", "es-ES,es,en"),
        new("English", "en-US,en"),
        new("Português", "pt-BR,pt,en"),
    ];

    public static readonly IReadOnlyList<int> ZoomOptions = [80, 90, 100, 110, 125, 150];

    /// <summary>Tamaño de letra: el predeterminado y el mínimo (el mínimo es lo que se nota en casi todos los sitios).</summary>
    public static readonly IReadOnlyList<(string Name, int Size, int Minimum)> FontSizeOptions =
    [
        ("Chica", 14, 0), ("Normal", 16, 0), ("Grande", 18, 14), ("Enorme", 22, 18),
    ];

    public const string DefaultHomePage = "https://www.google.com";

    public event EventHandler? SettingsChanged;

    public SettingsService(DatabaseService db)
    {
        _db = db;
        Apply();
        ApplyToEngine();
    }

    // ===== Al iniciar =====

    public StartupMode Startup
    {
        get => Enum.TryParse<StartupMode>(_db.GetSetting("startup_mode", nameof(StartupMode.RestoreTabs)), out var mode)
            ? mode : StartupMode.RestoreTabs;
        set => Save("startup_mode", value.ToString());
    }

    // ===== Buscador y página de inicio =====

    public string SearchEngine
    {
        get => _db.GetSetting("search_engine", "Google");
        set => Save("search_engine", value);
    }

    public string HomePage
    {
        get => _db.GetSetting("home_url", DefaultHomePage);
        set => Save("home_url", value);
    }

    // ===== Apariencia =====

    public int DefaultZoom
    {
        get => GetInt("default_zoom", 100);
        set => Save("default_zoom", value.ToString(CultureInfo.InvariantCulture));
    }

    public int FontSize
    {
        get => GetInt("font_size", 16);
        set
        {
            Save("font_size", value.ToString(CultureInfo.InvariantCulture));
            ApplyToEngine();
        }
    }

    // ===== Descargas =====

    public string DownloadsFolder
    {
        get => _db.GetSetting("downloads_folder", DefaultDownloadsFolder);
        set => Save("downloads_folder", value);
    }

    public static string DefaultDownloadsFolder { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public bool AskWhereToSave
    {
        get => GetBool("ask_where_to_save", false);
        set => Save("ask_where_to_save", value);
    }

    // ===== Privacidad y seguridad =====

    public bool BlockThirdPartyCookies
    {
        get => GetBool("block_third_party_cookies", false);
        set => Save("block_third_party_cookies", value);
    }

    public bool DoNotTrack
    {
        get => GetBool("do_not_track", false);
        set => Save("do_not_track", value);
    }

    public bool BlockPopups
    {
        get => GetBool("block_popups", true);
        set => Save("block_popups", value);
    }

    // ===== Idioma =====

    public string PageLanguages
    {
        get => _db.GetSetting("page_languages", AvailablePageLanguages[0].Languages);
        set
        {
            Save("page_languages", value);
            BrowserEngine.SetPageLanguages(value);
        }
    }

    // ===== Sistema =====

    /// <summary>Usar la GPU para dibujar páginas. Se aplica al reiniciar BeautyBrowser.</summary>
    public bool HardwareAcceleration
    {
        get => GetBool("hardware_acceleration", true);
        set => Save("hardware_acceleration", value);
    }

    // ===== Restablecer =====

    /// <summary>Vuelve toda la configuración a los valores predeterminados (no borra historial ni favoritos).</summary>
    public void ResetToDefaults()
    {
        _db.ClearSettings();
        Apply();
        ApplyToEngine();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ===== Datos de navegación =====

    public string GetCurrentSearchTemplate()
    {
        var current = SearchEngine;
        foreach (var opt in AvailableSearchEngines)
        {
            if (string.Equals(opt.Name, current, StringComparison.OrdinalIgnoreCase))
                return opt.UrlTemplate;
        }
        return AvailableSearchEngines[0].UrlTemplate;
    }

    public void ClearBrowsingData(bool clearHistory, bool clearCookies, bool clearCache, HistoryService historyService)
    {
        if (clearHistory) historyService.ClearAll();

        if (clearCookies)
        {
            try
            {
                Cef.GetGlobalCookieManager()?.DeleteCookies("", "");
            }
            catch
            {
                // Chromium todavía no está listo: no hay cookies que borrar.
            }
        }
    }

    // ===== Internos =====

    /// <summary>Pasa la configuración a las pestañas (BeautyKit).</summary>
    private void Apply()
    {
        BrowserTab.SearchUrlTemplate = GetCurrentSearchTemplate();
        BrowserTab.DefaultHomePage = HomePage;
        BrowserTab.DefaultZoomPercent = DefaultZoom;
        BrowserTab.DownloadsDirectory = DownloadsFolder;
        BrowserTab.AskWhereToSave = AskWhereToSave;
        BrowserTab.BlockThirdPartyCookies = BlockThirdPartyCookies;
        BrowserTab.SendDoNotTrack = DoNotTrack;
        BrowserTab.BlockPopups = BlockPopups;
    }

    /// <summary>Lo que Chromium guarda como preferencia global (en vivo). Sin Chromium iniciado, no hace nada.</summary>
    private void ApplyToEngine()
    {
        var size = FontSize;
        var minimum = 0;
        foreach (var option in FontSizeOptions)
            if (option.Size == size) minimum = option.Minimum;
        BrowserEngine.SetFontSizes(size, minimum);
        BrowserEngine.SetPageLanguages(PageLanguages);
    }

    private void Save(string key, string value)
    {
        _db.SetSetting(key, value);
        Apply();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Save(string key, bool value) => Save(key, value ? "1" : "0");

    private bool GetBool(string key, bool fallback) => _db.GetSetting(key, fallback ? "1" : "0") == "1";

    private int GetInt(string key, int fallback) =>
        int.TryParse(_db.GetSetting(key, fallback.ToString(CultureInfo.InvariantCulture)),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BeautyKit;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace BeautyBrowser.Services;

public sealed class HistoryEntry
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string? FaviconUrl { get; set; }
    public DateTime LastVisit { get; set; }
    public int VisitCount { get; set; }

    public ImageSource? Favicon => Favicons.FromUrl(FaviconUrl);

    public string DisplayTime
    {
        get
        {
            var span = DateTime.Now - LastVisit;
            if (span.TotalMinutes < 1) return "Recién";
            if (span.TotalMinutes < 60) return $"Hace {(int)span.TotalMinutes} min";
            if (span.TotalHours < 24 && LastVisit.Date == DateTime.Today) return LastVisit.ToString("HH:mm");
            if (LastVisit.Date == DateTime.Today.AddDays(-1)) return $"Ayer {LastVisit:HH:mm}";
            return LastVisit.ToString("dd/MM/yyyy HH:mm");
        }
    }

    public string Subtitle => $"{DisplayTime} · {Url}";

    /// <summary>"https://www.twitch.tv/x" → "twitch.tv".</summary>
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", "") : Url;

    /// <summary>"https://www.spaceship.com/domain-search/x" → "spaceship.com/domain-search/x".</summary>
    public string DisplayUrl
    {
        get
        {
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri)) return Url;
            var host = uri.Host.Replace("www.", "");
            if (!uri.IsDefaultPort) host += ":" + uri.Port;
            var rest = uri.PathAndQuery == "/" ? "" : uri.PathAndQuery;
            return host + rest;
        }
    }

    /// <summary>Hora de la visita ("23:17"); el día lo dice el encabezado del grupo.</summary>
    public string TimeLabel => LastVisit.ToString("HH:mm");
}

/// <summary>
/// Historial de navegación persistido en SQLite local (%LOCALAPPDATA%\BeautyBrowser\browser.db).
/// </summary>
public sealed class HistoryService
{
    private readonly DatabaseService _db;
    private readonly List<HistoryEntry> _cache = [];
    private readonly DispatcherQueue _ui;

    public event EventHandler? HistoryChanged;

    public HistoryService(DispatcherQueue ui, DatabaseService db)
    {
        _ui = ui;
        _db = db;

        MigrateFromJsonIfPresent();
        ReloadCache();
    }

    private void MigrateFromJsonIfPresent()
    {
        try
        {
            var jsonPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BeautyBrowser", "history.json");

            if (File.Exists(jsonPath))
            {
                var list = JsonStore.Load<List<HistoryEntry>>("history.json");
                if (list != null && list.Count > 0)
                {
                    foreach (var item in list)
                    {
                        if (IsRecordable(item.Url))
                        {
                            _db.RecordVisit(item.Url, item.Title, item.FaviconUrl);
                        }
                    }
                }
                File.Move(jsonPath, jsonPath + ".migrated.bak", overwrite: true);
            }
        }
        catch
        {
            // Migración no bloqueante
        }
    }

    private void ReloadCache()
    {
        _cache.Clear();
        _cache.AddRange(_db.GetRecentHistory(1500));
    }

    /// <summary>Se visitó una URL (cambió la dirección de una pestaña).</summary>
    public void Visit(string url)
    {
        if (!IsRecordable(url)) return;

        var existing = Find(url);
        var title = existing?.Title ?? url;
        var favicon = existing?.FaviconUrl;

        _db.RecordVisit(url, title, favicon);

        if (existing is null)
        {
            existing = new HistoryEntry
            {
                Url = url,
                Title = title,
                FaviconUrl = favicon,
                LastVisit = DateTime.Now,
                VisitCount = 1
            };
            _cache.Insert(0, existing);
        }
        else
        {
            existing.LastVisit = DateTime.Now;
            existing.VisitCount++;
        }

        NotifyChanged();
    }

    /// <summary>Actualiza título/favicon de una URL ya visitada.</summary>
    public void Describe(string url, string title, string? faviconUrl)
    {
        if (!IsRecordable(url)) return;

        var existing = Find(url);
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(title)) existing.Title = title;
            if (faviconUrl is not null) existing.FaviconUrl = faviconUrl;
        }

        _db.UpdateDescription(url, title, faviconUrl);
        NotifyChanged();
    }

    public void Delete(string url)
    {
        _db.DeleteHistoryEntry(url);
        _cache.RemoveAll(e => e.Url == url);
        NotifyChanged();
    }

    public void ClearAll()
    {
        _db.ClearAllHistory();
        _cache.Clear();
        NotifyChanged();
    }

    public IEnumerable<HistoryEntry> Recent(int max) =>
        _cache.OrderByDescending(e => e.LastVisit).Take(max);

    /// <summary>Busca por título o URL; prioriza lo más visitado y reciente.</summary>
    public IEnumerable<HistoryEntry> Search(string query, int max)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Recent(max);

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return _cache
            .Where(e => terms.All(t =>
                e.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                e.Url.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => Score(e, query))
            .Take(max);
    }

    public void Flush()
    {
        // En SQLite las operaciones son transaccionales e inmediatas,
        // no hace falta sincronizar archivos sueltos.
    }

    private void NotifyChanged()
    {
        if (_ui.HasThreadAccess)
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _ui.TryEnqueue(() => HistoryChanged?.Invoke(this, EventArgs.Empty));
        }
    }

    private static double Score(HistoryEntry entry, string query)
    {
        var host = Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", "") : "";
        var hostBonus = host.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 50 : 0;
        var recency = 20 / (1 + (DateTime.Now - entry.LastVisit).TotalDays);
        return hostBonus + Math.Log(1 + entry.VisitCount) * 10 + recency;
    }

    private HistoryEntry? Find(string url) => _cache.Find(e => e.Url == url);

    private static bool IsRecordable(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

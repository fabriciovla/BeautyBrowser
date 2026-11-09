using CefSharp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace BeautyKit;

// Menú del clic derecho, con las opciones de Chrome según dónde se hizo clic.
public sealed partial class BrowserView
{
    private void ShowContextMenu(ContextMenuInfo info)
    {
        if (_tab is not { } tab) return;

        var menu = new MenuFlyout();
        var items = menu.Items;

        void Add(string text, Action action, bool enabled = true, string? shortcut = null)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
            item.Click += (_, _) => action();
            items.Add(item);
        }

        void Separator()
        {
            if (items.Count > 0 && items[^1] is not MenuFlyoutSeparator) items.Add(new MenuFlyoutSeparator());
        }

        // --- Ortografía (en campos editables con una palabra mal escrita) ---
        if (info.IsEditable && !string.IsNullOrEmpty(info.MisspelledWord))
        {
            if (info.Suggestions.Count == 0)
                Add("Sin sugerencias de ortografía", () => { }, enabled: false);
            foreach (var suggestion in info.Suggestions.Take(5))
                Add(suggestion, () => tab.ReplaceMisspelling(suggestion));
            Separator();
        }

        // --- Link ---
        if (info.HasLink)
        {
            Add("Abrir enlace en una pestaña nueva", () => tab.OpenInNewTab(info.LinkUrl));
            Add("Guardar enlace como…", () => tab.Download(info.LinkUrl));
            Add("Copiar dirección del enlace", () => CopyText(info.LinkUrl));
            Separator();
        }

        // --- Imagen ---
        if (info.IsImage)
        {
            Add("Abrir imagen en una pestaña nueva", () => tab.OpenInNewTab(info.SourceUrl));
            Add("Guardar imagen como…", () => tab.Download(info.SourceUrl));
            Add("Copiar imagen", () => CopyImage(info.SourceUrl), enabled: IsWebUrl(info.SourceUrl));
            Add("Copiar dirección de la imagen", () => CopyText(info.SourceUrl));
            Separator();
        }

        // --- Video / audio ---
        if (info.IsVideo || info.IsAudio)
        {
            var kind = info.IsVideo ? "video" : "audio";
            Add($"Abrir {kind} en una pestaña nueva", () => tab.OpenInNewTab(info.SourceUrl));
            Add($"Guardar {kind} como…", () => tab.Download(info.SourceUrl));
            Add($"Copiar dirección del {kind}", () => CopyText(info.SourceUrl));
            Separator();
        }

        // --- Campo editable ---
        if (info.IsEditable)
        {
            Add("Deshacer", tab.Undo, info.Can(ContextMenuEditState.CanUndo), "Ctrl+Z");
            Add("Rehacer", tab.Redo, info.Can(ContextMenuEditState.CanRedo), "Ctrl+Y");
            Separator();
            Add("Cortar", tab.Cut, info.Can(ContextMenuEditState.CanCut), "Ctrl+X");
            Add("Copiar", tab.Copy, info.Can(ContextMenuEditState.CanCopy), "Ctrl+C");
            Add("Pegar", tab.Paste, info.Can(ContextMenuEditState.CanPaste), "Ctrl+V");
            Add("Eliminar", tab.Delete, info.Can(ContextMenuEditState.CanDelete));
            Separator();
            Add("Seleccionar todo", tab.SelectAll, info.Can(ContextMenuEditState.CanSelectAll), "Ctrl+A");
            Separator();
        }
        // --- Texto seleccionado ---
        else if (info.HasSelection)
        {
            Add("Copiar", tab.Copy, shortcut: "Ctrl+C");
            var query = info.SelectionText.Trim();
            var preview = query.Length > 24 ? query[..24] + "…" : query;
            Add($"Buscar \"{preview}\" en Google",
                () => tab.OpenInNewTab("https://www.google.com/search?q=" + Uri.EscapeDataString(query)));
            Separator();
        }

        // --- Página (si no se hizo clic sobre nada en particular) ---
        if (!info.HasLink && !info.IsImage && !info.IsVideo && !info.IsAudio && !info.IsEditable && !info.HasSelection)
        {
            Add("Atrás", tab.GoBack, tab.CanGoBack);
            Add("Adelante", tab.GoForward, tab.CanGoForward);
            Add("Volver a cargar", tab.Reload, shortcut: "Ctrl+R");
            Separator();
            Add("Guardar como…", () => tab.Download(tab.Url));
            Add("Imprimir…", tab.Print);
            Separator();
            Add("Ver código fuente de la página", tab.ViewSource);
        }

        Separator();
        Add("Inspeccionar", () => tab.Inspect(info.X, info.Y));

        menu.ShowAt(this, new FlyoutShowOptions
        {
            Position = new Point(info.X, info.Y),
            ShowMode = FlyoutShowMode.Standard,
        });
    }

    private static bool IsWebUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private static void CopyImage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        var package = new DataPackage();
        package.SetBitmap(RandomAccessStreamReference.CreateFromUri(uri));
        Clipboard.SetContent(package);
    }
}

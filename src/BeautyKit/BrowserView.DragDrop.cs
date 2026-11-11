using System.Runtime.InteropServices.WindowsRuntime;
using CefSharp;
using CefSharp.Enums;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BeautyKit;

// Drag and drop, as in Chrome on Windows:
// - drops from other apps (Explorer files, links, text) go to the page;
// - drags that start in the page (a link, an image, selected text, a draggable card) become Windows drags, so they can
//   be dropped on the desktop, Explorer or another app, and Esc and the drag cursors work. Dropped back on the page,
//   it gets its own data again, custom types included (Trello, Drive…).
public sealed partial class BrowserView
{
    private bool _externalDrag;

    // Where the pointer last was, so a page drag can start from it (CEF asks for the drag after the mouse moved).
    private PointerPoint? _lastPoint;

    /// <summary>A drag from the page that is now a Windows drag.</summary>
    private sealed class PageDrag(BrowserTab tab, IDragData data, DragOperationsMask allowed, int x, int y)
    {
        public BrowserTab Tab { get; } = tab;
        public IDragData Data { get; } = data;
        public DragOperationsMask Allowed { get; } = allowed;
        public int X { get; set; } = x; // last position over the page, for the dragend event
        public int Y { get; set; } = y;
    }

    private PageDrag? _pageDrag;

    private void SetupDragAndDrop()
    {
        AllowDrop = true;
        DragStarting += OnPageDragStarting;

        DragEnter += async (_, e) =>
        {
            if (_tab is not { } tab) return;
            var point = e.GetPosition(this);

            if (_pageDrag is { } own && own.Tab == tab)
            {
                // The page's own drag came back: it gets its original data, not what Windows kept of it.
                tab.ExternalDragEnter(own.Data.Clone(), (int)point.X, (int)point.Y, own.Allowed);
                _externalDrag = true;
                e.AcceptedOperation = ToDataPackageOperation(DragOperationsMask.None, own.Allowed);
                return;
            }

            var deferral = e.GetDeferral();
            try
            {
                var data = await CreateDragDataAsync(e.DataView);
                if (data is null)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }

                tab.ExternalDragEnter(data, (int)point.X, (int)point.Y);
                _externalDrag = true;
                e.AcceptedOperation = DataPackageOperation.Copy;
            }
            finally
            {
                deferral.Complete();
            }
        };

        DragOver += (_, e) =>
        {
            if (!_externalDrag || _tab is null) return;
            var point = e.GetPosition(this);
            var operation = _tab.ExternalDragOver((int)point.X, (int)point.Y);
            if (_pageDrag is { } own)
            {
                own.X = (int)point.X;
                own.Y = (int)point.Y;
            }
            e.AcceptedOperation = ToDataPackageOperation(operation, _pageDrag?.Allowed ?? DragOperationsMask.Every);
            e.Handled = true;
        };

        DragLeave += (_, _) =>
        {
            if (!_externalDrag) return;
            _externalDrag = false;
            _tab?.ExternalDragLeave();
        };

        Drop += (_, e) =>
        {
            if (!_externalDrag || _tab is null) return;
            _externalDrag = false;
            var point = e.GetPosition(this);
            var operation = _tab.ExternalDragOver((int)point.X, (int)point.Y);
            _tab.ExternalDrop((int)point.X, (int)point.Y);
            if (_pageDrag is { } own)
            {
                own.X = (int)point.X;
                own.Y = (int)point.Y;
            }
            e.AcceptedOperation = ToDataPackageOperation(operation, _pageDrag?.Allowed ?? DragOperationsMask.Every);
            e.Handled = true;
        };
    }


    // Called by the tab when the page starts a drag. False keeps the drag inside the page (the old way).
    private bool StartPageDrag(IDragData data, DragOperationsMask allowed)
    {
        if (_tab is not { } tab || _pageDrag is not null) return false;
        if (_lastPoint is not { Properties.IsLeftButtonPressed: true } point) return false;

        _pageDrag = new PageDrag(tab, data, allowed, (int)point.Position.X, (int)point.Position.Y);
        _ = RunPageDragAsync(_pageDrag, point);
        return true;
    }

    private async Task RunPageDragAsync(PageDrag drag, PointerPoint point)
    {
        var result = DataPackageOperation.None;
        try
        {
            result = await StartDragAsync(point); // OnPageDragStarting fills it in
        }
        catch
        {
            // Windows refused to start it: the drag ends as cancelled and the page is released.
        }
        finally
        {
            if (_pageDrag == drag) _pageDrag = null;
            drag.Tab.EndSystemDrag(drag.X, drag.Y, ToDragMask(result));
        }
    }

    private async void OnPageDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (_pageDrag is not { } drag)
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            args.AllowedOperations = ToDataPackageOperations(drag.Allowed);
            FillPackage(args.Data, drag.Data);
            await SetDragVisualAsync(args.DragUI, drag.Data, XamlRoot?.RasterizationScale ?? 1);
        }
        catch
        {
            args.DragUI.SetContentFromDataPackage();
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>What other apps get: the link, the text and HTML, and the file (an image) when there is one.</summary>
    private static void FillPackage(DataPackage package, IDragData data)
    {
        var text = data.IsFragment && !string.IsNullOrEmpty(data.FragmentText) ? data.FragmentText : null;

        if (data.IsLink && Uri.TryCreate(data.LinkUrl, UriKind.Absolute, out var link))
        {
            package.SetWebLink(link);
            text ??= data.LinkUrl;
            if (!string.IsNullOrEmpty(data.LinkTitle)) package.Properties.Title = data.LinkTitle;
        }
        if (text is not null) package.SetText(text);
        if (data.IsFragment && !string.IsNullOrEmpty(data.FragmentHtml))
            package.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(data.FragmentHtml));

        // Images come with their bytes. The file is only written if the target asks for it (a drop on Explorer).
        if (string.IsNullOrEmpty(data.FileName)) return;
        using var contents = new MemoryStream();
        if (data.GetFileContents(contents) <= 0) return;
        var bytes = contents.ToArray();
        var name = SafeFileName(data.FileName);
        package.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var folder = Path.Combine(Path.GetTempPath(), "BeautyBrowser", "Drag", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, name);
                await File.WriteAllBytesAsync(path, bytes);
                request.SetData(new List<IStorageItem> { await StorageFile.GetFileFromPathAsync(path) });
            }
            catch { }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private static string SafeFileName(string name)
    {
        name = Path.GetFileName(name);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? L.T("image", "imagen") + ".png" : name;
    }

    /// <summary>The image Chromium drew for the drag (the link's text, the image itself…), held where it was grabbed.</summary>
    private static async Task SetDragVisualAsync(DragUI ui, IDragData data, double scale)
    {
        if (data.HasImage && data.Image is { IsEmpty: false } image &&
            image.GetAsPNG((float)scale, true, out _, out _) is { Length: > 0 } png)
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var hotspot = data.ImageHotspot;
            ui.SetContentFromSoftwareBitmap(bitmap, new Windows.Foundation.Point(hotspot.X, hotspot.Y));
            return;
        }
        ui.SetContentFromDataPackage(); // Windows' own picture of what is dragged
    }


    private static async Task<IDragData?> CreateDragDataAsync(DataPackageView view)
    {
        var data = CefSharp.Core.ObjectFactory.CreateDragData();

        if (view.Contains(StandardDataFormats.StorageItems))
        {
            var files = (await view.GetStorageItemsAsync()).OfType<StorageFile>().ToList();
            if (files.Count == 0) return null;
            foreach (var file in files) data.AddFile(file.Path, file.Name);
            data.IsFile = true;
            return data;
        }

        if (view.Contains(StandardDataFormats.WebLink))
        {
            var link = await view.GetWebLinkAsync();
            data.LinkUrl = link.ToString();
            data.IsLink = true;
            return data;
        }

        if (view.Contains(StandardDataFormats.Text))
        {
            data.FragmentText = await view.GetTextAsync();
            data.IsFragment = true;
            return data;
        }

        return null;
    }

    // CEF answers None until the page has handled dragover; until then show the first operation the source allows and
    // let the page decide on drop.
    private static DataPackageOperation ToDataPackageOperation(DragOperationsMask operation, DragOperationsMask allowed)
    {
        if (operation.HasFlag(DragOperationsMask.Move)) return DataPackageOperation.Move;
        if (operation.HasFlag(DragOperationsMask.Copy)) return DataPackageOperation.Copy;
        if (operation.HasFlag(DragOperationsMask.Link)) return DataPackageOperation.Link;
        return allowed.HasFlag(DragOperationsMask.Copy) ? DataPackageOperation.Copy
            : allowed.HasFlag(DragOperationsMask.Move) ? DataPackageOperation.Move
            : allowed.HasFlag(DragOperationsMask.Link) ? DataPackageOperation.Link
            : DataPackageOperation.Copy;
    }

    private static DataPackageOperation ToDataPackageOperations(DragOperationsMask allowed)
    {
        var operations = DataPackageOperation.None;
        if (allowed.HasFlag(DragOperationsMask.Copy)) operations |= DataPackageOperation.Copy;
        if (allowed.HasFlag(DragOperationsMask.Move)) operations |= DataPackageOperation.Move;
        if (allowed.HasFlag(DragOperationsMask.Link)) operations |= DataPackageOperation.Link;
        return operations == DataPackageOperation.None ? DataPackageOperation.Copy : operations;
    }

    private static DragOperationsMask ToDragMask(DataPackageOperation operation) =>
        operation.HasFlag(DataPackageOperation.Move) ? DragOperationsMask.Move
        : operation.HasFlag(DataPackageOperation.Copy) ? DragOperationsMask.Copy
        : operation.HasFlag(DataPackageOperation.Link) ? DragOperationsMask.Link
        : DragOperationsMask.None;
}

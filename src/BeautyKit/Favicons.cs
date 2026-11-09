using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BeautyKit;

/// <summary>
/// Imágenes de favicons, nítidas en pantallas con escala.
/// <para>
/// Antes se usaba <c>BitmapImage(url)</c> directo, que se ve pixelado: muchas páginas declaran primero un ícono de
/// 16 px, y de los .ico Windows toma el primer cuadro (también 16 px); a 125-150% eso se estira. Ahora se baja el
/// archivo, se elige el cuadro más grande que haya y se reduce a <see cref="Size"/> px con filtro de calidad (Fant).
/// Los SVG son vectoriales: van con SvgImageSource.
/// </para>
/// </summary>
public static class Favicons
{
    private const int Size = 32;      // se muestran a 16-20 DIP; 32 px alcanza hasta 200% de escala
    private const int MaxCache = 400;

    private static readonly HttpClient Http = CreateHttp();
    private static readonly Dictionary<string, Task<byte[]?>> Pixels = [];      // url → BGRA premultiplicado Size×Size
    private static readonly Dictionary<string, Task<int>> NativeSizes = [];     // url → lado del mejor cuadro (0 = no sirve)
    private static readonly Dictionary<string, ImageSource> Images = [];

    /// <summary>La imagen del favicon (se completa sola cuando termina de bajar). Llamar desde el hilo de UI.</summary>
    public static ImageSource? FromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (Images.TryGetValue(uri.OriginalString, out var cached)) return cached;
        if (Images.Count > MaxCache) Images.Clear();

        ImageSource image;
        if (IsSvg(uri))
        {
            image = new SvgImageSource(uri) { RasterizePixelWidth = Size, RasterizePixelHeight = Size };
        }
        else
        {
            var bitmap = new WriteableBitmap(Size, Size);
            _ = FillAsync(bitmap, uri);
            image = bitmap;
        }
        Images[uri.OriginalString] = image;
        return image;
    }

    /// <summary>
    /// De todos los íconos que declara la página, el que mejor se va a ver: un SVG si hay; si no, el de mayor
    /// resolución. Null si ninguno se pudo leer.
    /// </summary>
    public static async Task<string?> PickBestAsync(IReadOnlyList<string> urls)
    {
        var candidates = urls.Where(u => Uri.TryCreate(u, UriKind.Absolute, out _)).Distinct().ToList();
        if (candidates.Count == 0) return null;
        if (candidates.FirstOrDefault(u => IsSvg(new Uri(u))) is { } svg) return svg;
        if (candidates.Count == 1) return await NativeSizeAsync(candidates[0]) > 0 ? candidates[0] : null;

        var sizes = await Task.WhenAll(candidates.Select(NativeSizeAsync));
        var best = -1;
        for (var i = 0; i < candidates.Count; i++)
            if (sizes[i] > 0 && (best < 0 || sizes[i] > sizes[best])) best = i;
        return best < 0 ? null : candidates[best];
    }

    private static async Task FillAsync(WriteableBitmap bitmap, Uri uri)
    {
        if (await PixelsAsync(uri.OriginalString) is not { } pixels) return;
        pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
    }

    private static Task<int> NativeSizeAsync(string url)
    {
        if (!NativeSizes.TryGetValue(url, out var task))
        {
            if (NativeSizes.Count > MaxCache) NativeSizes.Clear();
            NativeSizes[url] = task = DecodeAsync(url, onlySize: true).ContinueWith(t => t.Result.Size,
                TaskContinuationOptions.ExecuteSynchronously);
        }
        return task;
    }

    private static Task<byte[]?> PixelsAsync(string url)
    {
        if (!Pixels.TryGetValue(url, out var task))
        {
            if (Pixels.Count > MaxCache) Pixels.Clear();
            Pixels[url] = task = DecodeAsync(url, onlySize: false).ContinueWith(t => t.Result.Pixels,
                TaskContinuationOptions.ExecuteSynchronously);
        }
        return task;
    }

    private static readonly Dictionary<string, Task<byte[]?>> Downloads = [];

    private static Task<byte[]?> DownloadAsync(string url)
    {
        if (!Downloads.TryGetValue(url, out var task))
        {
            if (Downloads.Count > MaxCache) Downloads.Clear();
            Downloads[url] = task = FetchBytesAsync(url);
        }
        return task;
    }

    private static async Task<byte[]?> FetchBytesAsync(string url)
    {
        try
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = url.IndexOf(',');
                if (comma < 0) return null;
                var data = url[(comma + 1)..];
                return url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(data)
                    : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(data));
            }
            return await Http.GetByteArrayAsync(url).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decodifica el archivo, elige el mejor cuadro (en los .ico hay varios) y lo lleva a Size×Size.</summary>
    private static async Task<(int Size, byte[]? Pixels)> DecodeAsync(string url, bool onlySize)
    {
        try
        {
            if (await DownloadAsync(url).ConfigureAwait(false) is not { Length: > 0 } bytes) return (0, null);

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);

            // El cuadro más chico que llegue a Size; si ninguno llega, el más grande.
            BitmapFrame? best = null;
            for (uint i = 0; i < decoder.FrameCount; i++)
            {
                var frame = await decoder.GetFrameAsync(i);
                var side = Math.Max(frame.PixelWidth, frame.PixelHeight);
                if (best is null) { best = frame; continue; }
                var bestSide = Math.Max(best.PixelWidth, best.PixelHeight);
                if (bestSide < Size ? side > bestSide : side >= Size && side < bestSide) best = frame;
            }
            if (best is null || best.PixelWidth == 0 || best.PixelHeight == 0) return (0, null);

            var native = (int)Math.Max(best.PixelWidth, best.PixelHeight);
            if (onlySize) return (native, null);

            // Escala manteniendo la proporción y centra en el cuadrado.
            var scale = (double)Size / native;
            var w = (uint)Math.Clamp(Math.Round(best.PixelWidth * scale), 1, Size);
            var h = (uint)Math.Clamp(Math.Round(best.PixelHeight * scale), 1, Size);
            var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
            var data = await best.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var src = data.DetachPixelData();

            var pixels = new byte[Size * Size * 4];
            var left = (Size - (int)w) / 2;
            var top = (Size - (int)h) / 2;
            for (var y = 0; y < h; y++)
                System.Buffer.BlockCopy(src, y * (int)w * 4, pixels, ((top + y) * Size + left) * 4, (int)w * 4);
            return (native, pixels);
        }
        catch
        {
            return (0, null);
        }
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        // Algunos servidores rechazan clientes sin User-Agent de navegador.
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36");
        return http;
    }

    private static bool IsSvg(Uri uri) =>
        uri.Scheme == "data"
            ? uri.OriginalString.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase)
            : uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
}

using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BeautyKit;

/// <summary>
/// La placa de video, compartida por todas las pestañas. Chromium dibuja cada frame en la GPU y nos pasa
/// la textura (sin copiarla a la memoria normal); la copiamos GPU→GPU a la pantalla (ver BrowserView.Gpu).
/// Todo se usa desde el hilo de UI, que es también el de Chromium (external message pump).
/// </summary>
internal static class Gpu
{
    private static ID3D11Device1? _device;
    private static ID3D11DeviceContext? _context;
    private static IDXGIFactory2? _factory;

    public static bool IsAvailable => _device is not null;

    /// <summary>Para el registro de diagnóstico (gpu.log): placa, cuadros mostrados y fallidos.</summary>
    public static string AdapterName { get; private set; } = "";
    public static long FramesPresented;
    public static long FramesFailed;
    public static string? LastError;
    public static ID3D11Device1 Device => _device ?? throw new InvalidOperationException("GPU no iniciada");
    public static ID3D11DeviceContext Context => _context ?? throw new InvalidOperationException("GPU no iniciada");
    public static IDXGIFactory2 Factory => _factory ?? throw new InvalidOperationException("GPU no iniciada");

    /// <summary>
    /// Crea el dispositivo en el adaptador predeterminado: el mismo que usa el proceso de GPU de Chromium
    /// (una textura compartida solo se puede abrir desde la misma placa).
    /// </summary>
    public static bool TryInitialize()
    {
        if (_device is not null) return true;
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (result.Failure || device is null || context is null)
            {
                Trace($"D3D11CreateDevice falló (0x{result.Code:X8})");
                return false;
            }

            _device = device.QueryInterface<ID3D11Device1>();
            device.Dispose();
            _context = context;

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            AdapterName = adapter.Description.Description;
            _factory = adapter.GetParent<IDXGIFactory2>();
            return true;
        }
        catch (Exception ex)
        {
            Trace("No se pudo iniciar la GPU: " + ex.Message);
            Shutdown();
            return false;
        }
    }

    public static void Shutdown()
    {
        _factory?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _factory = null;
        _context = null;
        _device = null;
    }

    /// <summary>Copia la textura compartida de Chromium a <paramref name="target"/> (la recrea si cambió el tamaño).</summary>
    public static void CopyShared(nint sharedHandle, ref ID3D11Texture2D? target)
    {
        using var shared = Device.OpenSharedResource1<ID3D11Texture2D>(sharedHandle);
        var desc = shared.Description;
        if (target is null || target.Description.Width != desc.Width || target.Description.Height != desc.Height || target.Description.Format != desc.Format)
        {
            target?.Dispose();
            target = Device.CreateTexture2D(new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
        }
        Context.CopyResource(target, shared);
        Context.Flush(); // la textura de Chromium solo vale durante el aviso: la copia tiene que salir ya
    }

    /// <summary>Le da a un SwapChainPanel de WinUI la cadena de imágenes donde dibujamos la página.</summary>
    public static unsafe void AttachToPanel(Microsoft.UI.Xaml.Controls.SwapChainPanel panel, IDXGISwapChain1? swapChain)
    {
        // ISwapChainPanelNative (microsoft.ui.xaml.media.dxinterop.h): SetSwapChain es el primer método propio.
        var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325");
        var unknown = ((WinRT.IWinRTObject)panel).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var native));
        try
        {
            var vtable = *(nint**)native;
            var setSwapChain = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[3];
            Marshal.ThrowExceptionForHR(setSwapChain(native, swapChain?.NativePointer ?? 0));
        }
        finally
        {
            Marshal.Release(native);
        }
    }

    public static void Trace(string message)
    {
        LastError = message;
        System.Diagnostics.Debug.WriteLine("[BeautyKit.Gpu] " + message);
        WriteLog(BrowserTab.FrameRate);
    }

    /// <summary>Deja una línea en %LOCALAPPDATA%\BeautyBrowser\gpu.log (se actualiza al iniciar, al presentar y al cerrar).</summary>
    public static void WriteLog(int frameRate)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BeautyBrowser");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "gpu.log"),
                $"{DateTime.Now:s} gpu={(BrowserTab.UseGpu ? "sí" : "no")} placa=\"{AdapterName}\" fps={frameRate} " +
                $"mostrados={FramesPresented} fallidos={FramesFailed} último_error=\"{LastError}\"" + Environment.NewLine);
        }
        catch { }
    }
}

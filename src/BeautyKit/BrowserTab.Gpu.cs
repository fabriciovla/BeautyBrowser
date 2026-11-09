using Vortice.Direct3D11;

namespace BeautyKit;

/// <summary>
/// Render por GPU: con <see cref="UseGpu"/> Chromium no copia los frames a la memoria normal, nos pasa su
/// textura de la placa de video (OnAcceleratedPaint). Guardamos una copia, también en la GPU, para poder
/// volver a mostrarla al cambiar de pestaña, y BrowserView la lleva a la pantalla.
/// </summary>
public sealed partial class BrowserTab
{
    /// <summary>Se decide al iniciar el motor: aceleración por hardware activada y GPU disponible.</summary>
    internal static bool UseGpu { get; set; }

    /// <summary>Cuadros por segundo que dibuja Chromium (la frecuencia del monitor, con GPU).</summary>
    internal static int FrameRate { get; set; } = 60;

    private ID3D11Texture2D? _gpuFrame;
    private ID3D11Texture2D? _gpuPopup;

    /// <summary>Último frame de la página, en la GPU.</summary>
    internal ID3D11Texture2D? GpuFrame => _gpuFrame;

    /// <summary>Último frame del popup (&lt;select&gt;, etc.), en la GPU.</summary>
    internal ID3D11Texture2D? GpuPopup => _gpuPopup;

    /// <summary>Llegó un frame nuevo por GPU: hay que volver a componer y presentar.</summary>
    internal event Action? GpuFrameArrived;

    /// <summary>El popup en píxeles físicos de la vista, o null si está cerrado.</summary>
    internal (int X, int Y, int Width, int Height)? PopupRectPx =>
        PopupBounds is { } b
            ? ((int)Math.Round(b.X * _scale), (int)Math.Round(b.Y * _scale), (int)Math.Round(b.Width * _scale), (int)Math.Round(b.Height * _scale))
            : null;

    private void AcceleratedPaint(bool popup, nint sharedHandle)
    {
        if (_disposed || sharedHandle == 0 || !Gpu.IsAvailable) return;
        try
        {
            if (popup) Gpu.CopyShared(sharedHandle, ref _gpuPopup);
            else Gpu.CopyShared(sharedHandle, ref _gpuFrame);
            GpuFrameArrived?.Invoke();
        }
        catch (Exception ex)
        {
            Gpu.FramesFailed++;
            Gpu.Trace("Frame por GPU perdido: " + ex.Message);
        }
    }

    private void DisposeGpu()
    {
        _gpuFrame?.Dispose();
        _gpuPopup?.Dispose();
        _gpuFrame = null;
        _gpuPopup = null;
    }
}

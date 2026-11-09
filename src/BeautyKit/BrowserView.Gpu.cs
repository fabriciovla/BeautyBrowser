using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace BeautyKit;

/// <summary>
/// Pantalla por GPU: un SwapChainPanel (la forma de WinUI de mostrar DirectX) al que copiamos el frame de la
/// pestaña, GPU→GPU, apenas Chromium lo termina. Con el popup encima si hay uno abierto. Sin pasar por la CPU.
/// </summary>
public sealed partial class BrowserView
{
    private const int SwapChainBuffers = 2;

    private SwapChainPanel? _gpuPanel;
    private IDXGISwapChain1? _swapChain;
    private Format _swapFormat;
    private float _swapScale;

    [MemberNotNull(nameof(_gpuPanel))]
    private void CreateGpuPanel(Grid layers)
    {
        _gpuPanel = new SwapChainPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _gpuPanel.CompositionScaleChanged += (_, _) => PresentGpu();
        layers.Children.Insert(0, _gpuPanel);
        _page.Visibility = Visibility.Collapsed;
        _popup.Visibility = Visibility.Collapsed;
        Unloaded += (_, _) => ReleaseSwapChain();
    }

    /// <summary>Copia el último frame de la pestaña (y su popup) a la pantalla.</summary>
    private void PresentGpu()
    {
        if (_gpuPanel is null)
        {
            if (!BrowserTab.UseGpu) return;
            CreateGpuPanel(_layers);
        }
        var frame = _tab?.GpuFrame;
        if (frame is null)
        {
            _gpuPanel.Visibility = Visibility.Collapsed; // fondo blanco hasta el primer frame
            return;
        }

        try
        {
            var desc = frame.Description;
            var scale = (float)(XamlRoot?.RasterizationScale ?? (_gpuPanel.CompositionScaleX > 0 ? _gpuPanel.CompositionScaleX : 1));

            // Tamaño real del frame en DIPs, anclado arriba a la izquierda (como el camino por CPU).
            _gpuPanel.Width = desc.Width / scale;
            _gpuPanel.Height = desc.Height / scale;
            _gpuPanel.Visibility = Visibility.Visible;

            EnsureSwapChain(desc.Width, desc.Height, desc.Format, scale);

            using (var back = _swapChain!.GetBuffer<ID3D11Texture2D>(0))
            {
                Gpu.Context.CopyResource(back, frame);
                if (_tab?.GpuPopup is { } popup && _tab.PopupRectPx is { } rect) DrawPopup(back, popup, rect, desc.Width, desc.Height);
            }
            _swapChain.Present(0, PresentFlags.None);
            if (++Gpu.FramesPresented == 1) Gpu.WriteLog(BrowserTab.FrameRate);
        }
        catch (Exception ex)
        {
            Gpu.FramesFailed++;
            Gpu.Trace("No se pudo mostrar el frame: " + ex.Message);
            ReleaseSwapChain(); // se vuelve a crear con el próximo frame
        }
    }

    private static void DrawPopup(ID3D11Texture2D back, ID3D11Texture2D popup, (int X, int Y, int Width, int Height) rect, uint width, uint height)
    {
        // Recorta el popup a la vista (CopySubresourceRegion no admite salirse).
        var pd = popup.Description;
        int left = Math.Max(0, -rect.X), top = Math.Max(0, -rect.Y);
        int x = Math.Max(0, rect.X), y = Math.Max(0, rect.Y);
        int right = (int)Math.Min(pd.Width, width - (uint)x + (uint)left);
        int bottom = (int)Math.Min(pd.Height, height - (uint)y + (uint)top);
        if (right <= left || bottom <= top || pd.Format != back.Description.Format) return;
        Gpu.Context.CopySubresourceRegion(back, 0, (uint)x, (uint)y, 0, popup, 0, new Box(left, top, 0, right, bottom, 1));
    }

    private void EnsureSwapChain(uint width, uint height, Format format, float scale)
    {
        if (_swapChain is null || _swapFormat != format)
        {
            ReleaseSwapChain();
            _swapChain = Gpu.Factory.CreateSwapChainForComposition(Gpu.Device, new SwapChainDescription1
            {
                Width = width,
                Height = height,
                Format = format,
                BufferCount = SwapChainBuffers,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipSequential,
                Scaling = Scaling.Stretch,
                AlphaMode = AlphaMode.Ignore,
            });
            _swapFormat = format;
            _swapScale = 0;
            Gpu.AttachToPanel(_gpuPanel!, _swapChain);
        }
        else
        {
            var desc = _swapChain.Description1;
            if (desc.Width != width || desc.Height != height)
                _swapChain.ResizeBuffers(SwapChainBuffers, width, height, format, SwapChainFlags.None).CheckError();
        }

        // La cadena está en píxeles físicos: la achicamos a DIPs para que se vea 1:1, sin estirarse.
        if (Math.Abs(_swapScale - scale) > 0.0001f)
        {
            using var swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
            swapChain2.MatrixTransform = Matrix3x2.CreateScale(1 / scale);
            _swapScale = scale;
        }
    }

    private void ReleaseSwapChain()
    {
        if (_swapChain is null) return;
        if (_gpuPanel is not null)
        {
            try { Gpu.AttachToPanel(_gpuPanel, null); } catch { }
        }
        _swapChain.Dispose();
        _swapChain = null;
    }
}

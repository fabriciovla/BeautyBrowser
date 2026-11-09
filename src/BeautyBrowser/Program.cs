using BeautyKit;

namespace BeautyBrowser;

/// <summary>
/// Punto de entrada propio. BeautyBrowser.exe hace dos trabajos:
/// - Si Chromium lo lanza como proceso auxiliar (render, GPU, red… llegan con "--type=…"),
///   corre eso y termina, sin abrir ventana.
/// - Si no, abre el navegador normal (el Main que genera WinUI).
/// Así los procesos auxiliares usan el mismo .NET que ya viene adentro de la app y no
/// dependen de que la PC tenga .NET instalado.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var subprocessExit = BrowserEngine.RunSubprocessIfRequested(args);
        if (subprocessExit >= 0) return subprocessExit;

        XamlGeneratedProgram.XamlGeneratedMain();
        return 0;
    }
}

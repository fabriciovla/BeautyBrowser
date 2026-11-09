using System.Windows;

namespace BeautyInstaller;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Modo prueba (sin ventana): extrae la app en una carpeta cualquiera, sin accesos ni registro.
        //   BeautyBrowserSetup.exe --test-install C:\ruta\de\prueba
        var index = Array.IndexOf(e.Args, "--test-install");
        if (index >= 0 && index + 1 < e.Args.Length)
        {
            var code = 0;
            try
            {
                await Installer.ExtractAsync(e.Args[index + 1], new Progress<double>());
            }
            catch
            {
                code = 1;
            }
            Shutdown(code);
            return;
        }

        // Vista previa (sin ventana): dibuja una pantalla a un PNG.
        //   BeautyBrowserSetup.exe --preview cover|installing|welcome0|welcome1|welcome2 C:\ruta\imagen.png
        index = Array.IndexOf(e.Args, "--preview");
        if (index >= 0 && index + 2 < e.Args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = 0;
            try
            {
                SetupWindow.RenderPreview(e.Args[index + 1], e.Args[index + 2]);
            }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(e.Args[index + 2] + ".error.txt", ex.ToString());
                code = 1;
            }
            Shutdown(code);
            return;
        }

        new SetupWindow().Show();
    }
}

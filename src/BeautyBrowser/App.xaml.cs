using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace BeautyBrowser;

public partial class App : Application
{
    private static Window? _window;
    private static Mutex? _singleInstance;

    /// <summary>Se pidió reiniciar (ej. para aplicar la aceleración por hardware).</summary>
    public static bool RestartRequested { get; private set; }

    public App()
    {
        CrashLog.Install(this);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Una sola instancia: Chromium no puede abrir el mismo perfil dos veces. Si ya hay un
        // BeautyBrowser abierto (instalado o de desarrollo), lo traemos al frente y salimos.
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\BeautyBrowser.SingleInstance", out var firstInstance);
        if (!firstInstance)
        {
            BringExistingToFront();
            Exit();
            return;
        }

        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            CrashLog.Write("OnLaunched", ex);
            throw;
        }
    }

    /// <summary>
    /// Reinicia BeautyBrowser: cierra la ventana (se guarda la sesión y se apaga Chromium) y, recién
    /// después, abre la app de nuevo (ver MainWindow.Shutdown). Con "continuar donde lo dejaste",
    /// vuelven las mismas pestañas.
    /// </summary>
    public static void Restart()
    {
        RestartRequested = true;
        _window?.Close();
    }

    /// <summary>Suelta la marca de "ya hay uno abierto" (antes de relanzar la app al reiniciar).</summary>
    public static void ReleaseSingleInstance()
    {
        _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _singleInstance = null;
    }

    private static void BringExistingToFront()
    {
        var current = (uint)Environment.ProcessId;
        var hWnd = nint.Zero;
        while ((hWnd = FindWindowEx(0, hWnd, "WinUIDesktopWin32WindowClass", null)) != 0)
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == current) continue;
            ShowWindow(hWnd, SW_RESTORE);
            SetForegroundWindow(hWnd);
            break;
        }
    }

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}

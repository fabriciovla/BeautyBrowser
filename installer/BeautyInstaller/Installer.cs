using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace BeautyInstaller;

/// <summary>
/// Lo que hace el instalador, paso por paso: cerrar BeautyBrowser si está abierto, extraer la app
/// (viaja adentro del instalador como payload.zip), crear el acceso en Inicio y registrarla en
/// Configuración → Aplicaciones. Todo para el usuario actual, sin permisos de administrador.
/// Tus datos (historial, ajustes, sesión) viven en %LOCALAPPDATA%\BeautyBrowser y no se tocan.
/// </summary>
public static class Installer
{
    public const string AppName = "BeautyBrowser";
    public const string AppExe = "BeautyBrowser.exe";
    public const string Version = "0.1.1";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BeautyBrowser";

    public static string InstallDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    private static string Exe => Path.Combine(InstallDir, AppExe);

    private static string StartMenuShortcut { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), $"{AppName}.lnk");

    private static string DesktopShortcut { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk");

    public static bool HasPayload => Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") is not null;

    /// <summary>Ya estaba instalado: esta vez es una actualización y se saltea la bienvenida.</summary>
    public static bool IsUpdate => File.Exists(Exe);

    public static bool HasDesktopShortcut => File.Exists(DesktopShortcut);

    /// <summary>Lo que ocupa la app ya instalada, ej. "596 MB".</summary>
    public static string InstalledSize
    {
        get
        {
            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
            if (payload is null) return "";
            using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
            return $"{Math.Ceiling(zip.Entries.Sum(e => e.Length) / 1048576.0)} MB";
        }
    }

    /// <summary>Cierra BeautyBrowser con normalidad (así guarda la sesión) y espera a que termine.</summary>
    public static async Task CloseRunningAsync()
    {
        var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppExe))
            .Where(p =>
            {
                try { return p.MainModule?.FileName.StartsWith(InstallDir, StringComparison.OrdinalIgnoreCase) == true; }
                catch { return false; }
            });
        foreach (var process in running)
        {
            CloseMainWindow(process);
            if (!await Task.Run(() => process.WaitForExit(8000))) process.Kill(entireProcessTree: true);
        }
    }

    private static void CloseMainWindow(Process process)
    {
        // WinUI 3: buscamos la ventana real (Process.MainWindowHandle puede apuntar a una ventana auxiliar).
        var hWnd = nint.Zero;
        while ((hWnd = FindWindowEx(0, hWnd, "WinUIDesktopWin32WindowClass", null)) != 0)
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == (uint)process.Id) PostMessage(hWnd, 0x0010 /* WM_CLOSE */, 0, 0);
        }
        if (process.MainWindowHandle != 0) process.CloseMainWindow();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string lpszClass, string? lpszWindow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    /// <summary>Extrae la app en <paramref name="targetDir"/> informando el avance (0 a 1).</summary>
    public static async Task ExtractAsync(string targetDir, IProgress<double> progress, CancellationToken cancel = default)
    {
        await using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                                  ?? throw new InvalidOperationException("El instalador no trae la app adentro.");
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);

        var total = Math.Max(1, zip.Entries.Sum(e => e.Length));
        long done = 0;
        var buffer = new byte[1 << 20];
        Directory.CreateDirectory(targetDir);
        var root = Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar;

        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            var destination = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // nada fuera de la carpeta

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = await OpenForWriteAsync(destination);
            int read;
            while ((read = await input.ReadAsync(buffer, cancel)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                done += read;
                progress.Report((double)done / total);
            }
        }
        progress.Report(1);
    }

    /// <summary>Un archivo de una app recién cerrada puede quedar trabado un momento: reintenta.</summary>
    private static async Task<FileStream> OpenForWriteAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            }
            catch (IOException) when (attempt < 10)
            {
                await Task.Delay(300);
            }
        }
    }

    public static void CreateStartMenuShortcut() => CreateShortcut(StartMenuShortcut);

    public static void SetDesktopShortcut(bool on)
    {
        if (on) CreateShortcut(DesktopShortcut);
        else if (File.Exists(DesktopShortcut)) File.Delete(DesktopShortcut);
    }

    /// <summary>Desinstalador y entrada en Configuración → Aplicaciones.</summary>
    public static void Register()
    {
        var uninstaller = Path.Combine(InstallDir, "uninstall.cmd");
        File.WriteAllText(uninstaller, UninstallScript());

        var sizeKb = new DirectoryInfo(InstallDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024;
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", AppName);
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", AppName);
        key.SetValue("DisplayIcon", Exe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", $"cmd.exe /c \"\"{uninstaller}\"\"");
        key.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public static void Launch() =>
        Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = true, WorkingDirectory = InstallDir });

    /// <summary>
    /// Desinstalador: cierra la app, borra accesos y registro, y borra la carpeta desde un proceso aparte
    /// (el script vive adentro). Tus datos en %LOCALAPPDATA%\BeautyBrowser se conservan.
    /// </summary>
    private static string UninstallScript() => $"""
        @echo off
        rem Desinstala BeautyBrowser. Tus datos (historial, ajustes, sesion) en %LOCALAPPDATA%\BeautyBrowser se conservan.
        taskkill /im {AppExe} /f >nul 2>&1
        del "{StartMenuShortcut}" >nul 2>&1
        del "{DesktopShortcut}" >nul 2>&1
        reg delete "HKCU\{UninstallKey}" /f >nul 2>&1
        start "" /min cmd /c timeout /t 2 /nobreak ^>nul ^& rmdir /s /q "{InstallDir}"
        """;

    private static void CreateShortcut(string path)
    {
        // WScript.Shell es la forma más simple de escribir un .lnk sin declarar COM propio.
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell no disponible");
        var shell = Activator.CreateInstance(shellType)!;
        try
        {
            var link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path])!;
            var linkType = link.GetType();
            void Set(string name, object value) => linkType.InvokeMember(name, BindingFlags.SetProperty, null, link, [value]);
            Set("TargetPath", Exe);
            Set("WorkingDirectory", InstallDir);
            Set("Description", "Navegador web");
            Set("IconLocation", Exe + ",0");
            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}

using System.Text.Json;

namespace BeautyBrowser.Services;

/// <summary>Guarda y lee archivos JSON en %LOCALAPPDATA%\BeautyBrowser.</summary>
internal static class JsonStore
{
    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BeautyBrowser");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static T Load<T>(string fileName) where T : new()
    {
        try
        {
            var path = Path.Combine(Folder, fileName);
            if (!File.Exists(path)) return new T();
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch
        {
            return new T(); // archivo corrupto o de otra versión: empezamos de cero
        }
    }

    public static void Save<T>(string fileName, T value)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, fileName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
            File.Move(temp, path, overwrite: true); // escritura atómica
        }
        catch
        {
            // No poder guardar no debe romper la navegación.
        }
    }
}

using System.IO.Compression;
using System.Reflection;

namespace MZ7Zapret.Core;

/// <summary>Распаковывает встроенные в exe браузерные расширения (Chrome/Edge и Firefox) в %APPDATA%\MZ7Zapret\extension.</summary>
public static class ExtensionInstaller
{
    public static string ChromeDir => Path.Combine(AppPaths.ExtensionDir, "chrome");
    public static string FirefoxDir => Path.Combine(AppPaths.ExtensionDir, "firefox");

    public static void EnsureExtracted()
    {
        Extract("MZ7Zapret.extension-chrome.zip", ChromeDir);
        Extract("MZ7Zapret.extension-firefox.zip", FirefoxDir);
    }

    private static void Extract(string resourceName, string destDir)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null) { Log.Warn("Встроенное расширение не найдено: " + resourceName); return; }
            if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
            Directory.CreateDirectory(destDir);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string target = Path.Combine(destDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var es = entry.Open();
                using var fs = File.Create(target);
                es.CopyTo(fs);
            }
        }
        catch (Exception ex) { Log.Warn("Расширение " + resourceName + ": " + ex.Message); }
    }
}

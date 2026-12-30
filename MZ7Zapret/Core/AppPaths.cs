using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MZ7Zapret.Core;

public static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MZ-7 Zapret");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LastPickFile => Path.Combine(DataDir, "lastpick.json");
    public static string LastDnsFile => Path.Combine(DataDir, "lastdns.json");
    public static string DnsBackupFile => Path.Combine(DataDir, "dns-backup.json");
    public static string DnsStateFile => Path.Combine(DataDir, "dns-state.json");
    public static string DnsCacheFile => Path.Combine(DataDir, "dns-cache.json");
    public static string ExtensionDir => Path.Combine(DataDir, "extension");
    public static string LogFile => Path.Combine(DataDir, "mz7zapret.log");
    public static string TempDir
    {
        get
        {
            var d = Path.Combine(Path.GetTempPath(), "MZ7Zapret");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static void EnsureDataDir()
    {
        try { Directory.CreateDirectory(DataDir); } catch { }
    }
}

public sealed class AppSettings
{
    public string? ZapretPath { get; set; }
    public string Strategy { get; set; } = "general.bat";
    public bool AutoUpdate { get; set; } = true;
    public bool CheckUpdatesOnStart { get; set; } = true;
    public string IpSetMode { get; set; } = "none"; // none | loaded | any
    public bool StartWithWindows { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool RightClickCapture { get; set; } = true;
    public bool HotkeysEnabled { get; set; } = true;
    public DateTime? LastResolveUtc { get; set; }
    public string? RemoteTag { get; set; }
    public string? RemoteZipUrl { get; set; }
    public string? RemotePageUrl { get; set; }
    public string? RemoteNotes { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }
    public bool BannerDismissed { get; set; }

    // DNS-автоподбор
    public bool DnsAutoStart { get; set; }
    public string? DnsProviderId { get; set; }
    public string? DnsProviderName { get; set; }
    public double DnsLatencyMs { get; set; }
    public bool DnsApplied { get; set; }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts);
                if (s != null)
                {
                    if (s.IpSetMode is not ("none" or "loaded" or "any")) s.IpSetMode = "none";
                    if (string.IsNullOrWhiteSpace(s.Strategy)) s.Strategy = "general.bat";
                    return s;
                }
            }
        }
        catch (Exception ex) { Log.Warn("Не удалось прочитать настройки: " + ex.Message); }
        return new AppSettings();
    }

    public static void Save(AppSettings s)
    {
        try
        {
            AppPaths.EnsureDataDir();
            var tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, JsonOpts));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex) { Log.Warn("Не удалось сохранить настройки: " + ex.Message); }
    }

    public static T? LoadJson<T>(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonOpts) : default; }
        catch { return default; }
    }

    public static void SaveJson<T>(string file, T value)
    {
        try
        {
            AppPaths.EnsureDataDir();
            File.WriteAllText(file, JsonSerializer.Serialize(value, JsonOpts));
        }
        catch { }
    }
}

public static class Log
{
    private static readonly object Sync = new();
    private static readonly LinkedList<string> Lines = new();

    public static event Action<string>? LineAdded;

    public static void Info(string message) => Add(message);
    public static void Warn(string message) => Add("! " + message);

    private static void Add(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        lock (Sync)
        {
            Lines.AddLast(line);
            while (Lines.Count > 250) Lines.RemoveFirst();
        }
        try
        {
            AppPaths.EnsureDataDir();
            File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch { }
        try { LineAdded?.Invoke(line); } catch { }
    }

    public static string[] Snapshot()
    {
        lock (Sync) return Lines.ToArray();
    }
}

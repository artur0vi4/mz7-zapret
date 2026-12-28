using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

public sealed class StrategyInfo
{
    public string FileName { get; set; } = "";
    public string BatName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Badge { get; set; } = "";
    public string BadgeKind { get; set; } = "none"; // none | cyan | violet | amber | danger
    public bool NotRecommended { get; set; }
    public int Order { get; set; }
    public string DisplayName => $"{BatName} — {Title}";
}

public sealed class ZapretInstall
{
    public string Root { get; }
    public ZapretInstall(string root) { Root = Path.GetFullPath(root); }

    public string BinDir => Path.Combine(Root, "bin");
    public string ListsDir => Path.Combine(Root, "lists");
    public string LuaDir => Path.Combine(Root, "lua");
    public string UtilsDir => Path.Combine(Root, "utils");
    public string Winws2Path => Path.Combine(BinDir, "winws2.exe");
    public string ServiceBatPath => Path.Combine(Root, "service.bat");

    public static bool IsValid(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            return File.Exists(Path.Combine(dir, "bin", "winws2.exe"))
                && File.Exists(Path.Combine(dir, "service.bat"));
        }
        catch { return false; }
    }

    /// <summary>Ищет установку zapret: сохранённый путь, рядом с exe, соседние папки, затем беглый поиск по дискам.</summary>
    public static string? Detect(string? saved)
    {
        var candidates = new List<string>();
        void Add(string? d)
        {
            if (!string.IsNullOrWhiteSpace(d) && !candidates.Contains(d, StringComparer.OrdinalIgnoreCase))
                candidates.Add(d!);
        }

        Add(saved);

        string exeDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        Add(exeDir);
        Add(Path.Combine(exeDir, "zapret"));
        try
        {
            foreach (var d in Directory.GetDirectories(exeDir)) Add(d);
            var parent = Directory.GetParent(exeDir)?.FullName;
            if (parent != null)
            {
                Add(parent);
                foreach (var d in Directory.GetDirectories(parent).Where(x => Path.GetFileName(x).Contains("zapret", StringComparison.OrdinalIgnoreCase)))
                    Add(d);
            }
        }
        catch { }

        // Частые места
        Add(@"E:\BlackBox\ZapretGitHub");
        try
        {
            if (Directory.Exists(@"E:\BlackBox\ZapretGitHub"))
                foreach (var d in Directory.GetDirectories(@"E:\BlackBox\ZapretGitHub").OrderByDescending(x => x))
                    Add(d);
        }
        catch { }

        foreach (var c in candidates)
            if (IsValid(c)) return Path.GetFullPath(c);

        // Беглый поиск по фиксированным дискам (до 3 уровней, только папки со словом zapret в имени)
        try
        {
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "MSOCache" };
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var queue = new Queue<(string dir, int depth)>();
                queue.Enqueue((drive.RootDirectory.FullName, 0));
                int inspected = 0;
                while (queue.Count > 0 && inspected < 1500)
                {
                    var (dir, depth) = queue.Dequeue();
                    inspected++;
                    if (depth >= 3) continue;
                    string[] subs;
                    try { subs = Directory.GetDirectories(dir); } catch { continue; }
                    foreach (var sub in subs)
                    {
                        var name = Path.GetFileName(sub);
                        if (name.StartsWith("$") || name.StartsWith(".")) continue;
                        if (depth == 0 && skip.Contains(name)) continue;
                        if (name.Contains("zapret", StringComparison.OrdinalIgnoreCase))
                        {
                            if (IsValid(sub)) return Path.GetFullPath(sub);
                            try
                            {
                                foreach (var inner in Directory.GetDirectories(sub))
                                    if (IsValid(inner)) return Path.GetFullPath(inner);
                            }
                            catch { }
                        }
                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
        }
        catch { }

        return null;
    }

    public string LocalVersion
    {
        get
        {
            try
            {
                if (File.Exists(ServiceBatPath))
                {
                    var head = File.ReadLines(ServiceBatPath).Take(40);
                    foreach (var line in head)
                    {
                        var m = Regex.Match(line, @"LOCAL_VERSION\s*=\s*([^\s\r\n]+)", RegexOptions.IgnoreCase);
                        if (m.Success) return m.Groups[1].Value.Trim('"', ' ');
                    }
                }
            }
            catch { }
            var name = Path.GetFileName(Root);
            var mm = Regex.Match(name, @"(\d+(?:\.\d+)+[A-Za-z0-9.\-]*)");
            return mm.Success ? mm.Groups[1].Value : "0.0.0";
        }
    }

    public string GetRegisteredStrategyName()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("reg.exe",
                @"query ""HKLM\System\CurrentControlSet\Services\zapret"" /v zapret-discord-youtube")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p == null) return "";
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            var m = Regex.Match(text, @"zapret-discord-youtube\s+REG_SZ\s+(.+)");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        catch { return ""; }
    }

    public List<StrategyInfo> GetStrategies()
    {
        var list = new List<StrategyInfo>();
        try
        {
            if (!Directory.Exists(Root)) return list;
            foreach (var file in Directory.GetFiles(Root, "*.bat"))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("service", StringComparison.OrdinalIgnoreCase)) continue;
                var bat = Path.GetFileNameWithoutExtension(name);
                if (!bat.StartsWith("general", StringComparison.OrdinalIgnoreCase)) continue;
                var info = Describe(bat);
                info.FileName = name;
                try
                {
                    var head = File.ReadLines(file).Take(12);
                    if (head.Any(l => l.Contains("NOT RECOMMENDED", StringComparison.OrdinalIgnoreCase)))
                    {
                        info.NotRecommended = true;
                        if (string.IsNullOrEmpty(info.Badge)) { info.Badge = "NOT RECOMMENDED"; info.BadgeKind = "danger"; }
                    }
                }
                catch { }
                list.Add(info);
            }
        }
        catch (Exception ex) { Log.Warn("Ошибка чтения стратегий: " + ex.Message); }
        return list.OrderBy(s => NaturalKey(s.BatName), StringComparer.OrdinalIgnoreCase).ThenBy(s => s.BatName).ToList();
    }

    private static StrategyInfo Describe(string bat)
    {
        var info = new StrategyInfo { BatName = bat };
        string lower = bat.ToLowerInvariant();
        if (lower == "general")
        {
            info.Title = "Основная"; info.Subtitle = "Базовая рекомендуемая стратегия"; info.Badge = "РЕКОМЕНДУЕТСЯ"; info.BadgeKind = "cyan";
        }
        else if (lower.StartsWith("general (alt"))
        {
            var suffix = lower.Contains("tls") ? "TLS" : lower.Contains("simple") ? "SIMPLE FAKE" : lower.Contains("exp") ? "EXP" : "ALT";
            string num = Regex.Match(bat, @"(\d+)\s*\)").Groups[1].Value;
            if (num == "5") { info.Title = "Альтернативная ALT5"; info.Subtitle = "Альтернатива №5 · Flowseal не рекомендует"; info.Badge = "NOT RECOMMENDED"; info.BadgeKind = "danger"; info.NotRecommended = true; }
            else if (num.Length > 0) { info.Title = "Альтернативная"; info.Subtitle = $"ALT{num} · альтернативная стратегия №{num}"; info.Badge = "ALT"; info.BadgeKind = "violet"; }
            else { info.Title = "Альтернативная"; info.Subtitle = "ALT · альтернативная стратегия"; info.Badge = "ALT"; info.BadgeKind = "violet"; }
        }
        else if (lower.StartsWith("general (fake tls auto"))
        {
            string num = Regex.Match(bat, @"(\d+)\s*\)").Groups[1].Value;
            info.Title = num.Length > 0 ? $"FAKE TLS AUTO ALT{num}" : "FAKE TLS AUTO";
            info.Subtitle = "Авто-подбор фейка TLS"; info.Badge = "AUTO"; info.BadgeKind = "cyan";
        }
        else if (lower.StartsWith("general (simple fake"))
        {
            string num = Regex.Match(bat, @"(\d+)\s*\)").Groups[1].Value;
            info.Title = num.Length > 0 ? $"SIMPLE FAKE ALT{num}" : "SIMPLE FAKE";
            info.Subtitle = "Простой фейковый пакет"; info.Badge = "SIMPLE"; info.BadgeKind = "violet";
        }
        else if (lower.StartsWith("general (exp"))
        {
            info.Title = "EXP"; info.Subtitle = "Экспериментальная стратегия"; info.Badge = "EXP"; info.BadgeKind = "amber";
        }
        else
        {
            info.Title = bat; info.Subtitle = "Стратегия zapret";
        }
        return info;
    }

    private static string NaturalKey(string s) => Regex.Replace(s, @"\d+", m => m.Value.PadLeft(8, '0')).ToLowerInvariant();
}

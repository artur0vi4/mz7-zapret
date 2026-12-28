using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

public enum ListKind { Black, White }

public sealed class DomainItem
{
    public string Domain { get; set; } = "";
    public List<string> Ips { get; set; } = new();
    public ListKind Kind { get; set; }
}

public sealed class AddResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string Value { get; set; } = "";
    public bool IsIp { get; set; }
    public bool Already { get; set; }
    public bool MovedFromOther { get; set; }
    public int IpCount { get; set; }
    public string List { get; set; } = "black";
    public List<string> Ips { get; set; } = new();
}

public sealed class RefreshResult
{
    public int Domains;
    public int Resolved;
    public int Failed;
    public int TotalIps;
}

/// <summary>
/// Управляет пользовательскими списками:
///   list-general-user.txt + ipset-all-user.txt   (чёрный список → обход)
///   list-exclude-user.txt + ipset-exclude-user.txt (белый список → исключение)
/// и собирает ipset-all.txt из официальной базы (.backup) + пользовательских IP.
/// </summary>
public sealed class ListManager
{
    public const string PlaceholderDomain = "domain.example.abc";
    public const string PlaceholderIp = "203.0.113.113/32";
    private const string OfficialIpSetUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings _settings;

    public string? Root { get; private set; }
    public string ListsDir => Root == null ? "" : Path.Combine(Root, "lists");
    public List<DomainItem> Black { get; private set; } = new();
    public List<DomainItem> White { get; private set; } = new();
    public List<string> ManualBlack { get; private set; } = new();
    public List<string> ManualWhite { get; private set; } = new();

    public event Action? Changed;

    public ListManager(AppSettings settings) { _settings = settings; }

    public bool Attached => Root != null && Directory.Exists(ListsDir);
    public string IpSetMode => _settings.IpSetMode;

    public static string DetectIpSetMode(string root)
    {
        try
        {
            string f = Path.Combine(root, "lists", "ipset-all.txt");
            if (!File.Exists(f)) return "none";
            string text = File.ReadAllText(f, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return "any";
            if (text.Contains(PlaceholderIp)) return "none";
            return "loaded";
        }
        catch { return "none"; }
    }

    public async Task AttachAsync(string root, AppSettings settings, bool adoptIpSetMode)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _settings = settings;
            Root = root;
            Directory.CreateDirectory(ListsDir);
            if (adoptIpSetMode)
            {
                settings.IpSetMode = DetectIpSetMode(root);
                SettingsStore.Save(settings);
            }
            LoadCore();
            SaveAllCore();
            Log.Info($"Списки подключены: чёрный {Black.Count} доменов, белый {White.Count} доменов");
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public void Detach()
    {
        Root = null;
        Black = new(); White = new(); ManualBlack = new(); ManualWhite = new();
        Changed?.Invoke();
    }

    // ================= LOAD =================

    private string FileOf(ListKind kind) => Path.Combine(ListsDir, kind == ListKind.Black ? "list-general-user.txt" : "list-exclude-user.txt");
    private string IpFileOf(ListKind kind) => Path.Combine(ListsDir, kind == ListKind.Black ? "ipset-all-user.txt" : "ipset-exclude-user.txt");

    private void LoadCore()
    {
        Black = ReadDomains(FileOf(ListKind.Black), ListKind.Black);
        White = ReadDomains(FileOf(ListKind.White), ListKind.White);
        ManualBlack = ReadIps(IpFileOf(ListKind.Black), Black);
        ManualWhite = ReadIps(IpFileOf(ListKind.White), White);
    }

    private static List<DomainItem> ReadDomains(string file, ListKind kind)
    {
        var list = new List<DomainItem>();
        if (!File.Exists(file)) return list;
        try
        {
            foreach (var raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                var t = raw.Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                if (t.Equals(PlaceholderDomain, StringComparison.OrdinalIgnoreCase)) continue;
                if (list.Any(d => d.Domain.Equals(t, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(new DomainItem { Domain = t, Kind = kind });
            }
        }
        catch (Exception ex) { Log.Warn("Чтение " + Path.GetFileName(file) + ": " + ex.Message); }
        return list;
    }

    private static List<string> ReadIps(string file, List<DomainItem> domains)
    {
        var manual = new List<string>();
        if (!File.Exists(file)) return manual;
        try
        {
            var map = new Dictionary<string, DomainItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in domains) map[d.Domain] = d;
            string? current = null;
            bool inKnownBlock = false, inOrphanBlock = false;
            foreach (var raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                var t = raw.Trim();
                if (t.Length == 0) continue;
                if (t.StartsWith("#"))
                {
                    var m = Regex.Match(t, @"^#\s*@domain\s+(\S+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        current = m.Groups[1].Value;
                        inKnownBlock = map.ContainsKey(current);
                        inOrphanBlock = !inKnownBlock;
                    }
                    else
                    {
                        // заголовок / # manual — конец блока домена
                        current = null; inKnownBlock = false; inOrphanBlock = false;
                    }
                    continue;
                }
                if (!DomainUtil.TryNormalizeIp(t, out var cidr)) continue;
                if (cidr == PlaceholderIp && !inKnownBlock) continue;
                if (inKnownBlock && current != null)
                {
                    var node = map[current];
                    if (!node.Ips.Contains(cidr)) node.Ips.Add(cidr);
                }
                else if (!inOrphanBlock)
                {
                    if (!manual.Contains(cidr)) manual.Add(cidr);
                }
            }
        }
        catch (Exception ex) { Log.Warn("Чтение " + Path.GetFileName(file) + ": " + ex.Message); }
        return manual;
    }

    // ================= ADD / REMOVE =================

    /// <summary>Добавляет одну запись (домен/URL или IP/CIDR) в чёрный или белый список.</summary>
    public async Task<AddResult> AddEntryAsync(ListKind kind, string raw)
    {
        if (!DomainUtil.TryNormalizeEntry(raw, out bool isIp, out var value))
            return new AddResult { Ok = false, Message = "Не похоже на домен или IP", List = kind == ListKind.Black ? "black" : "white" };

        AddResult result;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return new AddResult { Ok = false, Message = "Zapret не найден" };
            result = await AddCoreAsync(kind, isIp, value).ConfigureAwait(false);
            if (result.Ok) SaveAllCore();
        }
        finally { _gate.Release(); }
        if (result.Ok) Changed?.Invoke();
        return result;
    }

    /// <summary>Ищет в тексте домены/URL/IP и добавляет все (для расширения, горячих клавиш, попапа).</summary>
    public async Task<List<AddResult>> AddFromTextAsync(ListKind kind, string text)
    {
        var cands = DomainUtil.ExtractCandidates(text);
        if (cands.Count == 0)
            return new List<AddResult> { new() { Ok = false, Message = "В тексте не нашёл домен или IP", List = kind == ListKind.Black ? "black" : "white" } };

        var results = new List<AddResult>();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return new List<AddResult> { new() { Ok = false, Message = "Zapret не найден" } };
            foreach (var (isIp, value) in cands)
            {
                var r = await AddCoreAsync(kind, isIp, value).ConfigureAwait(false);
                results.Add(r);
            }
            SaveAllCore();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return results;
    }

    private async Task<AddResult> AddCoreAsync(ListKind kind, bool isIp, string value)
    {
        string listName = kind == ListKind.Black ? "black" : "white";
        string listTitle = kind == ListKind.Black ? "чёрный список" : "белый список";
        string otherTitle = kind == ListKind.Black ? "белый список" : "чёрный список";
        string otherGen = kind == ListKind.Black ? "белого списка" : "чёрного списка";
        var res = new AddResult { Ok = true, Value = value, IsIp = isIp, List = listName };

        if (isIp)
        {
            var manual = kind == ListKind.Black ? ManualBlack : ManualWhite;
            if (manual.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                res.Already = true;
                res.Message = $"{value} уже в списке IP ({listTitle})";
            }
            else
            {
                manual.Add(value);
                res.Message = $"{value} добавлен в {listTitle}";
            }
            res.IpCount = 1;
            res.Ips.Add(value);
            return res;
        }

        var own = kind == ListKind.Black ? Black : White;
        var other = kind == ListKind.Black ? White : Black;

        var movedFromOther = other.FirstOrDefault(d => d.Domain.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (movedFromOther != null)
        {
            other.Remove(movedFromOther);
            res.MovedFromOther = true;
        }

        var existing = own.FirstOrDefault(d => d.Domain.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            res.Already = true;
            res.DomainItemRef(existing);
        }
        else
        {
            existing = new DomainItem { Domain = value, Kind = kind };
            own.Add(existing);
        }

        // Резолвим IP (не блокируя UI-поток)
        List<string> ips = new();
        try
        {
            var rr = await DnsResolver.ResolveAsync(value).ConfigureAwait(false);
            ips = rr.Cidrs;
        }
        catch (Exception ex) { Log.Warn($"DNS {value}: {ex.Message}"); }
        existing.Ips = ips;
        res.Ips = new List<string>(ips);
        res.IpCount = ips.Count;

        string tail = ips.Count > 0 ? $" · IP: {ips.Count}" : " · IP не найдены (DNS)";
        if (res.MovedFromOther)
            res.Message = $"{value} перенесён из {otherGen} в {listTitle}{tail}";
        else if (res.Already)
            res.Message = $"{value} уже в {listTitle} · IP обновлены{tail}";
        else
            res.Message = $"{value} добавлен в {listTitle}{tail}";
        return res;
    }

    public async Task<AddResult> RemoveDomainAsync(ListKind kind, string domain)
    {
        AddResult res = new() { List = kind == ListKind.Black ? "black" : "white", Value = domain };
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return new AddResult { Ok = false, Message = "Zapret не найден" };
            var own = kind == ListKind.Black ? Black : White;
            var node = own.FirstOrDefault(d => d.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase));
            if (node == null) { res.Ok = false; res.Message = "Не найдено"; return res; }
            own.Remove(node);
            SaveAllCore();
            res.Ok = true; res.Message = $"{domain} удалён из {(kind == ListKind.Black ? "чёрного" : "белого")} списка";
        }
        finally { _gate.Release(); }
        if (res.Ok) Changed?.Invoke();
        return res;
    }

    public async Task<AddResult> RemoveManualIpAsync(ListKind kind, string cidr)
    {
        AddResult res = new() { List = kind == ListKind.Black ? "black" : "white", Value = cidr, IsIp = true };
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return new AddResult { Ok = false, Message = "Zapret не найден" };
            var manual = kind == ListKind.Black ? ManualBlack : ManualWhite;
            int idx = manual.FindIndex(x => x.Equals(cidr, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) { res.Ok = false; res.Message = "Не найдено"; return res; }
            manual.RemoveAt(idx);
            SaveAllCore();
            res.Ok = true; res.Message = $"{cidr} удалён";
        }
        finally { _gate.Release(); }
        if (res.Ok) Changed?.Invoke();
        return res;
    }

    // ================= REFRESH / IPSET =================

    public async Task<RefreshResult> RefreshAllIpsAsync()
    {
        var rr = new RefreshResult();
        List<DomainItem> snapshot;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return rr;
            snapshot = Black.Concat(White).Where(d => !d.Domain.StartsWith("^") && !d.Domain.StartsWith("!")).ToList();
            rr.Domains = snapshot.Count;
        }
        finally { _gate.Release(); }
        if (snapshot.Count == 0)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Attached) { _settings.LastResolveUtc = DateTime.UtcNow; SettingsStore.Save(_settings); SaveAllCore(); }
            }
            finally { _gate.Release(); }
            return rr;
        }

        // Резолвим вне блокировки, чтобы добавление записей в UI не ждало
        var resolved = new ConcurrentDictionary<DomainItem, List<string>>();
        using var sem = new SemaphoreSlim(8, 8);
        var tasks = snapshot.Select(async node =>
        {
            await sem.WaitAsync().ConfigureAwait(false);
            try
            {
                List<string> ips = new();
                try { ips = (await DnsResolver.ResolveAsync(node.Domain).ConfigureAwait(false)).Cidrs; } catch { }
                resolved[node] = ips;
                if (ips.Count > 0) Interlocked.Increment(ref rr.Resolved); else Interlocked.Increment(ref rr.Failed);
            }
            finally { sem.Release(); }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return rr;
            int totalIps = 0;
            foreach (var node in snapshot)
            {
                if (resolved.TryGetValue(node, out var ips))
                {
                    if (Black.Contains(node) || White.Contains(node)) { node.Ips = ips; totalIps += ips.Count; }
                }
            }
            rr.TotalIps = totalIps;
            _settings.LastResolveUtc = DateTime.UtcNow;
            SettingsStore.Save(_settings);
            SaveAllCore();
            Log.Info($"IP обновлены: доменов {rr.Domains}, успешно {rr.Resolved}, без IP {rr.Failed}, всего IP {rr.TotalIps}");
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return rr;
    }

    public async Task<(bool ok, string message, int count)> UpdateIpSetBaseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Attached) return (false, "Zapret не найден", 0);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, OfficialIpSetUrl + "?t=" + DateTime.UtcNow.Ticks);
                req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var lines = text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith("#")).ToList();
                if (lines.Count < 100 || !lines.Any(l => l.Contains('/')))
                    return (false, "Получен некорректный список IPSet", 0);
                WriteAtomic(Path.Combine(ListsDir, "ipset-all.txt.backup"), text.TrimEnd() + "\n");
                RegenerateIpSetAllCore();
                Log.Info($"Официальный IPSet обновлён: {lines.Count} подсетей");
                Changed?.Invoke();
                return (true, $"Официальный IPSet обновлён: {lines.Count} подсетей", lines.Count);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось скачать IPSet: " + ex.Message, 0);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task SetIpSetModeAsync(string mode)
    {
        if (mode is not ("none" or "loaded" or "any")) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _settings.IpSetMode = mode;
            SettingsStore.Save(_settings);
            if (Attached) RegenerateIpSetAllCore();
        }
        finally { _gate.Release(); }
        Log.Info("Режим IPSet: " + mode);
        Changed?.Invoke();
    }

    public int OfficialIpSetCount()
    {
        try
        {
            if (!Attached) return 0;
            string f = Path.Combine(ListsDir, "ipset-all.txt.backup");
            if (!File.Exists(f)) return 0;
            return File.ReadLines(f).Count(l => { var t = l.Trim(); return t.Length > 0 && !t.StartsWith("#"); });
        }
        catch { return 0; }
    }

    public (int domains, int ips) GetStats(ListKind kind)
    {
        var d = kind == ListKind.Black ? Black : White;
        var m = kind == ListKind.Black ? ManualBlack : ManualWhite;
        var autoIps = d.SelectMany(x => x.Ips).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return (d.Count, autoIps + m.Count);
    }

    // ================= SAVE / MERGE =================

    private void SaveAllCore()
    {
        Directory.CreateDirectory(ListsDir);

        // 1. Домены
        if (Black.Count == 0)
            WriteAtomic(FileOf(ListKind.Black), "# Never leave this file empty\n" + PlaceholderDomain + "\n");
        else
        {
            var sb = new StringBuilder();
            sb.Append("# MZ-7 Zapret user blacklist (bypass). One domain per line. Managed by shell.\n");
            foreach (var d in Black) sb.Append(d.Domain).Append('\n');
            WriteAtomic(FileOf(ListKind.Black), sb.ToString());
        }

        if (White.Count == 0)
            WriteAtomic(FileOf(ListKind.White), PlaceholderDomain + "\n");
        else
        {
            var sb = new StringBuilder();
            sb.Append("# MZ-7 Zapret user whitelist (exclude from bypass). One domain per line. Managed by shell.\n");
            foreach (var d in White) sb.Append(d.Domain).Append('\n');
            WriteAtomic(FileOf(ListKind.White), sb.ToString());
        }

        // 2. IP-файл чёрного списка (ipset-all-user.txt)
        {
            var sb = new StringBuilder();
            sb.Append("# MZ-7 Zapret user IP list for black domains (auto-generated). Merged into ipset-all.txt\n");
            foreach (var d in Black)
            {
                if (d.Ips.Count == 0) continue;
                sb.Append("# @domain ").Append(d.Domain).Append('\n');
                foreach (var ip in d.Ips) sb.Append(ip).Append('\n');
            }
            sb.Append("# manual\n");
            foreach (var ip in ManualBlack) sb.Append(ip).Append('\n');
            WriteAtomic(IpFileOf(ListKind.Black), sb.ToString());
        }

        // 3. IP-файл белого списка (ipset-exclude-user.txt) — его читает winws2 напрямую
        {
            var sb = new StringBuilder();
            bool any = White.Any(d => d.Ips.Count > 0) || ManualWhite.Count > 0;
            if (!any)
            {
                sb.Append(PlaceholderIp).Append('\n');
            }
            else
            {
                sb.Append("# MZ-7 Zapret user IP exclude list (white domains; auto-generated)\n");
                foreach (var d in White)
                {
                    if (d.Ips.Count == 0) continue;
                    sb.Append("# @domain ").Append(d.Domain).Append('\n');
                    foreach (var ip in d.Ips) sb.Append(ip).Append('\n');
                }
                sb.Append("# manual\n");
                foreach (var ip in ManualWhite) sb.Append(ip).Append('\n');
            }
            WriteAtomic(IpFileOf(ListKind.White), sb.ToString());
        }

        // 4. Собираем ipset-all.txt
        RegenerateIpSetAllCore();
    }

    private List<string> CollectUserBlackIps()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Black)
            foreach (var ip in d.Ips)
                if (seen.Add(ip)) list.Add(ip);
        foreach (var ip in ManualBlack)
            if (seen.Add(ip)) list.Add(ip);
        return list;
    }

    private List<string> ReadOfficialBase()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string f = Path.Combine(ListsDir, "ipset-all.txt.backup");
        if (!File.Exists(f)) return list;
        try
        {
            foreach (var raw in File.ReadLines(f))
            {
                var t = raw.Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                if (t == PlaceholderIp) continue; // бэкап-заглушка не считается базой
                if (!DomainUtil.TryNormalizeIp(t, out var cidr)) continue;
                if (seen.Add(cidr)) list.Add(cidr);
            }
        }
        catch { }
        return list;
    }

    private void RegenerateIpSetAllCore()
    {
        string mode = _settings.IpSetMode;
        string ipsetAll = Path.Combine(ListsDir, "ipset-all.txt");
        if (mode == "any")
        {
            WriteAtomic(ipsetAll, "");
            return;
        }

        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mode == "loaded")
        {
            var official = ReadOfficialBase();
            if (official.Count > 0)
            {
                foreach (var ip in official) if (seen.Add(ip)) sb.Append(ip).Append('\n');
            }
            else
            {
                // нет официальной базы — работаем как none + пользовательские IP
                sb.Append(PlaceholderIp).Append('\n');
                seen.Add(PlaceholderIp);
            }
        }
        else // none
        {
            sb.Append(PlaceholderIp).Append('\n');
            seen.Add(PlaceholderIp);
        }

        var user = CollectUserBlackIps();
        if (user.Count > 0)
        {
            sb.Append("# MZ-7 Zapret user IPs\n");
            foreach (var ip in user) if (seen.Add(ip)) sb.Append(ip).Append('\n');
        }
        WriteAtomic(ipsetAll, sb.ToString());
    }

    private static void WriteAtomic(string path, string content)
    {
        try
        {
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            string tmp = path + ".neon.tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) { Log.Warn("Запись " + Path.GetFileName(path) + ": " + ex.Message); }
    }
}

internal static class AddResultExtensions
{
    // небольшой помощник, чтобы сохранить ссылку на элемент списка
    public static void DomainItemRef(this AddResult r, DomainItem item) { }
}

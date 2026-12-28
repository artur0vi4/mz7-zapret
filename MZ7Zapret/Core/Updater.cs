using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

public sealed class UpdateInfo
{
    public string Current { get; set; } = "";
    public string Latest { get; set; } = "";
    public string Tag { get; set; } = "";
    public string ZipUrl { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string Notes { get; set; } = "";
    public bool HasUpdate { get; set; }
    public DateTime? Published { get; set; }
    public string? Error { get; set; }
    public bool CanApply => HasUpdate && !string.IsNullOrWhiteSpace(ZipUrl);
}

public sealed class UpdateProgress
{
    public double Percent { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>Проверка обновлений Flowseal/zapret-discord-youtube на GitHub и обновление с сохранением пользовательских списков.</summary>
public static class Updater
{
    public const string Repo = "Flowseal/zapret-discord-youtube";
    private static readonly Regex MdLink = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);
    private static readonly Regex UrlRx = new(@"https?://\S+", RegexOptions.Compiled);

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(10), AutomaticDecompression = System.Net.DecompressionMethods.All };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MZ7Zapret/1.0");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache");
        return http;
    }

    public static async Task<UpdateInfo> CheckAsync(string? localRoot, CancellationToken ct = default)
    {
        string current = "";
        if (localRoot != null && ZapretInstall.IsValid(localRoot)) current = new ZapretInstall(localRoot).LocalVersion;
        var info = new UpdateInfo { Current = current };
        using var http = CreateHttp();
        string bust = "?t=" + DateTime.UtcNow.Ticks;
        try
        {
            string url = $"https://api.github.com/repos/{Repo}/releases/latest{bust}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            info.Tag = root.GetProperty("tag_name").GetString() ?? "";
            info.Latest = info.Tag.TrimStart('v', 'V');
            info.PageUrl = root.TryGetProperty("html_url", out var hp) ? hp.GetString() ?? "" : "";
            info.Notes = CleanNotes(root.TryGetProperty("body", out var bp) ? bp.GetString() ?? "" : "");
            if (root.TryGetProperty("published_at", out var pa) && DateTime.TryParse(pa.GetString(), out var dt)) info.Published = dt.ToUniversalTime();
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                string? zip = null;
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        zip = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (name.Equals($"zapret-discord-youtube-{info.Tag}.zip", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
                info.ZipUrl = zip ?? "";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }

        if (string.IsNullOrWhiteSpace(info.Latest))
        {
            // Резервный путь: version.txt в репозитории
            try
            {
                string raw = await http.GetStringAsync($"https://raw.githubusercontent.com/{Repo}/main/.service/version.txt{bust}", ct).ConfigureAwait(false);
                info.Tag = raw.Trim();
                info.Latest = info.Tag.TrimStart('v', 'V');
                info.ZipUrl = $"https://github.com/{Repo}/releases/download/{info.Tag}/zapret-discord-youtube-{info.Tag}.zip";
                info.PageUrl = $"https://github.com/{Repo}/releases/tag/{info.Tag}";
                info.Error = null;
            }
            catch (Exception ex2)
            {
                info.Error ??= ex2.Message;
            }
        }
        else if (string.IsNullOrWhiteSpace(info.ZipUrl))
        {
            info.ZipUrl = $"https://github.com/{Repo}/releases/download/{info.Tag}/zapret-discord-youtube-{info.Tag}.zip";
        }
        if (string.IsNullOrWhiteSpace(info.PageUrl))
            info.PageUrl = $"https://github.com/{Repo}/releases/tag/{info.Tag}";

        info.HasUpdate = !string.IsNullOrWhiteSpace(info.Latest) && IsNewer(info.Latest, current);
        return info;
    }

    public static string CleanNotes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Replace("\r\n", "\n");
        s = MdLink.Replace(s, "$1");
        s = Regex.Replace(s, @"^#{1,6}\s*", "", RegexOptions.Multiline);
        s = s.Replace("**", "").Replace("__", "").Replace("`", "");
        s = Regex.Replace(s, @"^\s*[\*\-]\s+", "• ", RegexOptions.Multiline);
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    public static bool IsNewer(string latest, string current)
    {
        if (string.IsNullOrWhiteSpace(latest)) return false;
        if (string.IsNullOrWhiteSpace(current)) return true;
        static (int[] nums, string pre) Parse(string v)
        {
            v = v.Trim().TrimStart('v', 'V');
            int dash = v.IndexOf('-');
            string core = dash >= 0 ? v[..dash] : v;
            string pre = dash >= 0 ? v[(dash + 1)..].ToLowerInvariant() : "";
            var parts = core.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
            return (parts, pre);
        }
        var l = Parse(latest);
        var c = Parse(current);
        int len = Math.Max(l.nums.Length, c.nums.Length);
        for (int i = 0; i < len; i++)
        {
            int a = i < l.nums.Length ? l.nums[i] : 0;
            int b = i < c.nums.Length ? c.nums[i] : 0;
            if (a != b) return a > b;
        }
        if (l.pre == c.pre) return false;
        if (l.pre.Length == 0) return true;   // релиз новее prerelease
        if (c.pre.Length == 0) return false;  // prerelease не новее релиза
        return ComparePre(l.pre, c.pre) > 0;
    }

    private static int ComparePre(string a, string b)
    {
        var ta = Regex.Matches(a, @"[a-z]+|\d+").Select(m => m.Value).ToArray();
        var tb = Regex.Matches(b, @"[a-z]+|\d+").Select(m => m.Value).ToArray();
        int n = Math.Max(ta.Length, tb.Length);
        for (int i = 0; i < n; i++)
        {
            string x = i < ta.Length ? ta[i] : "";
            string y = i < tb.Length ? tb[i] : "";
            if (x == y) continue;
            bool xn = int.TryParse(x, out int xi), yn = int.TryParse(y, out int yi);
            if (xn && yn) return xi.CompareTo(yi);
            if (xn) return -1;
            if (yn) return 1;
            return string.CompareOrdinal(x, y);
        }
        return 0;
    }

    // ================= APPLY =================

    public static async Task ApplyUpdateAsync(ZapretInstall install, UpdateInfo info, IProgress<UpdateProgress>? progress, CancellationToken ct, bool skipService = false)
    {
        string tempRoot = Path.Combine(AppPaths.TempDir, "upd_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Report(progress, 1, "Скачивание " + info.Tag + "…");
            string payload = await DownloadAndExtractAsync(info, tempRoot, progress, ct).ConfigureAwait(false);
            Report(progress, 68, "Резервная копия…");
            string backup = Path.Combine(tempRoot, "backup");
            CopyDirectory(install.Root, backup);

            try
            {
                if (!skipService)
                {
                    Report(progress, 74, "Остановка службы…");
                    await ServiceManager.StopAsync().ConfigureAwait(false);
                }

                Report(progress, 80, "Замена файлов…");
                ct.ThrowIfCancellationRequested();
                foreach (var dir in new[] { "bin", "lua", "utils" })
                {
                    string old = Path.Combine(install.Root, dir);
                    if (Directory.Exists(old)) Directory.Delete(old, true);
                }
                foreach (var f in Directory.GetFiles(install.Root, "*.bat")) File.Delete(f);

                CopyPayload(payload, install.Root);
                Report(progress, 90, "Готово, перезапуск…");
            }
            catch
            {
                // откат
                try
                {
                    foreach (var dir in new[] { "bin", "lua", "utils" })
                    {
                        string p = Path.Combine(install.Root, dir);
                        if (Directory.Exists(p)) Directory.Delete(p, true);
                    }
                    foreach (var f in Directory.GetFiles(install.Root, "*.bat")) File.Delete(f);
                    CopyDirectoryContents(backup, install.Root);
                    Log.Warn("Обновление отменено, файлы восстановлены из резервной копии");
                }
                catch (Exception rex) { Log.Warn("Откат не удался: " + rex.Message); }
                throw;
            }
            Report(progress, 100, "Обновление установлено");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    public static async Task InstallFreshAsync(string destRoot, UpdateInfo info, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        string tempRoot = Path.Combine(AppPaths.TempDir, "fresh_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Report(progress, 1, "Скачивание " + info.Tag + "…");
            string payload = await DownloadAndExtractAsync(info, tempRoot, progress, ct).ConfigureAwait(false);
            Report(progress, 80, "Распаковка…");
            Directory.CreateDirectory(destRoot);
            foreach (var entry in Directory.GetFileSystemEntries(payload))
            {
                string name = Path.GetFileName(entry);
                string dest = Path.Combine(destRoot, name);
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(dest)) Directory.Delete(dest, true);
                    CopyDirectory(entry, dest);
                }
                else
                {
                    File.Copy(entry, dest, overwrite: true);
                }
            }
            Report(progress, 100, "Установлено");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void Report(IProgress<UpdateProgress>? p, double pct, string msg)
        => p?.Report(new UpdateProgress { Percent = pct, Message = msg });

    private static async Task<string> DownloadAndExtractAsync(UpdateInfo info, string tempRoot, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.ZipUrl)) throw new InvalidOperationException("Нет ссылки на архив обновления");
        string zipPath = Path.Combine(tempRoot, "release.zip");
        string extractDir = Path.Combine(tempRoot, "extract");
        using (var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan })
        {
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MZ7Zapret/1.0");
            using var resp = await http.GetAsync(info.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;
            using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[81920];
            long readTotal = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                readTotal += n;
                if (total > 0)
                {
                    double pct = 2 + 55.0 * readTotal / total;
                    Report(progress, pct, $"Скачивание {info.Tag}… {pct:0}%");
                }
            }
        }
        Report(progress, 58, "Распаковка…");
        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(zipPath, extractDir);
        ct.ThrowIfCancellationRequested();
        string? payload = FindPayloadRoot(extractDir);
        if (payload == null) throw new InvalidOperationException("В архиве не найден bin\\winws2.exe");
        Report(progress, 66, "Архив готов");
        return payload;
    }

    private static string? FindPayloadRoot(string dir)
    {
        if (ZapretInstall.IsValid(dir)) return dir;
        try
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                if (ZapretInstall.IsValid(sub)) return sub;
                foreach (var sub2 in Directory.GetDirectories(sub))
                    if (ZapretInstall.IsValid(sub2)) return sub2;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Копирует payload в root: bin/lua/utils/*.bat заменяются, lists — официальные файлы поверх (user-файлы не трогаем).</summary>
    private static void CopyPayload(string payloadDir, string root)
    {
        string listsDest = Path.Combine(root, "lists");
        Directory.CreateDirectory(listsDest);
        foreach (var entry in Directory.GetFileSystemEntries(payloadDir))
        {
            string name = Path.GetFileName(entry);
            string dest = Path.Combine(root, name);
            if (Directory.Exists(entry))
            {
                if (name.Equals("lists", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var f in Directory.GetFiles(entry, "*", SearchOption.AllDirectories))
                    {
                        string rel = Path.GetRelativePath(entry, f);
                        string fname = Path.GetFileName(f);
                        if (fname.EndsWith("-user.txt", StringComparison.OrdinalIgnoreCase)) continue;
                        if (fname.Equals("ipset-all-user.txt", StringComparison.OrdinalIgnoreCase)) continue;
                        string target = Path.Combine(listsDest, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(f, target, overwrite: true);
                    }
                }
                else
                {
                    if (Directory.Exists(dest)) Directory.Delete(dest, true);
                    CopyDirectory(entry, dest);
                }
            }
            else
            {
                if (name.Equals("service.bat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    File.Copy(entry, dest, overwrite: true);
            }
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(dest, rel));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, file);
            string target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void CopyDirectoryContents(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        CopyDirectory(source, dest);
    }
}

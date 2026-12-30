using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MZ7Zapret.Core;

public sealed class ShellUpdateInfo
{
    public string Current { get; set; } = AppInfo.Version;
    public string Latest { get; set; } = "";
    public string Tag { get; set; } = "";
    public string ExeUrl { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string Notes { get; set; } = "";
    public bool HasUpdate { get; set; }
    public string? Error { get; set; }
    public bool CanApply => HasUpdate && !string.IsNullOrWhiteSpace(ExeUrl);
}

/// <summary>Самообновление оболочки MZ-7 Zapret из GitHub Releases (artur0vi4/mz7-zapret).</summary>
public static class ShellUpdater
{
    public static bool CanSelfUpdate
    {
        get
        {
            string exe = Environment.ProcessPath ?? "";
            return exe.EndsWith("MZ-7 Zapret.exe", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static async Task<ShellUpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        var info = new ShellUpdateInfo();
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                AutomaticDecompression = System.Net.DecompressionMethods.All
            })
            { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MZ-7-Zapret/" + AppInfo.Version);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache");
            string url = $"https://api.github.com/repos/{AppInfo.Repo}/releases/latest?t={DateTime.UtcNow.Ticks}";
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            info.Tag = root.TryGetProperty("tag_name", out var tp) ? tp.GetString() ?? "" : "";
            info.Latest = info.Tag.TrimStart('v', 'V');
            info.PageUrl = root.TryGetProperty("html_url", out var hp) ? hp.GetString() ?? "" : "";
            info.Notes = Updater.CleanNotes(root.TryGetProperty("body", out var bp) ? bp.GetString() ?? "" : "");
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    info.ExeUrl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    if (name.Replace(".", " ").Contains("MZ-7 Zapret", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
            info.HasUpdate = !string.IsNullOrWhiteSpace(info.Latest) && Updater.IsNewer(info.Latest, AppInfo.Version);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }
        return info;
    }

    public static async Task<string> DownloadAsync(ShellUpdateInfo info, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.ExeUrl)) throw new InvalidOperationException("В релизе нет exe оболочки");
        string dir = Path.Combine(AppPaths.TempDir, "shell-update");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "MZ-7 Zapret.exe");
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MZ-7-Zapret/" + AppInfo.Version);
        using var resp = await http.GetAsync(info.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? -1;
        long read = 0;
        using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buf = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                read += n;
                if (total > 0)
                {
                    double pct = 100.0 * read / total;
                    progress?.Report(new UpdateProgress { Percent = pct, Message = $"Скачивание оболочки {info.Tag}… {pct:0}%" });
                }
            }
        }
        if (read < 50_000) throw new InvalidOperationException("Скачанный файл слишком маленький");
        using (var fs = File.OpenRead(path))
        {
            var sig = new byte[2];
            if (fs.Read(sig, 0, 2) < 2 || sig[0] != (byte)'M' || sig[1] != (byte)'Z')
                throw new InvalidOperationException("Скачанный файл не является exe");
        }
        return path;
    }

    /// <summary>
    /// Запускает отдельный PowerShell-скрипт: дожидается выхода нашего процесса, подменяет exe и перезапускает оболочку.
    /// </summary>
    public static void LaunchApplyAndExit(string newExePath, bool startInTray)
    {
        if (!CanSelfUpdate) throw new InvalidOperationException("Самообновление работает только у собранного MZ-7 Zapret.exe");
        string oldExe = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь к exe");
        string dir = Path.GetDirectoryName(newExePath)!;
        string script = Path.Combine(dir, "apply-update.ps1");
        string scriptText = @"param([string]$Old,[string]$New,[int]$ProcId,[switch]$Tray)
try { Wait-Process -Id $ProcId -Timeout 25 -ErrorAction SilentlyContinue } catch {}
Start-Sleep -Milliseconds 500
for ($i = 0; $i -lt 50; $i++) {
  try { Move-Item -LiteralPath $New -Destination $Old -Force -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 300 }
}
if (Test-Path -LiteralPath $Old) {
  if ($Tray) { Start-Process -FilePath $Old -ArgumentList '--tray' } else { Start-Process -FilePath $Old }
}
";
        File.WriteAllText(script, scriptText, new UTF8Encoding(false));
        string args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\" -Old \"{oldExe}\" -New \"{newExePath}\" -ProcId {Environment.ProcessId}" + (startInTray ? " -Tray" : "");
        Process.Start(new ProcessStartInfo("powershell.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}

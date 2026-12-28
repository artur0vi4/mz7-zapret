using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace MZ7Zapret.Core;

public sealed class ProbeTarget
{
    public string Group { get; init; } = "";
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
}

public sealed class PickResult
{
    public string File { get; set; } = "";
    public string BatName { get; set; } = "";
    public string Title { get; set; } = "";
    public int Success { get; set; }
    public int Total { get; set; }
    public int Discord { get; set; }
    public int YouTube { get; set; }
    public int Google { get; set; }
    public int Cloudflare { get; set; }
    public double AvgMs { get; set; }
    public double Score { get; set; }
    public string? Error { get; set; }
    public bool Winner { get; set; }
}

public sealed class PickProgress
{
    public int Index { get; set; }
    public int Total { get; set; }
    public string Current { get; set; } = "";
    public PickResult? Done { get; set; }
}

public sealed class PickOutcome
{
    public bool Cancelled { get; set; }
    public PickResult? Winner { get; set; }
    public List<PickResult> Results { get; set; } = new();
    public string Summary { get; set; } = "";
    public string? Error { get; set; }
    public DateTime WhenUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AutoPicker
{
    private readonly AppSettings _settings;

    public static readonly IReadOnlyList<ProbeTarget> Targets = new List<ProbeTarget>
    {
        new() { Group = "Discord", Name = "Discord", Url = "https://discord.com" },
        new() { Group = "Discord", Name = "Gateway", Url = "https://gateway.discord.gg" },
        new() { Group = "Discord", Name = "CDN", Url = "https://cdn.discordapp.com" },
        new() { Group = "Discord", Name = "Updates", Url = "https://updates.discord.com" },
        new() { Group = "YouTube", Name = "YouTube", Url = "https://www.youtube.com" },
        new() { Group = "YouTube", Name = "youtu.be", Url = "https://youtu.be" },
        new() { Group = "YouTube", Name = "i.ytimg", Url = "https://i.ytimg.com" },
        new() { Group = "YouTube", Name = "googlevideo", Url = "https://redirector.googlevideo.com" },
        new() { Group = "Google", Name = "Google", Url = "https://www.google.com" },
        new() { Group = "Google", Name = "gstatic", Url = "https://www.gstatic.com" },
        new() { Group = "Cloudflare", Name = "Cloudflare", Url = "https://www.cloudflare.com" },
        new() { Group = "Cloudflare", Name = "cdnjs", Url = "https://cdnjs.cloudflare.com" },
    };

    public AutoPicker(AppSettings settings) { _settings = settings; }

    public static PickOutcome? LoadLast() => SettingsStore.LoadJson<PickOutcome>(AppPaths.LastPickFile);

    public static string BuildSummary(PickResult r)
    {
        if (r == null) return "";
        return $"Discord {r.Discord}/4 · YouTube {r.YouTube}/4 · Google {r.Google}/2 · Cloudflare {r.Cloudflare}/2" +
               (r.Success > 0 ? $" · ~{r.AvgMs:0} мс" : "");
    }

    public async Task<PickOutcome> RunAsync(ZapretInstall install, IReadOnlyList<StrategyInfo> strategies,
        IProgress<PickProgress>? progress, CancellationToken ct)
    {
        var outcome = new PickOutcome();
        var wasActive = (await ServiceManager.QueryAsync().ConfigureAwait(false)).IsActive;
        var previousStrategy = _settings.Strategy;
        var candidates = strategies
            .Where(s => !s.NotRecommended)
            .OrderBy(s => s.BatName.Equals("general", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => s.Order)
            .ThenBy(s => s.BatName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(2200),
            PooledConnectionLifetime = TimeSpan.FromSeconds(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(2)
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        try
        {
            await ServiceManager.StopAsync().ConfigureAwait(false);
            int total = candidates.Count;
            int idx = 0;

            foreach (var s in candidates)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                progress?.Report(new PickProgress { Index = idx, Total = total, Current = s.FileName });

                var result = new PickResult
                {
                    File = s.FileName, BatName = s.BatName, Title = s.Title, Total = Targets.Count
                };

                Process? proc = null;
                try
                {
                    proc = ServiceManager.StartDirect(install.Root, s.FileName);
                    await Task.Delay(700, ct).ConfigureAwait(false);
                    if (proc.HasExited)
                    {
                        result.Error = "winws2 завершился сразу (код " + proc.ExitCode + ")";
                    }
                    else
                    {
                        var sw = Stopwatch.StartNew();
                        var probeTasks = Targets.Select(t => ProbeAsync(http, t, ct)).ToArray();
                        var probes = await Task.WhenAll(probeTasks).ConfigureAwait(false);
                        int success = 0; double sumMs = 0;
                        for (int i = 0; i < probes.Length; i++)
                        {
                            if (!probes[i].ok) continue;
                            success++; sumMs += probes[i].ms;
                            switch (Targets[i].Group)
                            {
                                case "Discord": result.Discord++; break;
                                case "YouTube": result.YouTube++; break;
                                case "Google": result.Google++; break;
                                case "Cloudflare": result.Cloudflare++; break;
                            }
                        }
                        result.Success = success;
                        result.AvgMs = success > 0 ? sumMs / success : 0;
                        // Основной вес — число доступных целей; бонус за полное покрытие групп; минус задержка
                        result.Score = success * 10000.0
                                     + (result.Discord == 4 ? 400 : 0)
                                     + (result.YouTube == 4 ? 400 : 0)
                                     + (result.Google == 2 ? 150 : 0)
                                     + (result.Cloudflare == 2 ? 150 : 0)
                                     - (success > 0 ? result.AvgMs / 10.0 : 0);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                }
                finally
                {
                    if (proc != null)
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                        try { proc.WaitForExit(1500); } catch { }
                        try { proc.Dispose(); } catch { }
                    }
                    await Task.Delay(120, CancellationToken.None).ConfigureAwait(false);
                }

                outcome.Results.Add(result);
                progress?.Report(new PickProgress { Index = idx, Total = total, Current = s.FileName, Done = result });
            }

            outcome.Results = outcome.Results
                .OrderByDescending(r => r.Score)
                .ThenByDescending(r => r.Success)
                .ThenBy(r => r.AvgMs)
                .ToList();

            var winner = outcome.Results.FirstOrDefault(r => r.Success > 0) ?? outcome.Results.FirstOrDefault();
            outcome.Winner = winner;
            if (winner != null)
            {
                winner.Winner = true;
                outcome.Summary = BuildSummary(winner);
                _settings.Strategy = winner.File;
                _settings.CheckUpdatesOnStart = _settings.CheckUpdatesOnStart; // без изменений
                SettingsStore.Save(_settings);
                Log.Info($"Автоподбор: выбрана {winner.File} ({outcome.Summary})");
            }
            else
            {
                outcome.Error = "Ни одна стратегия не дала доступных целей";
                Log.Warn("Автоподбор: " + outcome.Error);
            }

            if (wasActive && winner != null)
            {
                var (ok, msg) = await ServiceManager.InstallAndStartAsync(install.Root, winner.File).ConfigureAwait(false);
                if (!ok) outcome.Error = "Не удалось запустить службу с выбранной стратегией: " + msg;
                else outcome.Summary += " · применено";
            }
            SaveLast(outcome);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            outcome.Cancelled = true;
            Log.Warn("Автоподбор отменён");
            try
            {
                ServiceManager.KillWinws();
                if (wasActive && !string.IsNullOrWhiteSpace(previousStrategy))
                    await ServiceManager.InstallAndStartAsync(install.Root, previousStrategy).ConfigureAwait(false);
            }
            catch { }
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Error = ex.Message;
            Log.Warn("Автоподбор: " + ex.Message);
            try
            {
                ServiceManager.KillWinws();
                if (wasActive && !string.IsNullOrWhiteSpace(previousStrategy))
                    await ServiceManager.InstallAndStartAsync(install.Root, previousStrategy).ConfigureAwait(false);
            }
            catch { }
            return outcome;
        }
    }

    public static void SaveLast(PickOutcome o) => SettingsStore.SaveJson(AppPaths.LastPickFile, o);

    private static async Task<(bool ok, double ms)> ProbeAsync(HttpClient http, ProbeTarget t, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2400);
            using var req = new HttpRequestMessage(HttpMethod.Get, t.Url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            req.Headers.ConnectionClose = true;
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return (true, sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (false, 0); }
    }
}

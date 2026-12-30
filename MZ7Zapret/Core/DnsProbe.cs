using System.Collections.Concurrent;

namespace MZ7Zapret.Core;

public sealed class DnsProbeResult
{
    public string ProviderId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Ok { get; set; }
    public double AvgMs { get; set; }
    public int Answers { get; set; }
    public string? Error { get; set; }
}

public sealed class DnsProbeOutcome
{
    public List<DnsProbeResult> Results { get; set; } = new();
    public string? BestId { get; set; }
    public DateTime WhenUtc { get; set; } = DateTime.UtcNow;
}

public sealed class DnsProbeProgress
{
    public int Index { get; set; }
    public int Total { get; set; }
    public string Current { get; set; } = "";
    public DnsProbeResult? Done { get; set; }
}

/// <summary>Проверка DoH-провайдеров: 2 запроса на провайдера, рейтинг по доступности и средней задержке.</summary>
public static class DnsProbe
{
    private static readonly (string Name, ushort Type)[] Targets =
    {
        ("www.youtube.com", 1),
        ("discord.com", 1),
    };

    public static DnsProbeOutcome? LoadLast() => SettingsStore.LoadJson<DnsProbeOutcome>(AppPaths.LastDnsFile);
    public static void SaveLast(DnsProbeOutcome o) => SettingsStore.SaveJson(AppPaths.LastDnsFile, o);

    public static async Task<DnsProbeOutcome> RunAsync(IProgress<DnsProbeProgress>? progress, CancellationToken ct)
    {
        // Резолвим хосты провайдеров через системный DNS (нужно сделать до переключения DNS на прокси)
        await DohClient.RefreshAllHostCachesAsync(ct).ConfigureAwait(false);

        var providers = DnsProviders.All.ToList();
        var bag = new ConcurrentBag<DnsProbeResult>();
        int done = 0;
        int total = providers.Count;

        var tasks = providers.Select(async p =>
        {
            ct.ThrowIfCancellationRequested();
            var res = new DnsProbeResult { ProviderId = p.Id, Name = p.Name, Url = p.DohUrl, Description = p.Description };
            try
            {
                double sumMs = 0;
                int answers = 0;
                bool ok = true;
                string? err = null;
                foreach (var (name, type) in Targets)
                {
                    var q = DnsWire.BuildQuery(name, type, (ushort)Random.Shared.Next(1, 65000));
                    var r = await DohClient.QueryRawAsync(p, q, 4000, ct).ConfigureAwait(false);
                    if (!r.Ok || r.Response == null) { ok = false; err = r.Error ?? "нет ответа"; break; }
                    if (!DnsWire.HasAddressAnswer(r.Response, out int rcode, out int addr) || addr == 0)
                    {
                        ok = false;
                        err = rcode == 0 ? "нет A-записей" : "rcode " + rcode;
                        break;
                    }
                    sumMs += r.Ms;
                    answers += addr;
                }
                res.Ok = ok;
                res.AvgMs = ok ? sumMs / Targets.Length : 0;
                res.Answers = ok ? answers : 0;
                res.Error = err;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Error = ex.Message;
            }
            bag.Add(res);
            int idx = Interlocked.Increment(ref done);
            progress?.Report(new DnsProbeProgress { Index = idx, Total = total, Current = p.Name, Done = res });
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var results = bag
            .OrderByDescending(r => r.Ok)
            .ThenBy(r => r.Ok ? r.AvgMs : double.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var outcome = new DnsProbeOutcome
        {
            Results = results,
            BestId = results.FirstOrDefault(r => r.Ok)?.ProviderId,
            WhenUtc = DateTime.UtcNow
        };
        return outcome;
    }
}

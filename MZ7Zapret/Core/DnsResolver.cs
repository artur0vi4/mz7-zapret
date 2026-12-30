using System.Net;
using System.Net.Sockets;

namespace MZ7Zapret.Core;

public sealed class ResolveResult
{
    public List<string> Cidrs { get; set; } = new();
    public string Source { get; set; } = "";
    public bool Ok => Cidrs.Count > 0;
}

/// <summary>
/// Разрешение домена в IP: выбранный DoH-провайдер → остальные DoH-провайдеры → системный DNS.
/// Использует тот же DoH-клиент и кэш bootstrap-IP, что и DNS-прокси.
/// </summary>
public static class DnsResolver
{
    /// <summary>Id провайдера, выбранного автоподбором (используется первым).</summary>
    public static string? PreferredProviderId { get; set; }

    public static async Task<ResolveResult> ResolveAsync(string domain, CancellationToken ct = default)
    {
        var result = new ResolveResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIp(string data)
        {
            if (!IPAddress.TryParse(data.Trim(), out var ip)) return;
            string cidr = ip.AddressFamily == AddressFamily.InterNetwork ? ip + "/32" : ip + "/128";
            if (seen.Add(cidr)) result.Cidrs.Add(cidr);
        }

        var providers = new List<DnsProvider>();
        var pref = DnsProviders.Find(PreferredProviderId);
        if (pref != null) providers.Add(pref);
        foreach (var p in DnsProviders.All) if (!providers.Contains(p)) providers.Add(p);

        var aTask = ResolveTypeAsync(domain, 1, providers, ct);
        var aaaaTask = ResolveTypeAsync(domain, 28, providers, ct);
        var records = await Task.WhenAll(aTask, aaaaTask).ConfigureAwait(false);
        string source = "";
        foreach (var (ips, src) in records)
        {
            if (source.Length == 0 && src.Length > 0) source = src;
            foreach (var ip in ips) AddIp(ip);
        }

        if (result.Cidrs.Count == 0)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(domain, ct).WaitAsync(TimeSpan.FromSeconds(3.5), ct).ConfigureAwait(false);
                foreach (var ip in addrs) AddIp(ip.ToString());
                if (result.Cidrs.Count > 0 && source.Length == 0) source = "system DNS";
            }
            catch { }
        }

        if (result.Cidrs.Count > 16) result.Cidrs = result.Cidrs.Take(16).ToList();
        result.Source = source;
        return result;
    }

    private static async Task<(List<string> ips, string source)> ResolveTypeAsync(string domain, ushort qtype, List<DnsProvider> providers, CancellationToken ct)
    {
        foreach (var p in providers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var q = DnsWire.BuildQuery(domain, qtype, (ushort)Random.Shared.Next(1, 65000));
                var r = await DohClient.QueryRawAsync(p, q, 3500, ct).ConfigureAwait(false);
                if (!r.Ok || r.Response == null) continue;
                if (!DnsWire.TryParseAnswers(r.Response, out int rcode, out var answers, out _)) continue;
                if (rcode != 0) return (new List<string>(), p.Name);
                var ips = answers.Where(a => a.Type == qtype && !string.IsNullOrEmpty(a.Data)).Select(a => a.Data).Distinct().ToList();
                return (ips, p.Name);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return (new List<string>(), "");
    }
}

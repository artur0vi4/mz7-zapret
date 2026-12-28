using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace MZ7Zapret.Core;

public sealed class ResolveResult
{
    public List<string> Cidrs { get; set; } = new();
    public string Source { get; set; } = "";
    public bool Ok => Cidrs.Count > 0;
}

/// <summary>Разрешение домена в IP через DoH (Cloudflare / Google / AdGuard) с откатом на системный DNS.</summary>
public static class DnsResolver
{
    private static readonly HttpClient Http = CreateClient();

    private static readonly string[] DohEndpoints =
    {
        "https://cloudflare-dns.com/dns-query?name={0}&type={1}",
        "https://dns.google/resolve?name={0}&type={1}",
        "https://dns.adguard-dns.com/resolve?name={0}&type={1}",
    };

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            MaxConnectionsPerServer = 16
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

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

        // A и AAAA параллельно
        var aTask = QueryRecordAsync(domain, "A", ct);
        var aaaaTask = QueryRecordAsync(domain, "AAAA", ct);
        var records = await Task.WhenAll(aTask, aaaaTask).ConfigureAwait(false);
        string source = "";
        foreach (var r in records)
        {
            if (source.Length == 0 && r.source.Length > 0) source = r.source;
            foreach (var ip in r.ips) AddIp(ip);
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

    private static async Task<(List<string> ips, string source)> QueryRecordAsync(string domain, string type, CancellationToken ct)
    {
        var ips = new List<string>();
        string source = "";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(4000);
        foreach (var tpl in DohEndpoints)
        {
            if (budget.IsCancellationRequested) break;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(tpl, Uri.EscapeDataString(domain), type));
                req.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                cts.CancelAfter(2000);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                int status = root.TryGetProperty("Status", out var stEl) && stEl.TryGetInt32(out var st) ? st : -1;
                source = new Uri(tpl).Host;
                if (status != 0) return (ips, source); // NXDOMAIN и т.п. — не мучаем другие DoH
                if (root.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ans in answers.EnumerateArray())
                    {
                        if (!ans.TryGetProperty("type", out var tEl) || !tEl.TryGetInt32(out int t)) continue;
                        if (t != 1 && t != 28) continue; // A / AAAA (CNAME пропускаем)
                        if (ans.TryGetProperty("data", out var dEl) && dEl.GetString() is { } data) ips.Add(data);
                    }
                }
                return (ips, source);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return (ips, source);
    }
}

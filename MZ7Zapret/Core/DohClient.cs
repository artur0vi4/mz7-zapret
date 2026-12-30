using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace MZ7Zapret.Core;

public readonly record struct DohQueryResult(bool Ok, byte[]? Response, double Ms, string? Error);

/// <summary>
/// DoH-клиент (RFC 8484, wire-format) с гонкой подключений по bootstrap-IP, кэшу IP и системному DNS.
/// Когда системный DNS указывает на наш локальный прокси, AllowSystemDns = false (чтобы не было рекурсии).
/// </summary>
public static class DohClient
{
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, List<IPAddress>> IpCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Http;
    public static volatile bool AllowSystemDns = true;

    static DohClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            MaxConnectionsPerServer = 8,
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false
        };
        Http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ================= IP CACHE =================

    public static void CacheIps(string host, IEnumerable<IPAddress> ips)
    {
        var list = ips.Where(ip => ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6).Distinct().ToList();
        if (list.Count == 0) return;
        lock (CacheLock) IpCache[host] = list;
    }

    public static Dictionary<string, string[]> ExportCache()
    {
        lock (CacheLock)
            return IpCache.ToDictionary(kv => kv.Key, kv => kv.Value.Select(ip => ip.ToString()).ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    public static void ImportCache(Dictionary<string, string[]>? cache)
    {
        if (cache == null) return;
        lock (CacheLock)
        {
            foreach (var kv in cache)
            {
                var ips = new List<IPAddress>();
                foreach (var s in kv.Value) if (IPAddress.TryParse(s, out var ip)) ips.Add(ip);
                if (ips.Count > 0) IpCache[kv.Key] = ips;
            }
        }
    }

    public static async Task RefreshHostCacheAsync(DnsProvider provider, CancellationToken ct = default)
    {
        if (!AllowSystemDns) return;
        try
        {
            string host = new Uri(provider.DohUrl).Host;
            var ips = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
            CacheIps(host, ips);
        }
        catch { }
    }

    public static async Task RefreshAllHostCachesAsync(CancellationToken ct = default)
    {
        if (!AllowSystemDns) return;
        var tasks = DnsProviders.All.Select(p => RefreshHostCacheAsync(p, ct)).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
    }

    // ================= QUERY =================

    public static async Task<DohQueryResult> QueryRawAsync(DnsProvider provider, byte[] wireQuery, int timeoutMs = 4000, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            using var req = new HttpRequestMessage(HttpMethod.Post, provider.DohUrl)
            {
                Content = new ByteArrayContent(wireQuery)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            req.Headers.TryAddWithoutValidation("Accept", "application/dns-message");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, "HTTP " + (int)resp.StatusCode);
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length < 12) return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, "короткий ответ");
            if (bytes[0] != wireQuery[0] || bytes[1] != wireQuery[1])
                return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, "ID не совпал");
            if ((bytes[2] & 0x80) == 0)
                return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, "не ответ");
            return new DohQueryResult(true, bytes, sw.Elapsed.TotalMilliseconds, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, "таймаут");
        }
        catch (Exception ex)
        {
            return new DohQueryResult(false, null, sw.Elapsed.TotalMilliseconds, ex.Message);
        }
    }

    // ================= CONNECT (bootstrap + cached IPs, гонка) =================

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        string host = ctx.DnsEndPoint.Host;
        int port = ctx.DnsEndPoint.Port;
        var candidates = new List<IPAddress>();
        void Add(IPAddress ip)
        {
            if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return;
            if (!candidates.Any(x => x.Equals(ip))) candidates.Add(ip);
        }

        lock (CacheLock)
        {
            if (IpCache.TryGetValue(host, out var cached))
                foreach (var ip in cached) Add(ip);
        }
        var provider = DnsProviders.FindByHost(host);
        if (provider != null)
            foreach (var b in provider.BootstrapIps)
                if (IPAddress.TryParse(b, out var bip)) Add(bip);

        if (AllowSystemDns)
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                foreach (var ip in ips) Add(ip);
                CacheIps(host, ips);
            }
            catch { }
        }
        if (candidates.Count == 0)
            throw new IOException("Нет IP для подключения к " + host);

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = candidates.Take(8).Select(ip => ConnectOneAsync(ip, port, raceCts.Token)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            try
            {
                var sock = await done.ConfigureAwait(false);
                raceCts.Cancel();
                foreach (var t in tasks)
                {
                    _ = t.ContinueWith(x =>
                    {
                        if (x.Status == TaskStatus.RanToCompletion)
                        {
                            try { x.Result.Dispose(); } catch { }
                        }
                        else { _ = x.Exception; }
                    }, TaskScheduler.Default);
                }
                return new NetworkStream(sock, ownsSocket: true);
            }
            catch { }
        }
        throw new IOException("Не удалось подключиться к " + host);
    }

    private static async Task<Socket> ConnectOneAsync(IPAddress ip, int port, CancellationToken ct)
    {
        var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2200);
            await sock.ConnectAsync(new IPEndPoint(ip, port), cts.Token).ConfigureAwait(false);
            return sock;
        }
        catch
        {
            try { sock.Dispose(); } catch { }
            throw;
        }
    }
}

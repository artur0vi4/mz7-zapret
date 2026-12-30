using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace MZ7Zapret.Core;

public sealed class ProxyStats
{
    public string Upstream { get; set; } = "-";
    public long Queries { get; set; }
    public long CacheHits { get; set; }
    public long Failures { get; set; }
    public double AvgUpstreamMs { get; set; }
}

/// <summary>
/// Локальный DoH-прокси (UDP + TCP, порт 53) на отдельном loopback-адресе (127.0.0.2...),
/// чтобы не конфликтовать с другими DNS-сервисами на 127.0.0.1:53.
/// </summary>
public sealed class LocalDohProxy : IDisposable
{
    private sealed class CacheEntry
    {
        public byte[] Response = Array.Empty<byte>();
        public DateTime ExpiresUtc;
    }

    private readonly object _upLock = new();
    private List<DnsProvider> _upstreams;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private TcpListener? _tcp;
    private long _queries, _hits, _failures, _upstreamMs, _upstreamCount;

    public string ListenIp { get; private set; } = "";
    public bool Running => _cts != null && !_cts.IsCancellationRequested;
    public IReadOnlyList<DnsProvider> Upstreams { get { lock (_upLock) return _upstreams.ToList(); } }

    public LocalDohProxy(IEnumerable<DnsProvider> upstreams)
    {
        _upstreams = upstreams.ToList();
    }

    public void SetUpstreams(IEnumerable<DnsProvider> upstreams)
    {
        lock (_upLock) _upstreams = upstreams.ToList();
    }

    public bool Start()
    {
        if (Running) return true;
        foreach (var ip in new[] { "127.0.0.2", "127.0.0.3", "127.0.0.4", "127.0.0.5", "127.0.0.6", "127.0.0.7", "127.0.0.8", "127.0.0.9" })
        {
            if (TryBind(ip))
            {
                ListenIp = ip;
                Log.Info($"DNS-прокси запущен на {ip}:53 (upstream: {Upstreams.FirstOrDefault()?.Name ?? "—"})");
                return true;
            }
        }
        return false;
    }

    private bool TryBind(string ip)
    {
        UdpClient? udp = null;
        TcpListener? tcp = null;
        try
        {
            var addr = IPAddress.Parse(ip);
            udp = new UdpClient(new IPEndPoint(addr, 53));
            try { udp.Client.ReceiveBufferSize = 1 << 20; } catch { }
            tcp = new TcpListener(addr, 53);
            tcp.Start(64);
            _udp = udp;
            _tcp = tcp;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => UdpLoopAsync(udp, ct));
            _ = Task.Run(() => TcpLoopAsync(tcp, ct));
            return true;
        }
        catch
        {
            try { udp?.Dispose(); } catch { }
            try { tcp?.Stop(); } catch { }
            return false;
        }
    }

    // ================= LOOPS =================

    private async Task UdpLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleUdpAsync(udp, res, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch
            {
                try { await Task.Delay(10, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandleUdpAsync(UdpClient udp, UdpReceiveResult res, CancellationToken ct)
    {
        try
        {
            if (res.Buffer.Length < 12) return;
            var resp = await ResolveAsync(res.Buffer, ct).ConfigureAwait(false);
            byte[] toSend = resp.Length > 1232 ? DnsWire.BuildTruncated(res.Buffer) : resp;
            await udp.SendAsync(toSend, toSend.Length, res.RemoteEndPoint).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task TcpLoopAsync(TcpListener tcp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleTcpAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { try { await Task.Delay(10, ct).ConfigureAwait(false); } catch { break; } }
        }
    }

    private async Task HandleTcpAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(6000);
                var lenBuf = new byte[2];
                await stream.ReadExactlyAsync(lenBuf, timeout.Token).ConfigureAwait(false);
                int len = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                if (len < 12 || len > 65535) return;
                var query = new byte[len];
                await stream.ReadExactlyAsync(query, timeout.Token).ConfigureAwait(false);
                var resp = await ResolveAsync(query, timeout.Token).ConfigureAwait(false);
                var outBuf = new byte[2 + resp.Length];
                BinaryPrimitives.WriteUInt16BigEndian(outBuf, (ushort)resp.Length);
                Buffer.BlockCopy(resp, 0, outBuf, 2, resp.Length);
                await stream.WriteAsync(outBuf, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    // ================= RESOLVE =================

    public async Task<byte[]> ResolveAsync(byte[] query, CancellationToken ct)
    {
        if (!DnsWire.TryParseQuery(query, out var qname, out var qtype))
            return DnsWire.BuildServFail(query);

        Interlocked.Increment(ref _queries);
        string key = qname + "|" + qtype;
        if (_cache.TryGetValue(key, out var ce) && ce.ExpiresUtc > DateTime.UtcNow)
        {
            Interlocked.Increment(ref _hits);
            return WithId(ce.Response, query);
        }

        byte[] upstreamQuery = (byte[])query.Clone();
        upstreamQuery[0] = 0;
        upstreamQuery[1] = 0;

        foreach (var p in Upstreams)
        {
            ct.ThrowIfCancellationRequested();
            var r = await DohClient.QueryRawAsync(p, upstreamQuery, 4200, ct).ConfigureAwait(false);
            if (r.Ok && r.Response != null)
            {
                Interlocked.Add(ref _upstreamMs, (long)r.Ms);
                Interlocked.Increment(ref _upstreamCount);
                try
                {
                    DnsWire.TryParseAnswers(r.Response, out int rcode, out _, out uint minTtl);
                    uint ttl = Math.Clamp(minTtl, 15u, 600u);
                    if (rcode != 0) ttl = 20;
                    if (_cache.Count > 800) CleanupCache();
                    _cache[key] = new CacheEntry { Response = r.Response, ExpiresUtc = DateTime.UtcNow.AddSeconds(ttl) };
                }
                catch { }
                return WithId(r.Response, query);
            }
        }

        Interlocked.Increment(ref _failures);
        return DnsWire.BuildServFail(query);
    }

    private void CleanupCache()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _cache)
            if (kv.Value.ExpiresUtc <= now) _cache.TryRemove(kv.Key, out _);
    }

    private static byte[] WithId(byte[] response, byte[] query)
    {
        var copy = (byte[])response.Clone();
        copy[0] = query[0];
        copy[1] = query[1];
        return copy;
    }

    public ProxyStats GetStats()
    {
        long cnt = Interlocked.Read(ref _upstreamCount);
        return new ProxyStats
        {
            Upstream = Upstreams.FirstOrDefault()?.Name ?? "-",
            Queries = Interlocked.Read(ref _queries),
            CacheHits = Interlocked.Read(ref _hits),
            Failures = Interlocked.Read(ref _failures),
            AvgUpstreamMs = cnt > 0 ? (double)Interlocked.Read(ref _upstreamMs) / cnt : 0
        };
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        try { _tcp?.Stop(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _udp = null;
        _tcp = null;
        _cache.Clear();
        Log.Info("DNS-прокси остановлен");
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MZ7Zapret.Core;

public sealed class ApiRequest
{
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public Dictionary<string, string> Query { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; } = "";
}

public sealed class ApiResponse
{
    public int Status { get; set; } = 200;
    public string Json { get; set; } = "";
    public static ApiResponse Ok(object value) => new() { Status = 200, Json = JsonSerializer.Serialize(value) };
    public static ApiResponse Error(int status, string message) => new() { Status = status, Json = JsonSerializer.Serialize(new { ok = false, message }) };
}

/// <summary>Мини-сервер на 127.0.0.1:47800 для браузерного расширения и других интеграций.</summary>
public sealed class ApiServer : IDisposable
{
    public const int Port = 47800;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly Func<ApiRequest, Task<ApiResponse>> _handler;

    public bool Running { get; private set; }
    public string? LastError { get; private set; }

    public ApiServer(Func<ApiRequest, Task<ApiResponse>> handler) { _handler = handler; }

    public void Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _cts = new CancellationTokenSource();
            Running = true;
            _ = Task.Run(() => LoopAsync(_cts.Token));
            Log.Info($"Локальный API запущен: http://127.0.0.1:{Port}");
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Running = false;
            Log.Warn($"Локальный API не запущен (порт {Port}): {ex.Message}");
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(client, ct));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(6000);

                var headerBuf = new byte[32768];
                int len = 0, headerEnd = -1;
                while (headerEnd < 0 && len < headerBuf.Length)
                {
                    int n = await stream.ReadAsync(headerBuf.AsMemory(len, headerBuf.Length - len), timeout.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    len += n;
                    headerEnd = FindHeaderEnd(headerBuf, len);
                }
                if (headerEnd < 0) return;

                string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                var lines = headerText.Split("\r\n");
                var firstParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (firstParts.Length < 2) return;
                string method = firstParts[0].ToUpperInvariant();
                string target = firstParts[1];

                int contentLength = 0;
                foreach (var l in lines.Skip(1))
                {
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(l["Content-Length:".Length..].Trim(), out int cl))
                        contentLength = cl;
                }
                if (contentLength < 0 || contentLength > 131072) return;

                int bodyStart = headerEnd + 4;
                int have = len - bodyStart;
                byte[] bodyBytes;
                if (contentLength == 0) bodyBytes = Array.Empty<byte>();
                else
                {
                    bodyBytes = new byte[contentLength];
                    int copied = Math.Min(have, contentLength);
                    if (copied > 0) Buffer.BlockCopy(headerBuf, bodyStart, bodyBytes, 0, copied);
                    int offset = copied;
                    while (offset < contentLength)
                    {
                        int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), timeout.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        offset += n;
                    }
                }
                string body = bodyBytes.Length > 0 ? Encoding.UTF8.GetString(bodyBytes) : "";

                string path = target, queryStr = "";
                int q = target.IndexOf('?');
                if (q >= 0) { path = target[..q]; queryStr = target[(q + 1)..]; }
                var query = ParseQuery(queryStr);
                var req = new ApiRequest { Method = method, Path = path, Query = query, Body = body };

                ApiResponse resp;
                if (method == "OPTIONS") resp = new ApiResponse { Status = 204, Json = "" };
                else
                {
                    try { resp = await _handler(req).ConfigureAwait(false); }
                    catch (Exception ex) { resp = ApiResponse.Error(500, ex.Message); }
                }

                string reason = resp.Status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", 500 => "Internal Server Error", _ => "OK" };
                byte[] payload = resp.Status == 204 ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(resp.Json ?? "");
                string headers =
                    $"HTTP/1.1 {resp.Status} {reason}\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    $"Content-Length: {payload.Length}\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Access-Control-Allow-Headers: content-type\r\n" +
                    "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), timeout.Token).ConfigureAwait(false);
                if (payload.Length > 0) await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i + 3 < len; i++)
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10) return i;
        return -1;
    }

    private static Dictionary<string, string> ParseQuery(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(s)) return d;
        foreach (var pair in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string k = eq >= 0 ? pair[..eq] : pair;
            string v = eq >= 0 ? pair[(eq + 1)..] : "";
            try { d[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' ')); } catch { }
        }
        return d;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); _listener?.Stop(); } catch { }
        Running = false;
    }
}

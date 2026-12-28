using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

/// <summary>Нормализация доменов / URL / IP / CIDR и извлечение доменов из выделенного текста.</summary>
public static class DomainUtil
{
    private static readonly IdnMapping Idn = new();
    private static readonly Regex DomainRx = new(
        @"^(?=.{4,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CandidateRx = new(
        @"(?<![@\w.\-])(?:(?:https?|ftp)://)?(?:[a-z0-9\u00a1-\uffff](?:[a-z0-9\u00a1-\uffff\-]{0,61}[a-z0-9\u00a1-\uffff])?\.)+[a-z\u00a1-\uffff]{2,24}(?::\d{1,5})?(?:[/?#][^\s<>""'`]*)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IpCandidateRx = new(
        @"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?:/\d{1,2})?(?![\d.])",
        RegexOptions.Compiled);

    public static bool TryNormalizeIp(string raw, out string cidr)
    {
        cidr = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().Trim('"', '\'', ',', ';', '(', ')', '[', ']');
        string ipPart = s;
        int prefix = -1;
        int slash = s.LastIndexOf('/');
        if (slash > 0)
        {
            ipPart = s[..slash];
            if (!int.TryParse(s[(slash + 1)..], out prefix)) return false;
        }
        if (!IPAddress.TryParse(ipPart, out var ip)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (prefix < 0) prefix = 32;
            if (prefix > 32) return false;
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (prefix < 0) prefix = 128;
            if (prefix > 128) return false;
        }
        else return false;
        cidr = ip + "/" + prefix;
        return true;
    }

    public static bool TryNormalizeDomain(string raw, out string domain)
    {
        domain = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().Trim('"', '\'', '<', '>', '(', ')', '[', ']', ',', ';');
        if (s.Length == 0) return false;
        string host;
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host)) return false;
            host = uri.IdnHost;
        }
        else
        {
            // отделяем путь / query / fragment
            int cut = s.IndexOfAny(new[] { '/', '?', '#' });
            if (cut >= 0) s = s[..cut];
            if (s.StartsWith("//")) s = s[2..];
            // userinfo
            int at = s.LastIndexOf('@');
            if (at >= 0) s = s[(at + 1)..];
            host = s;
            // порт
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon)
            {
                string maybePort = host[(colon + 1)..];
                if (maybePort.Length > 0 && maybePort.All(char.IsDigit)) host = host[..colon];
            }
        }
        host = host.Trim().TrimEnd('.').Trim();
        while (host.StartsWith("*.", StringComparison.Ordinal)) host = host[2..];
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        if (host.Length == 0) return false;
        if (IPAddress.TryParse(host, out _)) return false;
        try
        {
            if (host.Any(c => c > 127)) host = Idn.GetAscii(host);
        }
        catch { return false; }
        host = host.ToLowerInvariant();
        if (host.Length > 253 || host.Contains("..")) return false;
        if (!DomainRx.IsMatch(host)) return false;
        var tld = host[(host.LastIndexOf('.') + 1)..];
        if (tld.All(char.IsDigit)) return false;
        domain = host;
        return true;
    }

    /// <summary>Одна запись: URL/домен или IP/CIDR. Возвращает isIp и нормализованное значение.</summary>
    public static bool TryNormalizeEntry(string raw, out bool isIp, out string value)
    {
        isIp = false;
        value = "";
        if (TryNormalizeIp(raw, out var cidr))
        {
            isIp = true; value = cidr; return true;
        }
        if (TryNormalizeDomain(raw, out var dom))
        {
            value = dom; return true;
        }
        return false;
    }

    /// <summary>Ищет домены/URL/IP в произвольном тексте (выделение в браузере, адресная строка).</summary>
    public static List<(bool isIp, string value)> ExtractCandidates(string? text, int max = 8)
    {
        var result = new List<(bool, string)>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var hits = new List<(int idx, string raw)>();
        foreach (Match m in CandidateRx.Matches(text)) hits.Add((m.Index, m.Value));
        foreach (Match m in IpCandidateRx.Matches(text)) hits.Add((m.Index, m.Value));
        foreach (var (_, raw) in hits.OrderBy(h => h.idx))
        {
            if (TryNormalizeEntry(raw, out bool isIp, out var val))
            {
                if (!result.Any(r => r.Item2.Equals(val, StringComparison.OrdinalIgnoreCase)))
                    result.Add((isIp, val));
                if (result.Count >= max) break;
            }
        }
        return result;
    }
}

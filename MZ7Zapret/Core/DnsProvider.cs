namespace MZ7Zapret.Core;

public sealed class DnsProvider
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string DohUrl { get; init; } = "";
    public string[] BootstrapIps { get; init; } = Array.Empty<string>();
    public string Description { get; init; } = "";
}

/// <summary>Каталог DoH-провайдеров для автоподбора DNS.</summary>
public static class DnsProviders
{
    public static readonly IReadOnlyList<DnsProvider> All = new List<DnsProvider>
    {
        new()
        {
            Id = "cloudflare", Name = "Cloudflare", DohUrl = "https://cloudflare-dns.com/dns-query",
            BootstrapIps = new[] { "1.1.1.1", "1.0.0.1" },
            Description = "1.1.1.1 · без фильтрации, максимальная приватность"
        },
        new()
        {
            Id = "opendns", Name = "OpenDNS", DohUrl = "https://doh.opendns.com/dns-query",
            BootstrapIps = new[] { "208.67.222.222", "208.67.220.220" },
            Description = "208.67.222.222 · Cisco OpenDNS"
        },
        new()
        {
            Id = "controld", Name = "Control D", DohUrl = "https://freedns.controld.com/p0",
            BootstrapIps = new[] { "76.76.2.0", "76.76.10.0" },
            Description = "76.76.2.0 · бесплатный, без фильтрации"
        },
        new()
        {
            Id = "comss", Name = "Comss DNS", DohUrl = "https://dns.comss.one/dns-query",
            BootstrapIps = new[] { "94.250.253.55", "91.107.124.176", "45.8.146.108" },
            Description = "российский DoH · без фильтрации"
        },
        new()
        {
            Id = "google", Name = "Google Public DNS", DohUrl = "https://dns.google/dns-query",
            BootstrapIps = new[] { "8.8.8.8", "8.8.4.4" },
            Description = "8.8.8.8 · глобальный, стабильный"
        },
        new()
        {
            Id = "quad9", Name = "Quad9", DohUrl = "https://dns.quad9.net/dns-query",
            BootstrapIps = new[] { "9.9.9.9", "149.112.112.112" },
            Description = "9.9.9.9 · блокировка вредоносных доменов"
        },
        new()
        {
            Id = "adguard", Name = "AdGuard DNS", DohUrl = "https://dns.adguard-dns.com/dns-query",
            BootstrapIps = new[] { "94.140.14.14", "94.140.15.15" },
            Description = "94.140.14.14 · блокировка рекламы и трекеров"
        },
        new()
        {
            Id = "yandex", Name = "Yandex DNS", DohUrl = "https://common.dot.dns.yandex.net/dns-query",
            BootstrapIps = new[] { "77.88.8.8", "77.88.8.1" },
            Description = "77.88.8.8 · российский, с поддержкой DoH"
        },
        new()
        {
            Id = "mullvad", Name = "Mullvad DNS", DohUrl = "https://doh.mullvad.net/dns-query",
            BootstrapIps = new[] { "194.242.2.2" },
            Description = "194.242.2.2 · без логов, без фильтрации"
        },
        new()
        {
            Id = "dnssb", Name = "DNS.SB", DohUrl = "https://doh.dns.sb/dns-query",
            BootstrapIps = new[] { "185.222.222.222", "45.11.45.11" },
            Description = "185.222.222.222 · без логов"
        },
    };

    public static DnsProvider? Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static DnsProvider? FindByHost(string host) =>
        All.FirstOrDefault(p => Uri.TryCreate(p.DohUrl, UriKind.Absolute, out var u) && string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase));
}

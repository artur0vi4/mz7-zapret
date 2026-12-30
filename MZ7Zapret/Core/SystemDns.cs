using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MZ7Zapret.Core;

public sealed class AdapterDnsEntry
{
    public int Index { get; set; }
    public string Alias { get; set; } = "";
    public string Family { get; set; } = "";
    public List<string> Servers { get; set; } = new();
}

/// <summary>Чтение/применение/восстановление DNS на активных сетевых адаптерах Windows.</summary>
public static class SystemDns
{
    private const string GetActiveScript = @"
$out = @()
foreach ($cfg in Get-NetIPConfiguration) {
  $ad = $cfg.NetAdapter
  if ($null -eq $ad -or $ad.Status -ne 'Up') { continue }
  if ($null -eq $cfg.IPv4DefaultGateway) { continue }
  if ($ad.InterfaceDescription -match 'Loopback') { continue }
  foreach ($fam in 'IPv4','IPv6') {
    $dns = Get-DnsClientServerAddress -InterfaceIndex $ad.InterfaceIndex -AddressFamily $fam -ErrorAction SilentlyContinue
    $servers = @()
    if ($dns -and $dns.ServerAddresses) { $servers = @($dns.ServerAddresses) }
    $out += [pscustomobject]@{ Index = [int]$ad.InterfaceIndex; Alias = [string]$cfg.InterfaceAlias; Family = [string]$fam; Servers = $servers }
  }
}
ConvertTo-Json -InputObject @($out) -Depth 4 -Compress
";

    public static async Task<List<AdapterDnsEntry>> GetActiveAsync()
    {
        var (code, stdout, stderr) = await RunPowerShellAsync(GetActiveScript).ConfigureAwait(false);
        if (code != 0)
            throw new InvalidOperationException("PowerShell не смог прочитать DNS: " + (stderr.Length > 0 ? stderr.Trim() : stdout.Trim()));
        string text = stdout.Trim();
        if (text.Length == 0) return new List<AdapterDnsEntry>();
        List<AdapterDnsEntry> list;
        try
        {
            list = JsonSerializer.Deserialize<List<AdapterDnsEntry>>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<AdapterDnsEntry>();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Не удалось разобрать список адаптеров: " + ex.Message);
        }
        foreach (var e in list) e.Servers ??= new List<string>();
        return list.Where(e => e.Index > 0 && e.Servers != null).ToList();
    }

    /// <summary>IPv4 → наш loopback-прокси; IPv6 DNS на этих адаптерах отключается (static none), чтобы Windows использовала IPv4-резолвер.</summary>
    public static async Task<(bool ok, string message)> ApplyAsync(IReadOnlyList<int> indices, string ipv4Dns)
    {
        if (indices.Count == 0) return (false, "Нет активных сетевых адаптеров");
        var errors = new List<string>();
        foreach (int idx in indices.Distinct())
        {
            int c4 = await RunExeAsync("netsh.exe", $"interface ipv4 set dnsservers name={idx} source=static address={ipv4Dns} register=none validate=no", 12000).ConfigureAwait(false);
            if (c4 != 0) errors.Add($"IPv4 idx {idx}: код {c4}");
            int c6 = await RunExeAsync("netsh.exe", $"interface ipv6 set dnsservers name={idx} source=static address=none", 12000).ConfigureAwait(false);
            if (c6 != 0)
            {
                int c6b = await RunExeAsync("netsh.exe", $"interface ipv6 set dnsservers name={idx} static none", 12000).ConfigureAwait(false);
                if (c6b != 0) errors.Add($"IPv6 idx {idx}: код {c6}/{c6b}");
            }
        }
        return errors.Count == 0 ? (true, "DNS прописан") : (false, string.Join("; ", errors));
    }

    public static async Task<(bool ok, string message)> RestoreAsync(IReadOnlyList<AdapterDnsEntry> backup)
    {
        var errors = new List<string>();
        foreach (var e in backup)
        {
            string fam = e.Family.Equals("IPv6", StringComparison.OrdinalIgnoreCase) ? "ipv6" : "ipv4";
            var servers = e.Servers.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (servers.Count == 0)
            {
                int c = await RunExeAsync("netsh.exe", $"interface {fam} set dnsservers name={e.Index} source=dhcp", 12000).ConfigureAwait(false);
                if (c != 0) errors.Add($"{fam} idx {e.Index} dhcp: код {c}");
                continue;
            }
            int c1 = await RunExeAsync("netsh.exe", $"interface {fam} set dnsservers name={e.Index} source=static address={servers[0]} register=none validate=no", 12000).ConfigureAwait(false);
            if (c1 != 0) errors.Add($"{fam} idx {e.Index} set: код {c1}");
            for (int i = 1; i < servers.Count; i++)
            {
                int c2 = await RunExeAsync("netsh.exe", $"interface {fam} add dnsservers name={e.Index} address={servers[i]} index={i + 1} validate=no", 12000).ConfigureAwait(false);
                if (c2 != 0) errors.Add($"{fam} idx {e.Index} add {i + 1}: код {c2}");
            }
        }
        return errors.Count == 0 ? (true, "DNS восстановлен") : (false, string.Join("; ", errors));
    }

    public static async Task FlushAsync()
    {
        try { await RunExeAsync("ipconfig.exe", "/flushdns", 8000).ConfigureAwait(false); } catch { }
    }

    private static async Task<(int code, string stdout, string stderr)> RunPowerShellAsync(string script, int timeoutMs = 30000)
    {
        try
        {
            string full = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8\n$ProgressPreference='SilentlyContinue'\n$ErrorActionPreference='Stop'\n" + script;
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + enc)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "", "powershell.exe не запустился");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "", "таймаут PowerShell"); }
            return (p.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (Exception ex) { return (-1, "", ex.Message); }
    }

    private static async Task<int> RunExeAsync(string exe, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p == null) return -1;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return -1; }
            _ = await o.ConfigureAwait(false);
            _ = await e.ConfigureAwait(false);
            return p.ExitCode;
        }
        catch { return -1; }
    }
}

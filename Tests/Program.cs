using System.Diagnostics;
using System.Text;
using MZ7Zapret.Core;

Console.OutputEncoding = Encoding.UTF8;
string? root = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : null;

if (args.Contains("--dump"))
{
    var p = StrategyParser.Parse(root!, "general.bat");
    Console.WriteLine("DUMP (" + p.Args.Count + "):");
    for (int i = 0; i < p.Args.Count; i++) Console.WriteLine($"  [{i}] <{p.Args[i]}>");
    return 0;
}

if (args.Contains("--elevated-test"))
{
    var sb = new StringBuilder();
    string outFile = Path.Combine(Path.GetTempPath(), "mz7-elevated-test.txt");
    try
    {
        bool isAdmin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        sb.AppendLine("isAdmin=" + isAdmin);
        var install = new ZapretInstall(root!);
        var st0 = await ServiceManager.QueryAsync();
        sb.AppendLine($"initial: installed={st0.Installed} state={st0.State} winws={st0.WinwsRunning}");

        var (ok, msg) = await ServiceManager.InstallAndStartAsync(root!, "general.bat");
        sb.AppendLine($"install+start general.bat: ok={ok} msg={msg}");
        await Task.Delay(1500);
        var st1 = await ServiceManager.QueryAsync();
        sb.AppendLine($"after start: installed={st1.Installed} state={st1.State} winws={st1.WinwsRunning} active={st1.IsActive}");
        var (qcCode, qcText) = await ServiceManager.ScAsync("qc zapret");
        sb.AppendLine("sc qc (exit " + qcCode + "):");
        foreach (var l in qcText.Split('\n')) sb.AppendLine("   " + l.TrimEnd());

        var settings = SettingsStore.Load();
        var picker = new AutoPicker(settings);
        var strategies = install.GetStrategies();
        var swAll = Stopwatch.StartNew();
        var outcome = await picker.RunAsync(install, strategies, new InlineProgress<PickProgress>(p =>
        {
            if (p.Done != null) sb.AppendLine($"  [{p.Index}/{p.Total}] {p.Done.File}: {p.Done.Success}/{p.Done.Total} avg={p.Done.AvgMs:0}ms discord={p.Done.Discord} yt={p.Done.YouTube} g={p.Done.Google} cf={p.Done.Cloudflare} err={p.Done.Error}");
        }), CancellationToken.None);
        sb.AppendLine($"PICK elapsed={swAll.Elapsed.TotalSeconds:0.0}s cancelled={outcome.Cancelled} winner={outcome.Winner?.File} summary={outcome.Summary} err={outcome.Error}");
        await Task.Delay(1500);
        var st2 = await ServiceManager.QueryAsync();
        sb.AppendLine($"after pick: state={st2.State} winws={st2.WinwsRunning} active={st2.IsActive} strategy={SettingsStore.Load().Strategy}");

        await ServiceManager.DisableAsync();
        await Task.Delay(1000);
        var st3 = await ServiceManager.QueryAsync();
        sb.AppendLine($"after disable: installed={st3.Installed} state={st3.State} winws={st3.WinwsRunning} active={st3.IsActive}");

        string winnerFile = outcome.Winner?.File ?? "general.bat";
        var (ok2, msg2) = await ServiceManager.InstallAndStartAsync(root!, winnerFile);
        await Task.Delay(1500);
        var st4 = await ServiceManager.QueryAsync();
        sb.AppendLine($"re-enable {winnerFile}: ok={ok2} msg={msg2} state={st4.State} winws={st4.WinwsRunning} active={st4.IsActive}");

        var procs = Process.GetProcessesByName("winws2");
        sb.AppendLine("winws2 processes: " + procs.Length);
        foreach (var pr in procs) { try { sb.AppendLine("  pid=" + pr.Id + " path=" + pr.MainModule?.FileName); } catch { } }
    }
    catch (Exception ex) { sb.AppendLine("ELEVATED TEST CRASH: " + ex); }
    File.WriteAllLines(outFile, sb.ToString().Split('\n'));
    return 0;
}

if (args.Contains("--elevated-quick"))
{
    var sb = new StringBuilder();
    string outFile = Path.Combine(Path.GetTempPath(), "mz7-elevated-quick.txt");
    try
    {
        bool isAdmin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        sb.AppendLine("isAdmin=" + isAdmin);
        var settings = SettingsStore.Load();
        string strategy = string.IsNullOrWhiteSpace(settings.Strategy) ? "general.bat" : settings.Strategy;
        var st0 = await ServiceManager.QueryAsync();
        sb.AppendLine($"initial: installed={st0.Installed} state={st0.State} winws={st0.WinwsRunning} active={st0.IsActive} strategy={strategy}");
        var (ok, msg) = await ServiceManager.InstallAndStartAsync(root!, strategy);
        await Task.Delay(1200);
        var st1 = await ServiceManager.QueryAsync();
        sb.AppendLine($"install+start: ok={ok} msg={msg} state={st1.State} winws={st1.WinwsRunning} active={st1.IsActive}");
        await ServiceManager.DisableAsync();
        await Task.Delay(900);
        var st2 = await ServiceManager.QueryAsync();
        sb.AppendLine($"disable: installed={st2.Installed} state={st2.State} winws={st2.WinwsRunning} active={st2.IsActive}");
        var (ok2, msg2) = await ServiceManager.InstallAndStartAsync(root!, strategy);
        await Task.Delay(1200);
        var st3 = await ServiceManager.QueryAsync();
        sb.AppendLine($"re-enable: ok={ok2} msg={msg2} state={st3.State} winws={st3.WinwsRunning} active={st3.IsActive}");
    }
    catch (Exception ex) { sb.AppendLine("QUICK TEST CRASH: " + ex); }
    File.WriteAllLines(outFile, sb.ToString().Split('\n'));
    return 0;
}

if (args.Contains("--dns-test"))
{
    var sb = new StringBuilder();
    string outFile = Path.Combine(Path.GetTempPath(), "mz7-dns-test.txt");
    string settingsBefore = File.Exists(AppPaths.SettingsFile) ? File.ReadAllText(AppPaths.SettingsFile) : "";
    DnsManager? dm = null;
    try
    {
        bool isAdmin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        sb.AppendLine("isAdmin=" + isAdmin);
        sb.AppendLine("before DNS:");
        foreach (var a in await SystemDns.GetActiveAsync()) sb.AppendLine($"  #{a.Index} {a.Alias} {a.Family}: [{string.Join(", ", a.Servers)}]");

        dm = new DnsManager(SettingsStore.Load());
        var outcome = await dm.AutoPickAndApplyAsync(new InlineProgress<DnsProbeProgress>(p =>
        {
            if (p.Done != null) sb.AppendLine($"  [{p.Index}/{p.Total}] {p.Done.Name}: ok={p.Done.Ok} avg={p.Done.AvgMs:0}ms answers={p.Done.Answers} err={p.Done.Error}");
        }), CancellationToken.None);
        sb.AppendLine($"AUTO: ok={outcome.Ok} provider={outcome.ProviderName}({outcome.ProviderId}) latency={outcome.LatencyMs:0}ms proxy={outcome.ProxyIp} msg={outcome.Message}");

        sb.AppendLine("during DNS:");
        foreach (var a in await SystemDns.GetActiveAsync()) sb.AppendLine($"  #{a.Index} {a.Alias} {a.Family}: [{string.Join(", ", a.Servers)}]");

        try
        {
            var ips = await System.Net.Dns.GetHostAddressesAsync("example.com");
            sb.AppendLine("resolve example.com through system (our proxy): " + string.Join(", ", ips.Select(i => i.ToString()).Take(4)));
        }
        catch (Exception ex) { sb.AppendLine("resolve through our proxy FAILED: " + ex.Message); }
        {
            await SystemDns.FlushAsync();
            long q0 = dm.Proxy?.GetStats().Queries ?? 0;
            long h0 = dm.Proxy?.GetStats().CacheHits ?? 0;
            try
            {
                var f1 = await System.Net.Dns.GetHostAddressesAsync("www.wikipedia.org");
                sb.AppendLine($"fresh resolve www.wikipedia.org: {f1.Length} ips ({string.Join(", ", f1.Select(i => i.ToString()).Take(2))})");
            }
            catch (Exception ex) { sb.AppendLine("fresh resolve www.wikipedia.org FAILED: " + ex.Message); }
            try
            {
                var f2 = await System.Net.Dns.GetHostAddressesAsync("discord.gg");
                sb.AppendLine($"fresh resolve discord.gg: {f2.Length} ips ({string.Join(", ", f2.Select(i => i.ToString()).Take(2))})");
            }
            catch (Exception ex) { sb.AppendLine("fresh resolve discord.gg FAILED: " + ex.Message); }
            await Task.Delay(500);
            var stNow = dm.Proxy?.GetStats();
            sb.AppendLine($"our proxy queries delta={((stNow?.Queries ?? 0) - q0)} hits delta={((stNow?.CacheHits ?? 0) - h0)} (total queries={stNow?.Queries} hits={stNow?.CacheHits} fails={stNow?.Failures})");
        }
        try
        {
            var r = await DnsResolver.ResolveAsync("discord.com");
            sb.AppendLine($"DnsResolver discord.com: {r.Source} -> {string.Join(", ", r.Cidrs.Take(4))}");
        }
        catch (Exception ex) { sb.AppendLine("DnsResolver failed: " + ex.Message); }
        if (dm.Proxy != null)
        {
            var st = dm.Proxy.GetStats();
            sb.AppendLine($"proxy stats: queries={st.Queries} hits={st.CacheHits} fails={st.Failures} avgUpstream={st.AvgUpstreamMs:0}ms upstream={st.Upstream}");
        }

        bool restored = await dm.DisableAsync();
        sb.AppendLine("disable restored=" + restored);
        sb.AppendLine("after DNS:");
        foreach (var a in await SystemDns.GetActiveAsync()) sb.AppendLine($"  #{a.Index} {a.Alias} {a.Family}: [{string.Join(", ", a.Servers)}]");
        try
        {
            var ips2 = await System.Net.Dns.GetHostAddressesAsync("example.com");
            sb.AppendLine("resolve example.com after restore: " + string.Join(", ", ips2.Select(i => i.ToString()).Take(2)));
        }
        catch (Exception ex) { sb.AppendLine("resolve after restore FAILED: " + ex.Message); }
    }
    catch (Exception ex) { sb.AppendLine("DNS TEST CRASH: " + ex); }
    finally
    {
        try { dm?.Dispose(); } catch { }
        try { if (!string.IsNullOrEmpty(settingsBefore)) File.WriteAllText(AppPaths.SettingsFile, settingsBefore); } catch { }
    }
    File.WriteAllLines(outFile, sb.ToString().Split('\n'));
    return 0;
}

if (args.Contains("--status"))
{
    var st = await ServiceManager.QueryAsync();
    Console.WriteLine($"installed={st.Installed} state={st.State} winws={st.WinwsRunning} active={st.IsActive}");
    var (code, qc) = await ServiceManager.ScAsync("qc zapret");
    Console.WriteLine(qc);
    return 0;
}

bool net = !args.Contains("--no-net");
var lines = await SelfTest.RunAsync(root, net);
foreach (var l in lines) Console.WriteLine(l);
return lines.Any(l => l.StartsWith("TOTAL:") && !l.Contains("fail=0")) ? 1 : 0;

sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _action;
    public InlineProgress(Action<T> action) { _action = action; }
    public void Report(T value) => _action(value);
}

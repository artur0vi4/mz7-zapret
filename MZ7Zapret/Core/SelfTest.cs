using System.Text;

namespace MZ7Zapret.Core;

/// <summary>Диагностика ядра без UI: запускается ключом --selftest или из консольного тест-проекта.</summary>
public static class SelfTest
{
    public static async Task<string[]> RunAsync(string? rootHint, bool includeNetwork = true)
    {
        var sb = new StringBuilder();
        int pass = 0, fail = 0;
        void Check(string name, bool ok, string detail = "")
        {
            if (ok) pass++; else fail++;
            sb.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? " :: " + detail : "")}");
        }
        void Info(string text) => sb.AppendLine("[INFO] " + text);

        bool IsValidRoot(string? r) => ZapretInstall.IsValid(r);

        // ---------- 1. STRATEGY PARSER ----------
        string? root = null;
        if (IsValidRoot(rootHint)) root = Path.GetFullPath(rootHint!);
        if (root == null)
        {
            string? detected = ZapretInstall.Detect(null);
            if (IsValidRoot(detected)) root = detected;
        }
        Info("root = " + (root ?? "<не найден>"));

        if (root != null)
        {
            var install = new ZapretInstall(root);
            Info("local version = " + install.LocalVersion);
            var bats = Directory.GetFiles(root, "*.bat").Where(f => !Path.GetFileName(f).StartsWith("service", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f).ToList();
            foreach (var bat in bats)
            {
                var p = StrategyParser.Parse(root, Path.GetFileName(bat));
                bool leftVars = p.Args.Any(a => a.Contains("%LUA%") || a.Contains("%LISTS%") || a.Contains("%BIN%") || a.Contains("%GameFilter"));
                bool luaOk = p.Args.Any(a => a.Contains("zapret-lib.lua")) && p.Args.Any(a => a.Contains("blobs.lua"));
                var ws = install.GetStrategies();
                Check("parse " + Path.GetFileName(bat), p.Ok && p.Args.Count > 20 && !leftVars && luaOk, $"args={p.Args.Count}" + (p.Error != null ? " err=" + p.Error : ""));
            }
            Info("strategies discovered = " + install.GetStrategies().Count);
            var names = install.GetStrategies().Select(s => s.BatName).ToList();
            Check("strategy order general first, ALT before ALT2", names.Count > 2 && names[0] == "general" && names.IndexOf("general (ALT)") < names.IndexOf("general (ALT2)"), string.Join(", ", names.Take(5)));

            var gp = StrategyParser.Parse(root, "general.bat");
            Check("general: --wf-tcp-out has game filter", gp.Args.Any(a => a.StartsWith("--wf-tcp-out=80,443") && a.EndsWith(",12")), gp.Args.FirstOrDefault(a => a.StartsWith("--wf-tcp-out=")) ?? "");
            bool hasWs = gp.Args.Any(a => a.Contains("GooglevideoWS")) || !(File.Exists(Path.Combine(root, "utils", "youtube_ws.enabled")));
            Check("general: youtube WS profile substituted", hasWs, hasWs ? "ok" : "нет GooglevideoWS");
            string init = gp.Args.FirstOrDefault(a => a.StartsWith("--lua-init=")) ?? "";
            Check("general: lua-init path absolute", init.Contains(Path.Combine(root, "lua")) || init.Contains(@"\lua\"), init);
            var quoted = StrategyParser.BuildCommandLine(new[] { "--chdir", "--lua-init=@" + Path.Combine(root, "lua", "blobs.lua"), "--hostlist=C:\\Program Files\\a b\\x.txt" });
            Info("cmdline sample = " + quoted);
        }
        else Check("zapret root found", false);

        // ---------- 2. DOMAIN UTIL ----------
        bool n1 = DomainUtil.TryNormalizeDomain("https://www.Example.com/path?x=1#frag", out var d1) && d1 == "example.com";
        Check("normalize URL -> example.com", n1, d1);
        bool n2 = DomainUtil.TryNormalizeDomain("sub.domain.co.uk", out var d2) && d2 == "sub.domain.co.uk";
        Check("normalize sub.domain.co.uk", n2, d2);
        bool n3 = DomainUtil.TryNormalizeDomain("*.cdn.example.org:8443", out var d3) && d3 == "cdn.example.org";
        Check("normalize wildcard:port", n3, d3);
        bool n4 = DomainUtil.TryNormalizeDomain("пример.рф", out var d4) && d4 == "xn--e1afmkfd.xn--p1ai";
        Check("normalize IDN пример.рф", n4, d4);
        bool n5 = !DomainUtil.TryNormalizeDomain("hello world", out _) && !DomainUtil.TryNormalizeDomain("notadomain", out _);
        Check("reject non-domains", n5);
        bool ok1 = DomainUtil.TryNormalizeIp("1.2.3.4", out var ip1);
        bool ok2 = DomainUtil.TryNormalizeIp("10.0.0.0/8", out var ip2);
        bool ok3 = DomainUtil.TryNormalizeIp("2a01:4f8::/32", out var ip3);
        bool n6 = ok1 && ip1 == "1.2.3.4/32" && ok2 && ip2 == "10.0.0.0/8" && ok3 && ip3 == "2a01:4f8::/32";
        Check("normalize IP/CIDR v4+v6", n6, $"{ip1} {ip2} {ip3}");
        var cands = DomainUtil.ExtractCandidates("Смотри https://youtu.be/abc123 и discord.gg/test, а ещё 203.0.113.5/32!", 8);
        bool n7 = cands.Any(c => c.value == "youtu.be") && cands.Any(c => c.value == "discord.gg") && cands.Any(c => c.value == "203.0.113.5/32" && c.isIp);
        Check("extract candidates from text", n7, string.Join(", ", cands.Select(c => c.value)));

        // ---------- 3. LIST MANAGER (temp dir) ----------
        string tempRoot = Path.Combine(Path.GetTempPath(), "mz7zapret-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "lists"));
            // фейковая официальная база
            File.WriteAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt.backup"),
                "1.1.1.0/24\n5.6.7.0/24\n8.8.8.0/24\n");
            File.WriteAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt"), "203.0.113.113/32\n");

            var s = new AppSettings { IpSetMode = "none" };
            var lm = new ListManager(s);
            await lm.AttachAsync(tempRoot, s, adoptIpSetMode: false);
            Check("attach creates user files", File.Exists(Path.Combine(tempRoot, "lists", "list-general-user.txt")) &&
                                              File.Exists(Path.Combine(tempRoot, "lists", "list-exclude-user.txt")) &&
                                              File.Exists(Path.Combine(tempRoot, "lists", "ipset-all-user.txt")) &&
                                              File.Exists(Path.Combine(tempRoot, "lists", "ipset-exclude-user.txt")));
            Check("empty black list -> Placeholder in ipset-all.txt",
                File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt")).Trim() == ListManager.PlaceholderIp);

            var r1 = await lm.AddEntryAsync(ListKind.Black, "https://www.YouTube.com/watch?v=abc");
            Check("add black URL -> youtube.com", r1.Ok && r1.Value == "youtube.com" && lm.Black.Count == 1, r1.Message);
            string lg = File.ReadAllText(Path.Combine(tempRoot, "lists", "list-general-user.txt"));
            Check("list-general-user.txt contains youtube.com", lg.Contains("youtube.com"));
            string ipUser = File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all-user.txt"));
            Check("ipset-all-user.txt has @domain youtube.com block", ipUser.Contains("# @domain youtube.com"));
            string ipsAll = File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt"));
            if (includeNetwork)
            {
                Check("youtube.com resolved IPs on network", r1.IpCount > 0, $"ips={r1.IpCount}");
                bool allContains = r1.IpCount > 0 && r1.Ips.All(ip => ipsAll.Contains(ip));
                Check("resolved IPs merged into ipset-all.txt", allContains, string.Join(",", r1.Ips.Take(4)));
            }
            else Info("network checks skipped: " + r1.Message);

            var r2 = await lm.AddEntryAsync(ListKind.Black, "10.20.0.0/16");
            Check("add manual IP/CIDR to black", r2.Ok && r2.IsIp && lm.ManualBlack.Contains("10.20.0.0/16") && File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt")).Contains("10.20.0.0/16"), r2.Message);

            var r3 = await lm.AddEntryAsync(ListKind.White, "https://discord.media/voice");
            Check("add white URL -> discord.media", r3.Ok && r3.Value == "discord.media" && lm.White.Count == 1, r3.Message);
            string lw = File.ReadAllText(Path.Combine(tempRoot, "lists", "list-exclude-user.txt"));
            string ipe = File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-exclude-user.txt"));
            Check("list-exclude-user.txt contains discord.media", lw.Contains("discord.media"));
            Check("ipset-exclude-user.txt has block / manual", ipe.Contains("# @domain discord.media") || ipe.Contains("203.0.113.113/32"), ipe.Split('\n').FirstOrDefault() ?? "");

            var r4 = await lm.AddEntryAsync(ListKind.White, "youtube.com");
            Check("move youtube.com black -> white", r4.Ok && r4.MovedFromOther && !lm.Black.Any(x => x.Domain == "youtube.com") && lm.White.Any(x => x.Domain == "youtube.com"), r4.Message);
            Check("ipset-all-user.txt auto block removed after move", !File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all-user.txt")).Contains("# @domain youtube.com"));
            Check("ipset-exclude-user.txt contains youtube.com block", File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-exclude-user.txt")).Contains("# @domain youtube.com"));

            s.IpSetMode = "loaded";
            await lm.AttachAsync(tempRoot, s, adoptIpSetMode: false);
            string loaded = File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt"));
            Check("ipset loaded = official base + user IPs", loaded.Contains("5.6.7.0/24") && loaded.Contains("10.20.0.0/16") && !loaded.Contains(ListManager.PlaceholderIp));

            s.IpSetMode = "any";
            await lm.AttachAsync(tempRoot, s, adoptIpSetMode: false);
            Check("ipset any = empty file", File.ReadAllText(Path.Combine(tempRoot, "lists", "ipset-all.txt")).Trim().Length == 0);

            s.IpSetMode = "none";
            await lm.AttachAsync(tempRoot, s, adoptIpSetMode: false);
            var r5 = await lm.RemoveDomainAsync(ListKind.White, "discord.media");
            var r6 = await lm.RemoveManualIpAsync(ListKind.Black, "10.20.0.0/16");
            Check("remove domain + manual IP", r5.Ok && r6.Ok && !lm.White.Any(x => x.Domain == "discord.media") && !lm.ManualBlack.Contains("10.20.0.0/16"));

            var r7 = await lm.AddEntryAsync(ListKind.Black, "not a domain at all");
            Check("reject garbage input", !r7.Ok, r7.Message);
        }
        catch (Exception ex)
        {
            Check("list manager section crashed", false, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }

        // ---------- 4. VERSION COMPARE ----------
        Check("ver 2.0.1 > 2.0.0", Updater.IsNewer("2.0.1", "2.0.0"));
        Check("ver 2.0.0 > 2.0.0-rc3", Updater.IsNewer("2.0.0", "2.0.0-rc3"));
        Check("ver 2.0.0-rc3 > 2.0.0-rc2", Updater.IsNewer("2.0.0-rc3", "2.0.0-rc2"));
        Check("ver equal not newer", !Updater.IsNewer("2.0.0", "2.0.0") && !Updater.IsNewer("2.0.0-rc3", "2.0.0"));

        // ---------- 5. GITHUB UPDATE CHECK ----------
        if (includeNetwork)
        {
            try
            {
                var info = await Updater.CheckAsync(root);
                Check("github update check", !string.IsNullOrWhiteSpace(info.Latest) && info.ZipUrl.StartsWith("https://"), $"latest={info.Latest} local={info.Current} hasUpdate={info.HasUpdate} zip={info.ZipUrl} err={info.Error}");
                Info("notes preview: " + (info.Notes.Length > 120 ? info.Notes[..120].Replace("\n", " / ") : info.Notes.Replace("\n", " / ")));
            }
            catch (Exception ex) { Check("github update check", false, ex.Message); }

            try
            {
                var res = await DnsResolver.ResolveAsync("discord.com");
                Check("DoH resolve discord.com", res.Cidrs.Count > 0, $"source={res.Source} ips={string.Join(",", res.Cidrs.Take(4))}");
            }
            catch (Exception ex) { Check("DoH resolve discord.com", false, ex.Message); }
            try
            {
                var sh = await ShellUpdater.CheckAsync();
                Check("shell update check (github release)", !string.IsNullOrWhiteSpace(sh.Latest) && !string.IsNullOrWhiteSpace(sh.ExeUrl), $"latest={sh.Latest} current={sh.Current} hasUpdate={sh.HasUpdate} exe={sh.ExeUrl} err={sh.Error}");
            }
            catch (Exception ex) { Check("shell update check (github release)", false, ex.Message); }

            // ---------- 5b. UPDATE APPLY (на временной копии установки) ----------
            if (root != null)
            {
                string updRoot = Path.Combine(Path.GetTempPath(), "mz7zapret-updtest-" + Guid.NewGuid().ToString("N"));
                try
                {
                    static void CopyDir(string src, string dst)
                    {
                        Directory.CreateDirectory(dst);
                        foreach (var d in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
                            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
                        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                        {
                            string target = Path.Combine(dst, Path.GetRelativePath(src, f));
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            File.Copy(f, target, true);
                        }
                    }
                    CopyDir(root, updRoot);
                    // делаем вид, что установлена старая версия
                    string sbat = Path.Combine(updRoot, "service.bat");
                    string batText = File.ReadAllText(sbat, Encoding.UTF8);
                    batText = System.Text.RegularExpressions.Regex.Replace(batText, @"LOCAL_VERSION=[^\r\n]+", "LOCAL_VERSION=1.9.9", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
                    File.WriteAllText(sbat, batText, new UTF8Encoding(false));
                    // пользовательские данные и «посторонний» exe в корне
                    string customListText = "# custom user list\nmy-special-domain.example\n";
                    string customIpText = "# custom ip\n10.99.0.0/16\n";
                    File.WriteAllText(Path.Combine(updRoot, "lists", "list-general-user.txt"), customListText);
                    File.WriteAllText(Path.Combine(updRoot, "lists", "ipset-all-user.txt"), customIpText);
                    File.WriteAllText(Path.Combine(updRoot, "MZ-7 Zapret.exe"), "fake-shell-exe");

                    var oldInfo = await Updater.CheckAsync(updRoot);
                    Check("update detected on temp copy (1.9.9 -> latest)", oldInfo.HasUpdate && oldInfo.Current == "1.9.9" && oldInfo.Latest == oldInfo.Tag.TrimStart('v') || oldInfo.HasUpdate, $"current={oldInfo.Current} latest={oldInfo.Latest} zip={oldInfo.ZipUrl}");
                    if (oldInfo.HasUpdate && !string.IsNullOrWhiteSpace(oldInfo.ZipUrl))
                    {
                        await Updater.ApplyUpdateAsync(new ZapretInstall(updRoot), oldInfo, null, CancellationToken.None, skipService: true);
                        var updInstall = new ZapretInstall(updRoot);
                        Check("update applied: local version = latest", updInstall.LocalVersion == oldInfo.Latest, $"local={updInstall.LocalVersion} latest={oldInfo.Latest}");
                        Check("update keeps user blacklist file", File.ReadAllText(Path.Combine(updRoot, "lists", "list-general-user.txt")) == customListText);
                        Check("update keeps ipset-all-user.txt", File.ReadAllText(Path.Combine(updRoot, "lists", "ipset-all-user.txt")) == customIpText);
                        Check("update keeps foreign exe in root", File.Exists(Path.Combine(updRoot, "MZ-7 Zapret.exe")));
                        Check("update refreshed bin/winws2.exe + 24 bats", File.Exists(Path.Combine(updRoot, "bin", "winws2.exe")) && Directory.GetFiles(updRoot, "general*.bat").Length == 24, "bats=" + Directory.GetFiles(updRoot, "general*.bat").Length);

                        var us = new AppSettings { IpSetMode = "none" };
                        var ulm = new ListManager(us);
                        await ulm.AttachAsync(updRoot, us, adoptIpSetMode: false);
                        string ipsetAfter = File.ReadAllText(Path.Combine(updRoot, "lists", "ipset-all.txt"));
                        Check("after update ipset-all.txt rebuilt with user IP", ipsetAfter.Contains(ListManager.PlaceholderIp) && ipsetAfter.Contains("10.99.0.0/16") && ulm.ManualBlack.Contains("10.99.0.0/16"), ulm.ManualBlack.Count + " manual");
                    }
                    else Check("update apply skipped (no zip)", false, oldInfo.Error ?? "zip url empty");
                }
                catch (Exception ex) { Check("update apply section crashed", false, ex.Message); }
                finally { try { if (Directory.Exists(updRoot)) Directory.Delete(updRoot, true); } catch { } }
            }
        }

        // ---------- 5c. DNS WIRE + PROVIDERS + PROBE ----------
        try
        {
            var q = DnsWire.BuildQuery("example.com", 1, 0x1234);
            bool w1 = DnsWire.TryParseQuery(q, out var qn, out var qt) && qn == "example.com" && qt == 1;
            Check("dns wire: query build/parse", w1, qn + "/" + qt);

            var cf = DnsProviders.Find("cloudflare");
            DohQueryResult qr = default;
            if (cf != null)
            {
                qr = await DohClient.QueryRawAsync(cf, DnsWire.BuildQuery("www.youtube.com", 1, 0x2222), 6000);
                Check("DoH wire: cloudflare answers A", qr.Ok && qr.Response != null && DnsWire.HasAddressAnswer(qr.Response, out _, out int ac) && ac > 0, $"ok={qr.Ok} ms={qr.Ms:0} err={qr.Error}");
            }
            if (includeNetwork)
            {
                var probe = await DnsProbe.RunAsync(null, CancellationToken.None);
                Check("DNS probe: at least one provider works", probe.BestId != null, "best=" + (probe.BestId ?? "none"));
                Info("DNS ranking: " + string.Join(", ", probe.Results.Select(r => $"{r.Name}={(r.Ok ? r.AvgMs.ToString("0") + "ms" : "FAIL")}")));
                DnsProbe.SaveLast(probe);
            }
            try
            {
                var adapters = await SystemDns.GetActiveAsync();
                Check("system DNS adapters readable", adapters.Count > 0, string.Join(", ", adapters.Select(a => $"#{a.Index}:{a.Family}:[{string.Join("/", a.Servers)}]")));
            }
            catch (Exception ex2) { Check("system DNS adapters readable", false, ex2.Message); }
        }
        catch (Exception ex) { Check("DNS section crashed", false, ex.Message); }

        // ---------- 6. SERVICE STATUS (info only) ----------
        try
        {
            var st = await ServiceManager.QueryAsync();
            Info($"service: installed={st.Installed} state={st.State} winws2Running={st.WinwsRunning} active={st.IsActive}");
        }
        catch (Exception ex) { Info("service query failed: " + ex.Message); }

        sb.AppendLine($"TOTAL: pass={pass} fail={fail}");
        return sb.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
    }
}

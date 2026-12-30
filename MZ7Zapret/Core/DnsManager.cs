namespace MZ7Zapret.Core;

public sealed class DnsApplyOutcome
{
    public bool Ok { get; set; }
    public bool Cancelled { get; set; }
    public string Message { get; set; } = "";
    public string? ProviderId { get; set; }
    public string? ProviderName { get; set; }
    public double LatencyMs { get; set; }
    public string ProxyIp { get; set; } = "";
    public List<DnsProbeResult> Results { get; set; } = new();
}

/// <summary>
/// Управляет автоподбором DNS: тест DoH-провайдеров → выбор лучшего → локальный прокси на 127.0.0.2:53 →
/// прописывание этого адреса в DNS активных адаптеров → восстановление прежних настроек при выходе/выключении.
/// </summary>
public sealed class DnsManager : IDisposable
{
    private sealed class DnsState
    {
        public bool Applied { get; set; }
        public string? ProviderId { get; set; }
        public string? ProxyIp { get; set; }
    }

    private sealed class CacheFile
    {
        public Dictionary<string, string[]> Cache { get; set; } = new();
    }

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _pendingAuto;

    public LocalDohProxy? Proxy { get; private set; }
    public bool Applied { get; private set; }
    public string ProxyIp { get; private set; } = "";
    public DnsProbeOutcome? LastProbe { get; private set; }
    public event Action? Changed;

    public DnsManager(AppSettings settings)
    {
        _settings = settings;
        LastProbe = DnsProbe.LoadLast();
        DnsResolver.PreferredProviderId = settings.DnsProviderId;
    }

    // ================= AUTO PICK + APPLY =================

    public async Task<DnsApplyOutcome> AutoPickAndApplyAsync(IProgress<DnsProbeProgress>? progress, CancellationToken ct)
    {
        var outcome = new DnsApplyOutcome();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Applied) await DisableCoreAsync().ConfigureAwait(false);
            DohClient.AllowSystemDns = true;

            var probe = await DnsProbe.RunAsync(progress, ct).ConfigureAwait(false);
            LastProbe = probe;
            DnsProbe.SaveLast(probe);
            outcome.Results = probe.Results;
            Changed?.Invoke();

            var best = probe.Results.FirstOrDefault(r => r.Ok);
            if (best == null || string.IsNullOrEmpty(best.ProviderId))
            {
                outcome.Ok = false;
                outcome.Message = "Ни один DoH-провайдер не ответил — системный DNS не тронут";
                return outcome;
            }
            var bestProv = DnsProviders.Find(best.ProviderId);
            if (bestProv == null) { outcome.Ok = false; outcome.Message = "Неизвестный провайдер"; return outcome; }

            var upstreams = new List<DnsProvider> { bestProv };
            foreach (var r in probe.Results.Where(r => r.Ok && r.ProviderId != best.ProviderId))
            {
                var p = DnsProviders.Find(r.ProviderId);
                if (p != null) upstreams.Add(p);
            }

            // Свежий снимок IP-хостов провайдеров: понадобится, когда системный DNS станет нашим прокси
            await DohClient.RefreshHostCacheAsync(bestProv, ct).ConfigureAwait(false);
            SettingsStore.SaveJson(AppPaths.DnsCacheFile, new CacheFile { Cache = DohClient.ExportCache() });

            List<AdapterDnsEntry> before;
            try { before = await SystemDns.GetActiveAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                outcome.Ok = false;
                outcome.Message = "Не удалось прочитать текущий DNS: " + ex.Message;
                return outcome;
            }
            if (before.Count == 0) { outcome.Ok = false; outcome.Message = "Не найден активный сетевой адаптер с интернетом"; return outcome; }

            var proxy = new LocalDohProxy(upstreams);
            if (!proxy.Start())
            {
                outcome.Ok = false;
                outcome.Message = "Не удалось занять loopback-адрес для DNS-прокси (127.0.0.2–9:53)";
                return outcome;
            }
            Proxy = proxy;
            ProxyIp = proxy.ListenIp;
            DohClient.AllowSystemDns = false;

            var indices = before.Select(e => e.Index).Distinct().ToArray();
            var (ok, msg) = await SystemDns.ApplyAsync(indices, ProxyIp).ConfigureAwait(false);
            if (!ok)
            {
                await SystemDns.RestoreAsync(before).ConfigureAwait(false);
                await SystemDns.FlushAsync().ConfigureAwait(false);
                proxy.Dispose();
                Proxy = null;
                ProxyIp = "";
                DohClient.AllowSystemDns = true;
                outcome.Ok = false;
                outcome.Message = "Не удалось прописать DNS: " + msg;
                return outcome;
            }

            SettingsStore.SaveJson(AppPaths.DnsBackupFile, before);
            SettingsStore.SaveJson(AppPaths.DnsStateFile, new DnsState { Applied = true, ProviderId = best.ProviderId, ProxyIp = ProxyIp });
            await SystemDns.FlushAsync().ConfigureAwait(false);

            Applied = true;
            _settings.DnsApplied = true;
            _settings.DnsProviderId = best.ProviderId;
            _settings.DnsProviderName = best.Name;
            _settings.DnsLatencyMs = best.AvgMs;
            _settings.DnsAutoStart = true;
            SettingsStore.Save(_settings);
            DnsResolver.PreferredProviderId = best.ProviderId;

            outcome.Ok = true;
            outcome.ProviderId = best.ProviderId;
            outcome.ProviderName = best.Name;
            outcome.LatencyMs = best.AvgMs;
            outcome.ProxyIp = ProxyIp;
            outcome.Message = $"DNS включён: {best.Name} · {best.AvgMs:0} мс · прокси {ProxyIp}:53";
            Log.Info(outcome.Message);
            Changed?.Invoke();
            return outcome;
        }
        catch (OperationCanceledException)
        {
            outcome.Cancelled = true;
            outcome.Message = "Автоподбор DNS отменён";
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Ok = false;
            outcome.Message = "Ошибка DNS: " + ex.Message;
            Log.Warn(outcome.Message);
            return outcome;
        }
        finally { _gate.Release(); }
    }

    // ================= DISABLE =================

    private async Task<bool> DisableCoreAsync()
    {
        bool restored = true;
        try
        {
            if (File.Exists(AppPaths.DnsBackupFile))
            {
                var backup = SettingsStore.LoadJson<List<AdapterDnsEntry>>(AppPaths.DnsBackupFile);
                if (backup != null && backup.Count > 0)
                {
                    var (ok, msg) = await SystemDns.RestoreAsync(backup).ConfigureAwait(false);
                    if (!ok) { restored = false; Log.Warn("Восстановление DNS: " + msg); }
                    await SystemDns.FlushAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            restored = false;
            Log.Warn("Восстановление DNS: " + ex.Message);
        }
        try { Proxy?.Dispose(); } catch { }
        Proxy = null;
        ProxyIp = "";
        Applied = false;
        DohClient.AllowSystemDns = true;
        _settings.DnsApplied = false;
        SettingsStore.Save(_settings);
        try { if (File.Exists(AppPaths.DnsBackupFile)) File.Delete(AppPaths.DnsBackupFile); } catch { }
        try { if (File.Exists(AppPaths.DnsStateFile)) File.Delete(AppPaths.DnsStateFile); } catch { }
        Changed?.Invoke();
        return restored;
    }

    public async Task<bool> DisableAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Log.Info("Отключаю DNS, возвращаю прежние настройки…");
            return await DisableCoreAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    // ================= STARTUP =================

    public async Task StartupAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool leftover = _settings.DnsApplied || File.Exists(AppPaths.DnsStateFile);
            if (leftover)
            {
                if (_settings.DnsAutoStart && !string.IsNullOrEmpty(_settings.DnsProviderId))
                {
                    var cache = SettingsStore.LoadJson<CacheFile>(AppPaths.DnsCacheFile);
                    DohClient.ImportCache(cache?.Cache);
                    DohClient.AllowSystemDns = false;
                    var prov = DnsProviders.Find(_settings.DnsProviderId);
                    var backup = SettingsStore.LoadJson<List<AdapterDnsEntry>>(AppPaths.DnsBackupFile);
                    if (prov != null && backup != null && backup.Count > 0)
                    {
                        var upstreams = new List<DnsProvider> { prov };
                        upstreams.AddRange(DnsProviders.All.Where(p => p.Id != prov.Id));
                        var proxy = new LocalDohProxy(upstreams);
                        if (proxy.Start())
                        {
                            Proxy = proxy;
                            ProxyIp = proxy.ListenIp;
                            var indices = backup.Select(e => e.Index).Distinct().ToArray();
                            var (ok, _) = await SystemDns.ApplyAsync(indices, ProxyIp).ConfigureAwait(false);
                            await SystemDns.FlushAsync().ConfigureAwait(false);
                            if (ok)
                            {
                                Applied = true;
                                _settings.DnsApplied = true;
                                SettingsStore.Save(_settings);
                                SettingsStore.SaveJson(AppPaths.DnsStateFile, new DnsState { Applied = true, ProviderId = prov.Id, ProxyIp = ProxyIp });
                                DnsResolver.PreferredProviderId = prov.Id;
                                Log.Info($"DNS-прокси восстановлен после сбоя: {prov.Name} · {ProxyIp}");
                                Changed?.Invoke();
                                return;
                            }
                            proxy.Dispose();
                            Proxy = null;
                            ProxyIp = "";
                        }
                    }
                    Log.Warn("Не удалось восстановить DNS-прокси после сбоя — возвращаю системный DNS");
                    await DisableCoreAsync().ConfigureAwait(false);
                    return;
                }
            }

            if (_settings.DnsAutoStart && !string.IsNullOrEmpty(_settings.DnsProviderId))
                _pendingAuto = true;
            else if (leftover)
            {
                await DisableCoreAsync().ConfigureAwait(false);
                return;
            }
        }
        finally { _gate.Release(); }

        if (_pendingAuto)
        {
            _pendingAuto = false;
            try { await AutoPickAndApplyAsync(null, ct).ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn("Автозапуск DNS: " + ex.Message); }
        }
    }

    public void Dispose()
    {
        try { Proxy?.Dispose(); } catch { }
        Proxy = null;
    }
}

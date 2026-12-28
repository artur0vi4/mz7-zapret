using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

public enum SvcState { NotInstalled, Stopped, StartPending, StopPending, Running, Paused, Unknown }

public sealed class ServiceStatus
{
    public bool Installed { get; set; }
    public SvcState State { get; set; }
    public bool WinwsRunning { get; set; }
    public string[] WinwsFiles { get; set; } = Array.Empty<string>();
    public bool ServiceRunning => State == SvcState.Running;
    public bool IsActive => ServiceRunning || WinwsRunning;
}

public static class ServiceManager
{
    public const string ServiceName = "zapret";

    public static List<string> BuildWinwsArgs(string root, string strategyFile)
    {
        var parsed = StrategyParser.Parse(root, strategyFile);
        if (!parsed.Ok) throw new InvalidOperationException(parsed.Error ?? "Не удалось разобрать стратегию " + strategyFile);
        var args = new List<string> { "--chdir" };
        args.AddRange(parsed.Args);
        return args;
    }

    public static Task<ServiceStatus> QueryAsync()
    {
        var st = new ServiceStatus();
        bool queried = false;
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm != IntPtr.Zero)
        {
            try
            {
                IntPtr svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 1060) { st.Installed = false; queried = true; }
                }
                else
                {
                    try
                    {
                        st.Installed = true;
                        if (QueryServiceStatus(svc, out var ss))
                        {
                            st.State = ss.dwCurrentState switch
                            {
                                1 => SvcState.Stopped,
                                2 => SvcState.StartPending,
                                3 => SvcState.StopPending,
                                4 => SvcState.Running,
                                5 or 6 or 7 => SvcState.Paused,
                                _ => SvcState.Unknown
                            };
                        }
                        queried = true;
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }

        if (!queried)
        {
            // Резерв: разбор вывода sc.exe (метки локализованы, состояние — английское слово)
            var (code, output) = ScAsync("query " + ServiceName).GetAwaiter().GetResult();
            if (code == 1060 || output.Contains("1060")) { st.Installed = false; st.State = SvcState.NotInstalled; }
            else
            {
                st.Installed = code == 0;
                var m = Regex.Match(output, @"\b(RUNNING|STOPPED|START_PENDING|STOP_PENDING|PAUSED|PAUSE_PENDING|CONTINUE_PENDING)\b");
                string s = m.Success ? m.Groups[1].Value : "";
                st.State = s switch
                {
                    "RUNNING" => SvcState.Running,
                    "STOPPED" => SvcState.Stopped,
                    "START_PENDING" => SvcState.StartPending,
                    "STOP_PENDING" => SvcState.StopPending,
                    "PAUSED" or "PAUSE_PENDING" or "CONTINUE_PENDING" => SvcState.Paused,
                    _ => SvcState.Unknown
                };
            }
        }
        if (!st.Installed) st.State = SvcState.NotInstalled;

        var procs = Process.GetProcessesByName("winws2");
        st.WinwsRunning = procs.Length > 0;
        var files = new List<string>();
        foreach (var p in procs)
        {
            try { var f = p.MainModule?.FileName; if (!string.IsNullOrEmpty(f)) files.Add(f); } catch { }
            try { p.Dispose(); } catch { }
        }
        st.WinwsFiles = files.ToArray();
        return Task.FromResult(st);
    }

    // ---- Win32 SCM (локаль-независимый статус службы) ----
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public static async Task<(int code, string output)> ScAsync(string args, int timeoutMs = 15000)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "sc.exe не запустился");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "sc.exe: таймаут"); }
            string output = (await outTask.ConfigureAwait(false)) + "\n" + (await errTask.ConfigureAwait(false));
            return (p.ExitCode, output.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static async Task<(int code, string output)> RunExeAsync(string exe, string args, int timeoutMs = 10000)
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
            if (p == null) return (-1, exe + " не запустился");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, exe + ": таймаут"); }
            return (p.ExitCode, ((await outTask.ConfigureAwait(false)) + "\n" + (await errTask.ConfigureAwait(false))).Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static void KillWinws()
    {
        foreach (var p in Process.GetProcessesByName("winws2"))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            try { p.WaitForExit(1000); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    /// <summary>Останавливает службу, затем добивает оставшиеся winws2.</summary>
    public static async Task StopAsync(bool removeService = false)
    {
        var st = await QueryAsync().ConfigureAwait(false);
        if (st.Installed && (st.State is SvcState.Running or SvcState.StartPending or SvcState.Paused))
        {
            await ScAsync("stop " + ServiceName).ConfigureAwait(false);
            for (int i = 0; i < 14; i++)
            {
                await Task.Delay(350).ConfigureAwait(false);
                var q = await QueryAsync().ConfigureAwait(false);
                if (!q.ServiceRunning && q.State != SvcState.StopPending && q.State != SvcState.StartPending) break;
            }
        }
        KillWinws();
        await Task.Delay(120).ConfigureAwait(false);
    }

    public static async Task<bool> DisableAsync(AppSettings? settings = null)
    {
        var st = await QueryAsync().ConfigureAwait(false);
        if (st.Installed)
        {
            await StopAsync().ConfigureAwait(false);
            await ScAsync($"config {ServiceName} start= demand").ConfigureAwait(false);
        }
        else
        {
            KillWinws();
        }
        return true;
    }

    private static string EscapeBinPathForSc(string binPath) => "\"" + binPath.Replace("\"", "\\\"") + "\"";

    public static async Task<(bool ok, string message)> InstallAndStartAsync(string root, string strategyFile)
    {
        var install = new ZapretInstall(root);
        if (!File.Exists(install.Winws2Path)) return (false, "winws2.exe не найден: " + install.Winws2Path);

        List<string> args;
        try { args = BuildWinwsArgs(root, strategyFile); }
        catch (Exception ex) { return (false, ex.Message); }

        await StopAsync(removeService: false).ConfigureAwait(false);

        string exe = install.Winws2Path;
        string binPath = StrategyParser.QuoteArg(exe) + " " + StrategyParser.BuildCommandLine(args);
        var create = await ScAsync($"create {ServiceName} binPath= {EscapeBinPathForSc(binPath)} DisplayName= \"zapret\" start= auto").ConfigureAwait(false);
        if (create.code != 0 && !create.output.Contains("1073"))
        {
            Log.Warn($"sc create: code={create.code} out={create.output}");
            return (false, "Не удалось создать службу (код " + create.code + ")");
        }
        if (create.output.Contains("1073")) // уже существует — пересоздаём
        {
            await ScAsync("delete " + ServiceName).ConfigureAwait(false);
            await Task.Delay(400).ConfigureAwait(false);
            create = await ScAsync($"create {ServiceName} binPath= {EscapeBinPathForSc(binPath)} DisplayName= \"zapret\" start= auto").ConfigureAwait(false);
            if (create.code != 0)
            {
                Log.Warn($"sc create (recreate): code={create.code} out={create.output}");
                return (false, "Не удалось пересоздать службу (код " + create.code + ")");
            }
        }

        await ScAsync($"description {ServiceName} \"Zapret DPI bypass software (MZ-7 Zapret)\"").ConfigureAwait(false);
        await ScAsync($"failure {ServiceName} reset= 86400 actions= restart/3000/restart/3000/restart/3000").ConfigureAwait(false);
        await ScAsync($"config {ServiceName} start= auto").ConfigureAwait(false);

        string baseName = Path.GetFileNameWithoutExtension(strategyFile);
        await RunExeAsync("reg.exe", $"add \"HKLM\\System\\CurrentControlSet\\Services\\zapret\" /v zapret-discord-youtube /t REG_SZ /d \"{baseName}\" /f").ConfigureAwait(false);

        var start = await ScAsync("start " + ServiceName, 20000).ConfigureAwait(false);
        for (int i = 0; i < 24; i++)
        {
            await Task.Delay(250).ConfigureAwait(false);
            var q = await QueryAsync().ConfigureAwait(false);
            if (q.ServiceRunning) return (true, "Служба запущена: " + strategyFile);
            if (start.code != 1056 && start.code != 0 && q.State == SvcState.Stopped) break;
        }
        var fin = await QueryAsync().ConfigureAwait(false);
        if (fin.ServiceRunning) return (true, "Служба запущена: " + strategyFile);
        Log.Warn($"sc start: code={start.code} state={fin.State} winws={fin.WinwsRunning}");
        string detail = start.code != 0 && start.code != 1056 ? $"код sc start {start.code}" : $"состояние {fin.State}";
        return (false, "Служба не запустилась (" + detail + ")");
    }

    private static string FirstLine(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "неизвестная ошибка";
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).LastOrDefault() ?? s.Trim();
        return line.Length > 160 ? line[..160] : line;
    }

    /// <summary>Запуск winws2 напрямую (для тестов автоподбора).</summary>
    public static Process StartDirect(string root, string strategyFile)
    {
        var install = new ZapretInstall(root);
        var args = BuildWinwsArgs(root, strategyFile);
        var psi = new ProcessStartInfo(install.Winws2Path)
        {
            WorkingDirectory = install.BinDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = new Process { StartInfo = psi };
        p.Start();
        return p;
    }
}

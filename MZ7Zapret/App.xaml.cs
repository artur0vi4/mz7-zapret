using System.Windows;
using System.Windows.Threading;
using MZ7Zapret.Core;

namespace MZ7Zapret;

public partial class App : Application
{
    public static bool StartedInTray { get; private set; }

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _showCts;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Warn("Необработанная ошибка: " + args.Exception.Message);
            args.Handled = true;
        };

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            string outFile = Path.Combine(Path.GetTempPath(), "mz7zapret-selftest.txt");
            int idx = Array.FindIndex(e.Args, a => a.Equals("--selftest-out", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < e.Args.Length) outFile = e.Args[idx + 1];
            string rootHint = "";
            int ridx = Array.FindIndex(e.Args, a => a.Equals("--root", StringComparison.OrdinalIgnoreCase));
            if (ridx >= 0 && ridx + 1 < e.Args.Length) rootHint = e.Args[ridx + 1];
            try
            {
                string[] lines = await SelfTest.RunAsync(rootHint.Length > 0 ? rootHint : null, includeNetwork: true);
                File.WriteAllLines(outFile, lines);
            }
            catch (Exception ex)
            {
                File.WriteAllLines(outFile, new[] { "SELFTEST CRASH: " + ex });
            }
            Shutdown(0);
            return;
        }

        bool created;
        _mutex = new Mutex(true, @"Local\MZ7Zapret.SingleInstance", out created);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MZ7Zapret.Show");
        if (!created)
        {
            // Уже запущено — показать окно существующего экземпляра
            try { _showEvent.Set(); } catch { }
            Shutdown(0);
            return;
        }

        _showCts = new CancellationTokenSource();
        var cts = _showCts;
        _ = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (_showEvent.WaitOne(400))
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (MainWindow is MainWindow mw)
                            {
                                if (!mw.IsVisible) mw.Show();
                                if (mw.WindowState == WindowState.Minimized) mw.WindowState = WindowState.Normal;
                                mw.Activate();
                            }
                        }));
                    }
                }
                catch { break; }
            }
        });

        bool startTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        StartedInTray = startTray;
        var window = new MainWindow();
        MainWindow = window;
        if (!startTray)
        {
            window.Show();
        }
        window.BeginStartup();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showCts?.Cancel(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}

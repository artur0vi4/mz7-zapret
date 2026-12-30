using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MZ7Zapret.Core;
using MZ7Zapret.UI;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace MZ7Zapret;

public partial class MainWindow : Window
{
    private static readonly Brush BrCyan = Freeze("#00F0FF");
    private static readonly Brush BrMagenta = Freeze("#FF2BD6");
    private static readonly Brush BrAmber = Freeze("#FFC857");
    private static readonly Brush BrDanger = Freeze("#FF5C7A");
    private static readonly Brush BrViolet = Freeze("#7B5CFF");
    private static readonly Brush BrText = Freeze("#E6F7FF");
    private static readonly Brush BrDim = Freeze("#8CA0E8");
    private static readonly Brush BrMuted = Freeze("#5B6AA8");
    private static readonly Brush BrInactive = Freeze("#6C7DB5");

    private static Brush Freeze(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    private readonly AppSettings _settings;
    private readonly ListManager _lists;
    private readonly DnsManager _dns;
    private ZapretInstall? _install;
    private List<StrategyInfo> _strategies = new();
    private ApiServer? _api;
    private readonly TextCapture _capture = new();
    private CapturePopup? _capturePopup;
    private WinForms.NotifyIcon? _tray;
    private WinForms.ToolStripMenuItem? _trayPowerItem;
    private DispatcherTimer? _timer;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private DateTime? _activeSince;
    private DateTime _lastStatusRefresh = DateTime.MinValue;

    private bool _uiReady;
    private bool _exiting;
    private bool _powerBusy;
    private bool _updateBusy;
    private bool _pickRunning;
    private bool _suppressEvents;
    private bool _hotkeysRegistered;
    private bool _trayHintShown;
    private bool _lastActive;
    private ListKind _currentList = ListKind.Black;
    private CancellationTokenSource? _pickCts;
    private UpdateInfo? _remoteUpdate;
    private ShellUpdateInfo? _shellUpdate;
    private bool _dnsBusy;
    private bool _shellCheckBusy;
    private bool _shellApplyBusy;
    private bool _bannerShell;
    private bool _cleanupDone;
    private PickOutcome? _lastOutcome;
    private List<PickResult> _livePickResults = new();
    private string _pickSummaryPlain = "";

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        _lists = new ListManager(_settings);
        _lists.Changed += () => Dispatcher.BeginInvoke(new Action(OnListsChanged));
        _dns = new DnsManager(_settings);
        _dns.Changed += () => Dispatcher.BeginInvoke(new Action(OnDnsChanged));
        Log.LineAdded += _ => Dispatcher.BeginInvoke(new Action(UpdateLogBox));
        _uiReady = true;
        SegBlack.IsChecked = true;
        ApplyPage("home");
        UpdateLogBox();
        Closing += MainWindow_Closing;
    }

    // ================= STARTUP =================

    public async void BeginStartup()
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            if (!IsVisible) helper.EnsureHandle();
            _hwnd = helper.Handle;
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);

            FillSettingsUi();
            UpdateShellUpdateUi();
            UpdateDnsUi();
            SetupTray();
            SetupApi();
            ApplyAutoStart();
            ApplyHotkeys();
            ApplyCaptureHooks();
            UpdateApiStatusText();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += async (_, _) =>
            {
                UpdateUptime();
                if ((DateTime.Now - _lastStatusRefresh).TotalSeconds >= 5) await RefreshStatusAsync();
            };
            _timer.Start();

            await InitInstallAsync();
            ApplyDebugPageArg();
            SetStatus("Готово");

            _ = StartupTasksAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Ошибка запуска: " + ex.Message);
            SetStatus("Ошибка запуска: " + ex.Message);
        }
    }

    private void ApplyDebugPageArg()
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "--page");
        if (i < 0 || i + 1 >= args.Length) return;
        switch (args[i + 1].ToLowerInvariant())
        {
            case "lists": NavLists.IsChecked = true; break;
            case "pick": NavPick.IsChecked = true; break;
            case "dns": NavDns.IsChecked = true; break;
            case "settings": NavSettings.IsChecked = true; break;
            case "home": NavHome.IsChecked = true; break;
        }
    }

    private async Task StartupTasksAsync()
    {
        try
        {
            // Самообновление оболочки (если включено — применится и перезапустится)
            if (_settings.CheckUpdatesOnStart || _settings.AutoUpdate)
                await CheckShellUpdateAsync(manual: false, allowAutoApply: true);

            // DNS-автоподбор при запуске (если включён автозапуск)
            _ = DnsStartupAsync();

            // Автоподбор прошлого запуска
            if (_lastOutcome == null)
            {
                _lastOutcome = AutoPicker.LoadLast();
                if (_lastOutcome != null && _lastOutcome.Results.Count > 0)
                    await Dispatcher.InvokeAsync(() => RenderOutcome(_lastOutcome));
            }

            // Обновление Flowseal
            if (_settings.CheckUpdatesOnStart || _settings.AutoUpdate)
                await CheckForUpdatesAsync(manual: false, allowAutoApply: true);

            // Обновление IP, если старше суток
            if (_install != null && _lists.Attached && (_settings.LastResolveUtc == null || (DateTime.UtcNow - _settings.LastResolveUtc.Value).TotalHours > 24))
            {
                if (_lists.Black.Count + _lists.White.Count > 0)
                {
                    SetStatus("Фоновое обновление IP для доменов…");
                    _ = RefreshIpsSilentAsync();
                }
            }
        }
        catch (Exception ex) { Log.Warn("Фоновая задача: " + ex.Message); }
    }

    private async Task RefreshIpsSilentAsync()
    {
        try
        {
            var rr = await _lists.RefreshAllIpsAsync();
            await Dispatcher.InvokeAsync(() => SetStatus($"IP обновлены автоматически: {rr.Resolved}/{rr.Domains} доменов · {rr.TotalIps} адресов"));
        }
        catch { }
    }

    private async Task InitInstallAsync(bool adoptMode = false)
    {
        string? root = null;
        if (ZapretInstall.IsValid(_settings.ZapretPath)) root = Path.GetFullPath(_settings.ZapretPath!);
        if (root == null) root = ZapretInstall.Detect(_settings.ZapretPath);

        if (root == null)
        {
            _install = null;
            _strategies.Clear();
            if (_lists.Attached) _lists.Detach();
            ShowNoInstallState();
            UpdateSettingsUi();
            UpdateIpModeUi();
            return;
        }

        bool isNewRoot = !string.Equals(_settings.ZapretPath, root, StringComparison.OrdinalIgnoreCase);
        _install = new ZapretInstall(root);
        _settings.ZapretPath = root;
        _strategies = _install.GetStrategies();
        if (!_strategies.Any(s => string.Equals(s.FileName, _settings.Strategy, StringComparison.OrdinalIgnoreCase)))
        {
            var reg = _install.GetRegisteredStrategyName();
            var found = _strategies.FirstOrDefault(s => s.BatName.Equals(reg, StringComparison.OrdinalIgnoreCase));
            _settings.Strategy = found?.FileName ?? _strategies.FirstOrDefault()?.FileName ?? "general.bat";
        }
        SettingsStore.Save(_settings);

        await _lists.AttachAsync(root, _settings, adoptMode || isNewRoot);
        ShowHomeState();
        UpdateAllUi();
        UpdateSettingsUi();
        UpdateIpModeUi();
        await RefreshStatusAsync();
    }

    private void ShowNoInstallState()
    {
        NoInstallCard.Visibility = Visibility.Visible;
        HomeContent.Visibility = Visibility.Collapsed;
        HomeVersionLine.Text = "Flowseal не найден";
        SideVersion.Text = "—";
        SideFlowStatus.Text = "установка не найдена";
        HeaderDot.Fill = BrDanger;
        SideDot.Fill = BrDanger;
    }

    private void ShowHomeState()
    {
        NoInstallCard.Visibility = Visibility.Collapsed;
        HomeContent.Visibility = Visibility.Visible;
    }

    // ================= STATUS =================

    private void UpdateUptime()
    {
        if (_activeSince != null && _lastActive)
        {
            var t = DateTime.Now - _activeSince.Value;
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            HeroUptime.Text = $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        }
        else HeroUptime.Text = "00:00:00";
    }

    private async Task RefreshStatusAsync()
    {
        if (_pickRunning || _powerBusy) return;
        _lastStatusRefresh = DateTime.Now;
        ServiceStatus st;
        try { st = await ServiceManager.QueryAsync(); }
        catch { return; }
        bool active = st.IsActive;
        _lastActive = active;
        if (active) { _activeSince ??= DateTime.Now; } else { _activeSince = null; }

        bool manualOnly = active && !st.ServiceRunning;
        HeroStatus.Text = active ? "АКТИВЕН" : "ВЫКЛЮЧЕН";
        HeroStatus.Foreground = active ? BrCyan : BrInactive;
        HeroDot.Fill = active ? BrCyan : BrMuted;
        HeaderDot.Fill = active ? BrCyan : BrMuted;
        SideDot.Fill = active ? BrCyan : (st.ServiceRunning ? BrCyan : (_install != null ? BrMuted : BrDanger));
        HeroLine.Text = active
            ? (st.ServiceRunning ? "Служба Windows запущена · обход работает" : "winws2 запущен вручную · обход работает")
            : (st.Installed && st.State == SvcState.Stopped ? "Служба остановлена · обход отключён" : "Обход отключён");
        HeroLine.Foreground = active ? BrCyanText() : BrDim;

        if (active)
        {
            BtnPower.Content = "ВЫКЛЮЧИТЬ ОБХОД";
            BtnPower.Style = (Style)FindResource("BtnSecondary");
        }
        else
        {
            BtnPower.Content = "ВКЛЮЧИТЬ ОБХОД";
            BtnPower.Style = (Style)FindResource("BtnPrimary");
        }
        BtnPower.ClearValue(Button.ForegroundProperty);
        SideVersion.Text = "v" + (_install?.LocalVersion ?? "—");
        SideFlowStatus.Text = st.ServiceRunning ? "служба активна" : (active ? "запущен вручную" : (_install != null ? "flowseal · ожидание" : "не найдена"));
        UpdateTrayMenu(active, manualOnly);
        UpdateUptime();
        if (_capturePopup != null && _capturePopup.IsVisible) UpdateCapturePopupState();
    }

    private static Brush BrCyanText() => Freeze("#C9FBFF");

    private void UpdateAllUi()
    {
        if (_install == null) return;
        string ver = _install.LocalVersion;
        HomeVersionLine.Text = $"Flowseal v{ver} · {AppInfo.Name} {AppInfo.Version}";
        SideVersion.Text = "v" + ver;
        UpdateStrategyUi();
        UpdateHomeStats();
        UpdateIpModeUi();
        UpdateSettingsUi();
        UpdateShellUpdateUi();
        UpdateDnsUi();
        UpdateUpdateBanner();
    }

    private StrategyInfo? CurrentStrategy => _strategies.FirstOrDefault(s => string.Equals(s.FileName, _settings.Strategy, StringComparison.OrdinalIgnoreCase)) ?? _strategies.FirstOrDefault();

    private void UpdateStrategyUi()
    {
        var s = CurrentStrategy;
        if (s == null)
        {
            StrategyName.Text = "—";
            StrategyDesc.Text = "Стратегии не найдены";
            HeroStrategy.Text = "—";
            return;
        }
        StrategyName.Text = $"{s.BatName}  ·  {s.Title}";
        string badge = string.IsNullOrEmpty(s.Badge) ? "" : $"[{s.Badge}]  ";
        StrategyDesc.Text = badge + s.Subtitle;
        HeroStrategy.Text = s.BatName;
    }

    private string IpSetModeLabel() => _settings.IpSetMode switch
    {
        "loaded" => "база + твои IP",
        "any" => "все IP",
        _ => "выкл · только твои IP"
    };

    private void UpdateHomeStats()
    {
        var (bd, bi) = _lists.GetStats(ListKind.Black);
        var (wd, wi) = _lists.GetStats(ListKind.White);
        HomeBlackStat.Text = $"{bd} {Plural(bd, "домен", "домена", "доменов")} · {bi} IP";
        HomeWhiteStat.Text = $"{wd} {Plural(wd, "домен", "домена", "доменов")} · {wi} IP";
        HeroIpSet.Text = _settings.IpSetMode == "loaded" ? "полный" : _settings.IpSetMode == "any" ? "все IP" : "выкл + твои";
    }

    private static string Plural(int n, string one, string few, string many)
    {
        int m10 = n % 10, m100 = n % 100;
        if (m10 == 1 && m100 != 11) return one;
        if (m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14)) return few;
        return many;
    }

    private void SetStatus(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => SetStatus(text))); return; }
        StatusText.Text = text;
    }

    // ================= POWER / STRATEGY =================

    private async void BtnPower_Click(object sender, RoutedEventArgs e) => await TogglePowerAsync();

    private async Task TogglePowerAsync()
    {
        if (_install == null) { SetStatus("Zapret не найден"); return; }
        if (_powerBusy || _pickRunning) return;
        _powerBusy = true;
        BtnPower.IsEnabled = false;
        try
        {
            var st = await ServiceManager.QueryAsync();
            if (st.IsActive)
            {
                SetStatus("Выключаю обход…");
                await ServiceManager.DisableAsync();
                _activeSince = null;
                Log.Info("Обход выключен");
                SetStatus("Обход выключен");
            }
            else
            {
                SetStatus("Включаю обход · " + _settings.Strategy + "…");
                var (ok, msg) = await ServiceManager.InstallAndStartAsync(_install.Root, _settings.Strategy);
                if (ok)
                {
                    _activeSince = DateTime.Now;
                    Log.Info("Обход включён · " + _settings.Strategy);
                    SetStatus("Обход включён · " + _settings.Strategy);
                }
                else
                {
                    Log.Warn(msg);
                    SetStatus("Не удалось включить: " + msg);
                    ShowBalloon("MZ-7 Zapret", "Не удалось включить обход: " + msg);
                }
            }
        }
        finally
        {
            _powerBusy = false;
            BtnPower.IsEnabled = true;
            await RefreshStatusAsync();
        }
    }

    private void BuildStrategyPopup()
    {
        StrategyPopupPanel.Children.Clear();
        var current = CurrentStrategy;
        foreach (var s in _strategies)
        {
            var btn = new Button { Style = (Style)FindResource("BtnListItem"), Margin = new Thickness(0, 1, 0, 1) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Background = BadgeBg(s.BadgeKind),
                Padding = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
                Child = new TextBlock { Text = string.IsNullOrEmpty(s.Badge) ? "STRAT" : s.Badge, FontFamily = (FontFamily)FindResource("F_Display"), FontWeight = FontWeights.Bold, FontSize = 8.5, Foreground = BadgeFg(s.BadgeKind) }
            };
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);

            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = s.BatName, FontFamily = (FontFamily)FindResource("F_Mono"), FontWeight = FontWeights.Bold, FontSize = 12.5, Foreground = BrText });
            sp.Children.Add(new TextBlock { Text = s.Title + " · " + s.Subtitle, FontSize = 10, Foreground = BrMuted, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(sp, 1);
            grid.Children.Add(sp);

            if (current != null && current.FileName == s.FileName)
            {
                var chk = new TextBlock { Text = "●", Foreground = BrCyan, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                Grid.SetColumn(chk, 2);
                grid.Children.Add(chk);
            }
            btn.Content = grid;
            var info = s;
            btn.Click += async (_, _) => { StrategyPopup.IsOpen = false; await SelectStrategyAsync(info); };
            StrategyPopupPanel.Children.Add(btn);
        }
        var none = _strategies.Count == 0;
        if (none) StrategyPopupPanel.Children.Add(new TextBlock { Text = "Стратегии не найдены", Foreground = BrDim, Margin = new Thickness(10) });
    }

    private static Brush BadgeBg(string kind) => kind switch
    {
        "cyan" => Freeze("#3300F0FF"),
        "violet" => Freeze("#337B5CFF"),
        "amber" => Freeze("#33FFC857"),
        "danger" => Freeze("#33FF5C7A"),
        _ => Freeze("#222B55")
    };

    private static Brush BadgeFg(string kind) => kind switch
    {
        "cyan" => Freeze("#7FF6FF"),
        "violet" => Freeze("#B9A8FF"),
        "amber" => Freeze("#FFC857"),
        "danger" => Freeze("#FF9AB6"),
        _ => Freeze("#9FB0F0")
    };

    private void BtnStrategyPick_Click(object sender, RoutedEventArgs e)
    {
        if (_install == null) { SetStatus("Zapret не найден"); return; }
        BuildStrategyPopup();
        StrategyPopup.PlacementTarget = BtnStrategyPick;
        StrategyPopup.Placement = PlacementMode.Bottom;
        StrategyPopup.IsOpen = true;
    }

    private async Task SelectStrategyAsync(StrategyInfo s)
    {
        if (_powerBusy || _pickRunning) return;
        if (string.Equals(s.FileName, _settings.Strategy, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Эта стратегия уже выбрана");
            return;
        }
        if (_install == null) return;
        _settings.Strategy = s.FileName;
        SettingsStore.Save(_settings);
        UpdateStrategyUi();
        Log.Info("Выбрана стратегия: " + s.FileName);

        var st = await ServiceManager.QueryAsync();
        if (st.IsActive)
        {
            _powerBusy = true;
            BtnPower.IsEnabled = false;
            try
            {
                SetStatus("Перезапускаю обход с " + s.FileName + "…");
                var (ok, msg) = await ServiceManager.InstallAndStartAsync(_install.Root, s.FileName);
                if (ok) { SetStatus("Стратегия применена: " + s.FileName); }
                else { SetStatus("Ошибка: " + msg); Log.Warn(msg); }
            }
            finally { _powerBusy = false; BtnPower.IsEnabled = true; await RefreshStatusAsync(); }
        }
        else
        {
            SetStatus("Стратегия выбрана: " + s.FileName + " · включи обход, чтобы применить");
        }
    }

    private void BtnGoPick_Click(object sender, RoutedEventArgs e)
    {
        NavPick.IsChecked = true;
    }

    private void BtnOpenLists_Click(object sender, RoutedEventArgs e)
    {
        NavLists.IsChecked = true;
    }

    // ================= NAVIGATION =================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (sender is RadioButton rb && rb.Tag is string tag) ApplyPage(tag);
    }

    private void ApplyPage(string tag)
    {
        if (!_uiReady) return;
        PageHome.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        PageLists.Visibility = tag == "lists" ? Visibility.Visible : Visibility.Collapsed;
        PagePick.Visibility = tag == "pick" ? Visibility.Visible : Visibility.Collapsed;
        PageDns.Visibility = tag == "dns" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PageHome.IsHitTestVisible = tag == "home";
        if (tag == "lists") UpdateListsUi();
        if (tag == "pick") { if (_lastOutcome != null && !_pickRunning) RenderOutcome(_lastOutcome); }
        if (tag == "dns") { UpdateDnsUi(); RenderDnsResults(_dns.LastProbe); }
        if (tag == "settings") UpdateLogBox();
    }

    // ================= LISTS =================

    private void ListSegment_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _currentList = SegWhite.IsChecked == true ? ListKind.White : ListKind.Black;
        UpdateListsUi();
    }

    private void ListInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ListInputPlaceholder != null)
            ListInputPlaceholder.Visibility = string.IsNullOrEmpty(ListInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ListInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = AddEntryFromUiAsync(); }
    }

    private void BtnAddEntry_Click(object sender, RoutedEventArgs e) => _ = AddEntryFromUiAsync();

    private async Task AddEntryFromUiAsync()
    {
        if (_install == null || !_lists.Attached) { SetStatus("Zapret не найден"); return; }
        string text = ListInput.Text.Trim();
        if (text.Length == 0) { SetStatus("Введи домен, ссылку или IP"); return; }
        if (BtnAddEntry.IsEnabled == false) return;
        BtnAddEntry.IsEnabled = false;
        BtnAddEntry.Content = "ИЩУ IP…";
        try
        {
            SetStatus("Добавляю " + text + "…");
            var res = await _lists.AddEntryAsync(_currentList, text);
            if (res.Ok)
            {
                ListInput.Text = "";
                SetStatus(res.Message);
                Log.Info(res.Message);
            }
            else
            {
                SetStatus(res.Message);
            }
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка: " + ex.Message);
            Log.Warn("Добавление: " + ex.Message);
        }
        finally
        {
            BtnAddEntry.IsEnabled = true;
            BtnAddEntry.Content = "ДОБАВИТЬ";
        }
    }

    private async void RemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not ListRowVm vm) return;
        AddResult res;
        if (vm.IsManual) res = await _lists.RemoveManualIpAsync(vm.Kind, vm.Name);
        else res = await _lists.RemoveDomainAsync(vm.Kind, vm.Name);
        SetStatus(res.Message);
        if (res.Ok) Log.Info(res.Message);
    }

    private async void BtnRefreshIps_Click(object sender, RoutedEventArgs e)
    {
        if (!_lists.Attached) return;
        BtnRefreshIps.IsEnabled = false;
        SetStatus("Обновляю IP для всех доменов…");
        try
        {
            var rr = await _lists.RefreshAllIpsAsync();
            string msg = $"IP обновлены: {rr.Resolved} из {rr.Domains} доменов · {rr.TotalIps} адресов" + (rr.Failed > 0 ? $" · без IP: {rr.Failed}" : "");
            SetStatus(msg);
        }
        catch (Exception ex) { SetStatus("Ошибка обновления IP: " + ex.Message); }
        finally { BtnRefreshIps.IsEnabled = true; }
    }

    private void BtnOpenListsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_install == null) { SetStatus("Zapret не найден"); return; }
        string dir = Path.Combine(_install.Root, "lists");
        try { Directory.CreateDirectory(dir); OpenInExplorer(dir); } catch (Exception ex) { SetStatus("Не удалось открыть папку: " + ex.Message); }
    }

    private void OnListsChanged()
    {
        UpdateListsUi();
        UpdateHomeStats();
        UpdateIpModeUi();
        if (_capturePopup != null && _capturePopup.IsVisible) UpdateCapturePopupState();
    }

    private void UpdateListsUi()
    {
        if (!_uiReady) return;
        bool attached = _u_listsAttached();
        if (!attached)
        {
            ListEmptyText.Text = "Списки недоступны — zapret не найден.\nУкажи папку с установкой в «Настройках» или установи zapret на главной.";
            ListEmptyText.Visibility = Visibility.Visible;
            DomainsList.ItemsSource = null;
            ManualList.ItemsSource = null;
            ManualSection.Visibility = Visibility.Collapsed;
            ListInfoCounters.Text = "";
            BtnAddEntry.IsEnabled = false;
            BtnRefreshIps.IsEnabled = false;
            return;
        }
        BtnAddEntry.IsEnabled = true;
        BtnRefreshIps.IsEnabled = true;

        bool black = _currentList == ListKind.Black;
        var domains = black ? _lists.Black : _lists.White;
        var manual = black ? _lists.ManualBlack : _lists.ManualWhite;
        Brush accent = black ? BrMagenta : BrCyan;

        var rows = new List<ListRowVm>();
        foreach (var d in domains)
        {
            rows.Add(new ListRowVm
            {
                Name = d.Domain,
                IpsLabel = d.Ips.Count > 0 ? $"{d.Ips.Count} IP" : "нет IP",
                IpsTip = d.Ips.Count > 0 ? string.Join("\n", d.Ips) : "IP не найдены (DNS). Нажми «ОБНОВИТЬ IP» позже.",
                Tip = d.Domain,
                Accent = accent,
                Kind = _currentList
            });
        }
        var manualRows = new List<ListRowVm>();
        foreach (var ip in manual)
        {
            manualRows.Add(new ListRowVm
            {
                Name = ip,
                IpsLabel = "CIDR",
                IpsTip = ip,
                Tip = ip + " · добавлен вручную",
                Accent = BrAmber,
                Kind = _currentList,
                IsManual = true
            });
        }
        DomainsList.ItemsSource = rows;
        ManualList.ItemsSource = manualRows;
        ManualSection.Visibility = manualRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ListEmptyText.Visibility = rows.Count == 0 && manualRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0 && manualRows.Count == 0)
        {
            ListEmptyText.Text = black
                ? "Чёрный список пуст.\nДобавь домен или ссылку — IP подтянутся сами.\nНапример: discord.media или https://example.com/page"
                : "Белый список пуст.\nСюда — сайты, которые обход не должен трогать (банки, госуслуги и т.п.).\nМожно домен, ссылку или IP.";
        }

        int autoIps = domains.SelectMany(d => d.Ips).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        ListInfoCounters.Text = $"Доменов: {domains.Count}\nIP из доменов: {autoIps}\nВручную IP: {manual.Count}";

        if (black)
        {
            ListModeTitle.Text = "ЧЁРНЫЙ СПИСОК · ОБХОДИТЬ";
            ListModeTitle.Foreground = BrMagenta;
            ListModeText.Text = "Домены, которые нужно обходить. Оболочка находит их IP и кладёт в ipset-all-user.txt, затем собирает ipset-all.txt = база (по режиму IPSet) + твои IP.";
            ListModeFiles.Text = "list-general-user.txt\nipset-all-user.txt → ipset-all.txt";
        }
        else
        {
            ListModeTitle.Text = "БЕЛЫЙ СПИСОК · НЕ ТРОГАТЬ";
            ListModeTitle.Foreground = BrCyan;
            ListModeText.Text = "Сайты-исключения: обход к ним не применяется. Домен идёт в list-exclude-user.txt, найденные IP — в ipset-exclude-user.txt (winws2 читает его напрямую).";
            ListModeFiles.Text = "list-exclude-user.txt\nipset-exclude-user.txt";
        }
        ListInfoCounters.Foreground = BrText;
    }

    private bool _u_listsAttached() => _lists.Attached;

    private void UpdateIpModeUi()
    {
        if (!_uiReady) return;
        string mode = _settings.IpSetMode;
        IpModeHint.Text = mode switch
        {
            "loaded" => "ПОЛНЫЙ: официальная база Flowseal (ipset-all.txt.backup) + все твои IP из чёрного списка. Максимальное покрытие по IP.",
            "any" => "ВСЕ IP: ipset-all.txt пустой → IP-профили применяются ко всем адресам. Твои IP не нужны, обход работает для всего трафика по IP-правилам.",
            _ => "ВЫКЛ: как по умолчанию у Flowseal. IP-профили срабатывают только для адресов из твоего чёрного списка (ipset-all-user.txt), официальная база не подключается."
        };
        int official = _lists.OfficialIpSetCount();
        OfficialIpCountText.Text = _lists.Attached ? $"Официальная база в ipset-all.txt.backup: {official} подсетей" : "";
        HeroIpSet.Text = mode == "loaded" ? "полный" : mode == "any" ? "все IP" : "выкл + твои";
        if (_install != null) HeroIpSet.ToolTip = IpSetModeLabel();
    }

    private async void IpMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressEvents) return;
        string mode = sender == RbIpLoaded ? "loaded" : sender == RbIpAll ? "any" : "none";
        if (mode == _settings.IpSetMode) { UpdateIpModeUi(); return; }
        if (!_lists.Attached) { UpdateIpModeUi(); return; }
        await _lists.SetIpSetModeAsync(mode);
        UpdateIpModeUi();
        UpdateHomeStats();
        SetStatus("IPSet режим: " + IpSetModeLabel());
        Log.Info("Режим IPSet: " + mode);
        SetStatus("IPSet: " + IpSetModeLabel());
    }

    // ================= AUTOPICK =================

    private async void BtnStartPick_Click(object sender, RoutedEventArgs e) => await StartAutopickAsync();

    private async Task StartAutopickAsync()
    {
        if (_install == null) { SetStatus("Zapret не найден"); return; }
        if (_pickRunning || _powerBusy) return;
        if (_strategies.Count == 0) { SetStatus("Стратегии не найдены"); return; }

        _pickCts = new CancellationTokenSource();
        _pickRunning = true;
        _livePickResults = new List<PickResult>();
        BtnStartPick.IsEnabled = false;
        BtnStartPick.Content = "ИДЁТ ПОДБОР…";
        BtnCancelPick.IsEnabled = true;
        PickProgressPanel.Visibility = Visibility.Visible;
        PickSummaryCard.Visibility = Visibility.Collapsed;
        PickEmptyText.Visibility = Visibility.Collapsed;
        PickResultsList.ItemsSource = null;
        PickBar.Value = 0;
        PickProgressText.Text = "Подготовка…";
        PickPercentText.Text = "0%";
        PickBestSoFar.Text = "Лучший результат появится здесь";
        _pickSummaryPlain = "";
        SetStatus("Автоподбор запущен · обход кратко остановлен");
        Log.Info("Автоподбор стратегий запущен");

        var progress = new Progress<PickProgress>(OnPickProgress);
        var picker = new AutoPicker(_settings);
        PickOutcome? outcome = null;
        try
        {
            outcome = await picker.RunAsync(_install, _strategies, progress, _pickCts.Token);
        }
        catch (Exception ex)
        {
            Log.Warn("Автоподбор: " + ex.Message);
            SetStatus("Ошибка автоподбора: " + ex.Message);
        }
        finally
        {
            _pickRunning = false;
            _pickCts?.Dispose();
            _pickCts = null;
            BtnStartPick.IsEnabled = true;
            BtnStartPick.Content = "ЗАПУСТИТЬ АВТОПОДБОР";
            PickProgressPanel.Visibility = Visibility.Collapsed;
        }

        if (outcome == null) return;
        if (outcome.Cancelled)
        {
            SetStatus("Автоподбор отменён" + (_lastActive ? " · прежняя стратегия возвращена" : ""));
            if (_lastOutcome != null) RenderOutcome(_lastOutcome);
            await RefreshStatusAsync();
            return;
        }

        _lastOutcome = outcome;
        RenderOutcome(outcome);
        UpdateStrategyUi();
        if (outcome.Winner != null)
        {
            string msg = $"Автоподбор: выбрана {outcome.Winner.File} · {outcome.Summary}";
            if (!string.IsNullOrEmpty(outcome.Error)) msg += " · " + outcome.Error;
            SetStatus(msg);
            ShowBalloon("Автоподбор завершён", outcome.Winner.File + " · " + outcome.Summary);
        }
        else
        {
            SetStatus("Автоподбор: " + (outcome.Error ?? "нет подходящей стратегии"));
        }
        await RefreshStatusAsync();
    }

    private void OnPickProgress(PickProgress p)
    {
        if (p.Done == null)
        {
            PickProgressText.Text = $"Проверяю {p.Index} / {p.Total} · {p.Current}";
            return;
        }
        _livePickResults.Add(p.Done);
        double pct = p.Total > 0 ? 100.0 * p.Index / p.Total : 0;
        PickBar.Value = pct;
        PickPercentText.Text = $"{pct:0}%";
        PickProgressText.Text = $"Проверяю {p.Index} / {p.Total} · {p.Current}";
        var live = _livePickResults.OrderByDescending(r => r.Score).ToList();
        var best = live.FirstOrDefault(r => r.Success > 0);
        PickBestSoFar.Text = best != null ? $"Лучший сейчас: {best.BatName} · {AutoPicker.BuildSummary(best)}" : "Пока ни одна стратегия не дала доступных целей";
        RenderRows(live, winnerFile: null);
    }

    private void RenderOutcome(PickOutcome o)
    {
        if (o == null) return;
        if (o.Winner != null)
        {
            PickSummaryCard.Visibility = Visibility.Visible;
            PickSummaryTitle.Text = o.Cancelled ? "ПОДБОР ОТМЕНЁН · ЛУЧШАЯ ИЗ ПРОВЕРЕННЫХ" : "ЛУЧШАЯ СТРАТЕГИЯ";
            PickSummaryName.Text = $"{o.Winner.File}  ·  {o.Winner.Title}";
            _pickSummaryPlain = o.Summary + (string.IsNullOrEmpty(o.Error) ? "" : " · " + o.Error);
            PickSummaryDetail.Text = $"{o.Summary}{(string.IsNullOrEmpty(o.Error) ? "" : " · " + o.Error)} · {o.WhenUtc.ToLocalTime():dd.MM HH:mm}";
        }
        else
        {
            PickSummaryCard.Visibility = Visibility.Collapsed;
            _pickSummaryPlain = "";
        }
        RenderRows(o.Results, o.Winner?.File);
        PickEmptyText.Visibility = o.Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (o.Results.Count == 0)
            PickEmptyText.Text = "Ни одна стратегия не проверена. " + (o.Error ?? "");
    }

    private void RenderRows(List<PickResult> results, string? winnerFile)
    {
        var rows = new List<PickRowVm>();
        int rank = 0;
        foreach (var r in results)
        {
            rank++;
            bool win = winnerFile != null ? string.Equals(r.File, winnerFile, StringComparison.OrdinalIgnoreCase) : (r == results.FirstOrDefault(x => x.Success > 0));
            bool failed = r.Success == 0;
            string detail = failed ? "0/" + r.Total : BuildGroupDetail(r);
            var vm = new PickRowVm
            {
                Rank = rank.ToString("00"),
                Name = r.File,
                Sub = r.Title + (string.IsNullOrEmpty(r.Error) ? "" : " · " + r.Error),
                Detail = detail,
                Latency = r.Success > 0 ? $"{r.AvgMs:0} ms" : "—",
                RowBg = win ? Freeze("#2A1B2E5E") : Freeze("#B3080B1F"),
                RowBorder = win ? Freeze("#9900F0FF") : Freeze("#1A2550"),
                RankBrush = win ? BrCyan : (failed ? BrMuted : BrDim),
                NameBrush = win ? Freeze("#FFFFFF") : (failed ? BrDim : BrText),
                DetailBrush = failed ? BrMuted : (win ? BrCyan : BrDim),
            };
            if (win && !failed)
            {
                vm.Marker = "ЛУЧШАЯ"; vm.MarkerVisibility = Visibility.Visible;
                vm.MarkerBg = BrCyan; vm.MarkerFg = Freeze("#050510");
            }
            else if (!string.IsNullOrEmpty(r.Error))
            {
                vm.Marker = "ОШИБКА"; vm.MarkerVisibility = Visibility.Visible;
                vm.MarkerBg = Freeze("#44FFC857"); vm.MarkerFg = BrAmber;
            }
            rows.Add(vm);
        }
        PickResultsList.ItemsSource = rows;
    }

    private static string BuildGroupDetail(PickResult r)
        => $"D {r.Discord}/4 · YT {r.YouTube}/4 · G {r.Google}/2 · CF {r.Cloudflare}/2 · {r.Success}/{r.Total}";

    private void BtnCancelPick_Click(object sender, RoutedEventArgs e)
    {
        _pickCts?.Cancel();
        BtnCancelPick.IsEnabled = false;
        SetStatus("Останавливаю автоподбор…");
    }

    // ================= UPDATES =================

    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(manual: true, allowAutoApply: false);

    private async Task CheckForUpdatesAsync(bool manual, bool allowAutoApply)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        if (manual) { BtnCheckUpdates.IsEnabled = false; SetStatus("Проверяю обновления на GitHub…"); }
        try
        {
            var info = await Updater.CheckAsync(_install?.Root);
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            if (info.Error != null && string.IsNullOrWhiteSpace(info.Latest))
            {
                if (manual) { SetStatus("Не удалось проверить обновления: " + info.Error); }
                SettingsUpdateText.Text = "Ошибка проверки: " + info.Error;
                Log.Warn("Проверка обновлений: " + info.Error);
                return;
            }
            if (info.HasUpdate)
            {
                _remoteUpdate = info;
                _settings.BannerDismissed = false;
                _settings.RemoteTag = info.Tag; _settings.RemoteZipUrl = info.ZipUrl; _settings.RemotePageUrl = info.PageUrl; _settings.RemoteNotes = info.Notes;
                SettingsStore.Save(_settings);
                Log.Info($"Доступно обновление Flowseal {info.Tag} (установлено {info.Current})");
                if (allowAutoApply && _settings.AutoUpdate && info.CanApply)
                {
                    await Dispatcher.InvokeAsync(() => UpdateBanner.Visibility = Visibility.Visible);
                    await ApplyUpdateAsync(info);
                }
                else
                {
                    UpdateUpdateBanner();
                    if (manual) SetStatus($"Доступно обновление Flowseal {info.Tag} — нажми «ОБНОВИТЬ»");
                    SettingsUpdateText.Text = $"Доступно обновление: {info.Tag} (у вас {info.Current})";
                }
            }
            else
            {
                _remoteUpdate = null;
                SettingsUpdateText.Text = info.Current.Length > 0 ? $"Установлена последняя версия Flowseal {info.Current}" : "Последняя версия";
                UpdateUpdateBanner();
                if (manual) SetStatus("Обновлений нет · установлена последняя версия " + info.Current);
                Log.Info($"Проверка обновлений: установлена последняя версия {info.Current}");
            }
            UpdateSettingsUi();
        }
        catch (Exception ex)
        {
            Log.Warn("Проверка обновлений: " + ex.Message);
            SettingsUpdateText.Text = "Ошибка проверки: " + ex.Message;
            if (manual) SetStatus("Ошибка проверки обновлений: " + ex.Message);
        }
        finally
        {
            _updateBusy = false;
            BtnCheckUpdates.IsEnabled = true;
        }
    }

    private void UpdateUpdateBanner()
    {
        bool shellShow = _shellUpdate != null && _shellUpdate.HasUpdate && !_settings.BannerDismissed;
        if (shellShow)
        {
            _bannerShell = true;
            UpdateBanner.Visibility = Visibility.Visible;
            UpdateBannerTitle.Text = $"ДОСТУПНО ОБНОВЛЕНИЕ ОБОЛОЧКИ · {_shellUpdate!.Tag}";
            if (!_shellApplyBusy)
            {
                UpdateBannerSub.Text = $"Установлено {AppInfo.Version} → {_shellUpdate.Latest} · оболочка перезапустится сама";
                UpdateProgress.Visibility = Visibility.Collapsed;
                BtnUpdateNow.Visibility = Visibility.Visible;
                BtnUpdateNow.IsEnabled = true;
                BtnUpdateNow.Content = "ОБНОВИТЬ";
            }
            return;
        }
        _bannerShell = false;
        bool show = _remoteUpdate != null && _remoteUpdate.HasUpdate && !_settings.BannerDismissed;
        if (!show && !_updateBusy)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            return;
        }
        if (_remoteUpdate == null) return;
        UpdateBanner.Visibility = Visibility.Visible;
        UpdateBannerTitle.Text = $"ДОСТУПНО ОБНОВЛЕНИЕ FLOWSEAL · {_remoteUpdate.Tag}";
        if (!_updateBusy)
        {
            UpdateBannerSub.Text = $"Установлено {_remoteUpdate.Current} → {_remoteUpdate.Tag} · списки и настройки сохранятся";
            UpdateProgress.Visibility = Visibility.Collapsed;
            BtnUpdateNow.Visibility = Visibility.Visible;
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "ОБНОВИТЬ";
        }
    }

    private async void BtnUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_bannerShell && _shellUpdate != null) await ApplyShellUpdateAsync(_shellUpdate);
        else if (_remoteUpdate != null) await ApplyUpdateAsync(_remoteUpdate);
    }

    private void BtnUpdateLater_Click(object sender, RoutedEventArgs e)
    {
        _settings.BannerDismissed = true;
        SettingsStore.Save(_settings);
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private async Task ApplyUpdateAsync(UpdateInfo info)
    {
        if (_install == null) return;
        if (_updateBusy && UpdateProgress.Visibility == Visibility.Visible) return;
        if (_pickRunning) { SetStatus("Дождись окончания автоподбора"); return; }

        _updateBusy = true;
        BtnUpdateNow.IsEnabled = false;
        BtnCheckUpdates.IsEnabled = false;
        UpdateBanner.Visibility = Visibility.Visible;
        UpdateBannerTitle.Text = $"ОБНОВЛЕНИЕ FLOWSEAL · {info.Tag}";
        UpdateBannerSub.Text = "Подготовка…";
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;
        BtnUpdateNow.Visibility = Visibility.Collapsed;
        SettingsUpdateProgressPanel.Visibility = Visibility.Visible;
        SettingsUpdateBar.Value = 0;
        SettingsUpdateProgressText.Text = "Подготовка…";
        SetStatus($"Обновляю Flowseal до {info.Tag}…");
        Log.Info($"Начинаю обновление Flowseal {info.Current} → {info.Tag}");

        bool wasActive = (await ServiceManager.QueryAsync()).IsActive;
        var progress = new Progress<UpdateProgress>(p =>
        {
            UpdateProgress.Value = p.Percent;
            UpdateBannerSub.Text = p.Message;
            SettingsUpdateBar.Value = p.Percent;
            SettingsUpdateProgressText.Text = p.Message;
            SetStatus(p.Message);
        });

        try
        {
            await Updater.ApplyUpdateAsync(_install, info, progress, CancellationToken.None);

            // переподключаем списки (файлы Flowseal обновились, пользовательские остались)
            await _lists.AttachAsync(_install.Root, _settings, adoptIpSetMode: false);

            // обновляем локальные данные об установке
            string root = _install.Root;
            _install = new ZapretInstall(root);
            _strategies = _install.GetStrategies();
            if (!_strategies.Any(s => string.Equals(s.FileName, _settings.Strategy, StringComparison.OrdinalIgnoreCase)))
                _settings.Strategy = _strategies.FirstOrDefault()?.FileName ?? "general.bat";
            SettingsStore.Save(_settings);

            if (wasActive)
            {
                var (ok, msg) = await ServiceManager.InstallAndStartAsync(_install.Root, _settings.Strategy);
                if (!ok) Log.Warn("После обновления служба не запустилась: " + msg);
            }

            _remoteUpdate = null;
            _settings.BannerDismissed = false;
            _settings.RemoteTag = null;
            SettingsStore.Save(_settings);
            UpdateBanner.Visibility = Visibility.Collapsed;
            SettingsUpdateText.Text = $"Установлена версия Flowseal {_install.LocalVersion}";
            Log.Info($"Обновление установлено: Flowseal {_install.LocalVersion}");
            SetStatus($"Обновлено до Flowseal {_install.LocalVersion}" + (wasActive ? " · обход перезапущен" : ""));
            ShowBalloon("MZ-7 Zapret", $"Flowseal обновлён до {_install.LocalVersion}. Списки сохранены.");
            UpdateAllUi();
        }
        catch (Exception ex)
        {
            Log.Warn("Обновление не удалось: " + ex.Message);
            SetStatus("Обновление не удалось: " + ex.Message);
            UpdateBannerSub.Text = "Ошибка: " + ex.Message;
            ShowBalloon("MZ-7 Zapret", "Обновление не удалось: " + ex.Message);
        }
        finally
        {
            _updateBusy = false;
            BtnCheckUpdates.IsEnabled = true;
            BtnUpdateNow.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Collapsed;
            SettingsUpdateProgressPanel.Visibility = Visibility.Collapsed;
            if (_remoteUpdate != null && _remoteUpdate.HasUpdate)
            {
                BtnUpdateNow.Visibility = Visibility.Visible;
                UpdateBannerSub.Text = $"Установлено {_remoteUpdate.Current} → {_remoteUpdate.Tag}";
            }
            else UpdateBanner.Visibility = Visibility.Collapsed;
            await RefreshStatusAsync();
        }
    }

    private async void BtnUpdateIpBase_Click(object sender, RoutedEventArgs e)
    {
        if (!_lists.Attached) { SetStatus("Zapret не найден"); return; }
        BtnUpdateIpBase.IsEnabled = false;
        SetStatus("Скачиваю официальную базу IPSet…");
        try
        {
            var (ok, msg, count) = await _lists.UpdateIpSetBaseAsync();
            SetStatus(msg);
            if (ok) Log.Info(msg);
            UpdateIpModeUi();
            UpdateHomeStats();
        }
        finally { BtnUpdateIpBase.IsEnabled = true; }
    }

    // ================= SETTINGS =================

    private void FillSettingsUi()
    {
        _suppressEvents = true;
        TgAutoUpdate.IsChecked = _settings.AutoUpdate;
        TgCheckStart.IsChecked = _settings.CheckUpdatesOnStart;
        TgStartWithWindows.IsChecked = _settings.StartWithWindows;
        TgMinimizeTray.IsChecked = _settings.MinimizeToTray;
        TgRightClick.IsChecked = _settings.RightClickCapture;
        TgHotkeys.IsChecked = _settings.HotkeysEnabled;
        RbIpNone.IsChecked = _settings.IpSetMode == "none";
        RbIpLoaded.IsChecked = _settings.IpSetMode == "loaded";
        RbIpAll.IsChecked = _settings.IpSetMode == "any";
        _suppressEvents = false;
    }

    private void UpdateSettingsUi()
    {
        if (!_uiReady) return;
        if (_install != null)
        {
            SettingsPathText.Text = _install.Root;
            SettingsVersionText.Text = $"Flowseal {_install.LocalVersion} · стратегий найдено: {_strategies.Count}";
        }
        else
        {
            SettingsPathText.Text = "не найдена — укажи папку с установкой zapret";
            SettingsVersionText.Text = "";
        }
        UpdateIpModeUi();
        UpdateApiStatusText();
    }

    private void Toggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressEvents) return;
        if (sender is not CheckBox cb) return;
        bool on = cb.IsChecked == true;
        if (ReferenceEquals(cb, TgAutoUpdate)) _settings.AutoUpdate = on;
        else if (ReferenceEquals(cb, TgCheckStart)) _settings.CheckUpdatesOnStart = on;
        else if (ReferenceEquals(cb, TgStartWithWindows)) { _settings.StartWithWindows = on; ApplyAutoStart(); }
        else if (ReferenceEquals(cb, TgMinimizeTray)) _settings.MinimizeToTray = on;
        else if (ReferenceEquals(cb, TgRightClick)) { _settings.RightClickCapture = on; ApplyCaptureHooks(); }
        else if (ReferenceEquals(cb, TgHotkeys)) { _settings.HotkeysEnabled = on; ApplyHotkeys(); }
        SettingsStore.Save(_settings);
        SetStatus("Настройки сохранены");
        if (ReferenceEquals(cb, TgAutoUpdate) && on && _remoteUpdate != null && _remoteUpdate.HasUpdate)
            SetStatus("Автообновление включено · доступно обновление " + _remoteUpdate.Tag);
    }

    private void ApplyAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)
                            ?? Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (key == null) return;
            if (_settings.StartWithWindows)
            {
                string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                // в dev-режиме через dotnet host автозапуск не прописываем
                if (!exe.EndsWith("MZ-7 Zapret.exe", StringComparison.OrdinalIgnoreCase)) return;
                key.SetValue("MZ-7 Zapret", $"\"{exe}\" --tray");
            }
            else key.DeleteValue("MZ-7 Zapret", false);
        }
        catch (Exception ex) { Log.Warn("Автозапуск: " + ex.Message); }
    }

    private void ApplyHotkeys()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_settings.HotkeysEnabled && !_hotkeysRegistered)
            _hotkeysRegistered = _capture.RegisterHotkeys(_hwnd);
        else if (!_settings.HotkeysEnabled && _hotkeysRegistered)
        {
            _capture.UnregisterHotkeys(_hwnd);
            _hotkeysRegistered = false;
        }
    }

    private void ApplyCaptureHooks()
    {
        if (_settings.RightClickCapture)
            _capture.StartMouseHook(OnGlobalRightClick);
        else
        {
            _capture.StopMouseHook();
            try { _capturePopup?.Hide(); } catch { }
        }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_install == null) { SetStatus("Zapret не найден"); return; }
        OpenInExplorer(_install.Root);
    }

    private async void BtnChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Папка zapret-discord-youtube (где bin\\winws2.exe и service.bat)",
            InitialDirectory = _install?.Root ?? AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;
        string folder = dlg.FolderName;
        if (!ZapretInstall.IsValid(folder))
        {
            NoInstallError.Text = "В выбранной папке нет bin\\winws2.exe и service.bat:\n" + folder + "\nВыбери папку распакованного zapret-discord-youtube.";
            NoInstallError.Visibility = Visibility.Visible;
            SetStatus("Папка не подходит: нет bin\\winws2.exe и service.bat");
            return;
        }
        NoInstallError.Visibility = Visibility.Collapsed;
        _settings.ZapretPath = folder;
        SettingsStore.Save(_settings);
        SetStatus("Подключаю папку " + folder + "…");
        await InitInstallAsync(adoptMode: true);
        SetStatus("Zapret подключён · Flowseal " + (_install?.LocalVersion ?? "?"));
        Log.Info("Выбрана папка zapret: " + folder);
    }

    private async void BtnInstallFresh_Click(object sender, RoutedEventArgs e)
    {
        if (BtnInstallFresh.IsEnabled == false) return;
        var dlg = new OpenFolderDialog
        {
            Title = "Куда установить zapret-discord-youtube (выбери папку)",
            InitialDirectory = Directory.Exists(_install?.Root ?? "") ? _install!.Root : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;
        string dest = dlg.FolderName;
        if (ZapretInstall.IsValid(dest))
        {
            _settings.ZapretPath = dest; SettingsStore.Save(_settings);
            await InitInstallAsync(adoptMode: true);
            return;
        }
        BtnInstallFresh.IsEnabled = false;
        NoInstallError.Visibility = Visibility.Collapsed;
        InstallProgressPanel.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        InstallProgressText.Text = "Получаю информацию о последнем релизе…";
        try
        {
            var info = await Updater.CheckAsync(null);
            if (string.IsNullOrWhiteSpace(info.Latest) || string.IsNullOrWhiteSpace(info.ZipUrl))
                throw new Exception(info.Error ?? "не удалось получить ссылку на релиз");
            var progress = new Progress<UpdateProgress>(p =>
            {
                InstallProgressBar.Value = p.Percent;
                InstallProgressText.Text = p.Message;
                SetStatus(p.Message);
            });
            await Updater.InstallFreshAsync(dest, info, progress, CancellationToken.None);
            Log.Info($"Установлен Flowseal {info.Latest} в {dest}");
            _settings.ZapretPath = dest;
            _settings.Strategy = "general.bat";
            _settings.BannerDismissed = false;
            SettingsStore.Save(_settings);
            InstallProgressPanel.Visibility = Visibility.Collapsed;
            await InitInstallAsync(adoptMode: true);
            SetStatus($"Установлен Flowseal {info.Latest} · выбери стратегию или запусти автоподбор");
            ShowBalloon("MZ-7 Zapret", $"Flowseal {info.Latest} установлен в {dest}");
        }
        catch (Exception ex)
        {
            NoInstallError.Text = "Не удалось установить: " + ex.Message;
            NoInstallError.Visibility = Visibility.Visible;
            InstallProgressPanel.Visibility = Visibility.Collapsed;
            SetStatus("Ошибка установки: " + ex.Message);
            Log.Warn("Установка: " + ex.Message);
        }
        finally { BtnInstallFresh.IsEnabled = true; }
    }

    // ================= EXTENSION =================

    private void SetupApi()
    {
        if (_api != null) return;
        ExtensionInstaller.EnsureExtracted();
        _api = new ApiServer(HandleApiAsync);
        _api.Start();
    }

    private async Task<ApiResponse> HandleApiAsync(ApiRequest req)
    {
        string path = req.Path.TrimEnd('/').ToLowerInvariant();
        if (path == "/api/status")
            return ApiResponse.Ok(new { ok = true, name = AppInfo.Name, version = AppInfo.Version, attached = _lists.Attached, active = _lastActive, strategy = _settings.Strategy });

        if (path == "/api/add")
        {
            string list = "", text = "";
            if (req.Method == "GET")
            {
                req.Query.TryGetValue("list", out list!);
                if (req.Query.TryGetValue("domain", out var d)) text = d;
                else if (req.Query.TryGetValue("text", out var t)) text = t;
            }
            else if (req.Method == "POST")
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("list", out var lp)) list = lp.GetString() ?? "";
                    if (root.TryGetProperty("text", out var tp)) text = tp.GetString() ?? "";
                    else if (root.TryGetProperty("domain", out var dp)) text = dp.GetString() ?? "";
                }
                catch { return ApiResponse.Error(400, "Некорректный JSON"); }
            }
            else return ApiResponse.Error(405, "Метод не поддерживается");

            list = list.Trim().ToLowerInvariant();
            ListKind kind;
            if (list is "black" or "blacklist" or "чёрный" or "черный" or "b") kind = ListKind.Black;
            else if (list is "white" or "whitelist" or "белый" or "w") kind = ListKind.White;
            else return ApiResponse.Error(400, "Параметр list должен быть black или white");
            if (string.IsNullOrWhiteSpace(text)) return ApiResponse.Error(400, "Пустой домен");
            if (!_lists.Attached) return ApiResponse.Error(503, "Zapret не подключён в оболочке");

            var results = await _lists.AddFromTextAsync(kind, text);
            var okOnes = results.Where(r => r.Ok).ToList();
            await Dispatcher.InvokeAsync(() =>
            {
                var first = results.FirstOrDefault();
                if (first != null) SetStatus(first.Message + (results.Count > 1 ? $" (+ещё {results.Count - 1})" : ""));
            });
            if (okOnes.Count == 0)
            {
                string msg = results.FirstOrDefault()?.Message ?? "Не удалось распознать домен";
                return new ApiResponse { Status = 400, Json = System.Text.Json.JsonSerializer.Serialize(new { ok = false, message = msg }) };
            }
            var main = okOnes[0];
            string message = main.Message + (okOnes.Count > 1 ? $" (+ещё {okOnes.Count - 1})" : "");
            return ApiResponse.Ok(new { ok = true, list = list, domain = main.Value, ips = main.IpCount, message, count = okOnes.Count });
        }
        return ApiResponse.Error(404, "Not found");
    }

    private void UpdateApiStatusText()
    {
        if (ExtensionStatusText == null) return;
        ExtensionStatusText.Text = _api != null && _api.Running
            ? $"API 127.0.0.1:{ApiServer.Port} · работает"
            : "API не запущен (порт " + ApiServer.Port + " занят?)";
        ExtensionStatusText.Foreground = _api != null && _api.Running ? BrCyan : BrDanger;
    }

    private void BtnExtension_Click(object sender, RoutedEventArgs e)
    {
        try { ExtensionInstaller.EnsureExtracted(); } catch { }
        var win = new ExtensionWindow { Owner = this };
        win.ShowDialog();
    }

    // ================= CAPTURE (hotkeys / right click) =================

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == TextCapture.HotkeyBlackId) { handled = true; _ = HandleHotkeyAsync(ListKind.Black); }
            else if (id == TextCapture.HotkeyWhiteId) { handled = true; _ = HandleHotkeyAsync(ListKind.White); }
        }
        return IntPtr.Zero;
    }

    private async Task HandleHotkeyAsync(ListKind kind)
    {
        try
        {
            if (!_lists.Attached) { ShowBalloon("MZ-7 Zapret", "Zapret не подключён — открой настройки"); return; }
            string fg = Native.GetForegroundProcessName();
            if (fg is "mz-7 zapret" or "mz7zapret") return;

            SetStatus("Читаю выделенный текст…");
            await TextCapture.WaitModifiersReleasedAsync();
            string text = await TextCapture.CopySelectionAsync(500);
            if (string.IsNullOrWhiteSpace(text))
            {
                SetStatus("Не удалось скопировать выделение — выдели домен или ссылку и повтори");
                ShowBalloon("MZ-7 Zapret", "Не вижу выделенного текста. Выдели домен или ссылку и нажми горячую клавишу ещё раз.");
                return;
            }
            var results = await _lists.AddFromTextAsync(kind, text);
            var okOnes = results.Where(r => r.Ok).ToList();
            if (okOnes.Count == 0)
            {
                string msg = results.FirstOrDefault()?.Message ?? "Не нашёл домен или IP в выделенном тексте";
                SetStatus(msg);
                ShowBalloon("MZ-7 Zapret", msg);
                return;
            }
            var main = okOnes[0];
            string message = main.Message + (okOnes.Count > 1 ? $" (+ещё {okOnes.Count - 1})" : "");
            SetStatus(message);
            Log.Info(message);
            ShowBalloon(kind == ListKind.Black ? "В чёрный список" : "В белый список", message);
        }
        catch (Exception ex)
        {
            Log.Warn("Горячая клавиша: " + ex.Message);
            SetStatus("Ошибка: " + ex.Message);
        }
    }

    private void OnGlobalRightClick(Native.POINT pt)
    {
        if (!_settings.RightClickCapture) return;
        _ = Task.Run(async () =>
        {
            try
            {
                string fg = Native.GetForegroundProcessName();
                if (!Native.IsBrowserProcess(fg)) return;
                if (!_lists.Attached) return;
                uint seq0 = Native.GetClipboardSequenceNumber();
                Native.SendCtrlC();
                string text = "";
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 340)
                {
                    await Task.Delay(25).ConfigureAwait(false);
                    if (Native.GetClipboardSequenceNumber() != seq0)
                    {
                        await Task.Delay(25).ConfigureAwait(false);
                        text = Native.GetClipboardText();
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(text)) return;
                var cands = DomainUtil.ExtractCandidates(text, 2);
                if (cands.Count == 0) return;
                var (isIp, value) = cands[0];
                await Dispatcher.InvokeAsync(() => ShowCapturePopup(value, isIp, pt));
            }
            catch (Exception ex) { Log.Warn("RightClick capture: " + ex.Message); }
        });
    }

    private void ShowCapturePopup(string value, bool isIp, Native.POINT pt)
    {
        if (!_settings.RightClickCapture) return;
        if (_capturePopup == null)
        {
            _capturePopup = new CapturePopup();
            _capturePopup.Chosen += async (kind, val) =>
            {
                try
                {
                    var res = await _lists.AddEntryAsync(kind, val);
                    SetStatus(res.Message);
                    if (res.Ok)
                    {
                        Log.Info(res.Message);
                        ShowBalloon(kind == ListKind.Black ? "В чёрный список" : "В белый список", res.Message);
                    }
                    else ShowBalloon("MZ-7 Zapret", res.Message);
                }
                catch (Exception ex) { SetStatus("Ошибка: " + ex.Message); }
            };
        }
        double scale = 1.0;
        try { scale = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
        double left = pt.X / scale + 16;
        double top = pt.Y / scale + 16;
        var wa = SystemParameters.WorkArea;
        left = Math.Min(left, wa.Right - 330);
        top = Math.Min(top, wa.Bottom - 150);
        left = Math.Max(left, wa.Left + 8);
        top = Math.Max(top, wa.Top + 8);
        _capturePopup.ShowFor(value, isIp, left, top, _lastActive);
    }

    private void UpdateCapturePopupState()
    {
        // если обход выключен — подсказка в попапе обновится при следующем показе
    }

    // ================= TRAY =================

    private void SetupTray()
    {
        try
        {
            _tray = new WinForms.NotifyIcon { Text = "MZ-7 Zapret" };
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/app.ico");
                var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
                if (stream != null) _tray.Icon = new Drawing.Icon(stream);
            }
            catch { _tray.Icon = Drawing.SystemIcons.Shield; }

            var menu = new WinForms.ContextMenuStrip { ShowImageMargin = false, BackColor = Drawing.Color.FromArgb(8, 11, 30), ForeColor = Drawing.Color.FromArgb(230, 247, 255), Font = new Drawing.Font("Segoe UI", 9.5f) };
            menu.Renderer = new DarkMenuRenderer();
            var miOpen = new WinForms.ToolStripMenuItem("Открыть MZ-7 Zapret") { Font = new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Bold) };
            miOpen.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
            _trayPowerItem = new WinForms.ToolStripMenuItem("Включить обход");
            _trayPowerItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() => _ = TogglePowerAsync()));
            var miPick = new WinForms.ToolStripMenuItem("Автоподбор стратегии");
            miPick.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() => { ShowFromTray(); NavPick.IsChecked = true; }));
            var miLists = new WinForms.ToolStripMenuItem("Списки");
            miLists.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() => { ShowFromTray(); NavLists.IsChecked = true; }));
            var miSettings = new WinForms.ToolStripMenuItem("Настройки");
            miSettings.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() => { ShowFromTray(); NavSettings.IsChecked = true; }));
            var sep = new WinForms.ToolStripSeparator();
            var miExit = new WinForms.ToolStripMenuItem("Выход");
            miExit.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitApplication));
            menu.Items.AddRange(new WinForms.ToolStripItem[] { miOpen, _trayPowerItem, new WinForms.ToolStripSeparator(), miPick, miLists, miSettings, sep, miExit });
            foreach (WinForms.ToolStripItem item in menu.Items) item.ForeColor = Drawing.Color.FromArgb(230, 247, 255);
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
            _tray.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
            _tray.Visible = true;
        }
        catch (Exception ex) { Log.Warn("Трей: " + ex.Message); }
    }

    private void UpdateTrayMenu(bool active, bool manualOnly)
    {
        if (_tray != null) _tray.Text = active ? "MZ-7 Zapret · обход включён" : "MZ-7 Zapret · обход выключен";
        if (_trayPowerItem != null) _trayPowerItem.Text = active ? "Выключить обход" : "Включить обход";
    }

    private void ShowBalloon(string title, string text, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info)
    {
        try
        {
            if (_tray == null) return;
            string t = title.Length > 60 ? title[..60] : title;
            string b = text.Length > 240 ? text[..240] + "…" : text;
            _tray.ShowBalloonTip(3500, t, b, icon);
        }
        catch { }
    }

    private void ShowFromTray()
    {
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true; Topmost = false;
            Focus();
        }
        catch { }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; return; }
        if (e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        if (_settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                ShowBalloon("MZ-7 Zapret", "Свернулся в трей. Обход и перехват из браузера продолжают работать.");
            }
        }
        else
        {
            e.Cancel = true;
            ExitApplication();
        }
    }

    private void ExitApplication() => _ = ShutdownCleanlyAsync();

    private async Task CleanupForExitAsync()
    {
        if (_cleanupDone) return;
        _cleanupDone = true;
        try { _pickCts?.Cancel(); } catch { }
        try { if (_hotkeysRegistered) _capture.UnregisterHotkeys(_hwnd); } catch { }
        try { _capture.Dispose(); } catch { }
        try { _capturePopup?.ForceClose(); } catch { }
        try { if (_dns.Applied) await _dns.DisableAsync(); } catch { }
        try { _dns.Dispose(); } catch { }
        try { _api?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        _timer?.Stop();
    }

    private async Task ShutdownCleanlyAsync()
    {
        if (_exiting) return;
        _exiting = true;
        await CleanupForExitAsync();
        Log.Info("Выход из оболочки");
        System.Windows.Application.Current.Shutdown();
    }

    // ================= DNS (автоподбор) =================

    private void OnDnsChanged()
    {
        UpdateDnsUi();
        RenderDnsResults(_dns.LastProbe);
    }

    private void UpdateDnsUi()
    {
        if (!_uiReady) return;
        bool applied = _dns.Applied;
        DnsStatusText.Text = _dnsBusy ? "ПОДБОР…" : applied ? "АКТИВЕН" : "ВЫКЛЮЧЕН";
        DnsStatusText.Foreground = (_dnsBusy || applied) ? BrCyan : BrInactive;
        DnsDot.Fill = applied ? BrCyan : BrMuted;
        if (_dnsBusy) DnsStatusLine.Text = "Проверяю провайдеров и выбираю лучший…";
        else if (applied) DnsStatusLine.Text = $"DNS компьютера идёт через локальный DoH-резолвер · {(_settings.DnsProviderName ?? _settings.DnsProviderId ?? "—")}";
        else if (!string.IsNullOrEmpty(_settings.DnsProviderId)) DnsStatusLine.Text = $"Системный DNS не изменён · прошлый выбор: {_settings.DnsProviderName ?? _settings.DnsProviderId}";
        else DnsStatusLine.Text = "Системный DNS не изменён";

        DnsProviderText.Text = _settings.DnsProviderName ?? "—";
        DnsLatencyText.Text = _settings.DnsLatencyMs > 0 ? $"{_settings.DnsLatencyMs:0} мс" : "—";
        DnsProxyText.Text = applied && _dns.ProxyIp.Length > 0 ? $"{_dns.ProxyIp}:53" : "—";
        DnsSystemText.Text = applied ? "→ наш прокси" : "исходный";

        bool wasSuppress = _suppressEvents;
        _suppressEvents = true;
        TgDnsAutoStart.IsChecked = _settings.DnsAutoStart;
        _suppressEvents = wasSuppress;

        BtnDnsApply.IsEnabled = !_dnsBusy;
        BtnDnsDisable.IsEnabled = applied && !_dnsBusy;
        ShellVersionText.Text = $"{AppInfo.Name} {AppInfo.Version}";
    }

    private void RenderDnsResults(DnsProbeOutcome? outcome)
    {
        if (outcome == null || outcome.Results.Count == 0)
        {
            DnsResultsList.ItemsSource = null;
            DnsEmptyText.Visibility = Visibility.Visible;
            return;
        }
        DnsEmptyText.Visibility = Visibility.Collapsed;
        var rows = new List<PickRowVm>();
        int rank = 0;
        foreach (var r in outcome.Results)
        {
            rank++;
            bool failed = !r.Ok;
            bool win = r.Ok && string.Equals(r.ProviderId, outcome.BestId, StringComparison.OrdinalIgnoreCase);
            var vm = new PickRowVm
            {
                Rank = rank.ToString("00"),
                Name = r.Name,
                Sub = r.Description.Length > 0 ? r.Description : r.Url,
                Detail = failed ? ShortDnsError(r.Error) : $"DoH · A-записей: {r.Answers}",
                Latency = r.Ok ? $"{r.AvgMs:0} ms" : "—",
                RowBg = win ? Freeze("#2A1B2E5E") : Freeze("#B3080B1F"),
                RowBorder = win ? Freeze("#9900F0FF") : Freeze("#1A2550"),
                RankBrush = win ? BrCyan : (failed ? BrMuted : BrDim),
                NameBrush = win ? Freeze("#FFFFFF") : (failed ? BrDim : BrText),
                DetailBrush = failed ? BrMuted : (win ? BrCyan : BrDim)
            };
            if (win)
            {
                vm.Marker = "ЛУЧШИЙ"; vm.MarkerVisibility = Visibility.Visible;
                vm.MarkerBg = BrCyan; vm.MarkerFg = Freeze("#050510");
            }
            else if (failed)
            {
                vm.Marker = "НЕДОСТУПЕН"; vm.MarkerVisibility = Visibility.Visible;
                vm.MarkerBg = Freeze("#33FF5C7A"); vm.MarkerFg = Freeze("#FF9AB6");
            }
            rows.Add(vm);
        }
        DnsResultsList.ItemsSource = rows;
    }

    private static string ShortDnsError(string? err)
    {
        if (string.IsNullOrWhiteSpace(err)) return "нет ответа";
        if (err.Contains("таймаут", StringComparison.OrdinalIgnoreCase) || err.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "таймаут";
        if (err.Contains("подключ", StringComparison.OrdinalIgnoreCase)) return "нет соединения";
        return err.Length > 34 ? err[..34] + "…" : err;
    }

    private async Task DnsStartupAsync()
    {
        try { await _dns.StartupAsync(); }
        catch (Exception ex) { Log.Warn("DNS при запуске: " + ex.Message); }
        await Dispatcher.InvokeAsync(() =>
        {
            OnDnsChanged();
            if (_dns.Applied)
                SetStatus($"DNS включён автоматически: {_settings.DnsProviderName ?? _settings.DnsProviderId} · прокси {_dns.ProxyIp}:53");
        });
    }

    private async Task RunDnsAutoPickAsync()
    {
        if (_dnsBusy) return;
        _dnsBusy = true;
        UpdateDnsUi();
        DnsProgressPanel.Visibility = Visibility.Visible;
        DnsBar.Value = 0;
        DnsPercentText.Text = "0%";
        DnsProgressText.Text = "Проверяю DoH-провайдеров…";
        SetStatus("Автоподбор DNS: проверяю провайдеров…");

        var progress = new Progress<DnsProbeProgress>(p =>
        {
            double pct = p.Total > 0 ? 100.0 * p.Index / p.Total : 0;
            DnsBar.Value = pct;
            DnsPercentText.Text = $"{pct:0}%";
            DnsProgressText.Text = $"Проверяю {p.Index} / {p.Total} · {p.Current}";
        });

        DnsApplyOutcome outcome;
        try { outcome = await _dns.AutoPickAndApplyAsync(progress, CancellationToken.None); }
        catch (Exception ex) { outcome = new DnsApplyOutcome { Ok = false, Message = "Ошибка DNS: " + ex.Message }; }
        _dnsBusy = false;
        DnsProgressPanel.Visibility = Visibility.Collapsed;
        UpdateDnsUi();
        RenderDnsResults(_dns.LastProbe);
        SetStatus(outcome.Message);
        if (outcome.Ok) ShowBalloon("DNS", outcome.Message);
        else if (!outcome.Cancelled) ShowBalloon("DNS", outcome.Message, WinForms.ToolTipIcon.Warning);
    }

    private async void BtnDnsApply_Click(object sender, RoutedEventArgs e) => await RunDnsAutoPickAsync();

    private async void BtnDnsDisable_Click(object sender, RoutedEventArgs e)
    {
        if (_dnsBusy) return;
        _settings.DnsAutoStart = false;
        SettingsStore.Save(_settings);
        if (!_dns.Applied)
        {
            UpdateDnsUi();
            SetStatus("DNS уже выключен · системный DNS не изменялся");
            return;
        }
        _dnsBusy = true;
        UpdateDnsUi();
        try
        {
            bool ok = await _dns.DisableAsync();
            SetStatus(ok ? "DNS выключен · системный DNS восстановлен" : "DNS выключен, но были ошибки восстановления — проверь журнал");
        }
        finally
        {
            _dnsBusy = false;
            UpdateDnsUi();
        }
    }

    private async void DnsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressEvents) return;
        bool on = TgDnsAutoStart.IsChecked == true;
        if (on)
        {
            _settings.DnsAutoStart = true;
            SettingsStore.Save(_settings);
            if (!_dns.Applied && !_dnsBusy) await RunDnsAutoPickAsync();
        }
        else
        {
            _settings.DnsAutoStart = false;
            SettingsStore.Save(_settings);
            if (_dns.Applied && !_dnsBusy)
            {
                _dnsBusy = true;
                UpdateDnsUi();
                try
                {
                    bool ok = await _dns.DisableAsync();
                    SetStatus(ok ? "DNS выключен · системный DNS восстановлен" : "DNS выключен, но были ошибки восстановления — проверь журнал");
                }
                finally
                {
                    _dnsBusy = false;
                    UpdateDnsUi();
                }
            }
            else UpdateDnsUi();
        }
    }

    // ================= SELF-UPDATE (оболочка) =================

    private async Task CheckShellUpdateAsync(bool manual, bool allowAutoApply)
    {
        if (_shellCheckBusy || _shellApplyBusy) return;
        _shellCheckBusy = true;
        if (manual)
        {
            BtnCheckShellUpdate.IsEnabled = false;
            SetStatus("Проверяю обновление оболочки…");
            ShellUpdateText.Text = "Проверяю GitHub…";
        }
        try
        {
            var info = await ShellUpdater.CheckAsync();
            if (info.Error != null && string.IsNullOrEmpty(info.Latest))
            {
                if (manual) SetStatus("Не удалось проверить обновление оболочки: " + info.Error);
                ShellUpdateText.Text = "Ошибка проверки: " + info.Error;
                Log.Warn("Проверка оболочки: " + info.Error);
                return;
            }
            if (info.HasUpdate)
            {
                _shellUpdate = info;
                Log.Info($"Доступно обновление оболочки {info.Tag} (установлено {AppInfo.Version})");
                ShellUpdateText.Text = $"Доступно обновление {info.Tag} (установлено {AppInfo.Version})";
                UpdateShellUpdateUi();
                if (allowAutoApply && _settings.AutoUpdate && info.CanApply)
                {
                    await ApplyShellUpdateAsync(info);
                    return;
                }
                if (manual) SetStatus($"Доступно обновление оболочки {info.Tag} — нажми «Обновить оболочку»");
                UpdateUpdateBanner();
            }
            else
            {
                _shellUpdate = null;
                ShellUpdateText.Text = $"Установлена последняя версия оболочки {AppInfo.Version}";
                if (manual) SetStatus("Оболочка обновлена: " + AppInfo.Version);
                UpdateShellUpdateUi();
                UpdateUpdateBanner();
            }
        }
        catch (Exception ex)
        {
            ShellUpdateText.Text = "Ошибка проверки: " + ex.Message;
            if (manual) SetStatus("Ошибка проверки оболочки: " + ex.Message);
            Log.Warn("Проверка оболочки: " + ex.Message);
        }
        finally
        {
            _shellCheckBusy = false;
            BtnCheckShellUpdate.IsEnabled = true;
            UpdateShellUpdateUi();
        }
    }

    private void UpdateShellUpdateUi()
    {
        ShellVersionText.Text = $"{AppInfo.Name} {AppInfo.Version}";
        bool can = _shellUpdate != null && _shellUpdate.CanApply && !_shellApplyBusy;
        BtnApplyShellUpdate.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        BtnApplyShellUpdate.IsEnabled = can;
    }

    private async Task ApplyShellUpdateAsync(ShellUpdateInfo info)
    {
        if (_shellApplyBusy) return;
        if (_pickRunning || _updateBusy || _dnsBusy) { SetStatus("Дождись окончания текущей операции"); return; }
        if (!ShellUpdater.CanSelfUpdate)
        {
            ShellUpdateText.Text = "Самообновление работает только у собранного MZ-7 Zapret.exe";
            SetStatus("Самообновление недоступно в dev-режиме (запуск через dotnet)");
            return;
        }
        _shellApplyBusy = true;
        BtnCheckShellUpdate.IsEnabled = false;
        UpdateShellUpdateUi();
        ShellUpdateProgressPanel.Visibility = Visibility.Visible;
        ShellUpdateBar.Value = 0;
        ShellUpdateProgressText.Text = "Подготовка…";
        ShellUpdateText.Text = $"Скачиваю оболочку {info.Tag}…";
        _bannerShell = true;
        UpdateBanner.Visibility = Visibility.Visible;
        UpdateBannerTitle.Text = $"ОБНОВЛЕНИЕ ОБОЛОЧКИ · {info.Tag}";
        UpdateBannerSub.Text = "Подготовка…";
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Value = 0;
        BtnUpdateNow.Visibility = Visibility.Collapsed;
        SetStatus($"Скачиваю обновление оболочки {info.Tag}…");
        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                ShellUpdateBar.Value = p.Percent;
                ShellUpdateProgressText.Text = p.Message;
                UpdateProgress.Value = p.Percent;
                UpdateBannerSub.Text = p.Message;
                SetStatus(p.Message);
            });
            string newExe = await ShellUpdater.DownloadAsync(info, progress, CancellationToken.None);
            ShellUpdateText.Text = "Устанавливаю и перезапускаю…";
            ShellUpdateProgressText.Text = "Перезапуск оболочки…";
            Log.Info($"Обновление оболочки {AppInfo.Version} → {info.Latest}: применяю и перезапускаюсь");
            _exiting = true;
            await CleanupForExitAsync();
            ShellUpdater.LaunchApplyAndExit(newExe, App.StartedInTray);
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _exiting = false;
            _shellApplyBusy = false;
            BtnCheckShellUpdate.IsEnabled = true;
            ShellUpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateShellUpdateUi();
            ShellUpdateText.Text = "Ошибка обновления оболочки: " + ex.Message;
            SetStatus("Ошибка обновления оболочки: " + ex.Message);
            Log.Warn("Обновление оболочки: " + ex.Message);
            UpdateUpdateBanner();
        }
    }

    private async void BtnCheckShellUpdate_Click(object sender, RoutedEventArgs e) => await CheckShellUpdateAsync(manual: true, allowAutoApply: false);

    private async void BtnApplyShellUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_shellUpdate != null) await ApplyShellUpdateAsync(_shellUpdate);
    }

    // ================= MISC =================

    private void UpdateLogBox()
    {
        if (LogBox == null) return;
        var lines = Log.Snapshot();
        LogBox.Text = string.Join(Environment.NewLine, lines);
        LogBox.ScrollToEnd();
    }

    private static void OpenInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true }); }
        catch { }
    }
}

/// <summary>Тёмный рендерер для контекстного меню в трее.</summary>
internal sealed class DarkMenuRenderer : WinForms.ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColorTable()) { RoundedEdges = false; }

    protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
    {
        var rect = new Drawing.Rectangle(2, 0, e.Item.Width - 4, e.Item.Height);
        if (e.Item.Selected)
        {
            using var back = new Drawing.SolidBrush(Drawing.Color.FromArgb(34, 46, 94));
            e.Graphics.FillRectangle(back, rect);
            using var bar = new Drawing.SolidBrush(Drawing.Color.FromArgb(0, 240, 255));
            e.Graphics.FillRectangle(bar, new Drawing.Rectangle(2, 3, 2, e.Item.Height - 6));
        }
        else
        {
            using var back = new Drawing.SolidBrush(Drawing.Color.FromArgb(8, 11, 30));
            e.Graphics.FillRectangle(back, new Drawing.Rectangle(0, 0, e.Item.Width, e.Item.Height));
        }
    }

    protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Selected ? Drawing.Color.FromArgb(230, 247, 255) : Drawing.Color.FromArgb(200, 215, 250);
        base.OnRenderItemText(e);
    }
}

internal sealed class DarkColorTable : WinForms.ProfessionalColorTable
{
    public override Drawing.Color MenuBorder => Drawing.Color.FromArgb(40, 60, 120);
    public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
    public override Drawing.Color ToolStripDropDownBackground => Drawing.Color.FromArgb(8, 11, 30);
    public override Drawing.Color ImageMarginGradientBegin => Drawing.Color.FromArgb(8, 11, 30);
    public override Drawing.Color ImageMarginGradientMiddle => Drawing.Color.FromArgb(8, 11, 30);
    public override Drawing.Color ImageMarginGradientEnd => Drawing.Color.FromArgb(8, 11, 30);
    public override Drawing.Color SeparatorDark => Drawing.Color.FromArgb(26, 37, 80);
    public override Drawing.Color SeparatorLight => Drawing.Color.FromArgb(26, 37, 80);
}

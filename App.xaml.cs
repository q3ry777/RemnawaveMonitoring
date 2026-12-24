using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace RemnawaveMonitor;

public partial class App : Application
{
    readonly Settings _s = Settings.Load();
    readonly Api _api = new();
    readonly CheckHost _check = new();
    readonly DispatcherTimer _timer = new();
    readonly Icon _ok = MakeIcon(Color.FromArgb(74, 222, 128));
    readonly Icon _bad = MakeIcon(Color.FromArgb(251, 73, 52));
    readonly HashSet<string> _alerted = new();
    readonly IncidentLog _log = IncidentLog.Load(Settings.DataDir);
    IncidentsWindow? _journal;
    bool _balloonIncident;
    DateTime _balloonShownAt = DateTime.MinValue;
    readonly DispatcherTimer _relTimer = new();
    string? _latestNode, _latestBackend, _panelVersion;
    bool _verSeeded;
    readonly Dictionary<string, int> _strikes = new();
    Forms.NotifyIcon _tray = null!;
    MainWindow _win = null!;
    Snapshot? _prev;
    bool _busy;
    Mutex? _mutex;
    EventWaitHandle? _showEvt;

    public static void ApplyTheme(string theme)
    {
        var name = theme == "light" ? "Light" : "Dark";
        Current.Resources.MergedDictionaries[0] =
            new ResourceDictionary { Source = new Uri($"Themes/{name}.xaml", UriKind.Relative) };
        foreach (Window w in Current.Windows) WinChrome.Apply(w);
    }

    static Icon MakeIcon(Color c)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = new GraphicsPath();
            const int d = 14;
            path.AddArc(1, 1, d, d, 180, 90);
            path.AddArc(31 - d, 1, d, d, 270, 90);
            path.AddArc(31 - d, 31 - d, d, d, 0, 90);
            path.AddArc(1, 31 - d, d, d, 90, 90);
            path.CloseFigure();
            using var bg = new SolidBrush(Color.FromArgb(18, 21, 26));
            g.FillPath(bg, path);
            using var pen = new Pen(Color.FromArgb(48, 54, 66), 1);
            g.DrawPath(pen, path);
            using var b = new SolidBrush(c);
            g.FillRectangle(b, 7, 14, 18, 4);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // защита от второго запуска: вторая копия лишь просит первую показать окно
        _mutex = new Mutex(false, "RemnawaveMonitor.SingleInstance");
        bool first;
        try { first = _mutex.WaitOne(e.Args.Contains("--updated") ? 15000 : 0); }   // после обновления ждём, пока уйдёт старая копия
        catch (AbandonedMutexException) { first = true; }
        _showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "RemnawaveMonitor.ShowWindow");
        if (!first)
        {
            if (!e.Args.Contains("--tray")) _showEvt.Set();
            Shutdown();
            return;
        }
        new Thread(() =>
        {
            while (_showEvt.WaitOne()) Dispatcher.BeginInvoke(new Action(ShowWin));
        }) { IsBackground = true }.Start();

        try { File.Delete((Environment.ProcessPath ?? "") + ".old"); } catch { }

        ApplyTheme(_s.Theme);
        _win = new MainWindow(_s, OpenSettings, () => _ = Refresh(true));
        _win.InstallUpdateRequested = () => _ = InstallUpdate();
        _win.OpenJournalRequested = OpenJournal;
        _win.MutesChanged = ReapplyExtras;
        _win.OpenUserRequested = OpenUser;
        _win.DemoChanged = () => { UpdateCards(); _journal?.Refresh(); };
        _win.PaymentsOpened = () => _ = RefreshPayments();
        _win.StatsRequested = days => _ = RefreshStats(days);
        _win.RuCheckRequested = OpenRuCheck;
        _payTimer.Tick += async (_, _) => await RefreshPayments();
        _payTimer.Start();
        _win.SetPaymentsEnabled(PaymentsOn);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => ShowWin());
        menu.Items.Add("Журнал событий", null, (_, _) => OpenJournal());
        menu.Items.Add("Отметить прочитанным", null, (_, _) => AckAll());
        menu.Items.Add("Настройки", null, (_, _) => OpenSettings());
        menu.Items.Add("Выход", null, (_, _) => { _win.SavePlacement(); _tray.Visible = false; Shutdown(); });
        _tray = new Forms.NotifyIcon { Icon = _ok, Visible = true, Text = "Remnawave", ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => ShowWin();
        // клик по уведомлению о проблеме открывает журнал и сбрасывает красную иконку
        _tray.BalloonTipClicked += (_, _) => { if (_balloonIncident) { OpenJournal(); AckAll(); } else ShowWin(); };
        // Если уведомление о проблеме закрыли крестиком (быстро, но не мгновенно) — считаем его прочитанным и красим иконку в зелёный.
        // Мгновенное закрытие — это замена другим уведомлением, закрытие по таймеру (~5 с) прочтением не считается.
        _tray.BalloonTipClosed += (_, _) =>
        {
            double sec = (DateTime.Now - _balloonShownAt).TotalSeconds;
            if (_balloonIncident && sec >= 1.0 && sec < 4.0) AckAll();
        };
        SyncJournalUi();

        _timer.Tick += async (_, _) => await Refresh();
        _timer.Interval = TimeSpan.FromSeconds(_s.IntervalSec);
        _timer.Start();

        _devTimer.Tick += async (_, _) => await RefreshDevices();
        _devTimer.Start();

        _ipTimer.Tick += async (_, _) => await RefreshIps();
        _ipTimer.Interval = TimeSpan.FromMinutes(1);
        _ipTimer.Start();

        _relTimer.Tick += async (_, _) => { await RefreshReleases(); await CheckAppUpdateAsync(); };
        _relTimer.Interval = TimeSpan.FromHours(6);
        _relTimer.Start();

        try
        {
            var c = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Settings.CachePath));
            if (c is { Length: >= 2 })
            {
                var snap = SnapshotBuilder.Build(c[0], c[1], _s, c.Length > 2 ? c[2] : "", c.Length > 3 ? c[3] : "")
                           with { At = File.GetLastWriteTime(Settings.CachePath) };
                snap = ApplyExtras(snap);
                _win.Update(snap, $"данные из кэша от {snap.At:dd.MM HH:mm}");
            }
        }
        catch { }

        if (!e.Args.Contains("--tray")) ShowWin();

        // уведомления нового вида: нажатие открывает журнал, карточку пользователя или окно
        Toast.Activated = act => Dispatcher.BeginInvoke(new Action(() => OnToast(act)));
        Toast.Init();
        // «что нового» — после обновления программы
        bool updated = e.Args.Contains("--updated");
        Dispatcher.BeginInvoke(new Action(() => Changelog.ShowIfNew(_s, updated, _win)), DispatcherPriority.ApplicationIdle);
        _ = Refresh();
        _ = RefreshReleases();
        _ = RuAutoLoopAsync();
        _ = CheckAppUpdateAsync();
    }

    void ShowWin()
    {
        if (_win == null) return;
        _win.Show();
        if (_win.WindowState == WindowState.Minimized) _win.WindowState = _s.Maximized ? WindowState.Maximized : WindowState.Normal;
        _win.Activate();
    }

    void OpenSettings()
    {
        var w = new SettingsWindow(_s);
        if (w.ShowDialog() != true) return;
        _s.Save();
        _win.SetPaymentsEnabled(PaymentsOn);
        _ = RefreshPayments();
        _timer.Interval = TimeSpan.FromSeconds(_s.IntervalSec);
        _ = Refresh(true);
        _ = CheckAppUpdateAsync();
    }

    async Task Refresh(bool manual = false)
    {
        if (_busy) { if (manual) _win.SetStatus("обновление уже идёт…"); return; }
        _busy = true;
        if (manual) _win.SetBusy(true);
        try
        {
            var (u, n, m, b) = await _api.FetchAsync(_s);
            var snap = SnapshotBuilder.Build(u, n, _s, m, b);
            snap = ApplyExtras(snap);
            bool firstSnap = _prev == null;
            Directory.CreateDirectory(Path.GetDirectoryName(Settings.CachePath)!);
            File.WriteAllText(Settings.CachePath, JsonSerializer.Serialize(new[] { u, n, m, b }));
            Track("panel|offline", "Панель", false, false, "", "Связь с панелью восстановлена");
            Notify(snap);
            UpdateTray(snap);
            NotifyUsers(snap, seed: _prev == null);
            _prev = snap;
            _win.Update(snap);
            UpdateCards();
            RefreshChip();
            if (_ipFirst) { _ipFirst = false; _ = RefreshIps(); }
            if (_devFirst) { _devFirst = false; _ = RefreshDevices(); }
            _win.SetOffline(null);
        }
        catch (Exception ex)
        {
            // Нет интернета у самого ПК (после сна, обрыв связи) — панель тут ни при чём: без тревоги
            bool net = await Net.HasInternetAsync();
            _win.SetStatus(net ? "нет связи" : "нет интернета");
            _tray.Text = net ? "Remnawave: нет связи с панелью" : "Remnawave: нет интернета";
            if (net)
                Track("panel|offline", "Панель", true, false, $"Нет связи с панелью: {ex.Message}", "Связь с панелью восстановлена");
            SyncJournalUi();
            _win.SetOffline(net ? ex.Message : "нет интернета на этом компьютере");
        }
        finally { _busy = false; _win.SetBusy(false); }
    }

    // ---- обновление самой программы (релизы приватного репозитория) ----
    UpdateInfo? _appUpdate;
    string? _appNotified;

    async Task CheckAppUpdateAsync()
    {
        try
        {
            _appUpdate = await Updater.CheckAsync(_s);
            _win.SetAppUpdate(_appUpdate == null ? null : $"доступна версия {_appUpdate.Version} · обновить");
            if (_appUpdate != null && _appNotified != _appUpdate.Version)
            {
                _appNotified = _appUpdate.Version;
                Balloon($"Доступна новая версия программы: {_appUpdate.Version}. Нажмите «обновить» в шапке окна.", Forms.ToolTipIcon.Info);
            }
        }
        catch { /* нет сети или не настроен доступ — молча пробуем позже */ }
    }

    async Task InstallUpdate()
    {
        var u = _appUpdate;
        if (u == null) return;
        var notes = string.IsNullOrWhiteSpace(u.Notes) ? "" : "\n\n" + (u.Notes.Length > 600 ? u.Notes[..600] + "…" : u.Notes);
        var ask = MessageBox.Show($"Установить версию {u.Version} и перезапустить программу?{notes}", "Обновление",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        try
        {
            _win.SetStatus("загрузка обновления…");
            var path = await Updater.DownloadAsync(_s, u);
            _win.SavePlacement();
            _s.Save();
            Updater.ApplyAndRestart(path);
            _tray.Visible = false;
            Shutdown();
        }
        catch (Exception ex) { _win.SetStatus("не удалось обновить: " + ex.Message); }
    }

    // Версии, отключённые уведомления и IP накладываются на каждый снимок
    Snapshot ApplyExtras(Snapshot s)
    {
        string? maxNode = s.Nodes.Select(n => n.NodeVersion).Where(v => v != "")
            .OrderByDescending(v => Version.TryParse(v.TrimStart('v'), out var x) ? x : new Version(0, 0)).FirstOrDefault();
        string? latest = ReleaseCheck.Newer(_latestNode, maxNode) ? _latestNode : maxNode;

        var nodes = s.Nodes.Select(n =>
        {
            bool old = ReleaseCheck.Newer(latest, n.NodeVersion);
            var parts = new List<string>();
            if (n.NodeVersion != "") parts.Add(old ? $"node {n.NodeVersion} → {latest}" : $"node {n.NodeVersion}");
            if (n.XrayVersion != "") parts.Add($"xray {n.XrayVersion}");
            return n with
            {
                VersionText = string.Join(" · ", parts), VersionLevel = old ? "warn" : "",
                MutedText = MutedLabel(n.Name),
            };
        }).ToList();
        var users = Online.ApplyDevices(Online.Apply(s.Users, _ips, _s.OnlineWindowSec), _devices);
        return s with { Nodes = nodes, Users = users };
    }

    // ---- число зарегистрированных устройств (HWID) у пользователей: раз в 5 минут ----
    readonly DispatcherTimer _devTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    Dictionary<string, int>? _devices;
    bool _devBusy, _devFirst = true;

    async Task RefreshDevices()
    {
        if (_devBusy) return;
        _devBusy = true;
        try
        {
            _devices = await _api.GetDeviceCountsAsync(_s);
            ReapplyExtras();
        }
        catch { }
        finally { _devBusy = false; }
    }

    // ---- IP активных подключений пользователей (раз в минуту, только ноды с людьми онлайн); по ним же уточняется «онлайн» ----
    readonly DispatcherTimer _ipTimer = new();
    Dictionary<string, List<IpSeen>> _ips = new();
    bool _ipBusy, _ipFirst = true;
    string _ipError = "";

    async Task RefreshIps()
    {
        if (_ipBusy || _prev == null) return;
        _ipBusy = true;
        try
        {
            var (map, err) = await Online.FetchIpsAsync(_api, _s, _prev.Nodes);
            _ips = map;
            if (err != "" && err != _ipError) _win.SetStatus("IP пользователей: " + err);
            _ipError = err;
            ReapplyExtras();
        }
        catch { }
        finally { _ipBusy = false; }
    }

    void ReapplyExtras()
    {
        if (_prev == null) return;
        _prev = ApplyExtras(_prev);
        _win.Update(_prev);
        UpdateCards();
    }

    // ---- вкладка «оплаты»: заявки из бота на сервере (раз в 5 минут и при открытии вкладки) ----
    readonly DispatcherTimer _payTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    bool _payBusy;
    PaymentsReport? _payments;

    bool PaymentsOn => _s.TgApiEnabled && _s.TgApiHost != "" && _s.TgApiKey != "";

    // Автопроверка доступности нод из РФ (check-host.net) по интервалу из настроек; 0 — выключена.
    // Интервал читается на каждом шаге, поэтому перезапуск после смены настроек не нужен.
    RuWatch? _ruWatch;
    readonly Dictionary<string, string> _ruState = new();
    bool _ruSeeded;

    async Task RuAutoLoopAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(90));   // сначала данные панели
        var last = DateTime.MinValue;
        while (true)
        {
            int min = _s.RuCheckMin;
            if (min <= 0 && _ruState.Count > 0)
            {   // выключили — инциденты автопроверки больше некому закрыть
                foreach (var key in _log.ActiveKeys.Where(k => k.EndsWith("|ru")).ToList()) _log.Resolve(key);
                _ruState.Clear();
                SyncJournalUi();
                _win?.SetRuStatus("");
            }
            if (min > 0 && DateTime.Now - last >= TimeSpan.FromMinutes(Math.Max(10, min)))
            {
                bool ran;
                try { ran = await RuAutoOnceAsync(); }
                catch (Exception ex) { ran = true; _win?.SetRuStatus("автопроверка из РФ: " + ex.Message); }
                if (ran) last = DateTime.Now;
            }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    async Task<bool> RuAutoOnceAsync()
    {
        // ноды, которые панель уже считает отключёнными, не проверяем: по ним есть тревога «не в сети»
        var nodes = _prev?.Nodes.Where(n => n.Address != "" && n.Connected).ToList();
        if (nodes == null || nodes.Count == 0) return false;
        _ruWatch ??= new RuWatch(_check);
        var ports = new Dictionary<string, List<int>>();
        try { ports = await _api.GetNodePortsAsync(_s); } catch { }
        bool seed = !_ruSeeded;   // первая проверка после запуска: уже заблокированное — в журнал без тревоги
        var (results, changes) = await _ruWatch.RunAsync(nodes, _ruState, ports, 2, 443, CancellationToken.None);
        _ruSeeded = true;
        foreach (var c in changes)
        {
            var key = c.Node.Name + "|ru";
            bool muted = _s.IsMuted("node:" + c.Node.Name, "node");
            var down = _log.Resolve(key);
            if (c.To == "ok")
            {
                if (!muted) Balloon(RuWatch.Text(c) + (down is TimeSpan d ? $" (был недоступен {IncidentLog.Dur(d)})" : ""), Forms.ToolTipIcon.Info);
            }
            else
            {
                var text = RuWatch.Text(c);
                _log.Open(key, c.Node.Name, text + (muted ? " (уведомления отключены)" : ""), c.To == "warn" ? "warn" : "bad", unread: !muted && !seed);
                if (!muted && !seed) Balloon(text, Forms.ToolTipIcon.Warning, incident: true);
            }
        }
        SyncJournalUi();
        int judged = results.Count(r => r.Level != "none");
        if (judged > 0)
        {
            var bad = results.Where(r => r.Level == "bad").Select(r => r.Node.Name).ToList();
            _win?.SetRuStatus($"из РФ: {results.Count(r => r.Level == "ok")}/{judged} нод доступны · авто · {DateTime.Now:HH:mm}"
                + (bad.Count > 0 ? " · недоступны: " + string.Join(", ", bad) : ""));
        }
        return true;
    }

    // Проверка доступности нод из РФ (check-host.net): одно окно, новая проверка заменяет прежнюю
    RuCheckWindow? _ruWin;

    void OpenRuCheck(List<NodeRow> nodes)
    {
        _ruWin?.Close();
        var w = new RuCheckWindow(_api, _s, _check, nodes) { Owner = _win };
        w.Done += text => _win.SetRuStatus(text);
        w.Closed += (_, _) => { if (ReferenceEquals(_ruWin, w)) _ruWin = null; };
        _ruWin = w;
        w.Show();
    }

    // Вкладка «Статистика»: трафик нод по дням. Берётся при открытии вкладки, смене периода и по кнопке «обновить».
    int _statsReq;

    async Task RefreshStats(int days)
    {
        int req = ++_statsReq;   // ответ на устаревший запрос (период уже сменили) отбрасывается
        try
        {
            var st = await _api.GetNodesStatsAsync(_s, days);
            if (req != _statsReq) return;
            _win.UpdateStats(st, st == null ? "панель не отдала статистику по нодам: нужна панель 3.x и токен с правом чтения статистики трафика" : "");
        }
        catch (Exception ex)
        {
            if (req == _statsReq) _win.UpdateStats(null, "не удалось загрузить статистику: " + ex.Message);
        }
    }

    async Task RefreshPayments()
    {
        if (!PaymentsOn || _payBusy) return;
        _payBusy = true;
        try
        {
            _payments = await BotApiClient.GetPaymentsAsync(_s.TgApiHost, _s.TgApiPort, _s.TgApiKey);
            _win.UpdatePayments(_payments, "");
        }
        catch (Exception ex)
        {
            var msg = ex is System.Net.Http.HttpRequestException or TaskCanceledException
                ? $"нет связи с ботом ({_s.TgApiHost}:{_s.TgApiPort}): проверьте адрес и что команда установки выполнена с включённой вкладкой «оплаты»"
                : ex.Message;
            if (_payments != null) _win.UpdatePayments(_payments, "⚠ " + msg);
            else _win.UpdatePayments(null, msg);
        }
        finally { _payBusy = false; }
    }

    // ---- карточки пользователей (по одной на пользователя) ----
    readonly Dictionary<string, UserCardWindow> _cards = new();

    UserRow? FreshUser(UserRow u) =>
        _prev?.Users.FirstOrDefault(x => u.UserUuid != "" ? x.UserUuid == u.UserUuid : x.Username == u.Username);

    void OpenUser(UserRow u)
    {
        u = FreshUser(u) ?? u;
        var key = u.UserUuid != "" ? u.UserUuid : u.Username;
        if (!_cards.TryGetValue(key, out var w))
        {
            w = new UserCardWindow(_api, _s, u, FreshUser) { Owner = _win };
            w.Closed += (_, _) => _cards.Remove(key);
            _cards[key] = w;
            w.Show();
        }
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    void UpdateCards()
    {
        foreach (var w in _cards.Values.ToList())
            if (_prev?.Users.FirstOrDefault(x => (x.UserUuid != "" ? x.UserUuid : x.Username) == w.UserKey) is UserRow f) w.Update(f);
    }

    // Новые версии панели и нод (GitHub-релизы Remnawave)
    async Task RefreshReleases()
    {
        try
        {
            var node = await ReleaseCheck.LatestAsync("remnawave/node");
            var back = await ReleaseCheck.LatestAsync("remnawave/backend");
            string? pv = null;
            var meta = await _api.TryGetAsync(_s, "/api/system/metadata");
            if (meta != "")
            {
                try { using var d = JsonDocument.Parse(meta); pv = J.S(d.RootElement, "response", "version"); }
                catch { }
            }
            if (!string.IsNullOrEmpty(pv)) _panelVersion = pv;

            if (_verSeeded)
            {
                if (back != null && back != _latestBackend && ReleaseCheck.Newer(back, _panelVersion))
                    Balloon($"Вышла новая версия Remnawave: {back} (у вас {_panelVersion})", Forms.ToolTipIcon.Info);
                if (node != null && node != _latestNode && (_prev?.Nodes.Any(x => ReleaseCheck.Newer(node, x.NodeVersion)) ?? false))
                    Balloon($"Вышла новая версия ноды Remnawave: {node}", Forms.ToolTipIcon.Info);
            }
            _verSeeded = true;
            if (node != null) _latestNode = node;
            if (back != null) _latestBackend = back;

            if (_prev != null)
            {
                _prev = ApplyExtras(_prev);
                _win.Update(_prev);
            }
            RefreshChip();
        }
        catch { }
    }

    void RefreshChip()
    {
        var parts = new List<string>();
        string url = "https://github.com/remnawave/node/releases/latest";
        if (ReleaseCheck.Newer(_latestBackend, _panelVersion))
        {
            parts.Add($"панель {_panelVersion} → {_latestBackend}");
            url = "https://github.com/remnawave/backend/releases/latest";
        }
        int old = _prev?.Nodes.Count(n => n.VersionLevel == "warn") ?? 0;
        if (old > 0) parts.Add($"нод устарело: {old}");
        _win.SetUpdates(parts.Count > 0 ? "обновление: " + string.Join(" · ", parts) : null, url);
    }

    // Тревога только если проблема держится два обновления подряд (защита от разовых сбоев сети);
    // при запуске уже лежащие объекты не считаются новыми; о восстановлении сообщаем, если тревога была.
    void Notify(Snapshot s)
    {
        bool seed = _prev == null;
        foreach (var n in s.Nodes)
        {
            Track(n.Name + "|conn", n.Name, !n.Connected, seed, $"Нода {n.Name} не в сети", $"Нода {n.Name} снова в сети");
            Track(n.Name + "|bill", n.Name, n.BillingLevel == "crit", false, $"{n.Name}: {n.BillingText}", "");
        }
        SyncJournalUi();
    }

    void Track(string key, string subject, bool failing, bool seed, string alarm, string recovered)
    {
        int cur = _strikes.GetValueOrDefault(key);
        string severity = key.EndsWith("|bill") ? "warn" : "bad";
        bool muted = IsMutedKey(key);   // отключено пользователем: в журнал пишем, но без всплывающих и красной иконки
        if (failing)
        {
            int next;
            if (seed)
            {
                next = 99;   // проблема уже была при запуске: в журнале есть, но красной иконкой не тревожит
                if (cur == 0) _log.Open(key, subject, alarm, severity, unread: false);
            }
            else
            {
                next = cur + 1;
                if (next == 2)
                {
                    _log.Open(key, subject, alarm + (muted ? " (уведомления отключены)" : ""), severity, unread: !muted);
                    if (!muted) Balloon(alarm, Forms.ToolTipIcon.Warning, incident: true);
                }
            }
            _strikes[key] = next;
        }
        else
        {
            if (cur >= 2)
            {
                var downtime = _log.Resolve(key);
                if (recovered != "" && !muted)
                    Balloon(recovered + (downtime is TimeSpan d ? $" (простой {IncidentLog.Dur(d)})" : ""), Forms.ToolTipIcon.Info);
            }
            _strikes.Remove(key);
        }
    }

    // ---- отключённые уведомления ----
    bool IsMutedKey(string key)
    {
        int bar = key.LastIndexOf('|');
        if (bar < 0) return false;
        var head = key[..bar];
        var kind = key[(bar + 1)..];
        switch (kind)
        {
            case "conn": return _s.IsMuted("node:" + head, "node");
            case "bill": return _s.IsMuted("node:" + head, "bill");
            default: return false;
        }
    }

    string MutedLabel(string nodeName)
    {
        var off = Settings.NodeMuteCats.Where(c => _s.IsMuted("node:" + nodeName, c.cat)).ToList();
        if (off.Count == 0) return "";
        return off.Count == Settings.NodeMuteCats.Length ? "🔕 уведомления выкл" : "🔕 " + string.Join(", ", off.Select(c => c.shortLabel));
    }

    // ---- журнал событий и цвет иконки ----
    // красная иконка — есть непрочитанные проблемы; зелёная — всё прочитано (или проблем нет)
    void UpdateIcon() => _tray.Icon = _log.Unread > 0 ? _bad : _ok;

    void SyncJournalUi()
    {
        UpdateIcon();
        _win?.SetJournalBadge(_log.Unread, _log.Active);
        _journal?.Refresh();
    }

    void AckAll()
    {
        _log.MarkAllRead();
        SyncJournalUi();
    }

    void OpenJournal()
    {
        if (_journal == null)
        {
            _journal = new IncidentsWindow(_log, AckAll);
            _journal.Closed += (_, _) => { _journal = null; AckAll(); };   // закрыл журнал — значит, посмотрел
        }
        _journal.Show();
        _journal.WindowState = WindowState.Normal;
        _journal.Activate();
    }

    void UpdateTray(Snapshot s)
    {
        int online = s.Users.Count(u => u.IsOnline);
        int ok = s.Nodes.Count(n => n.Connected && n.XrayOk);
        double ram = s.Nodes.Count > 0 ? s.Nodes.Max(n => n.MemPct) * 100 : 0;
        var text = $"онлайн {online} · ноды {ok}/{s.Nodes.Count}{(ok < s.Nodes.Count ? " ⚠" : "")} · RAM до {ram:0}%";
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    // Лимит трафика ≥95% и подписка, истекающая в ближайшие 3 дня (или уже истёкшая): одно уведомление на событие
    void NotifyUsers(Snapshot s, bool seed)
    {
        var now = new Dictionary<string, string>();
        foreach (var u in s.Users)
        {
            if (u.TrafficLevel == "crit") now[$"{u.Username}|limit"] = $"{u.Username}: израсходовано {u.TrafficPct:P0} лимита трафика";
            if (u.ExpireLevel == "crit") now[$"{u.Username}|exp"] = $"{u.Username}: подписка {u.ExpireNote}";
        }
        if (!seed)
        {
            var fresh = now.Where(kv => !_alerted.Contains(kv.Key)).Select(kv => kv.Value).ToList();
            var freshKeys = now.Keys.Where(k => !_alerted.Contains(k)).ToList();
            var freshUsers = freshKeys.Select(k => k[..k.LastIndexOf('|')]).Distinct().ToList();
            string? userKey = null;
            if (freshUsers.Count == 1 && s.Users.FirstOrDefault(x => x.Username == freshUsers[0]) is UserRow one)
                userKey = one.UserUuid != "" ? one.UserUuid : one.Username;
            if (fresh.Count > 0)
                Balloon(string.Join("\n", fresh.Take(3)) + (fresh.Count > 3 ? $"\nи ещё {fresh.Count - 3}…" : ""),
                    Forms.ToolTipIcon.Warning, userKey: userKey);
        }
        _alerted.Clear();
        foreach (var k in now.Keys) _alerted.Add(k);
    }

    void OnToast(string act)
    {
        if (act == "journal") { OpenJournal(); AckAll(); return; }
        if (act.StartsWith("user:"))
        {
            var key = act[5..];
            if (_prev?.Users.FirstOrDefault(x => x.UserUuid == key || x.Username == key) is UserRow u) { ShowWin(); OpenUser(u); return; }
        }
        ShowWin();
    }

    void Balloon(string text, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning, bool incident = false, string? userKey = null)
    {
        // уведомление нового вида (центр уведомлений Windows); если не вышло — старое всплывающее
        text = Demo.Text(text);   // режим демонстрации: имена пользователей и IP скрыты и в уведомлениях
        if (_s.ToastsEnabled && Toast.Show(text, incident, userKey)) return;
        _balloonIncident = incident;
        _balloonShownAt = DateTime.Now;
        _tray.ShowBalloonTip(5000, "Remnawave", text, icon);
    }
}

// Есть ли у компьютера интернет: TCP к нескольким публичным адресам (без DNS)
static class Net
{
    public static async Task<bool> HasInternetAsync()
    {
        var targets = new[] { ("1.1.1.1", 443), ("8.8.8.8", 443), ("77.88.8.8", 443) };
        var tasks = targets.Select(async t =>
        {
            try
            {
                using var c = new System.Net.Sockets.TcpClient();
                using var cts = new CancellationTokenSource(3000);
                await c.ConnectAsync(t.Item1, t.Item2, cts.Token);
                return true;
            }
            catch { return false; }
        }).ToList();
        return (await Task.WhenAll(tasks)).Any(x => x);
    }
}

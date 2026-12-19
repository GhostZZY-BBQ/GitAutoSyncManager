using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using System.Text;
using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Models;
using GasM.Core.Net;
using GasM.Core.Update;
using GasM.Core.Upload;

// WPF/WinForms 双 SDK 隐式 using 并存，显式别名避免二义性
using MessageBox = System.Windows.MessageBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Button = System.Windows.Controls.Button;

namespace GasM.App;

/// <summary>
/// 主窗口：五页结构（工作台 / 仓库管理 / 同步历史 / 运行日志 / 设置）。
/// 全部数据来自真实 EngineHost（SyncEngine）、真实数据库历史、真实 JSONL 日志文件、
/// 真实 GitHub Release 接口与真实系统端口表，无任何模拟数据。
/// 引擎事件（StateChanged/HistoryLogged/SessionsChanged）经 Dispatcher 封送后刷新 UI 并镜像到 JSONL 日志。
/// </summary>
public partial class MainWindow : Window
{
    private readonly EngineHost _host;
    private readonly JsonLineLogger _logger;
    private readonly Dictionary<long, RepoRow> _rowsById = new();
    private readonly List<Bridge> _bridges = new();

    // ---------- 工作台 ----------
    private readonly ObservableCollection<HistoryRow> _dashRecentRows = new();

    // ---------- 同步历史（真实数据：数据库历史；仓库筛选 + beforeId 分页） ----------
    private const int HistoryPageSize = 200;
    private const int LogTailBytes = 128 * 1024;
    private const int LogTailLines = 120;
    private readonly ObservableCollection<HistoryRow> _historyRows = new();
    private long _historyBeforeId;
    private bool _historyHasMore;
    private volatile bool _historyRefreshScheduled;
    private long? _historyRepoFilter;
    private readonly List<long> _filterRepoIds = new();
    private bool _isReady;

    // ---------- 运行日志页（5 秒自动刷新） ----------
    private DispatcherTimer? _logTimer;

    // ---------- 上传（v2：推送的唯一出口；手动一键上传 + 定时上传） ----------
    private readonly UploadService _uploadService;
    private readonly UploadScheduler _uploadScheduler;

    /// <summary>工作台"定时/下次运行"时间文本的轻量定时刷新（15 秒；未推送计数不在此刷新，避免频繁调用 git）。</summary>
    private DispatcherTimer? _dashboardTimer;

    // ---------- 设置页：更新检查与端口检测 ----------
    private const string UpdateRepoOwner = "GhostZZY-BBQ";
    private const string UpdateRepoName = "GitAutoSyncManager";
    private static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly int[] CommonPorts = { 80, 443, 1433, 3306, 3389, 5432, 5173, 6379, 8000, 8080, 8443, 9000, 27017 };
    private readonly PortScanner _portScanner = new();
    private UpdateVersion _currentVersion;
    private string _currentVersionText = "v1.0.0";

    /// <summary>托盘"退出"时置 true，关窗才真正退出（默认关窗藏入托盘）。</summary>
    public bool AllowClose { get; set; }

    private sealed record Bridge(RepoSession Session, Action<RepoState> OnState, Action<HistoryEvent> OnHistory);

    public MainWindow(EngineHost host, JsonLineLogger logger, UploadService uploadService, UploadScheduler uploadScheduler)
    {
        InitializeComponent();
        _host = host;
        _logger = logger;
        _uploadService = uploadService;
        _uploadScheduler = uploadScheduler;

        _host.SessionsChanged += OnSessionsChanged;

        // 上传服务事件可能来自定时器线程池线程（定时上传），一律封送到 UI 线程
        _uploadService.HistoryLogged += OnUploadHistoryLogged;
        _uploadService.ProgressChanged += OnUploadProgress;

        try
        {
            AutostartCheck.IsChecked = AutostartRegistry.IsEnabledFor(Environment.ProcessPath ?? "");
        }
        catch (Exception ex)
        {
            LogWarn("读取开机启动状态失败", ex);
            AutostartCheck.IsChecked = false;
        }

        RebuildList();

        HistoryList.ItemsSource = _historyRows;
        DashRecentList.ItemsSource = _dashRecentRows;
        try
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            if (v != null)
            {
                _currentVersionText = $"v{v.Major}.{v.Minor}.{v.Build}";
                VersionText.Text = _currentVersionText;
                SetVersionText.Text = _currentVersionText;
                if (UpdateVersion.TryParse(v.ToString(3), out UpdateVersion parsed))
                    _currentVersion = parsed;
            }
        }
        catch { }
        SetDbPathText.Text = _host.DatabasePath;
        SetLogPathText.Text = _logger.CurrentFilePath;

        _isReady = true;
        RefreshDashboard();
        RefreshAheadCounts();
        RefreshUploadCard();

        // 工作台定时状态/下次运行文本随时间更新（仅当工作台可见时轻量刷新）
        _dashboardTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        _dashboardTimer.Tick += (_, _) =>
        {
            try { if (DashboardView.Visibility == Visibility.Visible) RefreshUploadCard(); }
            catch { /* 应用正在退出 */ }
        };
        _dashboardTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        StopLogAutoRefresh();
        try { _dashboardTimer?.Stop(); } catch { }
        base.OnClosed(e);
    }

    // ---------- 列表构建与事件桥接 ----------

    private void OnSessionsChanged()
    {
        try { Dispatcher.BeginInvoke(RebuildList); } catch { /* 应用正在退出 */ }
    }

    private void RebuildList()
    {
        DetachBridges();
        _rowsById.Clear();

        List<RepoInfo> repos;
        try { repos = _host.GetRepos().ToList(); }
        catch (Exception ex) { LogWarn("加载仓库列表失败", ex); return; }

        foreach (RepoInfo repo in repos)
        {
            var row = new RepoRow(_host, repo);
            _rowsById[repo.Id] = row;

            if (_host.Get(repo.Id) is { } session)
            {
                Action<RepoState> onState = _ => ScheduleRowRefresh(repo.Id);
                Action<HistoryEvent> onHistory = e => { LogHistoryEvent(repo.Name, e); ScheduleHistoryRefresh(); };
                session.StateChanged += onState;
                session.HistoryLogged += onHistory;
                _bridges.Add(new Bridge(session, onState, onHistory));
            }
        }

        RepoList.ItemsSource = _rowsById.Values.ToList();
        EmptyReposText.Visibility = repos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusBar();
        PopulateHistoryFilter();
        if (_isReady) RefreshDashboard();
        RefreshAheadCounts();
        ScheduleHistoryRefresh();
    }

    private void DetachBridges()
    {
        foreach (Bridge b in _bridges)
        {
            b.Session.StateChanged -= b.OnState;
            b.Session.HistoryLogged -= b.OnHistory;
        }
        _bridges.Clear();
    }

    private void ScheduleRowRefresh(long repoId)
    {
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_rowsById.TryGetValue(repoId, out RepoRow? row)) row.Refresh();
                UpdateStatusBar();
            });
        }
        catch { /* 应用正在退出 */ }
    }

    private void UpdateStatusBar()
    {
        int total = 0, watching = 0, paused = 0, abnormal = 0;
        foreach (RepoRow row in _rowsById.Values)
        {
            total++;
            RepoState s = row.State;
            if (s == RepoState.Watching) watching++;
            else if (s == RepoState.Paused) paused++;
            else if (s == RepoState.Conflict || s == RepoState.Error) abnormal++;
        }
        string logName = "";
        try { logName = Path.GetFileName(_logger.CurrentFilePath); } catch { }
        StatusBarText.Text = $"共 {total} 个仓库 · 监控中 {watching} · 已暂停 {paused} · 异常 {abnormal} · 日志: {logName}";
    }

    // ---------- 页面导航（五页） ----------

    private void OnNavDashboardChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(DashboardView);
        try { RefreshDashboard(); }
        catch (Exception ex) { LogWarn("刷新工作台失败", ex); }
    }

    private void OnNavReposChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(ReposView);
    }

    private void OnNavHistoryChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(HistoryView);
        PopulateHistoryFilter();
        RefreshHistory();
    }

    private void OnNavLogChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(LogView);
        RefreshLogTail();
        StartLogAutoRefresh();
    }

    private void OnNavSettingsChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(SettingsView);
        RefreshUploadSettingsCard();
    }

    /// <summary>显示指定页面并隐藏其余四页；离开日志页时停止其自动刷新。</summary>
    private void ShowPage(UIElement active)
    {
        DashboardView.Visibility = active == DashboardView ? Visibility.Visible : Visibility.Collapsed;
        ReposView.Visibility = active == ReposView ? Visibility.Visible : Visibility.Collapsed;
        HistoryView.Visibility = active == HistoryView ? Visibility.Visible : Visibility.Collapsed;
        LogView.Visibility = active == LogView ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = active == SettingsView ? Visibility.Visible : Visibility.Collapsed;
        if (active != LogView) StopLogAutoRefresh();
    }

    // ---------- 工作台 ----------

    private void RefreshDashboard()
    {
        int total = 0, watching = 0, paused = 0, abnormal = 0;
        foreach (RepoRow row in _rowsById.Values)
        {
            total++;
            RepoState s = row.State;
            if (s == RepoState.Watching) watching++;
            else if (s == RepoState.Paused) paused++;
            else if (s == RepoState.Conflict || s == RepoState.Error) abnormal++;
        }
        DashTotalText.Text = total.ToString();
        DashWatchingText.Text = watching.ToString();
        DashPausedText.Text = paused.ToString();
        DashAbnormalText.Text = abnormal.ToString();

        DashRepoList.ItemsSource = _rowsById.Values.ToList();

        _dashRecentRows.Clear();
        try
        {
            IReadOnlyList<HistoryEvent> recent = _host.GetHistory(null, 8, null);
            Dictionary<long, string> names = RepoNameMap();
            foreach (HistoryEvent ev in recent) _dashRecentRows.Add(ToRow(ev, names));
        }
        catch { /* 宿主已停止 */ }

        UpdateAheadTotal();
    }

    private void OnDashboardRefreshClick(object sender, RoutedEventArgs e)
    {
        try { RefreshDashboard(); }
        catch (Exception ex) { LogWarn("刷新工作台失败", ex); }
        RefreshAheadCounts();
    }

    private void UpdateAheadTotal()
    {
        int sum = 0;
        foreach (RepoRow row in _rowsById.Values)
            if (row.AheadCount is int n) sum += n;
        DashAheadText.Text = sum.ToString();
        UploadAheadText.Text = sum > 0 ? $"{sum} 个提交" : "无";
    }

    /// <summary>异步刷新全部仓库的未推送计数（本地 git 计算，不联网）；完成后更新统计卡。</summary>
    private async void RefreshAheadCounts()
    {
        try
        {
            List<RepoRow> rows = _rowsById.Values.ToList();
            foreach (RepoRow row in rows)
                await row.RefreshAheadAsync();
            UpdateAheadTotal();
        }
        catch { /* 宿主已停止 */ }
    }

    // ---------- 工具栏 ----------

    private async void OnAddRepoClick(object sender, RoutedEventArgs e)
    {
        var dlg = new AddRepoDialog { Owner = this };
        bool? ok = dlg.ShowDialog();
        if (ok != true || dlg.Result == null) return;

        RepoInfo repo = dlg.Result;
        try
        {
            await _host.AddRepoAsync(repo);
            _logger.Log("INFO", "添加仓库", new { repo.Name, repo.Path, repo.AutoCommit, repo.AutoPush });
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "添加仓库失败", new { repo.Path, error = ex.Message });
            MessageBox.Show(this, "添加仓库失败: " + ex.Message, "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAutostartClick(object sender, RoutedEventArgs e)
    {
        bool want = AutostartCheck.IsChecked == true;
        string exe = Environment.ProcessPath ?? "";
        try
        {
            if (want) AutostartRegistry.Enable(exe);
            else AutostartRegistry.Disable();
            _logger.Log("INFO", want ? "已启用开机启动" : "已禁用开机启动", new { exe });
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "设置开机启动失败", new { error = ex.Message });
            AutostartCheck.IsChecked = !want; // 回滚显示
            MessageBox.Show(this, "设置开机启动失败: " + ex.Message, "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- 每仓库操作 ----------

    private static RepoRow? RowOf(object sender) =>
        sender is FrameworkElement { DataContext: RepoRow row } ? row : null;

    private async void OnSyncNowClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        _logger.Log("INFO", "用户操作: 立即同步", new { row.Name, row.RepoId });
        try
        {
            await _host.SyncNowAsync(row.RepoId);
            await row.RefreshAheadAsync();
            UpdateAheadTotal();
        }
        catch (Exception ex) { _logger.Log("ERROR", "立即同步失败", new { row.Name, error = ex.Message }); }
    }

    private void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        bool toPause = row.State != RepoState.Paused;
        try
        {
            if (toPause) _host.Pause(row.RepoId);
            else _host.Resume(row.RepoId);
            _logger.Log("INFO", toPause ? "用户操作: 暂停" : "用户操作: 恢复", new { row.Name, row.RepoId });
        }
        catch (Exception ex) { LogWarn(toPause ? "暂停失败" : "恢复失败", ex); }
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        MessageBoxResult r = MessageBox.Show(this,
            $"移除仓库“{row.Name}”？\n（仅移除管理记录与历史，不会删除任何文件）",
            "Git Auto Sync Manager", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            await _host.RemoveRepoAsync(row.RepoId);
            _logger.Log("INFO", "移除仓库", new { row.Name, row.RepoId });
        }
        catch (Exception ex) { LogWarn("移除仓库失败", ex); }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = row.PathText, UseShellExecute = true });
        }
        catch (Exception ex) { LogWarn("打开目录失败", ex); }
    }

    private async void OnCheckboxClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.DataContext is not RepoRow row) return;
        bool autoCommit = cb.Name == "AutoCommitCheck" ? cb.IsChecked == true : row.AutoCommit;
        bool autoPush = cb.Name == "AutoPushCheck" ? cb.IsChecked == true : row.AutoPush;
        bool enabled = cb.Name == "EnabledCheck" ? cb.IsChecked == true : row.Enabled;
        try
        {
            await _host.UpdateRepoAsync(row.RepoId, autoCommit, autoPush, enabled);
            _logger.Log("INFO", "更新仓库设置", new { row.Name, autoCommit, autoPush, enabled });
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "更新仓库设置失败", new { row.Name, error = ex.Message });
            MessageBox.Show(this, "更新设置失败: " + ex.Message, "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- 上传（v2：推送的唯一出口；手动一键上传 / 定时上传） ----------

    /// <summary>一键上传全部：推送全部启用仓库的本地提交（单仓库失败不中断其余；上传中按钮禁用防连点）。</summary>
    private async void OnUploadAllClick(object sender, RoutedEventArgs e)
    {
        if (!UploadAllButton.IsEnabled) return;
        UploadAllButton.IsEnabled = false;
        UploadProgressText.Text = "正在开始上传…";
        _logger.Log("INFO", "用户操作: 一键上传", null);
        try
        {
            UploadSummary summary = await _uploadService.UploadAllAsync(UploadTrigger.Manual);
            UploadProgressText.Text = FormatUploadSummary(summary);
            _logger.Log("INFO", "一键上传完成", new
            {
                summary.Total,
                summary.Success,
                summary.Skipped,
                summary.Failed,
            });
        }
        catch (Exception ex)
        {
            UploadProgressText.Text = "上传失败：" + ex.Message;
            _logger.Log("ERROR", "一键上传失败", new { error = ex.Message });
        }
        finally
        {
            UploadAllButton.IsEnabled = true;
            try
            {
                RefreshDashboard();
                RefreshAheadCounts();
                RefreshUploadCard();
            }
            catch { /* 宿主已停止 */ }
        }
    }

    /// <summary>上传单个仓库（仓库管理页行按钮）。同仓库并发由服务守卫（占用时返回 Busy，不排队）。</summary>
    private async void OnUploadRepoClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        _logger.Log("INFO", "用户操作: 上传仓库", new { row.Name, row.RepoId });
        try
        {
            UploadRepoOutcome outcome = await _uploadService.UploadRepoAsync(row.RepoId, UploadTrigger.Manual);
            _logger.Log(outcome.Kind == UploadRepoKind.Success ? "INFO" : "WARN",
                $"上传结果: {outcome.Message}", new { row.RepoId, row.Name, kind = outcome.Kind.ToString() });
            try
            {
                await row.RefreshAheadAsync();
                RefreshDashboard();
                RefreshUploadCard();
            }
            catch { /* 宿主已停止 */ }
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "上传仓库失败", new { row.Name, error = ex.Message });
        }
    }

    /// <summary>工作台上传控制卡：待推数由 UpdateAheadTotal 维护；此处刷新定时状态/下次运行/上次上传（全部读持久化设置，无模拟数据）。</summary>
    private void RefreshUploadCard()
    {
        try
        {
            SettingsRepository settings = _host.Settings;

            bool scheduledEnabled = settings.Get("upload.scheduled.enabled", "false") == "true";
            if (!scheduledEnabled)
            {
                UploadScheduleText.Text = "未启用";
            }
            else
            {
                DateTime? next = _uploadScheduler.NextRun;
                string nextText = next is { } t ? $"下次 {t:MM-dd HH:mm}" : "下次 —";
                string? lastAt = settings.Get("upload.scheduled.last_run_at");
                string? lastResult = settings.Get("upload.scheduled.last_result");
                string lastText = lastAt is { } a && TryParseIsoDt(a, out DateTime lt)
                    ? $" · 上次 {lt.ToLocalTime():MM-dd HH:mm}（{lastResult ?? "—"}）"
                    : "";
                UploadScheduleText.Text = $"已启用 · {nextText}{lastText}";
            }

            string lastUpload = FormatLastUpload(settings);
            UploadLastRunText.Text = lastUpload;
            SettingsUploadLastText.Text = lastUpload;
        }
        catch (Exception ex) { LogWarn("刷新上传信息失败", ex); }
    }

    /// <summary>"上次上传"行（upload.last.*，手动/定时共用；未上传过返回占位文本）。</summary>
    private static string FormatLastUpload(SettingsRepository settings)
    {
        string? at = settings.Get("upload.last.at");
        if (at == null || !TryParseIsoDt(at, out DateTime t)) return "尚未上传";
        string trigger = settings.Get("upload.last.trigger", "manual") == "scheduled" ? "定时" : "手动";
        string result = settings.Get("upload.last.result") ?? "—";
        string? summary = settings.Get("upload.last.summary");
        string summaryText = string.IsNullOrEmpty(summary) ? "" : $"（{summary}）";
        return $"{trigger} · {t.ToLocalTime():MM-dd HH:mm:ss} · {result}{summaryText}";
    }

    private static string FormatUploadSummary(UploadSummary s)
    {
        if (s.Total == 0) return s.Outcomes.Count > 0 ? s.Outcomes[0].Message : "没有可上传的仓库";
        return $"上传完成：{s.Success} 成功 / {s.Skipped} 跳过 / {s.Failed} 失败";
    }

    /// <summary>上传服务历史事件：镜像到 JSONL 日志，并刷新工作台最近活动与同步历史。</summary>
    private void OnUploadHistoryLogged(HistoryEvent e)
    {
        string name = "";
        try { name = e.RepoId is long repoId ? _host.GetRepo(repoId)?.Name ?? "" : ""; } catch { }
        LogHistoryEvent(name, e);
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                try { ScheduleHistoryRefresh(); RefreshDashboard(); }
                catch { /* 应用正在退出 */ }
            });
        }
        catch { /* 应用正在退出 */ }
    }

    private void OnUploadProgress(string text)
    {
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                try { UploadProgressText.Text = text; }
                catch { /* 应用正在退出 */ }
            });
        }
        catch { /* 应用正在退出 */ }
    }

    // ---------- 设置页：上传（定时上传计划） ----------

    /// <summary>设置页上传卡：读取持久化设置并显示（计划 + 下次/上次运行，全部真实记录）。</summary>
    private void RefreshUploadSettingsCard()
    {
        try
        {
            SettingsRepository settings = _host.Settings;
            bool enabled = settings.Get("upload.scheduled.enabled", "false") == "true";
            string mode = settings.Get("upload.scheduled.mode", "daily") == "interval" ? "interval" : "daily";

            ScheduledEnabledCheck.IsChecked = enabled;
            UploadModeDailyCheck.IsChecked = mode == "daily";
            UploadModeIntervalCheck.IsChecked = mode == "interval";
            UploadTimeBox.Text = settings.Get("upload.scheduled.time", "08:00");
            UploadIntervalBox.Text = settings.Get("upload.scheduled.interval_minutes", "60");
            UpdateUploadModeVisibility();

            // 设置卡三字段：计划模式摘要 / 下次触发 / 上次定时运行结果（此前从未赋值，恒显"—"）
            UploadModeText.Text = enabled
                ? (mode == "daily"
                    ? $"每天 {settings.Get("upload.scheduled.time", "08:00")}"
                    : $"每 {settings.Get("upload.scheduled.interval_minutes", "60")} 分钟")
                : "未启用";
            DateTime? nextRun = _uploadScheduler?.NextRun;
            UploadNextRunText.Text = enabled && nextRun is DateTime nr
                ? $"下次触发：{nr:MM-dd HH:mm:ss}"
                : "—";
            string lastResult = settings.Get("upload.scheduled.last_result", "");
            if (lastResult == "") UploadSchedLastText.Text = "—";
            else if (TryParseIsoDt(settings.Get("upload.scheduled.last_run_at", ""), out DateTime lastDt))
                UploadSchedLastText.Text = $"{lastResult} · {lastDt:MM-dd HH:mm:ss}";
            else UploadSchedLastText.Text = lastResult;

            RefreshUploadCard();
        }
        catch (Exception ex) { LogWarn("读取上传设置失败", ex); }
    }

    private void OnUploadModeChanged(object sender, RoutedEventArgs e) => UpdateUploadModeVisibility();

    private void UpdateUploadModeVisibility()
    {
        if (UploadTimeRow == null || UploadIntervalRow == null) return; // InitializeComponent 期间可能触发
        bool daily = UploadModeDailyCheck.IsChecked == true;
        UploadTimeRow.Visibility = daily ? Visibility.Visible : Visibility.Collapsed;
        UploadIntervalRow.Visibility = daily ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>保存上传计划：校验 → 持久化 → 调度器立即重算（改计划立即生效）。</summary>
    private void OnUploadSettingsSaveClick(object sender, RoutedEventArgs e)
    {
        bool enabled = ScheduledEnabledCheck.IsChecked == true;
        bool daily = UploadModeDailyCheck.IsChecked == true;
        string time = UploadTimeBox.Text.Trim();
        string intervalText = UploadIntervalBox.Text.Trim();

        if (daily && !IsValidUploadTime(time))
        {
            MessageBox.Show(this, "请输入有效的时间（24 小时制 HH:mm，00:00-23:59）",
                "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!daily && (!int.TryParse(intervalText, out int minutes) || minutes < 1 || minutes > 1440))
        {
            MessageBox.Show(this, "请输入有效的间隔（1-1440 分钟）",
                "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            SettingsRepository settings = _host.Settings;
            settings.Set("upload.scheduled.enabled", enabled ? "true" : "false");
            settings.Set("upload.scheduled.mode", daily ? "daily" : "interval");
            if (daily) settings.Set("upload.scheduled.time", time);
            else settings.Set("upload.scheduled.interval_minutes", intervalText);

            _uploadScheduler.ApplySettings(); // 改计划立即重算下次触发
            _logger.Log("INFO", "保存上传计划设置", new
            {
                enabled,
                mode = daily ? "daily" : "interval",
                time,
                intervalMinutes = intervalText,
                nextRun = _uploadScheduler.NextRun?.ToString("O"),
            });
            RefreshUploadSettingsCard();
        }
        catch (Exception ex)
        {
            LogWarn("保存上传计划设置失败", ex);
            MessageBox.Show(this, "保存失败: " + ex.Message, "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>恢复默认：定时上传关闭 · 每天 08:00 · 间隔 60 分钟。</summary>
    private void OnUploadSettingsResetClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult r = MessageBox.Show(this,
            "恢复上传计划为默认设置？\n（定时上传关闭 · 每天 08:00 · 间隔 60 分钟）",
            "Git Auto Sync Manager", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            SettingsRepository settings = _host.Settings;
            settings.Set("upload.scheduled.enabled", "false");
            settings.Set("upload.scheduled.mode", "daily");
            settings.Set("upload.scheduled.time", "08:00");
            settings.Set("upload.scheduled.interval_minutes", "60");
            _uploadScheduler.ApplySettings();
            _logger.Log("INFO", "上传计划设置已恢复默认");
            RefreshUploadSettingsCard();
        }
        catch (Exception ex) { LogWarn("恢复上传计划默认失败", ex); }
    }

    /// <summary>校验 HH:mm（手动解析，与 UploadScheduler.ReadTime 同逻辑；解析失败由调度器回退 08:00，此处直接拒绝保存）。</summary>
    private static bool IsValidUploadTime(string raw)
    {
        int idx = raw.IndexOf(':');
        return idx > 0
            && int.TryParse(raw.AsSpan(0, idx), NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            && int.TryParse(raw.AsSpan(idx + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int m)
            && h is >= 0 and <= 23 && m is >= 0 and <= 59;
    }

    private static bool TryParseIsoDt(string raw, out DateTime value) =>
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);

    // ---------- 同步历史页 ----------

    /// <summary>重建仓库筛选下拉（"全部仓库" + 各仓库名）；尽量保留当前筛选，仓库已删除时回到"全部"。</summary>
    private void PopulateHistoryFilter()
    {
        long? keep = _historyRepoFilter;
        HistoryRepoFilter.Items.Clear();
        HistoryRepoFilter.Items.Add("全部仓库");
        _filterRepoIds.Clear();
        try
        {
            foreach (RepoInfo repo in _host.GetRepos())
            {
                _filterRepoIds.Add(repo.Id);
                HistoryRepoFilter.Items.Add(repo.Name);
            }
        }
        catch { /* 宿主已停止 */ }

        int index = 0;
        if (keep is long id)
        {
            int pos = _filterRepoIds.IndexOf(id);
            if (pos >= 0) index = pos + 1;
            else _historyRepoFilter = null; // 原筛选仓库已被移除
        }
        HistoryRepoFilter.SelectedIndex = index; // 触发 SelectionChanged 同步筛选并刷新
    }

    private void OnHistoryFilterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        int idx = HistoryRepoFilter.SelectedIndex;
        _historyRepoFilter = idx > 0 && idx - 1 < _filterRepoIds.Count ? _filterRepoIds[idx - 1] : null;
        RefreshHistory();
    }

    private void OnHistoryRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshHistory();
    }

    private void OnLoadMoreClick(object sender, RoutedEventArgs e)
    {
        try { LoadHistoryPage(); }
        catch (Exception ex) { LogWarn("加载同步历史失败", ex); }
    }

    /// <summary>历史事件新增时合并调度刷新（仅刷新当前可见的页面，避免后台页面抖动）。</summary>
    private void ScheduleHistoryRefresh()
    {
        if (_historyRefreshScheduled) return;
        _historyRefreshScheduled = true;
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                _historyRefreshScheduled = false;
                try
                {
                    if (DashboardView.Visibility == Visibility.Visible) RefreshDashboard();
                    if (HistoryView.Visibility == Visibility.Visible) RefreshHistory();
                    if (LogView.Visibility == Visibility.Visible) RefreshLogTail();
                }
                catch { /* 应用正在退出 */ }
            }, DispatcherPriority.Background);
        }
        catch { _historyRefreshScheduled = false; }
    }

    private void RefreshHistory()
    {
        _historyRows.Clear();
        _historyBeforeId = 0;
        try { LoadHistoryPage(); }
        catch (Exception ex) { LogWarn("加载同步历史失败", ex); }
        EmptyHistoryText.Visibility = _historyRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>加载下一页历史（beforeId 分页，沿用 HistoryRepository.Query 真实查询与仓库筛选）。</summary>
    private void LoadHistoryPage()
    {
        IReadOnlyList<HistoryEvent> events = _host.GetHistory(_historyRepoFilter, HistoryPageSize,
            _historyBeforeId == 0 ? null : _historyBeforeId);
        Dictionary<long, string> names = RepoNameMap();
        foreach (HistoryEvent ev in events) _historyRows.Add(ToRow(ev, names));
        _historyHasMore = events.Count >= HistoryPageSize;
        if (_historyRows.Count > 0) _historyBeforeId = _historyRows[_historyRows.Count - 1].Id;
        LoadMorePanel.Visibility = _historyHasMore ? Visibility.Visible : Visibility.Collapsed;
    }

    private Dictionary<long, string> RepoNameMap()
    {
        var map = new Dictionary<long, string>();
        try
        {
            foreach (RepoInfo repo in _host.GetRepos()) map[repo.Id] = repo.Name;
        }
        catch { /* 宿主停止后不再映射仓库名 */ }
        return map;
    }

    private static HistoryRow ToRow(HistoryEvent e, IReadOnlyDictionary<long, string> names)
    {
        (System.Windows.Media.Brush text, System.Windows.Media.Brush bg) = HistoryRow.KindColors(e.Kind);
        return new HistoryRow
        {
            Id = e.Id,
            TimeText = e.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            RepoName = e.RepoId is long rid && names.TryGetValue(rid, out string? n) ? n : "—",
            KindText = HistoryRow.KindLabel(e.Kind),
            Message = e.Message,
            Detail = e.Detail,
            KindBrush = text,
            KindBackground = bg,
        };
    }

    // ---------- 运行日志页 ----------

    private void OnLogRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshLogTail();
    }

    private void OnOpenLogDirectoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = _logger.CurrentFilePath;
            string dir = Path.GetDirectoryName(path) ?? "";
            if (dir.Length == 0)
                dir = AppPaths.GetLogDirectory(AppPaths.GetBaseDirectory());
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex) { LogWarn("打开日志目录失败", ex); }
    }

    private void StartLogAutoRefresh()
    {
        if (_logTimer != null) return;
        _logTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _logTimer.Tick += (_, _) => { try { RefreshLogTail(); } catch { /* 应用正在退出 */ } };
        _logTimer.Start();
    }

    private void StopLogAutoRefresh()
    {
        if (_logTimer == null) return;
        _logTimer.Stop();
        _logTimer = null;
    }

    private void RefreshLogTail()
    {
        try
        {
            string path = _logger.CurrentFilePath;
            LogFilePathText.Text = path;
            LogBox.Text = File.Exists(path) ? ReadTail(path, LogTailBytes, LogTailLines) : "（日志文件尚未生成）";
            LogBox.ScrollToEnd();
        }
        catch (Exception ex) { LogWarn("读取运行日志失败", ex); }
    }

    /// <summary>读取日志文件尾部（最多 maxBytes 字节、maxLines 行；共享读，不干扰写入方）。</summary>
    private static string ReadTail(string path, int maxBytes, int maxLines)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, new UTF8Encoding(false));
        string content = reader.ReadToEnd();
        if (start > 0)
        {
            int nl = content.IndexOf('\n');
            if (nl >= 0) content = content[(nl + 1)..]; // 丢弃可能被截断的首行
        }
        List<string> lines = [];
        foreach (string raw in content.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length > 0) lines.Add(line);
        }
        if (lines.Count > maxLines) lines = lines[^maxLines..];
        return string.Join(Environment.NewLine, lines);
    }

    // ---------- 设置页：检查更新 ----------

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        SetUpdateButton.IsEnabled = false;
        SetViewReleaseButton.Visibility = Visibility.Collapsed;
        SetDownloadButton.Visibility = Visibility.Collapsed;
        SetUpdateResultText.Text = "正在检查更新…";
        try
        {
            using var checker = new GitHubUpdateChecker(UpdateRepoOwner, UpdateRepoName, timeout: UpdateCheckTimeout);
            UpdateCheckResult result = await checker.CheckLatestAsync();
            _logger.Log("INFO", "检查更新完成", new
            {
                outcome = result.Outcome.ToString(),
                latestTag = result.Release?.TagName,
                detail = result.ErrorDetail,
            });
            RenderUpdateResult(result);
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "检查更新失败", new { error = ex.Message });
            SetUpdateResultText.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            SetUpdateButton.IsEnabled = true;
        }
    }

    private void RenderUpdateResult(UpdateCheckResult result)
    {
        switch (result.Outcome)
        {
            case UpdateCheckOutcome.Success when result.Release is { } release:
                string latest = FormatVersion(release.Version);
                string published = release.PublishedAt is { } t
                    ? $"，发布于 {t.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : "";
                if (result.IsUpdateAvailable(_currentVersion))
                {
                    SetUpdateResultText.Text =
                        $"发现新版本 {latest}（当前 {_currentVersionText}）{published}。" +
                        (release.Prerelease ? "（预发布版本）" : "");
                    if (!string.IsNullOrWhiteSpace(release.HtmlUrl))
                    {
                        SetViewReleaseButton.Tag = release.HtmlUrl;
                        SetViewReleaseButton.Visibility = Visibility.Visible;
                    }
                    if (!string.IsNullOrWhiteSpace(release.DownloadAssetUrl))
                    {
                        SetDownloadButton.Tag = release.DownloadAssetUrl;
                        SetDownloadButton.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    SetUpdateResultText.Text = $"已是最新版本（最新发布 {latest}）{published}";
                }
                break;
            case UpdateCheckOutcome.NotFound:
                SetUpdateResultText.Text = "更新仓库存在，但尚未发布任何 Release";
                break;
            case UpdateCheckOutcome.NetworkError:
                SetUpdateResultText.Text = "无法连接更新源（网络异常）：" + result.ErrorDetail;
                break;
            default:
                SetUpdateResultText.Text = "更新源响应异常：" + result.ErrorDetail;
                break;
        }
    }

    private void OnOpenUpdateLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string url || string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex) { LogWarn("打开链接失败", ex); }
    }

    private static string FormatVersion(UpdateVersion v) =>
        v.Prerelease is string pre ? $"v{v.Major}.{v.Minor}.{v.Patch}-{pre}" : $"v{v.Major}.{v.Minor}.{v.Patch}";

    // ---------- 设置页：端口检测（只读，绝不结束进程） ----------

    private void OnDetectPortClick(object sender, RoutedEventArgs e)
    {
        string text = PortInput.Text.Trim();
        if (!int.TryParse(text, out int port) || port < 1 || port > 65535)
        {
            PortResultText.Text = "端口号无效：请输入 1–65535 之间的整数";
            return;
        }
        try
        {
            IReadOnlyList<PortListenerInfo> listeners = _portScanner.FindByPort(port);
            if (listeners.Count == 0)
            {
                PortResultText.Text = $"端口 {port} 空闲（无 TCP/UDP 进程监听）";
            }
            else
            {
                var lines = listeners.Select(l =>
                    $"{l.Protocol} {l.LocalAddress}:{l.Port} — {DescribeOwner(l)}");
                PortResultText.Text = $"端口 {port} 被占用：\n" + string.Join("\n", lines);
            }
            _logger.Log("INFO", "端口检测", new { port, listeners = listeners.Count });
        }
        catch (Exception ex)
        {
            LogWarn("端口检测失败", ex);
            PortResultText.Text = "检测失败：" + ex.Message;
        }
    }

    private void OnScanCommonPortsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var common = new HashSet<int>(CommonPorts);
            List<PortListenerInfo> hits = _portScanner.GetListeners()
                .Where(l => common.Contains(l.Port))
                .ToList();
            if (hits.Count == 0)
            {
                PortScanResultText.Text = "常用端口均空闲：" + string.Join(", ", CommonPorts);
            }
            else
            {
                var lines = hits.Select(l =>
                    $"端口 {l.Port,5} · {l.Protocol} · {l.LocalAddress} → {DescribeOwner(l)}");
                PortScanResultText.Text = string.Join(Environment.NewLine, lines);
            }
            _logger.Log("INFO", "常用端口扫描", new { occupied = hits.Count });
        }
        catch (Exception ex)
        {
            LogWarn("端口扫描失败", ex);
            PortScanResultText.Text = "扫描失败：" + ex.Message;
        }
    }

    private static string DescribeOwner(PortListenerInfo l) =>
        l.ProcessId is int pid ? $"PID {pid}（{l.ProcessName ?? "未知进程"}）" : "PID 未知";

    // ---------- 日志 ----------

    private void LogHistoryEvent(string repoName, HistoryEvent e)
    {
        try
        {
            _logger.Log("INFO", $"[{repoName}] {e.Kind}: {e.Message}",
                new { repo = repoName, kind = e.Kind.ToString(), detail = e.Detail });
        }
        catch { }
    }

    private void LogWarn(string message, Exception ex)
    {
        try { _logger.Log("WARN", message, new { error = ex.Message }); } catch { }
    }
}
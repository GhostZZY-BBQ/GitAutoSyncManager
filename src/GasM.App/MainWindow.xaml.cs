using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using System.Text;
using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Git;
using GasM.Core.Localization;
using GasM.Core.Models;
using GasM.Core.Net;
using GasM.Core.Update;
using GasM.Core.Upload;

// WPF/WinForms 双 SDK 隐式 using 并存，显式别名避免二义性
using MessageBox = System.Windows.MessageBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Button = System.Windows.Controls.Button;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace GasM.App;

/// <summary>
/// 主窗口：六页结构（工作台 / 仓库管理 / 文件变更 / 同步历史 / 运行日志 / 设置）。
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
    /// <summary>代码隐藏设置的界面文本（键 + 参数）：语言切换时统一按当前语言重算。</summary>
    private readonly Dictionary<System.Windows.Controls.TextBlock, (string Key, object?[] Args)> _localizedTexts = new();
    /// <summary>来自 Core 的运行时原始消息：语言切换时经统一翻译器重新呈现。</summary>
    private readonly Dictionary<System.Windows.Controls.TextBlock, string> _runtimeTexts = new();
    /// <summary>结果为动态组合文本（含本地化片段）：语言切换时重新计算。</summary>
    private readonly Dictionary<System.Windows.Controls.TextBlock, Func<string>> _dynamicTexts = new();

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

    // ---------- 文件变更页（v1.1.0：查看未提交变更；勾选文件后仅上传选中文件） ----------
    private readonly SelectiveUploadService _selectiveUpload;
    private readonly ObservableCollection<FileChangeRow> _fileChangeRows = new();
    private readonly List<long> _fileChangesRepoIds = new();
    private long? _fileChangesRepoId;
    private int _fileChangesLoadToken; // 快速切换仓库或重复加载时丢弃过期结果

    /// <summary>工作台"定时/下次运行"时间文本的轻量定时刷新（15 秒；未推送计数不在此刷新，避免频繁调用 git）。</summary>
    private DispatcherTimer? _dashboardTimer;

    // ---------- 设置页：更新检查与端口检测 ----------
    private const string UpdateRepoOwner = "GhostZZY-BBQ";
    private const string UpdateRepoName = "GitAutoSyncManager";
    private static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly int[] CommonPorts = { 80, 443, 1433, 3306, 3389, 5432, 5173, 6379, 8000, 8080, 8443, 9000, 27017 };
    private readonly PortScanner _portScanner = new();
    private UpdateVersion _currentVersion;
    private string _currentVersionText = "v1.1.0";

    // ---------- 设置页：更新流程（检查→下载→校验→安装）与自动检查调度 ----------
    private UpdateManager? _updateManager;
    private DispatcherTimer? _updateAutoTimer;
    private UpdateReleaseInfo? _pendingRelease;
    private string? _downloadedFilePath;
    private bool _installIsHandoff; // true：下载的是 EXE/MSI，"安装"按钮移交用户运行安装程序
    private UpdateCheckResult? _lastUpdateCheckResult;
    private bool _hasUpdateCheckResult;
    private UpdateDownloadResult? _lastDownloadResult;
    private UpdateReleaseInfo? _lastDownloadRelease;
    private UpdateInstallResult? _lastInstallResult;

    /// <summary>更新安装等流程请求真正退出应用；由 App 的统一退出入口处理。</summary>
    public event Action? ExitRequested;

    private sealed record Bridge(RepoSession Session, Action<RepoState> OnState, Action<HistoryEvent> OnHistory);

    public MainWindow(EngineHost host, JsonLineLogger logger, UploadService uploadService, UploadScheduler uploadScheduler)
    {
        InitializeComponent();
        L10n.LanguageChanged += OnLanguageChanged;
        _host = host;
        _logger = logger;
        _uploadService = uploadService;
        _uploadScheduler = uploadScheduler;

        // 文件变更页（v1.1.0）：选择性上传服务；与一键上传/自动扫描共用 UploadService 的仓库级锁与全局守卫
        _selectiveUpload = new SelectiveUploadService(host, uploadService, logger);
        _selectiveUpload.HistoryLogged += OnUploadHistoryLogged;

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
        SelectLanguageItem(L10n.Current);

        _isReady = true;
        RefreshDashboard();
        RefreshAheadCounts();
        RefreshUploadCard();

        // 更新流程：管理器 + 自动检查调度（10 分钟轮询到期判定；间隔未到不发请求，避免每次启动重复请求更新源）
        string appDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppPaths.GetBaseDirectory();
        _updateManager = new UpdateManager(_host.Settings, UpdateRepoOwner, UpdateRepoName, appDir,
            updatesDirectory: AppPaths.GetUpdateDirectory(),
            timeout: UpdateCheckTimeout,
            requestShutdown: RequestShutdownForUpdate);
        RefreshUpdateSettingsUi();
        _updateAutoTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(10),
        };
        _updateAutoTimer.Tick += async (_, _) =>
        {
            try { await RunAutoCheckAsync(); }
            catch (Exception ex) { LogWarn("自动检查更新失败", ex); }
        };
        _updateAutoTimer.Start();
        _ = RunStartupAutoCheckAsync(); // 启动即评估一次是否到期（尊重间隔）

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
        ExitRequested = null;
        L10n.LanguageChanged -= OnLanguageChanged;
        StopLogAutoRefresh();
        try { _dashboardTimer?.Stop(); } catch { }
        try { _updateAutoTimer?.Stop(); } catch { }
        try { _selectiveUpload.Dispose(); } catch { } // 取消进行中的选择性上传并释放资源
        base.OnClosed(e);
    }

    // ---------- 语言切换（即时生效，无需重启） ----------

    /// <summary>把指定语言代码选中到设置页语言下拉（不匹配时回退第一项=简体中文）。</summary>
    private void SelectLanguageItem(string code)
    {
        foreach (object item in LanguageBox.Items)
        {
            if (item is ComboBoxItem ci && ci.Tag as string == code)
            {
                if (!ReferenceEquals(LanguageBox.SelectedItem, ci)) LanguageBox.SelectedItem = ci;
                return;
            }
        }
        if (LanguageBox.SelectedIndex != 0) LanguageBox.SelectedIndex = 0;
    }

    private void OnLanguageSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        if (LanguageBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        try
        {
            string applied = L10n.SaveToSettings(_host.Settings, tag);
            SelectLanguageItem(applied);
        }
        catch (Exception ex)
        {
            LogWarn("保存界面语言失败", ex);
            SelectLanguageItem(L10n.Current);
        }
    }

    /// <summary>语言实际切换后：重算代码隐藏设置的全部动态文本（XAML 绑定由 L10n.Instance 自动刷新）。</summary>
    private void OnLanguageChanged()
    {
        if (!_isReady) return;
        try
        {
            SelectLanguageItem(L10n.Current);
            foreach (var (tb, entry) in _localizedTexts)
                tb.Text = L10n.F(entry.Key, entry.Args);
            foreach (var (tb, raw) in _runtimeTexts)
                tb.Text = L10n.Runtime(raw);
            foreach (var (tb, build) in _dynamicTexts)
                tb.Text = build();
            foreach (RepoRow row in _rowsById.Values) row.RefreshLanguage();
            UpdateStatusBar();
            UpdateAheadTotal();
            RefreshDashboard();
            RefreshUploadCard();
            RefreshUploadSettingsCard();
            RefreshUpdateSettingsUi();
            RefreshUpdateLastCheckText();
            if (_hasUpdateCheckResult && _lastUpdateCheckResult != null) RenderUpdateResult(_lastUpdateCheckResult);
            if (_lastDownloadRelease != null && _lastDownloadResult != null) RenderDownloadResult(_lastDownloadRelease, _lastDownloadResult);
            if (_lastInstallResult != null && UpdateDownloadStatusText.Visibility == Visibility.Visible)
                UpdateDownloadStatusText.Text = L10n.Runtime(_lastInstallResult.Message ?? L10n.T("Update_InstallSubmitted"));
            PopulateHistoryFilter();
            RefreshHistory();
            if (LogView.Visibility == Visibility.Visible) RefreshLogTail();
            PopulateFileChangesFilter();
            if (FileChangesView.Visibility == Visibility.Visible) RefreshFileChanges();
        }
        catch { /* 应用正在退出或宿主已停止：忽略刷新失败 */ }
    }

    /// <summary>按本地化键设置界面文本并登记；语言切换时自动以当前语言重算。</summary>
    private void SetText(System.Windows.Controls.TextBlock tb, string key, params object?[] args)
    {
        _runtimeTexts.Remove(tb);
        _dynamicTexts.Remove(tb);
        _localizedTexts[tb] = (key, args);
        tb.Text = L10n.F(key, args);
    }

    /// <summary>显示 Core 运行时消息（按当前语言经统一翻译器呈现），语言切换时自动重译。</summary>
    private void SetRuntimeText(System.Windows.Controls.TextBlock tb, string rawMessage)
    {
        _localizedTexts.Remove(tb);
        _dynamicTexts.Remove(tb);
        _runtimeTexts[tb] = rawMessage;
        tb.Text = L10n.Runtime(rawMessage);
    }

    /// <summary>设置动态组合文本（含本地化片段）；语言切换时重新调用构建器。</summary>
    private void SetDynamicText(System.Windows.Controls.TextBlock tb, Func<string> build)
    {
        _localizedTexts.Remove(tb);
        _runtimeTexts.Remove(tb);
        _dynamicTexts[tb] = build;
        tb.Text = build();
    }

    /// <summary>按本地化键设置任意文本控件（下拉项/按钮/字符串输出）。</summary>
    private static string Loc(string key, params object?[] args) => L10n.F(key, args);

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
        PopulateFileChangesFilter();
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
        StatusBarText.Text = L10n.F("Status_Bar", total, watching, paused, abnormal, logName);
    }

    // ---------- 页面导航（六页） ----------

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

    private void OnNavFileChangesChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ShowPage(FileChangesView);
        PopulateFileChangesFilter();
        RefreshFileChanges();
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

    /// <summary>显示指定页面并隐藏其余五页；离开日志页时停止其自动刷新。</summary>
    private void ShowPage(UIElement active)
    {
        DashboardView.Visibility = active == DashboardView ? Visibility.Visible : Visibility.Collapsed;
        ReposView.Visibility = active == ReposView ? Visibility.Visible : Visibility.Collapsed;
        FileChangesView.Visibility = active == FileChangesView ? Visibility.Visible : Visibility.Collapsed;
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
        UploadAheadText.Text = sum > 0 ? L10n.F("Upload_AheadCount", sum) : L10n.T("Upload_AheadNone");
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
            await RefreshFileChangesPendingCount();
        }
        catch { /* 宿主已停止 */ }
    }

    // ---------- 工具栏 ----------

    private void OnAddRepoClick(object sender, RoutedEventArgs e)
    {
        var dlg = new AddRepoDialog(AddRepoFromDialogAsync) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        // 对话框内已等待 EngineHost.AddRepoAsync 完成；关闭后立即重建列表，保证新仓库可见。
        RebuildList();
    }

    /// <summary>对话框提交回调：真实校验/添加/启动 engine 与日志均由主窗口处理，异常交回对话框保留输入并展示。</summary>
    private async Task AddRepoFromDialogAsync(RepoInfo repo)
    {
        try
        {
            await _host.AddRepoAsync(repo);
            _logger.Log("INFO", "添加仓库", new { repo.Name, repo.Path });
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "添加仓库失败", new { repo.Path, error = ex.Message });
            throw;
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
            MessageBox.Show(this, L10n.F("Autostart_Failed", ex.Message), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- 每仓库操作 ----------

    private static RepoRow? RowOf(object sender) =>
        sender is FrameworkElement { DataContext: RepoRow row } ? row : null;

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        MessageBoxResult r = MessageBox.Show(this,
            L10n.F("RemoveRepo_Confirm", row.Name),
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
        if (row == null)
        {
            try { _logger.Log("WARN", "打开仓库目录失败：未选择仓库"); } catch { }
            MessageBox.Show(this, L10n.T("Repo_OpenNoSelection"), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        OpenDirectoryInExplorer(row.PathText, "repo");
    }

    private void OnGitignoreOptimizeClick(object sender, RoutedEventArgs e)
    {
        RepoRow? row = RowOf(sender);
        if (row == null) return;
        try
        {
            var dlg = new GitignoreOptimizeDialog(row.PathText) { Owner = this };
            dlg.ShowDialog();
        }
        catch (Exception ex) { LogWarn("Gitignore 优化失败", ex); }
    }

    private async void OnCheckboxClick(object sender, RoutedEventArgs e)
    {
        // v3：每仓库只剩「启用」开关（自动提交/自动推送已并入统一上传流程，由全局自动扫描或一键上传触发）
        if (sender is not CheckBox cb || cb.Name != "EnabledCheck" || cb.DataContext is not RepoRow row) return;
        bool enabled = cb.IsChecked == true;
        try
        {
            await _host.UpdateRepoAsync(row.RepoId, enabled);
            _logger.Log("INFO", "更新仓库设置", new { row.Name, enabled });
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "更新仓库设置失败", new { row.Name, error = ex.Message });
            MessageBox.Show(this, L10n.F("UpdateRepo_Failed", ex.Message), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- 上传（v3：统一流程——扫描→安全检查→自动提交→推送；一键上传 / 自动扫描上传） ----------

    /// <summary>一键上传全部：立即扫描全部启用仓库（有变化自动提交并推送；单仓库失败不中断其余；上传中按钮禁用防连点）。</summary>
    private async void OnUploadAllClick(object sender, RoutedEventArgs e)
    {
        if (!UploadAllButton.IsEnabled) return;
        UploadAllButton.IsEnabled = false;
        SetText(UploadProgressText, "Upload_Starting");
        _logger.Log("INFO", "用户操作: 一键上传", null);
        try
        {
            UploadSummary summary = await _uploadService.UploadAllAsync(UploadTrigger.Manual);
            ShowUploadSummary(summary);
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
            SetText(UploadProgressText, "Upload_FailedWith", ex.Message);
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

    /// <summary>工作台上传控制卡：待推数由 UpdateAheadTotal 维护；此处刷新自动扫描状态/下次扫描/上次上传（全部读持久化设置，无模拟数据）。</summary>
    private void RefreshUploadCard()
    {
        try
        {
            SettingsRepository settings = _host.Settings;

            bool scheduledEnabled = settings.Get("upload.scheduled.enabled", "false") == "true";
            // 同步工作台扫描开关状态（先比较再赋值，避免与 OnDashScanClick 形成反馈环）
            if (DashScanCheck.IsChecked != scheduledEnabled) DashScanCheck.IsChecked = scheduledEnabled;
            if (!scheduledEnabled)
            {
                UploadScheduleText.Text = L10n.T("Upload_SchedulePaused");
            }
            else
            {
                int minutes = ReadIntervalMinutes(settings);
                DateTime? next = _uploadScheduler.NextRun;
                UploadScheduleText.Text = next is { } t
                    ? L10n.F("Upload_ScheduleEvery", minutes, t.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
                    : L10n.F("Upload_ScheduleEveryNoNext", minutes);
            }

            string lastUpload = FormatLastUpload(settings);
            UploadLastRunText.Text = lastUpload;
            SettingsUploadLastText.Text = lastUpload;
        }
        catch (Exception ex) { LogWarn("刷新上传信息失败", ex); }
    }

    /// <summary>工作台扫描开关：勾选=恢复自动扫描，取消=暂停（持久化 + 调度器立即重算；用户启停属有意义事件，记日志）。</summary>
    private void OnDashScanClick(object sender, RoutedEventArgs e)
    {
        bool enabled = DashScanCheck.IsChecked == true;
        try
        {
            SettingsRepository settings = _host.Settings;
            settings.Set("upload.scheduled.enabled", enabled ? "true" : "false");
            _uploadScheduler.ApplySettings();
            _logger.Log("INFO", enabled ? "用户操作: 开启自动扫描" : "用户操作: 暂停自动扫描", new
            {
                intervalMinutes = ReadIntervalMinutes(settings),
                nextRun = _uploadScheduler.NextRun?.ToString("O"),
            });
            RefreshUploadSettingsCard();
        }
        catch (Exception ex)
        {
            LogWarn("切换自动扫描失败", ex);
            try { DashScanCheck.IsChecked = !enabled; } catch { /* 回滚显示失败忽略 */ } // 回滚显示
        }
    }

    /// <summary>读取持久化间隔分钟数（非法/缺失回退 60，与调度器 ReadIntervalMinutes 同语义）。</summary>
    private static int ReadIntervalMinutes(SettingsRepository settings)
    {
        string raw = settings.Get("upload.scheduled.interval_minutes", "60") ?? "60";
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 1440
            ? n : 60;
    }

    /// <summary>"上次上传"行（upload.last.*，手动/定时共用；未上传过返回占位文本）。</summary>
    private static string FormatLastUpload(SettingsRepository settings)
    {
        string? at = settings.Get("upload.last.at");
        if (at == null || !TryParseIsoDt(at, out DateTime t)) return L10n.T("Upload_LastNever");
        string trigger = settings.Get("upload.last.trigger", "manual") == "scheduled"
            ? L10n.T("Upload_TriggerScheduled") : L10n.T("Upload_TriggerManual");
        string result = L10n.Runtime(settings.Get("upload.last.result") ?? "—");
        string? summary = settings.Get("upload.last.summary");
        string summaryText = string.IsNullOrEmpty(summary) ? "" : L10n.F("Upload_SummaryParen", L10n.Runtime(summary));
        return L10n.F("Upload_LastLine", trigger, t.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture), result, summaryText);
    }

    private void ShowUploadSummary(UploadSummary s)
    {
        if (s.Total == 0)
        {
            SetRuntimeText(UploadProgressText, s.Outcomes.Count > 0 ? s.Outcomes[0].Message : L10n.T("Upload_SummaryZero"));
            return;
        }
        SetText(UploadProgressText, "Upload_SummaryDone", s.Success, s.Skipped, s.Failed);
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
                try { SetRuntimeText(UploadProgressText, text); }
                catch { /* 应用正在退出 */ }
            });
        }
        catch { /* 应用正在退出 */ }
    }

    // ---------- 设置页：上传（自动扫描计划：开关 + 间隔） ----------

    /// <summary>设置页上传卡：读取持久化设置并显示（开关 + 间隔 + 当前状态 + 下次扫描 + 上次扫描结果，全部真实记录）。</summary>
    private void RefreshUploadSettingsCard()
    {
        try
        {
            SettingsRepository settings = _host.Settings;
            bool enabled = settings.Get("upload.scheduled.enabled", "false") == "true";
            int minutes = ReadIntervalMinutes(settings);

            ScheduledEnabledCheck.IsChecked = enabled;
            SelectIntervalItem(minutes);

            // 当前状态：每 N 分钟自动扫描 / 未启用
            UploadModeText.Text = enabled ? L10n.F("Upload_ModeEvery", minutes) : L10n.T("Upload_ModeDisabled");
            DateTime? nextRun = _uploadScheduler?.NextRun;
            UploadNextRunText.Text = enabled && nextRun is DateTime nr
                ? L10n.F("Upload_NextScanAt", nr.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                : "—";
            string lastResult = settings.Get("upload.scheduled.last_result", "");
            if (lastResult == "") UploadSchedLastText.Text = "—";
            else if (TryParseIsoDt(settings.Get("upload.scheduled.last_run_at", ""), out DateTime lastDt))
                UploadSchedLastText.Text = $"{L10n.Runtime(lastResult)} · {lastDt.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}";
            else UploadSchedLastText.Text = L10n.Runtime(lastResult);

            RefreshUploadCard();
        }
        catch (Exception ex) { LogWarn("读取上传设置失败", ex); }
    }

    /// <summary>按分钟数选中间隔项；不在选项内（旧库异常值）回退选中 60，不强制写回设置。</summary>
    private void SelectIntervalItem(int minutes)
    {
        ComboBoxItem? target = null;
        foreach (object item in UploadIntervalBox.Items)
            if (item is ComboBoxItem ci && ci.Tag as string is string tag
                && int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v == minutes)
            { target = ci; break; }
        if (target == null)
            foreach (object item in UploadIntervalBox.Items)
                if (item is ComboBoxItem d && d.Tag as string == "60") { target = d; break; }
        UploadIntervalBox.SelectedItem = target;
    }

    /// <summary>保存自动扫描设置：持久化 → 调度器立即重算（改设置立即生效）。</summary>
    private void OnUploadSettingsSaveClick(object sender, RoutedEventArgs e)
    {
        bool enabled = ScheduledEnabledCheck.IsChecked == true;
        int minutes = SelectedIntervalMinutes();
        if (minutes <= 0)
        {
            MessageBox.Show(this, L10n.T("Upload_IntervalRequired"),
                "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            SettingsRepository settings = _host.Settings;
            settings.Set("upload.scheduled.enabled", enabled ? "true" : "false");
            settings.Set("upload.scheduled.interval_minutes", minutes.ToString(CultureInfo.InvariantCulture));

            _uploadScheduler.ApplySettings(); // 改设置立即重算下次扫描
            _logger.Log("INFO", "保存自动扫描设置", new
            {
                enabled,
                intervalMinutes = minutes,
                nextRun = _uploadScheduler.NextRun?.ToString("O"),
            });
            RefreshUploadSettingsCard();
        }
        catch (Exception ex)
        {
            LogWarn("保存自动扫描设置失败", ex);
            MessageBox.Show(this, L10n.F("Upload_SaveFailed", ex.Message), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>读取当前选中的间隔分钟数（未选中或非法返回 -1）。</summary>
    private int SelectedIntervalMinutes() =>
        UploadIntervalBox.SelectedItem is ComboBoxItem ci && ci.Tag as string is string tag
        && int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v is >= 1 and <= 1440
            ? v : -1;

    /// <summary>恢复默认：自动扫描关闭 · 间隔 60 分钟（v3 已无每天固定时间模式，不再重写 mode/time 键）。</summary>
    private void OnUploadSettingsResetClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult r = MessageBox.Show(this,
            L10n.T("Upload_ResetConfirm"),
            "Git Auto Sync Manager", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            SettingsRepository settings = _host.Settings;
            settings.Set("upload.scheduled.enabled", "false");
            settings.Set("upload.scheduled.interval_minutes", "60");
            _uploadScheduler.ApplySettings();
            _logger.Log("INFO", "自动扫描设置已恢复默认");
            RefreshUploadSettingsCard();
        }
        catch (Exception ex) { LogWarn("恢复自动扫描默认失败", ex); }
    }

    private static bool TryParseIsoDt(string raw, out DateTime value) =>
        DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);

    // ---------- 文件变更页（v1.1.0：查看未提交变更；勾选文件后仅上传选中文件） ----------

    /// <summary>重建仓库下拉（每个仓库一项；选择性上传针对单仓库，故不提供"全部仓库"选项）；尽量保留当前选择，原仓库已移除时回到第一个。</summary>
    private void PopulateFileChangesFilter()
    {
        long? keep = _fileChangesRepoId;
        FileChangesRepoFilter.Items.Clear();
        _fileChangesRepoIds.Clear();
        try
        {
            foreach (RepoInfo repo in _host.GetRepos())
            {
                _fileChangesRepoIds.Add(repo.Id);
                FileChangesRepoFilter.Items.Add(repo.Name);
            }
        }
        catch { /* 宿主已停止 */ }

        int index = 0;
        if (keep is long id)
        {
            int pos = _fileChangesRepoIds.IndexOf(id);
            if (pos >= 0) index = pos;
            else _fileChangesRepoId = null; // 原仓库已被移除
        }
        FileChangesRepoFilter.SelectedIndex = index; // 触发 SelectionChanged 同步选择并重载列表
    }

    private void OnFileChangesFilterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        int idx = FileChangesRepoFilter.SelectedIndex;
        _fileChangesRepoId = idx >= 0 && idx < _fileChangesRepoIds.Count ? _fileChangesRepoIds[idx] : null;
        RefreshFileChanges();
    }

    private void OnFileChangesRefreshClick(object sender, RoutedEventArgs e) => RefreshFileChanges();

    /// <summary>工作台上传卡入口：跳转到文件变更页（等同点击侧栏「文件变更」）。</summary>
    private void OnFileChangesEntryClick(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        NavFileChanges.IsChecked = true; // 未选中时触发 Checked 完成导航
        if (FileChangesView.Visibility != Visibility.Visible)
        {
            ShowPage(FileChangesView); // 已选中时 Checked 不会重复触发：兜底导航
            PopulateFileChangesFilter();
            RefreshFileChanges();
        }
    }

    /// <summary>全选/取消全选仅改变当前列表的勾选状态；实际上传仍需显式点击「上传选中文件」。</summary>
    private void OnFileChangesSelectAllClick(object sender, RoutedEventArgs e) => SetAllFileChangesChecked(true);

    private void OnFileChangesDeselectAllClick(object sender, RoutedEventArgs e) => SetAllFileChangesChecked(false);

    private void SetAllFileChangesChecked(bool isChecked)
    {
        foreach (FileChangeRow row in _fileChangeRows) row.IsChecked = isChecked;
    }

    /// <summary>加载所选仓库的未提交变更（真实 git status，排除 .git/）；快速切换或重复加载时丢弃过期结果。仅在页面可见时执行。</summary>
    private async void RefreshFileChanges()
    {
        if (!_isReady) return;
        if (FileChangesView.Visibility != Visibility.Visible) return;
        int token = ++_fileChangesLoadToken;
        long? repoId = _fileChangesRepoId;

        DetachFileChangeRowHandlers();
        _fileChangeRows.Clear();
        FileChangesCountText.Visibility = Visibility.Collapsed;
        FileChangesStateText.Visibility = Visibility.Visible;
        FileChangesStateText.Text = L10n.T("Files_Loading");

        if (repoId is not long id)
        {
            FileChangesStateText.Text = L10n.T("Files_NoRepo");
            return;
        }

        RepoInfo? repo;
        try { repo = _host.GetRepo(id); }
        catch (Exception ex)
        {
            if (token != _fileChangesLoadToken) return;
            FileChangesStateText.Text = L10n.F("Files_LoadFailed", ex.Message);
            return;
        }
        if (repo == null)
        {
            if (token != _fileChangesLoadToken) return;
            FileChangesStateText.Text = L10n.T("Files_NoRepo");
            return;
        }

        IReadOnlyList<GitStatusEntry> entries;
        try { entries = await _selectiveUpload.GetChangeEntriesAsync(repo); }
        catch (Exception ex)
        {
            if (token != _fileChangesLoadToken) return;
            FileChangesStateText.Text = L10n.F("Files_LoadFailed", ex.Message);
            _logger.Log("ERROR", "读取文件变更失败", new { repo.Name, error = ex.Message });
            return;
        }
        if (token != _fileChangesLoadToken) return; // 期间又切换了仓库：丢弃过期结果

        foreach (GitStatusEntry entry in entries)
        {
            var row = new FileChangeRow(repo.Id, entry.Path, SelectiveUploadService.Classify(entry), entry.OrigPath);
            row.PropertyChanged += OnFileChangeRowSelectionChanged;
            _fileChangeRows.Add(row);
        }
        FileChangesList.ItemsSource = _fileChangeRows;
        UpdateFileChangesCount();

        if (_fileChangeRows.Count == 0)
        {
            FileChangesStateText.Text = L10n.T("Files_Empty");
            FileChangesStateText.Visibility = Visibility.Visible;
        }
        else
        {
            FileChangesStateText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnFileChangeRowSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileChangeRow.IsChecked)) UpdateFileChangesCount();
    }

    private void DetachFileChangeRowHandlers()
    {
        foreach (FileChangeRow row in _fileChangeRows)
            row.PropertyChanged -= OnFileChangeRowSelectionChanged;
    }

    /// <summary>"共 N 个变更（已选 M）"摘要；仅列表非空时显示。</summary>
    private void UpdateFileChangesCount()
    {
        int selected = 0;
        foreach (FileChangeRow row in _fileChangeRows) if (row.IsChecked) selected++;
        FileChangesCountText.Text = L10n.F("Files_CountSummary", _fileChangeRows.Count, selected);
        FileChangesCountText.Visibility = _fileChangeRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>上传选中文件：仅提交并推送勾选文件（与一键上传/自动扫描共用仓库级锁；未选中变更与用户暂存区不受影响）。</summary>
    private async void OnFileChangesUploadClick(object sender, RoutedEventArgs e)
    {
        if (!FileChangesUploadButton.IsEnabled) return;
        if (_fileChangesRepoId is not long repoId) return;
        List<string> selected = _fileChangeRows.Where(r => r.IsChecked).Select(r => r.Path).ToList();
        if (selected.Count == 0)
        {
            SetText(FileChangesResultText, "Files_SelectNone");
            FileChangesResultBorder.Visibility = Visibility.Visible;
            return;
        }

        FileChangesUploadButton.IsEnabled = false;
        FileChangesSelectAllButton.IsEnabled = false;
        FileChangesDeselectAllButton.IsEnabled = false;
        SetText(FileChangesResultText, "Files_UploadRunning");
        FileChangesResultBorder.Visibility = Visibility.Visible;
        _logger.Log("INFO", "用户操作: 选择性上传", new { repoId, fileCount = selected.Count });

        try
        {
            SelectiveUploadOutcome outcome = await _selectiveUpload.UploadSelectedAsync(repoId, selected);
            RenderFileChangeOutcome(outcome);
        }
        catch (Exception ex)
        {
            SetText(FileChangesResultText, "Msg_Upload_FailedWithError", L10n.T("Msg_Upload_TriggerManual"), ex.Message);
            _logger.Log("ERROR", "选择性上传失败", new { repoId, error = ex.Message });
        }
        finally
        {
            FileChangesUploadButton.IsEnabled = true;
            FileChangesSelectAllButton.IsEnabled = true;
            FileChangesDeselectAllButton.IsEnabled = true;
        }
    }

    /// <summary>渲染选择性上传结果（消息由 Core 本地化，语言切换时经统一机制重呈现）；随后重载列表与待处理计数。</summary>
    private void RenderFileChangeOutcome(SelectiveUploadOutcome outcome)
    {
        string level = outcome.Kind switch
        {
            SelectiveUploadKind.Success => "INFO",
            SelectiveUploadKind.CommittedPushFailed or SelectiveUploadKind.CommittedConflict
                or SelectiveUploadKind.SecretBlocked => "WARN",
            _ => "ERROR",
        };
        _logger.Log(level, $"选择性上传结果: {outcome.Kind} {outcome.Message}",
            new { outcome.RepoId, outcome.RepoName, kind = outcome.Kind.ToString(), outcome.CommitOid });

        string text = outcome.Message;
        if (!string.IsNullOrWhiteSpace(outcome.Detail) && outcome.Detail != outcome.Message)
            text += Environment.NewLine + outcome.Detail;
        SetRuntimeText(FileChangesResultText, text);
        FileChangesResultBorder.Visibility = Visibility.Visible;

        try
        {
            RefreshFileChanges();
            RefreshAheadCounts();
        }
        catch { /* 宿主已停止 */ }
    }

    /// <summary>全部启用仓库的未提交文件变更总数（本地 git status，不联网）；刷新工作台上传卡"待处理变更"行。</summary>
    private async Task RefreshFileChangesPendingCount()
    {
        int total = 0;
        try
        {
            foreach (RepoInfo repo in _host.GetRepos())
            {
                if (!repo.Enabled) continue;
                try
                {
                    IReadOnlyList<GitStatusEntry> entries = await _selectiveUpload.GetChangeEntriesAsync(repo);
                    total += entries.Count;
                }
                catch { /* 单仓库读取失败不影响总数 */ }
            }
        }
        catch { return; } // 宿主已停止：保持旧值
        SetDynamicText(FileChangesPendingText, () => total.ToString());
    }

    // ---------- 同步历史页 ----------

    /// <summary>重建仓库筛选下拉（"全部仓库" + 各仓库名）；尽量保留当前筛选，仓库已删除时回到"全部"。</summary>
    private void PopulateHistoryFilter()
    {
        long? keep = _historyRepoFilter;
        HistoryRepoFilter.Items.Clear();
        HistoryRepoFilter.Items.Add(L10n.T("History_All"));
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
                    if (FileChangesView.Visibility == Visibility.Visible) RefreshFileChanges();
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
            Message = L10n.Runtime(e.Message),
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

    private void OnClearLogsClick(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, L10n.T("Log_ClearConfirm"), L10n.T("Log_Clear"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        try
        {
            _logger.ClearLogs();
            _logger.Log("INFO", "运行日志已清空");
            RefreshLogTail();
            MessageBox.Show(this, L10n.T("Log_ClearSuccess"), L10n.T("Log_Clear"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogWarn("清空运行日志失败", ex);
            RefreshLogTail();
            MessageBox.Show(this, L10n.F("Log_ClearFailed", ex.Message), L10n.T("Log_Clear"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenLogDirectoryClick(object sender, RoutedEventArgs e)
    {
        OpenDirectoryInExplorer(_logger.DirectoryPath, "log");
    }

    /// <summary>校验目录后用独立 explorer.exe 进程打开，失败时记录详情并向用户显示明确提示。</summary>
    private bool OpenDirectoryInExplorer(string? rawPath, string kind)
    {
        DirectoryOpenValidation check = DirectoryOpenValidator.Validate(rawPath);
        switch (check.Status)
        {
            case DirectoryOpenStatus.PathRequired:
                LogDirectoryOpenFailure(kind, check);
                MessageBox.Show(this, L10n.T("FolderOpen_PathRequired"), "Git Auto Sync Manager",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            case DirectoryOpenStatus.InvalidPath:
                LogDirectoryOpenFailure(kind, check);
                MessageBox.Show(this, L10n.F("FolderOpen_InvalidPath", check.FullPath, check.ErrorDetail),
                    "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            case DirectoryOpenStatus.NotFoundOrUnavailable:
                LogDirectoryOpenFailure(kind, check);
                string missing = check.ErrorDetail.Length > 0
                    ? $"{check.FullPath}\n{check.ErrorDetail}"
                    : check.FullPath;
                MessageBox.Show(this, L10n.F("FolderOpen_NotFoundOrUnavailable", missing),
                    "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            case DirectoryOpenStatus.AccessDenied:
                LogDirectoryOpenFailure(kind, check);
                MessageBox.Show(this, L10n.F("FolderOpen_AccessDenied", check.FullPath, check.ErrorDetail),
                    "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            case DirectoryOpenStatus.Valid:
                break;
            default:
                LogDirectoryOpenFailure(kind, check);
                MessageBox.Show(this, L10n.F("FolderOpen_NotFoundOrUnavailable", check.FullPath), "Git Auto Sync Manager",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
        }

        try
        {
            string explorerExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerExe))
                throw new FileNotFoundException("Windows Explorer executable was not found.", explorerExe);

            var psi = new ProcessStartInfo
            {
                FileName = explorerExe,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(check.FullPath);
            using Process? explorer = Process.Start(psi);
            if (explorer is null)
                throw new InvalidOperationException("Process.Start returned null for Windows Explorer.");

            try { _logger.Log("INFO", "已打开目录", new { kind, path = check.FullPath, explorerPid = explorer.Id }); }
            catch { /* 日志失败不影响已成功打开的目录 */ }
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                _logger.Log("ERROR", "启动 Windows 资源管理器打开目录失败", new
                {
                    kind,
                    path = check.FullPath,
                    exception = ex.GetType().Name,
                    error = ex.Message,
                });
            }
            catch { }
            MessageBox.Show(this, L10n.F("FolderOpen_ExplorerFailed", ex.Message), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void LogDirectoryOpenFailure(string kind, DirectoryOpenValidation check)
    {
        try
        {
            _logger.Log("WARN", "目录无法打开", new
            {
                kind,
                status = check.Status.ToString(),
                path = check.FullPath,
                detail = check.ErrorDetail,
            });
        }
        catch { /* 日志失败不阻断错误提示 */ }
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
            LogBox.Text = File.Exists(path) ? ReadTail(path, LogTailBytes, LogTailLines) : L10n.T("Log_NotGenerated");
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

    // ---------- 设置页：检查更新与更新流程 ----------

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateManager is not { } manager) return;
        SetUpdateButton.IsEnabled = false;
        SetViewReleaseButton.Visibility = Visibility.Collapsed;
        UpdateDownloadButton.Visibility = Visibility.Collapsed;
        UpdateInstallButton.Visibility = Visibility.Collapsed;
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateDownloadStatusText.Visibility = Visibility.Collapsed;
        UpdateReleaseInfoText.Visibility = Visibility.Collapsed;
        UpdateReleaseNotesText.Visibility = Visibility.Collapsed;
        _pendingRelease = null;
        _downloadedFilePath = null;
        _installIsHandoff = false;
        SetUpdateResultText.Text = L10n.T("Update_Checking");
        try
        {
            UpdateCheckResult result = await manager.CheckAsync(isAuto: false);
            _logger.Log("INFO", "手动检查更新完成", new
            {
                outcome = result.Outcome.ToString(),
                latestTag = result.Release?.TagName,
                detail = result.ErrorDetail,
                diagnostics = UpdateDiagnostics(result),
            });
            RenderUpdateResult(result);
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "检查更新失败", new { error = ex.Message });
            SetUpdateResultText.Text = L10n.F("Update_CheckFailed", ex.Message);
        }
        finally
        {
            SetUpdateButton.IsEnabled = true;
        }
    }

    private void RenderUpdateResult(UpdateCheckResult result)
    {
        _lastUpdateCheckResult = result;
        _hasUpdateCheckResult = true;
        UpdateReleaseInfoText.Visibility = Visibility.Collapsed;
        UpdateReleaseNotesText.Visibility = Visibility.Collapsed;
        switch (result.Outcome)
        {
            case UpdateCheckOutcome.Success when result.Release is { } release:
                string latest = FormatVersion(release.Version);
                string published = release.PublishedAt is { } t
                    ? L10n.F("Update_PublishedAt", t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                    : "";
                if (result.IsUpdateAvailable(_currentVersion))
                {
                    SetUpdateResultText.Text =
                        L10n.F("Update_Available", latest, _currentVersionText, published) +
                        (release.Prerelease ? L10n.T("Update_PrereleaseFlag") : "");
                    _pendingRelease = release;
                    UpdateReleaseInfoText.Text =
                        L10n.F("Update_InfoHead", latest, _currentVersionText,
                            release.PublishedAt is { } pt
                                ? L10n.F("Update_ReleaseInfoPublished", pt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                                : L10n.T("Update_PublishedUnknown")) +
                        (release.Prerelease ? L10n.T("Update_PrereleaseDot") : "");
                    UpdateReleaseInfoText.Visibility = Visibility.Visible;
                    if (!string.IsNullOrWhiteSpace(release.Body))
                    {
                        UpdateReleaseNotesText.Text = L10n.F("Update_ReleaseNotes", release.Body.Trim());
                        UpdateReleaseNotesText.Visibility = Visibility.Visible;
                    }
                    if (!string.IsNullOrWhiteSpace(release.HtmlUrl))
                    {
                        SetViewReleaseButton.Tag = release.HtmlUrl;
                        SetViewReleaseButton.Visibility = Visibility.Visible;
                    }
                    if (!string.IsNullOrWhiteSpace(release.DownloadAssetUrl))
                    {
                        UpdateDownloadButton.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    SetUpdateResultText.Text = L10n.F("Update_UpToDate", latest, published);
                    UpdateReleaseInfoText.Text = L10n.F("Update_LatestRelease", latest, published);
                    UpdateReleaseInfoText.Visibility = Visibility.Visible;
                }
                break;
            case UpdateCheckOutcome.NotFound:
                SetUpdateResultText.Text = L10n.T("Update_NotFound");
                break;
            case UpdateCheckOutcome.NetworkError:
                SetUpdateResultText.Text = L10n.F("Update_NetworkError", L10n.Runtime(result.ErrorDetail));
                break;
            default:
                SetUpdateResultText.Text = L10n.F("Update_ResponseError", L10n.Runtime(result.ErrorDetail));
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

    // ---------- 设置页：自动检查（开关/间隔即时持久化；到期才发请求） ----------

    private void RefreshUpdateSettingsUi()
    {
        if (_updateManager is not { } manager) return;
        try
        {
            UpdateSettings s = manager.ReadSettings();
            UpdateAutoCheck.IsChecked = s.AutoCheckEnabled;
            SelectUpdateIntervalItem(UpdateSettings.ClampIntervalHours(s.IntervalHours));
            UpdateLastCheckText.Text = s.LastCheckUtc is { } last
                ? L10n.F("Update_LastAutoCheck", last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), UpdateSettings.ClampIntervalHours(s.IntervalHours))
                : L10n.T("Update_LastAutoCheckNone");
        }
        catch (Exception ex) { LogWarn("读取更新设置失败", ex); }
    }

    private void SelectUpdateIntervalItem(int hours)
    {
        foreach (object item in UpdateIntervalBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int h) && h == hours)
            {
                UpdateIntervalBox.SelectedItem = item;
                return;
            }
        }
        UpdateIntervalBox.SelectedIndex = 2; // 默认 24 小时
    }

    private int CurrentIntervalHours()
    {
        if (UpdateIntervalBox.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int h))
            return UpdateSettings.ClampIntervalHours(h);
        return UpdateSettings.DefaultIntervalHours;
    }

    private void OnUpdateAutoCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        bool enabled = UpdateAutoCheck.IsChecked == true;
        int hours = CurrentIntervalHours();
        UpdateSettings.Save(_host.Settings, enabled, hours);
        _logger.Log("INFO", "更新自动检查设置变更", new { enabled, intervalHours = hours });
        RefreshUpdateLastCheckText();
        if (enabled) _ = RunAutoCheckAsync(); // 开启后立即评估是否到期
    }

    private void OnUpdateIntervalChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        bool enabled = UpdateAutoCheck.IsChecked == true;
        int hours = CurrentIntervalHours();
        UpdateSettings.Save(_host.Settings, enabled, hours);
        _logger.Log("INFO", "更新自动检查设置变更", new { enabled, intervalHours = hours });
    }

    private async Task RunStartupAutoCheckAsync()
    {
        try { await RunAutoCheckAsync(); }
        catch (Exception ex) { LogWarn("自动检查更新失败", ex); }
    }

    /// <summary>到期才执行自动检查（未启用或间隔未到返回 null，不发请求）。</summary>
    private async Task RunAutoCheckAsync()
    {
        if (_updateManager is not { } manager) return;
        UpdateCheckResult? result = await manager.RunAutoCheckIfDueAsync();
        if (result is null) return;
        _logger.Log("INFO", "自动检查更新完成", new
        {
            outcome = result.Outcome.ToString(),
            latestTag = result.Release?.TagName,
            detail = result.ErrorDetail,
            diagnostics = UpdateDiagnostics(result),
        });
        RenderUpdateResult(result);
        RefreshUpdateLastCheckText();
    }

    /// <summary>把检查失败的结构化诊断（HTTP 状态、服务端消息、速率限制头、失败类别）压缩为可日志化对象，便于排查 403/限流等问题；成功或无诊断时返回 null。</summary>
    private static object? UpdateDiagnostics(UpdateCheckResult result) =>
        result.Diagnostics is not { } d
            ? null
            : new
            {
                failureKind = d.FailureKind.ToString(),
                httpStatus = d.HttpStatusCode,
                serverMessage = d.ServerMessage,
                rateLimitLimit = d.RateLimitLimit,
                rateLimitRemaining = d.RateLimitRemaining,
                rateLimitResetUtc = d.RateLimitReset?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                rateLimitResource = d.RateLimitResource,
                retryAfterSeconds = d.RetryAfterSeconds,
            };

    private void RefreshUpdateLastCheckText()
    {
        if (_updateManager is not { } manager) return;
        try
        {
            UpdateSettings s = manager.ReadSettings();
            UpdateLastCheckText.Text = s.LastCheckUtc is { } last
                ? L10n.F("Update_LastAutoCheck", last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), UpdateSettings.ClampIntervalHours(s.IntervalHours))
                : L10n.T("Update_LastAutoCheckNone");
        }
        catch { }
    }

    /// <summary>安装成功后请求应用退出（封送到 UI 线程；辅助进程接管文件交换与重启）。</summary>
    private void RequestShutdownForUpdate()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                ExitRequested?.Invoke();
            }
            catch { /* 应用正在退出 */ }
        }));
    }

    // ---------- 设置页：下载（真实进度/速度/失败原因）与安装 ----------

    private async void OnDownloadUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateManager is not { } manager || _pendingRelease is not { } release) return;
        SetUpdateButton.IsEnabled = false;
        UpdateDownloadButton.IsEnabled = false;
        UpdateInstallButton.Visibility = Visibility.Collapsed;
        _installIsHandoff = false;
        _downloadedFilePath = null;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 0;
        UpdateDownloadStatusText.Visibility = Visibility.Visible;
        UpdateDownloadStatusText.Text = L10n.T("Update_DownloadPreparing");
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                UpdateDownloadStatusText.Text = FormatDownloadProgress(p);
                if (p.TotalBytes is > 0)
                    UpdateProgressBar.Value = Math.Clamp(p.ReceivedBytes * 100.0 / p.TotalBytes.Value, 0, 100);
            });
            UpdateDownloadResult result = await manager.DownloadAndVerifyAsync(release, progress);
            _logger.Log("INFO", "更新包下载完成", new
            {
                outcome = result.Outcome.ToString(),
                bytes = result.BytesReceived,
                detail = result.ErrorDetail,
            });
            _lastDownloadRelease = release;
            _lastDownloadResult = result;
            RenderDownloadResult(release, result);
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "更新包下载失败", new { error = ex.Message });
            UpdateDownloadStatusText.Text = L10n.F("Update_DownloadException", ex.Message);
        }
        finally
        {
            SetUpdateButton.IsEnabled = true;
            UpdateDownloadButton.IsEnabled = true;
        }
    }

    /// <summary>下载结果展示（成功/校验失败/路径缺失）；语言切换时重新渲染（保持已下载状态与按钮）。</summary>
    private void RenderDownloadResult(UpdateReleaseInfo release, UpdateDownloadResult result)
    {
        switch (result.Outcome)
        {
            case UpdateDownloadOutcome.Success when result.FilePath is { } path:
                _downloadedFilePath = path;
                UpdateProgressBar.Value = 100;
                if (IsZipAsset(release))
                {
                    UpdateDownloadStatusText.Text = L10n.T("Update_DownloadZipSuccess");
                    _installIsHandoff = false;
                    UpdateInstallButton.Content = L10n.T("Update_InstallRestart");
                    UpdateInstallButton.Visibility = Visibility.Visible;
                }
                else
                {
                    UpdateDownloadStatusText.Text = L10n.T("Update_DownloadExeSuccess");
                    _installIsHandoff = true;
                    UpdateInstallButton.Content = L10n.T("Update_RunInstaller");
                    UpdateInstallButton.Visibility = Visibility.Visible;
                }
                break;
            case UpdateDownloadOutcome.Success:
                _downloadedFilePath = null;
                UpdateDownloadStatusText.Text = L10n.T("Update_DownloadPathMissing");
                break;
            default:
                _downloadedFilePath = null;
                UpdateProgressBar.Value = 0;
                UpdateDownloadStatusText.Text =
                    L10n.F("Update_DownloadFailed", DescribeDownloadOutcome(result.Outcome), L10n.Runtime(result.ErrorDetail));
                break;
        }
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateManager is not { } manager || _pendingRelease is not { } release || _downloadedFilePath is not { } path) return;
        UpdateInstallButton.IsEnabled = false;
        try
        {
            if (_installIsHandoff)
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                UpdateDownloadStatusText.Text = L10n.T("Update_InstallerStarted");
                _logger.Log("INFO", "更新安装程序已移交用户运行", new { file = path });
                return;
            }

            UpdateDownloadStatusText.Text = L10n.T("Update_Installing");
            var download = new UpdateDownloadResult(UpdateDownloadOutcome.Success, path, 0, null);
            UpdateInstallResult result = await manager.InstallAsync(release, download);
            _logger.Log("INFO", "更新安装已发起", new
            {
                outcome = result.Outcome.ToString(),
                message = result.Message,
                backup = result.BackupPath,
            });
            _lastInstallResult = result;
            UpdateDownloadStatusText.Text = L10n.Runtime(result.Message ?? L10n.T("Update_InstallSubmitted"));
            if (result.Outcome == UpdateInstallOutcome.Failed)
            {
                UpdateInstallButton.IsEnabled = true;
                UpdateDownloadButton.IsEnabled = true;
                SetUpdateButton.IsEnabled = true;
            }
            // RestartScheduled：requestShutdown 已触发，应用即将退出，无需恢复按钮
        }
        catch (Exception ex)
        {
            _logger.Log("ERROR", "更新安装失败", new { error = ex.Message });
            _lastInstallResult = null;
            UpdateDownloadStatusText.Text = L10n.F("Update_InstallFailed", ex.Message);
            UpdateInstallButton.IsEnabled = true;
            UpdateDownloadButton.IsEnabled = true;
            SetUpdateButton.IsEnabled = true;
        }
    }

    private static bool IsZipAsset(UpdateReleaseInfo release)
    {
        string? name = release.DownloadAssetName;
        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(release.DownloadAssetUrl))
        {
            try { name = Path.GetFileName(new Uri(release.DownloadAssetUrl).AbsolutePath); }
            catch { /* 非法 URL：按非 ZIP 处理 */ }
        }
        return (name ?? "").Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeDownloadOutcome(UpdateDownloadOutcome outcome) => outcome switch
    {
        UpdateDownloadOutcome.NetworkError => L10n.T("DownloadOutcome_NetworkError"),
        UpdateDownloadOutcome.DiskError => L10n.T("DownloadOutcome_DiskError"),
        UpdateDownloadOutcome.SizeMismatch => L10n.T("DownloadOutcome_SizeMismatch"),
        UpdateDownloadOutcome.VerificationFailed => L10n.T("DownloadOutcome_VerificationFailed"),
        _ => outcome.ToString(),
    };

    private static string FormatDownloadProgress(UpdateDownloadProgress p)
    {
        string received = FormatBytes(p.ReceivedBytes);
        string speed = FormatBytes((long)Math.Max(0, p.BytesPerSecond)) + "/s";
        if (p.TotalBytes is > 0)
        {
            double pct = Math.Clamp(p.ReceivedBytes * 100.0 / p.TotalBytes.Value, 0, 100);
            string eta = p.Eta is { } t ? L10n.F("Update_EtaSuffix", FormatSpan(t)) : "";
            return string.Create(CultureInfo.InvariantCulture, $"{pct:F1}% · {received} / {FormatBytes(p.TotalBytes.Value)} · {speed}{eta}");
        }
        return L10n.F("Update_ReceivedOnly", received, speed);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private static string FormatSpan(TimeSpan t) =>
        t.TotalHours >= 1 ? L10n.F("Duration_HoursMinutes", (int)t.TotalHours, t.Minutes)
        : t.TotalMinutes >= 1 ? L10n.F("Duration_MinutesSeconds", (int)t.TotalMinutes, t.Seconds)
        : L10n.F("Duration_Seconds", Math.Max(1, t.Seconds));

    private static string FormatVersion(UpdateVersion v) =>
        v.Prerelease is string pre ? $"v{v.Major}.{v.Minor}.{v.Patch}-{pre}" : $"v{v.Major}.{v.Minor}.{v.Patch}";

    // ---------- 设置页：端口检测（只读，绝不结束进程） ----------

    private void OnDetectPortClick(object sender, RoutedEventArgs e)
    {
        string text = PortInput.Text.Trim();
        if (!int.TryParse(text, out int port) || port < 1 || port > 65535)
        {
            SetText(PortResultText, "Port_Invalid");
            return;
        }
        try
        {
            IReadOnlyList<PortListenerInfo> listeners = _portScanner.FindByPort(port);
            if (listeners.Count == 0)
            {
                SetText(PortResultText, "Port_Free", port);
            }
            else
            {
                var captured = listeners.ToList();
                SetDynamicText(PortResultText, () =>
                {
                    var lines = captured.Select(l =>
                        $"{l.Protocol} {l.LocalAddress}:{l.Port} — {DescribeOwner(l)}");
                    return L10n.F("Port_InUse", port, string.Join("\n", lines));
                });
            }
            _logger.Log("INFO", "端口检测", new { port, listeners = listeners.Count });
        }
        catch (Exception ex)
        {
            LogWarn("端口检测失败", ex);
            SetText(PortResultText, "Port_DetectFailed", ex.Message);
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
                SetText(PortScanResultText, "Port_CommonAllFree", string.Join(", ", CommonPorts));
            }
            else
            {
                var captured = hits.ToList();
                SetDynamicText(PortScanResultText, () =>
                {
                    var lines = captured.Select(l =>
                        L10n.F("Port_CommonLine", l.Port, l.Protocol, l.LocalAddress, DescribeOwner(l)));
                    return string.Join(Environment.NewLine, lines);
                });
            }
            _logger.Log("INFO", "常用端口扫描", new { occupied = hits.Count });
        }
        catch (Exception ex)
        {
            LogWarn("端口扫描失败", ex);
            SetText(PortScanResultText, "Port_ScanFailed", ex.Message);
        }
    }

    private static string DescribeOwner(PortListenerInfo l) =>
        l.ProcessId is int pid ? L10n.F("Port_OwnerPid", pid, l.ProcessName ?? L10n.T("Port_UnknownProcess")) : L10n.T("Port_PidUnknown");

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

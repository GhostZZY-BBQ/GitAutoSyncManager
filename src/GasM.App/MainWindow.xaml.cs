using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using System.Text;
using GasM.Core.App;
using GasM.Core.Models;

// WPF/WinForms 双 SDK 隐式 using 并存，显式别名避免二义性
using MessageBox = System.Windows.MessageBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Button = System.Windows.Controls.Button;

namespace GasM.App;

/// <summary>
/// 主窗口：仓库列表 + 每仓库开关/操作 + 开机启动。全部数据来自真实 EngineHost（SyncEngine），无模拟数据。
/// 引擎事件（StateChanged/HistoryLogged/SessionsChanged）经 Dispatcher 封送后刷新 UI 并镜像到 JSONL 日志。
/// </summary>
public partial class MainWindow : Window
{
    private readonly EngineHost _host;
    private readonly JsonLineLogger _logger;
    private readonly Dictionary<long, RepoRow> _rowsById = new();
    private readonly List<Bridge> _bridges = new();

    // ---------- 历史与日志（真实数据：数据库历史 + JSONL 运行日志文件） ----------
    private const int HistoryPageSize = 200;
    private const int LogTailBytes = 128 * 1024;
    private const int LogTailLines = 120;
    private readonly ObservableCollection<HistoryRow> _historyRows = new();
    private long _historyBeforeId;
    private bool _historyHasMore;
    private volatile bool _historyRefreshScheduled;
    private bool _isReady;

    /// <summary>托盘"退出"时置 true，关窗才真正退出（默认关窗藏入托盘）。</summary>
    public bool AllowClose { get; set; }

    private sealed record Bridge(RepoSession Session, Action<RepoState> OnState, Action<HistoryEvent> OnHistory);

    public MainWindow(EngineHost host, JsonLineLogger logger)
    {
        InitializeComponent();
        _host = host;
        _logger = logger;

        _host.SessionsChanged += OnSessionsChanged;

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
        try
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            if (v != null) VersionText.Text = $"v{v.Major}.{v.Minor}.{v.Build}";
        }
        catch { }
        _isReady = true;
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
        try { await _host.SyncNowAsync(row.RepoId); }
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

    // ---------- 历史与日志页 ----------

    private void OnNavReposChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ReposView.Visibility = Visibility.Visible;
        HistoryView.Visibility = Visibility.Collapsed;
    }

    private void OnNavHistoryChecked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ReposView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
        RefreshHistory();
        RefreshLogTail();
    }

    private void OnHistoryRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshHistory();
        RefreshLogTail();
    }

    private void OnLoadMoreClick(object sender, RoutedEventArgs e)
    {
        try { LoadHistoryPage(); }
        catch (Exception ex) { LogWarn("加载同步历史失败", ex); }
    }

    /// <summary>历史事件新增时合并调度刷新（仅在历史页可见时刷新，避免后台页面抖动）。</summary>
    private void ScheduleHistoryRefresh()
    {
        if (_historyRefreshScheduled) return;
        _historyRefreshScheduled = true;
        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                _historyRefreshScheduled = false;
                if (HistoryView.Visibility != Visibility.Visible) return;
                try { RefreshHistory(); RefreshLogTail(); }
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

    /// <summary>加载下一页历史（beforeId 分页，沿用 HistoryRepository.Query 真实查询）。</summary>
    private void LoadHistoryPage()
    {
        IReadOnlyList<HistoryEvent> events = _host.GetHistory(null, HistoryPageSize,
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

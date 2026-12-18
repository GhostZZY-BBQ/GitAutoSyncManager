using System.IO;
using System.Windows;
using System.Windows.Threading;
using GasM.Core.App;

using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>
/// 应用引导：单实例锁 → 路径/日志 → EngineHost（加载数据库并启动引擎）→ 托盘 → 主窗口。
/// 退出顺序：记录日志 → host.Stop()（引擎释放+数据库关闭）→ 托盘清理 → 单实例锁释放 → 日志释放。
/// </summary>
public partial class App : System.Windows.Application
{
    private const string InstanceName = "GasAutoSyncManager.v1";

    private SingleInstanceLock? _instanceLock;
    private JsonLineLogger? _logger;
    private EngineHost? _host;
    private TrayIcon? _tray;
    private MainWindow? _mainWindow;
    private bool _allowClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1) 单实例：非主实例唤醒主实例后退出
        _instanceLock = SingleInstanceLock.Acquire(InstanceName);
        if (!_instanceLock.IsPrimary)
        {
            _instanceLock.RequestActivationOfPrimary();
            MessageBox.Show("Git Auto Sync Manager 已在运行，请查看系统托盘。",
                "Git Auto Sync Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _instanceLock.ActivationRequested += OnActivationRequested;

        try
        {
            // 2) 路径与日志
            string baseDir = AppPaths.GetBaseDirectory();
            Directory.CreateDirectory(AppPaths.GetLogDirectory(baseDir));
            _logger = new JsonLineLogger(AppPaths.GetLogDirectory(baseDir));
            _logger.Log("INFO", "应用启动", new
            {
                version = "1.0.0",
                pid = Environment.ProcessId,
                baseDir,
            });

            // 3) 引擎宿主：加载数据库，启动所有 Enabled 仓库的引擎（重启恢复）
            _host = await EngineHost.OpenAsync(AppPaths.GetDatabasePath(baseDir));

            // 4) 托盘
            _tray = new TrayIcon(ShowMainWindow, ExitApplication);

            // 5) 主窗口
            _mainWindow = new MainWindow(_host, _logger);
            _mainWindow.Closing += OnMainWindowClosing;
            MainWindow = _mainWindow;
            _mainWindow.Show();

            _logger.Log("INFO", "应用就绪", new { repos = _host.GetRepos().Count });
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "启动失败", new { error = ex.Message, detail = ex.ToString() });
            CleanupTray();
            MessageBox.Show("启动失败: " + ex.Message, "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    /// <summary>第二实例请求激活主实例（后台线程触发，封送到 UI 线程）。</summary>
    private void OnActivationRequested()
    {
        Dispatcher.BeginInvoke(ShowMainWindow);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    /// <summary>关窗默认藏入托盘；仅当托盘"退出"或任务栏右键关闭时真正退出。</summary>
    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _mainWindow?.Hide();
        }
    }

    private void OnRequestClose()
    {
        _allowClose = true;
        _mainWindow?.Close();
    }

    private void ExitApplication()
    {
        OnRequestClose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 退出顺序：日志 → 引擎宿主（释放引擎与数据库）→ 托盘 → 单实例锁 → 日志
        try { _logger?.Log("INFO", "应用退出", new { exitCode = e.ApplicationExitCode }); } catch { }
        try { _host?.Stop(); } catch { }
        CleanupTray();
        try { _instanceLock?.Dispose(); } catch { }
        try { _logger?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private void CleanupTray()
    {
        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }
}
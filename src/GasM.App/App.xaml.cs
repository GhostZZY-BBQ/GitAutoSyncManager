using System.IO;
using System.Windows;
using System.Windows.Threading;
using GasM.Core.App;
using GasM.Core.Data;
using GasM.Core.Localization;
using GasM.Core.Sync;
using GasM.Core.Upload;
using GasM.Core.Update;

using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>
/// 应用引导：单实例锁 → 路径/日志 → EngineHost（加载数据库并启动引擎）→ 托盘 → 主窗口。
/// v2 上传模块：UploadService（推送唯一出口）+ UploadScheduler（定时上传，仅程序运行中含托盘时有效）。
/// 退出顺序：记录日志 → 调度器停止 → host.Stop()（引擎释放+数据库关闭）→ 上传服务释放 → 托盘清理 → 单实例锁释放 → 日志释放。
/// </summary>
public partial class App : System.Windows.Application
{
    private const string InstanceName = "GasAutoSyncManager.v1";

    private SingleInstanceLock? _instanceLock;
    private JsonLineLogger? _logger;
    private EngineHost? _host;
    private UploadService? _uploadService;
    private UploadScheduler? _uploadScheduler;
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
            MessageBox.Show(L10n.T("App_AlreadyRunning"),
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
            JsonLineLogger logger = new JsonLineLogger(AppPaths.GetLogDirectory(baseDir));
            _logger = logger;
            _logger.Log("INFO", "应用启动", new
            {
                version = "1.0.0",
                pid = Environment.ProcessId,
                baseDir,
            });

            // 2.5) 清理历史更新产物：保留最近 1 个备份（回滚依据），删除更早备份与超过 24 小时的 staging；失败不阻塞启动
            try
            {
                string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppPaths.GetBaseDirectory();
                int removed = new UpdateInstaller(exeDir).CleanupOldArtifacts(retainBackups: 1);
                if (removed > 0)
                    logger.Log("INFO", "已清理历史更新产物", new { removed });
            }
            catch { /* 清理失败不影响启动 */ }

            // 3) 引擎宿主：加载数据库，启动所有 Enabled 仓库的引擎（重启恢复）
            EngineHost host = await EngineHost.OpenAsync(AppPaths.GetDatabasePath(baseDir));
            _host = host;
            // 2.8) 界面语言：读取持久化设置并应用（缺失/无效值回退简体中文）；必须在创建托盘与主窗口之前
            L10n.LoadFromSettings(host.Settings);

            // 3.5) 上传服务 + 定时上传调度器（v2：推送的唯一出口；仅程序运行中含托盘时有效）
            _uploadService = new UploadService(host, _logger);
            _uploadScheduler = new UploadScheduler(_uploadService, new SystemScheduler(), host.Settings, _logger);
            _uploadScheduler.Start();
            LogUploadMigrationAck(host.Settings, _logger);

            // 4) 托盘：失败不阻塞启动（记录具体错误）；托盘不可用时关窗即退出，避免产生不可见进程
            try
            {
                _tray = new TrayIcon(ShowMainWindow, ExitApplication, _logger);
            }
            catch (Exception ex)
            {
                _tray = null;
                _logger?.Log("ERROR", "托盘初始化失败", new { error = ex.Message, detail = ex.ToString() });
            }

            // 5) 主窗口
            _mainWindow = new MainWindow(host, logger, _uploadService, _uploadScheduler);
            _mainWindow.Closing += OnMainWindowClosing;
            MainWindow = _mainWindow;
            _mainWindow.Show();

            logger.Log("INFO", "应用就绪", new { repos = host.GetRepos().Count });
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "启动失败", new { error = ex.Message, detail = ex.ToString() });
            CleanupTray();
            MessageBox.Show(L10n.F("App_StartupFailed", ex.Message), "Git Auto Sync Manager",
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

    /// <summary>关窗默认藏入托盘；托盘不可用（未创建或 shell 拒绝注册）时关窗即退出，避免进程"隐形"存活。</summary>
    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_tray?.IsRegistered == true)
        {
            e.Cancel = true;
            _mainWindow?.Hide();
        }
        else
        {
            _allowClose = true;
            Shutdown();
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
        // 退出顺序：日志 → 定时上传调度器停止 → 引擎宿主（释放引擎与数据库）→ 上传服务释放 → 托盘 → 单实例锁 → 日志
        try { _logger?.Log("INFO", "应用退出", new { exitCode = e.ApplicationExitCode }); } catch { }
        try { _uploadScheduler?.Stop(); } catch { }
        try { _host?.Stop(); } catch { }
        try { _uploadService?.Dispose(); } catch { }
        CleanupTray();
        try { _instanceLock?.Dispose(); } catch { }
        try { _logger?.Dispose(); } catch { }
        base.OnExit(e);
    }

    /// <summary>v2/v3 上传策略迁移提示（各只记一次）：
    /// v2 已把受影响仓库的 auto_push 翻转为 0；
    /// v3 只保留「自动扫描上传（固定间隔）」与「一键上传」，删除每天固定时间模式与每仓库开关。</summary>
    private static void LogUploadMigrationAck(SettingsRepository settings, JsonLineLogger logger)
    {
        try
        {
            string? v2 = settings.Get("upload.policy.migrated.v2");
            if (!string.IsNullOrEmpty(v2) && string.IsNullOrEmpty(settings.Get("upload.policy.migrated.v2.ack")))
            {
                logger.Log("INFO", "上传策略已迁移到 v2：自动推送已关闭，改为手动一键上传或定时上传",
                    new { migration = v2 });
                settings.Set("upload.policy.migrated.v2.ack", DateTime.UtcNow.ToString("O"));
            }

            string? v3 = settings.Get("upload.policy.migrated.v3");
            if (!string.IsNullOrEmpty(v3) && string.IsNullOrEmpty(settings.Get("upload.policy.migrated.v3.ack")))
            {
                logger.Log("INFO", "上传模式已迁移到 v3：只保留自动扫描上传（固定间隔）与一键上传；每天固定时间模式与每仓库自动提交/推送开关已移除",
                    new { migration = v3 });
                settings.Set("upload.policy.migrated.v3.ack", DateTime.UtcNow.ToString("O"));
            }
        }
        catch { /* 迁移提示失败不影响启动 */ }
    }

    private void CleanupTray()
    {
        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }
}

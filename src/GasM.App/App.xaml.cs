using System.Diagnostics;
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
    private string? _trayInitializationError;
    private MainWindow? _mainWindow;
    private readonly WindowLifecycleState _windowLifecycle = new();

    /// <summary>为 true 表示正处于主窗口 Closing 事件驱动的退出流程中：窗口关闭已在进行，
    /// ExitApplication 不再重入 Close，Shutdown 排队到当前事件处理结束后执行。</summary>
    private bool _closingForExit;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 0) ZIP 更新健康确认上下文：显式辅助参数优先；否则仅接续属于本应用目录的 launching/awaiting_health 状态。
        string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppPaths.GetBaseDirectory();
        string updateDir = AppPaths.GetUpdateDirectory();
        string pendingStatePath = Path.Combine(updateDir, "pending-update.json");
        UpdatePendingState? pendingBeforeStart = UpdateHealthHandshake.TryReadPendingState(pendingStatePath);
        UpdateHealthHandshake? updateHealth = UpdateHealthHandshake.TryCreate(e.Args, exeDir, pendingStatePath);

        // 1) 单实例：非主实例唤醒主实例后退出
        _instanceLock = SingleInstanceLock.Acquire(InstanceName);
        if (!_instanceLock.IsPrimary)
        {
            _instanceLock.RequestActivationOfPrimary();
            // 辅助进程重启新版本时若已有唯一主实例（重复启动/用户刚手动启动），本实例不弹模态框阻塞看护：
            // 主实例会通过待确认状态接续健康确认；辅助进程仅在超时且无任何新版本实例确认时回滚。
            if (updateHealth?.LaunchedByHelper == true)
            {
                Shutdown();
                return;
            }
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
                version = "1.1.0",
                pid = Environment.ProcessId,
                baseDir,
                updateHealthPending = updateHealth != null,
                updateToken = updateHealth?.Token,
            });

            // 2.2) 更新看护/恢复：辅助进程异常退出时由唯一主实例接续，绝不把未确认状态当成成功。
            if (pendingBeforeStart != null)
            {
                bool recoveryPhase = pendingBeforeStart.Phase is "rollback_failed" or "relaunch_old_failed"
                    or "rolling_back" or "recovering" or "prepared" or "helper_started" or "swapping" or "swapped";
                bool awaitingHealthPhase = pendingBeforeStart.Phase is "launching" or "awaiting_health";
                bool helperAlive = IsUpdateHelperAlive(pendingBeforeStart);
                if ((recoveryPhase || awaitingHealthPhase) && updateHealth == null && helperAlive)
                {
                    // 另一个实例刚手动启动时辅助进程仍在交换/等待：让出单实例锁，由该辅助进程完成重启与健康确认。
                    logger.Log("INFO", "更新辅助进程仍在执行，当前重复启动实例退出",
                        new { phase = pendingBeforeStart.Phase, helperPid = pendingBeforeStart.HelperPid });
                    Shutdown();
                    return;
                }
                if (recoveryPhase && !helperAlive)
                {
                    bool started = TryStartUpdateRecoveryHelper(pendingBeforeStart, updateDir, recoverOnly: true, logger);
                    logger.Log(started ? "INFO" : "ERROR",
                        started ? "检测到未完成的更新回滚，已启动恢复辅助进程并退出当前实例"
                                : "检测到未完成的更新回滚，但恢复辅助进程启动失败；备份与待恢复状态已保留",
                        new { phase = pendingBeforeStart.Phase, backup = pendingBeforeStart.BackupDir });
                    Shutdown();
                    return;
                }
                if (awaitingHealthPhase && !helperAlive)
                {
                    bool started = TryStartUpdateRecoveryHelper(pendingBeforeStart, updateDir, recoverOnly: false, logger);
                    logger.Log(started ? "INFO" : "ERROR",
                        started ? "检测到上次更新辅助进程异常退出，已由当前主实例接续健康看护"
                                : "上次更新辅助进程异常退出且看护启动失败；旧版本备份与待确认状态继续保留",
                        new { token = pendingBeforeStart.Token, backup = pendingBeforeStart.BackupDir });
                }
            }

            // 2.5) 清理历史更新产物：保留最近 1 个备份（回滚依据），删除更早备份与超过 24 小时的 staging；失败不阻塞启动
            try
            {
                if (File.Exists(pendingStatePath))
                {
                    logger.Log("INFO", "待确认更新尚未完成，暂缓清理历史备份/更新产物", new { pending = pendingStatePath });
                }
                else
                {
                    int removed = new UpdateInstaller(exeDir).CleanupOldArtifacts(retainBackups: 1);
                    if (removed > 0)
                        logger.Log("INFO", "已清理历史更新产物", new { removed });
                }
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

            // 4) 托盘：失败不阻塞启动（记录具体错误）；最小化到托盘依赖托盘注册成功，
            // 注册失败时保留窗口并明确提示；托盘恢复或第二实例激活可重新显示主窗口
            try
            {
                _tray = new TrayIcon(ShowMainWindow, ExitApplication, _logger);
            }
            catch (Exception ex)
            {
                _tray = null;
                _trayInitializationError = ex.Message;
                _logger?.Log("ERROR", "托盘初始化失败", new { error = ex.Message, detail = ex.ToString() });
            }

            // 5) 主窗口
            _mainWindow = new MainWindow(host, logger, _uploadService, _uploadScheduler);
            _mainWindow.Closing += OnMainWindowClosing;
            _mainWindow.StateChanged += OnMainWindowStateChanged;
            _mainWindow.ExitRequested += ExitApplication;
            MainWindow = _mainWindow;
            _mainWindow.Show();

            logger.Log("INFO", "应用就绪", new { repos = host.GetRepos().Count });
            // 只有在必要初始化全部完成、托盘尝试完成且主窗口已显示后，才确认本次 ZIP 更新健康。
            if (updateHealth != null)
            {
                updateHealth.ConfirmReady();
                logger.Log("INFO", "更新启动健康确认成功",
                    new { token = updateHealth.Token, pid = Environment.ProcessId });
            }
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "启动失败", new { error = ex.Message, detail = ex.ToString() });
            if (updateHealth != null)
            {
                updateHealth.ReportFailure(ex.Message);
                _logger?.Log("ERROR", "更新启动健康确认失败，已上报失败标记并等待自动回滚",
                    new { token = updateHealth.Token, error = ex.Message });
                try
                {
                    UpdatePendingState? pending = UpdateHealthHandshake.TryReadPendingState(pendingStatePath);
                    if (_logger != null && pending != null &&
                        string.Equals(pending.Token, updateHealth.Token, StringComparison.OrdinalIgnoreCase) &&
                        !IsUpdateHelperAlive(pending))
                    {
                        // 辅助进程已异常退出（看护也可能启动失败）：由当前实例拉起恢复辅助进程，在本进程退出后回滚并重启旧版。
                        TryStartUpdateRecoveryHelper(pending, updateDir, recoverOnly: true, _logger);
                    }
                }
                catch (Exception recoveryEx)
                {
                    _logger?.Log("ERROR", "启动健康失败后的恢复辅助进程拉起异常", new { error = recoveryEx.Message });
                }
                CleanupTray();
                Shutdown();
                return;
            }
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
        if (_mainWindow == null || !_windowLifecycle.CanShowMainWindow) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    /// <summary>关闭主窗口（X）：不再隐藏到托盘，直接进入与托盘“退出”、更新安装重启相同的统一退出流程。</summary>
    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 不取消本次关闭：ExitApplication 先置退出态（幂等）；窗口关闭由本事件自然完成，
        // Shutdown 排队到当前事件处理结束后执行，避免在 Closing 内同步重入。
        _closingForExit = true;
        try
        {
            ExitApplication();
        }
        finally
        {
            _closingForExit = false;
        }
    }

    /// <summary>
    /// 最小化拦截：托盘已确认注册成功时隐藏到托盘，后台继续运行；
    /// 托盘不可用时不能隐藏（否则窗口无处恢复），撤销最小化、保留窗口并明确提示原因。
    /// </summary>
    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (_mainWindow == null || _mainWindow.WindowState != WindowState.Minimized) return;
        if (_windowLifecycle.IsExitRequested) return; // 退出流程中不再处理最小化
        bool trayRegistered = _tray?.IsRegistered == true;
        if (_windowLifecycle.CanHideToTray(trayRegistered))
        {
            _mainWindow.Hide();
            try { _logger?.Log("INFO", "主窗口已最小化到托盘", new { pid = Environment.ProcessId }); } catch { }
            return;
        }

        _mainWindow.WindowState = WindowState.Normal;
        string reason = !string.IsNullOrWhiteSpace(_trayInitializationError)
            ? _trayInitializationError!
            : _tray?.LastRegistrationError ?? L10n.T("Tray_NotRegisteredReason");
        try
        {
            _logger?.Log("WARN", "托盘图标未注册，已撤销最小化并保留主窗口", new
            {
                trayRegistered,
                trayInitialized = _tray != null,
                reason,
            });
        }
        catch { /* 日志失败不得影响窗口保持可见 */ }
        try
        {
            MessageBox.Show(_mainWindow, L10n.F("Tray_UnavailableOnMinimize", reason),
                L10n.T("Tray_UnavailableTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            try { _logger?.Log("ERROR", "显示托盘不可用提示失败", new { error = ex.Message }); } catch { }
        }
    }

    /// <summary>托盘“退出”、更新安装重启与主窗口 X 关闭共用的唯一显式退出入口：
    /// 先置退出态（幂等，只有首次返回 true），再关闭窗口并停止后台资源；
    /// 若正处在主窗口 Closing 事件内（X 关闭），窗口关闭已在进行，不再重入 Close。</summary>
    private void ExitApplication()
    {
        if (!_windowLifecycle.TryRequestExit()) return;
        if (_closingForExit)
        {
            // X 关闭路径：窗口正在关闭，排队到当前事件处理结束后再退出应用
            Dispatcher.BeginInvoke(new Action(Shutdown), DispatcherPriority.Background);
            return;
        }
        try { _mainWindow?.Close(); } catch { /* 窗口可能已关闭；仍继续应用退出清理 */ }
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

    private static bool IsUpdateHelperAlive(UpdatePendingState pending) =>
        pending.HelperPid is > 0 and <= int.MaxValue &&
        UpdateHealthHandshake.IsProcessIdentityAlive((int)pending.HelperPid, pending.HelperStartTimeUtcTicks);

    /// <summary>
    /// 辅助进程异常退出后的自愈入口：
    /// recoverOnly=true 等待/终止当前异常新进程后回滚并重启旧版；recoverOnly=false 启动 WatchOnly 看护当前主实例。
    /// 任何启动失败都只记录日志，不删除备份/待确认状态。
    /// </summary>
    private static bool TryStartUpdateRecoveryHelper(UpdatePendingState pending, string updateDir,
        bool recoverOnly, JsonLineLogger logger)
    {
        try
        {
            string scriptPath = !string.IsNullOrWhiteSpace(pending.ScriptPath) && File.Exists(pending.ScriptPath)
                ? pending.ScriptPath
                : Path.Combine(updateDir, "apply_update.ps1");
            if (!File.Exists(scriptPath))
            {
                logger.Log("ERROR", "恢复辅助脚本缺失，无法自动接续；备份已保留", new { scriptPath, backup = pending.BackupDir });
                return false;
            }
            string pendingPath = string.IsNullOrWhiteSpace(pending.PendingState)
                ? Path.Combine(updateDir, "pending-update.json")
                : pending.PendingState;
            string logFile = Path.Combine(updateDir, "install.log");
            string skipDirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(updateDir));
            if (string.IsNullOrWhiteSpace(skipDirName)) skipDirName = "updates";
            string appExe = !string.IsNullOrWhiteSpace(pending.AppExe) ? pending.AppExe : Environment.ProcessPath ?? "";
            long startTicks = UpdateHealthHandshake.GetCurrentProcessStartTimeUtcTicks();
            string args = "-NoProfile -ExecutionPolicy Bypass -File " + QuoteArgument(scriptPath) +
                " -AppDir " + QuoteArgument(pending.AppDir) +
                " -StagingAppDir " + QuoteArgument(pending.StagingAppDir) +
                " -BackupDir " + QuoteArgument(pending.BackupDir) +
                " -AppPid " + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                " -AppStartTimeUtcTicks " + startTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                " -AppExe " + QuoteArgument(appExe) +
                " -LogFile " + QuoteArgument(logFile) +
                " -SkipDirName " + QuoteArgument(skipDirName) +
                " -UpdateToken " + QuoteArgument(pending.Token) +
                " -HealthMarker " + QuoteArgument(pending.HealthMarker) +
                " -PendingState " + QuoteArgument(pendingPath) +
                " -HealthTimeoutSeconds " + UpdateHealthHandshake.DefaultHealthTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                (recoverOnly ? " -RecoverOnly" : " -WatchOnly");
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process? helper = Process.Start(psi);
            if (helper is null) return false;
            logger.Log("INFO", recoverOnly ? "已启动更新回滚恢复辅助进程" : "已启动更新健康看护辅助进程",
                new { helperPid = helper.Id, token = pending.Token, backup = pending.BackupDir });
            return true;
        }
        catch (Exception ex)
        {
            logger.Log("ERROR", "启动更新恢复/看护辅助进程异常；备份与待恢复状态已保留", new { error = ex.Message });
            return false;
        }
    }

    private static string QuoteArgument(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}

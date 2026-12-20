using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using GasM.Core.App;
using GasM.Core.Localization;

namespace GasM.App;

/// <summary>
/// 系统托盘图标：隐藏 WinForms 消息窗口 + 直接 Shell_NotifyIcon 调用。
/// 与 WinForms NotifyIcon 不同，本实现能拿到 shell 对每次 NIM_ADD/NIM_MODIFY/NIM_DELETE 的真实返回值
/// 并写入日志，使"图标不显示"可以区分应用侧与 shell 侧原因；
/// 并处理 TaskbarCreated 广播，在 Explorer 重启后自动重新注册。
/// 注册失败时（典型原因：Explorer/通知区域未运行）按 15 秒周期自动重试，成功后停止；
/// 失败日志含 GetLastError、Shell_TrayWnd 窗口与 explorer 进程三项归因证据，
/// 前 3 次失败逐次详记，之后每第 20 次记一次（防日志洪水）。
/// 窗口句柄经 .NET 内部路径创建（隐藏顶层窗口，从不 Show：无任务栏按钮，但能收到广播）。
/// 必须在 UI 线程构造与释放；回调同样在 UI 线程派发。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    // ---- Shell_NotifyIcon 消息 ----
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    // ---- NOTIFYICONDATA.uFlags ----
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    // ---- 托盘回调中的鼠标事件 ----
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint TrayId = 0x47415301; // "GAS" + 1
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);

    private readonly Action _onShowWindow;
    private readonly Action _onExit;
    private readonly JsonLineLogger? _logger;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _showItem;
    private readonly ToolStripMenuItem _exitItem;
    private readonly Icon _appIcon;
    private readonly bool _ownsAppIcon;
    private readonly uint _trayCallbackMsg;
    private readonly uint _taskbarCreatedMsg;
    private readonly TrayMessageForm _form;
    private bool _registered;
    private bool _disposed;
    private DispatcherTimer? _retryTimer;
    private int _retryCount;

    /// <summary>shell 是否接受了托盘注册（NIM_ADD 返回值）。</summary>
    public bool IsRegistered => _registered;

    /// <summary>最近一次托盘注册失败原因（成功注册后清空）；供主窗口关闭被阻止时向用户展示。</summary>
    public string? LastRegistrationError { get; private set; }

    public TrayIcon(Action onShowWindow, Action onExit, JsonLineLogger? logger = null)
    {
        _onShowWindow = onShowWindow ?? throw new ArgumentNullException(nameof(onShowWindow));
        _onExit = onExit ?? throw new ArgumentNullException(nameof(onExit));
        _logger = logger;

        _menu = new ContextMenuStrip();
        _showItem = new ToolStripMenuItem(L10n.T("Tray_Show"));
        _showItem.Click += (_, _) => _onShowWindow();
        _exitItem = new ToolStripMenuItem(L10n.T("Tray_Exit"));
        _exitItem.Click += (_, _) => _onExit();
        _menu.Items.Add(_showItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _appIcon = LoadAppIcon(out _ownsAppIcon);

        _trayCallbackMsg = RegisterWindowMessage("GasM.TrayIcon.Callback");
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        if (_trayCallbackMsg == 0)
            _logger?.Log("WARN", "托盘回调消息注册失败（RegisterWindowMessage 返回 0）");

        _form = new TrayMessageForm(OnWindowMessage);
        IntPtr hwnd = _form.Handle; // 强制创建句柄；窗口保持隐藏（从不 Show）
        if (hwnd == IntPtr.Zero)
            throw new ExternalException("托盘消息窗口句柄创建失败");
        // 语言切换即时刷新托盘菜单与悬停提示（必须在 UI 线程触发；语言切换来自设置页 UI 线程）
        L10n.LanguageChanged += OnLanguageChanged;

        RegisterTrayIcon("初始注册", verbose: true);
        if (!_registered)
            StartRetryTimer();
    }

    /// <summary>加载嵌入的应用图标；失败时记录具体异常并回退系统图标（回退仅为兜底，日志必须可见）。</summary>
    private Icon LoadAppIcon(out bool ownsIcon)
    {
        ownsIcon = false;
        try
        {
            var info = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (info?.Stream == null)
                throw new InvalidOperationException("找不到嵌入资源 Assets/app.ico");
            using var ms = new MemoryStream();
            info.Stream.CopyTo(ms);
            ms.Position = 0;
            ownsIcon = true;
            return new Icon(ms);
        }
        catch (Exception ex)
        {
            _logger?.Log("WARN", "应用托盘图标加载失败，回退系统图标", new { error = ex.Message, detail = ex.ToString() });
            return SystemIcons.Application; // 系统共享图标，不得 Dispose
        }
    }

    private void RegisterTrayIcon(string reason, bool verbose)
    {
        if (_disposed || _form.IsDisposed) return;
        try
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _form.Handle,
                uID = TrayId,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = _trayCallbackMsg,
                hIcon = _appIcon.Handle,
                szTip = L10n.T("Tray_Tip"),
            };
            bool ok = Shell_NotifyIcon(NIM_ADD, ref nid);
            _registered = ok;
            if (ok)
            {
                LastRegistrationError = null;
                _logger?.Log("INFO", "托盘图标注册成功", new
                {
                    reason,
                    hwnd = $"0x{_form.Handle.ToInt64():X}",
                    uId = TrayId,
                    iconSize = $"{_appIcon.Width}x{_appIcon.Height}",
                });
            }
            else
            {
                int lastError = Marshal.GetLastWin32Error();
                LastRegistrationError = L10n.F("Tray_RegisterFailedReason", $"0x{(uint)lastError:X8}");
                if (verbose)
                    LogRegistrationFailure(reason, lastError);
            }
        }
        catch (Exception ex)
        {
            _registered = false;
            LastRegistrationError = $"{ex.GetType().Name}: {ex.Message}";
            if (verbose)
                _logger?.Log("ERROR", "托盘图标注册异常", new { reason, error = ex.Message, detail = ex.ToString() });
        }
    }

    /// <summary>注册失败归因日志：GetLastError + Shell_TrayWnd 窗口存在性 + explorer 进程存在性。</summary>
    private void LogRegistrationFailure(string reason, int lastError)
    {
        IntPtr trayWnd = IntPtr.Zero;
        string trayWndText;
        try
        {
            trayWnd = FindWindowW("Shell_TrayWnd", null);
            trayWndText = trayWnd == IntPtr.Zero ? "不存在" : $"0x{trayWnd.ToInt64():X}";
        }
        catch (Exception ex)
        {
            trayWndText = $"查询异常: {ex.Message}";
        }
        bool explorerRunning;
        try
        {
            explorerRunning = Process.GetProcessesByName("explorer").Length > 0;
        }
        catch
        {
            explorerRunning = false;
        }
        string attribution = (!explorerRunning || trayWnd == IntPtr.Zero)
            ? "shell（Explorer/通知区域）未运行——注册必然失败；本程序将周期重试，Explorer 就绪后自动成功"
            : "shell 正在运行但拒绝注册——通知区域可能处于异常状态；重启 Explorer 可恢复";
        _logger?.Log("ERROR", "shell 拒绝托盘图标注册（Shell_NotifyIcon NIM_ADD 返回 FALSE）", new
        {
            reason,
            lastError,
            shellTrayWnd = trayWndText,
            explorerProcessRunning = explorerRunning,
            hwnd = $"0x{_form.Handle.ToInt64():X}",
            uId = TrayId,
            iconHandle = $"0x{_appIcon.Handle.ToInt64():X}",
            attribution,
        });
    }

    /// <summary>语言切换：即时更新托盘右键菜单与悬停提示（不重建托盘图标、不改变注册状态）。</summary>
    private void OnLanguageChanged()
    {
        if (_disposed) return;
        try
        {
            _showItem.Text = L10n.T("Tray_Show");
            _exitItem.Text = L10n.T("Tray_Exit");
            if (!_registered || _form.IsDisposed) return;
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _form.Handle,
                uID = TrayId,
                uFlags = NIF_TIP,
                szTip = L10n.T("Tray_Tip"),
            };
            Shell_NotifyIcon(NIM_MODIFY, ref nid);
        }
        catch (Exception ex)
        {
            _logger?.Log("WARN", "托盘菜单语言刷新失败", new { error = ex.Message });
        }
    }

    // ---------- 注册失败后的周期重试 ----------

    private void StartRetryTimer()
    {
        if (_disposed || _retryTimer != null) return;
        _retryCount = 0;
        _retryTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = RetryInterval,
        };
        _retryTimer.Tick += (_, _) => RetryRegister();
        _retryTimer.Start();
    }

    private void StopRetryTimer()
    {
        if (_retryTimer == null) return;
        _retryTimer.Stop(); // 已停止的 DispatcherTimer 不会再触发 Tick；释放引用后可被 GC
        _retryTimer = null;
    }

    private void RetryRegister()
    {
        if (_disposed || _form.IsDisposed)
        {
            StopRetryTimer();
            return;
        }
        if (_registered)
        {
            _logger?.Log("INFO", "托盘图标周期重试成功，已停止重试", new { attempts = _retryCount });
            StopRetryTimer();
            return;
        }
        _retryCount++;
        // 前 3 次逐次详记，之后每第 20 次详记一次（防日志洪水）
        bool verbose = _retryCount <= 3 || _retryCount % 20 == 1;
        RegisterTrayIcon($"周期重试 #{_retryCount}", verbose);
        if (_registered)
        {
            _logger?.Log("INFO", "托盘图标周期重试成功，已停止重试", new { attempts = _retryCount });
            StopRetryTimer();
        }
    }

    private void OnWindowMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == _trayCallbackMsg)
        {
            HandleTrayCallback(lParam);
            return;
        }
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _logger?.Log("INFO", "收到 TaskbarCreated 广播（shell 已重启），尝试重新注册托盘图标", new { reason = "shell restart" });
            RegisterTrayIcon("shell 重启后重注册", verbose: true);
            if (!_registered)
                StartRetryTimer();
        }
    }

    private void HandleTrayCallback(IntPtr lParam)
    {
        // 约定：lParam 携带鼠标事件；个别 shell 实现把事件放在低字——两种都兼容
        int ev = unchecked((int)(lParam.ToInt64() & 0xFFFF_FFFF));
        if (ev is not (WM_LBUTTONDBLCLK or WM_RBUTTONUP or WM_CONTEXTMENU))
            ev &= 0xFFFF;
        try
        {
            switch (ev)
            {
                case WM_LBUTTONDBLCLK:
                    _onShowWindow();
                    break;
                case WM_RBUTTONUP:
                case WM_CONTEXTMENU:
                    _menu.Show(Cursor.Position);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "托盘回调处理异常", new { mouseEvent = ev, error = ex.Message, detail = ex.ToString() });
        }
    }

    /// <summary>显示气泡提示（3 秒）。未注册或已释放时静默跳过；异常记录日志。</summary>
    public void ShowBalloon(string title, string text)
    {
        if (_disposed || !_registered || _form.IsDisposed) return;
        try
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _form.Handle,
                uID = TrayId,
                uFlags = NIF_INFO,
                szInfo = text ?? string.Empty,
                uTimeoutOrVersion = 3000,
                szInfoTitle = title ?? string.Empty,
                dwInfoFlags = NIIF_INFO,
            };
            Shell_NotifyIcon(NIM_MODIFY, ref nid);
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "托盘气泡显示异常", new { error = ex.Message, detail = ex.ToString() });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        L10n.LanguageChanged -= OnLanguageChanged;
        StopRetryTimer();

        try
        {
            if (!_form.IsDisposed && _registered)
            {
                try
                {
                    var nid = new NOTIFYICONDATA
                    {
                        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                        hWnd = _form.Handle,
                        uID = TrayId,
                        uFlags = NIF_MESSAGE,
                    };
                    bool ok = Shell_NotifyIcon(NIM_DELETE, ref nid);
                    _logger?.Log(ok ? "INFO" : "WARN", ok ? "托盘图标已移除" : "托盘图标移除失败", new { shellResult = ok });
                }
                catch (Exception ex)
                {
                    _logger?.Log("ERROR", "托盘图标移除异常", new { error = ex.Message, detail = ex.ToString() });
                }
                _registered = false;
            }
        }
        catch (Exception ex)
        {
            _logger?.Log("ERROR", "托盘清理异常", new { error = ex.Message, detail = ex.ToString() });
        }
        finally
        {
            try { _form.Dispose(); } catch { } // 销毁消息窗口
            try { _menu.Dispose(); } catch { }
            if (_ownsAppIcon)
            {
                try { _appIcon.Dispose(); } catch { }
            }
            // SystemIcons.Application 为系统共享资源，不得 Dispose
        }
    }

    /// <summary>隐藏托盘消息窗口：承接 shell 托盘回调与 TaskbarCreated 广播。</summary>
    private sealed class TrayMessageForm : Form
    {
        private readonly Action<uint, IntPtr, IntPtr> _handler;

        public TrayMessageForm(Action<uint, IntPtr, IntPtr> handler)
        {
            _handler = handler;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000); // 双保险：即使被误显示也在屏幕外
            Size = new Size(0, 0);
        }

        protected override void WndProc(ref Message m)
        {
            _handler((uint)m.Msg, m.WParam, m.LParam);
            base.WndProc(ref m);
        }
    }

    // ---- Win32 互操作 ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);
}

using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GasM.Core.App;

namespace GasM.App;

/// <summary>
/// 系统托盘图标：隐藏 WinForms 消息窗口 + 直接 Shell_NotifyIcon 调用。
/// 与 WinForms NotifyIcon 不同，本实现能拿到 shell 对每次 NIM_ADD/NIM_MODIFY/NIM_DELETE 的真实返回值
/// 并写入日志，使"图标不显示"可以区分应用侧与 shell 侧原因；
/// 并处理 TaskbarCreated 广播，在 Explorer 重启后自动重新注册。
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
    private const string TipText = "Git Auto Sync Manager";

    private readonly Action _onShowWindow;
    private readonly Action _onExit;
    private readonly JsonLineLogger? _logger;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _appIcon;
    private readonly bool _ownsAppIcon;
    private readonly uint _trayCallbackMsg;
    private readonly uint _taskbarCreatedMsg;
    private readonly TrayMessageForm _form;
    private bool _registered;
    private bool _disposed;

    /// <summary>shell 是否接受了托盘注册（NIM_ADD 返回值）。</summary>
    public bool IsRegistered => _registered;

    public TrayIcon(Action onShowWindow, Action onExit, JsonLineLogger? logger = null)
    {
        _onShowWindow = onShowWindow ?? throw new ArgumentNullException(nameof(onShowWindow));
        _onExit = onExit ?? throw new ArgumentNullException(nameof(onExit));
        _logger = logger;

        _menu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => _onShowWindow();
        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => _onExit();
        _menu.Items.Add(showItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _appIcon = LoadAppIcon(out _ownsAppIcon);

        _trayCallbackMsg = RegisterWindowMessage("GasM.TrayIcon.Callback");
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        if (_trayCallbackMsg == 0)
            _logger?.Log("WARN", "托盘回调消息注册失败（RegisterWindowMessage 返回 0）");

        _form = new TrayMessageForm(OnWindowMessage);
        IntPtr hwnd = _form.Handle; // 强制创建句柄；窗口保持隐藏（从不 Show）
        if (hwnd == IntPtr.Zero)
            throw new ExternalException("托盘消息窗口句柄创建失败");

        RegisterTrayIcon("初始注册");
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

    private void RegisterTrayIcon(string reason)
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
                szTip = TipText,
            };
            bool ok = Shell_NotifyIcon(NIM_ADD, ref nid);
            _registered = ok;
            if (ok)
            {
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
                _logger?.Log("ERROR", "shell 拒绝托盘图标注册（Shell_NotifyIcon NIM_ADD 返回 FALSE）", new
                {
                    reason,
                    hwnd = $"0x{_form.Handle.ToInt64():X}",
                    uId = TrayId,
                    iconHandle = $"0x{_appIcon.Handle.ToInt64():X}",
                    hint = "通常由 Explorer/通知区域异常状态导致；重启 Explorer 或重启系统可恢复；本程序收到 TaskbarCreated 广播时会自动重新注册",
                });
            }
        }
        catch (Exception ex)
        {
            _registered = false;
            _logger?.Log("ERROR", "托盘图标注册异常", new { reason, error = ex.Message, detail = ex.ToString() });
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
            RegisterTrayIcon("shell 重启后重注册");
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

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);
}
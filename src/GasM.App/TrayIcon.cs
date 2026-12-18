using System.Drawing;
using System.Windows.Forms;

namespace GasM.App;

/// <summary>
/// 系统托盘图标（WinForms NotifyIcon，框架自带，零 NuGet 依赖）。
/// 必须在 UI 线程构造与释放；回调同样在 UI 线程触发。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private bool _disposed;

    public TrayIcon(Action onShowWindow, Action onExit)
    {
        var menu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => onShowWindow();
        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => onExit();
        menu.Items.Add(showItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Git Auto Sync Manager",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _notifyIcon.DoubleClick += (_, _) => onShowWindow();
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;
        try { _notifyIcon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
        }
        catch { }
    }
}
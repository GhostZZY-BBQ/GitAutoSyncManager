using System.ComponentModel;
using System.Windows.Media;
using GasM.Core.App;
using GasM.Core.Models;

namespace GasM.App;

/// <summary>
/// 仓库行视图模型：显示数据始终从 EngineHost/数据库实时读取（不缓存过期值），
/// 引擎状态变化时由主窗口调用 Refresh() 重读并刷新全部绑定。
/// </summary>
public sealed class RepoRow : INotifyPropertyChanged
{
    private readonly EngineHost _host;
    private RepoInfo _repo;

    public event PropertyChangedEventHandler? PropertyChanged;

    public long RepoId { get; }

    public RepoRow(EngineHost host, RepoInfo repo)
    {
        _host = host;
        _repo = repo;
        RepoId = repo.Id;
    }

    public string Name => _repo.Name;
    public string PathText => _repo.Path;

    /// <summary>有会话时取引擎实时状态；无会话（已禁用）时取数据库持久化状态。</summary>
    public RepoState State => _host.Get(RepoId) is { } s ? s.Engine.State : _repo.State;

    public string StateText => UiStateText(State);
    public System.Windows.Media.Brush StateBrush => UiStateBrush(State);
    public System.Windows.Media.Brush StateTagBackground => UiStateTagBackground(State);
    public string LastSyncText => _repo.LastSyncAt is { } t ? t.ToLocalTime().ToString("MM-dd HH:mm:ss") : "—";
    public bool AutoCommit => _repo.AutoCommit;
    public bool AutoPush => _repo.AutoPush;
    public bool Enabled => _repo.Enabled;

    /// <summary>有运行中会话时才可"立即同步"。</summary>
    public bool CanSync => _host.Get(RepoId) != null;

    public string PauseResumeText => State == RepoState.Paused ? "恢复" : "暂停";

    /// <summary>重读数据库记录并刷新全部绑定（引擎状态变化/设置更新后调用）。仓库已移除或宿主已停止时静默返回。</summary>
    public void Refresh()
    {
        RepoInfo? fresh;
        try { fresh = _host.GetRepo(RepoId); }
        catch { return; } // 宿主已停止
        if (fresh == null) return; // 仓库已移除
        _repo = fresh;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    internal static string UiStateText(RepoState s) => s switch
    {
        RepoState.Idle => "空闲",
        RepoState.Watching => "监控中",
        RepoState.Debouncing => "防抖等待",
        RepoState.Checking => "检查中",
        RepoState.Committing => "提交中",
        RepoState.Pushing => "推送中",
        RepoState.Paused => "已暂停",
        RepoState.Conflict => "冲突",
        RepoState.Error => "错误",
        _ => s.ToString(),
    };

    /// <summary>状态文字/圆点颜色（浅色主题，仅用于表达状态）：
    /// 正常绿、进行中蓝、已暂停橙黄、冲突/错误红、其余中性灰。</summary>
    internal static System.Windows.Media.Brush UiStateBrush(RepoState s)
    {
        string hex = s switch
        {
            RepoState.Watching => "#15803D",
            RepoState.Paused => "#B45309",
            RepoState.Conflict or RepoState.Error => "#DC2626",
            RepoState.Debouncing or RepoState.Checking or RepoState.Committing or RepoState.Pushing => "#2563EB",
            _ => "#6B7280",
        };
        return Freeze(hex);
    }

    /// <summary>状态标签底色（与 UiStateBrush 同语义的浅色底）。</summary>
    internal static System.Windows.Media.Brush UiStateTagBackground(RepoState s)
    {
        string hex = s switch
        {
            RepoState.Watching => "#E8F5EC",
            RepoState.Paused => "#FCF3E0",
            RepoState.Conflict or RepoState.Error => "#FCEAEA",
            RepoState.Debouncing or RepoState.Checking or RepoState.Committing or RepoState.Pushing => "#EAF1FE",
            _ => "#F1F2F4",
        };
        return Freeze(hex);
    }

    private static System.Windows.Media.Brush Freeze(string hex)
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
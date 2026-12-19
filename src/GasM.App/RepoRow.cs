using System.ComponentModel;
using System.Windows.Media;
using GasM.Core.App;
using GasM.Core.Localization;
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
    public bool Enabled => _repo.Enabled;

    // ---------- 未推送计数（本地计算，不联网） ----------

    private int? _aheadCount;

    /// <summary>本地领先远端的提交数；null=无推送目标或计算失败，0 或正数=真实计数。</summary>
    public int? AheadCount => _aheadCount;

    /// <summary>有未推送提交时显示"未推送 N"，否则空字符串。</summary>
    public string AheadText => _aheadCount is int n && n > 0 ? L10n.F("Repo_UnpushedCount", n) : "";

    /// <summary>是否显示未推送徽标（AheadText 非空）。</summary>
    public bool HasAhead => _aheadCount is int n && n > 0;

    // ---------- 最后错误（RepoInfo.LastError，持久化于数据库） ----------

    /// <summary>最后一次错误文本（引擎写入，可能为 null/空）。</summary>
    public string LastErrorText => string.IsNullOrWhiteSpace(_repo.LastError) ? "" : L10n.Runtime(_repo.LastError);

    /// <summary>是否显示错误行（LastErrorText 非空）。</summary>
    public bool HasError => !string.IsNullOrWhiteSpace(_repo.LastError);

    /// <summary>
    /// 异步刷新未推送计数（EngineHost.GetPushBacklogAsync：本地 git 计算，不联网）。
    /// 宿主已停止、会话不存在或计算失败时保持旧值，不抛异常。
    /// 必须在 UI 线程调用（await 续体回到调用方上下文，直接更新绑定属性）。
    /// </summary>
    public async Task RefreshAheadAsync()
    {
        int? ahead;
        try { ahead = await _host.GetPushBacklogAsync(RepoId); }
        catch { return; } // 宿主已停止
        _aheadCount = ahead;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AheadCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AheadText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasAhead)));
    }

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
        RepoState.Idle => L10n.T("State_Idle"),
        RepoState.Watching => L10n.T("State_Watching"),
        RepoState.Debouncing => L10n.T("State_Debouncing"),
        RepoState.Checking => L10n.T("State_Checking"),
        RepoState.Committing => L10n.T("State_Committing"),
        RepoState.Pushing => L10n.T("State_Pushing"),
        RepoState.Paused => L10n.T("State_Paused"),
        RepoState.Conflict => L10n.T("State_Conflict"),
        RepoState.Error => L10n.T("State_Error"),
        _ => s.ToString(),
    };

    /// <summary>语言切换后通知界面重新读取状态/计数等计算属性。</summary>
    public void RefreshLanguage() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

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

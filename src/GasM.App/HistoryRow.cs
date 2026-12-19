using GasM.Core.Models;

// WPF/WinForms 双 SDK 隐式 using 并存，显式别名避免二义性
using Brush = System.Windows.Media.Brush;

namespace GasM.App;

/// <summary>
/// 历史行视图模型：把数据库中的 HistoryEvent 转成展示文本与状态颜色。
/// 数据全部来自 SyncEngine 真实落库的历史记录（GasM.Core 的 HistoryRepository），无模拟数据。
/// </summary>
public sealed class HistoryRow
{
    public long Id { get; init; }
    public string TimeText { get; init; } = "";
    public string RepoName { get; init; } = "";
    public string KindText { get; init; } = "";
    public string Message { get; init; } = "";

    /// <summary>详情文本（可能为 null），作为行 ToolTip 展示。</summary>
    public string? Detail { get; init; }

    public Brush KindBrush { get; init; } = System.Windows.Media.Brushes.Transparent;
    public Brush KindBackground { get; init; } = System.Windows.Media.Brushes.Transparent;

    /// <summary>HistoryKind → 中文标签。</summary>
    internal static string KindLabel(HistoryKind k) => k switch
    {
        HistoryKind.Info => "信息",
        HistoryKind.UserAction => "用户操作",
        HistoryKind.Commit => "提交",
        HistoryKind.Push => "推送",
        HistoryKind.ManualUpload => "手动上传",
        HistoryKind.ScheduledUpload => "定时上传",
        HistoryKind.PushFailed => "推送失败",
        HistoryKind.Retry => "重试",
        HistoryKind.Conflict => "冲突",
        HistoryKind.SecurityBlock => "安全拦截",
        HistoryKind.Excluded => "已排除",
        HistoryKind.Error => "错误",
        _ => k.ToString(),
    };

    /// <summary>
    /// HistoryKind → 状态颜色（仅用于表达状态）：
    /// 成功类（提交/推送）绿色；重试为警告橙黄；错误/推送失败/冲突/安全拦截为红色；其余中性灰。
    /// </summary>
    internal static (Brush Text, Brush Background) KindColors(HistoryKind k)
    {
        string textHex;
        string bgHex;
        switch (k)
        {
            case HistoryKind.Commit:
            case HistoryKind.Push:
            case HistoryKind.ManualUpload:
            case HistoryKind.ScheduledUpload:
                textHex = "#FF15803D"; bgHex = "#FFE8F5EC"; break;
            case HistoryKind.Retry:
                textHex = "#FFB45309"; bgHex = "#FFFCF3E0"; break;
            case HistoryKind.Error:
            case HistoryKind.PushFailed:
            case HistoryKind.Conflict:
            case HistoryKind.SecurityBlock:
                textHex = "#FFDC2626"; bgHex = "#FFFCEAEA"; break;
            default:
                textHex = "#FF6B7280"; bgHex = "#FFF1F2F4"; break;
        }
        return (Freeze(textHex), Freeze(bgHex));
    }

    private static Brush Freeze(string hex)
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
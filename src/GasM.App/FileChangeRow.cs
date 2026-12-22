using System.ComponentModel;
using GasM.Core.Localization;
using GasM.Core.Upload;

namespace GasM.App;

/// <summary>
/// 「文件变更」页的行视图模型：一条未提交变更对应一行。
/// 勾选状态变化时通过 PropertyChanged(nameof(IsChecked)) 通知主窗口更新"已选 N"摘要；
/// 状态/路径文本按当前语言实时计算（语言切换后整页重载，见 MainWindow.RefreshFileChanges）。
/// </summary>
public sealed class FileChangeRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public long RepoId { get; }

    /// <summary>当前路径（相对仓库根；重命名时为新路径）。</summary>
    public string Path { get; }

    public FileChangeKind Kind { get; }

    /// <summary>重命名/复制时的原路径；其余为 null。</summary>
    public string? OrigPath { get; }

    private bool _isChecked;

    /// <summary>是否勾选上传（默认不勾选：选择性上传必须显式选择，防止误提交）。</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public FileChangeRow(long repoId, string path, FileChangeKind kind, string? origPath)
    {
        RepoId = repoId;
        Path = path;
        Kind = kind;
        OrigPath = origPath;
    }

    /// <summary>状态文字（按当前语言取本地化键）。</summary>
    public string StatusText => Kind switch
    {
        FileChangeKind.Added => L10n.T("Files_Status_Added"),
        FileChangeKind.Modified => L10n.T("Files_Status_Modified"),
        FileChangeKind.Deleted => L10n.T("Files_Status_Deleted"),
        FileChangeKind.Renamed => L10n.T("Files_Status_Renamed"),
        _ => L10n.T("Files_Status_Unknown"),
    };

    /// <summary>显示路径：重命名/复制显示"原路径 → 新路径"，其余显示当前路径。</summary>
    public string DisplayPath => Kind == FileChangeKind.Renamed && !string.IsNullOrEmpty(OrigPath)
        ? OrigPath + " → " + Path
        : Path;
}
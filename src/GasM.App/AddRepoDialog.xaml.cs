using System.IO;
using System.Windows;
using GasM.Core.Localization;
using GasM.Core.Models;
using Microsoft.Win32;

using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>添加仓库对话框：路径 + 名称（v3：无每仓库上传开关；提交与推送由自动扫描上传/一键上传统一处理）。git 有效性由 EngineHost.AddRepoAsync 校验。</summary>
public partial class AddRepoDialog : Window
{
    /// <summary>点击"添加"且校验通过后非 null。</summary>
    public RepoInfo? Result { get; private set; }

    public AddRepoDialog() => InitializeComponent();

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L10n.T("AddRepo_FolderDialogTitle") };
        if (dlg.ShowDialog(this) == true)
        {
            PathBox.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
                NameBox.Text = Path.GetFileName(dlg.FolderName.TrimEnd('\\', '/'));
        }
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        string path = PathBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(this, L10n.T("AddRepo_PathRequired"), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, L10n.F("AddRepo_PathNotExist", path), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(NameBox.Text)
            ? Path.GetFileName(path.TrimEnd('\\', '/'))
            : NameBox.Text.Trim();

        Result = new RepoInfo
        {
            Name = name,
            Path = Path.GetFullPath(path),
            Enabled = true,
        };
        DialogResult = true;
    }
}

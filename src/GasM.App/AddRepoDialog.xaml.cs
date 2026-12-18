using System.IO;
using System.Windows;
using GasM.Core.Models;
using Microsoft.Win32;

using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>添加仓库对话框：路径 + 名称 + 自动提交/自动推送开关。git 有效性由 EngineHost.AddRepoAsync 校验。</summary>
public partial class AddRepoDialog : Window
{
    /// <summary>点击"添加"且校验通过后非 null。</summary>
    public RepoInfo? Result { get; private set; }

    public AddRepoDialog() => InitializeComponent();

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择仓库文件夹" };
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
            MessageBox.Show(this, "请输入仓库路径", "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, "路径不存在: " + path, "Git Auto Sync Manager",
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
            AutoCommit = AutoCommitCheck.IsChecked == true,
            AutoPush = AutoPushCheck.IsChecked == true,
            Enabled = true,
        };
        DialogResult = true;
    }
}
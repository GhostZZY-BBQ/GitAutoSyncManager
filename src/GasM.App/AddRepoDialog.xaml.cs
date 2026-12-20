using System.IO;
using System.Windows;
using GasM.Core.App;
using GasM.Core.Localization;
using GasM.Core.Models;
using Microsoft.Win32;

using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>添加仓库对话框：路径 + 名称（v3：无每仓库上传开关；提交与推送由自动扫描上传/一键上传统一处理）。
/// 按钮与 Enter（IsDefault）共用 OnAddClick；输入预处理后通过注入的 EngineHost.AddRepoAsync 完成 Git 有效性/重复校验与添加。
/// 校验或添加失败时对话框保持打开且不改动用户输入。</summary>
public partial class AddRepoDialog : Window
{
    private readonly Func<RepoInfo, Task> _addRepoAsync;
    private bool _submitting;

    /// <summary>点击"添加"且校验通过后非 null。</summary>
    public RepoInfo? Result { get; private set; }

    public AddRepoDialog(Func<RepoInfo, Task> addRepoAsync)
    {
        _addRepoAsync = addRepoAsync ?? throw new ArgumentNullException(nameof(addRepoAsync));
        InitializeComponent();
    }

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

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (_submitting) return;

        AddRepoInputResult input;
        try
        {
            input = AddRepoInput.Resolve(PathBox.Text, NameBox.Text);
        }
        catch (Exception ex)
        {
            ShowAddFailed(ex);
            return;
        }

        if (input.Status == AddRepoInputStatus.PathRequired)
        {
            MessageBox.Show(this, L10n.T("AddRepo_PathRequired"), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (input.Status == AddRepoInputStatus.PathNotExist)
        {
            MessageBox.Show(this, L10n.F("AddRepo_PathNotExist", input.DisplayPath), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (input.Repo is not { } repo)
        {
            ShowAddFailed(new InvalidOperationException("Invalid add-repository input result."));
            return;
        }

        _submitting = true;
        AddButton.IsEnabled = false;
        try
        {
            await _addRepoAsync(repo);
            Result = repo;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowAddFailed(ex);
        }
        finally
        {
            _submitting = false;
            AddButton.IsEnabled = true;
        }
    }

    private void ShowAddFailed(Exception ex)
    {
        MessageBox.Show(this, L10n.F("AddRepo_Failed", ex.Message), "Git Auto Sync Manager",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}

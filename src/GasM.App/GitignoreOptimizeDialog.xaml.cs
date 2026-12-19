using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GasM.Core.Gitignore;
using GasM.Core.Localization;

// UseWindowsForms 全局引入 System.Windows.Forms，与 WPF 的 MessageBox/Application 二义；按 AddRepoDialog 约定加别名。
using MessageBox = System.Windows.MessageBox;

namespace GasM.App;

/// <summary>
/// Gitignore 智能优化对话框：展示项目类型检测、拟新增规则预览（按分节）、已跟踪文件影响与备份说明；
/// 用户确认后应用（先备份原文件再写入，并用 git check-ignore 验证）。绝不自动取消跟踪/删除/提交/推送。
/// </summary>
public partial class GitignoreOptimizeDialog : Window
{
    private readonly string _repoPath;
    private GitignoreOptimizationPlan? _plan;
    private bool _canApply;

    public GitignoreOptimizeDialog(string repoPath)
    {
        InitializeComponent();
        _repoPath = repoPath;
        BuildPreview();
        Loaded += OnLoadedAsync;
    }

    // ---------- 预览（纯计算，构造时同步完成） ----------

    private void BuildPreview()
    {
        var plan = GitignoreOptimizer.Plan(_repoPath);
        _plan = plan;

        RepoPathText.Text = plan.RepoPath;

        TemplateText.Text = plan.SelectedTemplates.Count == 0
            ? L10n.T("Gitignore_NoTemplate")
            : string.Join(L10n.T("Gitignore_TemplatesJoin"), plan.SelectedTemplates.Select(t => t.DisplayName));

        OriginalText.Text = plan.HadOriginal
            ? L10n.F("Gitignore_OriginalExists", CountRules(plan.OriginalContent), plan.AlreadyPresentCount)
            : L10n.T("Gitignore_NoOriginal");

        AdditionsHeader.Text = plan.Additions.Count == 0
            ? L10n.T("Gitignore_NoAdditionsHeader")
            : L10n.F("Gitignore_AdditionsHeader", plan.Additions.Count);

        AdditionsPanel.Children.Clear();
        if (plan.Additions.Count == 0)
        {
            AdditionsPanel.Children.Add(MakeHint(L10n.T("Gitignore_NothingToAddHint")));
        }
        else
        {
            foreach (var group in plan.Additions.GroupBy(a => a.Section))
            {
                AdditionsPanel.Children.Add(MakeSectionHeader(group.Key));
                foreach (var a in group)
                    AdditionsPanel.Children.Add(MakeRule(a.Rule, dangerous: false));
            }
        }

        if (plan.RejectedDangerousRules.Count > 0)
        {
            AdditionsPanel.Children.Add(MakeHint(
                L10n.F("Gitignore_SafetyGuard", plan.RejectedDangerousRules.Count)));
            foreach (var r in plan.RejectedDangerousRules.Take(8))
                AdditionsPanel.Children.Add(MakeRule(r, dangerous: true));
        }

        BackupText.Text = plan.HadOriginal
            ? L10n.T("Gitignore_BackupExists")
            : L10n.T("Gitignore_BackupNone");

        _canApply = plan.NeedsWrite;
        ApplyButton.IsEnabled = _canApply;
    }

    // ---------- 已跟踪影响（异步，git ls-files） ----------

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        var plan = _plan;
        if (plan == null) return;
        TrackedText.Text = L10n.T("Gitignore_TrackedAnalyzing");
        try
        {
            var impacts = await GitignoreOptimizer.AnalyzeTrackedAsync(plan.RepoPath, plan);
            if (impacts.Count == 0)
            {
                TrackedText.Text = L10n.T("Gitignore_TrackedNone");
                TrackedText.Foreground = Res("SuccessTextBrush");
            }
            else
            {
                var lines = impacts.Take(12).Select(i => $"  {i.Path}  ←  {L10n.Runtime(i.MatchedRule)}");
                TrackedText.Text =
                    L10n.F("Gitignore_TrackedHit", impacts.Count, string.Join("\n", lines)) +
                    (impacts.Count > 12 ? L10n.T("Gitignore_TrackedMore") : string.Empty);
                TrackedText.Foreground = Res("WarningTextBrush");
            }
        }
        catch (System.Exception ex)
        {
            TrackedText.Text = L10n.F("Gitignore_TrackedFailed", ex.Message);
            TrackedText.Foreground = Res("WarningTextBrush");
        }
    }

    // ---------- 应用 ----------

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var plan = _plan;
        if (plan == null || !_canApply) return;
        ApplyButton.IsEnabled = false;
        try
        {
            var result = await GitignoreOptimizer.ApplyAsync(plan.RepoPath, plan);
            if (result.Written)
            {
                // 真正写入并保留：报告成功并关闭。
                MessageBox.Show(this, L10n.Runtime(result.Summary), L10n.T("Gitignore_AppliedTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
                Close();
            }
            else
            {
                // 未应用成功（外部修改中止 / 验证失败回滚）：绝不报告成功。
                // 保持对话框打开，让用户查看原因并自行处理。
                MessageBox.Show(this, L10n.Runtime(result.Summary), L10n.T("Gitignore_NotAppliedTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                ApplyButton.IsEnabled = true;
            }
        }
        catch (System.Exception ex)
        {
            ApplyButton.IsEnabled = true;
            MessageBox.Show(this, L10n.F("Gitignore_ApplyFailed", ex.Message), "Git Auto Sync Manager",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------- UI 辅助 ----------

    // 本项目 UseWindowsForms + ImplicitUsings 会全局引入 System.Drawing，
    // 与 System.Windows.Media 的 Brush/FontFamily/FontWeights 同名二义，故按仓库约定全限定（同 RepoRow.cs）。
    private static System.Windows.Media.Brush Res(string key) =>
        (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource(key);

    private static int CountRules(string content)
    {
        int n = 0;
        foreach (var raw in content.Split('\n'))
        {
            string t = raw.Trim();
            if (t.Length > 0 && t[0] != '#') n++;
        }
        return n;
    }

    private static TextBlock MakeHint(string text) => new()
    {
        Text = text,
        Style = (Style)System.Windows.Application.Current.FindResource("SecondaryTextStyle"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 2),
    };

    private static TextBlock MakeSectionHeader(string section) => new()
    {
        Text = "# " + L10n.Runtime(section),
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Foreground = Res("PrimaryBrush"),
        Margin = new Thickness(0, 8, 0, 2),
    };

    private static TextBlock MakeRule(string rule, bool dangerous) => new()
    {
        Text = rule,
        FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(10, 1, 0, 1),
        Foreground = dangerous ? Res("DangerTextBrush") : Res("TextBodyBrush"),
    };
}

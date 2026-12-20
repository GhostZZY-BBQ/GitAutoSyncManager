using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using GasM.Core.App;
using GasM.Core.Localization;
using GasM.Core.Sync;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 中英文界面支持测试：统一资源完整性、语言规范化/回退、SettingsRepository 持久化与重启恢复、
/// 即时切换通知、运行时消息（历史/状态/结果）双向翻译并保留动态数据与 Git 原始输出。
/// 每个用例结束后恢复默认简体中文，避免污染其他测试类。
/// </summary>
public sealed class LocalizationTests : IDisposable
{
    private static readonly Regex Placeholder = new(@"\{(\d+)\}", RegexOptions.Compiled);

    private readonly string _root;

    public LocalizationTests()
    {
        _root = CreateRoot();
    }

    private static string CreateRoot()
    {
        string preferred = Path.Combine(@"F:\test\GitAutoSyncManager", "localization");
        string preferredRoot = Path.Combine(preferred, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(preferredRoot);
            return preferredRoot;
        }
        catch (Exception ex)
        {
            string fallback = Path.Combine(Path.GetTempPath(), "GasM-LocalizationTests", Guid.NewGuid().ToString("N"));
            Console.WriteLine("[LocalizationTests] 提示：F:\\test\\GitAutoSyncManager 当前环境不可写（" +
                              ex.GetType().Name + "），测试产物回退到 " + fallback);
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public void Dispose()
    {
        L10n.SetLanguage(null);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void Reset() => L10n.SetLanguage(null);

    // ---------- 资源完整性 ----------

    [Test]
    public void Resources_ZhAndEn_HaveIdenticalKeysAndPlaceholders()
    {
        try
        {
            var zh = L10nZhCn.Strings;
            var en = L10nEn.Strings;
            Assert.True(zh.Count > 300, $"语言资源数量异常少: {zh.Count}");
            var missingInEn = zh.Keys.Where(k => !en.ContainsKey(k)).ToList();
            var missingInZh = en.Keys.Where(k => !zh.ContainsKey(k)).ToList();
            Assert.Empty(missingInEn, "英文资源缺少键: " + string.Join(", ", missingInEn));
            Assert.Empty(missingInZh, "中文资源缺少键: " + string.Join(", ", missingInZh));
            foreach (var key in zh.Keys)
            {
                var pz = Placeholder.Matches(zh[key]).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToList();
                var pe = Placeholder.Matches(en[key]).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToList();
                Assert.Equal(string.Join(",", pz), string.Join(",", pe), $"键 {key} 的中英文占位符不一致");
                Assert.True(!string.IsNullOrWhiteSpace(zh[key]), $"中文键 {key} 为空");
                Assert.True(!string.IsNullOrWhiteSpace(en[key]), $"英文键 {key} 为空");
            }
        }
        finally { Reset(); }
    }

    [Test]
    public void Resources_English_HasNoChineseCharacters()
    {
        try
        {
            foreach (var pair in L10nEn.Strings)
            {
                Assert.False(Regex.IsMatch(pair.Value, @"[\u4e00-\u9fff]"),
                    $"英文资源 {pair.Key} 含中文字符: {pair.Value}");
            }
        }
        finally { Reset(); }
    }

    [Test]
    public void Resources_AllKeys_FormatWithoutError_InBothLanguages()
    {
        try
        {
            foreach (var key in L10n.Keys)
            {
                int max = -1;
                foreach (Match m in Placeholder.Matches(L10nZhCn.Strings[key]))
                    max = Math.Max(max, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                object?[] args = Enumerable.Range(0, max + 1).Select(i => (object?)(i + 1)).ToArray();
                foreach (string lang in new[] { L10n.Chinese, L10n.English })
                {
                    L10n.SetLanguage(lang);
                    string text = L10n.F(key, args);
                    Assert.True(!string.IsNullOrWhiteSpace(text), $"键 {key} 在 {lang} 下格式化结果为空");
                    Assert.False(text == key && L10nZhCn.Strings[key] != key, $"键 {key} 在 {lang} 下缺失");
                }
            }
        }
        finally { Reset(); }
    }

    // ---------- 语言规范化与默认值 ----------

    [Test]
    public void Language_Default_IsSimplifiedChinese()
    {
        try
        {
            Reset();
            Assert.Equal(L10n.Chinese, L10n.Current);
            Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
            Assert.True(L10n.TryNormalize(null, out string n1) == false && n1 == L10n.Chinese);
        }
        finally { Reset(); }
    }

    [Test]
    public void Language_Normalize_KnownValuesAndInvalidFallback()
    {
        try
        {
            Assert.True(L10n.TryNormalize("en", out string n1)); Assert.Equal("en", n1);
            Assert.True(L10n.TryNormalize("EN", out string n2)); Assert.Equal("en", n2);
            Assert.True(L10n.TryNormalize("en-US", out string n3)); Assert.Equal("en", n3);
            Assert.True(L10n.TryNormalize("zh-CN", out string n4)); Assert.Equal("zh-CN", n4);
            Assert.True(L10n.TryNormalize("zh-Hans", out string n5)); Assert.Equal("zh-CN", n5);
            foreach (string? bad in new string?[] { null, "", "   ", "fr", "fr-FR", "de-DE", "klingon", "english", "zh-XX", "en_US", "123" })
            {
                Assert.False(L10n.TryNormalize(bad, out string fallback), $"值 [{bad}] 不应被接受");
                Assert.Equal("zh-CN", fallback, $"无效值 [{bad}] 必须回退简体中文");
            }
        }
        finally { Reset(); }
    }

    [Test]
    public void Language_DefaultLanguage_IsChinese_WithoutSetting()
    {
        try
        {
            string dbPath = Path.Combine(_root, "new", "demo.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            using var host = EngineHost.OpenAsync(dbPath).GetAwaiter().GetResult();
            string applied = L10n.LoadFromSettings(host.Settings);
            Assert.Equal(L10n.Chinese, applied);
            Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
        }
        finally { Reset(); }
    }

    // ---------- 持久化与即时生效 ----------

    [Test]
    public async Task Language_SaveToSettings_PersistsAcrossRestart_AndImmediateSwitch()
    {
        try
        {
            string dbPath = Path.Combine(_root, "persist", "gasM.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            var notifications = new List<string>();
            PropertyChangedEventHandler handler = (_, e) => { if (e.PropertyName == "Item[]") notifications.Add("item[]"); };
            L10n.Instance.PropertyChanged += handler;
            try
            {
                EngineHost host = await EngineHost.OpenAsync(dbPath);
                host.Settings.Set("unrelated.setting", "keep-me");
                Assert.Equal("工作台", L10n.T("Nav_Dashboard"));

                string applied = L10n.SaveToSettings(host.Settings, "en");
                Assert.Equal("en", applied);
                Assert.Equal("en", L10n.Current);
                Assert.Equal("Dashboard", L10n.T("Nav_Dashboard")); // 立即生效（无需重启）
                Assert.True(notifications.Count >= 1, "语言切换必须触发一次界面绑定刷新通知");
                Assert.Equal("en", host.Settings.Get("ui.language"), "语言选择必须保存到现有 SettingsRepository");
                host.Stop();

                // 模拟重启：重新打开同一数据库
                L10n.SetLanguage(null);
                Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
                EngineHost reopened = await EngineHost.OpenAsync(dbPath);
                Assert.Equal("en", L10n.LoadFromSettings(reopened.Settings), "重启后必须恢复保存的语言");
                Assert.Equal("Dashboard", L10n.T("Nav_Dashboard"));
                Assert.Equal("Settings", L10n.T("Nav_Settings"));
                Assert.Equal("keep-me", reopened.Settings.Get("unrelated.setting"), "其他设置不得被改动");

                // 切回中文并持久化
                L10n.SaveToSettings(reopened.Settings, "zh-CN");
                Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
                reopened.Stop();

                EngineHost third = await EngineHost.OpenAsync(dbPath);
                Assert.Equal("zh-CN", L10n.LoadFromSettings(third.Settings));
                Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
                third.Stop();
            }
            finally { L10n.Instance.PropertyChanged -= handler; }
        }
        finally { Reset(); }
    }

    [Test]
    public async Task Language_InvalidPersistedValue_FallsBackToChinese()
    {
        try
        {
            string dbPath = Path.Combine(_root, "invalid", "gasM.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            EngineHost host = await EngineHost.OpenAsync(dbPath);
            host.Settings.Set("ui.language", "xx-klingon");
            L10n.SetLanguage("en");
            Assert.Equal("Dashboard", L10n.T("Nav_Dashboard"));
            string applied = L10n.LoadFromSettings(host.Settings);
            Assert.Equal("zh-CN", applied, "无效语言值必须回退简体中文");
            Assert.Equal("工作台", L10n.T("Nav_Dashboard"));
            host.Stop();

            // SaveToSettings 写入非法值同样回退并规范化为 zh-CN 保存
            EngineHost h2 = await EngineHost.OpenAsync(dbPath);
            Assert.Equal("zh-CN", L10n.SaveToSettings(h2.Settings, "not-a-language"));
            Assert.Equal("zh-CN", h2.Settings.Get("ui.language"));
            h2.Stop();
        }
        finally { Reset(); }
    }

    // ---------- 运行时消息翻译（保留动态数据 / Git 原始输出） ----------

    [Test]
    public void Runtime_LegacyChineseMessages_TranslatedToEnglish_PreservingDynamicData()
    {
        try
        {
            L10n.SetLanguage("en");
            Assert.Equal("Manual upload succeeded: pushed local commits to origin/main (2 commits)",
                L10n.Runtime("手动上传成功：已推送本地提交到 origin/main（2 个提交）"));
            string conflict = L10n.Runtime("手动上传被阻止：远程有新提交（落后 2 个），请先处理远程；本地提交已保留");
            Assert.Contains("Manual upload blocked", conflict);
            Assert.Contains("behind by 2", conflict);
            Assert.Contains("local commits are preserved", conflict);
            Assert.Equal("Scheduled upload skipped: nothing to upload (no file changes and no unpushed commits)",
                L10n.Runtime("定时上传跳过：无需上传（无文件变化、无未推送提交）"));
            // Gitignore 应用摘要由 Core 在应用时按当前语言直接生成（不持久化）；验证模板与动态数据保留。
            string summary = L10n.F("Msg_Gitignore_AddedRules", 2)
                + L10n.F("Msg_Gitignore_VerifiedCount", 1)
                + L10n.F("Msg_Gitignore_UnverifiedCount", 1)
                + L10n.F("Msg_Gitignore_BackupAt", "C:\\backup\\repo.bak");
            Assert.Contains("Added 2 rule(s)", summary);
            Assert.Contains("git check-ignore verified 1", summary);
            Assert.Contains("1 unverified", summary);
            Assert.Contains("C:\\backup\\repo.bak", summary);
            string rolled = L10n.F("Msg_Gitignore_VerifyFailedRolledBack", "*.tmp")
                + L10n.F("Msg_Gitignore_RestoredBackup", "C:\\b\\x.bak")
                + L10n.T("Msg_Gitignore_CheckAndRetry");
            Assert.Contains("*.tmp", rolled);
            Assert.Contains("rolled back", rolled);
            Assert.Contains("C:\\b\\x.bak", rolled);
            Assert.Contains("git output", L10n.Runtime("推送被拒（non-fast-forward）：远程有新提交，自动同步暂停，请人工处理。git 输出：fatal: 无法读取远程仓库"));
            Assert.Contains("fatal: 无法读取远程仓库", L10n.Runtime("推送被拒（non-fast-forward）：远程有新提交，自动同步暂停，请人工处理。git 输出：fatal: 无法读取远程仓库"));
            Assert.Equal("Path is not a Git repository: D:\\中文 仓库", L10n.Runtime("路径不是 git 仓库: D:\\中文 仓库"));
        }
        finally { Reset(); }
    }

    [Test]
    public void Runtime_UnknownMessages_AndUserData_AreNotAltered()
    {
        try
        {
            L10n.SetLanguage("en");
            foreach (string raw in new[]
            {
                "fatal: 权限不足，无法读取远程仓库 (raw git stderr)",
                "中文仓库名称",
                "D:\\项目\\中文 路径\\file.txt",
                "commit-1",
                "用户自定义提交说明：修复问题",
                "",
            })
                Assert.Equal(raw, L10n.Runtime(raw), "无法识别的文本/用户数据必须原样保留");
        }
        finally { Reset(); }
    }

    [Test]
    public void Runtime_EnglishMessages_TranslateBackToChinese()
    {
        try
        {
            L10n.SetLanguage("en");
            string en = L10n.Runtime("手动上传成功：已推送本地提交到 origin/main（1 个提交）");
            Assert.Equal("Manual upload succeeded: pushed local commits to origin/main (1 commits)", en);
            L10n.SetLanguage("zh-CN");
            Assert.Equal("手动上传成功：已推送本地提交到 origin/main（1 个提交）", L10n.Runtime(en));
        }
        finally { Reset(); }
    }

    [Test]
    public void CommitMessage_AndUploadTemplates_AreLocalized()
    {
        try
        {
            L10n.SetLanguage("zh-CN");
            Assert.Contains("手动同步", SyncEngine.BuildCommitMessage(3, manualTrigger: true));
            Assert.Contains("自动同步", SyncEngine.BuildCommitMessage(3, manualTrigger: false));
            Assert.Equal("成功", L10n.Runtime(L10n.T("Msg_Result_Success")));

            L10n.SetLanguage("en");
            string manual = SyncEngine.BuildCommitMessage(3, manualTrigger: true);
            Assert.Contains("Manual sync: 3 file(s) changed", manual);
            string auto = SyncEngine.BuildCommitMessage(2, manualTrigger: false);
            Assert.Contains("Auto sync: 2 file(s) changed", auto);
            Assert.Equal("Succeeded", L10n.Runtime("成功"));
            Assert.Equal("Partially succeeded", L10n.Runtime("部分成功"));
            Assert.Equal("Partially succeeded: 1 succeeded / 2 skipped / 0 failed",
                L10n.Runtime("部分成功：1 成功 / 2 跳过 / 0 失败"));
            Assert.Equal("Upload complete: 2 succeeded / 1 skipped / 0 failed",
                L10n.Runtime("上传完成：2 成功 / 1 跳过 / 0 失败"));
        }
        finally { Reset(); }
    }
}

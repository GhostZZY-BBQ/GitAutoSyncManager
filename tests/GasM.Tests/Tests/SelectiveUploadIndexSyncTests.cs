using GasM.Core.App;
using GasM.Core.Git;
using GasM.Core.Models;
using GasM.Core.Upload;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 选择性上传 Git Index 幻象暂存缺陷回归测试（v1.1.0 修复验收 T1–T8）：
/// 全部使用真实 git.exe + 真实临时仓库 + 真实本地裸远端 + 真实数据库，无 Mock。
/// 覆盖：原始缺陷回归（预暂存其他文件 + 选择性上传 → 已提交文件索引与新 HEAD 一致、无反向暂存差异）、
/// 多文件暂存保护、同一文件暂存与未暂存并存、上传后再次修改、文件删除、文件重命名、
/// 推送失败时本地提交与索引一致且恢复推送不产生重复提交、后续普通 git commit 不回滚已上传文件。
/// 测试资料根目录：经用户批准临时使用工作区内 .test-artifacts（任务原定 F:\test\GasM，受 Low 完整性沙箱阻断）；若首选路径不可写则回退 %TEMP% 并打印提示。
/// </summary>
public sealed class SelectiveUploadIndexSyncTests : IDisposable
{
    private readonly GitCli _git = new();
    private readonly string _root;
    private readonly List<IDisposable> _disposables = new();

    // 测试产物根：任务原定 F:\test\GasM，但本环境中未签名测试 exe 被以 Low 完整性沙箱运行，
    // 只能写 DSH 工作区授权（F:\GitAutoSyncManager，带 Low 标签 + 沙箱 SID 授权）；F:\test\GasM
    // 无该授权，写入被拒（ACL 已证实正常，非权限配置问题）。经用户批准临时改用工作区内
    // .test-artifacts（已加入 .gitignore，产物不提交）。F:\test\GasM 长期要求仍有效，后续
    // 有条件时归档迁移。详见 .test-artifacts\README.md。
    private static readonly string FixtureRoot = ResolveFixtureRoot();

    private static readonly IReadOnlyDictionary<string, string> IdentityEnv =
        new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "Tester",
            ["GIT_AUTHOR_EMAIL"] = "tester@example.com",
            ["GIT_COMMITTER_NAME"] = "Tester",
            ["GIT_COMMITTER_EMAIL"] = "tester@example.com",
        };

    private static string ResolveFixtureRoot()
    {
        // 临时批准的工作区内产物根（F:\test\GasM 受 Low 完整性沙箱阻断，详见类注释）。
        const string preferred = @"F:\GitAutoSyncManager\.test-artifacts\GasM.Tests.IndexSync";
        try
        {
            Directory.CreateDirectory(preferred);
            string probe = Path.Combine(preferred, ".gasm-indexsync-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return preferred;
        }
        catch (Exception ex)
        {
            string fallback = Path.Combine(
                Path.GetTempPath(), "GasM.SelectiveUploadIndexSyncTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fallback);
            Console.WriteLine(
                "[SelectiveUploadIndexSyncTests] 提示：首选产物根在当前环境不可写（" +
                ex.GetType().Name + "），测试资料回退到 " + fallback);
            return fallback;
        }
    }

    public SelectiveUploadIndexSyncTests()
    {
        _root = Path.Combine(FixtureRoot, "GasM.SelectiveUploadIndexSyncTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (IDisposable d in _disposables) { try { d.Dispose(); } catch { /* 清理尽力而为 */ } }
        try { Directory.Delete(_root, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    // ---------- Git 辅助（全部真实 git.exe；原始输出转储到原始日志） ----------

    private static string Short(string s) => s.Length > 600 ? s.Substring(0, 600) + "…" : s;

    private async Task<GitResult> Git(string cwd, IReadOnlyDictionary<string, string>? env, params string[] args)
        => await _git.RunAsync(cwd, args, env, 30_000, default);

    /// <summary>执行期望成功的 git 命令；转储原始输出；失败时带 stderr 抛异常。</summary>
    private async Task<GitResult> RunOk(string logTitle, string cwd, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        GitResult r = await Git(cwd, env, args);
        LogRaw(logTitle, args, r);
        if (!r.Success)
            throw new AssertionException($"git {string.Join(" ", args)} 失败 (exit={r.ExitCode}, timedOut={r.TimedOut}): {Short(r.StdErr)}");
        return r;
    }

    /// <summary>执行允许失败的 git 命令（用于 cat-file -e 等负向断言）；转储原始输出。</summary>
    private async Task<GitResult> RunMayFail(string logTitle, string cwd, params string[] args)
    {
        GitResult r = await Git(cwd, null, args);
        LogRaw(logTitle, args, r);
        return r;
    }

    private void LogRaw(string logTitle, string[] args, GitResult r)
    {
        Console.WriteLine($"--- [{logTitle}] git {string.Join(" ", args)} (exit={r.ExitCode}) ---");
        if (r.StdOut.Length > 0) Console.WriteLine(r.StdOut.TrimEnd());
        if (r.StdErr.Length > 0) Console.WriteLine("[stderr] " + r.StdErr.TrimEnd());
        Console.WriteLine();
    }

    private async Task<string> HeadAsync(string cwd)
        => (await Git(cwd, null, "rev-parse", "HEAD")).StdOut.Trim();

    private async Task<string> PorcelainAsync(string cwd)
        => (await Git(cwd, null, "status", "--porcelain")).StdOut;

    /// <summary>git show &lt;rev&gt;:&lt;path&gt; 的内容（工作区/索引/树内容读取）。</summary>
    private async Task<string> ShowAsync(string cwd, string revPath)
        => (await Git(cwd, null, "show", revPath)).StdOut;

    /// <summary>创建真实仓库（种子提交）+ 本地裸远端并推送；返回 (work, remote)。</summary>
    private async Task<(string Work, string Remote)> CreateRepoWithRemoteAsync(
        string name, params (string Name, string Content)[] files)
    {
        string tag = Guid.NewGuid().ToString("N")[..8];
        string work = Path.Combine(_root, name + "-work-" + tag);
        string remote = Path.Combine(_root, name + "-remote-" + tag + ".git");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(remote); // git init --bare 的工作目录必须已存在
        await RunOk(name + "/init", work, null, "init", "-q", "-b", "main");
        await RunOk(name + "/remote-init", remote, null, "init", "-q", "--bare", "-b", "main");
        foreach (var (n, c) in files)
            await File.WriteAllTextAsync(Path.Combine(work, n), c);
        await RunOk(name + "/add", work, null, "add", "-A");
        await RunOk(name + "/seed", work, IdentityEnv, "commit", "-q", "-m", "seed");
        await RunOk(name + "/remote-add", work, null, "remote", "add", "origin", remote);
        await RunOk(name + "/push", work, null, "push", "-q", "-u", "origin", "main");
        return (work, remote);
    }

    private EngineHost NewHost(string name)
    {
        EngineHost host = EngineHost.OpenAsync(Path.Combine(_root, name + ".db")).GetAwaiter().GetResult();
        _disposables.Add(host);
        return host;
    }

    private void LogOutcome(string tag, SelectiveUploadOutcome o)
    {
        Console.WriteLine($"--- [{tag}] SelectiveUploadOutcome ---");
        Console.WriteLine($"Kind          = {o.Kind}");
        Console.WriteLine($"Message       = {o.Message}");
        Console.WriteLine($"Detail        = {o.Detail}");
        Console.WriteLine($"CommitOid     = {o.CommitOid ?? "(null)"}");
        Console.WriteLine($"CommittedFiles= [{string.Join(", ", o.CommittedFiles)}]");
        Console.WriteLine($"SkippedFiles  = [{string.Join(", ", o.SkippedFiles)}]");
        Console.WriteLine();
    }

    private static string[] Lines(string porcelain)
        => porcelain.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static bool HasLine(string[] lines, string expected) => lines.Contains(expected, StringComparer.Ordinal);

    // ==================== T1：原始缺陷回归 ====================

    /// <summary>
    /// T1（原始缺陷回归）：A.txt 修改未暂存、C.txt 已暂存；只选 A 上传。
    /// 要求：A 成功提交并推送；C 暂存完全保留；A 不再出现反向暂存差异；
    /// git diff --cached 不含 A；git status 不把 A 显示为已暂存修改。
    /// </summary>
    [Test]
    public async Task T1_OriginalDefect_PreStagedOtherFile_CommittedFileIndexSynced_NoReverseDiff()
    {
        (string work, string _) = await CreateRepoWithRemoteAsync("t1", ("A.txt", "A-v1"), ("C.txt", "C-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");           // A：修改，未暂存
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged");       // C：修改并暂存
        await RunOk("T1/stage-C", work, null, "add", "C.txt");

        EngineHost host = NewHost("t1");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t1", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt" });
        LogOutcome("T1", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        string commitA = await HeadAsync(work);

        // 1) 本次提交只含 A（C 未混入）
        string nameStatus = (await RunOk("T1/show", work, null, "diff", "--name-status", "HEAD^", "HEAD")).StdOut.Trim();
        Assert.Equal("M\tA.txt", nameStatus, "本次提交应只含 A.txt");

        // 2) 已推送到远端
        string remoteHead = (await RunOk("T1/remote-head", work, null, "rev-parse", "origin/main")).StdOut.Trim();
        Assert.Equal(commitA, remoteHead, "A 的提交应已推送到远端");

        // 3) 不得存在反向暂存差异：git diff --cached 不含 A.txt
        string cached = (await RunOk("T1/diff-cached", work, null, "diff", "--cached")).StdOut;
        Assert.False(cached.Contains("A.txt"), "git diff --cached 不得包含 A.txt（反向暂存差异）");

        // 4) git status 不得将 A 显示为已暂存修改（更不得出现在状态中）
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T1] git status --porcelain ---\n{string.Join("\n", porcelain)}\n");
        Assert.False(porcelain.Any(l => l.Contains("A.txt")), "A.txt 已提交，不应再出现在 git status 中");

        // 5) C 的原有暂存状态完整保留
        Assert.True(HasLine(porcelain, "M  C.txt"), "C.txt 应仍为已暂存修改（M+空格）");
        Assert.Equal("C-staged", (await ShowAsync(work, ":C.txt")).Trim(), "C.txt 暂存内容应保留");
        Assert.Equal("C-staged", (await File.ReadAllTextAsync(Path.Combine(work, "C.txt"))).Trim(),
            "C.txt 工作区内容应保留");
    }

    // ==================== T2：多个未选择文件的暂存保护 ====================

    /// <summary>
    /// T2：预先暂存 C.txt、D.txt；选择 A、B 上传。
    /// 要求：A/B 正确提交；C/D 原有暂存内容完全保留；Index 中其他路径不得发生意外变化。
    /// </summary>
    [Test]
    public async Task T2_MultiplePreStagedFiles_AllPreserved_IndexOthersUntouched()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t2",
            ("A.txt", "A-v1"), ("B.txt", "B-v1"), ("C.txt", "C-v1"), ("D.txt", "D-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "B.txt"), "B-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "D.txt"), "D-staged-v2");
        await RunOk("T2/stage-CD", work, null, "add", "C.txt", "D.txt");

        EngineHost host = NewHost("t2");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t2", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt", "B.txt" });
        LogOutcome("T2", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        // 1) 提交只含 A、B
        string nameStatus = (await RunOk("T2/show", work, null, "diff", "--name-status", "HEAD^", "HEAD")).StdOut.Trim();
        string[] commitLines = nameStatus.Split('\n');
        Assert.Equal(2, commitLines.Length, "本次提交应只含 2 个文件");
        Assert.True(commitLines.Any(l => l == "M\tA.txt") && commitLines.Any(l => l == "M\tB.txt"),
            "本次提交应含 A.txt 与 B.txt");

        // 2) C/D 暂存内容完全保留，工作区不变
        Assert.Equal("C-staged-v2", (await ShowAsync(work, ":C.txt")).Trim(), "C.txt 暂存内容应保留");
        Assert.Equal("D-staged-v2", (await ShowAsync(work, ":D.txt")).Trim(), "D.txt 暂存内容应保留");
        Assert.Equal("C-staged-v2", (await File.ReadAllTextAsync(Path.Combine(work, "C.txt"))).Trim());
        Assert.Equal("D-staged-v2", (await File.ReadAllTextAsync(Path.Combine(work, "D.txt"))).Trim());

        // 3) Index 其他路径无意外变化：A/B 消失，C/D 保持 "M "
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T2] git status --porcelain ---\n{string.Join("\n", porcelain)}\n");
        Assert.False(porcelain.Any(l => l.Contains("A.txt") || l.Contains("B.txt")), "A/B 已提交，不应出现在状态中");
        Assert.True(HasLine(porcelain, "M  C.txt"), "C.txt 应仍为已暂存修改");
        Assert.True(HasLine(porcelain, "M  D.txt"), "D.txt 应仍为已暂存修改");
    }

    // ==================== T3：暂存与未暂存修改同时存在 ====================

    /// <summary>
    /// T3：一个未选择文件（C）同时具有已暂存内容（C-v2）与额外未暂存修改（C-v3）。
    /// 选择其他文件（A）上传后：C 的暂存内容与工作区内容均完整保留；A 索引同步无幻象。
    /// </summary>
    [Test]
    public async Task T3_StagedAndUnstagedOnSameOtherFile_BothPreserved()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t3", ("A.txt", "A-v1"), ("C.txt", "C-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-v2");
        await RunOk("T3/stage-C-v2", work, null, "add", "C.txt");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-v3");   // 同一文件：暂存 C-v2 + 工作区 C-v3

        EngineHost host = NewHost("t3");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t3", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt" });
        LogOutcome("T3", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        // 1) C 的暂存部分（index）与工作区部分均完整保留
        Assert.Equal("C-v2", (await ShowAsync(work, ":C.txt")).Trim(), "C.txt 暂存内容（index）应保留为 C-v2");
        Assert.Equal("C-v3", (await File.ReadAllTextAsync(Path.Combine(work, "C.txt"))).Trim(),
            "C.txt 工作区内容应保留为 C-v3");

        // 2) C 在状态中保持 MM（暂存 + 未暂存两部分都在）；A 无幻象
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T3] git status --porcelain ---\n{string.Join("\n", porcelain)}\n");
        Assert.True(HasLine(porcelain, "MM C.txt"), "C.txt 应保持 MM（暂存 C-v2 + 工作区 C-v3）");
        Assert.False(porcelain.Any(l => l.Contains("A.txt")), "A.txt 已提交，不应出现在状态中");
        string cached = (await RunOk("T3/diff-cached", work, null, "diff", "--cached", "--name-only")).StdOut;
        Assert.False(cached.Contains("A.txt"), "git diff --cached 不得包含 A.txt");
    }

    // ==================== T4：选择后再次修改 ====================

    /// <summary>
    /// T4：选择 A.txt 上传（提交 A-v2）后，文件再次被修改为 A-v3。
    /// 要求：提交仅包含上传时的内容（A-v2）；索引与本次成功提交的内容一致；
    /// 新的工作区修改保留为未暂存修改，不被意外暂存。
    /// （黑盒测试中"选择后修改"的唯一可观测时点为上传调用返回之后；
    /// 服务在上传开始时复核状态并提交当时工作区内容，属既有已验收行为。）
    /// </summary>
    [Test]
    public async Task T4_ChangedAfterUpload_IndexMatchesCommit_NewChangeStaysUnstaged()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t4", ("A.txt", "A-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");

        EngineHost host = NewHost("t4");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t4", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt" });
        LogOutcome("T4", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        // 上传后文件再次修改（模拟"选择后发生的新修改"）
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v3");

        // 1) 提交内容为上传时的 A-v2（不含后续修改）
        Assert.Equal("A-v2", (await ShowAsync(work, "HEAD:A.txt")).Trim(), "提交内容应为上传时的 A-v2");

        // 2) 索引与本次成功提交的内容一致
        Assert.Equal("A-v2", (await ShowAsync(work, ":A.txt")).Trim(), "索引条目应与提交内容一致（A-v2）");

        // 3) 新修改保留为未暂存修改：状态行为 " M A.txt"（X=空格，Y=M），无已暂存分量
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T4] git status --porcelain（A-v3 修改后） ---\n{string.Join("\n", porcelain)}\n");
        Assert.True(HasLine(porcelain, " M A.txt"), "A.txt 新修改应仅为未暂存修改（' M'），不得被暂存");

        // 4) 暂存区无 A 的差异
        string cached = (await RunOk("T4/diff-cached", work, null, "diff", "--cached", "--name-only")).StdOut;
        Assert.False(cached.Contains("A.txt"), "git diff --cached 不得包含 A.txt");

        // 5) 工作区内容保留为 A-v3
        Assert.Equal("A-v3", (await File.ReadAllTextAsync(Path.Combine(work, "A.txt"))).Trim());
    }

    // ==================== T5：删除文件 ====================

    /// <summary>
    /// T5：选择删除文件（D.txt）上传。
    /// 要求：提交树、Index 和工作区状态正确（删除被记录、索引无残留条目）；其他暂存内容不受影响。
    /// </summary>
    [Test]
    public async Task T5_DeleteSelected_CommitAndIndexCorrect_OtherStagingIntact()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t5", ("D.txt", "D-v1"), ("C.txt", "C-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged-v2");
        await RunOk("T5/stage-C", work, null, "add", "C.txt");          // 其他暂存内容
        File.Delete(Path.Combine(work, "D.txt"));                        // 删除（未暂存）

        EngineHost host = NewHost("t5");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t5", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "D.txt" });
        LogOutcome("T5", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        // 1) 提交记录删除
        string nameStatus = (await RunOk("T5/show", work, null, "diff", "--name-status", "HEAD^", "HEAD")).StdOut.Trim();
        Assert.Equal("D\tD.txt", nameStatus, "提交应记录 D.txt 删除");

        // 2) 提交树与 Index 均无 D.txt；工作区无 D.txt
        GitResult treeHas = await RunMayFail("T5/tree-check", work, "cat-file", "-e", "HEAD:D.txt");
        Assert.False(treeHas.Success, "提交树中不应再有 D.txt");
        string lsFiles = (await RunOk("T5/ls-files", work, null, "ls-files", "--stage")).StdOut;
        Assert.False(lsFiles.Contains("D.txt"), "索引中不应再有 D.txt 条目");
        Assert.False(File.Exists(Path.Combine(work, "D.txt")), "工作区不应有 D.txt");

        // 3) 其他暂存内容不受影响
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T5] git status --porcelain ---\n{string.Join("\n", porcelain)}\n");
        Assert.False(porcelain.Any(l => l.Contains("D.txt")), "D.txt 已删除并提交，不应出现在状态中");
        Assert.True(HasLine(porcelain, "M  C.txt"), "C.txt 暂存应保留");
        Assert.Equal("C-staged-v2", (await ShowAsync(work, ":C.txt")).Trim(), "C.txt 暂存内容应保留");
    }

    // ==================== T6：重命名文件 ====================

    /// <summary>
    /// T6：选择重命名文件（git mv R-old.txt → R-new.txt 已暂存）上传。
    /// 要求：旧路径、新路径的 Index 状态正确（均与新 HEAD 一致，无幻象残留）；其他暂存内容不受影响。
    /// </summary>
    [Test]
    public async Task T6_RenameSelected_OldAndNewPathIndexCorrect_OtherStagingIntact()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t6",
            ("R-old.txt", "R-v1"), ("C.txt", "C-v1"));
        await RunOk("T6/git-mv", work, null, "mv", "R-old.txt", "R-new.txt");   // 暂存的重命名
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged-v2");
        await RunOk("T6/stage-C", work, null, "add", "C.txt");                  // 其他暂存内容

        EngineHost host = NewHost("t6");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t6", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        // 选择新路径上传（服务的选中路径解析会同时纳入重命名旧路径）
        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "R-new.txt" });
        LogOutcome("T6", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);
        Assert.True(outcome.CommittedFiles.Contains("R-new.txt"), "CommittedFiles 应包含新路径");
        Assert.True(outcome.CommittedFiles.Contains("R-old.txt"), "CommittedFiles 应包含重命名旧路径");

        // 1) 提交记录重命名（R100 或等价的 删除+新增）
        string nameStatus = (await RunOk("T6/show", work, null, "diff", "--name-status", "-M", "HEAD^", "HEAD")).StdOut.Trim();
        Console.WriteLine($"--- [T6] diff --name-status -M HEAD^ HEAD ---\n{nameStatus}\n");
        Assert.True(nameStatus.Contains("R-new.txt"), "提交应包含新路径 R-new.txt");

        // 2) 提交树：无旧路径、有新路径
        GitResult oldInTree = await RunMayFail("T6/tree-old", work, "cat-file", "-e", "HEAD:R-old.txt");
        Assert.False(oldInTree.Success, "提交树中不应再有 R-old.txt");
        GitResult newInTree = await RunMayFail("T6/tree-new", work, "cat-file", "-e", "HEAD:R-new.txt");
        Assert.True(newInTree.Success, "提交树中应有 R-new.txt");
        Assert.Equal("R-v1", (await ShowAsync(work, "HEAD:R-new.txt")).Trim(), "新路径内容应为 R-v1");

        // 3) Index：新旧路径均无幻象残留（与新 HEAD 一致）
        string lsFiles = (await RunOk("T6/ls-files", work, null, "ls-files", "--stage")).StdOut;
        Assert.False(lsFiles.Contains("R-old.txt"), "索引中不应再有 R-old.txt");
        Assert.True(lsFiles.Contains("R-new.txt"), "索引中应有 R-new.txt");
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T6] git status --porcelain ---\n{string.Join("\n", porcelain)}\n");
        Assert.False(porcelain.Any(l => l.Contains("R-old.txt") || l.Contains("R-new.txt")),
            "重命名新旧路径均已提交，不应出现在状态中");

        // 4) 其他暂存内容不受影响；工作区重命名结果保留
        Assert.True(HasLine(porcelain, "M  C.txt"), "C.txt 暂存应保留");
        Assert.Equal("C-staged-v2", (await ShowAsync(work, ":C.txt")).Trim());
        Assert.Equal("R-v1", (await File.ReadAllTextAsync(Path.Combine(work, "R-new.txt"))).Trim(),
            "工作区 R-new.txt 内容应保留");
        Assert.False(File.Exists(Path.Combine(work, "R-old.txt")), "工作区不应再有 R-old.txt");
    }

    // ==================== T7：推送失败 ====================

    /// <summary>
    /// T7：无远端时选择性上传 → 本地提交成功但推送失败（CommittedPushFailed）。
    /// 要求：本地 HEAD 与 Index 一致（已提交文件无幻象）；未选择文件的暂存状态保留；
    /// 后续恢复推送（用户先普通提交自己的暂存，再一键上传推送保留提交）不产生重复提交或错误差异。
    /// </summary>
    [Test]
    public async Task T7_PushFailure_LocalHeadIndexConsistent_StagingPreserved_RecoveryNoDuplicate()
    {
        // 无远端仓库（推送必然失败）
        string tag = Guid.NewGuid().ToString("N")[..8];
        string work = Path.Combine(_root, "t7-work-" + tag);
        Directory.CreateDirectory(work);
        await RunOk("T7/init", work, null, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v1");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-v1");
        await RunOk("T7/add", work, null, "add", "-A");
        await RunOk("T7/seed", work, IdentityEnv, "commit", "-q", "-m", "seed");

        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged-v2");
        await RunOk("T7/stage-C", work, null, "add", "C.txt");

        EngineHost host = NewHost("t7");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t7", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt" });
        LogOutcome("T7", outcome);
        Assert.Equal(SelectiveUploadKind.CommittedPushFailed, outcome.Kind, "无远端时应为 CommittedPushFailed");

        string commitA = await HeadAsync(work);

        // 1) 本地提交已创建且保留
        Assert.NotNull(commitA);
        Assert.Equal("A-v2", (await ShowAsync(work, "HEAD:A.txt")).Trim(), "本地提交应含 A-v2");

        // 2) 本地 HEAD 与 Index 一致：A 无幻象（推送失败不影响索引同步）
        string[] porcelain = Lines(await PorcelainAsync(work));
        Console.WriteLine($"--- [T7] git status --porcelain（推送失败后） ---\n{string.Join("\n", porcelain)}\n");
        Assert.False(porcelain.Any(l => l.Contains("A.txt")), "推送失败后 A.txt 索引仍应与 HEAD 一致（无幻象）");

        // 3) 未选择文件的暂存状态保留
        Assert.True(HasLine(porcelain, "M  C.txt"), "C.txt 暂存应保留");
        Assert.Equal("C-staged-v2", (await ShowAsync(work, ":C.txt")).Trim(), "C.txt 暂存内容应保留");

        // 4) 普通 git commit 提交用户自己的暂存（C），不得回滚已上传的 A
        await RunOk("T7/user-commit-C", work, IdentityEnv, "commit", "-q", "-m", "user: commit C staging");
        Assert.Equal("A-v2", (await ShowAsync(work, "HEAD:A.txt")).Trim(),
            "普通提交后 A.txt 仍应为 A-v2（幻象暂存会回滚已上传内容）");
        string userCommitNameStatus = (await RunOk("T7/user-commit-show", work, null, "diff", "--name-status", "HEAD^", "HEAD")).StdOut.Trim();
        Assert.Equal("M\tC.txt", userCommitNameStatus, "用户普通提交应只含 C.txt");

        // 5) 恢复推送：添加真实裸远端后一键上传（无新变化 → 仅推送保留的提交）
        string remote = Path.Combine(_root, "t7-remote-" + tag + ".git");
        Directory.CreateDirectory(remote);
        await RunOk("T7/remote-init", remote, null, "init", "-q", "--bare", "-b", "main");
        await RunOk("T7/remote-add", work, null, "remote", "add", "origin", remote);

        string headBeforeRecovery = await HeadAsync(work);
        using var upload = new UploadService(host);
        UploadSummary summary = await upload.UploadAllAsync(UploadTrigger.Manual);
        Console.WriteLine($"--- [T7] 恢复 UploadAllAsync：Total={summary.Total} Success={summary.Success} ---");
        foreach (UploadRepoOutcome u in summary.Outcomes)
            Console.WriteLine($"  {u.RepoName}: {u.Kind} {u.Message}");
        Console.WriteLine();
        Assert.True(summary.Success >= 1, "恢复推送应至少成功一个仓库");

        // 6) 不产生重复提交：恢复后 HEAD 未变；远端与本地一致；提交序列恰为 seed → commitA → 用户提交C
        string headAfterRecovery = await HeadAsync(work);
        Assert.Equal(headBeforeRecovery, headAfterRecovery, "恢复推送不应产生新提交（无重复提交）");
        string remoteHead = (await RunOk("T7/remote-head", work, null, "ls-remote", remote, "refs/heads/main")).StdOut;
        Assert.Contains(headAfterRecovery, remoteHead, "远端应收到本地保留的提交");
        string logCount = (await RunOk("T7/log-count", work, null, "rev-list", "--count", "HEAD")).StdOut.Trim();
        Assert.Equal("3", logCount, "提交历史应恰为 3 个（seed、选择性提交、用户提交C），无重复提交");
        GitResult ancestor = await RunOk("T7/ancestor", work, null, "merge-base", "--is-ancestor", commitA, headAfterRecovery);
        Assert.True(ancestor.ExitCode == 0, "选择性提交应是恢复后历史的祖先");
    }

    // ==================== T8：普通 Git 操作安全性 ====================

    /// <summary>
    /// T8：选择性上传完成后立即执行全部只读检查命令（原始转储），
    /// 然后执行普通 git commit（不加 add，直接提交当前索引）。
    /// 要求：普通 git commit 不会因幻象暂存回滚已上传文件；用户自己的暂存正常提交。
    /// </summary>
    [Test]
    public async Task T8_PlainGitCommit_DoesNotRollbackUploadedFile()
    {
        (string work, _) = await CreateRepoWithRemoteAsync("t8", ("A.txt", "A-v1"), ("C.txt", "C-v1"));
        await File.WriteAllTextAsync(Path.Combine(work, "A.txt"), "A-v2");
        await File.WriteAllTextAsync(Path.Combine(work, "C.txt"), "C-staged-v2");
        await RunOk("T8/stage-C", work, null, "add", "C.txt");

        EngineHost host = NewHost("t8");
        RepoSession s = await host.AddRepoAsync(new RepoInfo { Name = "t8", Path = work, Enabled = true });
        using var svc = new SelectiveUploadService(host);

        SelectiveUploadOutcome outcome = await svc.UploadSelectedAsync(s.Repo.Id, new[] { "A.txt" });
        LogOutcome("T8", outcome);
        Assert.Equal(SelectiveUploadKind.Success, outcome.Kind);

        // 任务指定的只读检查命令（全部原始转储）
        await RunOk("T8/status", work, null, "status", "--porcelain");
        await RunOk("T8/ls-files", work, null, "ls-files", "--stage");
        await RunOk("T8/diff", work, null, "diff");
        await RunOk("T8/diff-cached", work, null, "diff", "--cached");
        await RunOk("T8/diff-cached-names", work, null, "diff", "--cached", "--name-only");
        await RunOk("T8/show", work, null, "show", "--name-status", "HEAD");
        await RunOk("T8/tree", work, null, "cat-file", "-p", "HEAD^{tree}");

        // 普通 git commit：直接提交当前索引（不 add）。修复后索引中 A 与新 HEAD 一致 → 只提交用户的 C 暂存。
        await RunOk("T8/plain-commit", work, IdentityEnv, "commit", "-q", "-m", "plain commit of index");

        // 1) 已上传的 A.txt 未被回滚
        Assert.Equal("A-v2", (await ShowAsync(work, "HEAD:A.txt")).Trim(),
            "普通 git commit 后 HEAD 中 A.txt 应仍为 A-v2（不得回滚已上传内容）");

        // 2) 本次普通提交只含用户自己的暂存 C.txt
        string nameStatus = (await RunOk("T8/plain-show", work, null, "diff", "--name-status", "HEAD^", "HEAD")).StdOut.Trim();
        Assert.Equal("M\tC.txt", nameStatus, "普通提交应只含 C.txt（A 的索引应与 HEAD 一致）");
        Assert.Equal("C-staged-v2", (await ShowAsync(work, "HEAD:C.txt")).Trim(), "C.txt 暂存内容应被正常提交");

        // 3) 工作区未被破坏
        Assert.Equal("A-v2", (await File.ReadAllTextAsync(Path.Combine(work, "A.txt"))).Trim(), "工作区 A.txt 应保留");
        Assert.Equal("C-staged-v2", (await File.ReadAllTextAsync(Path.Combine(work, "C.txt"))).Trim(), "工作区 C.txt 应保留");
    }
}
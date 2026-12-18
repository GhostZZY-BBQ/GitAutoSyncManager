using System.Diagnostics;
using GasM.Core.Git;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// Git CLI 封装测试：全部使用真实 git.exe 与真实临时仓库，无 Mock。
/// 远程用本地 bare 仓库模拟 origin；网络分类用不可达 URL 验证（DNS 层失败，不依赖 TLS）。
/// 超时机制用 cmd.exe + ping 真实进程验证。
/// </summary>
public sealed class GitRepoTests : IDisposable
{
    private readonly string _root;
    private readonly GitCli _cli;

    private static readonly GitIdentity TestIdentity = new("Tester", "tester@example.com");

    private static readonly IReadOnlyDictionary<string, string> IdentityEnv =
        new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "Tester",
            ["GIT_AUTHOR_EMAIL"] = "tester@example.com",
            ["GIT_COMMITTER_NAME"] = "Tester",
            ["GIT_COMMITTER_EMAIL"] = "tester@example.com",
        };

    public GitRepoTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.GitTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _cli = new GitCli();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    // ---------- 工具 ----------

    private Task<GitResult> Git(string dir, IReadOnlyDictionary<string, string>? env, params string[] args)
        => _cli.RunAsync(dir, args, env);

    private async Task<string> HeadOid(string repo)
    {
        var r = await Git(repo, null, "rev-parse", "HEAD");
        Assert.True(r.Success, "rev-parse HEAD 失败: " + r.Output);
        return r.StdOut.Trim();
    }

    /// <summary>创建含 a.txt、b.txt 一次提交的仓库。</summary>
    private async Task<string> InitRepoWithTwoFiles(string name)
    {
        string repo = Path.Combine(_root, name);
        Directory.CreateDirectory(repo);
        Assert.True((await Git(repo, null, "init", "-q", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v1\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "b.txt"), "b v1\n");
        Assert.True((await Git(repo, IdentityEnv, "add", "-A")).Success);
        Assert.True((await Git(repo, IdentityEnv, "commit", "-q", "-m", "init")).Success);
        return repo;
    }

    // ---------- 测试 ----------

    [Test]
    public async Task IsRepo_Branch_Head_Lifecycle()
    {
        string repo = Path.Combine(_root, "lifecycle");
        Directory.CreateDirectory(repo);
        var init = await Git(repo, null, "init", "-q", "-b", "main");
        Assert.True(init.Success, init.Output);

        var git = new GitRepo(repo, _cli, TestIdentity);
        Assert.True(await git.IsRepoAsync());
        Assert.Equal("main", await git.CurrentBranchAsync()); // init -b 后分支已存在（未出生）
        Assert.Null(await git.HeadOidAsync());                 // 尚无提交
        var (remote0, branch0) = await git.UpstreamAsync();
        Assert.Null(remote0);
        Assert.Null(branch0);

        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "1");
        Assert.True((await Git(repo, IdentityEnv, "add", "-A")).Success);
        Assert.True((await Git(repo, IdentityEnv, "commit", "-q", "-m", "init")).Success);
        Assert.Equal("main", await git.CurrentBranchAsync());
        Assert.NotNull(await git.HeadOidAsync());
    }

    [Test]
    public async Task Status_DetectsAddModifyDeleteUntracked()
    {
        string repo = await InitRepoWithTwoFiles("status");
        var git = new GitRepo(repo, _cli, TestIdentity);

        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v2\n"); // 未暂存修改
        File.Delete(Path.Combine(repo, "b.txt"));                            // 未暂存删除
        await File.WriteAllTextAsync(Path.Combine(repo, "c.txt"), "c\n");    // 未跟踪
        await File.WriteAllTextAsync(Path.Combine(repo, "d.txt"), "d\n");    // 已暂存新增
        Assert.True((await Git(repo, IdentityEnv, "add", "d.txt")).Success);

        var st = await git.StatusAsync();
        Assert.Equal("main", st.Branch);
        var byPath = st.Entries.ToDictionary(e => e.Path);
        Assert.True(byPath.ContainsKey("a.txt"));
        Assert.Equal(' ', byPath["a.txt"].X);
        Assert.Equal('M', byPath["a.txt"].Y);
        Assert.Equal(' ', byPath["b.txt"].X);
        Assert.Equal('D', byPath["b.txt"].Y);
        Assert.Equal('?', byPath["c.txt"].X);
        Assert.Equal('?', byPath["c.txt"].Y);
        Assert.Equal('A', byPath["d.txt"].X);
        Assert.Equal(' ', byPath["d.txt"].Y);
        Assert.True(st.HasStaged);
        Assert.True(st.HasUnstaged);
    }

    [Test]
    public async Task CommitIsolated_UsesSeparateIndex_NeverTouchesUserIndex()
    {
        string repo = await InitRepoWithTwoFiles("isolated");
        var git = new GitRepo(repo, _cli, TestIdentity);

        // 用户在自己的 index 中暂存 u.txt
        await File.WriteAllTextAsync(Path.Combine(repo, "u.txt"), "u\n");
        Assert.True((await Git(repo, IdentityEnv, "add", "u.txt")).Success);

        string indexPath = Path.Combine(repo, ".git", "index");
        byte[] indexBefore = await File.ReadAllBytesAsync(indexPath);
        string headBefore = (await git.HeadOidAsync())!;

        // 用独立 index 提交 a.txt 与 e.txt（不含用户暂存的 u.txt）
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v2\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "e.txt"), "e\n");
        var outcome = await git.CommitIsolatedAsync(new[] { "a.txt", "e.txt" }, "隔离提交");

        Assert.Equal(CommitOutcomeKind.Success, outcome.Kind);
        Assert.NotNull(outcome.CommitOid);
        string headAfter = (await git.HeadOidAsync())!;
        Assert.NotEqual(headBefore, headAfter);
        Assert.Equal(headAfter, outcome.CommitOid);

        // 用户的 .git/index 必须分毫未动
        byte[] indexAfter = await File.ReadAllBytesAsync(indexPath);
        Assert.True(indexBefore.SequenceEqual(indexAfter), "用户的 .git/index 不得被修改");

        // 用户暂存的 u.txt 仍然在用户的 index 中
        var st = await git.StatusAsync();
        Assert.True(st.Entries.Any(e => e.Path == "u.txt" && e.X == 'A'), "u.txt 应仍被用户暂存");

        // 新提交只包含 a.txt 与 e.txt
        var show = await Git(repo, null, "show", "--name-only", "--format=", outcome.CommitOid!);
        Assert.Contains("a.txt", show.StdOut);
        Assert.Contains("e.txt", show.StdOut);
        Assert.False(show.StdOut.Contains("u.txt"), "u.txt 不得被提交");
        Assert.False(show.StdOut.Contains("b.txt"), "b.txt 不得被提交");
    }

    [Test]
    public async Task CommitIsolated_NothingToCommit_WhenTreeUnchanged()
    {
        string repo = await InitRepoWithTwoFiles("nothing");
        var git = new GitRepo(repo, _cli, TestIdentity);
        string headBefore = (await git.HeadOidAsync())!;

        var outcome = await git.CommitIsolatedAsync(new[] { "a.txt" }, "内容未变");
        Assert.Equal(CommitOutcomeKind.NothingToCommit, outcome.Kind);
        Assert.Null(outcome.CommitOid);
        Assert.Equal(headBefore, await git.HeadOidAsync());
    }

    [Test]
    public async Task CommitIsolated_IdentityFallback_WithoutGitConfig()
    {
        string repo = await InitRepoWithTwoFiles("identity");
        // 通过空的全局配置 + 禁用系统配置隔离一切 git 配置，且不提供 identity
        // → 必须走内置回退身份，否则 commit-tree 会因 empty ident 失败
        string emptyCfg = Path.Combine(_root, "empty.gitconfig");
        await File.WriteAllTextAsync(emptyCfg, "");
        var git = new GitRepo(repo, _cli, identity: null, extraEnv: new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = emptyCfg,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
        });

        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v2\n");
        var outcome = await git.CommitIsolatedAsync(new[] { "a.txt" }, "回退身份");
        Assert.Equal(CommitOutcomeKind.Success, outcome.Kind);

        var log = await Git(repo, null, "log", "-1", "--format=%an|%ae");
        Assert.False(log.StdOut.StartsWith("|"), "作者名不得为空");
        Assert.True(log.StdOut.Contains("@"), "作者邮箱不得为空");
    }

    [Test]
    public async Task Upstream_AheadBehind_Push_WithBareRemote()
    {
        string bare = Path.Combine(_root, "origin.git");
        Assert.True((await Git(_root, null, "init", "-q", "--bare", "-b", "main", bare)).Success);
        string repo = await InitRepoWithTwoFiles("pushrepo");
        var git = new GitRepo(repo, _cli, TestIdentity);

        Assert.True((await Git(repo, null, "remote", "add", "origin", bare)).Success);
        var pushInit = await git.PushAsync("origin", "main");
        Assert.Equal(PushResultKind.Success, pushInit.Kind);
        Assert.True((await Git(repo, null, "branch", "--set-upstream-to=origin/main", "main")).Success);

        var (remote, branch) = await git.UpstreamAsync();
        Assert.Equal("origin", remote);
        Assert.Equal("main", branch);

        var ab = await git.AheadBehindAsync("origin", "main");
        Assert.True(ab.IsValid);
        Assert.Equal(0, ab.Behind);
        Assert.Equal(0, ab.Ahead);

        // 本地新提交 → ahead 1
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v2\n");
        var co = await git.CommitIsolatedAsync(new[] { "a.txt" }, "v2");
        Assert.Equal(CommitOutcomeKind.Success, co.Kind);
        ab = await git.AheadBehindAsync("origin", "main");
        Assert.Equal(1, ab.Ahead);
        Assert.Equal(0, ab.Behind);

        // 推送 → bare 仓库的 main 与本地 HEAD 一致
        var push = await git.PushAsync("origin", "main");
        Assert.Equal(PushResultKind.Success, push.Kind);
        string bareHead = (await Git(bare, null, "rev-parse", "main")).StdOut.Trim();
        Assert.Equal(await git.HeadOidAsync(), bareHead);
    }

    [Test]
    public async Task Push_NonFastForward_Classified()
    {
        string bare = Path.Combine(_root, "nnf.git");
        Assert.True((await Git(_root, null, "init", "-q", "--bare", "-b", "main", bare)).Success);
        string repo1 = await InitRepoWithTwoFiles("nnf1");
        Assert.True((await Git(repo1, null, "remote", "add", "origin", bare)).Success);
        Assert.True((await Git(repo1, IdentityEnv, "push", "-q", "origin", "main")).Success);

        // clone2 推进远程
        string repo2 = Path.Combine(_root, "nnf2");
        Assert.True((await Git(_root, null, "clone", "-q", bare, repo2)).Success);
        await File.WriteAllTextAsync(Path.Combine(repo2, "x.txt"), "x\n");
        Assert.True((await Git(repo2, IdentityEnv, "add", "-A")).Success);
        Assert.True((await Git(repo2, IdentityEnv, "commit", "-q", "-m", "remote advance")).Success);
        Assert.True((await Git(repo2, IdentityEnv, "push", "-q", "origin", "main")).Success);

        // repo1 本地提交后推送 → 必须被归类为非快进冲突
        var git1 = new GitRepo(repo1, _cli, TestIdentity);
        await File.WriteAllTextAsync(Path.Combine(repo1, "a.txt"), "a v2\n");
        Assert.Equal(CommitOutcomeKind.Success,
            (await git1.CommitIsolatedAsync(new[] { "a.txt" }, "local")).Kind);
        var push = await git1.PushAsync("origin", "main");
        Assert.Equal(PushResultKind.NonFastForward, push.Kind);
    }

    [Test]
    public async Task Push_NetworkFailure_Classified()
    {
        string repo = await InitRepoWithTwoFiles("netfail");
        var git = new GitRepo(repo, _cli, TestIdentity);
        Assert.True((await Git(repo, null, "remote", "add", "origin",
            "https://invalid.invalid.invalid/gasM/x.git")).Success);

        var push = await git.PushAsync("origin", "main", timeoutMs: 30_000);
        Assert.Equal(PushResultKind.Network, push.Kind);
    }

    [Test]
    public async Task UpdateRefCas_Mismatch_ReturnsFalse()
    {
        string repo = await InitRepoWithTwoFiles("cas");
        var git = new GitRepo(repo, _cli, TestIdentity);
        string head1 = (await git.HeadOidAsync())!;

        // 正常提交推进到 head2
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a v2\n");
        Assert.True((await Git(repo, IdentityEnv, "commit", "-q", "-am", "v2")).Success);
        string head2 = (await git.HeadOidAsync())!;

        // old 不匹配 → 失败且 ref 不变
        Assert.False(await git.UpdateRefCasAsync(
            "refs/heads/main", head1, new string('0', 40)));
        Assert.Equal(head2, await git.HeadOidAsync());

        // old 匹配 → 成功
        Assert.True(await git.UpdateRefCasAsync("refs/heads/main", head1, head2));
        Assert.Equal(head1, await git.HeadOidAsync());
    }

    [Test]
    public async Task Push_MissingRemoteRepository_Classified()
    {
        // 远程路径不存在：git 输出 "does not appear to be a git repository" +
        // "Could not read from remote repository"，必须归类为 Network（不依赖 sh/传输层）
        string repo = await InitRepoWithTwoFiles("missingremote");
        var git = new GitRepo(repo, _cli, TestIdentity);
        Assert.True((await Git(repo, null, "remote", "add", "origin",
            Path.Combine(_root, "does-not-exist.git"))).Success);

        var push = await git.PushAsync("origin", "main", timeoutMs: 30_000);
        Assert.Equal(PushResultKind.Network, push.Kind);
    }

    [Test]
    public async Task MissingGitExecutable_ReturnsFailedResult_NoCrash()
    {
        var bogus = new GitCli(Path.Combine(_root, "no-such-git.exe"));
        var r = await bogus.RunAsync(_root, new[] { "status" });
        Assert.False(r.Success);
        Assert.True(r.TimedOut || r.ExitCode != 0);
    }

    [Test]
    public async Task Timeout_KillsProcess()
    {
        // 用真实进程（cmd + ping 长休眠）验证超时终止机制
        var cli = new GitCli("cmd.exe");
        var sw = Stopwatch.StartNew();
        var r = await cli.RunAsync(_root, new[] { "/c", "ping", "-n", "60", "127.0.0.1" }, timeoutMs: 1500);
        Assert.True(r.TimedOut, "应标记为超时");
        Assert.True(sw.ElapsedMilliseconds < 30_000, "超时后应立即终止进程");
    }

    [Test]
    public async Task RepoPath_WithSpacesAndCJK_Works()
    {
        string repo = Path.Combine(_root, "中文 测试 repo");
        Directory.CreateDirectory(repo);
        Assert.True((await Git(repo, null, "init", "-q", "-b", "main")).Success);
        await File.WriteAllTextAsync(Path.Combine(repo, "文件 一.txt"), "内容\n");
        Assert.True((await Git(repo, IdentityEnv, "add", "-A")).Success);
        Assert.True((await Git(repo, IdentityEnv, "commit", "-q", "-m", "初始")).Success);

        var git = new GitRepo(repo, _cli, TestIdentity);
        Assert.True(await git.IsRepoAsync());
        var st = await git.StatusAsync();
        Assert.Equal("main", st.Branch);

        await File.WriteAllTextAsync(Path.Combine(repo, "新 文件.txt"), "new\n");
        var co = await git.CommitIsolatedAsync(new[] { "新 文件.txt" }, "中文提交");
        Assert.Equal(CommitOutcomeKind.Success, co.Kind);
        var show = await Git(repo, null, "-c", "core.quotepath=false", "show", "--name-only", "--format=", co.CommitOid!);
        Assert.Contains("新 文件.txt", show.StdOut);
    }

    [Test]
    public async Task RemoteExists_MissingAndAdded()
    {
        string repo = await InitRepoWithTwoFiles("remote-exists");
        var git = new GitRepo(repo, _cli, TestIdentity);

        Assert.False(await git.RemoteExistsAsync("origin"), "未配置时不应存在");

        Assert.True((await Git(repo, null, "remote", "add", "origin",
            "https://example.com/x.git")).Success);
        Assert.True(await git.RemoteExistsAsync("origin"), "添加后应存在");
        Assert.False(await git.RemoteExistsAsync("upstream"), "其他远程名不应误判");
    }

    [Test]
    public async Task SyncIndexToHead_EliminatesPhantomStagedAfterIsolatedCommit()
    {
        // 隔离提交不触碰主索引 → 主索引落后于新 HEAD → status 出现幻象"已暂存"。
        // SyncIndexToHead（read-tree）把主索引同步到新 HEAD 后应恢复干净。
        string repo = await InitRepoWithTwoFiles("index-sync");
        var git = new GitRepo(repo, _cli, TestIdentity);

        await File.WriteAllTextAsync(Path.Combine(repo, "c.txt"), "c\n");
        var co = await git.CommitIsolatedAsync(new[] { "c.txt" }, "add c");
        Assert.Equal(CommitOutcomeKind.Success, co.Kind);

        var stBefore = await git.StatusAsync();
        Assert.True(stBefore.HasStaged, "索引同步前应出现幻象暂存（主索引落后于 HEAD）");

        Assert.True(await git.SyncIndexToHeadAsync(co.CommitOid!));

        var stAfter = await git.StatusAsync();
        Assert.False(stAfter.HasStaged, "索引同步后工作区应干净");

        // 提交内容不受索引同步影响
        var show = await Git(repo, null, "-c", "core.quotepath=false",
            "show", "--name-only", "--format=", co.CommitOid!);
        Assert.Contains("c.txt", show.StdOut);
    }
}

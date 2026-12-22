using System.Text;

namespace GasM.Core.Git;

/// <summary>
/// 单个本地 git 仓库的安全操作封装。
/// 公共 API 面即命令白名单：只暴露读取（status/rev-parse/symbolic-ref/rev-list/config）、
/// 暂存（add）、隔离提交（独立 GIT_INDEX_FILE + commit-tree + update-ref CAS）、fetch/push/update-ref(CAS)。
/// 不暴露 reset/clean/checkout/restore 等任何破坏性命令。
/// 自动提交绝不触碰用户的 .git/index：全程使用独立临时索引，提交指针以 CAS 方式更新，
/// 若用户并发移动了分支，CAS 失败并返回 CasConflict，由引擎暂停处理。
/// </summary>
public sealed class GitRepo
{
    /// <summary>未配置任何身份时使用的内置回退身份。</summary>
    public static readonly GitIdentity FallbackIdentity = new("Git Auto Sync Manager", "autosync@local");

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly GitCli _cli;
    private readonly GitIdentity? _identity;
    private readonly IReadOnlyDictionary<string, string>? _extraEnv;

    public string RepoPath { get; }

    // ---------- 隔离提交临时目录 ----------

    private static string? _tempDirCache;
    private static readonly object _tempDirSync = new();

    /// <summary>
    /// 隔离提交的临时目录（临时索引/pathspec）：优先系统 Temp；
    /// 不可写时（受限运行环境，如进程沙箱禁止写 Temp）回退到 %LOCALAPPDATA%\GasM\tmp。
    /// 结果进程内缓存；全部候选都不可写时返回系统 Temp（由调用方自然报错）。
    /// </summary>
    private static string ResolveTempDir()
    {
        string? cached = _tempDirCache;
        if (cached != null) return cached;
        lock (_tempDirSync)
        {
            if (_tempDirCache != null) return _tempDirCache;
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GasM", "tmp");
            foreach (string candidate in new[] { Path.GetTempPath(), fallback })
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                    string probe = Path.Combine(candidate, ".gasM-probe-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllBytes(probe, Array.Empty<byte>());
                    File.Delete(probe);
                    _tempDirCache = candidate;
                    return candidate;
                }
                catch { /* 该候选目录不可写：尝试下一个 */ }
            }
            return Path.GetTempPath();
        }
    }

    /// <param name="path">仓库工作目录。</param>
    /// <param name="cli">git 执行器；null 时自动解析。</param>
    /// <param name="identity">显式提交身份；null 时使用仓库配置，再缺失则用 FallbackIdentity。</param>
    /// <param name="extraEnv">附加到所有 git 调用的环境变量（测试/特殊环境隔离用）。</param>
    public GitRepo(
        string path,
        GitCli? cli = null,
        GitIdentity? identity = null,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        RepoPath = path;
        _cli = cli ?? new GitCli();
        _identity = identity;
        _extraEnv = extraEnv;
    }

    // ---------- 内部执行 ----------

    private Task<GitResult> Git(
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null,
        int timeoutMs = GitCli.DefaultTimeoutMs,
        CancellationToken ct = default)
        => _cli.RunAsync(RepoPath, args, MergeEnv(env), timeoutMs, ct);

    private IReadOnlyDictionary<string, string>? MergeEnv(IReadOnlyDictionary<string, string>? env)
    {
        if (_extraEnv == null && env == null) return null;
        var dict = new Dictionary<string, string>();
        if (_extraEnv != null)
            foreach (var kv in _extraEnv) dict[kv.Key] = kv.Value;
        if (env != null)
            foreach (var kv in env) dict[kv.Key] = kv.Value;
        return dict;
    }

    // ---------- 读取操作 ----------

    public async Task<bool> IsRepoAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(RepoPath)) return false;
        var r = await Git(new[] { "rev-parse", "--git-dir" }, ct: ct);
        return r.Success;
    }

    /// <summary>当前分支名；未出生（无提交）的仓库在 init -b 后也能返回分支名。</summary>
    public async Task<string?> CurrentBranchAsync(CancellationToken ct = default)
    {
        var r = await Git(new[] { "symbolic-ref", "--short", "HEAD" }, ct: ct);
        return r.Success ? r.StdOut.Trim() : null;
    }

    /// <summary>HEAD 提交 OID； unborn（尚无提交）时为 null。</summary>
    public async Task<string?> HeadOidAsync(CancellationToken ct = default)
    {
        var r = await Git(new[] { "rev-parse", "HEAD" }, ct: ct);
        return r.Success ? r.StdOut.Trim() : null;
    }

    /// <summary>上游 (remote, branch)；未配置上游时为 (null, null)。</summary>
    public async Task<(string? Remote, string? Branch)> UpstreamAsync(CancellationToken ct = default)
    {
        var r = await Git(new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" }, ct: ct);
        if (!r.Success) return (null, null);
        var full = r.StdOut.Trim(); // 形如 origin/main
        int idx = full.IndexOf('/');
        if (idx <= 0) return (full, null);
        return (full[..idx], full[(idx + 1)..]);
    }

    /// <summary>远程是否存在（读取 remote 配置，只读安全）。引擎据此决定推送目标或跳过推送。</summary>
    public async Task<bool> RemoteExistsAsync(string remote = "origin", CancellationToken ct = default)
    {
        var r = await Git(new[] { "remote", "get-url", remote }, ct: ct);
        return r.Success;
    }

    /// <summary>
    /// 将主索引同步到指定提交（read-tree，仅重写 .git/index，不触碰工作区与 HEAD）。
    /// 用途：隔离提交（独立索引）不更新主索引，主索引会落后于新 HEAD，
    /// 导致 git status 报告幻象"已暂存"；隔离提交成功后调用本方法消除幻象。
    /// 安全前提由调用方保证：主索引相对旧 HEAD 无用户暂存内容时才应同步。
    /// </summary>
    public async Task<bool> SyncIndexToHeadAsync(string commitOid, CancellationToken ct = default)
    {
        var r = await Git(new[] { "read-tree", commitOid }, ct: ct);
        return r.Success;
    }

    /// <summary>
    /// 仅把指定路径的索引条目同步到目标提交（等效于 git reset 配合这些路径的 pathspec），
    /// 不触碰工作区、HEAD 或其他路径的索引条目。
    /// 用途：隔离提交成功后主索引落后于新 HEAD，使 git status 对已提交文件报告幻象"已暂存"；
    /// 全量 read-tree 同步（SyncIndexToHeadAsync）会清空用户其他暂存内容，故仅适用于无其他暂存时。
    /// 本方法只同步"本次提交的路径"，既消除幻象暂存，又保留用户其余暂存区。
    /// 对已删除或重命名移走（不在目标提交树中）的路径，会移除其主索引条目。
    /// </summary>
    public async Task<bool> SyncIndexPathsToCommitAsync(
        string commitOid, IReadOnlyList<string> filesRelative, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(commitOid) || filesRelative.Count == 0) return false;

        string tempDir = ResolveTempDir();
        string tempPathspec = Path.Combine(tempDir, $"gasM-pathspec-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllBytesAsync(
                tempPathspec,
                Utf8NoBom.GetBytes(string.Join('\0', filesRelative) + "\0"), ct);

            var r = await Git(new[]
            {
                "reset", commitOid,
                $"--pathspec-from-file={tempPathspec}",
                "--pathspec-file-nul",
            }, ct: ct);
            return r.Success;
        }
        finally
        {
            TryDelete(tempPathspec);
        }
    }

    /// <summary>
    /// 工作区状态（porcelain v1, -z, -b 解析）。
    /// 使用 --untracked-files=all：未跟踪目录不被折叠，逐文件上报，
    /// 同步引擎据此对每个新文件独立执行排除规则与文件策略。
    /// </summary>
    public async Task<GitStatus> StatusAsync(CancellationToken ct = default)
    {
        var r = await Git(new[] { "status", "--porcelain=v1", "-z", "-b", "--untracked-files=all" }, ct: ct);
        return ParseStatus(r.Success ? r.StdOut : "");
    }

    /// <summary>fetch 远程（--prune 清理失效的远程跟踪引用；仅影响远程跟踪，安全）。</summary>
    public Task<GitResult> FetchAsync(string remote = "origin", CancellationToken ct = default)
        => Git(new[] { "fetch", remote, "--prune" }, timeoutMs: GitCli.NetworkTimeoutMs, ct: ct);

    /// <summary>
    /// 相对远程分支的落后/领先数。依赖 fetch 后的远程跟踪引用；
    /// 远程分支不存在或解析失败时返回 AheadBehind.Unknown。
    /// </summary>
    public async Task<AheadBehind> AheadBehindAsync(string remote, string branch, CancellationToken ct = default)
    {
        var r = await Git(
            new[] { "rev-list", "--left-right", "--count", $"{remote}/{branch}...HEAD" }, ct: ct);
        if (!r.Success) return AheadBehind.Unknown;
        var parts = r.StdOut.Trim().Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2
            || !long.TryParse(parts[0], out var behind)
            || !long.TryParse(parts[1], out var ahead))
            return AheadBehind.Unknown;
        return new AheadBehind((int)behind, (int)ahead);
    }

    // ---------- .gitignore 支持（只读 / 安全） ----------

    /// <summary>
    /// 枚举索引中全部已跟踪文件（git ls-files -z）。只读，不修改索引与工作区。
    /// 仓库尚无提交时返回空列表。
    /// </summary>
    public async Task<IReadOnlyList<string>> ListTrackedFilesAsync(CancellationToken ct = default)
    {
        var r = await Git(new[] { "ls-files", "-z" }, ct: ct);
        if (!r.Success) return Array.Empty<string>();
        return ParseZList(r.StdOut);
    }

    /// <summary>
    /// 用 git check-ignore 判定给定仓库相对路径中哪些命中忽略规则。
    /// 路径经命令行参数传入（本方法仅用于少量验证样本路径，无需 stdin）；
    /// 注意：check-ignore 的 -z 仅在配合 --stdin 时可用，参数模式下 git 以换行符
    /// 分隔回显命中的路径，故此处按行解析。
    /// 退出码 0=至少一个命中、1=无命中（均属正常）；其余退出码视为失败。
    /// noIndex=true 时忽略索引状态、纯按规则判定（用于已跟踪文件影响分析）。
    /// </summary>
    public async Task<GitCheckIgnoreResult> CheckIgnoreAsync(
        IReadOnlyList<string> paths, bool noIndex = false, CancellationToken ct = default)
    {
        if (paths == null || paths.Count == 0)
            return new GitCheckIgnoreResult(true, Array.Empty<string>(), string.Empty);

        var args = new List<string> { "check-ignore" };
        if (noIndex) args.Add("--no-index");
        args.AddRange(paths);
        var r = await Git(args, ct: ct);

        if (r.TimedOut)
            return new GitCheckIgnoreResult(false, Array.Empty<string>(), r.StdErr);
        if (r.ExitCode != 0 && r.ExitCode != 1)
            return new GitCheckIgnoreResult(false, Array.Empty<string>(), r.StdErr);

        return new GitCheckIgnoreResult(true, ParseNewlineList(r.StdOut), string.Empty);
    }

    private static IReadOnlyList<string> ParseZList(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var tok in raw.Split('\0'))
        {
            if (tok.Length > 0) list.Add(tok);
        }
        return list;
    }

    /// <summary>按换行符切分（git check-ignore 参数模式的回显为每行一个路径）。</summary>
    private static IReadOnlyList<string> ParseNewlineList(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var line in raw.Split('\n'))
        {
            string t = line.TrimEnd('\r');
            if (t.Length > 0) list.Add(t);
        }
        return list;
    }

    // ---------- 推送 ----------

    public async Task<GitPushResult> PushAsync(
        string remote = "origin",
        string? branch = null,
        int timeoutMs = GitCli.NetworkTimeoutMs,
        CancellationToken ct = default)
    {
        var args = new List<string> { "push", remote };
        if (!string.IsNullOrEmpty(branch)) args.Add(branch);
        var r = await Git(args, timeoutMs: timeoutMs, ct: ct);
        return new GitPushResult(ClassifyPush(r), r);
    }

    private static PushResultKind ClassifyPush(GitResult r)
    {
        if (r.Success) return PushResultKind.Success;
        if (r.TimedOut) return PushResultKind.Timeout;

        string text = r.StdOut + "\n" + r.StdErr;

        // 非快进（远程领先/分叉）——必须先于网络类判断
        if (text.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
            || text.Contains("[rejected]", StringComparison.Ordinal))
            return PushResultKind.NonFastForward;

        if (text.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid username or password", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Permission denied (publickey)", StringComparison.OrdinalIgnoreCase)
            || text.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase))
            return PushResultKind.AuthFailed;

        if (text.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unable to access", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
            || text.Contains("does not appear to be a git repository", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Connection reset", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("failed to connect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("proxy", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SSL", StringComparison.Ordinal))
            return PushResultKind.Network;

        return PushResultKind.Unknown;
    }

    // ---------- 引用更新（CAS） ----------

    /// <summary>
    /// 原子更新引用：expectedOldOid 与当前值一致才写入 newOid。
    /// expectedOldOid 为 null 时不做 CAS（仅用于创建）。
    /// </summary>
    public async Task<bool> UpdateRefCasAsync(
        string refName, string newOid, string? expectedOldOid, CancellationToken ct = default)
    {
        var args = new List<string> { "update-ref", refName, newOid };
        if (expectedOldOid != null) args.Add(expectedOldOid);
        var r = await Git(args, ct: ct);
        return r.Success;
    }

    // ---------- 隔离提交 ----------

    /// <summary>
    /// 用独立临时索引提交指定文件（含删除），全程不触碰用户的 .git/index：
    /// read-tree HEAD → add -A(pathspec) → write-tree → commit-tree → update-ref(CAS)。
    /// 树与 HEAD 一致时返回 NothingToCommit（不产生空提交）；
    /// 分支被并发更新时 CAS 失败返回 CasConflict。
    /// </summary>
    public async Task<GitCommitOutcome> CommitIsolatedAsync(
        IReadOnlyList<string> filesRelative, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            return new GitCommitOutcome(CommitOutcomeKind.Error, null, "提交信息不能为空");

        string? branch = await CurrentBranchAsync(ct);
        if (branch == null)
            return new GitCommitOutcome(CommitOutcomeKind.NoHead, null, "仓库无当前分支（unborn HEAD）");
        string? head = await HeadOidAsync(ct);

        string tempDir = ResolveTempDir();
        string tempIndex = Path.Combine(tempDir, $"gasM-index-{Guid.NewGuid():N}");
        string? tempPathspec = null;
        try
        {
            var indexEnv = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tempIndex };

            // 1. 隔离索引以 HEAD 树为起点（HEAD 存在时）
            if (head != null)
            {
                var rt = await Git(new[] { "read-tree", head }, indexEnv, ct: ct);
                if (!rt.Success)
                    return new GitCommitOutcome(CommitOutcomeKind.Error, null, "read-tree 失败: " + rt.Output);
            }

            // 2. 暂存候选文件（-A 含删除；pathspec-from-file 支持大量文件与特殊字符）
            if (filesRelative.Count > 0)
            {
                tempPathspec = Path.Combine(tempDir, $"gasM-pathspec-{Guid.NewGuid():N}");
                await File.WriteAllBytesAsync(
                    tempPathspec,
                    Utf8NoBom.GetBytes(string.Join('\0', filesRelative) + "\0"), ct);

                var add = await Git(new[]
                {
                    "add", "-A",
                    $"--pathspec-from-file={tempPathspec}",
                    "--pathspec-file-nul",
                }, indexEnv, ct: ct);
                if (!add.Success)
                    return new GitCommitOutcome(CommitOutcomeKind.Error, null, "add 失败: " + add.Output);
            }

            // 3. 生成树对象
            var wt = await Git(new[] { "write-tree" }, indexEnv, ct: ct);
            if (!wt.Success)
                return new GitCommitOutcome(CommitOutcomeKind.Error, null, "write-tree 失败: " + wt.Output);
            string treeOid = wt.StdOut.Trim();

            // 4. 树与 HEAD 一致 → 无变化可提交
            if (head != null)
            {
                var ht = await Git(new[] { "rev-parse", head + "^{tree}" }, ct: ct);
                if (ht.Success && string.Equals(ht.StdOut.Trim(), treeOid, StringComparison.OrdinalIgnoreCase))
                    return new GitCommitOutcome(CommitOutcomeKind.NothingToCommit, null, "内容与当前 HEAD 一致");
            }

            // 5. commit-tree（身份：显式 identity → 仓库配置 → 内置回退）
            var (name, email) = await ResolveIdentityAsync(ct);
            var commitEnv = new Dictionary<string, string>(indexEnv)
            {
                ["GIT_AUTHOR_NAME"] = name,
                ["GIT_AUTHOR_EMAIL"] = email,
                ["GIT_COMMITTER_NAME"] = name,
                ["GIT_COMMITTER_EMAIL"] = email,
            };
            var ctArgs = new List<string> { "commit-tree", treeOid };
            if (head != null) { ctArgs.Add("-p"); ctArgs.Add(head); }
            ctArgs.Add("-m"); ctArgs.Add(message);
            var cmt = await Git(ctArgs, commitEnv, ct: ct);
            if (!cmt.Success)
                return new GitCommitOutcome(CommitOutcomeKind.Error, null, "commit-tree 失败: " + cmt.Output);
            string commitOid = cmt.StdOut.Trim();

            // 6. update-ref CAS：old 为调用开始时的 HEAD，防止覆盖用户并发提交
            var urArgs = new List<string> { "update-ref", $"refs/heads/{branch}", commitOid };
            if (head != null) urArgs.Add(head);
            var ur = await Git(urArgs, ct: ct);
            if (!ur.Success)
                return new GitCommitOutcome(CommitOutcomeKind.CasConflict, null,
                    "分支被并发更新（CAS 失败）: " + ur.Output);

            return new GitCommitOutcome(CommitOutcomeKind.Success, commitOid, "提交成功");
        }
        catch (Exception ex)
        {
            return new GitCommitOutcome(CommitOutcomeKind.Error, null, "异常: " + ex.Message);
        }
        finally
        {
            TryDelete(tempIndex);
            if (tempPathspec != null) TryDelete(tempPathspec);
        }
    }

    private async Task<(string Name, string Email)> ResolveIdentityAsync(CancellationToken ct)
    {
        if (_identity != null) return (_identity.Name, _identity.Email);
        var n = await Git(new[] { "config", "--get", "user.name" }, ct: ct);
        var e = await Git(new[] { "config", "--get", "user.email" }, ct: ct);
        string name = n.Success && n.StdOut.Trim().Length > 0 ? n.StdOut.Trim() : FallbackIdentity.Name;
        string email = e.Success && e.StdOut.Trim().Length > 0 ? e.StdOut.Trim() : FallbackIdentity.Email;
        return (name, email);
    }

    // ---------- porcelain -z 解析 ----------

    private static GitStatus ParseStatus(string raw)
    {
        var entries = new List<GitStatusEntry>();
        string? branch = null;
        if (string.IsNullOrEmpty(raw))
            return new GitStatus { Branch = branch, Entries = entries };

        var tokens = raw.Split('\0');
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (tok.Length == 0) continue;

            if (tok.StartsWith("## ", StringComparison.Ordinal))
            {
                // "## main" 或 "## main...origin/main [ahead 1]"
                var head = tok.Substring(3);
                int dd = head.IndexOf("...", StringComparison.Ordinal);
                branch = (dd >= 0 ? head[..dd] : head).Trim();
                if (branch.Length == 0) branch = null;
                continue;
            }
            if (tok.StartsWith('#')) continue; // 其他头部行（如 "# branch.X"）

            if (tok.Length < 4 || tok[2] != ' ') continue; // 非条目记录
            char x = tok[0], y = tok[1];
            string path = tok.Substring(3);
            string? orig = null;
            if (x == 'R' || x == 'C' || y == 'R' || y == 'C')
            {
                // 重命名/复制：下一个 NUL 字段为原路径
                if (i + 1 < tokens.Length && tokens[i + 1].Length > 0)
                {
                    orig = tokens[i + 1];
                    i++;
                }
            }
            entries.Add(new GitStatusEntry(x, y, path, orig));
        }
        return new GitStatus { Branch = branch, Entries = entries };
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

using System.Diagnostics;
using System.IO;
using System.Text;

namespace GasM.Core.Git;

/// <summary>
/// git.exe 进程执行器：捕获 stdout/stderr（UTF-8）、超时终止进程树、注入环境变量，任何失败都以 GitResult 返回而不抛异常。
/// 防破坏性命令白名单由 GitRepo 的公共 API 面保证（本类只提供受控的通用执行）。
/// 始终注入 GIT_TERMINAL_PROMPT=0，防止 git 在无人值守时阻塞在交互式凭据提示。
/// </summary>
public sealed class GitCli
{
    public const int DefaultTimeoutMs = 30_000;
    public const int NetworkTimeoutMs = 120_000;

    private readonly string _executable;

    /// <param name="executablePath">显式 git 路径；null 时依次尝试 PATH 中的 git 与常见安装位置。</param>
    public GitCli(string? executablePath = null)
    {
        _executable = ResolveExecutable(executablePath);
    }

    public string ExecutablePath => _executable;

    private static string ResolveExecutable(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        string[] candidates =
        {
            @"C:\Program Files\Git\cmd\git.exe",
            @"C:\Program Files (x86)\Git\cmd\git.exe",
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Programs\Git\cmd\git.exe"),
        };
        foreach (var c in candidates)
            if (File.Exists(c))
                return c;

        return "git"; // 交由 PATH 解析；找不到时 RunAsync 返回失败结果
    }

    public async Task<GitResult> RunAsync(
        string workingDir,
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null,
        int timeoutMs = DefaultTimeoutMs,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _executable,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
        if (env != null)
            foreach (var kv in env)
                psi.EnvironmentVariables[kv.Key] = kv.Value;

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new GitResult(-1, "", $"启动 git 进程失败: {ex.Message}", false);
        }

        // git 输出按 UTF-8 解码（porcelain 路径与错误信息均为 UTF-8/ASCII）
        var outTask = new StreamReader(proc.StandardOutput.BaseStream, Encoding.UTF8, false)
            .ReadToEndAsync(ct);
        var errTask = new StreamReader(proc.StandardError.BaseStream, Encoding.UTF8, false)
            .ReadToEndAsync(ct);

        using var timeoutCts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        timeoutCts.CancelAfter(timeoutMs);

        bool exited = true;
        try
        {
            await proc.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            exited = false;
        }

        if (!exited)
        {
            // 超时或外部取消：终止整个进程树（git 可能派生子进程），再收取已产生的输出
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            return new GitResult(-1, SafeGet(outTask), SafeGet(errTask), true);
        }

        return new GitResult(proc.ExitCode, await outTask, await errTask, false);
    }

    private static string SafeGet(Task<string> t)
    {
        try { return t.Result; } catch { return ""; }
    }
}

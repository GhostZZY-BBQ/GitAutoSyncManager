namespace GasM.Core.Git;

/// <summary>一次 git 命令执行的结果。任何启动/超时失败都以结果形式返回，不抛异常。</summary>
public sealed record GitResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;

    /// <summary>stdout + stderr 合并文本（用于日志与分类）。</summary>
    public string Output =>
        string.IsNullOrEmpty(StdErr) ? StdOut
        : string.IsNullOrEmpty(StdOut) ? StdErr
        : StdOut + Environment.NewLine + StdErr;
}
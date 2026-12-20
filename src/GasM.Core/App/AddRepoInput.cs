using GasM.Core.Models;

namespace GasM.Core.App;

/// <summary>添加仓库对话框输入预处理结果。</summary>
public enum AddRepoInputStatus
{
    Valid,
    PathRequired,
    PathNotExist,
}

/// <summary>预处理后的仓库或可直接展示给用户的失败信息。</summary>
public sealed record AddRepoInputResult(AddRepoInputStatus Status, string DisplayPath, RepoInfo? Repo);

/// <summary>
/// 添加仓库表单的纯输入预处理：去空白/外层引号、检查空路径与目录存在性、生成默认名称。
/// Git 有效性、重复路径与引擎启动仍由 <see cref="EngineHost.AddRepoAsync"/> 统一校验。
/// </summary>
public static class AddRepoInput
{
    public static AddRepoInputResult Resolve(string? rawPath, string? rawName)
    {
        string path = (rawPath ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
            return new AddRepoInputResult(AddRepoInputStatus.PathRequired, "", null);
        if (!Directory.Exists(path))
            return new AddRepoInputResult(AddRepoInputStatus.PathNotExist, path, null);

        string name = string.IsNullOrWhiteSpace(rawName)
            ? new DirectoryInfo(path).Name
            : rawName.Trim();
        string fullPath = Path.GetFullPath(path);
        var repo = new RepoInfo
        {
            Name = name,
            Path = fullPath,
            Enabled = true,
        };
        return new AddRepoInputResult(AddRepoInputStatus.Valid, fullPath, repo);
    }
}

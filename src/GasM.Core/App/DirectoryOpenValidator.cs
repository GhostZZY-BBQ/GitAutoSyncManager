namespace GasM.Core.App;

/// <summary>打开目录前的路径校验结果。</summary>
public enum DirectoryOpenStatus
{
    Valid,
    PathRequired,
    InvalidPath,
    NotFoundOrUnavailable,
    AccessDenied,
}

/// <summary>目录校验结果：有效时为规范化完整路径；失败时为具体错误详情。</summary>
public sealed record DirectoryOpenValidation(DirectoryOpenStatus Status, string FullPath, string ErrorDetail);

/// <summary>
/// 打开目录按钮的统一前置校验：空路径、非法路径、目录不存在/不可用、目录访问被拒绝。
/// 不启动进程，仅读取文件系统；实际由 Windows 资源管理器打开。
/// </summary>
public static class DirectoryOpenValidator
{
    public static DirectoryOpenValidation Validate(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new DirectoryOpenValidation(DirectoryOpenStatus.PathRequired, "", "");

        string input = rawPath.Trim();
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(input);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException or System.Security.SecurityException)
        {
            return new DirectoryOpenValidation(DirectoryOpenStatus.InvalidPath, input, ex.Message);
        }

        if (!Directory.Exists(fullPath))
            return new DirectoryOpenValidation(DirectoryOpenStatus.NotFoundOrUnavailable, fullPath, "");

        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(fullPath).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new DirectoryOpenValidation(DirectoryOpenStatus.AccessDenied, fullPath, ex.Message);
        }
        catch (IOException ex)
        {
            return new DirectoryOpenValidation(DirectoryOpenStatus.NotFoundOrUnavailable, fullPath, ex.Message);
        }

        return new DirectoryOpenValidation(DirectoryOpenStatus.Valid, fullPath, "");
    }
}

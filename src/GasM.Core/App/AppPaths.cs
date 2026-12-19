namespace GasM.Core.App;

/// <summary>
/// 应用落盘路径约定：%LOCALAPPDATA%\GasM\（gasM.db + logs\）。
/// rootOverride 仅用于测试与便携模式。
/// </summary>
public static class AppPaths
{
    public const string AppFolderName = "GasM";
    public const string DatabaseFileName = "gasM.db";
    public const string UpdateFolderName = "updates";

    public static string GetBaseDirectory(string? rootOverride = null) =>
        rootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);

    public static string GetDatabasePath(string? rootOverride = null) =>
        Path.Combine(GetBaseDirectory(rootOverride), DatabaseFileName);

    public static string GetLogDirectory(string? rootOverride = null) =>
        Path.Combine(GetBaseDirectory(rootOverride), "logs");

    /// <summary>更新工作目录（staging/downloads/backup/install.log 均在其下，绝不写入应用目录）。</summary>
    public static string GetUpdateDirectory(string? rootOverride = null) =>
        Path.Combine(GetBaseDirectory(rootOverride), UpdateFolderName);
}

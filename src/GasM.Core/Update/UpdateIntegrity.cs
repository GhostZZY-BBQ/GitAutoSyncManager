using System.IO.Compression;
using System.Security.Cryptography;
using GasM.Core.Localization;

namespace GasM.Core.Update;

/// <summary>
/// 更新包完整性校验：SHA256 摘要（发布说明按约定声明时）与 ZIP 结构可读性。
/// <para>
/// 设计原则：下载成功 ≠ 文件完整。安装前必须通过本类校验；
/// 校验绝不允许基于"HTTP 200"就放行。任何失败返回 false 与原因，不抛异常（除调用方取消）。
/// </para>
/// </summary>
public static class UpdateIntegrity
{
    /// <summary>
    /// 从发布说明（Release Body）中提取 SHA256 声明。
    /// 约定（大小写不敏感）：在含 "sha256" / "sha-256" 关键字的行中，取第一个恰好 64 位的十六进制串；
    /// 分隔符任意（"SHA256: x"、"sha-256 = x"、"checksum sha256(app.zip) x" 等写法均可识别）：
    /// <code>SHA256: e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855</code>
    /// 未声明时返回 false（校验跳过该项，但仍会做 ZIP 结构校验）。
    /// </summary>
    public static bool TryGetDeclaredSha256(string? releaseBody, out string sha256Hex)
    {
        sha256Hex = "";
        if (string.IsNullOrWhiteSpace(releaseBody)) return false;

        foreach (string rawLine in releaseBody.Split('\n'))
        {
            // 行内必须出现 sha256 / sha-256 关键字，避免误抓无关的 64 位十六进制
            if (!rawLine.Contains("sha256", StringComparison.OrdinalIgnoreCase) &&
                !rawLine.Contains("sha-256", StringComparison.OrdinalIgnoreCase))
                continue;

            // 扫描整行第一个恰好 64 位的十六进制串（小写返回）；分隔符任意
            string? token = FirstSha256HexRun(rawLine);
            if (token is not null)
            {
                sha256Hex = token;
                return true;
            }
        }
        return false;
    }

    /// <summary>计算文件 SHA256（小写十六进制）。文件不存在/读取失败返回 null。</summary>
    public static string? ComputeSha256(string filePath)
    {
        try
        {
            using FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch
        {
            // 读取失败按"无法校验"处理：调用方应视为校验不通过（fail-closed）
            return null;
        }
    }

    /// <summary>
    /// 完整校验流程：
    /// 1) 文件存在且非空；2) 与声明大小一致（若提供）；3) SHA256 与声明一致（若发布说明声明了）；
    /// 4) ZIP 包必须能被完整打开并遍历全部条目（结构损坏/截断即失败）。
    /// 任何一步失败都返回 false 与具体原因——绝不因"下载成功"而放行。
    /// </summary>
    public static UpdateVerificationResult Verify(
        string filePath,
        long? expectedSizeBytes,
        string? declaredSha256,
        bool isZip)
    {
        try
        {
            if (!File.Exists(filePath))
                return UpdateVerificationResult.Fail(L10n.T("Msg_Update_PackageMissing"));

            FileInfo info = new FileInfo(filePath);
            if (info.Length == 0)
                return UpdateVerificationResult.Fail(L10n.T("Msg_Update_PackageEmpty"));

            if (expectedSizeBytes is > 0 && info.Length != expectedSizeBytes.Value)
                return UpdateVerificationResult.Fail(
                    L10n.F("Msg_Update_PackageSizeMismatch", expectedSizeBytes.Value, info.Length));

            if (!string.IsNullOrWhiteSpace(declaredSha256))
            {
                string? actual = ComputeSha256(filePath);
                if (actual is null)
                    return UpdateVerificationResult.Fail(L10n.T("Msg_Update_CannotReadForSha"));
                if (!string.Equals(actual, declaredSha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                    return UpdateVerificationResult.Fail(
                        L10n.F("Msg_Update_ShaMismatch", declaredSha256.Trim().ToLowerInvariant(), actual));
            }

            if (isZip && !ValidateZipStructure(filePath, out string zipError))
                return UpdateVerificationResult.Fail(L10n.F("Msg_Update_ZipStructureFailed", zipError));

            return UpdateVerificationResult.Ok(info.Length);
        }
        catch (Exception ex)
        {
            return UpdateVerificationResult.Fail(L10n.F("Msg_Update_VerifyException", ex.Message));
        }
    }

    /// <summary>
    /// 校验 ZIP 完整性：必须能打开、条目数 &gt; 0、且每个条目可完整读取到流末尾
    /// （读取会触发 CRC 校验，截断或损坏的包在此失败）。
    /// </summary>
    internal static bool ValidateZipStructure(string zipPath, out string error)
    {
        error = "";
        try
        {
            using ZipArchive archive = new ZipArchive(
                new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read),
                ZipArchiveMode.Read);

            int entries = 0;
            byte[] buffer = new byte[8192];
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                entries++;
                using Stream s = entry.Open();
                // 完整读到流末尾：触发逐条目 CRC 校验；损坏/截断会在此抛异常
                while (s.Read(buffer, 0, buffer.Length) > 0) { }
            }
            if (entries == 0)
            {
                error = L10n.T("Msg_Update_ZipEmpty");
                return false;
            }
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = L10n.F("Msg_Update_ZipCorrupt", ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>扫描行内第一个恰好 64 位的十六进制串（小写返回）；无则 null。分隔符任意。</summary>
    private static string? FirstSha256HexRun(string line)
    {
        int i = 0;
        while (i < line.Length)
        {
            if (IsHexDigit(line[i]))
            {
                int start = i;
                while (i < line.Length && IsHexDigit(line[i])) i++;
                if (i - start == 64) return line.Substring(start, 64).ToLowerInvariant();
            }
            else i++;
        }
        return null;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}

/// <summary>完整性校验结果。</summary>
public sealed record UpdateVerificationResult(bool Passed, string? Error, long VerifiedBytes)
{
    public static UpdateVerificationResult Ok(long bytes) => new(true, null, bytes);
    public static UpdateVerificationResult Fail(string error) => new(false, error, 0);
}

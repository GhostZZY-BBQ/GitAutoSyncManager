using System.Text.RegularExpressions;

namespace GasM.Core.Security;

/// <summary>密钥类型分类。</summary>
public enum SecretKind
{
    GitHubToken,
    AwsAccessKey,
    PrivateKey,
    SlackToken,
    GoogleApiKey,
    StripeSecretKey,
    GenericCredential,
}

/// <summary>一条密钥发现记录。MaskedValue 绝不包含原始密钥主体。</summary>
public sealed record SecretFinding(SecretKind Kind, string MaskedValue, int LineNumber);

/// <summary>扫描结果。</summary>
public sealed record SecretScanResult(bool HasSecret, IReadOnlyList<SecretFinding> Findings);

/// <summary>
/// 提交前密钥扫描器：逐行匹配常见密钥模式。
/// 具体模式（GitHub/AWS/私钥等）优先；通用赋值模式（password=... 等）
/// 与具体发现重叠时去重，只保留更具体的类型。
/// </summary>
public sealed class SecretScanner
{
    private static readonly (Regex Regex, SecretKind Kind)[] SpecificPatterns =
    {
        // GitHub classic / OAuth / installation / server-to-server / refresh tokens
        (new Regex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36}\b", RegexOptions.Compiled), SecretKind.GitHubToken),
        // GitHub fine-grained PAT
        (new Regex(@"\bgithub_pat_[A-Za-z0-9_]{22,}\b", RegexOptions.Compiled), SecretKind.GitHubToken),
        // AWS access key IDs（长期 AKIA / 临时 ASIA）
        (new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.Compiled), SecretKind.AwsAccessKey),
        // PEM 私钥块
        (new Regex(@"-----BEGIN[A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled), SecretKind.PrivateKey),
        // Slack token
        (new Regex(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", RegexOptions.Compiled), SecretKind.SlackToken),
        // Google API key
        (new Regex(@"\bAIza[0-9A-Za-z\-_]{35}\b", RegexOptions.Compiled), SecretKind.GoogleApiKey),
        // Stripe secret/publishable key
        (new Regex(@"\b[rs]k_(?:live|test)_[A-Za-z0-9]{16,}\b", RegexOptions.Compiled), SecretKind.StripeSecretKey),
    };

    // 通用凭据赋值：可选前缀（db_ / MY_ 等）+ 关键字 + [:=] + 值（≥6 字符）。
    // 值中排除空白、引号、逗号、分号，避免吞掉整行。
    private static readonly Regex GenericCredentialRegex = new(
        @"(?:[A-Za-z0-9_.\-]*[._\-])?(?:password|passwd|pwd|secret|api[_-]?key|apikey|access[_-]?token|auth[_-]?token)\s*[:=]\s*[""']?(?<value>[^\s""',;]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>扫描内存文本，返回带行号的发现列表。</summary>
    public SecretScanResult Scan(string text)
    {
        var findings = new List<SecretFinding>();
        int lineNo = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNo++;
            findings.AddRange(ScanLine(rawLine.TrimEnd('\r'), lineNo));
        }
        return new SecretScanResult(findings.Count > 0, findings);
    }

    /// <summary>逐行流式扫描文件。文件不存在时返回空结果（不抛异常）。</summary>
    public SecretScanResult ScanFile(string path)
    {
        if (!File.Exists(path))
            return new SecretScanResult(false, Array.Empty<SecretFinding>());

        var findings = new List<SecretFinding>();
        using var reader = new StreamReader(path); // UTF-8（带 BOM 检测），非法字节替换而非抛出
        int lineNo = 0;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            lineNo++;
            findings.AddRange(ScanLine(line, lineNo));
        }
        return new SecretScanResult(findings.Count > 0, findings);
    }

    private static IEnumerable<SecretFinding> ScanLine(string line, int lineNo)
    {
        if (line.Length == 0)
            yield break;

        var rawSecrets = new List<string>();
        foreach (var (regex, kind) in SpecificPatterns)
        {
            foreach (Match m in regex.Matches(line))
            {
                rawSecrets.Add(m.Value);
                yield return new SecretFinding(kind, Mask(m.Value), lineNo);
            }
        }

        foreach (Match m in GenericCredentialRegex.Matches(line))
        {
            string value = m.Groups["value"].Value;
            // 与已发现的具体密钥重叠（如 password=ghp_xxx）→ 只保留具体类型
            if (rawSecrets.Any(s => value.Contains(s, StringComparison.Ordinal)))
                continue;
            yield return new SecretFinding(SecretKind.GenericCredential, Mask(value), lineNo);
        }
    }

    /// <summary>掩码：前 4 字符 + **** + 末 2 字符；过短则全掩码。</summary>
    private static string Mask(string value)
    {
        if (value.Length <= 8)
            return "****";
        return string.Concat(value.AsSpan(0, 4), "****", value.AsSpan(value.Length - 2));
    }
}
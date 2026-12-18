using GasM.Core.Security;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// SecretScanner 测试：真实文本与真实临时文件，无 Mock。
/// 覆盖各类密钥模式检测、掩码安全性、行号、去重、干净代码无误报。
/// </summary>
public sealed class SecretScannerTests : IDisposable
{
    private readonly string _root;
    private readonly SecretScanner _scanner = new();

    public SecretScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GasM.SecretTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Test]
    public void Scan_DetectsGithubPat()
    {
        string secret = "ghp_" + new string('a', 36);
        var r = _scanner.Scan("// config\napi = \"" + secret + "\"\n");
        Assert.True(r.HasSecret);
        Assert.Equal(1, r.Findings.Count);
        Assert.Equal(SecretKind.GitHubToken, r.Findings[0].Kind);
        Assert.Equal(2, r.Findings[0].LineNumber);
        Assert.False(r.Findings[0].MaskedValue.Contains(secret), "掩码值不得包含原始密钥");
        Assert.Contains("****", r.Findings[0].MaskedValue);
    }

    [Test]
    public void Scan_DetectsGithubFineGrainedPat()
    {
        string secret = "github_pat_" + new string('b', 40);
        var r = _scanner.Scan("token=" + secret);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.GitHubToken));
        Assert.Equal(1, r.Findings.Count); // 与 generic 重叠时只保留一条
    }

    [Test]
    public void Scan_DetectsAwsAccessKey()
    {
        string secret = "AKIA" + new string('C', 16);
        var r = _scanner.Scan("aws_access_key_id=" + secret);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.AwsAccessKey));
    }

    [Test]
    public void Scan_DetectsPrivateKeyBlock()
    {
        // 测试用模拟 PEM：特征串运行时拼接，源码不保留完整私钥字面量（检测覆盖不变）
        string pem = "-----" + "BEGIN " + "RSA " + "PRIVATE " + "KEY" + "-----"
            + "\n" + "MIIB...base64..." + "\n"
            + "-----" + "END " + "RSA " + "PRIVATE " + "KEY" + "-----";
        var r = _scanner.Scan(pem);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.PrivateKey));
    }

    [Test]
    public void Scan_DetectsSlackToken()
    {
        // 测试用模拟 Slack Token：运行时拼接，源码不保留完整 Token 字面量（检测覆盖不变）
        string slackToken = "xox" + "b-" + "123456789012" + "-" + "123456789012" + "-" + "AbCdEfGhIjKlMnOp";
        var r = _scanner.Scan("SLACK=" + slackToken);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.SlackToken));
    }

    [Test]
    public void Scan_DetectsGoogleApiKey()
    {
        string secret = "AIza" + new string('d', 35);
        var r = _scanner.Scan("key: " + secret);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.GoogleApiKey));
    }

    [Test]
    public void Scan_DetectsStripeSecretKey()
    {
        // 测试用模拟 Stripe Key：运行时拼接，源码不保留完整 Key 字面量（检测覆盖不变）
        string stripeKey = "sk" + "_" + "live" + "_" + "4eC39Hq" + "LyjWDarjtT1zdp7dc";
        var r = _scanner.Scan(stripeKey);
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.StripeSecretKey));
    }

    [Test]
    public void Scan_DetectsGenericPasswordAssignment()
    {
        var r = _scanner.Scan("db_password = SuperSecret123\n");
        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.GenericCredential));
    }

    [Test]
    public void Scan_NoFalsePositiveOnCleanCode()
    {
        string clean = string.Join("\n", new[]
        {
            "int x = 1;",
            "// password rotation planned for next quarter",
            "password = short",        // 值长度 < 6，不视为密钥
            "var value = 42;",
            "string s = \"password\";", // 关键字后无赋值符
        });
        var r = _scanner.Scan(clean);
        Assert.False(r.HasSecret, "干净代码不应报出密钥: " +
            string.Join("; ", r.Findings.Select(f => f.Kind + "@" + f.LineNumber)));
    }

    [Test]
    public void Scan_MasksSecretValue()
    {
        string secret = "ghp_" + new string('e', 36);
        var r = _scanner.Scan(secret);
        var masked = r.Findings[0].MaskedValue;
        Assert.False(masked.Contains(secret));
        Assert.False(masked.Contains(new string('e', 20)), "掩码不得暴露密钥主体");
    }

    [Test]
    public void ScanFile_ReportsLineNumber()
    {
        string path = Path.Combine(_root, "config.json");
        File.WriteAllLines(path, new[]
        {
            "{",
            "  \"host\": \"localhost\",",
            "  \"token\": \"ghp_" + new string('c', 36) + "\"",
            "}",
        });
        var r = _scanner.ScanFile(path);
        Assert.True(r.HasSecret);
        Assert.Equal(3, r.Findings[0].LineNumber);
    }

    [Test]
    public void ScanFile_MissingFile_ReturnsEmpty()
    {
        var r = _scanner.ScanFile(Path.Combine(_root, "nope.json"));
        Assert.False(r.HasSecret);
        Assert.Empty(r.Findings);
    }

    [Test]
    public void Scan_DeduplicatesOverlappingFindings()
    {
        // password = <github pat>：generic 与 GitHubToken 重叠 → 只保留更具体的 GitHubToken
        string secret = "ghp_" + new string('f', 36);
        var r = _scanner.Scan("password = " + secret);
        Assert.Equal(1, r.Findings.Count);
        Assert.Equal(SecretKind.GitHubToken, r.Findings[0].Kind);
    }
}
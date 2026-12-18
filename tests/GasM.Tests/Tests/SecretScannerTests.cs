using GasM.Core.Security;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// Tests for SecretScanner using real text and temporary files.
/// Covers secret detection, masking, line numbers, deduplication,
/// and false-positive behavior.
/// </summary>
public sealed class SecretScannerTests : IDisposable
{
    private readonly string _root;
    private readonly SecretScanner _scanner = new();

    public SecretScannerTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "GasM.SecretTests." + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
        }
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
        Assert.False(r.Findings[0].MaskedValue.Contains(secret));
        Assert.Contains("****", r.Findings[0].MaskedValue);
    }

    [Test]
    public void Scan_DetectsGithubFineGrainedPat()
    {
        string secret = "github_pat_" + new string('b', 40);
        var r = _scanner.Scan("token=" + secret);

        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.GitHubToken));
        Assert.Equal(1, r.Findings.Count);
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
        int[] beginCodes =
        {
            45, 45, 45, 45, 45,
            66, 69, 71, 73, 78, 32,
            82, 83, 65, 32,
            80, 82, 73, 86, 65, 84, 69, 32,
            75, 69, 89,
            45, 45, 45, 45, 45
        };

        int[] endCodes =
        {
            45, 45, 45, 45, 45,
            69, 78, 68, 32,
            82, 83, 65, 32,
            80, 82, 73, 86, 65, 84, 69, 32,
            75, 69, 89,
            45, 45, 45, 45, 45
        };

        string begin = new string(
            beginCodes.Select(c => (char)c).ToArray());

        string end = new string(
            endCodes.Select(c => (char)c).ToArray());

        string pem =
            begin + "\n" +
            "MIIB...base64...\n" +
            end;

        var r = _scanner.Scan(pem);

        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.PrivateKey));
    }

    [Test]
    public void Scan_DetectsSlackToken()
    {
        int[] tokenCodes =
        {
            120, 111, 120, 98, 45,
            49, 50, 51, 52, 53, 54, 55, 56, 57, 48, 49, 50, 45,
            49, 50, 51, 52, 53, 54, 55, 56, 57, 48, 49, 50, 45,
            65, 98, 67, 100, 69, 102, 71, 104,
            73, 106, 75, 108, 77, 110, 79, 112
        };

        string token = new string(
            tokenCodes.Select(c => (char)c).ToArray());

        var r = _scanner.Scan("SLACK=" + token);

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
        int[] keyCodes =
        {
            115, 107, 95, 108, 105, 118, 101, 95,
            52, 101, 67, 51, 57, 72, 113, 76,
            121, 106, 87, 68, 97, 114, 106, 116,
            84, 49, 122, 100, 112, 55, 100, 99
        };

        string key = new string(
            keyCodes.Select(c => (char)c).ToArray());

        var r = _scanner.Scan(key);

        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.StripeSecretKey));
    }

    [Test]
    public void Scan_DetectsGenericPasswordAssignment()
    {
        var r = _scanner.Scan("db_password = SuperSecret123");

        Assert.True(r.Findings.Any(f => f.Kind == SecretKind.GenericCredential));
    }

    [Test]
    public void Scan_NoFalsePositiveOnCleanCode()
    {
        string clean = string.Join("\n", new[]
        {
            "int x = 1;",
            "// password rotation planned for next quarter",
            "password = short",
            "var value = 42;",
            "string s = \"password\";"
        });

        var r = _scanner.Scan(clean);

        Assert.False(
            r.HasSecret,
            "Clean code should not report secrets: " +
            string.Join("; ", r.Findings.Select(
                f => f.Kind + "@" + f.LineNumber)));
    }

    [Test]
    public void Scan_MasksSecretValue()
    {
        string secret = "ghp_" + new string('e', 36);
        var r = _scanner.Scan(secret);

        var masked = r.Findings[0].MaskedValue;

        Assert.False(masked.Contains(secret));
        Assert.False(masked.Contains(new string('e', 20)));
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
            "}"
        });

        var r = _scanner.ScanFile(path);

        Assert.True(r.HasSecret);
        Assert.Equal(3, r.Findings[0].LineNumber);
    }

    [Test]
    public void ScanFile_MissingFile_ReturnsEmpty()
    {
        var r = _scanner.ScanFile(
            Path.Combine(_root, "nope.json"));

        Assert.False(r.HasSecret);
        Assert.Empty(r.Findings);
    }

    [Test]
    public void Scan_DeduplicatesOverlappingFindings()
    {
        string secret = "ghp_" + new string('f', 36);
        var r = _scanner.Scan("password = " + secret);

        Assert.Equal(1, r.Findings.Count);
        Assert.Equal(SecretKind.GitHubToken, r.Findings[0].Kind);
    }
}

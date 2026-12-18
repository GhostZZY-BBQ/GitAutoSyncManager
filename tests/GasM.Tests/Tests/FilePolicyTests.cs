using GasM.Core.Security;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// FilePolicy 测试：大小上限、二进制扩展名拒绝、排除规则优先级。
/// </summary>
public sealed class FilePolicyTests
{
    [Test]
    public void TooLarge_Denied()
    {
        var policy = new FilePolicy { MaxFileBytes = 100 };
        var d = policy.Evaluate("data/big.dat", 101);
        Assert.Equal(FilePolicyReason.TooLarge, d.Reason);
    }

    [Test]
    public void DeniedExtension_BinaryTypes_CaseInsensitive()
    {
        var policy = new FilePolicy(); // 默认 50MB
        Assert.Equal(FilePolicyReason.DeniedExtension, policy.Evaluate("tool/tool.exe", 10).Reason);
        Assert.Equal(FilePolicyReason.DeniedExtension, policy.Evaluate("TOOL.EXE", 10).Reason);
        Assert.Equal(FilePolicyReason.DeniedExtension, policy.Evaluate("lib/native.dll", 10).Reason);
        Assert.Equal(FilePolicyReason.Ok, policy.Evaluate("src/main.cs", 10).Reason);
    }

    [Test]
    public void ExclusionRules_EvaluatedFirst()
    {
        var rules = new ExclusionRules();
        rules.AddPattern("gen/**");
        var policy = new FilePolicy();
        var d = policy.Evaluate("gen/output.dll", 10, rules);
        Assert.Equal(FilePolicyReason.ExcludedByRules, d.Reason);
    }

    [Test]
    public void SmallAllowedFile_Ok()
    {
        var policy = new FilePolicy();
        Assert.Equal(FilePolicyReason.Ok, policy.Evaluate("docs/readme.md", 1024).Reason);
    }
}
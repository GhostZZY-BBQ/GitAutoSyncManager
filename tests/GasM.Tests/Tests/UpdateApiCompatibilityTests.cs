using System.Reflection;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 审查项 P2.8：公开 API 兼容性守护测试。
/// 背景：rev.5 为 <see cref="UpdateCheckResult"/> 增加可选 Diagnostics 参数（位置元数 4→5），
/// 为 <see cref="UpdateSettings"/> 增加 BackoffUntilUtc/LastFailureUtc/ConsecutiveFailures
/// 三个可选参数（位置元数 3→6）。
/// 结论（rev.6.1 修正——取代 rev6 材料 05_P2.8兼容性分析中的二进制兼容结论；
/// 详见 rev6.1 材料 04_P2.8兼容性分析_修正版）：GasM.Core 是内部应用类库
/// （全仓库无 NuGet 打包配置、无已知外部二进制消费者）。
/// 源码兼容性保留——旧位置参数调用点因新参数默认值仍可编译；
/// 二进制兼容性不保留——UpdateCheckResult 原四参构造与四参 Deconstruct、
/// UpdateSettings 原三参构造与三参 Deconstruct 均不再存在于新程序集；
/// 预编译旧二进制绑定这些原签名时将在运行时得到 MissingMethodException。
/// 可选参数仅是源码层机制（编译器在编译期把默认值固化进调用方 IL），不会自动保留旧二进制签名。
/// 当前选择：保留源码兼容、不承诺旧二进制兼容、不为假设消费者添加兼容重载。
/// 本测试锁定：旧元数构造仍可用且默认值正确、新参数为可选（HasDefaultValue）、
/// Deconstruct 元数与当前声明一致、两类型保持 public sealed record。
/// 若未来破坏其中任何一项（可选参数被改为必填、Deconstruct 元数变化、可见性降级），本测试会告警。
/// </summary>
public sealed class UpdateApiCompatibilityTests
{
    [Test]
    public void UpdateCheckResult_OldFourArgConstructor_StillWorks_AndDiagnosticsDefaultsNull()
    {
        // 源码兼容：rev.4 及更早的调用点只传 4 个位置参数；rev.5 新参数有默认值，旧调用点仍可编译且行为与 rev.4 一致。
        // 注意：仅保留源码兼容；旧四参构造签名已不在程序集中（二进制兼容不保留，见类注释）。
        DateTimeOffset when = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        UpdateCheckResult result = new(UpdateCheckOutcome.Success, null, null, when);
        Assert.Equal(UpdateCheckOutcome.Success, result.Outcome);
        Assert.Null(result.Release);
        Assert.Null(result.ErrorDetail);
        Assert.Equal(when, result.CheckedAtUtc);
        Assert.Null(result.Diagnostics, "rev.5 新增参数 Diagnostics 的默认值应为 null（旧调用点得到 rev.4 形态）");
        Assert.True(result.IsSuccess);
    }

    [Test]
    public void UpdateCheckResult_FiveArgConstructor_CarriesDiagnostics()
    {
        // rev.5 新增形态：显式传入 Diagnostics（失败路径携带诊断）。
        var diagnostics = new UpdateCheckDiagnostics { HttpStatusCode = 403, FailureKind = UpdateFailureKind.HttpOther };
        UpdateCheckResult result = new(UpdateCheckOutcome.HttpError, null, "denied", DateTimeOffset.UtcNow, diagnostics);
        Assert.Equal(UpdateCheckOutcome.HttpError, result.Outcome);
        Assert.NotNull(result.Diagnostics);
        Assert.Equal<int?>(403, result.Diagnostics!.HttpStatusCode);
        Assert.Equal(UpdateFailureKind.HttpOther, result.Diagnostics.FailureKind);
        Assert.False(result.IsSuccess);
    }

    [Test]
    public void UpdateCheckResult_Deconstruct_HasFiveComponents()
    {
        // record 特性生成 Deconstruct：位置元数 4→5（rev.5）。二进制不兼容变化：旧四参 Deconstruct 已不在程序集中，
        // 预编译引用它的调用方将得到 MissingMethodException（构造函数签名变化同理；见类注释与 rev6.1 材料 04 修正）。
        // 因无已知外部二进制消费者，当前选择保留源码兼容、不承诺二进制兼容。本测试锁定当前元数，防止无意的进一步变动。
        MethodInfo? deconstruct = typeof(UpdateCheckResult).GetMethod("Deconstruct");
        Assert.NotNull(deconstruct, "record 应生成 Deconstruct 方法");
        Assert.Equal(5, deconstruct!.GetParameters().Length, "UpdateCheckResult 的 Deconstruct 元数应为 5（当前声明）");
    }

    [Test]
    public void UpdateSettings_OldThreeArgConstructor_StillWorks_AndNewParamsDefault()
    {
        // 源码兼容：旧调用点只传 3 个位置参数；rev.5 三个新参数均有默认值。
        // 注意：仅保留源码兼容；旧三参构造签名已不在程序集中（二进制兼容不保留，见类注释）。
        UpdateSettings settings = new(true, 24, null);
        Assert.True(settings.AutoCheckEnabled);
        Assert.Equal(24, settings.IntervalHours);
        Assert.Null(settings.LastCheckUtc);
        Assert.Null(settings.BackoffUntilUtc, "rev.5 新增参数 BackoffUntilUtc 默认值应为 null");
        Assert.Null(settings.LastFailureUtc, "rev.5 新增参数 LastFailureUtc 默认值应为 null");
        Assert.Equal(0, settings.ConsecutiveFailures, "rev.5 新增参数 ConsecutiveFailures 默认值应为 0");
    }

    [Test]
    public void UpdateSettings_Deconstruct_HasSixComponents()
    {
        MethodInfo? deconstruct = typeof(UpdateSettings).GetMethod("Deconstruct");
        Assert.NotNull(deconstruct);
        Assert.Equal(6, deconstruct!.GetParameters().Length, "UpdateSettings 的 Deconstruct 元数应为 6（当前声明）");
    }

    [Test]
    public void BothTypes_RemainPublicSealedRecords()
    {
        // P2.8 结论依赖这两个类型的形态不变：public sealed record（内部应用类库；当前选择保留源码兼容、不承诺旧二进制兼容）。
        foreach (Type t in new[] { typeof(UpdateCheckResult), typeof(UpdateSettings) })
        {
            Assert.True(t.IsPublic, t.Name + " 应保持 public");
            Assert.True(t.IsSealed, t.Name + " 应保持 sealed");
        }
    }

    [Test]
    public void OptionalParameters_HaveDefaultValues()
    {
        // 可选参数的默认值是"源码兼容"的根基：用反射验证新增参数确为可选（HasDefaultValue）且默认值正确。
        // 另：恰存在一个构造函数（五参）⇒ 旧四参签名已从程序集移除 ⇒ 旧二进制无法绑定（二进制兼容不保留，系明确选择）。
        ConstructorInfo[] ctors = typeof(UpdateCheckResult).GetConstructors();
        Assert.Equal(1, ctors.Length, "UpdateCheckResult 应只有一个位置参数构造函数（旧四参签名已移除——二进制兼容不保留）");
        ParameterInfo[] ps = ctors[0].GetParameters();
        Assert.Equal(5, ps.Length);
        Assert.True(ps[4].HasDefaultValue, "Diagnostics 应为可选参数（HasDefaultValue）");
        Assert.Null(ps[4].DefaultValue, "Diagnostics 默认值应为 null");

        ConstructorInfo[] sCtors = typeof(UpdateSettings).GetConstructors();
        Assert.Equal(1, sCtors.Length, "UpdateSettings 应只有一个位置参数构造函数（旧三参签名已移除——二进制兼容不保留）");
        ParameterInfo[] sPs = sCtors[0].GetParameters();
        Assert.Equal(6, sPs.Length);
        Assert.True(sPs[3].HasDefaultValue, "BackoffUntilUtc 应为可选参数");
        Assert.True(sPs[4].HasDefaultValue, "LastFailureUtc 应为可选参数");
        Assert.True(sPs[5].HasDefaultValue, "ConsecutiveFailures 应为可选参数");
        Assert.Equal<object?>(0, sPs[5].DefaultValue);
    }
}
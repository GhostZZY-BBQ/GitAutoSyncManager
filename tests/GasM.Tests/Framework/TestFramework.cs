namespace GasM.Tests.Framework;

/// <summary>标注一个测试方法。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute
{
    public string? Name { get; init; }
}

/// <summary>断言失败。</summary>
public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

/// <summary>断言工具集。</summary>
public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new AssertionException(message ?? "期望条件为 true");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition) throw new AssertionException(message ?? "期望条件为 false");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException(message ?? $"期望 [{expected}]，实际 [{actual}]");
    }

    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            throw new AssertionException(message ?? $"期望不等于 [{notExpected}]");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null) throw new AssertionException(message ?? "期望非 null");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null) throw new AssertionException(message ?? $"期望 null，实际 [{value}]");
    }

    public static void Empty<T>(IEnumerable<T> collection, string? message = null)
    {
        if (collection.Any())
            throw new AssertionException(message ?? "期望集合为空");
    }

    public static void NotEmpty<T>(IEnumerable<T> collection, string? message = null)
    {
        if (!collection.Any()) throw new AssertionException(message ?? "期望集合非空");
    }

    public static void Contains(string expected, string actual, string? message = null)
    {
        if (actual == null || !actual.Contains(expected, StringComparison.Ordinal))
            throw new AssertionException(message ?? $"期望包含 [{expected}]，实际 [{actual}]");
    }

    public static T Throws<T>(Action action, string? message = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException(
                (message ?? "") + $" 期望抛出 {typeof(T).Name}，实际抛出 {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionException((message ?? "") + $" 期望抛出 {typeof(T).Name}，但未抛出任何异常");
    }
}
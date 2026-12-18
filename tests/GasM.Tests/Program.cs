using System.Diagnostics;
using System.Reflection;
using GasM.Tests.Framework;

namespace GasM.Tests;

/// <summary>
/// 轻量级测试运行器（离线环境无法获取 xunit，故自建）。
/// 通过反射发现所有标注 [Test] 的方法并执行，输出 PASS/FAIL 与耗时，
/// 全部通过时退出码为 0，否则为失败数量。
/// 用法: GasM.Tests [过滤子串]
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? filter = args.Length > 0 ? args[0] : null;

        // 总看门狗：防止个别测试挂死阻塞整个套件
        var watchdog = new Timer(_ =>
        {
            Console.Error.WriteLine("[RUNNER] 总超时（30 分钟），强制退出。");
            Environment.Exit(2);
        }, null, TimeSpan.FromMinutes(30), Timeout.InfiniteTimeSpan);

        var testTypes = Assembly.GetExecutingAssembly()
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract &&
                        t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                         .Any(m => m.GetCustomAttribute<TestAttribute>() != null))
            .OrderBy(t => t.Name)
            .ToList();

        int total = 0, passed = 0, failed = 0;
        var sw = Stopwatch.StartNew();

        foreach (var type in testTypes)
        {
            Console.WriteLine($"== {type.Name} ==");
            object? instance = null;
            foreach (var method in type
                         .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                         .Where(m => m.GetCustomAttribute<TestAttribute>() != null)
                         .OrderBy(m => m.Name))
            {
                var attr = method.GetCustomAttribute<TestAttribute>()!;
                var fullName = type.Name + "." + (attr.Name ?? method.Name);
                if (filter != null && !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                total++;
                var testSw = Stopwatch.StartNew();
                string? failure = null;
                try
                {
                    if (!method.IsStatic)
                        instance ??= Activator.CreateInstance(type);
                    object? result = method.Invoke(instance, null);
                    // 异步测试：等待 Task 完成；异步体内抛出的异常会在此直接传播
                    if (result is Task task)
                        await task;
                }
                catch (TargetInvocationException tie)
                {
                    failure = Describe(tie.InnerException ?? tie);
                }
                catch (Exception ex)
                {
                    failure = Describe(ex);
                }
                testSw.Stop();

                if (failure == null)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {fullName} ({testSw.ElapsedMilliseconds} ms)");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {fullName} ({testSw.ElapsedMilliseconds} ms)");
                    Console.WriteLine("        " + failure.Replace("\n", "\n        "));
                }
            }
            (instance as IDisposable)?.Dispose();
        }

        sw.Stop();
        Console.WriteLine();
        Console.WriteLine($"总计: {total}  通过: {passed}  失败: {failed}  耗时: {sw.Elapsed.TotalSeconds:F1}s");
        GC.SuppressFinalize(watchdog);
        watchdog.Dispose();
        return failed == 0 ? 0 : failed;
    }

    private static string Describe(Exception ex)
    {
        var msg = ex.Message;
        if (ex is AssertionException)
            return msg;
        var type = ex.GetType().Name;
        var stack = (ex.StackTrace ?? "").Split('\n');
        var top = stack.Skip(1).FirstOrDefault()?.Trim() ?? "";
        return $"{type}: {msg}\n   at {top}";
    }
}
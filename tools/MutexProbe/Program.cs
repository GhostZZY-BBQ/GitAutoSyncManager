using System.Diagnostics;

// 临时诊断探针 v4（非产品代码）：
//   selftest  —— 进程内矩阵：主实例持有方式 × 第二实例打开方式（initiallyOwned true/false），
//                修正比较逻辑（前缀匹配 blocked(ok)），并含进程内 abandoned 接管测试（产品 Acquire）。
//   child <name>            —— 子进程：产品 SingleInstanceLock.Acquire，打印 PRIMARY/NONPRIMARY 后退出。
//   childhold <name> <sec>  —— 子进程：Acquire 后若为主实例持锁 sec 秒再正常退出（模拟主实例正常持锁）。
//   childfail <name>        —— 子进程：Acquire 后若为主实例立即 FailFast（模拟异常退出，制造 abandoned）。
//   xprocess                —— 父进程编排跨进程场景：
//       X1 父持锁→子必须 NONPRIMARY→父释放→子必须 PRIMARY
//       X2 子持锁(sec)→父 Acquire 必须 NONPRIMARY→子退出→父 Acquire 必须 PRIMARY
//       X3 子 FailFast(abandoned)→父 Acquire 必须 PRIMARY（产品接管 abandoned 路径）
// 用法: MutexProbe.exe selftest | xprocess | child <name> | childhold <name> <sec> | childfail <name>

internal static class MutexProbe
{
    private const string Version = "v4-2026-12-18T22:00";

    private static int Main(string[] args)
    {
        Console.WriteLine($"[PROBE {Version}] mode={args.FirstOrDefault() ?? "selftest"} thread={Environment.CurrentManagedThreadId} isPool={Thread.CurrentThread.IsThreadPoolThread} pid={Environment.ProcessId}");

        string mode = args.Length > 0 ? args[0] : "selftest";
        return mode switch
        {
            "selftest" => SelfTest(),
            "xprocess" => XProcess(),
            "child" => Child(args, holdSeconds: 0),
            "childhold" => Child(args, args.Length > 2 ? int.Parse(args[2]) : 3),
            "childfail" => ChildFail(args),
            _ => 64,
        };
    }

    // ---------- 进程内矩阵 ----------
    private static int SelfTest()
    {
        int bad = 0;
        bad += RawCase("P1 main-thread primary x secondary-openTrue",  primaryOnPool: false, secondaryInitiallyOwned: true);
        bad += RawCase("P2 main-thread primary x secondary-openFalse", primaryOnPool: false, secondaryInitiallyOwned: false);
        bad += RawCase("P3 pool-thread  primary x secondary-openTrue",  primaryOnPool: true,  secondaryInitiallyOwned: true);
        bad += RawCase("P4 pool-thread  primary x secondary-openFalse", primaryOnPool: true,  secondaryInitiallyOwned: false);
        bad += AbandonInProcess();
        Console.WriteLine($"[PROBE] SELFTEST total-bad={bad}");
        return bad;
    }

    private static int RawCase(string label, bool primaryOnPool, bool secondaryInitiallyOwned)
    {
        const int Iterations = 200;
        int bad = 0;
        string? firstDetail = null;
        var sw = Stopwatch.StartNew();

        for (int iter = 0; iter < Iterations; iter++)
        {
            string name = @"Local\GasM.Raw." + Guid.NewGuid().ToString("N");
            long primaryThread = 0;

            string outcome;
            if (!primaryOnPool)
            {
                var m = new Mutex(true, name, out _);
                primaryThread = Environment.CurrentManagedThreadId;
                outcome = SecondaryProbe(name, secondaryInitiallyOwned);
                try { m.ReleaseMutex(); } catch (ApplicationException) { }
                m.Dispose();
            }
            else
            {
                var ready = new ManualResetEventSlim(false);
                var release = new ManualResetEventSlim(false);
                var t = Task.Run(() =>
                {
                    var m = new Mutex(true, name, out _);
                    primaryThread = Environment.CurrentManagedThreadId;
                    ready.Set();
                    release.Wait();
                    try { m.ReleaseMutex(); } catch (ApplicationException) { }
                    m.Dispose();
                });
                ready.Wait();
                outcome = SecondaryProbe(name, secondaryInitiallyOwned);
                release.Set();
                t.GetAwaiter().GetResult();
            }

            if (!outcome.StartsWith("blocked(ok"))
            {
                bad++;
                firstDetail ??= $"iter={iter} outcome={outcome} primaryThread={primaryThread} curThread={Environment.CurrentManagedThreadId}";
            }
        }
        sw.Stop();
        Console.WriteLine($"[{label}] bad={bad}/{Iterations} {sw.ElapsedMilliseconds}ms" + (firstDetail != null ? $"  first: {firstDetail}" : ""));
        return bad;
    }

    private static string SecondaryProbe(string name, bool initiallyOwned)
    {
        return Task.Run(() =>
        {
            try
            {
                var m2 = new Mutex(initiallyOwned, name, out bool createdNew2);
                if (createdNew2) { m2.Dispose(); return "CREATED-NEW(??)"; }
                bool got;
                try { got = m2.WaitOne(0); }
                catch (AbandonedMutexException) { m2.Dispose(); return "ABANDONED"; }
                long myThread = Environment.CurrentManagedThreadId;
                m2.Dispose();
                return got ? $"TAKEOVER(bad,thread={myThread})" : $"blocked(ok,thread={myThread})";
            }
            catch (Exception ex) { return "EX:" + ex.GetType().Name; }
        }).GetAwaiter().GetResult();
    }

    // 进程内 abandoned：专用线程获取锁后不释放直接退出（线程死亡→abandoned），主线程用产品 Acquire 接管。
    private static int AbandonInProcess()
    {
        string name = @"Local\GasM.Raw.abandon." + Guid.NewGuid().ToString("N");
        var th = new Thread(() =>
        {
            var m = new Mutex(true, name, out _);
            // 故意不释放，线程退出 → mutex abandoned
        });
        th.Start();
        th.Join(); // 等待持有线程死亡

        var acquired = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool isPrimary = acquired.IsPrimary;
        Console.WriteLine($"[P5 in-process abandoned takeover] IsPrimary={isPrimary} (expect True)");
        acquired.Dispose();
        return isPrimary ? 0 : 1;
    }

    // ---------- 子进程模式 ----------
    private static int Child(string[] args, int holdSeconds)
    {
        string name = args.Length > 1 ? args[1] : throw new ArgumentException("child requires <name>");
        var lockObj = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool primary = lockObj.IsPrimary;
        Console.WriteLine(primary ? "PRIMARY" : "NONPRIMARY");
        Console.Out.Flush();
        if (primary && holdSeconds > 0) Thread.Sleep(holdSeconds * 1000);
        lockObj.Dispose();
        return primary ? 0 : 3;
    }

    private static int ChildFail(string[] args)
    {
        string name = args.Length > 1 ? args[1] : throw new ArgumentException("childfail requires <name>");
        var lockObj = GasM.Core.App.SingleInstanceLock.Acquire(name);
        if (lockObj.IsPrimary)
        {
            Console.WriteLine("HELD");
            Console.Out.Flush();
            Environment.FailFast("probe: deliberate crash while holding mutex");
        }
        Console.WriteLine("NONPRIMARY");
        return 3;
    }

    // ---------- 跨进程编排 ----------
    private static int XProcess()
    {
        int bad = 0;
        bad += X1();
        bad += X2();
        bad += X3();
        Console.WriteLine($"[PROBE] XPROCESS total-bad={bad}");
        return bad;
    }

    private static (int exit, string stdout) RunChild(string modeArgs, int timeoutMs = 15000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            Arguments = modeArgs,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutMs))
        {
            p.Kill(entireProcessTree: true);
            return (-1, "TIMEOUT " + stdout + stderr);
        }
        return (p.ExitCode, stdout.Trim() + (stderr.Length > 0 ? " ERR:" + stderr.Trim() : ""));
    }

    private static int X1()
    {
        string name = "GasM.X1." + Guid.NewGuid().ToString("N");
        var parent = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool parentPrimary = parent.IsPrimary;

        var (exit1, out1) = RunChild($"child {name}");
        bool childNonPrimary = out1.Contains("NONPRIMARY") && exit1 == 3;

        parent.Dispose(); // 主实例正常释放

        var (exit2, out2) = RunChild($"child {name}");
        bool childPrimaryAfterRelease = out2.Contains("PRIMARY") && !out2.Contains("NONPRIMARY") && exit2 == 0;

        Console.WriteLine($"[X1 parent-primary-hold] parentPrimary={parentPrimary} childWhileHeld={out1.Replace("\n", " ")}(exit={exit1}) childAfterRelease={out2.Replace("\n", " ")}(exit={exit2})");
        int bad = 0;
        if (!parentPrimary) bad++;
        if (!childNonPrimary) bad++;
        if (!childPrimaryAfterRelease) bad++;
        return bad;
    }

    private static int X2()
    {
        string name = "GasM.X2." + Guid.NewGuid().ToString("N");

        // 子进程持锁 3 秒（正常持锁）；期间父进程尝试 Acquire 必须 NONPRIMARY
        var holder = Task.Run(() => RunChild($"childhold {name} 3"));
        Thread.Sleep(800); // 确保子进程已获取锁
        var parentWhileHeld = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool parentNonPrimaryWhileHeld = !parentWhileHeld.IsPrimary;
        parentWhileHeld.Dispose();

        var (exitH, outH) = holder.GetAwaiter().GetResult(); // 等子进程正常退出（释放锁）

        var parentAfter = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool parentPrimaryAfter = parentAfter.IsPrimary;
        parentAfter.Dispose();

        Console.WriteLine($"[X2 child-hold-normal-exit] childOut={outH.Replace("\n", " ")}(exit={exitH}) parentWhileHeld={parentWhileHeld.IsPrimary}(expect False) parentAfter={parentPrimaryAfter}(expect True)");
        int bad = 0;
        if (!parentNonPrimaryWhileHeld) bad++;
        if (!parentPrimaryAfter) bad++;
        return bad;
    }

    private static int X3()
    {
        string name = "GasM.X3." + Guid.NewGuid().ToString("N");

        var (exitF, outF) = RunChild($"childfail {name}"); // 子进程持锁后 FailFast → abandoned
        var parent = GasM.Core.App.SingleInstanceLock.Acquire(name);
        bool parentPrimary = parent.IsPrimary;
        Console.WriteLine($"[X3 abnormal-exit takeover] childOut={outF.Replace("\n", " ")}(exit={exitF}) parentTakeover={parentPrimary}(expect True)");
        parent.Dispose();
        return parentPrimary ? 0 : 1;
    }
}
using GasM.Core.Update;

// ============================================================================
// GasM 更新 E2E 测试载荷（构建输出经 AssemblyName 重命名为 GasM.App.exe / GasM.App.dll）。
//
// 用途：在更新管线 E2E 中充当“当前版本 / 新版本”的真实可执行程序文件，不启动 WPF UI。
//
// 行为（由环境变量 GASM_E2E_PAYLOAD_MODE 控制，经辅助进程 powershell 的 Start-Process 继承传播）：
//   - 当被辅助进程以健康参数（--update-health-ready / --update-health-token / --update-health-state）
//     启动时：通过真实 UpdateHealthHandshake.TryCreate 建立会话，然后按 mode 上报：
//         ready（默认） -> ConfirmReady() 写真实健康确认标记（绑定 token/pid/进程启动 ticks）
//         fail          -> ReportFailure() 写失败标记（触发辅助进程回滚）
//         crash         -> 不写任何标记立即退出（辅助进程判定“新进程在 ready 前退出”→回滚）
//         hang          -> 挂起不写标记（辅助进程健康轮询超时→回滚）
//   - 当被无健康参数启动（回滚后重启旧版本 / 普通启动）时：若设置了 GASM_E2E_STARTED_MARKER，
//     写入“已启动”标记文件，供 E2E 验证该版本可正常启动。
//
// 本载荷不含任何业务逻辑，仅 E2E 测试脚手架；不触碰正式更新源、正式运行目录或用户配置。
// ============================================================================

internal static class Program
{
    private static int Main()
    {
        string[] cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string appDir = AppContext.BaseDirectory;
        string mode = Environment.GetEnvironmentVariable("GASM_E2E_PAYLOAD_MODE") ?? "ready";

        UpdateHealthHandshake? handshake = UpdateHealthHandshake.TryCreate(cliArgs, appDir);
        if (handshake is not null)
        {
            if (mode == "fail")
            {
                handshake.ReportFailure("E2E simulated initialization failure");
                return 41;
            }

            if (mode == "crash")
            {
                Environment.Exit(99);
                return 99; // 理论上不可达：Exit 已终止进程
            }

            if (mode == "hang")
            {
                Thread.Sleep(Timeout.InfiniteTimeSpan);
                return 0; // 理论上不可达
            }

            // 默认 ready：写真实健康确认标记（token/pid/startTicks 绑定），辅助进程据此判定更新成功。
            handshake.ConfirmReady();
            return 0;
        }

        // 无健康参数启动（回滚后重启旧版本 / 普通启动）：写“已启动”标记（仅当设置了 GASM_E2E_STARTED_MARKER）。
        string? startedMarker = Environment.GetEnvironmentVariable("GASM_E2E_STARTED_MARKER");
        if (!string.IsNullOrEmpty(startedMarker))
        {
            try
            {
                string? dir = Path.GetDirectoryName(startedMarker);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(startedMarker,
                    "started pid=" + Environment.ProcessId +
                    " at=" + DateTime.UtcNow.ToString("O") +
                    " mode=" + mode);
            }
            catch
            {
                // 写“已启动”标记失败不影响进程退出码
            }
        }

        return 0;
    }
}
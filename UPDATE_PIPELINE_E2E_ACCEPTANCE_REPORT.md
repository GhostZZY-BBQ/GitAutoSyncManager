# GasM 更新管线 E2E 验收报告（§四）

- **项目**：Git Auto Sync Manager（GasM）v1.0.0
- **任务**：§四 更新管线真实端到端（E2E）验收
- **日期**：2026-12-20（Asia/Shanghai）
- **分支 / HEAD**：`main` @ `2bd4a817`
- **执行**：开发 Agent（只读调查 + 已授权的 E2E 测试脚手架）
- **复核 / 验收**：ChatGPT（项目技术负责人）

---

## 1. 结论

**通过**（限定范围：以本地模拟更新源驱动的更新管线 E2E 验证）。

- 6 / 6 场景全部 PASS，E2E 进程退出码 **0**，证据齐全，场景临时目录清理残留 **0**。
- 更新管线**真实组件**（`UpdateManager` / `GitHubUpdateChecker` / `UpdateDownloader` / `UpdateIntegrity` / `UpdateInstaller` / PowerShell 辅助进程 / `UpdateHealthHandshake`）在**真实 HTTP 下载、真实文件交换、真实进程启动、真实健康握手**下，被完整驱动了「检查 → 下载 → 校验 → 安装 → 交换 → 健康确认 → 回滚」全链路与各失败分支。

### 范围声明（重要，不得越界解读）

- 本 E2E 使用**本地模拟的 GitHub Releases API**（`127.0.0.1`，测试内手工 HTTP 服务器），**并非真实 GitHub 在线服务**。
- **真实 GitHub 在线更新验收仍未验证**：真实仓库 `GhostZZY-BBQ/GitAutoSyncManager` 当前 **0 个 release**，环境**无 gh CLI**、`GITHUB_TOKEN` / `GH_TOKEN` 为空。真实 Release 下载与真实用户环境完整更新须另行验证（§五/后续项），**不得以本报告视为已完成**。
- 本报告**不创建正式 Release**，等待技术负责人复核。

---

## 2. 五级证据区分

| 级别 | 检查项 | 结果 | 证据 |
|---|---|---|---|
| 1 静态检查 | 更新管线契约审查（`UpdateManager`/`UpdateDownloader`/`UpdateInstaller`/`UpdateHealthHandshake`/公开记录类型）；E2E 测试代码审查 | 通过 | 源码重读记录（本会话及前序会话） |
| 2 语法与导入检查 | `GasM.UpdateE2EPayload` + `GasM.UpdateE2E` Release 构建 | 通过 | 0 警告 0 错误 |
| 3 自动化测试 | E2E 6 场景（成功 / 下载中断 / 大小不匹配 / SHA 不匹配 / 交换失败 / 健康失败） | 通过（6/6） | `last-run-confirm.log`、`report.txt`、退出码 0 |
| 4 真实程序运行 | 真实组件执行：真实 HTTP 下载、真实 zip+SHA256 校验、真实文件交换、真实 PowerShell 辅助进程、真实健康握手、真实回滚 | 通过（**限本地模拟源**） | `install.log`、`http-requests.txt`、`evidence.txt`、`appdir-hashes.txt` |
| 5 真实环境（真实 GitHub 在线更新） | 真实 Release 下载 + 真实用户环境完整更新 | **未验证** | 环境阻塞：0 releases / 无 gh CLI / 无 token |

> 说明：第 4 级是「真实组件运行」，但更新源为本地模拟；**不得**将其表述为「真实 GitHub 在线更新验证」。模拟不得冒充真实在线验收。

---

## 3. 新增 / 修改文件清单

均为 §四 已授权 E2E 范围内的**新增测试脚手架**，**未修改任何产品源码**：

1. `tests/GasM.UpdateE2EPayload/GasM.UpdateE2EPayload.csproj`（新增）— E2E 载荷项目；`OutputType=WinExe`（与正式 `GasM.App` 的 WPF GUI 子系统一致，避免控制台分配延迟），`AssemblyName=GasM.App`。
2. `tests/GasM.UpdateE2EPayload/Program.cs`（新增）— 载荷：被辅助进程以健康参数启动时按 `GASM_E2E_PAYLOAD_MODE` 上报 ready/fail/crash/hang；无健康参数时写 started 标记。无控制台 I/O、无业务逻辑。
3. `tests/GasM.UpdateE2E/GasM.UpdateE2E.csproj`（新增）— E2E 驱动项目；引用 `GasM.Core`，随附 `third_party/sqlite3.dll`。
4. `tests/GasM.UpdateE2E/LocalReleaseServer.cs`（新增）— 手工 HTTP 服务器模拟 GitHub Releases API（`/releases/latest` + `/dl/`）；支持 RST 中断与字节截断。
5. `tests/GasM.UpdateE2E/Program.cs`（新增）— 6 场景驱动 + 证据采集 + 清理核对 + 载荷预热。

**未触碰**：`src/` 下任何产品源码（`UpdateManager`/`UpdateDownloader`/`UpdateInstaller`/`UpdateHealthHandshake`/`GitHubUpdateChecker` 等原样使用）。正式接线（`MainWindow.xaml.cs` 的 owner/repo、未注入 apiBase/handler）保持不变；E2E 仅通过 `UpdateManager` 的 `apiBase` 参数注入本地模拟源。

> Git 状态：`tests/GasM.UpdateE2E/`、`tests/GasM.UpdateE2EPayload/` 为未跟踪新增目录；是否纳入提交**待用户/技术负责人确认**（见 §6）。

---

## 4. 测试命令、结果与退出状态

**构建**（0 警告 0 错误）：

```
dotnet build tests\GasM.UpdateE2EPayload -c Release
dotnet build tests\GasM.UpdateE2E -c Release
```

**运行**（退出码 0）：

```
tests\GasM.UpdateE2E\bin\Release\net10.0\GasM.UpdateE2E.exe `
  --payload-dir tests\GasM.UpdateE2EPayload\bin\Release\net10.0 `
  --artifacts artifacts\e2e-report
```

**6 场景结果**（确认轮，最终配置：WinExe + 预热 + 提高等待上限）：

| # | 场景 | 结果 | 耗时 | 关键验证 |
|---|---|---|---|---|
| 01 | 成功路径 | PASS | 46.1s | 检查→下载→大小/SHA256→安装→交换→健康确认(ready)；version.txt→v1.0.1；helper 退出 0；备份保留 |
| 02 | 下载中断 | PASS | 0.5s | 连接 RST → NetworkError；`.part` 已清理；应用目录未改动 |
| 03 | 大小不匹配 | PASS | 0.5s | SizeMismatch；下载文件已删除；应用目录未改动 |
| 04 | SHA-256 不匹配 | PASS | 0.6s | VerificationFailed；下载文件已删除；应用目录未改动 |
| 05 | 交换失败 | PASS | 10.9s | 自动回滚 → 旧版本恢复、可启动、完整性校验通过 |
| 06 | 健康确认失败 | PASS | 5.0s | fail 标记 → 自动回滚 → 旧版本恢复、可启动 |

**稳定性**：最终配置独立运行 2 次均 6/6 PASS（退出码 0；场景 01 耗时 55.3s / 46.1s）；本会话累计 4 次 E2E 运行全部 6/6 PASS。

**修正后复验**（本次仅修改断言消息文案 120s→420s 与 §5 结论表述，**未改动任何等待时长/逻辑/产品源码**）：复跑 2 次——第 1 次场景 01 因环境**间歇性**进程启动延迟触及 420s 等待上限（`install.log` 证实卡在 `Start-Process`「launching new version」处、无「new version launched」，**非逻辑缺陷**）；第 2 次 **6/6 PASS**（退出码 0，场景 01 耗时 29.5s、总耗时 59s）。印证启动延迟为环境间歇性现象、与修正无关。

**证据位置**（`artifacts/` 已被 `.gitignore` 忽略，不入库）：
- `artifacts/e2e-report/report.txt`（汇总 + 范围声明）
- `artifacts/e2e-report/<场景>/evidence.txt`、`http-requests.txt`、`install.log`（场景 01/05/06）、`appdir-hashes.txt`
- 运行日志：`artifacts/e2e-run/last-run-confirm.log`、`artifacts/e2e-run/last-run.log`

**关键证据摘录**：
- 场景 01：`zipSha256 == downloadedFileSha256`（SHA256 校验通过）、`installOutcome=RestartScheduled`、`helperExitCode=0`、最终 `version.txt=v1.0.1`；HTTP 记录 `GET /releases/latest` + `GET /dl/gasM-1.0.1.zip`。
- 场景 05：`swap failed: 找不到路径...app` → `rolling back from backup` → `rollback ok` → 旧版本重启（pid=14004）。
- 场景 06：`health check failed: ...E2E simulated initialization failure` → `terminating abnormal new app and rolling back` → `rollback ok` → 旧版本重启（pid=15608）。
- 失败场景应用目录哈希（02/05/06）与基线一致，仅 `version.txt` 在成功场景变为 v1.0.1 — 证明失败/回滚后应用目录未被污染或已恢复。

---

## 5. 环境问题调查记录：场景 01 进程启动延迟

**现象**：场景 01（首个场景）耗时约 46–170s，集中于辅助进程 `Start-Process` 启动新版本应用处（`install.log` 的「launching new version」→「new version launched」之间）；场景 02–06 通常仅 0.4–11s。

**调查**：
- 定位延迟在产品脚本 `Start-Process -PassThru`（`UpdateInstaller.cs` L647），**非更新管线逻辑**。
- 将载荷由控制台（Exe）改为 GUI（WinExe）后延迟依旧 → 排除控制台（conhost）分配原因。
- 在 pwsh 中直接计时 `Start-Process` 启动载荷：仍阻塞数分钟 → 证明该延迟**非 E2E 代码特有，亦非源自更新管线逻辑**（直接进行系统级进程启动同样阻塞）。
- 定性：本受限沙箱环境中首个 .NET PE 进程启动缓慢（疑为杀毒/信誉扫描 + OS 缓存未命中），且各场景「新临时目录副本」会触发重新扫描；构建目录（已缓存）启动仅约 0.1s。

**缓解**（仅测试脚手架，未改产品代码）：
- 新增载荷预热（`WarmupPayload`）吸收冷启动延迟。
- 辅助进程等待上限 120s → 420s（约为观测最坏值 2.5 倍）；started 标记等待 30s → 120s。

**结论（按证据程度分级）**：

- **已证实**：延迟出现在产品脚本 `Start-Process` 启动区域（`UpdateInstaller.cs` L647，install.log「launching new version」与「new version launched」之间）；在 pwsh 中直接计时同一 `Start-Process` 同样阻塞数分钟，证明其非 E2E 代码特有、亦非源自更新管线逻辑。
- **已证实**：当前 DSH 受限环境存在明显的 .NET PE 进程首次启动延迟（场景 01 耗时 46–170s；构建目录已缓存启动仅约 0.1s；各场景新临时目录副本启动慢）。
- **推测**：杀毒扫描、信誉检查或系统加载行为可能是延迟原因——与「新目录/新 PE 慢、已缓存快」的模式一致，但未经直接证实（未取杀毒日志/进程监控）。
- **未验证**：真实用户机器（正常桌面会话、正式 WPF 应用）是否会出现类似延迟——当前环境无法证实，需真机验证；**不得将「真实用户机器即时返回、不会出现此延迟」作为已验证结论**。

该延迟不影响更新管线逻辑正确性（6 场景全过、失败/回滚路径均验证），就现有证据**不构成发布阻断**。如实记录备查。

---

## 6. 遗留事项与下一步

- 本报告**不创建正式 Release**，等待 ChatGPT 复核。
- **真实 GitHub 在线更新验收仍未验证**（§五/后续项），受环境阻塞（0 releases / 无 gh CLI / 无 token），须另行处理。
- 新增 E2E 测试项目（`tests/GasM.UpdateE2E/`、`tests/GasM.UpdateE2EPayload/`）及本报告是否纳入 Git 提交，**待用户/技术负责人确认**后再执行（提交边界说明另附）。
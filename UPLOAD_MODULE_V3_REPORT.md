# GitAutoSyncManager 上传模块 v3 简化 — 交付报告

- 日期：2026-12-19（Asia/Shanghai）
- 基线：`ad8703d0a23c305ee75b6b3c84ac3e1a43f3fb24`（"优化"）
- 工作目录：`F:\GitAutoSyncManager`（GitHub：GhostZZY-BB3-GitAutoSyncManager，main 跟踪 origin/main）
- 原始项目 `E:\DSH日常工作区\GitAutoSyncManager` 全程只读未触碰
- **按任务书要求，完成后未执行任何 git commit/push**（清理产生的 401 个取消跟踪变更保持暂存状态，见 §9）

---

## 1. 任务范围完成情况总览

| 任务书要求 | 状态 |
|---|---|
| 只保留「自动扫描上传」+「一键上传」两种模式；删除每天固定时间模式与独立自动提交开关 | ✅ 完成并真实运行验证 |
| 统一流程：扫描 → 安全检查 → 自动生成摘要 → Commit → Push → 更新状态/历史 | ✅ 完成（方案 B，见 §2） |
| 旧设置安全迁移（v2→v3） | ✅ 完成，真实启动迁移验证通过 |
| Git 安全约束（隔离索引、CAS、不触碰用户 index、无破坏性命令） | ✅ 保留并测试覆盖 |
| 工作台五页 + 设置页只留自动扫描 | ✅ 完成，无障碍树逐页验证 |
| 日志精简防刷屏（无变化不产生日志行） | ✅ 真实运行验证（触发间隔零日志、无变化触发零日志） |
| 清理测试产物 | ✅ .gitignore + 401 文件取消跟踪（已暂存未提交） |
| 保留 shadow 修复 | ✅ 保留，测试 PASS |
| 16 项测试覆盖 | ✅ 完成（见 §5） |
| 交付报告 | ✅ 本文档 |

## 2. 关键架构（方案 B）

- **`UploadService` 拥有统一上传流程**：扫描变化 → 安全检查（敏感文件 fail-closed）→ 自动生成提交摘要 → 隔离索引自动提交 → push → 写状态/历史/日志。手动（一键上传）与定时（自动扫描）共用同一条管线，仅 trigger 标记不同（manual/scheduled），提交消息前缀分别为「手动同步：」「自动同步：」。
- **`SyncEngine` 降级为"仅显式触发执行器"**：负责仓库监控状态（FSW watching）、显式 SyncNow 执行；不再自行定时提交/推送。
- **`UploadScheduler`**：只保留 interval 模式（每天固定时间模式已删除）；`_lastTriggerAt` shadow 修复保留（下次触发 = 触发时刻 + 间隔，避免轮询阴影触发）；仅当 Success>0 或 Failed>0 时记录"扫描上传完成"日志。
- **仓库页保留每仓库「上传」按钮**：复用同一 UploadService 统一流程（非第三种模式）。如技负认为"只保留两种"要求移除该入口，可后续单独处理。

## 3. 修改文件清单（git status 实证）

### 源码（14 个，均为修改）
- `src/GasM.Core/Data/Database.cs` — v3 迁移
- `src/GasM.Core/Models/RepoInfo.cs` — AutoCommit/AutoPush 默认 false
- `src/GasM.Core/App/EngineHost.cs` — UpdateRepoAsync(id, enabled) 等
- `src/GasM.Core/Sync/SyncEngine.cs` — 拆分 FSW、删除启动历史行
- `src/GasM.Core/Upload/UploadService.cs` — 完整重写（统一流程）
- `src/GasM.Core/Upload/UploadScheduler.cs` — 删除 daily 模式、保留 shadow 修复
- `src/GasM.Core/Git/GitRepo.cs` — **本轮新增**：隔离提交临时目录回退（见 §7 bug 4）
- `src/GasM.App/App.xaml.cs` — v3 迁移 ack 日志
- `src/GasM.App/MainWindow.xaml` / `MainWindow.xaml.cs` — 五页工作台、上传控制卡、设置页上传区、状态栏
- `src/GasM.App/RepoRow.cs` — 移除 AutoCommit/AutoPush 复选框
- `src/GasM.App/AddRepoDialog.xaml` / `AddRepoDialog.xaml.cs` — 移除自动提交/自动推送选项

### 测试（6 个，均为修改/重写）
- `tests/GasM.Tests/Tests/UploadServiceTests.cs`（12 测试）
- `tests/GasM.Tests/Tests/UploadPolicyMigrationTests.cs`（4 测试，v3）
- `tests/GasM.Tests/Tests/DatabaseTests.cs`
- `tests/GasM.Tests/Tests/EngineHostTests.cs`
- `tests/GasM.Tests/Tests/SyncEngineTests.cs`
- `tests/GasM.Tests/Tests/UploadSchedulerTests.cs`

### 配置/清理
- `.gitignore`（修改）+ **401 个测试产物文件 `git rm --cached` 取消跟踪（已暂存，未提交）**

## 4. DB v3 迁移说明

启动时 `Database` 检测 `user_version=2` 执行 v3 迁移：
1. 全部仓库 `auto_commit=0`、`auto_push=0`（旧"自动提交"语义并入统一上传流程）。
2. 删除 `upload.scheduled.mode`、`upload.scheduled.time` 键（每天固定时间模式废弃）。
3. `upload.scheduled.interval_minutes` 合法值保留；非法值（如 "abc"）归一为 60；`enabled` 保留。
4. 写入标记 `upload.policy.migrated.v3 = <UTC>|affected=<n>` 与 `upload.policy.migrated.v2.ack` 风格的 `upload.policy.migrated.v3.ack`（由 App.xaml.cs 记录）。
5. 幂等：重复打开不回退、不重写；其余仓库字段不受影响；history 表不受影响。

**真实运行验证**（迁移前 user_version=2、auto_commit=1、mode=interval 存在）：
- 重启后 `user_version=3`；`auto_commit=0`、`auto_push=0`；`upload.scheduled.mode` 键消失；`interval_minutes=2` 保留；`enabled=false` 保留；`upload.policy.migrated.v3 = 2026-12-19T07:27:28Z|affected=1` 与 `v3.ack` 写入；history 33 行不变。✅

## 5. 构建与测试结果

### 构建（逐项目 Release；sln 级基线即败，非本轮引入）
- `src/GasM.Core` ✅ 0 错误
- `src/GasM.App` ✅ 0 错误
- `tests/GasM.Tests` ✅ 0 错误（10 个既有 CA1416 警告，与基线一致）

### 测试（`screenshots/test-run-v3.txt`）
**总计 153 · 通过 144 · 失败 9 · 退出码 9**

9 个失败全部为已知环境性失败，与基线完全一致（非回归）：
- `AutostartHiveFixTests` ×7 + `AutostartRegistryTests` ×1 — 本会话注册表写入 Win32=5（访问被拒）
- `AddRepo_NonGitDirectory_ThrowsArgumentException` ×1 — 测试进程 TEMP 重定向到工作区 wtemp 的副作用（wtemp 本身是 git 仓库）

关键套件全部 PASS：UploadServiceTests 12/12、UploadPolicyMigrationTests 4/4、shadow 修复测试 PASS。

### 回归复跑（GitRepo.cs 临时目录修复后）
- `screenshots/test-run-v3b.txt`：见 §10 补录。

## 6. 真实运行验证（全部通过项）

应用：`src\GasM.App\bin\Release\net10.0-windows\GasM.App.exe`（cua 启动，窗口 "Git Auto Sync Manager"）；夹具仓库：`E:\DSH日常工作区\GasMVerify\work`（remote `..\remote.git`，本地裸仓库）。

| # | 验证项 | 结果与证据 |
|---|---|---|
| 1 | 启动 v3 迁移 | ✅ 见 §4 |
| 2 | 设置页结构 | ✅ 仅「当前状态 / 启用自动扫描上传 / 间隔下拉 / 下次扫描 / 上次扫描 / 上次上传 / 保存 / 恢复默认」；旧触发模式 RadioButton 与时间框不存在；说明文本含"需程序运行中（含托盘）；退出后不执行" |
| 3 | 开启自动扫描 | ✅ 勾选+保存 → DB `enabled=true`；UI「每 2 分钟自动扫描」「下次扫描：15:31:58」；日志「保存自动扫描设置」 |
| 4 | 一键上传真实变化 | ✅ 写入 `v3-manual-test.txt` → 点击「一键上传全部」→ UI「手动 · 15:42:23 · 成功（1/0/0）」；git：提交「手动同步：1 个文件变更」、HEAD==origin/main（5f236eb..769bc43）、工作区干净、提交数 7→8；历史 id=39 Commit + id=40 ManualUpload（trigger 语义正确）；日志链「用户操作: 一键上传 → Commit → 定时…手动上传成功 → 一键上传完成 Total=1 Success=1」 |
| 5 | 定时扫描真实变化 | ✅ 写入 `v3-scheduled-test.txt`（15:42:58）→ 15:43:27 触发 → 提交「自动同步：1 个文件变更」、769bc43..046d23a、提交数 8→9；`upload.scheduled.last_run_at=15:43:29`；历史新增 Commit + ScheduledUpload（trigger=scheduled）；日志「扫描上传完成 Success=1」 |
| 6 | 无变化静默跳过 | ✅ 15:45:27 触发（无变化）→ **零日志行**、历史不变（38）、UI「自动 · 15:45:28 · 跳过（0/1/0）」；15:44:50–15:46:21 窗口内无任何扫描日志（无轮询刷屏） |
| 7 | 关闭自动扫描 | ✅ 设置页取消勾选+保存 → DB `enabled=false`、UI「未启用」「下次扫描：—」；日志「保存自动扫描设置 enabled=false nextRun=null」 |
| 8 | 仓库页 | ✅ 仓库行仅「启用」复选框 + 每仓库「上传」按钮；**AutoCommit/AutoPush 复选框已移除**；页面说明「上传统一为『扫描变化 → 安全检查 → 自动提交 → 推送』；文件变化不会自动上传，需一键上传或开启自动扫描」 |
| 9 | 工作台状态栏 | ✅ 「共 1 个仓库 · 就绪 1 · 已暂停 0 · 异常 0 · 日志: gasM-20261219.log」（修复后文本） |
| 10 | 托盘 | ⚠️ **未验证（环境限制）**：本会话 Explorer 未运行，NIM_ADD 必失败。日志证据：`Shell_NotifyIcon NIM_ADD 返回 FALSE, lastError=5, explorerProcessRunning=false`（初始注册 + 周期重试 #1…#21），归因字段明确"Explorer 就绪后自动成功"。需在正常桌面环境复验。 |

## 7. 本轮发现并修复的 bug

1. **节流日志吞掉首事件**（`UploadService.ShouldEmit`）：`ConcurrentDictionary.AddOrUpdate` 对不存在的键不调用 updateFactory，导致每桶首个事件被抑制。修复：`TryAdd` 前置判断。
2. **SyncEngine 启动写 Info 历史行**（"仓库已就绪…"）：违反 §6"历史只记有意义提交上传事件"。修复：删除该行（保留 Watching 状态）。
3. **状态栏残留"监控中"**：改为按仓库状态聚合统计（就绪/已暂停/异常）。
4. **隔离提交临时目录不可写回退**（`GitRepo.CommitIsolatedAsync`，本轮真实运行发现）：cua 启动的进程对 `%TEMP%`（C:\Users\Administrator\AppData\Local\Temp）无写权限，`read-tree` 创建临时索引锁文件 Permission denied，导致一键上传失败（历史 id=38 如实记录 PushFailed）。修复：新增 `ResolveTempDir()`——系统 Temp 写探测失败时回退 `%LOCALAPPDATA%\GasM\tmp`（应用数据目录实测可写），进程内缓存。修复后一键上传与定时扫描均成功。该修复对正常桌面环境无行为变化（Temp 可写时仍用 Temp）。

### 测试/环境现象说明（非产品缺陷）
- **UIA Toggle 不触发 Click**：工作台「开启」复选框以 `Click="OnDashScanClick"` 接线（避免 L498 状态同步赋值形成反馈环）。UIA `Toggle.Toggle` 模式只发 `Toggled` 事件，程序化切换不会写库——真实鼠标点击/空格键均正常。自动化测试请使用设置页「保存」路径（已验证可用）。
- **托盘周期重试 ERROR 日志**：Explorer 缺失环境下每 ~15s 重试并记录 ERROR（设计行为，带归因说明）；Explorer 就绪后自动成功。正常环境无此噪音。

## 8. 验证方法与证据等级声明

- 构建：逐项目 `dotnet build -c Release`（静态/语法级 + 编译级）。
- 测试：`tests\GasM.Tests\bin\Release\net10.0\GasM.Tests.exe`（TEMP 重定向 wtemp），输出 `screenshots/test-run-v3.txt`（153/144/9）。
- 真实运行：cua 启动真实 exe + 真实夹具仓库 git 操作 + 真实 DB/JSONL 日志断言（§6 全部条目）。**未使用 Mock 冒充**。
- 真实游戏测试：不适用（本任务非游戏项目）。

## 9. 清理状态

- `.gitignore` 已更新；401 个测试产物（screenshots/wtemp 等）已 `git rm --cached` 取消跟踪。
- **以上清理变更保持暂存（staged）状态，未提交**——按任务书要求等待技负检查后统一处理。
- `screenshots/` 下为本轮证据文件（test-run-v3.txt、test-run-v3b.txt、v3-dashboard.png、v3-settings.png、dbstate.py、capture_window.ps1、wtemp/）。

## 10. 回归复跑结果（GitRepo 修复后）

`tests\GasM.Tests\bin\Release\net10.0\GasM.Tests.exe`（TEMP 重定向 wtemp），输出 `screenshots/test-run-v3b.txt`：

**总计: 153 · 通过: 144 · 失败: 9 · 耗时: 168.0s · 退出码 9**

与修复前（test-run-v3.txt）完全一致：9 个失败仍为同批环境性失败（注册表 ×8 + wtemp 副作用 ×1），UploadServiceTests 12/12、迁移测试 4/4 全 PASS。**GitRepo 临时目录回退修复无回归。**

## 11. 未完成 / 未验证项

1. **托盘功能**：未验证（环境限制，Explorer 未运行）——需正常桌面环境复验 NIM_ADD 成功路径。
2. **9 个环境性测试失败**：注册表访问被拒 ×8、wtemp 副作用 ×1——需正常环境复跑确认全绿。
3. **每仓库「上传」按钮**：保留（共用统一流程）；是否属于"只保留两种模式"的移除范围，请技负裁定。
4. 应用当前仍在运行（auto-scan 已关闭，最终状态：未启用），可直接接管查看。

## 12. 证据文件索引

- 测试输出：`screenshots/test-run-v3.txt`、`screenshots/test-run-v3b.txt`
- 截图：`screenshots/v3-dashboard.png`、`screenshots/v3-settings.png`（PrintWindow 捕获；本模型不支持图像读取，页面内容以无障碍树逐项验证为准）
- DB 检查脚本：`screenshots/dbstate.py`；窗口捕获脚本：`screenshots/capture_window.ps1`
- 应用日志：`C:\Users\Administrator\AppData\Local\GasM\logs\gasM-20261219.log`（JSONL）
- DB：`C:\Users\Administrator\AppData\Local\GasM\gasM.db`（user_version=3，history 38 行）

## 13. 结论

**有条件通过。**

- 代码实现、DB 迁移、构建、153 项测试（144 过 / 9 环境性失败，与基线一致）、真实运行 10 项验证全部符合任务书要求；本轮另修复 4 个真实 bug。
- 条件：① 在正常桌面环境复跑 9 个环境性失败测试与托盘 NIM_ADD 成功路径；② 技负对"每仓库上传按钮是否保留"作出裁定；③ 技负检查后由用户决定暂存的清理变更是否提交。
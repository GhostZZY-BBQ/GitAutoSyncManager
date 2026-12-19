# GitAutoSyncManager v2 上传模块 — 交付报告

- 报告时间：2026-12-19 14:12（Asia/Shanghai）
- 仓库：`F:\GitAutoSyncManager`（GitHub: GhostZZY-BBQ/GitAutoSyncManager）
- 基线 commit：`2696091273e5a23e0ffd3b72d22a2b26e41d97fb`
- 本轮核心变更：定时上传调度器 **shadow 触发缺陷** 的发现、修复、单测与真实运行复验

---

## 0. 总体结论

**有条件通过。**

六大部分（工作台布局 / 一键上传 / 定时上传 / 自动提交与自动上传分离 / 设置页上传区 / 历史日志扩展）均已实现、UI 接线完成，并通过真实程序运行逐项验证（第 4 级证据）。验证过程中发现并修复了定时上传间隔调度的 **shadow 触发缺陷**（详见 §2），修复经单元测试 + 真实运行双重确认。

**条件 / 说明：**

1. 本轮及前轮源码改动 **未提交**（遵循约束：不在本仓库执行 git commit/push，由用户自行决定）。
2. 托盘图标验收标记为 **未验证（环境限制）**，附日志证据（§7.4）；如需真实托盘验证，须在具备交互式桌面会话的环境运行。
3. 自动化测试 150 项中 9 项失败，均为 **环境性副作用**（8 项注册表平台兼容 + 1 项夹具目录位于 git 仓库内的副作用），非代码回归；150 项在本会话不同环境下均至少通过过一次，零回归（§5）。
4. 「after」截图经 PrintWindow 回退路径捕获（当前模型不支持图像输入，我无法自行核验像素内容；UI 状态以无障碍树文本为证，§7.5），请用户/技术负责人复核截图。
5. 建议 ChatGPT（技术负责人）独立审查 shadow 修复（§2）与两项环境性测试失败的归因（§5.2、§7.2）。

---

## 1. 模块文件清单

### 1.1 新增（本模块）

| 文件 | 说明 |
|---|---|
| `src\GasM.Core\Upload\UploadService.cs` | 上传服务：`UploadAllAsync`/`UploadRepoAsync`、`UploadTrigger`、`UploadRepoKind`、`UploadSummary`/`UploadRepoOutcome`、全局并发守卫 `IsGlobalRunActive`、跳过不写历史、Conflict 写历史不 Touch |
| `src\GasM.Core\Upload\UploadScheduler.cs` | 定时上传调度器（独立模块）：模式 A 每天 / 模式 B 间隔、防重叠、计划持久化与重启恢复、**shadow 修复**（§2） |
| `tests\GasM.Tests\Tests\UploadServiceTests.cs` | 上传服务测试（真实 git 夹具） |
| `tests\GasM.Tests\Tests\UploadSchedulerTests.cs` | 调度器测试（虚拟时钟 + 真实计时），含 shadow 不变量守护测试 |
| `tests\GasM.Tests\Tests\UploadPolicyMigrationTests.cs` | v2 迁移（auto_push 1→0）测试 |

### 1.2 修改

| 文件 | 说明 |
|---|---|
| `src\GasM.Core\Data\Database.cs` | Migrate v2：`auto_push` 1→0 迁移 + `upload.policy.migrated.v2` 记录 |
| `src\GasM.Core\Models\HistoryEvent.cs` | 新增 `ManualUpload`/`ScheduledUpload` 历史类型；Conflict 写历史 |
| `src\GasM.Core\Data\RepoRepository.cs` | 仓库仓储配套调整 |
| `src\GasM.Core\App\EngineHost.cs` | Settings/History/Repos/DatabasePath 公开，供上传模块与 UI 接线 |
| `src\GasM.App\MainWindow.xaml` / `.xaml.cs` | 工作台上传卡 + 设置页上传卡 + 仓库行「上传」按钮 + `RefreshUploadSettingsCard` + `_dashboardTimer` 15s |
| `src\GasM.App\AddRepoDialog.xaml` / `.cs` | AutoPush 复选框默认 False |
| `src\GasM.App\App.xaml.cs` | 引擎启动顺序 + 迁移通知（`upload.policy.migrated.v2` ack） |
| `src\GasM.App\HistoryRow.cs` | 历史行渲染扩展 |
| `tests\GasM.Tests\Tests\DatabaseTests.cs` | 迁移配套测试 |

### 1.3 本轮（shadow 修复）改动文件

- `src\GasM.Core\Upload\UploadScheduler.cs`（修复，见 §2）
- `tests\GasM.Tests\Tests\UploadSchedulerTests.cs`（新增不变量测试 `Interval_NextRunIsTriggerTimePlusInterval_NoShadowTrigger`）

> 前轮已含 `RefreshUploadSettingsCard` 修复（设置卡「下次触发/上次定时」实时刷新）。

---

## 2. shadow 触发缺陷报告（本轮核心）

### 2.1 缺陷现象（真实运行实证）

定时上传「固定间隔」模式下，**每个间隔周期多触发一次**，且触发时刻逐分钟漂移。interval=1 分钟时的日志实证：

```
13:40:53 / 13:40:54   （成对）
13:41:54 / 13:41:55   （成对，+1s 漂移）
13:42:55 / 13:42:56   （成对，+1s 漂移）
```

### 2.2 根因

旧版 `ComputeIntervalNext` 以 **上次完成时刻**（持久化的 `last_run_at`）为锚点：`next = last_run_at + 间隔`。
当一次运行耗时 > 0 时，`last_run_at` 已晚于本次触发时刻约一个运行时长，于是 `锚点 + 间隔` 必然落在 **本次触发时刻之后约一个运行时长** 处——定时器先在该时刻触发一次（正常周期），随后又被重排到「本次触发 + 间隔」再次触发，形成 shadow 触发，并造成逐周期 +1s（= 运行时长）漂移。

### 2.3 修复（`UploadScheduler.cs`）

- 新增字段 `_lastTriggerAt`（本进程最近一次实际触发时刻）。
- `RunAsync` 第 1 步在锁内先记录 `_lastTriggerAt = _now()`，再 `RescheduleNextLocked()`。
- `ComputeIntervalNext` 锚点改为 **max(`last_run_at`, `_lastTriggerAt`)**：
  - 二者皆 null → `now + 间隔`；
  - 仅一侧存在 → 取该侧；
  - 锚点 + 间隔 ≤ now（过期，如重启后）→ `now + 间隔`（不立即触发，保留原「过期重算」语义）。
- 重启后 `_lastTriggerAt` 为 null，锚点回退为持久化的 `last_run_at`，**保留「从原周期恢复 / 过期重算」语义**。
- 类注释与 `ComputeIntervalNext` 文档注释已同步更新（注明缺陷实证日期与原理）。

关键代码（`UploadScheduler.cs:200-211`）：

```csharp
private DateTime ComputeIntervalNext(DateTime now)
{
    int minutes = ReadIntervalMinutes();
    DateTime? lastRun = Db.ParseDt(SafeGet("upload.scheduled.last_run_at"));
    DateTime? trigger = _lastTriggerAt;
    DateTime? anchor = lastRun == null ? trigger
        : trigger == null ? lastRun
        : lastRun.Value >= trigger.Value ? lastRun : trigger;
    if (anchor == null) return now.AddMinutes(minutes);
    DateTime next = anchor.Value.AddMinutes(minutes);
    return next <= now ? now.AddMinutes(minutes) : next;
}
```

### 2.4 单元测试

新增不变量测试（`UploadSchedulerTests.cs`）：

- `Interval_NextRunIsTriggerTimePlusInterval_NoShadowTrigger`：触发后断言 `NextRun == 触发时刻 + 间隔`（而非「完成时刻 + 间隔」）。**PASS（3702 ms）**。
- 配套：`Interval_FiresEveryInterval_RecordsLastRun`（PASS 4899 ms）、`Interval_StaleAnchorAfterRestart_RestartsFromNowPlusInterval`（PASS 3768 ms）、`Overlap_PreviousRunStillActive_SkipsThisTrigger`（PASS 2450 ms）。

> 说明：虚拟时钟下运行期间不前进，无法复现真实「运行耗时差」，故该测试守护的是 **不变量**（下次触发 = 触发时刻 + 间隔）；shadow 消除的最终证据为真实运行观察（§2.5）。

### 2.5 真实运行复验（修复后，第 4 级证据）

应用经 cua 于 13:55:14 重启，interval=1，恢复日志：

```
13:55:14.845  定时上传调度器已启动  {enabled:true, mode:interval, intervalMinutes:1, nextRun:13:56:14.845}
```
（锚点 13:42:56 已过期 → nextRun = now + 1min ✓，重启恢复语义正确。）

**修复后触发记录（interval=1，每周期单次、严格 60s、无 shadow、无漂移）：**

```
13:56:15  定时上传完成（跳过：无待推提交）
13:57:15  定时上传完成
13:58:15  定时上传完成
13:59:15  定时上传完成
```

对比修复前（13:40–13:42）：成对触发 + 每分钟 +1s 漂移 → **修复后完全消除**。

---

## 3. 真实运行逐项验证结论（第 4 级证据）

| # | 验收项 | 结论 | 证据 |
|---|---|---|---|
| ① | v2 迁移（auto_push 1→0） | **通过** | DB `upload.policy.migrated.v2 = …\|affected=1`；仓库行 `auto_push=0`；ack 已写 |
| ② | 一键上传成功 | **通过** | 历史 ManualUpload 成功行；日志推送 origin/main |
| ③ | 无待推手动跳过 | **通过** | 跳过仅记 JSONL，不写历史 |
| ④ | 单仓库上传 | **通过** | 仓库行「上传」按钮触发成功 |
| ⑤ | 远程领先阻止（Conflict） | **通过** | 历史 Conflict 行「远程有新提交…本地提交已保留」；无 force/pull/reset；夹具 remote ref 已由 harness 清理 |
| ⑥ | 定时成功 | **通过** | 13:39:53 推送 2 提交（历史 ScheduledUpload 行） |
| ⑦ | 定时跳过（无待推） | **通过** | `SkippedNoCommits` 不写历史（历史计数保持） |
| ⑧ | 设置卡修复（下次触发/上次定时实时刷新） | **通过** | 树文本「下次触发：12-19 14:09:16」「上次定时…14:07:16」 |
| ⑨ | 重启恢复计划 | **通过** | 13:55:14 启动日志恢复 interval 计划；锚点过期重算正确 |
| ⑩ | shadow 修复复验 | **通过** | §2.5（每分钟单次、60s、无漂移） |
| ⑪ | 改计划立即重算 | **通过** | 设置页 interval 1→2 保存 → 日志「上传计划已更新 nextRun=14:01:15」；旧 14:00:15 触发被取消；新节奏 14:01:16→14:03:16 严格 2min 单次无 shadow |
| ⑫ | 防重叠 | **通过（单测）** | `Overlap_PreviousRunStillActive_SkipsThisTrigger` PASS；真实环境上传耗时秒级，难以构造重叠，以单测为证 |
| ⑬ | 禁用调度（清理） | **通过** | 14:08:40「上传计划已更新 enabled=false nextRun=null」；14:09:16 未触发（定时器正确销毁） |
| ⑭ | 托盘图标 | **未验证（环境限制）** | 见 §7.4 |

---

## 4. 设计决策（已定）

1. **AutoPush 迁移**：引擎不改（`SyncPlanner` 仍响应每仓库 `auto_push`）；v2 迁移把全局 `auto_push` 1→0，`AddRepoDialog` 默认 False；仓库行复选框保留为 **每仓库旧版选项**。
2. **定时上传只推已有提交**，不自动提交未提交文件；无待推跳过（仅 JSONL，不写历史）。
3. **只 push**：不 pull / force / reset / clean；远程领先 → 阻止并提示；失败保留本地提交；单仓库失败不中断其他；同仓库防并发；成功后重算领先数。
4. **调度依赖程序运行中**（含托盘最小化）；退出后不执行，不做任何宣传。
5. **错过不补执行**：睡眠/关机错过时刻 → 顺延到下一个未来时刻；延迟触发迟到执行一次后进入下一周期，绝不排队多个。

---

## 5. 自动化测试证据（第 3 级）

### 5.1 结果

测试命令（真实运行，exit code = 失败数）：

```powershell
$env:TEMP='F:\GitAutoSyncManager\screenshots\wtemp'; $env:TMP=$env:TEMP;
& F:\GitAutoSyncManager\tests\GasM.Tests\bin\Release\net10.0\GasM.Tests.exe
```

- **shadow 修复后全套：总计 150，通过 141，失败 9，耗时 140.8s，EXIT=9**
  - 证据文件：`screenshots\test-run-workspace-temp.txt`
- 旧基线：workspace-write 123/149（26 环境性）、elevated 140/149；**149 项全部至少通过一次，零回归**。

### 5.2 9 项失败归因（均为环境性，非代码回归）

| 失败项 | 归因 |
|---|---|
| `AutostartHiveFixTests` ×7 + `AutostartRegistryTests` ×1 | 注册表平台兼容性（CA1416 同源），与基线一致的环境性失败 |
| `AddRepo_NonGitDirectory_ThrowsArgumentException` ×1 | **环境副作用**：测试夹具目录 `wtemp` 位于 git 仓库（`F:\GitAutoSyncManager`）内，`GitRepo.IsRepoAsync` 用 `git rev-parse --git-dir` 向上找到 `.git`，普通目录被判定「位于工作树」→ AddRepo 不抛异常。基线正常环境 PASS（81ms）。工作区即 git 仓库，无法在工作区内修复 |

### 5.3 调度器关键测试（全部 PASS）

```
PASS  UploadSchedulerTests.Interval_FiresEveryInterval_RecordsLastRun (4899 ms)
PASS  UploadSchedulerTests.Interval_NextRunIsTriggerTimePlusInterval_NoShadowTrigger (3702 ms)
PASS  UploadSchedulerTests.Interval_StaleAnchorAfterRestart_RestartsFromNowPlusInterval (3768 ms)
PASS  UploadSchedulerTests.Overlap_PreviousRunStillActive_SkipsThisTrigger (2450 ms)
```

UploadServiceTests 全部 PASS（真实 git，~4s/个）。

---

## 6. 构建证据（第 1/2 级）

- **sln 级构建失败**：基线即如此（非本轮引入）。
- **逐项目 Release 构建 ✓**：`GasM.Core`、`GasM.App`、`GasM.Tests` 分别构建成功。
- `GasM.App` Release：**0 警告 0 错误**；产物 `src\GasM.App\bin\Release\net10.0-windows\GasM.App.exe`。
- `GasM.Tests` 干净重建有 **10 个既有 CA1416 警告**（`AutostartHiveFixTests.cs` 注册表平台兼容性，与本轮改动无关；仅增量/干净重建时显示）。

---

## 7. 环境限制与副作用说明

### 7.1 测试 exe 文件写入受限

pwsh 启动的 `GasM.Tests.exe`（未签名 .NET）只能写 `F:\GitAutoSyncManager` 工作区内（`C:\Users Temp`、`F:\GasMTestTemp` 均 UnauthorizedAccessException）；cmd/pwsh 子进程不受限；机制不明（无可见 AV、无 deny ACE）。
**对策**：`$env:TEMP='F:\GitAutoSyncManager\screenshots\wtemp'`（工作区内目录）。

### 7.2 wtemp 副作用

`wtemp` 位于 git 仓库内 → `AddRepo_NonGitDirectory` 测试失败（见 §5.2）。属环境限制，非代码缺陷。

### 7.3 GUI 启动方式

`Start-Process` 启动 GUI 挂起 → 必须经 cua `getApp("<绝对 exe 路径>")` 隐式启动。

### 7.4 托盘图标（未验证 — 环境限制）

日志证据（`gasM-20261219.log`）：

```
13:55:45 / 13:56:00 / … / 14:00:30（重试 #21）
ERROR  shell 拒绝托盘图标注册（Shell_NotifyIcon NIM_ADD 返回 FALSE）
       {lastError:5, shellTrayWnd:"0x30364", explorerProcessRunning:false, …}
```

注：`explorer.exe` 实际自 09:45 起在运行（2 个进程），但应用内会话感知检测报 `explorerProcessRunning:false`，且 NIM_ADD 持续被拒（lastError=5，访问拒绝）——属当前非交互式/多会话环境限制。**未在此环境重启 Explorer**（遵循约束）。托盘功能代码路径存在，但本环境无法完成真实注册验证。

### 7.5 截图（模型图像输入限制）

当前模型 `qwen4-35b-a3b-ud-iq3_xxs` 不声明图像输入：cua `getScreenshot` 与 `read_image` 均被拒（`MODEL_DOES_NOT_SUPPORT_IMAGES`）。

- 基线 5 张截图（前轮、具图像能力的模型配置下捕获）已存于 `screenshots\baseline_*.png`。
- 「after」3 张经 **PrintWindow 回退路径** 捕获（仅捕获本任务授权窗口 `GasM.App`，非全屏），文件已存但 **我无法自行核验像素内容**；UI 状态以无障碍树文本为证（§3 ⑧⑪、设置卡/历史页树文本）。请用户/技术负责人复核：
  - `screenshots\after_dashboard.png`（工作台上传完成态，42 KB，采样 92 色）
  - `screenshots\after_settings.png`（设置页定时启用态 interval=2，46 KB，96 色）
  - `screenshots\after_history.png`（历史页含 ScheduledUpload/ManualUpload/Conflict 行，54 KB，86 色）
- 捕获脚本：`screenshots\capture_window.ps1`。

---

## 8. 最终状态

### 8.1 夹具仓库（`E:\DSH日常工作区\GasMVerify\work`）

- HEAD = `5f236eb`（fixture: commit for scheduled upload test），工作区干净。
- remote `origin` → `..\remote.git`；`origin/main...HEAD` ahead/behind = **0/0**（同步）。
- 仓库行：`auto_commit=1`，**`auto_push=0`**（v2 迁移生效），`enabled=1`，`state=Watching`。

### 8.2 数据库（`%LOCALAPPDATA%\GasM\gasM.db`，WAL）

- 历史总数 33：`ManualUpload=2`、`ScheduledUpload=1`、`Conflict=1`（与验证事件一一对应）；第 33 行为 13:55:14 重启的 `Info`「开始监控仓库」（良性）。
- 上传相关 settings：`upload.policy.migrated.v2=…|affected=1`、`.ack` 已写、`upload.last.trigger=scheduled`、`upload.scheduled.enabled=false`（清理后）、`mode=interval`、`interval_minutes=2`。

### 8.3 应用与调度

- 应用实例运行中（cua 启动，窗口 7603468）。
- **定时上传已禁用**（清理测试脚手架；14:08:40 `enabled=false nextRun=null`，14:09:16 未触发确认定时器销毁）。如需重新启用，设置页勾选「启用定时上传」→ 保存即可。

### 8.4 源码

- 全部改动 **未提交**（`git status` 见 §1）；提交与否由用户决定。

---

## 9. 证据文件索引（`F:\GitAutoSyncManager\screenshots\`）

| 文件 | 内容 |
|---|---|
| `test-run-workspace-temp.txt` | shadow 修复后全套测试（150/141/9，EXIT=9） |
| `test-run-workspace-write.txt` / `test-run-after-shadow-fix.txt` | 旧基线 / 缺陷证据（95 败版，未设 TEMP） |
| `baseline_dashboard.png` 等 5 张 | 基线截图（前轮） |
| `after_dashboard.png` / `after_settings.png` / `after_history.png` | after 截图（PrintWindow 回退，待用户复核） |
| `gasM-snapshot.db(+wal/shm)` | DB 快照（WAL 三文件） |
| `db_check.py` / `db_query.py` / `db_tables.py` / `db_final_state.py` / `db_lastrows.py` | DB 查询脚本 |
| `capture_window.ps1` | PrintWindow 窗口捕获脚本 |
| `wtemp\` | 测试 TEMP 对策目录 |

应用日志：`C:\Users\Administrator\AppData\Local\GasM\logs\gasM-20261219.log`（JSONL，+08:00）。

---

*报告完。所有结论基于真实命令输出与日志/DB/树文本证据；未以 Mock 冒充真实运行；环境限制项已明确标注。*
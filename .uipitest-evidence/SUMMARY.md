# GasM 托盘图标 UIPI 对照实验 — 最终证据与结论

日期：2026-12-19（Asia/Shanghai）
模式：GHOST Dev Mode，只读诊断（未修改任何源码，未更换托盘库，未提交/推送/重置）

> 脱敏说明：`<WORKSPACE>`=仓库工作区根目录；`<USERPROFILE>`=当前用户配置目录；`<LOCALDIR>`=工作区外的本地测试目录；`<user>`=本机用户名；`<pid>`=进程号（均已泛化）。完整性级别（S-1-16-*）、错误码、托盘注册结果、对照实验结构与 exe SHA256 等关键证据原样保留。

## 一、结论

**UIPI 线索：成立。**（受控对照实验确证）

托盘注册失败的直接机制是完整性级别（IL）不匹配：GasM 以 Low IL 运行时，向 High IL 的 explorer（Shell_TrayWnd）发送 Shell_NotifyIcon 消息被 UIPI 拦截，返回 FALSE 且 GetLastError=5（ERROR_ACCESS_DENIED）。当 GasM 以 High IL 运行时，同一操作注册成功。

## 二、环境事实（实测）

- 用户：<user>；会话：Session 1（活动控制台）；提升会话。
- explorer：IL = High（S-1-16-12288）。
- 安全软件：火绒 Huorong 在运行（HipsDaemon、HipsTray、PopBlock）。
- C: 与 F: 均为本地 NTFS 磁盘（DriveType=3），F: 非网络/可移动盘。
- GasM.App.exe 无 MOTW（无 Zone.Identifier 流），输出目录无自定义 .manifest，csproj 无 ApplicationManifest/ExecutionLevel 设置。

## 三、受控对照（关键证据）

同一可执行文件，SHA256 完全一致：
`F8F2C260CD6E97298BB49D33642CEAAD1D72697BDC02EA981AABE20949D829CC`
同一用户、同一会话、同一启动方式（cmd start）。唯一变量 = exe 所在位置。

| 运行 | 路径 | IL | Shell_NotifyIcon(NIM_ADD) | 托盘结果 |
|---|---|---|---|---|
| Run A / A2 | <WORKSPACE>\src\GasM.App\bin\Release\net10.0-windows | **Low** (S-1-16-4096) | FALSE, lastError=5 | 失败（周期重试均失败）|
| Run B | <USERPROFILE>\GasM_UIPI_RunB | **High** | 成功 | **注册成功** |
| Run C | <LOCALDIR>\GasM_UIPI_RunC | High | — | （F 盘根，工作区外）|
| Run D | <LOCALDIR>\GasM_UIPI_RunD\bin\Release | High | — | （含 bin\Release 段，但在仓库外）|
| Run E | <WORKSPACE>\GasM_UIPI_RunE | **Low** | — | （仓库内，但非 bin\Release）|

补充对照：
- 启动方式不影响 IL：cmd start 与 CreateProcess（UseShellExecute=false，直接继承 High 令牌）从工作区启动均为 Low。
- 工作区复验稳定：间隔多次启动，工作区内始终 Low、工作区外始终 High（并发成立，非瞬时状态）。

## 四、根因分析

1. **UIPI 机制确证**：Low IL 进程 → High IL 窗口的消息被 UIPI 拦截。error 5 + Shell_TrayWnd 存在（0x30364）+ explorer 在运行，唯一合理解释是 IL 不匹配；IL 对齐后注册成功。
2. **Low IL 的根因是"工作区沙箱"**：只要 exe 位于 `<WORKSPACE>`（DSH 工作区）内，即被压到 Low IL；移到工作区外（F 盘根、C 盘用户目录）即恢复 High。
   - 与 `bin\Release` 路径段无关（Run D 在仓库外含 bin\Release → High）。
   - 与 exe 字节无关（Run B 与 Run A 哈希一致）。
   - 与启动方式无关。
3. **explorerProcessRunning=false 是沙箱副作用**：GasM 在工作区内看不到 explorer 进程（进程视野受限），并非 TrayIcon.cs:176 的代码缺陷（该逻辑本身正确）。
4. **工作区沙箱的确切施加者未直接证实**：现象与"DSH 工作区被限定为 Low IL"一致，但也可能是安全软件的路径规则；本次仅确证"工作区内→Low、外→High"这一边界，未定位到具体施加组件。

## 五、最小修复建议

- **直接原因**：IL 不匹配（GasM Low vs explorer High）导致 Shell_NotifyIcon 被 UIPI 拒绝。
- **GasM 托盘代码无缺陷**：IL 对齐时托盘注册成功，无需修改源码或更换托盘库。
- **最小修复（环境性）**：让 GasM 在与 explorer 相同的 IL 下运行——即**将 GasM 发布/部署到工作区之外的正常位置运行**（常规安装/发布目录），托盘即可正常注册。
- **若必须在工作区内运行**：UIPI 从根本上阻止 Low IL 进程向 High IL explorer 注册托盘图标，**无纯代码修复**；需解除该工作区的 Low IL 沙箱（或加白名单），使 GasM 提升到与 explorer 一致的 IL。

## 六、证据文件（保留于 <WORKSPACE>\.uipitest-evidence\）

- ILHelper.cs（IL 读取工具）、setup.json（测试路径）
- runA_evidence.txt、runA_newlog.txt（Run A，工作区，cmd start）
- runA2_createprocess_newlog.txt（CreateProcess 对照）
- runB_newlog.txt（Run B，用户目录，注册成功）
- runC_evidence.txt（F 盘根 + 工作区复验 + 盘符信息）
- runDE_evidence.txt（RunD/RunE 判别）
- 本汇总 SUMMARY.md

保留的测试路径：
- <USERPROFILE>\GasM_UIPI_RunB
- <LOCALDIR>\GasM_UIPI_RunC
- <LOCALDIR>\GasM_UIPI_RunD
- <WORKSPACE>\GasM_UIPI_RunE

## 七、局限与验收声明

- 工作区 Low IL 沙箱的确切施加者（DSH harness vs 安全软件路径规则）未直接证实。
- 本结论为 Agent 诊断结论，非独立验收；依 GHOST 规范，独立验收归技术负责人（ChatGPT）。
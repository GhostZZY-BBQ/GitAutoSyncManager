# Git Auto Sync Manager（GasM）

一个简单实用的 Windows Git 多仓库管理工具，帮助你集中管理本地仓库，减少重复的提交和推送操作。

GasM 适合同时维护多个 Git 项目、希望通过图形界面完成日常同步的用户。它不替代 Git，也不负责自动解决复杂的分支和合并冲突。

## 主要功能

- **多仓库管理**：在一个窗口中添加和管理多个本地 Git 仓库。
- **一键上传**：统一检查仓库变化，按条件自动提交并推送。
- **文件变更与选择性上传**：查看仓库工作区的全部未提交变更；勾选文件后仅提交并推送选中文件，未选中的变更保持原样。
- **自动扫描上传**：按设定间隔检查已启用的仓库，有符合条件的变化时自动提交和推送。
- **自动提交说明**：自动生成非空 Commit Message，生成失败时使用默认摘要。
- **Gitignore 规则优化**：检查项目的 `.gitignore` 规则，预览优化建议，并在确认后安全应用。
- **安全保护**：提交前检查疑似密钥；推送前检查远程状态，远程分支领先时停止推送。
- **同步记录**：查看上传历史、运行日志和仓库状态。
- **系统托盘**：最小化时隐藏到系统托盘并在后台继续运行；双击托盘图标可恢复窗口。
- **端口检测**：查看本机 TCP/UDP 监听端口及可识别的所属进程。
- **应用内更新**：检查新版本并通过 ZIP 便携包更新，更新异常时尝试恢复旧版本。

## 下载与运行

GasM 正式发行版采用 **ZIP 便携版**，不提供 EXE/MSI 安装程序。

1. 前往 [GitHub Releases](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases) 下载最新 ZIP。
2. 解压到任意目录。
3. 运行 `GasM.App.exe`。

运行要求：

- Windows 桌面系统
- .NET 10 Desktop Runtime
- 本机已安装 Git，并配置好远程仓库所需的认证方式（例如 SSH 或 Git Credential Manager）

## 从源码运行

```powershell
git clone https://github.com/GhostZZY-BBQ/GitAutoSyncManager.git
cd GitAutoSyncManager
dotnet run --project src/GasM.App/GasM.App.csproj
```

构建 Release：

```powershell
dotnet build src/GasM.App/GasM.App.csproj -c Release
```

## 使用说明

1. 在「仓库管理」中添加已有的本地 Git 仓库。
2. 需要同步时，使用「一键上传」；也可以在设置中启用「自动扫描上传」并设置扫描间隔。
3. 需要只同步部分文件时，使用「文件变更」查看未提交变更，勾选文件后点击「上传选中文件」；未勾选的变更不会被提交或推送。
4. 在「同步历史」和「运行日志」中查看执行结果。
5. 使用 Gitignore 优化功能检查规则，先查看扫描结果与建议，再确认是否应用。

自动扫描只在 GasM 运行期间生效。点击窗口右上角的关闭按钮（X）会完全退出程序；点击最小化按钮（—）会将程序隐藏到系统托盘，后台任务继续运行。双击托盘图标可恢复主窗口；也可以通过托盘菜单退出程序。

## 安全与限制

- GasM 不执行 `git pull`、强制推送、`reset` 或 `clean`。
- 检测到远程分支领先时会停止推送，不会擅自覆盖远程历史。
- 用户暂存区已有内容时，自动提交会让路，不会擅自混入用户已暂存的文件。
- 选择性上传使用隔离索引提交：只提交勾选的文件，不影响你的暂存区与未勾选变更；检测到疑似密钥时会阻止提交。
- 疑似密钥检查不能保证发现所有敏感信息；上传前仍应检查仓库内容，避免提交密码、Token、私钥等文件。
- Gitignore 优化会先展示检查结果和建议，需由用户确认后才应用规则。
- GasM 不会自动解决合并冲突。遇到远程新提交时，需要先使用 Git 工具处理冲突，再重新上传。
- 端口检测为只读操作，不会结束进程或擅自释放端口。
- 仓库路径、设置、同步历史和日志保存在本机；Git 认证由本机 Git 凭据配置处理。

## 反馈与问题

- [报告问题或提交建议](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/issues)
- [下载发行版](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases)

## License

当前仓库尚未提供 LICENSE 文件。在许可证正式明确前，请不要默认代码可以自由再分发。

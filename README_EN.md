# Git Auto Sync Manager (GasM)

A simple Windows desktop app for managing multiple local Git repositories and reducing repetitive commit and push tasks.

GasM is designed for users who maintain several Git projects and prefer a graphical interface for everyday syncing. It complements Git; it does not replace Git or automatically resolve complex branch and merge conflicts.

## Features

- **Multiple repository management** — Manage several local Git repositories in one window.
- **One-click upload** — Check repository changes and commit and push eligible updates through one workflow.
- **File changes and selective upload** — View all uncommitted changes in a repository's working tree; after selecting files, commit and push only the selected files, leaving unselected changes untouched.
- **Scheduled scanning and upload** — Scan enabled repositories at a configured interval and upload eligible changes automatically.
- **Automatic commit messages** — Generate a non-empty commit message, with a fallback summary if generation fails.
- **Gitignore optimization** — Check a project's `.gitignore` rules, preview suggested improvements, and apply them safely after confirmation.
- **Safety checks** — Check candidate files for suspected secrets and check remote state before pushing. A remote branch that is ahead blocks the push.
- **Sync history and logs** — Review upload results, repository status and runtime logs.
- **System tray** — Minimize the app to the system tray while it continues running in the background; double-click the tray icon to restore the window.
- **Port inspection** — View local TCP/UDP listening ports and owning processes when available.
- **In-app updates** — Check for new versions and update with ZIP portable packages, with an attempt to restore the previous version if an update fails.

## Download and run

Official releases are distributed as **ZIP portable packages**. No EXE/MSI installer is provided.

1. Download the latest ZIP from [GitHub Releases](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases).
2. Extract it to a folder.
3. Run `GasM.App.exe`.

Requirements:

- Windows desktop environment
- .NET 10 Desktop Runtime
- Git installed locally, with authentication configured for your remote repositories (for example, SSH or Git Credential Manager)

## Run from source

```powershell
git clone https://github.com/GhostZZY-BBQ/GitAutoSyncManager.git
cd GitAutoSyncManager
dotnet run --project src/GasM.App/GasM.App.csproj
```

Build a Release version:

```powershell
dotnet build src/GasM.App/GasM.App.csproj -c Release
```

## Basic usage

1. Add existing local Git repositories in **Repository Management**.
2. Use **One-click Upload** when needed, or enable **Scheduled Scanning and Upload** in Settings and choose an interval.
3. To sync only some files, open **File Changes**, review uncommitted changes, select files and click **Upload Selected Files**; unselected changes are not committed or pushed.
4. Review results in **Sync History** and **Runtime Logs**.
5. Use Gitignore optimization to review the scan results and suggested rules, then confirm whether to apply them.

Scheduled scanning runs only while GasM is running. Clicking the window's close button (X) exits the application completely. Clicking the minimize button (—) hides it in the system tray while background tasks continue. Double-click the tray icon to restore the main window, or use the tray menu to exit.

## Safety and limitations

- GasM does not run `git pull`, force-push, `reset` or `clean`.
- A remote branch that is ahead blocks the push; GasM does not overwrite remote history.
- If the user's staging area already contains staged changes, automatic committing yields and does not include those staged files.
- Selective upload uses an isolated index commit: only the selected files are committed, without touching your staging area or unselected changes; suspected secrets block the commit.
- Secret detection cannot identify every possible sensitive value. Review repository contents and avoid committing passwords, tokens or private keys.
- Gitignore optimization displays its findings and suggestions first; rules are applied only after user confirmation.
- GasM does not resolve merge conflicts automatically. Use Git tools to resolve remote changes before uploading again.
- Port inspection is read-only and does not terminate processes or attempt to free ports.
- Repository paths, settings, sync history and logs are stored locally. Git authentication is handled by the local Git credential configuration.

## Feedback and issues

- [Report a bug or suggest an improvement](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/issues)
- [Download releases](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases)

## License

This repository does not currently include a LICENSE file. Do not assume that the code may be freely redistributed until a license is explicitly provided.

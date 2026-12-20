# Git Auto Sync Manager

<p align="center">
  <strong>Make everyday Git repository syncing simpler.</strong><br>
  A lightweight Windows desktop application for managing local Git repositories and automating routine uploads.
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <a href="#features">Features</a> · <a href="#getting-started">Getting started</a> · <a href="#how-to-use">How to use</a> · <a href="#safety-and-known-limitations">Safety & limitations</a>
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows-2566d4?style=flat-square">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10-512bd4?style=flat-square">
  <img alt="Language" src="https://img.shields.io/badge/language-C%23-239120?style=flat-square">
  <img alt="UI" src="https://img.shields.io/badge/UI-WPF-6b4fbb?style=flat-square">
</p>

**Git Auto Sync Manager (GasM)** helps you manage multiple local Git repositories from one Windows application. You can upload them with one click, or configure a recurring scan interval so the application checks enabled repositories and automatically commits and pushes eligible changes.

The goal is practical: reduce repetitive Git operations and the chance of forgetting to push changes. GasM is not a replacement for Git, and it does not attempt to solve every branch or merge workflow for you.

## Who is it for?

| If you… | GasM can help by… |
| :--- | :--- |
| Maintain several GitHub projects | Managing multiple local repositories in one window |
| Often forget to commit or push | Scanning enabled repositories on a schedule and uploading eligible changes |
| Prefer a graphical interface over Git commands | Providing repository management, status, upload history and logs |
| Want to avoid repetitive operations | Running the same upload workflow across enabled repositories with one action |
| Need to understand why a sync failed | Showing repository state, upload history and runtime logs |
| Have local development port conflicts | Inspecting TCP/UDP listening ports and, when available, their owning processes |

If you maintain only one repository, prefer the command line, or need advanced branching and team workflows, Git itself or a dedicated Git client may be a better fit.

## Features

| Feature | What it does | Why it may help |
| :--- | :--- | :--- |
| **Multiple repository management** | Add local Git repositories and view their state, path, last sync time and unpushed commit count | Keep projects organized in one place |
| **One-click upload** | Run the unified upload workflow for all enabled repositories | Handle routine uploads without visiting each repository |
| **Scheduled scanning and upload** | Scan enabled repositories at a fixed interval; automatically commit and push eligible changes | Reduce the chance of forgetting to upload |
| **Automatic commit messages** | Generate a non-empty commit message automatically, with a fallback summary if generation fails | No need to type a message for every automated commit |
| **Pre-commit safety scan** | Scan candidate files for suspected secrets; block automated commit and push if a risk is found or scanning cannot complete | Reduce accidental exposure of obvious credentials |
| **Remote-state check** | Fetch remote state before pushing and stop if the remote branch is ahead | Avoid overwriting remote history with a force push |
| **Sync history and runtime logs** | Review upload results, failures and application events | Make troubleshooting easier |
| **System tray** | Hide the main window to the tray, restore it later or exit from the tray menu | Keep the application available without occupying the desktop |
| **In-app updates** | Check GitHub Releases, download and verify ZIP portable packages, back up the current version and wait for startup health confirmation; roll back automatically on startup failure | Make updating more controlled and reduce the risk of an unusable version after a failed startup |
| **Port inspection** | Read local TCP/UDP listeners and show process details when available | Help diagnose local port conflicts |

> One-click upload and scheduled scanning use the same upload pipeline. A scan with no eligible changes does not create an empty commit.

## Getting started

### Requirements

- Windows desktop environment (the application uses WPF).
- .NET 10 Desktop Runtime. The .NET 10 SDK is required to build or run from source.
- Git installed locally and available to the application's process.
- Git authentication configured locally (for example, Git Credential Manager or SSH) for pushing to GitHub or another remote Git service.

### Run from source

    git clone https://github.com/GhostZZY-BBQ/GitAutoSyncManager.git
    cd GitAutoSyncManager
    dotnet run --project src/GasM.App/GasM.App.csproj

Build a Release version:

    dotnet build src/GasM.App/GasM.App.csproj -c Release

> Official releases are ZIP portable packages only. Download the ZIP from [GitHub Releases](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases), extract it to any directory and run `GasM.App.exe`; no installation is required. The .NET 10 Desktop Runtime and local Git are still required.

## How to use

### 1. Add a repository

1. Open the application and go to **Repository Management**.
2. Select **Add Repository** and choose an existing local Git repository folder.
3. Enter an optional display name. If left blank, the folder name is used.
4. The repository will appear in the list with its current state.

GasM adds existing local repositories. It does not create a GitHub remote repository or configure the first push for you.

### 2. Run a one-click upload

Use **One-click Upload** from the dashboard. The application processes all enabled repositories:

1. Check working-tree changes and pending local commits.
2. Run the safety scan for files eligible for automatic commits.
3. Generate a commit message and create a commit when appropriate.
4. Fetch remote state and check for conditions that should block a push.
5. Push when the checks allow it.

A failure in one repository does not automatically stop processing the others. Review the results in history and logs.

### 3. Enable scheduled scanning

Open **Settings → Upload**:

1. Enable **Scheduled Scanning and Upload**.
2. Choose a scan interval (for example, 5, 10, 30 or 60 minutes).
3. Save the settings.

GasM scans all enabled repositories at the configured interval. Eligible changes are committed and pushed; repositories with no changes are skipped.

**The scheduler runs only while the application is running.** You can minimize the application to the system tray and leave it running. Once you fully exit the application, scheduled scans stop. No scans run while the computer is asleep or powered off.

### 4. Review sync results

- **Dashboard:** repository overview, upload progress and recent activity.
- **Sync History:** previous uploads, commits, conflicts and failures.
- **Runtime Logs:** detailed events that can help diagnose network, authentication or local Git issues.
- **Repository list:** current state, last sync time and unpushed commit count.

### 5. Inspect port usage

Open **Settings → Port Inspection**:

- Enter a port number to check TCP/UDP listeners.
- Use **Scan Common Ports** to inspect commonly used development-service ports.
- When Windows provides the information, the result includes the owning process name and PID.

Port inspection is read-only. It reports listeners; it does not terminate processes or attempt to free ports.

### 6. Check for application updates

Open **Settings → Check for Updates**:

- Check manually or enable periodic automatic checks.
- Official releases are ZIP portable packages only; in-app updates handle ZIP packages only.
- Downloaded packages are verified for file size (when supplied in release metadata), SHA-256 (when declared in the release notes) and ZIP structure integrity.
- Before installation, the current version is backed up; a helper waits for the old app to exit, swaps files and launches the new version.
- Only after required initialization, the tray attempt and showing the main window are complete does the new version write a ready health marker bound to this update's token, its PID and process start time. The helper confirms the update only when the marker identity matches.
- On a failed marker, early exit or health-confirmation timeout, the helper terminates the abnormal new process, restores the previous version from backup and relaunches it. If the helper exits unexpectedly, the watch/recovery flow takes over; if rollback itself fails, the backup and pending recovery state are preserved rather than reporting a false recovery.

## Safety and known limitations

GasM is designed to avoid destructive Git automation:

- **It does not run git pull, force-push, reset or clean.**
- **A remote branch that is ahead blocks the push.** Local commits are retained; remote history is not overwritten just to make an upload succeed.
- **Automatic commits yield when the user's staging area is already non-empty.** GasM does not mix staged user changes into its own automated commit.
- **Secret scanning fails closed.** If suspected credentials are found, or the scan cannot complete, the automated commit and push are blocked.
- **Failures do not delete local changes.** Network or authentication failures leave local files and any created local commits in place so you can investigate and retry.
- **GasM is not a merge-conflict resolver.** If the remote has new commits, use a Git client or Git commands to resolve the merge/rebase, then upload again.
- **Secret scanning is not a guarantee.** It detects some common credential patterns but cannot identify every possible secret. Avoid storing passwords, tokens or private keys in repository files.
- **Scheduled scanning requires the application to remain running.** GasM is not a Windows service and does not continue after the application exits.
- **Automatic update rollback depends on a usable backup and file system.** Startup failures, initialization failures, early exits or health-confirmation timeouts trigger automatic rollback and relaunch of the previous version. If rollback or relaunching the previous version itself fails, the backup, pending recovery state and error logs are preserved rather than reporting a false recovery; manual intervention may then be required.

Keep independent backups of important projects. An automated sync tool does not replace version control, remote backups or human review.

## Data and privacy

- Repository paths, application settings, sync history and runtime logs are stored in the local application data directory.
- Git network operations connect to the remote URLs configured for each repository. Authentication is handled by the local Git credential configuration.
- Update checks access this project's GitHub Releases.
- Port inspection reads local system listener information; it does not scan external targets.
- Do not add sensitive files to a repository. Review the repository contents and its .gitignore before enabling automatic uploads.

## Project status

GasM focuses on making common multi-repository management, scheduled scanning, commits and pushes easier to operate and easier to inspect. The project is still being refined; the actual behavior of a release is defined by the code and interface available in that version.

**The goal is not to make Git more complicated. It is to remove some repetitive work from everyday syncing.**

## Feedback and issues

- [Report a bug or suggest an improvement](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/issues)
- [Releases and updates](https://github.com/GhostZZY-BBQ/GitAutoSyncManager/releases)

## License

This repository does not currently include a LICENSE file. Do not assume that the code may be freely redistributed until a license is explicitly provided.

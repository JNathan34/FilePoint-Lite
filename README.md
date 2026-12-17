<p align="center">
  <img src="src/FilePoint.Windows/Assets/FilePoint.png" alt="FilePoint logo" width="84">
</p>

<h1 align="center">FilePoint Lite</h1>

<p align="center">
  Open your FilePoint folders and custom icons directly in Windows File Explorer.
</p>

<p align="center">
  <a href="https://github.com/JNathan34/FilePoint-Lite/releases/latest"><img src="https://img.shields.io/github/v/release/JNathan34/FilePoint-Lite?label=Download%20FilePoint&color=2563eb&style=for-the-badge" alt="Download the latest release"></a>
</p>

<p align="center">
  <a href="https://github.com/JNathan34/FilePoint-Server"><strong>FilePoint Server</strong></a> ·
  <a href="https://github.com/JNathan34/FilePoint-Server#configure-an-instance">Set up your server</a>
</p>

## Choose the right FilePoint app

| Icon | Product | Purpose |
| --- | --- | --- |
| <img src="https://raw.githubusercontent.com/JNathan34/FilePoint-Server/main/foldericons/assets/branding/FilePoint-Server.png" width="40" height="40" alt=""> | **[FilePoint Server](https://github.com/JNathan34/FilePoint-Server)** | Hosts and manages files on the server. |
| <img src="https://raw.githubusercontent.com/JNathan34/FilePoint-Server/main/foldericons/assets/branding/FilePoint-Web.png" width="40" height="40" alt=""> | **[FilePoint Web](https://github.com/JNathan34/FilePoint-Server#filepoint-web)** | Browser-based file management. |
| <img src="https://raw.githubusercontent.com/JNathan34/FilePoint-Server/main/foldericons/assets/branding/FilePoint-Lite.png" width="40" height="40" alt=""> | **[FilePoint Lite](https://github.com/JNathan34/FilePoint-Lite)** | Lightweight Windows File Explorer integration. |
| <img src="https://raw.githubusercontent.com/JNathan34/FilePoint-Server/main/foldericons/assets/branding/FilePoint-Desktop.png" width="40" height="40" alt=""> | **[FilePoint Desktop](https://github.com/JNathan34/FilePoint-Desktop)** | Full standalone File Explorer replacement. |

## Faster folder browsing

Explorer icon requests do not enumerate each child folder. Lite caches downloaded
and rendered icons on disk across app restarts, with a 64 MiB / 512-file limit.
Remote artwork is separated by server and signed-in session. Changed icon versions
fetch fresh artwork; unversioned artwork refreshes in the background after an hour.
On a folder's first visit, Lite reads icon and hidden-item metadata alongside the
listing. Later visits reuse that metadata while checking for changes in the
background. Refresh explicitly reloads the metadata.

Explorer tabs can read cached icons directly from a shared local file. Lite prepares
top-level custom icons in the background and reuses the same blue folder artwork
throughout the drive. If the local copy is missing, Explorer can still request the
icon through the mounted folder.

If a folder already contains a
`desktop.ini`, Lite shows that file as a hidden `desktop (server).ini` in the mounted
drive, adding a number if necessary. The original name and contents stay on the server.

If the server becomes unreachable, Lite shows **Offline** and retries automatically.
Recently viewed folders and cached artwork can remain visible in this session. The
listing may be out of date. Opening files, saving changes and visiting new folders
require a connection. When the connection returns, Lite refreshes the drive. If a
save fails, check **Open Unsaved Uploads** in the tray menu for a local copy.

## Install FilePoint Lite

| Your PC | Download |
| --- | --- |
| **Snapdragon X Elite** or another Windows 11 ARM64 PC | [**Download ARM64 Setup**](https://github.com/JNathan34/FilePoint-Lite/releases/latest/download/FilePoint-Setup-arm64.exe) |
| **Intel or AMD** PC running Windows 10 or 11 | [**Download x64 Setup**](https://github.com/JNathan34/FilePoint-Lite/releases/latest/download/FilePoint-Setup-x64.exe) |

1. Run Setup and select **Install**. Setup downloads the matching signed Dokan driver if Windows needs it.
2. Open FilePoint and enter your server URL, username, and password. FilePoint prompts for a verification code if your account requires one.
3. Select **Connect** to open your FilePoint drive in Explorer.

## A closer look

### FilePoint under This PC

[![The mounted FilePoint drive beside local drives in Windows File Explorer](docs/screenshots/filepoint-lite-drives.webp)](docs/screenshots/filepoint-lite-drives.webp)

### Custom folder icons

[![Course folders in Windows File Explorer with custom icons from FilePoint](docs/screenshots/filepoint-lite-folders.webp)](docs/screenshots/filepoint-lite-folders.webp)

## In File Explorer

- FilePoint appears in the Explorer sidebar and under **This PC**. It prefers **F:** and uses another available letter if Windows has already assigned it.
- Custom folder icons appear inside the drive. When the server provides capacity statistics, Explorer shows the total and free space for the drives your account can access.
- The **Connected devices** folder shows USB drives and phones that the FilePoint server has mounted and your account can access. Refresh the folder after connecting or disconnecting a device.
- The **Drives** folder groups the server's storage drives and **Backup**. These are virtual locations: grouping changes their Explorer paths, while their server paths and contents stay in place.
- **Recycle Bin** opens inside Explorer with original locations, deletion dates, sorting and multi-selection. Its controls restore selected items, restore all displayed items, empty the FilePoint bin, or permanently delete selected items. Permanent deletion asks for confirmation. The bin uses the connected account and stays separate from the Windows Recycle Bin.
- Files open on demand while you’re connected. On servers that enable Windows writes, Explorer can create, edit, copy, rename, and move files and folders in writable sources. Moves between sources run on the server. Your FilePoint account determines where you can write.
- Minimize FilePoint to keep it in the notification area. Double-click the tray icon to reopen it, or select **Quit FilePoint** to unmount the drive.
- If Windows drops the Explorer drive during sleep, FilePoint tries to restore it using your current connection when the PC wakes. It reuses the previous drive letter when available.

## Updates

FilePoint checks GitHub at startup and every six hours. In **Updates**, you can turn automatic checks off and see when the last successful check ran. Manual checks remain available. You can also select **Updates** in the tray menu or in the app’s **⋯** menu. It downloads the installer for your PC and verifies its SHA-256 digest before opening Setup. Choose **Update and restart** to install it and reopen FilePoint automatically. Available updates also appear on the main window. GitHub downloads and updates work without an account or token.

If you’re on version **1.3.0 or earlier**, quit FilePoint from the notification area and run the latest Setup once to switch to the public update feed.

[Release notes, checksums, and standalone MSIs](https://github.com/JNathan34/FilePoint-Lite/releases/latest)

<details>
<summary>Advanced sign-in and installation</summary>

Accounts using SSO or passkeys can select **Sign in with an API token** in FilePoint’s **⋯** menu. Create the token in your FilePoint web app with access to the required storage sources and permission to download files.

The desktop runtime is bundled. Standalone MSIs are available for managed installation when Dokan is already installed. FilePoint Setup is unsigned, and each release includes SHA-256 checksums.

</details>

## Build and release

On Windows with PowerShell 7 and the .NET 10 SDK:

```powershell
dotnet run --project tests -c Release
./installer/Build.ps1 -Architecture x64
./installer/Build.ps1 -Architecture arm64
```

Setup builds the native Shell extension with the SHA-256-pinned Zig 0.15.2 compiler, downloaded automatically on the first build. Runtime notices ship with the app. Install Dokan and build the matching Shell library (`./installer/BuildShell.ps1 -Architecture x64`) to run the native mount and Explorer checks with `dotnet run --project tests -c Release -- --native`. Build outputs are written to `artifacts/`.

To publish a release, set the three-part version in `src/FilePoint.Windows/FilePoint.Windows.csproj` and push the matching `vX.Y.Z` tag. GitHub Actions builds both installers, tests fresh installs on x64 and ARM64, tests an x64 upgrade, and publishes the assets in this repository.

The app uses [Dokan.NET](https://github.com/dokan-dev/dokan-dotnet) and [Material Symbols Outlined](https://github.com/google/material-design-icons/tree/master/variablefont). Content symbols use the same pinned filled web-font variant as FilePoint Desktop; the asset policy is recorded in `Assets/Content-icons.json`. Their license notices are bundled in `src/FilePoint.Windows/Assets/`.

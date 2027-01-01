# VibeStudio desktop preview

VibeStudio opens the VibeRails dashboard in a desktop window. You can run scripts and
Automations from Quick actions, use terminals and the Board, or inspect a project's
files and Git changes without installing VS Code.

On first launch, **Setup** checks the tools on this computer. Windows terminals need
PowerShell 7 or later. Install and sign into the AI CLI you want to use. Choose
**Open a project** to browse for a folder, create an empty folder or clone an HTTPS
GitHub repository. Choose a parent folder outside existing Git repositories. **Cancel clone**
stops Git and keeps the form open for another attempt. Private repositories need access through your existing Git credentials.
Open only projects you trust. Each window runs a normal root backend, including Automations.

**File → Open project** (Ctrl+Shift+O or Cmd+Shift+O) opens the picker again. Projects
open in separate windows. Opening the same folder brings its window forward. Home stays
available while you work. Closing a window stops its backend and asks before stopping
terminals that are starting, running or finishing. Cancel to keep working. If your session
expires, close and reopen the project. Studio uses the same VibeRails settings, databases and terminal history
as the browser and VS Code. Only display choices in the Studio profile survive a change of
port. Session cookies and tab credentials stay separate for each window.

The activity bar on the left belongs to VibeStudio. Choose **Explorer** to browse folders
and search Git files, **Source control** to compare changes, or **History** to read the
latest 50 commits. Select the active icon again to collapse the sidebar. Drag its divider
or focus it and use the arrow keys to resize. The folder icon at the bottom opens a project.

Files and diffs open in a read-only Monaco preview. Close the preview to return to the same
dashboard, including running terminals and unsaved edits. Browser and VS Code windows keep
the shared dashboard without the desktop activity bar or preview.

## Run from source

Use the current checkout with submodules, .NET 11 and Node 24. Build a matching backend
before launching. An older installed backend may lack owner tracking and project validation.
Run these commands from the repository root in PowerShell.

```powershell
dotnet build VibeRails/VibeRails.csproj
$env:VB_PATH = (Resolve-Path VibeRails/bin/Debug/net11.0/vb.exe).Path
npm --prefix vibestudio ci
npm --prefix vibestudio start
```

On Linux or macOS, use `export VB_PATH="$PWD/VibeRails/bin/Debug/net11.0/vb"` after building.
With no override the development launcher uses the standard user install. Installed Studio
always uses its own backend. You can pass an absolute project folder to the launcher.

Run `npm --prefix vibestudio test` for the runtime checks. On Windows,
`npm --prefix vibestudio run test:smoke` runs Electron with disposable backend fixtures.
The [UI test guide](../UITests/AGENTS.md) covers the shared renderer.

## Packages

| Target | Installer | Updates |
| --- | --- | --- |
| Windows 11 x64 | Per-user NSIS installer | Signed GitHub releases, installed on quit |
| Recent Debian or Ubuntu x64 | `.deb` | Install the newer package with apt |
| Recent macOS on Apple silicon | Signed `.dmg`, drag the app into Applications | Native Squirrel feed and signed `.zip` |

Use a native build machine for each target. From a clean checkout, install dependencies
as above and run `node vibestudio/build/prepare-git.mjs` once. Set `VB_PAYLOAD` to the
absolute directory produced by `dotnet publish` for that platform, including the Windows
runtime files from `deploy/prepare-windows-payload.ps1` on Windows. Then run
`npm --prefix vibestudio run package`. Local packages use version 0.0.0 with updates disabled.
Outputs and the downloaded Git tree are ignored by Git. The app prefers an installed Git.
The [bundled Git](build/GIT.md) is available to Studio and its children without changing
the user's PATH.

### Planned Windows installer transition

The current [Windows Setup](../deploy/installer/README.md) uses Inno Setup. Its Start menu
shortcut, optional desktop shortcut and **Open VibeRails** action after installation all
run `vb.exe --web` to open the dashboard in a browser.

We plan to replace that installer with VibeStudio’s per-user NSIS installer. Both shortcuts
and the post-install action will open VibeStudio directly. Users who prefer the browser
will still be able to run `vb --web`.

### Release configuration

The existing tag workflow builds the desktop packages only when the repository variable
`RELEASE_VIBESTUDIO` is `true`. Confirm the product name and app ID, Git source distribution
and signing setup before enabling it. The identity must remain stable for updates.
Windows uses separate hosted runners for packaging and signing. Only the pinned Azure
action in the two signing jobs receives credentials from `release-signing`. The first
signs the app, helper and uninstaller. The second signs the assembled installer.
The update feed and block map are generated from the signed installer.
macOS requires a Developer ID Application certificate in
`STUDIO_MAC_CERTIFICATE` (base64 PKCS#12), `STUDIO_MAC_CERTIFICATE_PASSWORD`, `APPLE_ID`,
`APPLE_APP_SPECIFIC_PASSWORD` and `APPLE_TEAM_ID`. Both the app and disk image are notarized.
The packaging job stages checksummed assets for the normal draft release. It cannot publish
a release itself. Linux packages use a stable installation path so Git hooks and MCP clients
can locate the backend.

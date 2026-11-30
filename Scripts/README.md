# VibeRails Installation

One-line installers for VibeRails (vb) - download and install the latest release.

The commands fetch the installer published with the latest GitHub release. That copy has its
release's tag stamped in, so it installs exactly the release it came from. The older commands
that fetch the copies in this directory on `main` (`raw.githubusercontent.com/.../main/Scripts/`)
still work and install whatever release is latest.

## Windows

Open PowerShell and run:

```powershell
irm https://github.com/robstokes857/vibe-rails/releases/latest/download/install.ps1 | iex
```

This will:
- Download the Windows release (`vb-win-x64.zip`)
- Verify SHA256 checksum
- Verify the release's signed file catalog: every file in the archive must match it
- Verify that `vb.exe` carries a valid Authenticode signature from the VibeRails publisher
- Extract to `~/.vibe_rails`
- Install BertV2 model assets (used for semantic history search)
- Add to your PATH

## Linux/macOS

Open terminal and run:

```bash
# Using wget
wget -qO- https://github.com/robstokes857/vibe-rails/releases/latest/download/install.sh | bash

# Or using curl
curl -fsSL https://github.com/robstokes857/vibe-rails/releases/latest/download/install.sh | bash
```

This will:
- Detect your platform/architecture and download the correct release asset:
  - `vb-linux-x64.tar.gz`
  - `vb-osx-arm64.tar.gz`
- Verify SHA256 checksum
- Extract to `~/.vibe_rails`
- Install BertV2 model assets (used for semantic history search)
- Update your shell configuration (`.bashrc`, `.zshrc`, `.zprofile`, or `.profile`),
  appending `~/.vibe_rails` to the end of `PATH`

## Verifying a Download

Releases published since November 2026 are immutable: their files and tag cannot change after
publication, and GitHub signs an attestation over every file (earlier releases have none). To
check a file you downloaded yourself, use the [GitHub CLI](https://cli.github.com/):

```bash
gh release verify-asset <tag> vb-linux-x64.tar.gz
```

## After Installation

Restart your terminal or run:

**Windows (PowerShell):**
```powershell
$env:Path = [System.Environment]::GetEnvironmentVariable("Path","User")
```

**Linux/macOS:**
```bash
source ~/.bashrc  # or ~/.zshrc / ~/.zprofile depending on your shell
```

Then verify installation:
```bash
vb --version
```

## Updates and Rollback

Re-run the same one-line installer to update. The installer downloads and validates
the complete release in a private staging directory before changing
`~/.vibe_rails`, then overlays application files without deleting the database or
any other user data. Close running VibeRails windows first: the installer refuses
to replace `vb.exe` while it is still in use.

The installer does not perform an automatic binary or database rollback. To
return to an older release, first back up `~/.vibe_rails/state.db`, then use the
older platform archive and checksum from GitHub Releases and repeat the same
overlay. A binary rollback does not reverse database migrations; check that
release's notes before reverting.

## Usage

Start the VibeRails dashboard:
```bash
vb
```

For more information, visit: https://github.com/robstokes857/vibe-rails

---

*Last checked: 2026-08-06T18:21:17Z by opencode (glm-5.2)*

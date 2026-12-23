#!/usr/bin/env pwsh
# install.ps1 - Install VibeRails (vb) on Windows
# Usage: irm https://github.com/robstokes857/vibe-rails/releases/latest/download/install.ps1 | iex
# The copy on main stays at raw.githubusercontent.com/.../main/Scripts/install.ps1, which older
# VibeRails versions print, so keep it working.

$ErrorActionPreference = "Stop"

$GithubRepo = "robstokes857/vibe-rails"
$InstallDir = Join-Path $env:USERPROFILE ".vibe_rails"
$AssetName = "vb-win-x64.zip"
$CatalogAssetName = "vb-win-x64.cat"
# Empty on main: install the latest release. The install.ps1 published with each release
# has its own tag stamped here by release.yml, so it installs exactly that release.
$ReleaseTag = ""
# v10.13.2, the last release published without a signed file catalog. GitHub release ids
# only grow, so any newer release without $CatalogAssetName is refused rather than trusted.
$LastReleaseIdWithoutCatalog = 425975260

function Assert-PublisherSignature {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    # The .sha256 comes from the same release as the archive, so it proves only an intact
    # download. The Authenticode signature (Azure Trusted Signing in release.yml) proves the
    # publisher. release.yml runs this same function on the files it has just signed.
    $expectedSigner = "Robert Stokes"
    $expectedIssuerPrefix = "Microsoft ID Verified CS "
    $name = Split-Path -Leaf $Path

    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "$name in the release does not have a valid signature (status: $($signature.Status)). The existing installation was not changed."
    }

    $certificate = $signature.SignerCertificate
    $subject = @($certificate.SubjectName.Format($true) -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $issuerName = $certificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $true)
    $isExpectedSubject = ($subject -ccontains "CN=$expectedSigner") -and ($subject -ccontains "O=$expectedSigner")
    $isExpectedIssuer = $issuerName.StartsWith($expectedIssuerPrefix, [StringComparison]::Ordinal)
    if (-not ($isExpectedSubject -and $isExpectedIssuer)) {
        throw "$name in the release is signed by '$($certificate.Subject)' (issuer '$($certificate.Issuer)'), not the VibeRails publisher. The existing installation was not changed."
    }
}

function Assert-PayloadMatchesCatalog {
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadDir,

        [Parameter(Mandatory = $true)]
        [string]$CatalogPath
    )

    # The vb.exe signature alone would let a replaced archive keep a genuine vb.exe beside
    # substituted DLLs, hooks or web assets. The catalog (SHA-256 of every payload file) is
    # signed by the publisher, so any extra, missing or altered file fails here. Check the
    # catalog's own signature with Assert-PublisherSignature: this accepts an unsigned one.
    $status = Test-FileCatalog -Path $PayloadDir -CatalogFilePath $CatalogPath
    if ("$status" -ne "Valid") {
        throw "The release package does not match its signed file catalog (status: $status). The existing installation was not changed."
    }
}

function Assert-ReleasePayload {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootDir
    )

    $requiredFiles = @(
        "vb.exe",
        "appsettings.json",
        "wwwroot\index.html",
        "conpty\conpty.dll",
        "conpty\OpenConsole.exe",
        "Models\BertV2\model.onnx.gz",
        "Models\BertV2\vocab.txt",
        "scripts\pre-commit-hook.sh",
        "scripts\commit-msg-hook.sh",
        "onnxruntime.dll",
        "e_sqlite3.dll",
        "vec0.dll"
    )

    foreach ($relativePath in $requiredFiles) {
        $path = Join-Path $RootDir $relativePath
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Release package is incomplete: required file '$relativePath' is missing. The existing installation was not changed."
        }
    }

    # Release payloads are overlaid into ~/.vibe_rails. Refuse an archive that
    # accidentally contains known user-owned roots before it can overwrite them.
    $protectedNames = @("config.json", "envs", "history", "logs", "sandboxes")
    foreach ($entry in Get-ChildItem -LiteralPath $RootDir -Force) {
        $isStateDatabase = $entry.Name.StartsWith("state.db", [StringComparison]::OrdinalIgnoreCase)
        $isProtectedName = $protectedNames -icontains $entry.Name
        $isRuntimeModels = $entry.Name.Equals("models", [StringComparison]::OrdinalIgnoreCase) -and
            -not $entry.Name.Equals("Models", [StringComparison]::Ordinal)
        if ($isStateDatabase -or $isProtectedName -or $isRuntimeModels) {
            throw "Release package contains protected user-data path '$($entry.Name)'. The existing installation was not changed."
        }
    }
}

function Assert-StableInstallTarget {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $profileDirectory = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $expectedPath = [System.IO.Path]::GetFullPath((Join-Path $profileDirectory ".vibe_rails"))
    $actualPath = [System.IO.Path]::GetFullPath($Path)
    if (-not $actualPath.Equals($expectedPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Installation target must be the current user's stable directory: $expectedPath"
    }

    if (-not (Test-Path -LiteralPath $actualPath)) {
        return
    }

    $item = Get-Item -LiteralPath $actualPath -Force
    if (-not $item.PSIsContainer) {
        throw "Installation target exists but is not a directory: $actualPath"
    }
    if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Installation target must not be a symlink or junction: $actualPath"
    }

    $owner = (Get-Acl -LiteralPath $actualPath).GetOwner(
        [System.Security.Principal.SecurityIdentifier])
    $currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    if ($null -eq $currentUser -or $owner.Value -ne $currentUser.Value) {
        throw "Installation target must be owned by the current user: $actualPath"
    }
}

function Assert-NoDestinationReparsePoints {
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadDir,

        [Parameter(Mandatory = $true)]
        [string]$InstallDir
    )

    # The overlay copy writes THROUGH an existing symlink/junction at any payload-shadowed
    # path (e.g. an attacker-planted 'wwwroot' junction would redirect application files into
    # another directory). Refuse to copy while any such link exists.
    $payloadRoot = [System.IO.Path]::GetFullPath($PayloadDir)
    foreach ($item in Get-ChildItem -LiteralPath $payloadRoot -Recurse -Force) {
        $relative = $item.FullName.Substring($payloadRoot.Length).TrimStart('\', '/')
        $destination = Join-Path $InstallDir $relative
        if (-not (Test-Path -LiteralPath $destination)) {
            continue
        }
        $destinationItem = Get-Item -LiteralPath $destination -Force
        if (($destinationItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to overlay through a symlink/junction at '$destination'. Remove the link and retry; no application files were replaced."
        }
    }
}

function Wait-ExecutableReadyForReplacement {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Executable,

        [int]$TimeoutSeconds = 10
    )

    if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) {
        return $true
    }

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $stream = $null
        try {
            $stream = [System.IO.File]::Open(
                $Executable,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::ReadWrite,
                [System.IO.FileShare]::None)
            return $true
        } catch {
            # A running vb process (or another writer) still owns the executable.
        } finally {
            if ($null -ne $stream) {
                $stream.Dispose()
            }
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)

    return $false
}

function Remove-InstallerStagingDirectory {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
    $separator = [string][System.IO.Path]::DirectorySeparatorChar
    if (-not $tempRoot.EndsWith($separator, [StringComparison]::Ordinal)) {
        $tempRoot += $separator
    }
    $resolvedPath = [System.IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Warning "Refusing to remove staging directory outside the system temp directory: $resolvedPath"
        return
    }

    Remove-Item -LiteralPath $resolvedPath -Recurse -Force -ErrorAction SilentlyContinue
}

function Install-BundledModelAssets {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootDir,

        # Payload folder under Models\ (BertV2, Reranker). The runtime folder is its
        # lowercase name under models\, where the application loads model.onnx.
        [Parameter(Mandatory = $true)]
        [string]$Name,

        # Older releases do not carry this model. Skip it rather than fail the install.
        [switch]$Optional
    )

    $bundledDir = Join-Path $RootDir "Models\$Name"
    $bundledModelArchive = Join-Path $bundledDir "model.onnx.gz"
    $bundledVocab = Join-Path $bundledDir "vocab.txt"

    $runtimeDir = Join-Path $RootDir ("models\" + $Name.ToLowerInvariant())
    $runtimeModel = Join-Path $runtimeDir "model.onnx"
    $runtimeVocab = Join-Path $runtimeDir "vocab.txt"

    if (-not (Test-Path $bundledModelArchive)) {
        if ($Optional) {
            Write-Host "This release has no $Name model; skipping." -ForegroundColor Yellow
            return
        }
        throw "Bundled $Name model archive not found at $bundledModelArchive. The release package is incomplete."
    }
    if (-not (Test-Path $bundledVocab)) {
        throw "Bundled $Name vocab not found at $bundledVocab. The release package is incomplete."
    }

    New-Item -ItemType Directory -Force -Path $runtimeDir | Out-Null

    if (-not (Test-Path $runtimeVocab) -or
        (Get-FileHash -LiteralPath $runtimeVocab).Hash -ne (Get-FileHash -LiteralPath $bundledVocab).Hash) {
        Write-Host "Installing $Name vocab..." -ForegroundColor Cyan
        Copy-Item -Path $bundledVocab -Destination $runtimeVocab -Force
    }

    # Inflate beside the destination, verify against the existing file, then
    # rename only when the bytes differ. A failed extraction leaves it intact.
    $tempDir = Join-Path $runtimeDir (".install-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir | Out-Null
    try {
        $extractedModelPath = Join-Path $tempDir "model.onnx"
        $source = [IO.File]::OpenRead($bundledModelArchive)
        try {
            $gzip = [IO.Compression.GZipStream]::new($source, [IO.Compression.CompressionMode]::Decompress)
            try {
                $destination = [IO.File]::Create($extractedModelPath)
                try { $gzip.CopyTo($destination) } finally { $destination.Dispose() }
            } finally { $gzip.Dispose() }
        } finally { $source.Dispose() }
        if (-not (Test-Path $runtimeModel) -or
            (Get-FileHash -LiteralPath $runtimeModel).Hash -ne (Get-FileHash -LiteralPath $extractedModelPath).Hash) {
            Move-Item -LiteralPath $extractedModelPath -Destination $runtimeModel -Force
        }
    } finally {
        # This exact child was created above; never recursively remove the model directory.
        Remove-Item -LiteralPath $tempDir -Recurse -Force
    }
    foreach ($archive in @('model.onnx.gz', 'model.onnx.zip', 'model.onnx.br')) {
        Remove-Item -LiteralPath (Join-Path $bundledDir $archive) -Force -ErrorAction SilentlyContinue
    }

    Write-Host "$Name model assets installed to $runtimeDir" -ForegroundColor Green
}

# The banner is UTF-8 in Base64 so that this file stays ASCII. GitHub serves the release copy
# as application/octet-stream, which Windows PowerShell 5.1's irm decodes as ISO-8859-1: literal
# box-drawing characters would arrive as mojibake, including C1 control characters that a
# console can act on. ReleaseSupplyChainTests checks that it decodes to install.sh's banner.
$banner = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((
    'CiAg4pWmICDilabilabilZTilZcg4pWU4pWQ4pWXICDilabilZDilZfilZTilZDilZfilabilaYgIOKVlOKVkOKVlyAg' +
    '4pWm4pWU4pWX4pWU4pWU4pWQ4pWX4pWU4pWm4pWX4pWU4pWQ4pWX4pWmICDilaYgIOKVlOKVkOKVl+KVpuKVkOKVlwog' +
    'IOKVmuKVl+KVlOKVneKVkeKVoOKVqeKVl+KVkeKVoyAgIOKVoOKVpuKVneKVoOKVkOKVo+KVkeKVkSAg4pWa4pWQ4pWX' +
    'ICDilZHilZHilZHilZHilZrilZDilZcg4pWRIOKVoOKVkOKVo+KVkSAg4pWRICDilZHilaMg4pWg4pWm4pWdCiAgIOKV' +
    'muKVnSDilanilZrilZDilZ3ilZrilZDilZ0gIOKVqeKVmuKVkOKVqSDilanilanilanilZDilZ3ilZrilZDilZ0gIOKV' +
    'qeKVneKVmuKVneKVmuKVkOKVnSDilakg4pWpIOKVqeKVqeKVkOKVneKVqeKVkOKVneKVmuKVkOKVneKVqeKVmuKVkAo=')))
Write-Host $banner -ForegroundColor Magenta

# Get release info
if ($ReleaseTag) {
    Write-Host "Fetching release $ReleaseTag..." -ForegroundColor Cyan
    $releaseUrl = "https://api.github.com/repos/$GithubRepo/releases/tags/$ReleaseTag"
} else {
    Write-Host "Fetching latest release..." -ForegroundColor Cyan
    $releaseUrl = "https://api.github.com/repos/$GithubRepo/releases/latest"
}

try {
    $release = Invoke-RestMethod -Uri $releaseUrl -Headers @{ "User-Agent" = "VibeRails-Installer" }
} catch {
    Write-Host "Error: Could not fetch release info. Check your internet connection." -ForegroundColor Red
    Write-Host "Details: $_" -ForegroundColor Red
    exit 1
}

$version = $release.tag_name
Write-Host "Version: $version" -ForegroundColor Green

# Find download URLs
$zipAsset = $release.assets | Where-Object { $_.name -eq $AssetName }
$checksumAsset = $release.assets | Where-Object { $_.name -eq "$AssetName.sha256" }

if (-not $zipAsset) {
    Write-Host "Error: Could not find $AssetName in release assets." -ForegroundColor Red
    exit 1
}

# Fail closed: without the published checksum the installer would extract and execute an
# unverified download. A release missing its .sha256 asset is a broken release.
if (-not $checksumAsset) {
    Write-Host "Error: Could not find $AssetName.sha256 in release assets. Refusing to install an unverified download." -ForegroundColor Red
    exit 1
}

$catalogAsset = $release.assets | Where-Object { $_.name -eq $CatalogAssetName }
if (-not $catalogAsset -and [long]$release.id -gt $LastReleaseIdWithoutCatalog) {
    Write-Host "Error: Could not find $CatalogAssetName in release assets. Refusing to install files without the signed catalog." -ForegroundColor Red
    exit 1
}
if (-not $catalogAsset) {
    Write-Warning "Release $version predates signed file catalogs; only the vb.exe publisher signature is checked."
}

$zipUrl = $zipAsset.browser_download_url
$checksumUrl = $checksumAsset.browser_download_url

# Create a private, random staging directory. The release is fully extracted and
# validated here before the live installation is touched.
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) "vibe_rails_install_$([Guid]::NewGuid().ToString('N'))"
$payloadDir = Join-Path $tempDir "payload"
New-Item -ItemType Directory -Path $tempDir | Out-Null
New-Item -ItemType Directory -Path $payloadDir | Out-Null


try {
    # Download files
    $zipPath = Join-Path $tempDir $AssetName
    $checksumPath = Join-Path $tempDir "$AssetName.sha256"

    Write-Host "Downloading $AssetName..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $zipUrl -OutFile $zipPath -UseBasicParsing

    Write-Host "Downloading checksum..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $checksumUrl -OutFile $checksumPath -UseBasicParsing

    # Verify checksum (mandatory: the asset's presence was asserted before downloading)
    Write-Host "Verifying checksum..." -ForegroundColor Cyan
    $expectedHash = (Get-Content $checksumPath -Raw).Split()[0].Trim()
    $actualHash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash.ToLowerInvariant()

    if ($expectedHash -ne $actualHash) {
        throw "Checksum verification failed. Expected: $expectedHash. Actual: $actualHash."
    }
    Write-Host "Checksum verified!" -ForegroundColor Green

    $catalogPath = $null
    if ($catalogAsset) {
        $catalogPath = Join-Path $tempDir $CatalogAssetName
        Write-Host "Downloading signed file catalog..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $catalogAsset.browser_download_url -OutFile $catalogPath -UseBasicParsing
        Assert-PublisherSignature -Path $catalogPath
    }

    Write-Host "Extracting release into private staging..." -ForegroundColor Cyan
    Expand-Archive -Path $zipPath -DestinationPath $payloadDir -Force
    if ($catalogPath) {
        Assert-PayloadMatchesCatalog -PayloadDir $payloadDir -CatalogPath $catalogPath
    }
    Assert-ReleasePayload -RootDir $payloadDir
    Assert-PublisherSignature -Path (Join-Path $payloadDir "vb.exe")
    Assert-StableInstallTarget -Path $InstallDir
    Write-Host "Release payload and publisher signatures validated." -ForegroundColor Green

    $existingExecutable = Join-Path $InstallDir "vb.exe"
    Assert-StableInstallTarget -Path $InstallDir
    if (-not (Wait-ExecutableReadyForReplacement -Executable $existingExecutable)) {
        throw "The installed vb.exe is still in use. Close running VibeRails windows and retry; no application files were replaced."
    }

    # Overlay only release files. Never recursively remove ~/.vibe_rails: it also
    # contains state.db, environments, logs, models, sandboxes, and user scripts.
    if (-not (Test-Path -LiteralPath $InstallDir)) {
        New-Item -ItemType Directory -Path $InstallDir | Out-Null
    }

    Assert-NoDestinationReparsePoints -PayloadDir $payloadDir -InstallDir $InstallDir

    Write-Host "Installing application files to $InstallDir..." -ForegroundColor Cyan
    foreach ($item in Get-ChildItem -LiteralPath $payloadDir -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $InstallDir -Recurse -Force
    }

    Install-BundledModelAssets -RootDir $InstallDir -Name BertV2
    # Search re-ranking (VIBE-258). Without it, search keeps its hybrid order.
    Install-BundledModelAssets -RootDir $InstallDir -Name Reranker -Optional

    # Add to PATH
    $currentPath = [Environment]::GetEnvironmentVariable("Path", "User")
    if ($currentPath -notlike "*$InstallDir*") {
        Write-Host "Adding to PATH..." -ForegroundColor Cyan
        $newPath = "$currentPath;$InstallDir"
        [Environment]::SetEnvironmentVariable("Path", $newPath, "User")
        Write-Host "Added $InstallDir to user PATH" -ForegroundColor Green
    } else {
        Write-Host "$InstallDir is already in PATH" -ForegroundColor Green
    }

    # Also update current session
    $env:Path = "$env:Path;$InstallDir"

    Write-Host ""
    Write-Host "Installation complete!" -ForegroundColor Green
    Write-Host ""
    Write-Host "Installed to: $InstallDir" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "To get started, open a NEW terminal and run:" -ForegroundColor Yellow
    Write-Host "  vb --help" -ForegroundColor White
    Write-Host ""

} catch {
    throw
} finally {
    Remove-InstallerStagingDirectory -Path $tempDir
}

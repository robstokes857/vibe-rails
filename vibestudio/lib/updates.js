'use strict';

const { execFile } = require('node:child_process');
const path = require('node:path');
const { promisify } = require('node:util');

const releases = 'https://github.com/robstokes857/vibe-rails/releases/latest/download/';

// electron-updater's stock Windows verifier runs a shell command with a bare
// executable name. Use system PowerShell directly, never from the project. The
// file paths are environment data, never interpolated into the command text.
async function verifyWindowsPublisher(publishers, installer) {
  const failure = 'The VibeStudio update publisher could not be verified.';
  try {
    const system = path.join(process.env.SystemRoot, 'System32');
    const powershell = path.join(system, 'WindowsPowerShell', 'v1.0', 'powershell.exe');
    if (!path.isAbsolute(system)) return failure;
    const script = [
      "$ErrorActionPreference = 'Stop'",
      '$app = Get-AuthenticodeSignature -LiteralPath $env:STUDIO_APP',
      '$update = Get-AuthenticodeSignature -LiteralPath $env:STUDIO_INSTALLER',
      'if ($app.Status -ne 0 -or $update.Status -ne 0) { exit 1 }',
      'if ($app.SignerCertificate.Subject -cne $update.SignerCertificate.Subject) { exit 1 }',
      '$update.SignerCertificate.Subject',
      "$update.SignerCertificate.GetNameInfo('SimpleName', $false)"
    ].join('\n');
    const { stdout } = await promisify(execFile)(powershell,
      ['-NoProfile', '-NonInteractive', '-Command', script], {
        cwd: system, timeout: 20000, windowsHide: true,
        env: { ...process.env, PSModulePath: '', STUDIO_APP: process.execPath, STUDIO_INSTALLER: installer }
      });
    const names = stdout.trim().split(/\r?\n/);
    return publishers.some(name => names.includes(name)) ? null : failure;
  } catch {
    return failure;
  }
}

// Only a normal quit, after the last project has finished shutting down, can
// install an update. Distribution packages on Linux are updated with dpkg/apt.
async function checkUpdates(app, platform = process.platform, load = require) {
  if (!app.isPackaged || app.getVersion() === '0.0.0' || !/^\d+\.\d+\.\d+$/.test(app.getVersion())) return;
  const report = () => console.warn('VibeStudio could not check for or download an update.');
  try {
    if (platform === 'win32') {
      const { autoUpdater } = load('electron-updater');
      autoUpdater.logger = null;
      autoUpdater.on('error', report);
      // Updates are public. Do not send electron-updater's per-install identifier.
      autoUpdater.requestHeaders = { 'x-user-staging-id': '' };
      autoUpdater.verifyUpdateCodeSignature = verifyWindowsPublisher;
      autoUpdater.disableWebInstaller = true;
      autoUpdater.autoInstallOnAppQuit = true;
      autoUpdater.autoRunAppAfterInstall = false;
      const update = await autoUpdater.checkForUpdates();
      await update?.downloadPromise;
    } else if (platform === 'darwin') {
      // Native Squirrel reads a static GitHub feed directly. The wrapper's
      // MacUpdater would start a second local HTTP server for the zip.
      const { autoUpdater } = load('electron');
      autoUpdater.on('error', report);
      autoUpdater.setFeedURL({ url: releases + 'latest-mac-' + process.arch + '.json', serverType: 'json' });
      autoUpdater.checkForUpdates();
    }
  } catch {
    report();
  }
}

module.exports = { checkUpdates };

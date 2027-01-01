'use strict';

const { existsSync } = require('node:fs');
const path = require('node:path');

const release = process.env.STUDIO_RELEASE === 'true';
const windows = process.platform === 'win32';
const assembling = windows && release && process.env.STUDIO_WINDOWS_STAGE === 'setup';
const resources = path.join(__dirname, 'dist', 'win-unpacked', 'resources');
const payload = assembling ? path.join(resources, 'vb') : process.env.VB_PAYLOAD;
const git = assembling ? path.join(resources, 'git') : path.join(__dirname, 'build', 'git');
if (!payload || !path.isAbsolute(payload)) throw new Error('Set VB_PAYLOAD to the absolute vb publish directory.');
for (const file of [path.join(payload, windows ? 'vb.exe' : 'vb'), path.join(payload, 'wwwroot/index.html'),
  path.join(git, windows ? 'cmd/git.exe' : 'bin/git'), path.join(git, 'VIBESTUDIO-GIT.txt')]) {
  if (!existsSync(file)) throw new Error('Missing Studio payload file: ' + file);
}
if (release && !/^v\d+\.\d+\.\d+$/.test(process.env.GITHUB_REF_NAME)) throw new Error('Expected a stable release tag.');

const icon = path.resolve(__dirname, '../docs/brand/viberails-mark-1024.png');

module.exports = {
  appId: 'ai.viberails.studio',
  productName: 'VibeStudio',
  extraMetadata: { homepage: 'https://viberails.ai/', ...(release && { version: process.env.GITHUB_REF_NAME.slice(1) }) },
  files: ['main.js', 'preload.js', 'lib/**/*.js', 'package.json'],
  // Real files: vb hosts wwwroot, and Git helpers, hooks and MCP clients must execute outside ASAR.
  extraResources: [
    { from: payload, to: 'vb', filter: ['**/*', '!*.pdb', '!*.dbg', '!*.lib', '!*.exp', '!*.xml', '!**/*.dSYM/**/*'] },
    { from: git, to: 'git' }
  ],
  electronLanguages: ['en-US'],
  electronFuses: {
    runAsNode: false,
    enableNodeOptionsEnvironmentVariable: false,
    enableNodeCliInspectArguments: false,
    enableEmbeddedAsarIntegrityValidation: true,
    onlyLoadAppFromAsar: true
  },
  publish: { provider: 'github', owner: 'robstokes857', repo: 'vibe-rails' },
  win: {
    target: 'nsis',
    icon: path.resolve(__dirname, '../docs/brand/viberails-mark.ico'),
    ...(release && {
      // Both the embedded binaries and the finished installer must pass the
      // publisher checks on dedicated signing runners before release.
      signtoolOptions: {
        publisherName: 'Robert Stokes', signingHashAlgorithms: ['sha256'],
        sign: require.resolve('./build/stage-windows.js')
      }
    })
  },
  nsis: {
    oneClick: true, perMachine: false, include: 'installer.nsh',
    artifactName: 'VibeStudio-Setup-${version}-${arch}.${ext}'
  },
  mac: {
    target: ['dmg', 'zip'], icon, category: 'public.app-category.developer-tools',
    hardenedRuntime: true, notarize: release, forceCodeSigning: release,
    artifactName: 'VibeStudio-${version}-${arch}.${ext}'
  },
  // The update feed uses the signed zip. Stapling the disk image in CI changes its bytes.
  dmg: { sign: release, writeUpdateInfo: false },
  linux: {
    target: 'deb', icon, category: 'Development', maintainer: 'VibeRails', syncDesktopName: true,
    artifactName: 'VibeStudio-${version}-${arch}.${ext}'
  },
  deb: {
    depends: ['libgtk-3-0', 'libnotify4', 'libnss3', 'libxss1', 'libxtst6', 'xdg-utils',
      'libatspi2.0-0', 'libuuid1', 'libsecret-1-0', 'libcurl4 | libcurl4t64', 'ca-certificates']
  }
};

'use strict';

const { copyFile, mkdir } = require('node:fs/promises');
const path = require('node:path');

// NSIS removes its temporary uninstaller as soon as it embeds it. Use the
// electron-builder signing hook to save it during the first pass, then to
// substitute the signed binaries during the second. No signer runs here.
exports.sign = async ({ path: file }, packager) => {
  if (/[\\/]resources[\\/](git|vb)[\\/]/i.test(file)) return;
  const dir = path.join(packager.projectDir, 'dist', 'components');
  const setup = 'VibeStudio-Setup-' + packager.appInfo.version + '-x64';
  const name = path.basename(file);
  if (name === setup + '.exe') return; // The outer installer is signed separately.
  const component = name === setup + '.__uninstaller.exe' ? 'uninstall.exe' : name;
  if (!['VibeStudio.exe', 'elevate.exe', 'uninstall.exe'].includes(component)) {
    throw new Error('Unexpected Windows signing target: ' + name);
  }
  const staged = path.join(dir, component);
  if (process.env.STUDIO_WINDOWS_STAGE === 'app') {
    await mkdir(dir, { recursive: true });
    await copyFile(file, staged);
  } else if (process.env.STUDIO_WINDOWS_STAGE === 'setup') {
    await copyFile(staged, file);
  } else {
    throw new Error('Expected a Windows release stage.');
  }
};

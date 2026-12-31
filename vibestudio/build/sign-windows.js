'use strict';

const { execFileSync } = require('node:child_process');
const path = require('node:path');

exports.sign = async ({ path: file }) => {
  // Keep the upstream Git tree intact and vb signed exactly as in the verified build.
  if (/[\\/]resources[\\/](git|vb)[\\/]/i.test(file)) return;
  const pwsh = process.env.STUDIO_SIGN_PWSH;
  if (!pwsh || !path.isAbsolute(pwsh)) throw new Error('Set STUDIO_SIGN_PWSH to the path of PowerShell 7.');
  execFileSync(pwsh, ['-NoProfile', '-NonInteractive', '-File',
    path.resolve(__dirname, '../../deploy/installer/sign.ps1'), '-Path', file],
  { windowsHide: true, stdio: 'inherit' });
};

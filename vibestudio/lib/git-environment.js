'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { localFolder } = require('./window-policy');

function executable(file) {
  try {
    fs.accessSync(file, fs.constants.X_OK);
    return fs.statSync(file).isFile();
  } catch {
    return false;
  }
}

// Only affect vb and its descendants. Never alter the user's persistent PATH or
// shadow an existing Git installation with the copy included in the installer.
function addGitFallback(env, resources, platform = process.platform, exists = executable) {
  const windows = platform === 'win32';
  const paths = windows ? path.win32 : path.posix;
  const git = windows ? 'git.exe' : 'git';
  const root = paths.join(resources, 'git');
  const bin = paths.join(root, windows ? 'cmd' : 'bin');
  if (!exists(paths.join(bin, git))) return;
  const key = windows ? Object.keys(env).find(k => k.toUpperCase() === 'PATH') || 'PATH' : 'PATH';
  const entries = (env[key] || '').split(paths.delimiter);
  let appleShim = false;
  for (const entry of entries) {
    const dir = entry.trim().replace(/^"|"$/g, '');
    // A rooted Windows path such as \tools is still drive relative. Do not
    // probe network shares or resolve an executable against the project.
    if (!localFolder(dir, platform)) continue;
    const candidate = paths.join(dir, git);
    if (!exists(candidate)) continue;
    if (platform === 'darwin' && candidate === '/usr/bin/git'
        && !exists('/Library/Developer/CommandLineTools/usr/bin/git')
        && !exists('/Applications/Xcode.app/Contents/Developer/usr/bin/git')) {
      // Running the stub itself would prompt to install Apple's developer tools.
      appleShim = true;
      continue;
    }
    if (appleShim) env[key] = dir + paths.delimiter + env[key];
    return;
  }
  env[key] = env[key] ? bin + paths.delimiter + env[key] : bin;
  if (!windows) {
    // The relocatable Unix build still needs explicit paths to its helpers.
    env.GIT_EXEC_PATH = paths.join(root, 'libexec/git-core');
    env.GIT_TEMPLATE_DIR ??= paths.join(root, 'share/git-core/templates');
    env.GIT_CONFIG_SYSTEM ??= paths.join(root, 'etc/gitconfig');
  }
}

module.exports = { addGitFallback };

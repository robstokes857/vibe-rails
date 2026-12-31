// Run on the native packaging runner. No downloads or system installation on first launch.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { constants } from 'node:fs';
import { access, lstat, mkdir, mkdtemp, realpath, rename, rm, writeFile } from 'node:fs/promises';
import { isAbsolute, join, relative, sep } from 'node:path';

const minGit = 'https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2';
const dugite = 'https://github.com/desktop/dugite-native/releases/download/v2.56.1-1';
const bundles = {
  'win32-x64': {
    url: `${minGit}/MinGit-2.56.1.2-64-bit.zip`,
    sha256: 'e9a9cad9be796c049d2bf709aadb728d85615011675b8e0c67548bda66f30d28',
    executable: 'cmd/git.exe',
    required: ['ucrt64/bin/git-remote-https.exe', 'LICENSE.txt', 'etc/package-versions.txt',
      'ucrt64/doc/git-credential-manager/NOTICE'],
    sources: [
      'https://github.com/git-for-windows/git/tree/v2.56.1.windows.2',
      'https://github.com/git-for-windows/build-extra',
      'https://github.com/git-for-windows/MINGW-packages',
      'https://github.com/git-for-windows/MSYS2-packages',
      'See etc/package-versions.txt for the upstream package versions.'
    ]
  },
  'linux-x64': {
    url: `${dugite}/dugite-native-v2.56.1-43cd244-ubuntu-x64.tar.gz`,
    sha256: 'ec5d29407d0cf0a0cbd00bbd89b79a91a8213c03581893fcc5e3709387c9ca19'
  },
  'darwin-arm64': {
    url: `${dugite}/dugite-native-v2.56.1-43cd244-macOS-arm64.tar.gz`,
    sha256: '50d3cc0c2370304a137f52083912607b458fd05b2e1fed323379a8d264b5582a'
  }
};

// MinGit already includes its licenses. Dugite includes the GCM NOTICE but omits these texts.
const unix = {
  executable: 'bin/git',
  required: ['libexec/git-core/git-remote-https', 'libexec/git-core/NOTICE', 'share/git-core/templates'],
  sources: [
    'https://github.com/desktop/dugite-native/tree/43cd2448fffb0ae09d78f54c88dbe1f402fd673c',
    'https://github.com/git/git/tree/03b41523c576f26ad34085378717a0c1b287470f',
    'https://github.com/git-lfs/git-lfs/tree/v3.8.1',
    'https://github.com/git-ecosystem/git-credential-manager/tree/v2.9.1'
  ],
  licenses: [
    ['LICENSE.git', 'git/git/v2.56.1/COPYING',
      '5b2198d1645f767585e8a88ac0499b04472164c0d2da22e75ecf97ef443ab32e'],
    ['LICENSE.dugite-native', 'desktop/dugite-native/v2.56.1-1/LICENSE.md',
      'db296f2f7f35bca3a174efb0eb392b3b17bd94b341851429a3dff411b1c2fc73'],
    ['LICENSE.git-lfs', 'git-lfs/git-lfs/v3.8.1/LICENSE.md',
      '4fae9062ab5cdd5fb15486b728534d8aded8b4ae9d84b6d66a956f5162c366b6'],
    ['LICENSE.git-credential-manager', 'git-ecosystem/git-credential-manager/v2.9.1/LICENSE',
      'b47f1a8a744ecdc7a3da35804f88552805d33f51a726b87a2105acdfae406b07']
  ]
};

export function bundleFor(platform, arch) {
  const bundle = bundles[`${platform}-${arch}`];
  if (!bundle) throw new Error(`No pinned Git bundle for ${platform} ${arch}.`);
  return platform === 'win32' ? bundle : { ...unix, ...bundle };
}

async function download(url, sha256) {
  const response = await fetch(url, { signal: AbortSignal.timeout(120_000) });
  if (!response.ok || !response.url.startsWith('https://')) {
    throw new Error(`Unable to download ${url} (HTTP ${response.status}).`);
  }
  const bytes = Buffer.from(await response.arrayBuffer());
  if (createHash('sha256').update(bytes).digest('hex') !== sha256) {
    throw new Error(`SHA-256 mismatch for ${url}.`);
  }
  return bytes;
}

export async function prepareGit(buildDirectory = import.meta.dirname) {
  const bundle = bundleFor(process.platform, process.arch);
  const build = await realpath(buildDirectory);
  const destination = join(build, 'git');
  if (await lstat(destination).catch(error => {
    if (error.code !== 'ENOENT') throw error;
  })) throw new Error('The Git destination already exists. Use a clean build directory.');

  const work = await mkdtemp(join(build, '.prepare-git-'));
  try {
    const archive = join(work, 'archive');
    const root = join(work, 'payload');
    await mkdir(root);
    await writeFile(archive, await download(bundle.url, bundle.sha256), { flag: 'wx' });
    const tar = process.platform === 'win32'
      ? join(process.env.SystemRoot, 'System32', 'tar.exe') : '/usr/bin/tar';
    if (!isAbsolute(tar)) throw new Error('Expected an absolute path to the system tar utility.');
    execFileSync(tar, ['-xf', archive, '-C', root], {
      cwd: work, windowsHide: true, env: { ...process.env, TAR_OPTIONS: '' }
    });
    for (const name of [bundle.executable, 'etc/gitconfig', ...bundle.required]) {
      const path = relative(root, await realpath(join(root, name)));
      if (isAbsolute(path) || path === '..' || path.startsWith(`..${sep}`)) {
        throw new Error(`Git archive entry points outside its package: ${name}`);
      }
    }
    await access(join(root, bundle.executable), constants.X_OK);
    for (const [file, source, hash] of bundle.licenses ?? []) {
      const license = await download(`https://raw.githubusercontent.com/${source}`, hash);
      await writeFile(join(root, file), license, { flag: 'wx' });
    }
    await writeFile(join(root, 'VIBESTUDIO-GIT.txt'), [
      'VibeStudio includes Git, distributed under GNU GPL version 2.',
      'Git and its bundled tools retain their own licenses and notices.',
      '', 'Upstream archive', bundle.url, `SHA-256 ${bundle.sha256}`,
      '', 'Upstream source and build instructions', ...bundle.sources, ''
    ].join('\n'), { flag: 'wx' });
    await rename(root, destination);
  } finally {
    await rm(work, { recursive: true, force: true });
  }
}

if (import.meta.main) await prepareGit();

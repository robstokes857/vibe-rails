// Stage only installer assets and update metadata for the existing draft release job.
// Never upload the unpacked app or electron-builder diagnostics.
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { copyFile, mkdir, readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';

const version = /^v(\d+\.\d+\.\d+)$/.exec(process.env.GITHUB_REF_NAME)?.[1];
if (!version) throw new Error('Expected a stable release tag.');
const out = 'release-assets';
await mkdir(out, { recursive: true });
const assets = [];
switch (process.platform) {
  case 'win32': {
    const setup = 'VibeStudio-Setup-' + version + '-x64.exe';
    const update = await readFile('vibestudio/dist/win-unpacked/resources/app-update.yml', 'utf8');
    if (!/publisherName:\s*-?\s*Robert Stokes\s*$/m.test(update)) throw new Error('Missing Windows update publisher.');
    assets.push(setup, setup + '.blockmap', 'latest.yml');
    break;
  }
  case 'darwin': {
    const stem = 'VibeStudio-' + version + '-arm64';
    const zip = stem + '.zip';
    assets.push(zip, zip + '.blockmap', stem + '.dmg', 'latest-mac.yml');
    // Native Squirrel.Mac JSON feed. It downloads the signed zip from GitHub directly.
    const url = 'https://github.com/robstokes857/vibe-rails/releases/download/v' + version + '/' + zip;
    await writeFile(join(out, 'latest-mac-arm64.json'), JSON.stringify({
      currentRelease: version, releases: [{ version, updateTo: { version, name: version, url } }]
    }) + '\n');
    break;
  }
  case 'linux':
    assets.push('VibeStudio-' + version + '-amd64.deb');
    break;
  default:
    throw new Error('Unsupported packaging platform.');
}
for (const name of assets) {
  const asset = join(out, name);
  await copyFile(join('vibestudio/dist', name), asset);
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(asset)) hash.update(chunk);
  await writeFile(asset + '.sha256', hash.digest('hex') + '  ' + name + '\n');
}

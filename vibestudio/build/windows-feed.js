'use strict';

const { writeFile } = require('node:fs/promises');
const path = require('node:path');
const { buildBlockMap } = require('app-builder-lib/out/targets/blockmap/blockmap');

// Signing changes both the block map and the update digest. Discard the
// unsigned build's metadata and use the same chunker as the pinned builder.
exports.writeWindowsFeed = async (dir, version) => {
  if (!/^\d+\.\d+\.\d+$/.test(version)) throw new Error('Expected a stable version.');
  const name = 'VibeStudio-Setup-' + version + '-x64.exe';
  const setup = path.join(dir, name);
  const { sha512, size } = await buildBlockMap(setup, 'gzip', setup + '.blockmap');
  const feed = [
    'version: ' + version,
    'files:',
    '  - url: ' + name,
    '    sha512: ' + sha512,
    '    size: ' + size,
    'path: ' + name,
    'sha512: ' + sha512,
    "releaseDate: '" + new Date().toISOString() + "'",
    ''
  ];
  await writeFile(path.join(dir, 'latest.yml'), feed.join('\n'));
  return name;
};

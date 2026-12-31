'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const preparation = import('../build/prepare-git.mjs');

test('the three native packages use versioned Git releases and pinned license texts', async () => {
  const { bundleFor } = await preparation;
  const windows = bundleFor('win32', 'x64');
  const mac = bundleFor('darwin', 'arm64');
  const linux = bundleFor('linux', 'x64');
  assert.match(windows.url, /\/v2\.56\.1\.windows\.2\/MinGit-2\.56\.1\.2-64-bit\.zip$/);
  assert.equal(windows.executable, 'cmd/git.exe');
  assert.ok(windows.required.includes('LICENSE.txt'));
  assert.match(mac.url, /-macOS-arm64\.tar\.gz$/);
  assert.match(linux.url, /-ubuntu-x64\.tar\.gz$/);
  for (const bundle of [mac, linux]) {
    assert.ok(bundle.url.includes('/releases/download/v2.56.1-1/'));
    assert.equal(bundle.executable, 'bin/git');
    assert.ok(bundle.licenses.some(([file]) => file === 'LICENSE.git'));
    for (const [, , hash] of bundle.licenses) assert.match(hash, /^[0-9a-f]{64}$/);
  }
  for (const bundle of [windows, mac, linux]) {
    assert.match(bundle.url, /^https:\/\/github\.com\//);
    assert.match(bundle.sha256, /^[0-9a-f]{64}$/);
    assert.ok(bundle.sources.length);
  }
  assert.throws(() => bundleFor('linux', 'ia32'), /No pinned Git bundle/);
});

test('a corrupt download cannot be extracted or leave a partial payload', async t => {
  const { prepareGit } = await preparation;
  const build = await fs.mkdtemp(path.join(os.tmpdir(), 'studio-build-'));
  t.after(() => fs.rm(build, { recursive: true, force: true }));
  t.mock.method(globalThis, 'fetch', async url => ({
    ok: true, url, arrayBuffer: async () => Buffer.from('wrong archive')
  }));
  await assert.rejects(prepareGit(build), /SHA-256 mismatch/);
  assert.deepEqual(await fs.readdir(build), []);
});

test('stale files are never merged into a new package', async t => {
  const { prepareGit } = await preparation;
  const build = await fs.mkdtemp(path.join(os.tmpdir(), 'studio-build-'));
  t.after(() => fs.rm(build, { recursive: true, force: true }));
  const stale = path.join(build, 'git');
  await fs.mkdir(stale);
  await fs.writeFile(path.join(stale, 'existing'), 'preserve');
  const fetch = t.mock.method(globalThis, 'fetch', () => assert.fail('unexpected download'));
  await assert.rejects(prepareGit(build), /already exists/);
  assert.equal(fetch.mock.callCount(), 0);
  assert.equal(await fs.readFile(path.join(stale, 'existing'), 'utf8'), 'preserve');
});

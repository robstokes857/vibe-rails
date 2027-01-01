'use strict';

const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { gunzipSync } = require('node:zlib');
const yaml = require('js-yaml');
const { sign } = require('../build/stage-windows.js');
const { writeWindowsFeed } = require('../build/windows-feed.js');

test('only isolated Azure steps see credentials after workflow anchors are expanded', async () => {
  const workflow = yaml.load(await fs.readFile(path.join(__dirname, '../../.github/workflows/studio-windows.yml'), 'utf8'));
  const { jobs } = workflow;
  for (const name of ['app', 'setup', 'updates']) {
    assert.match(JSON.stringify(jobs[name]), /npm --prefix vibestudio/);
    assert.doesNotMatch(JSON.stringify(jobs[name]), /secrets|release-signing|azure/i);
  }
  for (const name of ['sign_components', 'sign_setup']) {
    const job = jobs[name];
    assert.equal(job['runs-on'], 'windows-latest');
    assert.equal(job.environment, 'release-signing');
    assert.deepEqual(job.steps.filter(step => step.uses).map(step => step.uses.split('@')[0]),
      ['actions/download-artifact', 'Azure/artifact-signing-action', 'actions/upload-artifact']);
    const privateSteps = job.steps.filter(step => JSON.stringify(step).includes('secrets.'));
    assert.equal(privateSteps.length, 1);
    assert.match(privateSteps[0].uses, /^Azure\/artifact-signing-action@[a-f\d]{40}$/);
    assert.doesNotMatch(JSON.stringify(job), /\bnode\b|npm|electron-builder/i);
  }
});

async function temporaryDirectory(t) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'studio-release-'));
  t.after(() => fs.rm(dir, { recursive: true, force: true }));
  return dir;
}

test('the builder hands off only inner executables and requires the returned uninstaller', async t => {
  const dir = await temporaryDirectory(t);
  const packager = { projectDir: dir, appInfo: { version: '1.2.3' } };
  const stage = name => sign({ path: path.join(dir, name) }, packager);
  const setup = 'VibeStudio-Setup-1.2.3-x64.';
  const uninstaller = setup + '__uninstaller.exe';
  const previous = process.env.STUDIO_WINDOWS_STAGE;
  t.after(() => {
    if (previous === undefined) delete process.env.STUDIO_WINDOWS_STAGE;
    else process.env.STUDIO_WINDOWS_STAGE = previous;
  });
  process.env.STUDIO_WINDOWS_STAGE = 'app';
  for (const name of ['VibeStudio.exe', 'elevate.exe', uninstaller]) {
    await fs.writeFile(path.join(dir, name), name);
    await stage(name);
  }
  await stage(setup + 'exe');
  await stage('resources/vb/vb.exe');
  await stage('resources/git/cmd/git.exe');
  await assert.rejects(stage('another.exe'), /Unexpected Windows signing target/);
  const components = path.join(dir, 'dist', 'components');
  assert.deepEqual((await fs.readdir(components)).sort(), ['VibeStudio.exe', 'elevate.exe', 'uninstall.exe']);
  process.env.STUDIO_WINDOWS_STAGE = 'setup';
  await fs.writeFile(path.join(components, 'uninstall.exe'), 'returned binary');
  await stage(uninstaller);
  assert.equal(await fs.readFile(path.join(dir, uninstaller), 'utf8'), 'returned binary');
  await fs.unlink(path.join(components, 'uninstall.exe'));
  await assert.rejects(stage(uninstaller), { code: 'ENOENT' });
});

test('the block map and update feed describe the final installer after signing', async t => {
  const dir = await temporaryDirectory(t);
  const name = 'VibeStudio-Setup-1.2.3-x64.exe';
  const file = path.join(dir, name);
  await fs.writeFile(file, 'installer');
  await writeWindowsFeed(dir, '1.2.3');
  await fs.appendFile(file, 'signature');
  assert.equal(await writeWindowsFeed(dir, '1.2.3'), name);
  const contents = await fs.readFile(file);
  const sha512 = createHash('sha512').update(contents).digest('base64');
  const feed = yaml.load(await fs.readFile(path.join(dir, 'latest.yml'), 'utf8'));
  assert.equal(feed.sha512, sha512);
  assert.deepEqual(feed.files, [{ url: name, size: contents.length, sha512 }]);
  const map = JSON.parse(gunzipSync(await fs.readFile(file + '.blockmap')));
  assert.deepEqual(map.files[0].sizes, [contents.length]);
});

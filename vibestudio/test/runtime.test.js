'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { Preferences } = require('../lib/preferences');
const { dashboard, localFolder, trustedSender, guard } = require('../lib/window-policy');
const { addGitFallback } = require('../lib/git-environment');
const { checkUpdates } = require('../lib/updates');

const origin = 'http://localhost:54321';

test('first run is recorded after a dashboard loads and only changed preferences transfer', () => {
  using directory = fs.mkdtempDisposableSync(path.join(os.tmpdir(), 'studio-choices-'));
  const file = path.join(directory.path, 'preferences.json');
  const store = new Preferences(file);
  const first = {}, second = {};
  assert.equal(store.firstRun, true);
  assert.deepEqual(store.initial(first), {});
  assert.equal(fs.existsSync(file), false);
  store.dashboardLoaded();
  assert.equal(new Preferences(file).firstRun, false);
  store.save(first, { viberails_terminal_theme: 'purple', viberails_tab: 'private', arbitrary: 'private' });
  assert.deepEqual(store.initial(second), { viberails_terminal_theme: 'purple' });
  store.save(first, { viberails_terminal_theme: 'blue' });
  store.save(second, { viberails_terminal_theme: 'purple', viberails_terminal_fontSize: '18' });
  assert.deepEqual(store.initial(second), {}); // reload
  assert.deepEqual(new Preferences(file).values, { viberails_terminal_theme: 'blue', viberails_terminal_fontSize: '18' });
  store.save(first, {});
  assert.deepEqual(new Preferences(file).values, { viberails_terminal_fontSize: '18' });
});

test('IPC accepts only the project dashboard main frame', () => {
  const frame = { url: origin + '/#setup', origin };
  const sender = { mainFrame: frame };
  const project = { origin, win: { isDestroyed: () => false, webContents: sender } };
  assert.ok(trustedSender({ sender, senderFrame: frame }, project));
  assert.ok(!trustedSender({ sender, senderFrame: { ...frame } }, project));
  assert.ok(!trustedSender({ sender: { ...sender }, senderFrame: frame }, project));
  for (const url of [origin + '/api/v1/context', origin + '/auth/bootstrap', 'http://localhost:54322/',
    'https://example.org/', 'blob:' + origin + '/', 'data:text/html,Hello']) {
    assert.equal(dashboard(url, origin), false);
  }
});

test('navigation, permission and popup requests stay constrained to the project', () => {
  const page = new EventEmitter();
  page.getURL = () => origin + '/';
  page.setWindowOpenHandler = callback => { page.popup = callback; };
  page.session = {
    setPermissionRequestHandler: callback => { page.request = callback; },
    setPermissionCheckHandler: callback => { page.check = callback; }
  };
  const opened = [];
  guard(page, origin, async url => opened.push(url));
  const main = { isMainFrame: true };
  assert.equal(page.check(page, 'notifications', origin, main), true);
  assert.equal(page.check(page, 'notifications', origin, { isMainFrame: false }), false);
  assert.equal(page.check(page, 'geolocation', origin, main), false);
  assert.equal(page.check(page, 'clipboard-sanitized-write', 'https://example.org', main), false);
  for (const url of ['https://example.org/', 'file:///bin/test', 'javascript:void(0)', 'https://x@example.org/', origin]) {
    assert.equal(page.popup({ url }).action, 'deny');
  }
  assert.deepEqual(opened, ['https://example.org/']);
  for (const name of ['will-frame-navigate', 'will-redirect']) {
    let prevented = false;
    page.emit(name, { url: 'https://example.org/', isMainFrame: true, preventDefault() { prevented = true; } });
    assert.equal(prevented, true);
  }
});

test('network, device and drive-relative paths are rejected before filesystem access', () => {
  for (const bad of ['//host/share', '\\\\host\\folder', '\\\\?\\C:\\foo', '\\foo', 'C:foo', 'relative', 'C:\\\0']) {
    assert.equal(localFolder(bad, 'win32'), false);
    assert.equal(localFolder(bad, 'linux'), false);
  }
  assert.equal(localFolder('D:\\my project', 'win32'), true);
  assert.equal(localFolder('/home/me/project', 'linux'), true);
});

test('packaged Git is a fallback, preserving installed Git and Windows PATH casing', () => {
  const win = { Path: 'relative;\\tools;\\\\host\\share;C:\\Windows' };
  addGitFallback(win, 'C:\\resources', 'win32', file => {
    assert.match(file, /^C:\\/);
    return file === 'C:\\resources\\git\\cmd\\git.exe';
  });
  assert.deepEqual(win, { Path: 'C:\\resources\\git\\cmd;relative;\\tools;\\\\host\\share;C:\\Windows' });
  const installed = { PATH: '/usr/bin' };
  addGitFallback(installed, '/resources', 'linux', () => true);
  assert.deepEqual(installed, { PATH: '/usr/bin' });
  const mac = { PATH: '/usr/bin', GIT_CONFIG_SYSTEM: '/custom' };
  addGitFallback(mac, '/res', 'darwin', file => ['/usr/bin/git', '/res/git/bin/git'].includes(file));
  assert.deepEqual(mac, {
    PATH: '/res/git/bin:/usr/bin', GIT_CONFIG_SYSTEM: '/custom',
    GIT_EXEC_PATH: '/res/git/libexec/git-core', GIT_TEMPLATE_DIR: '/res/git/share/git-core/templates'
  });
});

test('only packaged stable builds check updates, and neither updater requests an immediate quit', async () => {
  const app = { isPackaged: true, getVersion: () => '10.20.30' };
  const calls = [];
  const updater = Object.assign(new EventEmitter(), {
    setFeedURL: feed => calls.push(feed),
    checkForUpdates: () => calls.push('check'),
    quitAndInstall: () => calls.push('quit')
  });
  const load = name => { calls.push(name); return { autoUpdater: updater }; };
  await checkUpdates({ ...app, isPackaged: false }, 'win32', load);
  await checkUpdates({ ...app, getVersion: () => '0.0.0' }, 'darwin', load);
  await checkUpdates({ ...app, getVersion: () => '1.0.0-beta' }, 'win32', load);
  await checkUpdates(app, 'linux', load);
  assert.deepEqual(calls, []);
  await checkUpdates(app, 'win32', load);
  assert.equal(updater.autoInstallOnAppQuit, true);
  assert.equal(updater.autoRunAppAfterInstall, false);
  assert.equal(updater.disableWebInstaller, true);
  assert.equal(typeof updater.verifyUpdateCodeSignature, 'function');
  await checkUpdates(app, 'darwin', load);
  assert.deepEqual(calls, ['electron-updater', 'check', 'electron', {
    url: 'https://github.com/robstokes857/vibe-rails/releases/latest/download/latest-mac-' + process.arch + '.json',
    serverType: 'json'
  }, 'check']);
});

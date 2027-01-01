'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { setTimeout: wait } = require('node:timers/promises');
const childProcess = require('node:child_process');
const { app, BrowserWindow, dialog } = require('electron');

const root = process.env.STUDIO_TEST_ROOT;
const home = path.join(root, 'home');
const one = path.join(root, 'one');
const two = path.join(root, 'two');
fs.mkdirSync(home);
fs.mkdirSync(one);
fs.mkdirSync(two);
require('node:os').homedir = () => home;
let warning = '';
let confirmStop = false;
dialog.showErrorBox = (title, message) => { console.error(title, message); app.exit(1); };
dialog.showMessageBoxSync = (win, options) => {
  warning = options.message;
  assert.equal(options.defaultId, 0);
  if (win.getTitle().startsWith('two')) assert.ok(fs.existsSync(path.join(two, 'held')));
  return confirmStop && options.buttons.includes('Stop and close') ? 1 : 0;
};
app.on('browser-window-created', (_, win) => { win.show = () => {}; });

const spawn = childProcess.spawn;
process.env.VB_PATH = path.join(__dirname, 'vb-fixture.js');
childProcess.spawn = (file, args, options) => {
  assert.equal(file, process.env.VB_PATH);
  assert.deepEqual(args, ['--vs-code-v1', '--owner-pid', String(process.pid)]);
  assert.ok([home, one, two].includes(options.cwd));
  return spawn(process.env.STUDIO_TEST_NODE, [file], options);
};
process.argv = [process.execPath, app.getAppPath()];
require('../main');

const windows = () => BrowserWindow.getAllWindows();
const run = (win, code) => win.webContents.executeJavaScript(code);
async function until(predicate) {
  for (let i = 0; i < 250; i++) {
    if (predicate()) return;
    await wait(40);
  }
  throw new Error('The expected window state was not reached.');
}

async function check() {
  await until(() => windows()[0]?.webContents.getURL().endsWith('/'));
  const picker = windows()[0];
  assert.equal(await run(picker, 'window.__viberails_firstRun__'), true);
  assert.match(await run(picker, 'window.__viberails_openProject__("relative")'), /local project folder/);
  assert.equal(await run(picker, 'window.__viberails_openProject__(' + JSON.stringify(one) + ')'), null);
  assert.equal(windows().length, 2);
  assert.equal(picker.isDestroyed(), false);
  const first = windows().find(w => w !== picker);
  assert.ok(first.getTitle().startsWith('one'));
  await run(first, 'window.addEventListener("viberails:open-project", () => window.pickerShown = true)');
  first.webContents.send('show-project-picker');
  assert.equal(await run(first, 'window.pickerShown'), true);
  assert.equal(await run(first, 'window.__viberails_firstRun__'), false);
  assert.equal(await run(first, 'typeof process + typeof require'), 'undefinedundefined');
  const open = 'window.__viberails_openProject__(' + JSON.stringify(two) + ')';
  assert.deepEqual(await run(first, 'Promise.all([' + open + ',' + open + '])'), [null, null]);
  assert.equal(windows().length, 3);
  const second = windows().find(w => w !== first && w !== picker);
  assert.notEqual(second.webContents.session, first.webContents.session);
  assert.equal(await run(second, 'window.__viberails_firstRun__'), false);
  await run(second, 'localStorage.setItem("viberails_terminal_theme", "test-theme")');
  fs.writeFileSync(path.join(two, 'busy'), '');
  await run(second, 'window.__viberails_closeProject__()'); // shared dashboard's Exit action
  await until(() => warning);
  assert.match(warning, /Terminal work/);
  await until(() => !fs.existsSync(path.join(two, 'held')));
  assert.equal(windows().length, 3);
  confirmStop = true;
  await run(second, 'window.onbeforeunload = () => false; void 0');
  second.close();
  await until(() => warning.includes('Discard unsaved changes'));
  await until(() => !fs.existsSync(path.join(two, 'held')));
  await run(second, 'window.onbeforeunload = null');
  confirmStop = false;
  assert.equal(windows().length, 3);
  fs.unlinkSync(path.join(two, 'busy'));
  second.close();
  await until(() => windows().length === 2 && fs.existsSync(path.join(root, 'shutdown.log')));
  // The shutdown response can arrive slightly before the child exits.
  let result;
  do {
    await wait(50);
    result = await run(first, open);
  } while (result?.includes('project is closing'));
  assert.equal(result, null);
  const reopened = windows().find(w => w !== first && w !== picker);
  assert.equal(await run(reopened, 'localStorage.getItem("viberails_terminal_theme")'), 'test-theme');
  app.quit();
}

check().catch(error => { console.error(error); app.exit(1); });

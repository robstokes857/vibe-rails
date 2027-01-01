'use strict';

const { app, BrowserWindow, Menu, dialog, ipcMain, nativeTheme, shell } = require('electron');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { exited, startBackend, validateProject, prepareClose, cancelClose, stopBackend } = require('./lib/backend');
const { Preferences } = require('./lib/preferences');
const { dashboard, folderKey, localFolder, trustedSender, guard } = require('./lib/window-policy');
const { checkUpdates } = require('./lib/updates');

const projects = new Map();
const mac = process.platform === 'darwin';
const home = os.homedir();
const vb = process.platform === 'win32' ? 'vb.exe' : 'vb';
const executable = app.isPackaged ? path.join(process.resourcesPath, 'vb', vb)
  : process.env.VB_PATH || path.join(home, '.vibe_rails', vb);
let preferences;
let queue = Promise.resolve();
let opening = 0;
let quitting = false;

function senderOf(event) {
  return [...projects.values()].find(p => !exited(p.child) && trustedSender(event, p));
}

ipcMain.on('dashboard', (event, tab) => {
  const project = senderOf(event);
  if (!project || !tab || typeof tab !== 'string') {
    event.returnValue = null;
    return;
  }
  project.tab = tab;
  event.returnValue = { values: preferences.initial(project), firstRun: preferences.firstRun };
});

function savePreferences(event, values) {
  const project = senderOf(event);
  if (project) preferences.save(project, values);
}
ipcMain.on('preferences', savePreferences);
ipcMain.on('save-on-close', (event, values) => {
  savePreferences(event, values);
  event.returnValue = null;
});

ipcMain.handle('open-project', (event, folder) => {
  const project = senderOf(event);
  if (!project || !localFolder(folder)) return 'Choose a local project folder.';
  // Even the home dashboard can be starting Setup or a terminal. Opening a
  // second window dismisses the picker and never closes the source project.
  return open(folder, project);
});

// Renderer window.close() skips BrowserWindow's close event. The Exit button
// must run the same terminal check as the native close button.
ipcMain.on('close-project', event => {
  const project = senderOf(event);
  if (project) void closeProject(project);
});

// Resolve only once the authenticated dashboard has actually loaded. The
// bootstrap script replaces its own document, aborting the initial loadURL.
function loadDashboard(project, url) {
  const page = project.win.webContents;
  return new Promise((resolve, reject) => {
    const finish = success => {
      clearTimeout(timer);
      page.off('dom-ready', ready);
      page.off('did-fail-load', failed);
      project.child.off('exit', stopped);
      if (success) resolve();
      else reject(new Error('Vibe Rails could not load the dashboard. Reopen the project to try again.'));
    };
    const timer = setTimeout(() => finish(false), 30000);
    const stopped = () => finish(false);
    const failed = (_, code, description, address, main) => {
      if (main && code !== -3) finish(false);
    };
    const ready = () => {
      if (dashboard(page.getURL(), project.origin)) finish(Boolean(project.tab));
    };
    page.on('dom-ready', ready);
    page.on('did-fail-load', failed);
    project.child.once('exit', stopped);
    page.loadURL(url.href).catch(error => {
      if (error.code !== 'ERR_ABORTED') finish(false);
    });
  });
}

function confirmClose(win, message, detail, action) {
  return dialog.showMessageBoxSync(win, {
    type: 'warning', buttons: ['Cancel', action], defaultId: 0, cancelId: 0, message, detail
  }) === 1;
}

function keepOpen(project) {
  cancelClose(project);
  project.allowClose = project.closing = quitting = false;
}

async function closeProject(project) {
  if (project.closing || project.win.isDestroyed()) return;
  project.closing = true;
  const win = project.win;
  const status = await prepareClose(project);
  if (win.isDestroyed()) return;
  if (!exited(project.child) && status !== 'idle') {
    const message = status === 'busy' ? 'Terminal work may still be in progress.'
      : 'Vibe Rails could not check for terminal work.';
    if (!confirmClose(win, message, 'Closing this project stops its terminals and any unfinished steps.', 'Stop and close'))
      return keepOpen(project);
  }
  // Let the dashboard's own beforeunload guards run before stopping anything.
  project.allowClose = true;
  win.close();
}

function quitIfIdle() {
  if (!opening && !projects.size) app.quit();
}

function watchProject(project) {
  const { win, folder, child } = project;
  win.webContents.on('will-prevent-unload', event => {
    if (confirmClose(win, 'Discard unsaved changes?', 'Your changes will be lost.', 'Discard changes')) {
      event.preventDefault(); // Electron: ignore the page's veto
    } else {
      keepOpen(project);
    }
  });
  win.on('close', event => {
    if (project.allowClose) return;
    event.preventDefault();
    void closeProject(project);
  });
  win.once('closed', async () => {
    project.closing = true;
    // The session survives its window until the authenticated stop request
    // completes. Keep the app (and any pending installer) waiting for exit.
    await stopBackend(project);
    projects.delete(folderKey(folder));
    quitIfIdle();
  });
  child.once('exit', () => {
    if (project.closing || win.isDestroyed()) return;
    const response = dialog.showMessageBoxSync(win, {
      type: 'error', buttons: ['Close', 'Reopen project'], defaultId: 1, cancelId: 0,
      message: 'Vibe Rails stopped unexpectedly.'
    });
    win.destroy();
    if (response === 1) void showProject(folder);
  });
}

async function createProject(folder) {
  const { child, url } = await startBackend(executable, folder);
  let win;
  const project = { folder, child, origin: url.origin };
  try {
    win = new BrowserWindow({
      title: 'VibeStudio', width: 1400, height: 900, minWidth: 720, minHeight: 480,
      show: false, backgroundColor: '#0a0a0f',
      webPreferences: {
        preload: path.join(__dirname, 'preload.js'),
        // Cookies belong to localhost, regardless of port. Use a new, non-persistent
        // partition per backend so another project cannot take this window's sign-in.
        partition: 'project-' + crypto.randomUUID(),
        sandbox: true, contextIsolation: true, nodeIntegration: false
      }
    });
    project.win = win;
    project.session = win.webContents.session;
    projects.set(folderKey(folder), project);
    guard(win.webContents, project.origin, shell.openExternal);
    await loadDashboard(project, url);
    watchProject(project);
    preferences.dashboardLoaded();
    win.on('page-title-updated', event => event.preventDefault());
    win.setTitle(folderKey(folder) === folderKey(home) ? 'VibeStudio' : path.basename(folder) + ' — VibeStudio');
    win.show();
  } catch (error) {
    projects.delete(folderKey(folder));
    if (win && !win.isDestroyed()) win.destroy();
    await stopBackend(project);
    throw error;
  }
}

async function openInTurn(folder, source) {
  if (quitting) throw new Error('VibeStudio is closing.');
  if (!localFolder(folder)) throw new Error('Choose a local project folder.');
  if (source) folder = await validateProject(source, folder);
  if (!localFolder(folder) || !fs.statSync(folder, { throwIfNoEntry: false })?.isDirectory()) {
    throw new Error('Choose an existing project folder.');
  }
  const existing = projects.get(folderKey(folder));
  if (existing) {
    if (existing.closing || existing.win.isDestroyed()) throw new Error('This project is closing. Try again shortly.');
    if (existing.win.isMinimized()) existing.win.restore();
    existing.win.focus();
  } else {
    await createProject(folder);
  }
}

// Serializing the duplicate check along with launch means even simultaneous
// requests for the same folder produce exactly one window and backend.
async function open(folder, source) {
  opening++;
  const result = queue.then(() => openInTurn(folder, source));
  queue = result.catch(() => {});
  try {
    await result;
    return null;
  } catch (error) {
    return error.message;
  } finally {
    opening--;
    if (quitting && !opening) app.quit();
    else if (source) quitIfIdle(); // source may have closed while this request was pending
  }
}

async function showProject(folder) {
  const error = await open(folder);
  if (error) dialog.showErrorBox('Could not open the project', error);
  quitIfIdle();
}

function chooseProject(_, win) {
  const source = [...projects.values()].find(p => p.win === win);
  if (source && !source.closing) source.win.webContents.send('show-project-picker');
  else void showProject(home);
}

function launch(args) {
  const folders = args.slice(1).filter(arg => path.isAbsolute(arg) && folderKey(arg) !== folderKey(app.getAppPath()));
  if (!folders.length) folders.push(home);
  for (const folder of folders) void showProject(folder);
}

function start() {
  if (mac && app.isPackaged && !app.isInApplicationsFolder()) {
    dialog.showErrorBox('Move VibeStudio to Applications',
      'Drag VibeStudio to Applications and open it from there so your Git hooks and integrations keep working.');
    app.quit();
    return;
  }
  preferences = new Preferences(path.join(app.getPath('userData'), 'preferences.json'));
  nativeTheme.themeSource = 'dark';
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    ...(mac ? [{ role: 'appMenu' }] : []),
    { label: 'File', submenu: [
      { label: 'Open project…', accelerator: 'CmdOrCtrl+Shift+O', click: chooseProject },
      { type: 'separator' }, { role: 'close' }, ...(mac ? [] : [{ role: 'quit' }])
    ] },
    { role: 'editMenu' }, { role: 'viewMenu' }, { role: 'windowMenu' }
  ]));
  launch(process.argv);
  void checkUpdates(app);
}

app.setAppUserModelId('ai.viberails.studio');
if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', (_, argv) => launch(argv));
  app.on('window-all-closed', quitIfIdle);
  app.on('before-quit', event => {
    if (!projects.size && !opening) return;
    event.preventDefault();
    quitting = true;
    if (!opening) for (const project of projects.values()) void closeProject(project);
  });
  app.whenReady().then(start);
}

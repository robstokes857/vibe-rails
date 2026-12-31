'use strict';

// Sandboxed. There is no general IPC, shell, or Node access from page scripts.
const { contextBridge, ipcRenderer } = require('electron');

if (process.isMainFrame && (location.pathname === '/' || location.pathname === '/index.html')) {
  const settings = ipcRenderer.sendSync('dashboard', sessionStorage.getItem('viberails_tab'));
  if (settings) {
    contextBridge.exposeInMainWorld('__viberails_firstRun__', settings.firstRun);
    contextBridge.exposeInMainWorld('__viberails_openProject__', directory =>
      ipcRenderer.invoke('open-project', directory));
    contextBridge.exposeInMainWorld('__viberails_closeProject__', () => ipcRenderer.send('close-project'));
    ipcRenderer.on('show-project-picker', () => window.dispatchEvent(new Event('viberails:open-project')));

    for (const [key, value] of Object.entries(settings.values)) localStorage.setItem(key, value);
    window.addEventListener('blur', () => ipcRenderer.send('preferences', { ...localStorage }));
    // The page and its in-memory storage disappear immediately after this event.
    window.addEventListener('pagehide', () => ipcRenderer.sendSync('save-on-close', { ...localStorage }));
  }
}

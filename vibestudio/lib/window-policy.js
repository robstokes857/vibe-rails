'use strict';

const path = require('node:path');

function localFolder(folder, platform = process.platform) {
  if (typeof folder !== 'string' || !folder || /[\0\r\n]/.test(folder)) return false;
  return platform === 'win32' ? /^[A-Za-z]:[\\/]/.test(folder) : /^\/(?!\/)/.test(folder);
}

function folderKey(folder) {
  const key = path.resolve(folder);
  return process.platform === 'linux' ? key : key.toLowerCase();
}

function dashboard(address, origin) {
  const url = URL.parse(address);
  return url?.protocol === 'http:' && url.origin === origin && !url.username && !url.password
    && (url.pathname === '/' || url.pathname === '/index.html');
}

function trustedSender(event, project) {
  if (project.win.isDestroyed() || event.sender !== project.win.webContents) return false;
  const frame = event.senderFrame;
  return frame && frame === event.sender.mainFrame && frame.origin === project.origin
    && dashboard(frame.url, project.origin);
}

function guard(page, origin, openExternal) {
  const restrict = event => {
    if (event.isMainFrame ? !dashboard(event.url, origin) : URL.parse(event.url)?.origin !== origin) {
      event.preventDefault();
    }
  };
  page.on('will-frame-navigate', restrict);
  page.on('will-redirect', restrict);
  page.on('will-attach-webview', event => event.preventDefault());
  page.setWindowOpenHandler(({ url }) => {
    const target = URL.parse(url);
    if (dashboard(page.getURL(), origin) && (target?.protocol === 'https:' || target?.protocol === 'http:')
        && !target.username && !target.password && target.origin !== origin) {
      void openExternal(target.href).catch(() => console.warn('Could not open the link in a browser.'));
    }
    return { action: 'deny' };
  });

  const allowed = (source, permission, address) => source === page
    && dashboard(page.getURL(), origin) && URL.parse(address)?.origin === origin
    && (permission === 'clipboard-sanitized-write' || permission === 'notifications');
  page.session.setPermissionRequestHandler((source, permission, answer, details) =>
    answer(details.isMainFrame && allowed(source, permission, details.requestingUrl)));
  page.session.setPermissionCheckHandler((source, permission, address, details) =>
    details.isMainFrame && allowed(source, permission, address));
}

module.exports = { localFolder, folderKey, dashboard, trustedSender, guard };

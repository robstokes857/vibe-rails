import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    folderNotice, isNotAProject, isStudio, openProjectPicker, recentProjectsHtml, shouldOfferProjectPicker, showStudioSetup
} from '../../../VibeRails/wwwroot/js/modules/project-picker.js';
import { sessionExpiredError } from '../../../VibeRails/wwwroot/js/modules/session-expiry.js';
import { downloadRawSession } from '../../../VibeRails/wwwroot/js/modules/session-viewer.js';
import { RuleController } from '../../../VibeRails/wwwroot/js/modules/rule-controller.js';

// VB-0JWK0-467: the Start menu shortcut starts Vibe Rails in the profile folder. There the
// dashboard offers to open a project, never to initialize Git, and the server decides which
// folders those are.
const HOME = 'C:\\Users\\tester';
const PROJECT = 'C:\\source\\my-app';
const OPEN = '/api/v1/git/open-directory';
const outside = { launchDirectory: HOME, canBeProject: false, isActiveRootBackend: true };
const plainFolder = { launchDirectory: PROJECT, canBeProject: true, isActiveRootBackend: true };
const RECENT = [{ name: 'my-app', path: PROJECT, lastUsedUtc: '2026-12-01T10:00:00Z' }];

const realm = ['document', 'window', 'sessionStorage', 'fetch', 'toast'].map(name => [name, Object.getOwnPropertyDescriptor(globalThis, name)]);
const settle = () => new Promise(resolve => setImmediate(resolve));

function setGlobal(name, value) {
    Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
}

function restoreGlobals() {
    for (const [name, descriptor] of realm) {
        if (descriptor) Object.defineProperty(globalThis, name, descriptor);
        else delete globalThis[name];
    }
}

// Just enough page for the dialog: its body, the list and status line inside it, its buttons
// and the modal chrome around it. The backend answers as the real one does: a browser tab that
// asks to be replaced is told this dashboard is closing.
function harness(t, { configs = outside, recent = RECENT, open = async body => ({ directory: body.directory, closeThisWindow: body.replaceThisWindow }), pick } = {}) {
    t.after(restoreGlobals);
    const stored = new Map();
    setGlobal('sessionStorage', { getItem: key => stored.get(key) ?? null, setItem: (key, value) => stored.set(key, value) });
    setGlobal('window', {});
    const list = { innerHTML: '' };
    const status = { textContent: '', isError: false, classList: { toggle: (_, on) => { status.isError = on; } } };
    const buttons = [{ disabled: false }, { disabled: false }];
    const title = { textContent: 'Open a project' };
    const chrome = { closeButton: true, classes: [] };
    const listeners = {};
    const host = {
        isConnected: false,
        innerHTML: '',
        closest: selector => selector === '.modal-dialog' ? { classList: { add: name => chrome.classes.push(name) } }
            : selector === '.modal-content' ? {
                querySelector: inner => inner === '.modal-title' ? title
                    : inner === '.btn-close' && chrome.closeButton ? { remove: () => { chrome.closeButton = false; } } : null
            } : null,
        querySelector: selector => selector === '[data-project-picker-list]' ? list
            : selector === '[data-project-picker-status]' ? status : null,
        querySelectorAll: selector => selector === 'button' ? buttons : [],
        addEventListener: (type, listener) => { listeners[type] = listener; }
    };
    const calls = [], toasts = [], modals = [];
    let modal = null;
    const app = {
        data: { configs },
        currentView: 'terminal-focus',
        leaving: false,
        showModal: (heading, html, options) => { modals.push({ heading, html }); modal = options; host.isConnected = true; },
        closeModal: () => {
            if (modal.beforeClose() === false) return false;
            host.isConnected = false;
            modal.onClose();
            calls.push('close');
        },
        showToast: (...args) => toasts.push(args),
        apiCall: async (endpoint, method, body, options) => {
            calls.push([endpoint, method, body, options]);
            return endpoint === '/api/v1/projects/recent' ? { projects: recent } : open(body);
        },
        pickFileSystemEntry: async options => { calls.push(['pick', options]); return pick; },
        beginHandOff: () => { app.leaving = true; calls.push('begin-hand-off'); },
        cancelHandOff: () => { app.leaving = false; calls.push('cancel-hand-off'); },
        leaveForAnotherWindow: heading => { app.leaving = true; calls.push(['leave', heading]); }
    };
    setGlobal('document', { querySelector: selector => selector === '#modal-container [data-project-picker]' && host.isConnected ? host : null });
    const click = async (selector, dataset = {}) => {
        listeners.click({ target: { closest: candidate => candidate === selector ? { dataset } : null } });
        await settle();
    };
    const opens = () => calls.filter(call => call[0] === OPEN);
    return { app, calls, toasts, modals, host, list, status, buttons, title, chrome, click, stored, opens };
}

test('a folder that cannot be a project gets an offer to open one and no Git offer', () => {
    assert.equal(isNotAProject(outside), true);
    const notice = folderNotice(outside);
    assert.equal(notice.title, 'No project open.');
    assert.equal(notice.folder, HOME);
    assert.equal(notice.openLabel, 'Open a project');
    assert.equal(notice.canInitGit, false);
    assert.doesNotMatch(`${notice.title}${notice.before}${notice.after}`, /git/i);
});

test('an ordinary folder without Git keeps the Git notice and the offer to initialize it', () => {
    // A backend that predates the field says nothing: it reads as an ordinary folder.
    for (const configs of [plainFolder, { launchDirectory: PROJECT }]) {
        assert.equal(isNotAProject(configs), false);
        const notice = folderNotice(configs);
        assert.equal(notice.title, 'No git repository here.');
        assert.equal(notice.canInitGit, true);
        assert.equal(notice.openLabel, 'Open a different folder');
    }
    assert.equal(folderNotice(null).folder, 'Unknown directory');
});

test('the dialog opens by itself only for the dashboard, outside a project, once per tab', t => {
    const { app, stored } = harness(t);
    assert.equal(shouldOfferProjectPicker(app), true);
    assert.equal(shouldOfferProjectPicker({ ...app, data: { configs: plainFolder } }), false, 'a project folder');
    assert.equal(shouldOfferProjectPicker({ ...app, data: { configs: { ...outside, isActiveRootBackend: false } } }), false, 'a terminal tab backend');
    assert.equal(shouldOfferProjectPicker({ ...app, currentView: 'git-guard' }), false, 'the Git Guard window');
    assert.equal(shouldOfferProjectPicker({ ...app, data: { configs: outside, isInGit: true } }), false, 'already a Git repository');
    assert.equal(shouldOfferProjectPicker({ data: {} }), false, 'no context yet');
    globalThis.window.__viberails_VSCODE__ = true;
    assert.equal(shouldOfferProjectPicker(app), false, 'VS Code chooses the folder');
    delete globalThis.window.__viberails_VSCODE__;
    stored.set('viberails.projectPicker.dismissed', '1');
    assert.equal(shouldOfferProjectPicker(app), false, 'dismissed in this tab');
});

test('recent projects render as rows; none or a failed read points at Browse', () => {
    const html = recentProjectsHtml([{ name: '<b>app</b>', path: 'C:\\source\\a&b', lastUsedUtc: null }, { name: '', path: '/home/me/site' }]);
    assert.match(html, /data-project-index="0"/);
    assert.match(html, /data-project-index="1"/);
    assert.match(html, /&lt;b&gt;app&lt;\/b&gt;/);
    assert.match(html, /C:\\source\\a&amp;b/);
    assert.match(html, /project-picker-name">site</, 'a blank name falls back to the folder name');
    assert.doesNotMatch(html, /<b>app/);
    assert.match(recentProjectsHtml([]), /No recent projects/);
    assert.match(recentProjectsHtml([]), /Browse for the folder that holds your code\./);
    assert.match(recentProjectsHtml([], { failed: true }), /Recent projects are unavailable/);
});

test('the dialog names the folder it started in, lists recent projects and offers Browse', async t => {
    const h = harness(t);
    assert.equal(openProjectPicker(h.app), true);
    await settle();
    assert.equal(h.modals[0].heading, 'Open a project');
    assert.match(h.modals[0].html, /Vibe Rails started in <code>C:\\Users\\tester<\/code>, which is not a project folder\./);
    assert.match(h.modals[0].html, /It opens in a new browser tab and replaces this one\./);
    assert.match(h.modals[0].html, />Continue here</);
    assert.match(h.modals[0].html, /data-project-picker-browse>Browse for a folder</);
    assert.deepEqual(h.chrome.classes, ['project-picker-dialog']);
    assert.deepEqual(h.calls[0], ['/api/v1/projects/recent', 'GET', null, { showLoading: false }]);
    assert.match(h.list.innerHTML, /my-app/);
});

test('from an ordinary folder the dialog has no folder warning and its safe action is Cancel', async t => {
    const h = harness(t, { configs: plainFolder });
    openProjectPicker(h.app);
    await settle();
    assert.doesNotMatch(h.modals[0].html, /not a project folder/);
    assert.match(h.modals[0].html, /It opens in a new browser tab and replaces this one\./);
    assert.match(h.modals[0].html, />Cancel</);
    h.app.closeModal();
    assert.equal(h.stored.size, 0, 'nothing to remember: the dialog never opens by itself here');
});

test('dismissing the dialog outside a project is remembered for the tab', async t => {
    const h = harness(t);
    openProjectPicker(h.app);
    await settle();
    h.app.closeModal();
    assert.equal(shouldOfferProjectPicker(h.app), false);
});

// A browser keeps one Vibe Rails sign-in for all of localhost. The new dashboard's tab takes it,
// possibly before the answer to the open request arrives, so this page asks the backend up front
// to stop itself and sends nothing afterwards (code review of d3ef570e, finding 1).
test('a browser tab asks to be replaced and sends nothing after the project opens', async t => {
    const h = harness(t);
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.deepEqual(h.opens(), [[OPEN, 'POST', { directory: PROJECT, replaceThisWindow: true },
        { showLoading: false, preferErrorResponseMessage: true }]]);
    const begun = h.calls.indexOf('begin-hand-off');
    const asked = h.calls.findIndex(call => call[0] === OPEN);
    assert.ok(begun >= 0 && begun < asked, 'a refused request is expected from before the request is sent');
    assert.deepEqual(h.calls.slice(asked + 1), [['leave', 'my-app opened in a new tab']],
        'no shutdown request, no further read: only the page marks itself finished');
    assert.equal(h.app.leaving, true);
    assert.equal(h.title.textContent, 'Project opened');
    assert.equal(h.chrome.closeButton, false);
    assert.match(h.host.innerHTML, /Vibe Rails opened <code>C:\\source\\my-app<\/code> in a new browser tab\./);
    assert.match(h.host.innerHTML, /This tab is finished\. You can close it\./);
    // Nothing is behind the dialog any more: Escape and Close are refused.
    assert.equal(h.app.closeModal(), false);
    assert.equal(h.toasts.length, 0);
});

test('the VS Code panel keeps running beside the new dashboard and never asks to be replaced', async t => {
    const h = harness(t);
    globalThis.window.__viberails_VSCODE__ = true;
    openProjectPicker(h.app);
    await settle();
    assert.match(h.modals[0].html, /It opens in a new browser tab\.</);
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.deepEqual(h.opens()[0][2], { directory: PROJECT, replaceThisWindow: false });
    assert.ok(!h.calls.includes('begin-hand-off'));
    assert.ok(!h.calls.some(call => call[0] === 'leave'));
    assert.equal(h.calls.at(-1), 'close');
    assert.deepEqual(h.toasts, [['Project opened', 'my-app opened in a new browser tab.', 'success']]);
    assert.equal(h.app.leaving, false);
});

test('a backend that does not stop leaves this dashboard signed in and running', async t => {
    const h = harness(t, { configs: plainFolder, open: async () => ({ directory: PROJECT, closeThisWindow: false }) });
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.equal(h.calls.at(-1), 'close');
    assert.equal(h.app.leaving, false);
    assert.deepEqual(h.toasts, [['Project opened', 'my-app opened in a new browser tab.', 'success']]);
    assert.ok(!h.calls.some(call => call[0] === 'leave'));
});

test('a refused folder or a failed start shows the reason and leaves the dashboard usable', async t => {
    for (const reason of [
        'Desktop holds personal or system files, so it cannot be opened as a project. Choose the folder inside it that holds your code.',
        'A terminal is running or starting in this dashboard, and opening another project would close it. Close the terminal first, then open the project.',
        'Vibe Rails started in that folder but could not open a browser tab. Check that this computer has a default browser, then try again.'
    ]) {
        const h = harness(t, { open: async () => { throw new Error(reason); } });
        openProjectPicker(h.app);
        await settle();
        await h.click('[data-project-index]', { projectIndex: '0' });
        assert.equal(h.status.textContent, reason);
        assert.equal(h.status.isError, true);
        assert.ok(h.buttons.every(button => !button.disabled));
        // Nothing started, so nothing took the sign-in: requests are answered normally again.
        assert.equal(h.calls.at(-1), 'cancel-hand-off');
        assert.equal(h.app.leaving, false);
        assert.equal(h.app.closeModal(), undefined, 'the dialog closes again');
    }
});

test('the dialog cannot be closed while a project is starting', async t => {
    let finish;
    const h = harness(t, { open: () => new Promise(resolve => { finish = resolve; }) });
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.equal(h.status.textContent, `Starting Vibe Rails in ${PROJECT}…`);
    assert.ok(h.buttons.every(button => button.disabled));
    assert.equal(h.app.closeModal(), false);
    await h.click('[data-project-picker-browse]');
    assert.ok(!h.calls.some(call => call[0] === 'pick'), 'Browse does nothing meanwhile');
    finish({ directory: PROJECT, closeThisWindow: false });
    await settle();
    assert.equal(h.calls.at(-1), 'close');
});

test('Browse opens the folder browser and starts the chosen folder; a cancel starts nothing', async t => {
    const chosen = harness(t, { pick: { canceled: false, path: 'D:\\work\\site', kind: 'directory', name: 'site' } });
    openProjectPicker(chosen.app);
    await settle();
    await chosen.click('[data-project-picker-browse]');
    assert.deepEqual(chosen.calls[1], ['pick', { mode: 'directory', title: 'Open a project folder' }]);
    assert.deepEqual(chosen.opens()[0][2], { directory: 'D:\\work\\site', replaceThisWindow: true });

    const canceled = harness(t, { pick: { canceled: true, path: null, kind: null, name: null } });
    openProjectPicker(canceled.app);
    await settle();
    await canceled.click('[data-project-picker-browse]');
    assert.equal(canceled.opens().length, 0);
});

test('a failed recent-projects read still leaves Browse', async t => {
    const h = harness(t);
    h.app.apiCall = async () => { throw new Error('offline'); };
    openProjectPicker(h.app);
    await settle();
    assert.match(h.list.innerHTML, /Recent projects are unavailable/);
});

test('Studio opens Setup once and never hands its dashboard or credentials to another project', async t => {
    const h = harness(t);
    assert.equal(showStudioSetup(), false);
    const paths = [];
    window.__viberails_openProject__ = async path => { paths.push(path); return null; };
    assert.equal(showStudioSetup(), false);
    window.__viberails_firstRun__ = true;
    assert.equal(showStudioSetup(), true);
    openProjectPicker(h.app);
    await settle();
    assert.match(h.modals[0].html, /opens in its own window/);
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.deepEqual(paths, [PROJECT]);
    assert.deepEqual(h.opens(), []);
    assert.equal(h.app.leaving, false);
    assert.equal(h.host.isConnected, false);
});

test('Studio keeps a refused or failed open in the picker and allows retry', async t => {
    const h = harness(t, { pick: { path: PROJECT } });
    window.__viberails_openProject__ = async () => 'Choose a local folder.';
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-picker-browse]');
    assert.equal(h.status.textContent, 'Choose a local folder.');
    window.__viberails_openProject__ = async () => { throw new Error('IPC failed'); };
    await h.click('[data-project-picker-browse]');
    assert.match(h.status.textContent, /Try again/);
    assert.equal(h.status.isError, true);
    assert.ok(h.buttons.every(button => !button.disabled));
    assert.equal(h.host.isConnected, true);
    assert.deepEqual(h.opens(), []);
});

const appSource = readFileSync('VibeRails/wwwroot/app.js', 'utf8');

test('the dashboard asks the server which folders can be a project and has no copy of that rule', () => {
    assert.doesNotMatch(appSource, /_isDangerousDirectory|program files|webkitdirectory/i,
        'the client-side folder check and the upload folder picker are gone');
    assert.match(appSource, /const notice = folderNotice\(this\.data\.configs\);/);
    assert.match(appSource, /if \(!firstRun && shouldOfferProjectPicker\(this\)\) openProjectPicker\(this\);/);
    // The new dashboard signs itself in: no link from the open route is ever followed here.
    assert.doesNotMatch(appSource, /result\??\.url|window\.open\(result/);
    const picker = readFileSync('VibeRails/wwwroot/js/modules/project-picker.js', 'utf8');
    assert.doesNotMatch(picker, /window\.open|location\.(href|assign|replace)|\.url\b|\/api\/v1\/shutdown/);
});

// The class as the page runs it, without its imports: only apiCall and what it calls is used.
function appWithRealApiCall(t, { status }) {
    t.after(restoreGlobals);
    const classSource = appSource.slice(appSource.indexOf('export class VibeControlApp'), appSource.indexOf('// Initialize the app'))
        .replace('export class VibeControlApp', 'class VibeControlApp');
    const VibeControlApp = new Function('isStudio', 'sessionExpiredError', `${classSource}\nreturn VibeControlApp;`)(isStudio, sessionExpiredError);
    const app = Object.create(VibeControlApp.prototype);
    const toasts = [];
    app.showToast = (...args) => toasts.push(args);
    app.hostUnreachableToastShown = false;
    setGlobal('window', { location: { href: 'http://localhost:5000/' } });
    setGlobal('sessionStorage', { getItem: () => 'tab-token' });
    setGlobal('fetch', async () => ({ status, ok: false, statusText: 'Unauthorized', headers: { get: () => null } }));
    return { app, toasts };
}

test('once replaced, a refused request reads as a stopped host and never sends the tab to sign in', async t => {
    const { app, toasts } = appWithRealApiCall(t, { status: 401 });
    app.beginHandOff();
    await assert.rejects(app.apiCall('/api/v1/terminal/tabs', 'GET', null, { showLoading: false }),
        error => error.name === 'HostUnreachableError');
    assert.equal(globalThis.window.location.href, 'http://localhost:5000/', 'no redirect to /auth/bootstrap');
    assert.equal(toasts.length, 0, 'and nothing is reported: the stop is expected');

    // A start that failed took no sign-in; the ordinary rule applies again.
    app.cancelHandOff();
    const quiet = t.mock.method(console, 'error', () => {});
    await assert.rejects(app.apiCall('/api/v1/terminal/tabs', 'GET', null, { showLoading: false }), /Unauthorized/);
    assert.equal(globalThis.window.location.href, '/auth/bootstrap');
    assert.equal(quiet.mock.callCount(), 1);
});

test('leaving for another dashboard sends no request', t => {
    const { app } = appWithRealApiCall(t, { status: 401 });
    let requests = 0;
    globalThis.fetch = async () => { requests++; return { status: 200, ok: true, json: async () => ({}) }; };
    globalThis.window.close = () => {};
    setGlobal('document', { title: 'robst' });
    app.appEventClient = { stopped: false, stop() { this.stopped = true; } };
    app.leaveForAnotherWindow('my-app opened in a new tab');
    assert.equal(requests, 0, 'the backend stops itself; this tab could not sign a request anyway');
    assert.equal(app.leaving, true);
    assert.equal(app.appEventClient.stopped, true);
    assert.equal(globalThis.document.title, 'my-app opened in a new tab');
});

test('Studio reports expiry once for heartbeat, dashboard, downloads and Git Guard without navigating', async t => {
    const { app } = appWithRealApiCall(t, { status: 401 });
    window.__viberails_openProject__ = async () => null;
    const notices = [];
    setGlobal('toast', options => notices.push(options));
    t.mock.method(console, 'error', () => {});
    await app.sendLifecyclePing();
    assert.equal(notices.length, 1);
    assert.equal(notices[0].autoClose, false);
    const reopen = /Close and reopen this project in VibeStudio/;
    assert.match(notices[0].message, reopen);
    await assert.rejects(app.apiCall('/api/v1/context', 'GET', null, { showLoading: false }), reopen);
    await assert.rejects(downloadRawSession('fixture'), reopen);
    let event;
    await RuleController.prototype.runGitPreflight.call({
        app, renderPreflightState() {}, setHookMutationButtonsDisabled() {}, setConsoleUtilityButtonsDisabled() {},
        applyPreflightEvent(value) { event = value; }
    });
    assert.match(event.message, reopen);
    assert.equal(notices.length, 1);
    assert.equal(window.location.href, 'http://localhost:5000/');
});

test('an expired VS Code panel still asks to reopen the panel', async t => {
    const { app } = appWithRealApiCall(t, { status: 401 });
    window.__viberails_VSCODE__ = true;
    t.mock.method(console, 'error', () => {});
    await assert.rejects(app.apiCall('/api/v1/context', 'GET', null, { showLoading: false }), /reopen the VibeRails panel/);
    assert.equal(window.location.href, 'http://localhost:5000/');
});

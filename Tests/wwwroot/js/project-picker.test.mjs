import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    folderNotice, isNotAProject, openProjectPicker, recentProjectsHtml, shouldOfferProjectPicker
} from '../../../VibeRails/wwwroot/js/modules/project-picker.js';

// VB-0JWK0-467: the Start menu shortcut starts Vibe Rails in the profile folder. There the
// dashboard offers to open a project, never to initialize Git, and the server decides which
// folders those are.
const HOME = 'C:\\Users\\tester';
const PROJECT = 'C:\\source\\my-app';
const outside = { launchDirectory: HOME, canBeProject: false, isActiveRootBackend: true };
const plainFolder = { launchDirectory: PROJECT, canBeProject: true, isActiveRootBackend: true };
const RECENT = [{ name: 'my-app', path: PROJECT, lastUsedUtc: '2026-12-01T10:00:00Z' }];

const realm = ['document', 'window', 'sessionStorage'].map(name => [name, Object.getOwnPropertyDescriptor(globalThis, name)]);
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
// and the modal chrome around it.
function harness(t, { configs = outside, recent = RECENT, open = async () => ({ directory: PROJECT, closeThisWindow: false }), pick } = {}) {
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
        leaveForAnotherWindow: heading => calls.push(['leave', heading])
    };
    setGlobal('document', { querySelector: selector => selector === '#modal-container [data-project-picker]' && host.isConnected ? host : null });
    const click = async (selector, dataset = {}) => {
        listeners.click({ target: { closest: candidate => candidate === selector ? { dataset } : null } });
        await settle();
    };
    return { app, calls, toasts, modals, host, list, status, buttons, title, chrome, click, stored };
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

test('choosing a project starts it and hands this window over when the server says so', async t => {
    const h = harness(t, { open: async () => ({ directory: PROJECT, closeThisWindow: true }) });
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.deepEqual(h.calls[1], ['/api/v1/git/open-directory', 'POST', { directory: PROJECT },
        { showLoading: false, preferErrorResponseMessage: true }]);
    assert.deepEqual(h.calls.at(-1), ['leave', 'my-app opened in a new tab']);
    assert.equal(h.title.textContent, 'Project opened');
    assert.equal(h.chrome.closeButton, false);
    assert.match(h.host.innerHTML, /Vibe Rails opened <code>C:\\source\\my-app<\/code> in a new browser tab\./);
    assert.match(h.host.innerHTML, /This tab is finished\. You can close it\./);
    // Nothing is behind the dialog any more: Escape and Close are refused.
    assert.equal(h.app.closeModal(), false);
    assert.equal(h.toasts.length, 0);
});

test('the VS Code panel is never handed over: the extension owns its backend', async t => {
    const h = harness(t, { open: async () => ({ directory: PROJECT, closeThisWindow: true }) });
    globalThis.window.__viberails_VSCODE__ = true;
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.equal(h.calls.at(-1), 'close');
    assert.ok(!h.calls.some(call => call[0] === 'leave'));
    assert.equal(h.toasts.length, 1);
});

test('a window that keeps running closes the dialog and says where the project opened', async t => {
    const h = harness(t, { configs: plainFolder });
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.equal(h.calls.at(-1), 'close');
    assert.deepEqual(h.toasts, [['Project opened', 'my-app opened in a new browser tab.', 'success']]);
    assert.ok(!h.calls.some(call => call[0] === 'leave'));
});

test('a refused folder shows the server reason and leaves the dialog usable', async t => {
    const reason = 'Desktop holds personal or system files, so it cannot be opened as a project. Choose the folder inside it that holds your code.';
    const h = harness(t, { open: async () => { throw new Error(reason); } });
    openProjectPicker(h.app);
    await settle();
    await h.click('[data-project-index]', { projectIndex: '0' });
    assert.equal(h.status.textContent, reason);
    assert.equal(h.status.isError, true);
    assert.ok(h.buttons.every(button => !button.disabled));
    assert.equal(h.app.closeModal(), undefined, 'the dialog closes again');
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
    assert.deepEqual(chosen.calls[2].slice(0, 3), ['/api/v1/git/open-directory', 'POST', { directory: 'D:\\work\\site' }]);

    const canceled = harness(t, { pick: { canceled: true, path: null, kind: null, name: null } });
    openProjectPicker(canceled.app);
    await settle();
    await canceled.click('[data-project-picker-browse]');
    assert.ok(!canceled.calls.some(call => call[0] === '/api/v1/git/open-directory'));
});

test('a failed recent-projects read still leaves Browse', async t => {
    const h = harness(t);
    h.app.apiCall = async () => { throw new Error('offline'); };
    openProjectPicker(h.app);
    await settle();
    assert.match(h.list.innerHTML, /Recent projects are unavailable/);
});

test('the dashboard asks the server which folders can be a project and has no copy of that rule', () => {
    const app = readFileSync('VibeRails/wwwroot/app.js', 'utf8');
    assert.doesNotMatch(app, /_isDangerousDirectory|program files|webkitdirectory/i,
        'the client-side folder check and the upload folder picker are gone');
    assert.match(app, /const notice = folderNotice\(this\.data\.configs\);/);
    assert.match(app, /if \(shouldOfferProjectPicker\(this\)\) openProjectPicker\(this\);/);
    // The new dashboard signs itself in: no link from the open route is ever followed here.
    assert.doesNotMatch(app, /result\??\.url|window\.open\(result/);
    const picker = readFileSync('VibeRails/wwwroot/js/modules/project-picker.js', 'utf8');
    assert.doesNotMatch(picker, /window\.open|location\.(href|assign|replace)|\.url\b/);
});

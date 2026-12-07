// Open a project (VB-0JWK0-467). The Start menu shortcut starts Vibe Rails in the user's profile
// folder, which is not a project: Git must never be initialized there and an AI CLI should not be
// pointed at it. This module owns what the dashboard says about its launch folder and the dialog
// that opens a real project. The server decides which folders count (context.canBeProject).
import { escapeHtml, formatRelativeTime, getProjectNameFromPath } from './utils.js';

const RECENT_API = '/api/v1/projects/recent';
const OPEN_API = '/api/v1/git/open-directory';
const DISMISSED_KEY = 'viberails.projectPicker.dismissed';

/** True in a folder that holds personal or system files rather than one project. */
export function isNotAProject(configs) {
    return configs?.canBeProject === false;
}

/**
 * What the bar above the app says about the launch folder. A folder that cannot be a project
 * gets no Git warning and no offer to initialize Git: it gets an offer to open a project.
 */
export function folderNotice(configs) {
    const folder = configs?.launchDirectory || 'Unknown directory';
    return isNotAProject(configs)
        ? {
            title: 'No project open.',
            before: 'Vibe Rails is running in',
            folder,
            after: ', which is not a project folder.',
            openLabel: 'Open a project',
            canInitGit: false
        }
        : {
            title: 'No git repository here.',
            before: 'Running against',
            folder,
            after: ' — git-only features (sandboxes, diffs, rules) are unavailable.',
            openLabel: 'Open a different folder',
            canInitGit: true
        };
}

/** The VS Code panel: the extension owns that backend and the folder it runs in. */
function inVsCode() {
    return Boolean(globalThis.window?.__viberails_VSCODE__);
}

/**
 * A browser keeps one Vibe Rails sign-in for all of localhost, so the tab of the dashboard this
 * dialog starts takes over the one this page has: opening a project from a browser tab replaces
 * this dashboard. The VS Code panel signs in differently and keeps running beside the new one.
 */
function replacesThisDashboard() {
    return !inVsCode();
}

function wasDismissed() {
    try {
        return globalThis.sessionStorage?.getItem(DISMISSED_KEY) === '1';
    } catch {
        return false;
    }
}

function rememberDismissed() {
    try {
        globalThis.sessionStorage?.setItem(DISMISSED_KEY, '1');
    } catch { /* Private browsing: the dialog returns after a reload. */ }
}

/**
 * Whether to open the dialog as the dashboard starts: only for the dashboard itself, in a folder
 * that cannot be a project, and once per browser tab. VS Code chooses the folder in its webview,
 * and a folder that already is a Git repository was set up on purpose.
 */
export function shouldOfferProjectPicker(app) {
    const configs = app?.data?.configs;
    return isNotAProject(configs)
        && app.data.isInGit !== true
        && configs.isActiveRootBackend !== false
        && !inVsCode()
        && app.currentView !== 'git-guard'
        && !wasDismissed();
}

function rowHtml(project, index) {
    const when = project.lastUsedUtc ? formatRelativeTime(project.lastUsedUtc) : '';
    return `<li><button type="button" class="project-picker-row" data-project-index="${index}">
        <span class="project-picker-name">${escapeHtml(project.name || getProjectNameFromPath(project.path))}</span>
        <span class="project-picker-when">${escapeHtml(when)}</span>
        <span class="project-picker-path">${escapeHtml(project.path)}</span>
    </button></li>`;
}

/** The recent-project list, or the empty state that points at Browse. */
export function recentProjectsHtml(projects, { failed = false } = {}) {
    if (projects.length > 0) {
        return `<ul class="project-picker-rows" aria-label="Recent projects">${projects.map(rowHtml).join('')}</ul>`;
    }
    return `<div class="project-picker-empty">
        <i class="fa-regular fa-folder-open" aria-hidden="true"></i>
        <h4>${failed ? 'Recent projects are unavailable' : 'No recent projects'}</h4>
        <p>Browse for the folder that holds your code.</p>
    </div>`;
}

function dialogHtml(configs) {
    const outside = isNotAProject(configs);
    const intro = outside
        ? `Vibe Rails started in <code>${escapeHtml(configs.launchDirectory || '')}</code>, which is not a project folder. `
        : '';
    return `<div data-project-picker>
        <p class="text-muted">${intro}Choose the folder that holds your code. It opens in a new browser tab${replacesThisDashboard() ? ' and replaces this one' : ''}.</p>
        <div data-project-picker-list><p class="text-muted small" role="status">Loading recent projects…</p></div>
        <p class="small mb-0 mt-3" role="status" aria-live="polite" data-project-picker-status></p>
        <div class="d-flex flex-wrap gap-2 justify-content-end mt-3">
            <button type="button" class="btn btn-outline-secondary" data-action="close-modal">${outside ? 'Continue here' : 'Cancel'}</button>
            <button type="button" class="btn btn-primary" data-project-picker-browse>Browse for a folder</button>
        </div>
    </div>`;
}

/** One open dialog: the recent list, Browse, and the hand-off to the new dashboard. */
class ProjectPicker {
    constructor(app) {
        this.app = app;
        this.projects = [];
        this.busy = false;
        this.handedOff = false;
        this.host = null;
    }

    open() {
        const configs = this.app.data?.configs;
        // Closing is refused while a dashboard is starting, and for good once this one has
        // handed over: the page behind the dialog no longer has a backend.
        const opened = this.app.showModal('Open a project', dialogHtml(configs), {
            beforeClose: () => !this.busy && !this.handedOff,
            onClose: () => { if (isNotAProject(configs)) rememberDismissed(); }
        });
        this.host = opened === false ? null : globalThis.document?.querySelector('#modal-container [data-project-picker]');
        if (!this.host) return false;
        this.host.closest?.('.modal-dialog')?.classList.add('project-picker-dialog');
        this.host.addEventListener('click', event => this.onClick(event));
        void this.loadRecent();
        return true;
    }

    part(name) {
        return this.host.querySelector(`[data-project-picker-${name}]`);
    }

    async loadRecent() {
        let failed = false;
        try {
            const result = await this.app.apiCall(RECENT_API, 'GET', null, { showLoading: false });
            this.projects = Array.isArray(result?.projects) ? result.projects : [];
        } catch {
            failed = true;
        }
        if (this.host.isConnected && !this.handedOff) {
            this.part('list').innerHTML = recentProjectsHtml(this.projects, { failed });
        }
    }

    onClick(event) {
        const row = event.target.closest('[data-project-index]');
        if (row) {
            void this.openFolder(this.projects[Number(row.dataset.projectIndex)]?.path);
        } else if (event.target.closest('[data-project-picker-browse]')) {
            void this.browse();
        }
    }

    async browse() {
        if (this.busy) return;
        const picked = await this.app.pickFileSystemEntry({ mode: 'directory', title: 'Open a project folder' });
        if (!picked?.canceled && picked?.path) await this.openFolder(picked.path);
    }

    setBusy(busy, message = '', isError = false) {
        this.busy = busy;
        for (const control of this.host.querySelectorAll('button')) control.disabled = busy;
        const status = this.part('status');
        status.textContent = message;
        status.classList.toggle('text-danger', isError);
    }

    async openFolder(path) {
        if (!path || this.busy) return;
        const replace = replacesThisDashboard();
        this.setBusy(true, `Starting Vibe Rails in ${path}…`);
        // The new tab can take this browser's sign-in before the answer arrives. The backend
        // is asked now to stop itself afterwards; this page could not ask it later.
        if (replace) this.app.beginHandOff();
        try {
            const result = await this.app.apiCall(OPEN_API, 'POST', { directory: path, replaceThisWindow: replace },
                { showLoading: false, preferErrorResponseMessage: true });
            this.finish(result?.directory || path, result?.closeThisWindow === true);
        } catch (error) {
            // Nothing started, so nothing took the sign-in: this dashboard carries on.
            if (replace) this.app.cancelHandOff();
            if (this.host.isConnected) {
                this.setBusy(false, error?.message || 'Vibe Rails could not open that folder.', true);
            } else {
                this.busy = false;
            }
        }
    }

    finish(directory, closeThisWindow) {
        const name = getProjectNameFromPath(directory);
        if (!closeThisWindow) {
            this.app.cancelHandOff();
            this.busy = false;
            this.app.closeModal();
            this.app.showToast('Project opened', `${name} opened in a new browser tab.`, 'success');
            return;
        }
        // The new dashboard has its own tab and this browser's sign-in, and this backend is
        // stopping itself. Nothing more is sent from here. A browser will not let a page close
        // a tab it did not open, so say so.
        this.handedOff = true;
        const dialog = this.host.closest?.('.modal-content');
        const title = dialog?.querySelector('.modal-title');
        if (title) title.textContent = 'Project opened';
        dialog?.querySelector('.btn-close')?.remove();
        this.host.innerHTML = `<p>Vibe Rails opened <code>${escapeHtml(directory)}</code> in a new browser tab.</p>
            <p class="text-muted mb-0" role="status">This tab is finished. You can close it.</p>`;
        this.app.leaveForAnotherWindow(`${name} opened in a new tab`);
    }
}

/** Opens the dialog; false when a dialog with unsaved work stayed open instead. */
export function openProjectPicker(app) {
    return new ProjectPicker(app).open();
}

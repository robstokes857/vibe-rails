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

function desktopOpener() {
    const open = globalThis.window?.__viberails_openProject__;
    return !inVsCode() && typeof open === 'function' ? open : null;
}

/** Only Studio's authenticated dashboard receives this capability from the preload. */
export function isStudio() {
    return !!desktopOpener();
}

export function showStudioSetup() {
    return isStudio() && globalThis.window.__viberails_firstRun__ === true;
}

/**
 * A browser keeps one Vibe Rails sign-in for all of localhost, so the tab of the dashboard this
 * dialog starts takes over the one this page has: opening a project from a browser tab replaces
 * this dashboard. The VS Code panel signs in differently and keeps running beside the new one.
 */
function replacesThisDashboard() {
    return !inVsCode() && !desktopOpener();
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
    const target = desktopOpener() ? 'its own window'
        : `a new browser tab${replacesThisDashboard() ? ' and replaces this one' : ''}`;
    return `<div data-project-picker>
        <div data-project-picker-existing>
        <p class="text-muted">${intro}Choose the folder that holds your code. It opens in ${target}.</p>
        <div data-project-picker-list><p class="text-muted small" role="status">Loading recent projects…</p></div>
        <div class="d-flex gap-2 flex-wrap mt-3">
            <button type="button" class="btn btn-secondary" data-project-picker-create>Create project</button>
            <button type="button" class="btn btn-secondary" data-project-picker-clone>Clone from GitHub</button>
        </div>
        <div class="d-flex flex-wrap gap-2 justify-content-end mt-3">
            <button type="button" class="btn btn-outline-secondary" data-action="close-modal">${outside ? 'Continue here' : 'Cancel'}</button>
            <button type="button" class="btn btn-primary" data-project-picker-browse>Browse for a folder</button>
        </div>
        </div>
        <form data-project-picker-form hidden>
            <div data-project-picker-remote class="mb-3">
                <label class="form-label" for="project-repo">GitHub repository URL</label>
                <input class="form-control" id="project-repo" type="url" placeholder="https://github.com/owner/project"
                    autocomplete="off" spellcheck="false" aria-describedby="project-access" data-project-picker-url>
                <small id="project-access" class="form-text">Use a public repository or one Git can already access. Leave passwords and tokens out of the URL.</small>
            </div>
            <label class="form-label" for="project-name">New folder name</label>
            <input class="form-control mb-3" id="project-name" required maxlength="100" data-project-picker-name>
            <label class="form-label" for="project-parent">Create inside</label>
            <div class="d-flex gap-2">
                <input class="form-control" id="project-parent" required spellcheck="false" data-project-picker-parent>
                <button type="button" class="btn btn-secondary flex-shrink-0" data-project-picker-location>Browse</button>
            </div>
            <div class="d-flex flex-wrap gap-2 justify-content-end mt-3">
                <button type="button" class="btn btn-outline-secondary" data-project-picker-back>Back</button>
                <button type="submit" class="btn btn-primary" data-project-picker-submit></button>
            </div>
        </form>
        <p class="small mb-0 mt-3 text-break" role="status" aria-live="polite" data-project-picker-status></p>
    </div>`;
}

/** One open dialog: the recent list, Browse, and the hand-off to the new dashboard. */
class ProjectPicker {
    constructor(app) {
        this.app = app;
        this.projects = [];
        this.created = [];
        this.busy = false;
        this.handedOff = false;
        this.host = null;
    }

    open() {
        const configs = this.app.data?.configs;
        // Closing is refused while a dashboard is starting, and for good once this one has
        // handed over: the page behind the dialog no longer has a backend.
        const opened = this.app.showModal('Open a project', dialogHtml(configs), {
            beforeClose: () => {
                // Escape and the close button also stop a clone. Keep the form for retry.
                this.cloneRequest?.abort();
                return !this.busy && !this.handedOff;
            },
            onClose: () => { if (isNotAProject(configs)) rememberDismissed(); }
        });
        this.host = opened === false ? null : globalThis.document?.querySelector('#modal-container [data-project-picker]');
        if (!this.host) return false;
        this.host.closest?.('.modal-dialog')?.classList.add('project-picker-dialog');
        this.host.addEventListener('click', event => this.onClick(event));
        this.host.addEventListener('submit', event => {
            event.preventDefault();
            void this.create();
        });
        this.host.addEventListener('input', event => {
            if (event.target === this.part('url') && !this.nameEdited) {
                const url = event.target.value.trim().replace(/\/$/, '');
                this.part('name').value = url.split('/').at(-1).replace(/\.git$/i, '');
            }
            if (event.target === this.part('name')) this.nameEdited = !!event.target.value;
        });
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
            const recent = Array.isArray(result?.projects) ? result.projects : [];
            this.projects = [...this.created, ...recent.filter(p => !this.created.some(f => f.path === p.path))];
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
        } else if (event.target.closest('[data-project-picker-create]')) {
            this.showForm('create');
        } else if (event.target.closest('[data-project-picker-clone]')) {
            this.showForm('clone');
        } else if (event.target.closest('[data-project-picker-back]')) {
            if (this.cloneRequest) this.cloneRequest.abort();
            else this.showForm(null);
        } else if (event.target.closest('[data-project-picker-location]')) {
            void this.browse(true);
        }
    }

    showForm(mode) {
        if (this.busy) return;
        this.setBusy(false);
        this.part('existing').hidden = !!mode;
        this.part('form').hidden = !mode;
        if (!mode) {
            this.part(this.mode).focus();
            this.mode = null;
            return;
        }
        this.mode = mode;
        this.nameEdited = false;
        this.part('form').reset();
        const clone = mode === 'clone';
        this.part('remote').hidden = !clone;
        this.part('url').required = clone;
        const configs = this.app.data.configs;
        this.part('parent').value = configs?.newProjectParent ?? (configs?.isInGit ? '' : configs?.launchDirectory || '');
        this.part('submit').textContent = clone ? 'Clone from GitHub' : 'Create project';
        this.part(clone ? 'url' : 'name').focus();
    }

    async create() {
        if (!this.mode || this.busy) return;
        const clone = this.mode === 'clone';
        const body = { parent: this.part('parent').value, name: this.part('name').value.trim() };
        if (clone) body.gitHubUrl = this.part('url').value.trim();
        this.setBusy(true, clone ? 'Cloning from GitHub…' : 'Creating project…');
        if (clone) {
            this.cloneRequest = new AbortController();
            const back = this.part('back');
            back.textContent = 'Cancel clone';
            back.disabled = false;
            back.focus();
        }
        let result;
        try {
            result = await this.app.apiCall('/api/v1/projects/create', 'POST', body,
                { showLoading: false, preferErrorResponseMessage: true, signal: this.cloneRequest?.signal });
            this.cloneRequest?.signal.throwIfAborted();
        } catch (error) {
            if (this.cloneRequest?.signal.aborted) this.setBusy(false, 'Clone canceled.');
            else this.setBusy(false, error.message || 'Could not create the project.', true);
            return;
        } finally {
            this.cloneRequest = null;
            this.part('back').textContent = 'Back';
        }
        if (!this.host.isConnected) return;
        // If launching is refused (e.g. a browser has a running terminal), the folder
        // already exists. Offer to reopen it without asking Git to clone again.
        this.busy = false;
        this.showForm(null);
        this.created.unshift({ path: result.directory });
        this.projects.unshift(this.created[0]);
        this.part('list').innerHTML = recentProjectsHtml(this.projects);
        await this.openFolder(result.directory);
    }

    async browse(location = false) {
        if (this.busy) return;
        const title = location ? 'Choose a parent folder' : 'Open a project folder';
        const picked = await this.app.pickFileSystemEntry({ mode: 'directory', title });
        if (picked?.canceled || !picked?.path || !this.host.isConnected) return;
        if (location) this.part('parent').value = picked.path;
        else await this.openFolder(picked.path);
    }

    setBusy(busy, message = '', isError = false) {
        this.busy = busy;
        for (const control of this.host.querySelectorAll('button')) control.disabled = busy;
        for (const input of this.host.querySelectorAll('input')) input.readOnly = busy;
        const status = this.part('status');
        status.textContent = message;
        status.classList.toggle('text-danger', isError);
    }

    async openFolder(path) {
        if (!path || this.busy) return;
        const desktop = desktopOpener();
        if (desktop) {
            this.setBusy(true, `Opening ${path}…`);
            try {
                const failure = await desktop(path);
                if (failure) this.setBusy(false, failure, true);
                else {
                    this.busy = false;
                    if (this.host.isConnected) this.app.closeModal();
                }
            } catch {
                this.setBusy(false, 'Could not open this project. Try again.', true);
            }
            return;
        }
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

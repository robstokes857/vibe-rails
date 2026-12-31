import { BoardApi } from './board-api.js';
import { QualitySourceEditor } from './code-report/source-editor.js';
import { readWorkingTreeDiff } from './code-report/working-tree-diff.js';
import { getFileTypeVisual } from './file-type-icons.js';
import { ensureMonaco } from './monaco-loader.js';
import { toProjectRelativePath } from './board-file-refs.js';
import { isNotAProject, openProjectPicker, showStudioSetup } from './project-picker.js';
import { escapeHtml as esc, getProjectNameFromPath } from './utils.js';

function message(text, failed = false) {
    const node = document.createElement('p');
    node.className = failed ? 'files-message text-danger' : 'files-message';
    node.setAttribute('role', 'status');
    node.textContent = text;
    return node;
}

function changeLabel(file) {
    const stage = file.staged && file.unstaged ? 'Staged and unstaged' : file.staged ? 'Staged' : 'Unstaged';
    return file.status === 'untracked' ? 'Untracked' : `${stage} · ${file.status}`;
}

// Studio owns this markup and stylesheet. The browser and VS Code never mount a
// hidden copy and the dashboard router never needs to know which tool is open.
const tools = {
    files: ['Explorer', 'M14 3H4v14h3M9 7h7l4 4v10H9zM16 7v5h4'],
    changes: ['Source control', 'M6 8v8M6 15c0-6 12-1 12-7M9 5a3 3 0 1 1-6 0 3 3 0 1 1 6 0M9 19a3 3 0 1 1-6 0 3 3 0 1 1 6 0M21 5a3 3 0 1 1-6 0 3 3 0 1 1 6 0'],
    history: ['History', 'M3 4v6h6M3.4 10A9 9 0 1 1 5 18M12 7v5l3 2']
};

function iconButton(label, path, attributes) {
    return `<button class="studio-tool" type="button" title="${label}" aria-label="${label}" ${attributes}>
        <svg viewBox="0 0 24 24" aria-hidden="true"><path d="${path}"/></svg>
    </button>`;
}

function sidebarMarkup() {
    return `<div class="studio-activity" role="group" aria-label="Project tools">
            ${Object.entries(tools).map(([key, [name, path]]) =>
                iconButton(name, path, `data-list="${key}" aria-controls="studio-panel" aria-pressed="false"`)).join('')}
            ${iconButton('Open a project', 'M3 18V5h7l2 3h9v4M3 19l3-7h16l-4 7z', 'data-open-project')}
        </div>
        <div class="files-shade" hidden></div>
        <section id="studio-panel" class="files-panel" aria-labelledby="studio-tool-title" hidden>
            <header>
                <h2 id="studio-tool-title"></h2>
                ${iconButton('Refresh', 'M21 4v6h-6M21 10a9 9 0 1 0-1 7', 'data-files-refresh')}
                ${iconButton('Collapse sidebar', 'M6 6l12 12M18 6 6 18', 'data-collapse')}
            </header>
            <div class="files-project" data-project-name></div>
            <label class="files-search" hidden>
                <span class="visually-hidden">Find a file</span>
                <i class="fa-solid fa-magnifying-glass" aria-hidden="true"></i>
                <input type="search" class="form-control" maxlength="256" placeholder="Find a file">
            </label>
            <div class="files-list" data-tree hidden></div>
            <div class="files-list" data-results hidden></div>
            <div class="files-list" data-changes hidden></div>
            <div class="files-list" data-history hidden></div>
            <div class="files-resize" role="separator" aria-label="Sidebar width" aria-orientation="vertical"
                aria-valuemin="220" aria-valuemax="460" aria-valuenow="280" tabindex="0"></div>
        </section>
        <section class="files-reader" aria-label="File preview" hidden>
            <header class="files-caption">
                ${iconButton('Back to list', 'M11 5l-7 7 7 7M4 12h16', 'data-files-back')}
                <img width="16" height="16" alt="" data-file-icon>
                <strong data-file-path></strong>
                ${iconButton('Close preview', 'M6 6l12 12M18 6 6 18', 'data-files-close')}
            </header>
            <div class="quality-source-editor" data-source-editor></div>
            <div role="status" data-source-status></div>
        </section>`;
}

export async function mountStudioFiles(app) {
    const style = document.createElement('link');
    style.rel = 'stylesheet';
    style.href = window.__viberails_asset_url__('js/modules/files-git.css');
    await new Promise((resolve, reject) => {
        style.onload = resolve;
        style.onerror = reject;
        document.head.append(style);
    });
    return new StudioFiles(app);
}

class StudioFiles {
    constructor(app) {
        this.app = app;
        this.root = document.createElement('aside');
        this.root.className = 'studio-files';
        this.root.setAttribute('aria-label', 'Files & Git');
        this.root.innerHTML = sidebarMarkup();
        this.main = document.querySelector('.app-layout > .app-main');
        this.main.before(this.root);
        this.panel = this.find('.files-panel');
        this.reader = this.find('.files-reader');
        this.search = this.find('input[type=search]');
        this.compact = matchMedia('(max-width: 999px)');
        this.narrow = matchMedia('(max-width: 767px)');
        this.compact.onchange = () => this.syncLayout();
        this.narrow.onchange = () => this.syncLayout();
        this.find('[data-open-project]').onclick = () => openProjectPicker(app);
        this.find('[data-files-refresh]').onclick = () => this.refresh();
        this.find('[data-collapse]').onclick = this.find('.files-shade').onclick = () => this.collapse();
        this.find('[data-files-back]').onclick = this.find('[data-files-close]').onclick = () => this.closePreview();
        this.search.oninput = () => this.searchFiles();
        for (const button of this.root.querySelectorAll('[data-list]')) {
            button.onclick = () => {
                if (this.narrow.matches && this.selected) this.closePreview(false);
                else if (!this.panel.hidden && this.list === button.dataset.list) return this.collapse();
                this.showList(button.dataset.list);
            };
        }
        this.root.onkeydown = event => {
            if (event.key !== 'Escape' || event.defaultPrevented || event.target.closest('input, .monaco-editor')) return;
            event.preventDefault();
            if (this.selected) this.closePreview();
            else if (!this.panel.hidden) this.collapse();
        };
        this.enableResize();
        this.requests = new AbortController();
        this.setProject(app.data.configs);
        if (this.project && !this.compact.matches && !showStudioSetup()) this.showList('files');
    }

    find(selector) { return this.root.querySelector(selector); }

    setProject(configs) {
        this.project = isNotAProject(configs) ? null : configs?.rootPath || configs?.launchDirectory;
        this.isInGit = Boolean(configs?.isInGit);
        const heading = this.find('[data-project-name]');
        heading.textContent = this.project ? getProjectNameFromPath(this.project) : 'No project open';
        heading.title = this.project || '';
        this.find('[data-files-refresh]').hidden = !this.project;
    }

    enableResize() {
        const handle = this.find('.files-resize');
        const resize = width => {
            const value = Math.max(220, Math.min(460, Math.round(width)));
            this.root.style.setProperty('--studio-panel-width', value + 'px');
            handle.setAttribute('aria-valuenow', value);
        };
        handle.onpointerdown = event => {
            if (event.button === 0) handle.setPointerCapture(event.pointerId);
        };
        handle.onpointermove = event => {
            if (handle.hasPointerCapture(event.pointerId)) resize(event.clientX - this.panel.getBoundingClientRect().left);
        };
        handle.ondblclick = () => resize(280);
        handle.onkeydown = event => {
            if (!['ArrowLeft', 'ArrowRight'].includes(event.key)) return;
            event.preventDefault();
            resize(this.panel.offsetWidth + (event.key === 'ArrowLeft' ? -16 : 16));
        };
    }

    // A file preview covers the shared workspace without tearing down a terminal,
    // draft or scroll position. The top bar stays usable for normal navigation.
    syncLayout() {
        const overlay = this.compact.matches && !this.panel.hidden;
        this.find('.files-shade').hidden = !overlay || !!this.selected;
        this.main.inert = overlay || !!this.selected;
        this.root.classList.toggle('files-reading', !!this.selected);
    }

    onNavigate() {
        this.closePreview(false);
        if (this.compact.matches && !this.panel.hidden) this.collapse(false);
    }

    collapse(focus = true) {
        this.panel.hidden = true;
        const button = this.find('[aria-pressed="true"]');
        button?.setAttribute('aria-pressed', 'false');
        if (focus) button?.focus({ preventScroll: true });
        this.syncLayout();
    }

    closePreview(focus = true) {
        if (!this.selected) return;
        this.editor.destroy();
        this.editor = null;
        this.reader.hidden = true;
        this.find('[data-source-editor]').replaceChildren();
        this.selected = null;
        this.syncLayout();
        const row = this.find('.files-list:not([hidden]) [aria-current="true"]');
        if (focus) {
            const target = row?.getClientRects().length ? row : this.find(`[data-list="${this.list}"]`);
            target.focus({ preventScroll: true });
        }
        this.root.querySelectorAll('[aria-current]').forEach(item => item.removeAttribute('aria-current'));
    }

    async refresh() {
        const button = this.find('[data-files-refresh]');
        button.disabled = true;
        try {
            const configs = await this.get('/api/v1/context');
            const previous = this.project;
            this.setProject(configs);
            if (this.project !== previous) {
                this.closePreview(false);
                this.search.value = '';
            }
            clearTimeout(this.timer);
            this.lookup?.abort();
            this.requests.abort();
            this.requests = new AbortController();
            for (const list of this.root.querySelectorAll('.files-list')) list.replaceChildren();
            if (!this.panel.hidden) this.showList(this.list);
            if (this.selected) this.preview(this.selected.path, this.selected.change, false);
        } catch (error) {
            this.app.showError(`Could not refresh the project. ${error.message}`);
        } finally {
            button.disabled = false;
        }
    }

    showList(name) {
        this.list = name;
        this.panel.hidden = false;
        this.find('h2').textContent = tools[name][0];
        for (const button of this.root.querySelectorAll('[data-list]')) {
            button.setAttribute('aria-pressed', String(name === button.dataset.list));
        }
        this.syncLayout();
        this.find('.files-search').hidden = name !== 'files' || !this.isInGit;
        for (const list of this.root.querySelectorAll('.files-list')) list.hidden = true;
        if (!this.project) {
            const empty = this.find('[data-tree]');
            empty.hidden = false;
            empty.replaceChildren(message('Open a project to browse files and Git history.'));
            const open = document.createElement('button');
            open.type = 'button';
            open.className = 'btn btn-secondary';
            open.textContent = 'Open a project';
            open.onclick = () => openProjectPicker(this.app);
            empty.append(open);
        } else if (name === 'files') {
            const tree = this.find('[data-tree]');
            if (!tree.childElementCount) void this.loadDirectory(tree, this.project);
            this.searchFiles();
        } else {
            const panel = this.find(`[data-${name}]`);
            panel.hidden = false;
            if (!panel.childElementCount) void this.loadGit(panel, name);
        }
    }

    async get(url) {
        return this.app.apiCall(url, 'GET', null, {
            signal: this.requests.signal, showLoading: false, preferErrorResponseMessage: true
        });
    }

    fileRow(path, name, change) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'files-row';
        button.title = change?.originalPath ? `${change.originalPath} → ${path}` : path;
        const label = change ? `<small>${esc(changeLabel(change))}</small>` : '';
        button.innerHTML = `<img width="16" height="16" alt="" src="${esc(getFileTypeVisual(path).iconPath)}">
            <span>${esc(name)}${label}</span>`;
        if (change) {
            const counts = change.binary ? 'Binary' : change.additions == null && change.deletions == null ? ''
                : `<ins>+${esc(change.additions ?? 0)}</ins> <del>−${esc(change.deletions ?? 0)}</del>`;
            if (counts) button.insertAdjacentHTML('beforeend', `<small class="files-counts">${counts}</small>`);
        }
        if (this.selected?.path === path && Boolean(this.selected.change) === Boolean(change)) button.setAttribute('aria-current', 'true');
        button.onclick = () => this.preview(path, change, true, button);
        return button;
    }

    async loadDirectory(group, directory = '', parent = '', cursor = '') {
        const { signal } = this.requests;
        const pending = message('Reading folder…');
        group.append(pending);
        const query = new URLSearchParams({ includeHidden: 'true' });
        if (directory) query.set('path', directory);
        if (cursor) query.set('cursor', cursor);
        try {
            const page = await this.get(`/api/v1/filesystem/entries?${query}`);
            if (signal.aborted) return;
            const fragment = document.createDocumentFragment();
            for (const entry of page.entries) {
                // Git metadata is not a project file. Never follow a link out of the checkout.
                if (entry.name.toLowerCase() === '.git') continue;
                const path = parent + entry.name;
                if (entry.isSymbolicLink) {
                    fragment.append(message(`${entry.name} · Link unavailable`));
                } else if (entry.kind === 'directory') {
                    const folder = document.createElement('details');
                    folder.innerHTML = `<summary>${esc(entry.name)}</summary><div></div>`;
                    const children = folder.lastElementChild;
                    folder.ontoggle = () => {
                        if (!signal.aborted && folder.open && !children.childElementCount) {
                            void this.loadDirectory(children, entry.path, path + '/');
                        }
                    };
                    folder.open = Boolean(this.selected?.path.startsWith(path + '/'));
                    fragment.append(folder);
                } else {
                    fragment.append(this.fileRow(path, entry.name));
                }
            }
            if (page.nextCursor) {
                const more = document.createElement('button');
                more.type = 'button';
                more.className = 'btn btn-link btn-sm';
                more.textContent = 'Show more';
                more.onclick = () => {
                    more.remove();
                    void this.loadDirectory(group, directory, parent, page.nextCursor);
                };
                fragment.append(more);
            }
            pending.replaceWith(fragment);
            if (!group.childElementCount) group.append(message('This folder is empty.'));
        } catch (error) {
            if (!signal.aborted) pending.replaceWith(message(`Could not read the folder. ${error.message} Try Refresh.`, true));
        }
    }

    searchFiles() {
        clearTimeout(this.timer);
        this.lookup?.abort();
        const query = this.search.value.trim();
        const results = this.find('[data-results]');
        this.find('[data-tree]').hidden = Boolean(query);
        results.hidden = !query;
        if (!query) return;
        this.lookup = new AbortController();
        const { signal } = this.lookup;
        results.replaceChildren(message('Searching project files…'));
        this.timer = setTimeout(async () => {
            try {
                const { files, truncated } = await BoardApi.searchFilesAsync(query, { signal });
                if (signal.aborted) return;
                results.replaceChildren(...files.map(path => this.fileRow(path, path)));
                if (!files.length) results.append(message('No matching files. Try another name.'));
                if (truncated) results.append(message('Type more of the path to narrow the results.'));
            } catch (error) {
                if (!signal.aborted) results.replaceChildren(message(`Search failed. ${error.message} Try Refresh.`, true));
            }
        }, 200);
    }

    async loadGit(panel, name) {
        if (!this.isInGit) {
            panel.append(message('Open a Git project to see changes and commit history.'));
            return;
        }
        const { signal } = this.requests;
        panel.append(message(name === 'history' ? 'Reading recent commits…' : 'Reading changes…'));
        try {
            const data = await this.get(`/api/v1/code-analyzer/${name}`);
            if (signal.aborted) return;
            if (name === 'history') {
                const commits = data.commits.map(commit => {
                    const date = new Date(commit.dateUtc).toLocaleString();
                    return `<li>${esc(commit.subject)}<small><code title="${esc(commit.sha)}">${esc(commit.sha.slice(0, 8))}</code>
                        ${esc(commit.author)}</small><small>${esc(date)}</small></li>`;
                });
                if (commits.length) panel.innerHTML = `<ol aria-label="Recent commits">${commits.join('')}</ol>`;
                else panel.replaceChildren(message('No commits yet.'));
            } else {
                panel.replaceChildren(...data.files.map(file => this.fileRow(file.path, file.path, file)));
                if (!data.files.length) panel.append(message('No changes since the last commit.'));
                if (data.truncated) panel.prepend(message(`Showing ${data.files.length} of ${data.count} changed files.`));
            }
        } catch (error) {
            if (!signal.aborted) panel.replaceChildren(message(`Could not load ${name}. ${error.message} Try Refresh.`, true));
        }
    }

    openFile(absolutePath) {
        if (!this.project) return false;
        const path = toProjectRelativePath(absolutePath, this.project);
        if (!path || /^(?:[a-z]:|\/)|(?:^|\/)\.\.(?:\/|$)/i.test(path)) return false;
        this.search.value = '';
        this.showList('files');
        this.preview(path);
        return true;
    }

    preview(path, change, focus = true, button) {
        this.editor?.destroy();
        this.selected = { path, change };
        this.root.querySelectorAll('[aria-current]').forEach(row => row.removeAttribute('aria-current'));
        button?.setAttribute('aria-current', 'true');
        this.find('[data-file-path]').textContent = path;
        this.find('[data-file-icon]').src = getFileTypeVisual(path).iconPath;
        this.reader.hidden = false;
        this.syncLayout();
        if (focus) this.find('[data-files-close]').focus({ preventScroll: true });
        const close = () => this.closePreview();
        this.editor = change
            ? new ChangePreview(this.reader, this.app, change)
            : new QualitySourceEditor(this.reader, this.app, path, 'project', close, this.project);
    }
}

/** Changes render in the same pane as source. Both externally supplied Monaco models need disposal. */
class ChangePreview {
    constructor(root, app, change) {
        this.request = new AbortController();
        this.host = root.querySelector('[data-source-editor]');
        this.host.replaceChildren();
        this.status = root.querySelector('[data-source-status]');
        this.status.textContent = 'Loading changes…';
        void this.load(app, change);
    }

    async load(app, change) {
        const { signal } = this.request;
        try {
            const diff = await readWorkingTreeDiff(app, change, signal);
            if (signal.aborted) return;
            const monaco = await ensureMonaco();
            if (signal.aborted) return;
            if (!monaco) throw new Error('The comparison viewer is unavailable.');
            this.editor = monaco.editor.createDiffEditor(this.host, {
                theme: 'viberails-dark', automaticLayout: true, readOnly: true, domReadOnly: true,
                originalEditable: false, minimap: { enabled: false }, scrollBeyondLastLine: false,
                tabFocusMode: true, renderSideBySide: true, useInlineViewWhenSpaceIsLimited: true
            });
            this.original = monaco.editor.createModel(diff.originalContent, diff.language);
            this.modified = monaco.editor.createModel(diff.modifiedContent, diff.language);
            this.editor.setModel({ original: this.original, modified: this.modified });
            this.status.textContent = diff.notice || 'Last commit compared with current files · Read-only';
        } catch (error) {
            if (!signal.aborted) this.status.textContent = `Could not show changes. ${error.message} Try Refresh.`;
        }
    }

    destroy() {
        this.request.abort();
        this.editor?.dispose();
        this.original?.dispose();
        this.modified?.dispose();
    }
}

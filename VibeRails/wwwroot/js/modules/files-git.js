import { BoardApi } from './board-api.js';
import { QualitySourceEditor } from './code-report/source-editor.js';
import { readWorkingTreeDiff } from './code-report/working-tree-diff.js';
import { getFileTypeVisual } from './file-type-icons.js';
import { ensureMonaco } from './monaco-loader.js';
import { isNotAProject, openProjectPicker } from './project-picker.js';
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

/** One mount owns its directory requests, search and at most one editor. */
export class FilesGitView {
    constructor(app, { path } = {}) {
        this.app = app;
        const content = document.getElementById('app-content');
        content.replaceChildren(app.cloneTemplate('files-git-template'));
        this.root = content.querySelector('.files-git-page');
        this.find('[data-open-project]').onclick = () => openProjectPicker(app);
        const { configs } = app.data;
        this.project = configs?.rootPath || configs?.launchDirectory;
        this.isInGit = app.data.isInGit;
        if (!this.project || isNotAProject(configs)) {
            this.find('[data-project-name]').textContent = 'Open a project to browse its files and changes.';
            this.find('[data-files-refresh]').hidden = true;
            this.find('.files-workspace').hidden = true;
            return;
        }
        this.find('[data-project-name]').textContent = app.getCurrentProjectDisplayName();
        this.find('[data-project-name]').title = this.project;
        this.find('[data-files-refresh]').onclick = () => this.refresh();
        this.find('[data-files-back]').onclick = () => {
            this.root.classList.remove('files-reading');
            const target = this.find('.files-list:not([hidden]) [aria-current="true"]');
            (target?.getClientRects().length ? target : this.find('[aria-pressed="true"]')).focus();
        };
        this.search = this.find('input[type=search]');
        this.search.oninput = () => this.searchFiles();
        this.find('.files-choices').onclick = event => {
            const name = event.target.dataset.list;
            if (name) this.showList(name);
        };
        this.requests = new AbortController();
        this.showList('files');
        if (path) this.preview(path);
    }

    find(selector) { return this.root.querySelector(selector); }

    destroy() {
        clearTimeout(this.timer);
        this.requests?.abort();
        this.lookup?.abort();
        this.editor?.destroy();
        this.editor = null;
    }

    async refresh() {
        // Git discovery can finish after the initial context read. Recheck on demand,
        // without changing another view's idea of the current project.
        const refresh = this.find('[data-files-refresh]');
        const { signal } = this.requests;
        refresh.disabled = true;
        try {
            const configs = await this.get('/api/v1/context');
            if (signal.aborted) return;
            const project = configs.rootPath || configs.launchDirectory;
            if (!project || isNotAProject(configs)) throw new Error('Open a project first.');
            this.isInGit = configs.isInGit;
            if (project !== this.project) {
                this.project = project;
                const heading = this.find('[data-project-name]');
                heading.textContent = getProjectNameFromPath(project);
                heading.title = project;
                this.selected = null;
                this.root.classList.remove('files-reading');
                this.find('.files-caption').hidden = true;
            }
        } catch (error) {
            if (!signal.aborted) this.app.showError(`Could not refresh the project. ${error.message}`);
            return;
        } finally {
            refresh.disabled = false;
        }
        this.destroy();
        this.requests = new AbortController();
        for (const list of this.root.querySelectorAll('.files-list')) list.replaceChildren();
        this.showList(this.list);
        if (this.selected) this.preview(this.selected.path, this.selected.change, null, false);
        else this.find('[data-source-editor]').replaceChildren(message('Choose a file or change to preview.'));
    }

    showList(name) {
        this.list = name;
        for (const button of this.root.querySelectorAll('[data-list]')) {
            button.setAttribute('aria-pressed', String(name === button.dataset.list));
        }
        this.find('.files-search').hidden = name !== 'files' || !this.isInGit;
        for (const list of this.root.querySelectorAll('.files-list')) list.hidden = true;
        if (name === 'files') {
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
        button.onclick = () => this.preview(path, change, button);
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

    preview(path, change, button, reveal = true) {
        this.editor?.destroy();
        this.selected = { path, change };
        this.root.querySelectorAll('[aria-current]').forEach(row => row.removeAttribute('aria-current'));
        button?.setAttribute('aria-current', 'true');
        this.find('[data-file-path]').textContent = path;
        this.find('.files-caption').hidden = false;
        if (reveal) {
            this.root.classList.add('files-reading');
            this.find('[data-files-back]').focus({ preventScroll: true });
        }
        this.editor = change
            ? new ChangePreview(this.root, this.app, change)
            : new QualitySourceEditor(this.root, this.app, path, 'project');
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

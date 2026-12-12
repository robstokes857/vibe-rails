// The card dialog's Research section (VIBE-410, DESIGN_SYSTEM.md "Automatic card research"): the
// current research drawn as a comment entry by whoever last changed it, one line when an agent
// removed it, and the History of every change. board-research.js keeps the status line above it and
// board-research-history.js builds the rows and diffs. The Board controller owns the editor and its
// comment renderer and hands them in as `host`:
//   cardId()                         the open card
//   commentHtml(entry, textOptions)  a comment entry's markup
//   avatarHtml(author, size)         an author's avatar, as markup
//   authorLabel(author)              an author's name, as text
//   when(iso)                        a formatted time
//   drawn(element)                   a freshly drawn entry: load its images, clamp long text
//   busy()                           true while the editor is saving, starting or deleting
//   changed()                        the research was removed: read the card again
//   failed(message)                  show an error
import { escapeHtml, confirmDialog } from './utils.js';
import { BoardApi } from './board-api.js';
import { researchView } from './board-research.js';
import { historyRows, historyHtml, diffHtml } from './board-research-history.js';

const LOADING = '<p class="board-editor-muted" role="status">Loading history…</p>';
const LOAD_FAILED = '<p class="text-warning" role="alert">Could not load the history.</p>';
const CONFIRM_DELETE = { title: 'Delete research', message: "Delete this card's research? Agents will no longer receive it.", confirmLabel: 'Delete', danger: true };

export class ResearchSection {
    constructor(root, host) {
        this.root = root;
        this.host = host;
        this.findings = root.querySelector('[data-research-findings]');
        this.history = root.querySelector('[data-research-history]');
        this.list = root.querySelector('[data-research-history-list]');
        this.abort = new AbortController();
        this.rows = [];
        this.deleting = false;
        const listen = { signal: this.abort.signal };
        // The versions are read when History is first opened, and again once the research has changed.
        this.history.addEventListener('toggle', () => this.historyToggled(), listen);
        // Rows come and go with each read. toggle does not bubble, so the list hears it while it is captured.
        this.list.addEventListener('toggle', event => this.rowToggled(event.target), { ...listen, capture: true });
    }

    dispose() {
        this.abort.abort();
    }

    /** Draws the section for `card`: its current research, an agent's removal, or nothing. */
    render(card, textOptions) {
        const view = researchView(card);
        const latest = card?.research?.latest;
        this.root.dataset.researchView = view;
        this.root.dataset.researchOwnerRemoved = String(latest?.text === null && latest.author?.kind === 'user');
        this.root.hidden = !view;
        this.findings.innerHTML = this.entryHtml(view, latest, textOptions);
        if (view === 'findings') this.bindEntry(latest);
        this.host.drawn(this.findings);
        this.renderHistory(view ? card.research : null);
    }

    entryHtml(view, latest, textOptions) {
        if (view === 'removed') return this.removedHtml(latest);
        if (view !== 'findings') return '';
        return this.host.commentHtml({ id: latest.id, author: latest.author, createdAt: latest.createdAt, body: latest.text }, textOptions);
    }

    removedHtml(latest) {
        const who = `Removed by <strong>${escapeHtml(this.host.authorLabel(latest.author))}</strong>`;
        const why = latest.summary ? ` · ${escapeHtml(latest.summary)}` : '';
        return `<p class="board-research-removed">${this.host.avatarHtml(latest.author, 20)}<span>${who} · ${escapeHtml(this.host.when(latest.createdAt))}${why}</span></p>`;
    }

    // The entry is a comment's markup. Its Delete removes the research, and the summary of the
    // change that produced this version sits under the header.
    bindEntry(latest) {
        const remove = this.findings.querySelector('[data-board-delete-comment]');
        if (remove) this.bindDelete(remove, latest.id);
        if (!latest.summary) return;
        const summary = this.root.ownerDocument.createElement('p');
        summary.className = 'board-research-summary';
        summary.textContent = latest.summary;
        this.findings.querySelector('.board-comment-meta')?.after(summary);
    }

    bindDelete(remove, versionId) {
        remove.removeAttribute('data-board-delete-comment');
        remove.dataset.boardDeleteResearch = '';
        remove.setAttribute('aria-label', 'Delete research');
        remove.title = 'Delete research';
        remove.addEventListener('click', () => void this.remove(versionId));
    }

    // History appears once there is more than one version: a single version is the entry above it.
    renderHistory(research) {
        const versions = Number(research?.versions) || 0;
        this.history.hidden = versions < 2;
        if (this.history.hidden) {
            this.history.open = false;
            this.current = null;
            this.rows = [];
            this.list.replaceChildren();
            return;
        }
        this.history.querySelector('[data-research-history-label]').textContent = `History · ${versions} changes`;
        // Unchanged research keeps what the reader has open; a new version is read again.
        if (this.current?.id === research.latest.id && this.current.versions === versions) return;
        this.current = { id: research.latest.id, versions };
        this.rows = [];
        if (this.history.open) void this.loadHistory();
        else this.list.replaceChildren();
    }

    historyToggled() {
        if (this.history.open && this.current && (!this.list.childElementCount || this.list.querySelector('[role="alert"]')))
            void this.loadHistory();
    }

    // A newer version arrived while this read was in flight, or the editor closed: its result is not drawn.
    stale(current) {
        return this.abort.signal.aborted || !this.root.isConnected || this.current !== current;
    }

    async loadHistory() {
        const current = this.current;
        this.list.innerHTML = LOADING;
        try {
            const loaded = await BoardApi.getBoardResearchVersionsAsync(this.host.cardId(), this.abort.signal);
            if (!this.stale(current)) this.drawHistory(loaded?.versions || [], Number(loaded?.total) || 0);
        } catch {
            if (!this.stale(current)) this.list.innerHTML = LOAD_FAILED;
        }
    }

    drawHistory(versions, total) {
        this.rows = historyRows(versions, total);
        this.list.innerHTML = historyHtml(this.rows, total, {
            authorHtml: author => this.authorHtml(author),
            when: iso => this.host.when(iso)
        });
    }

    authorHtml(author) {
        return `${this.host.avatarHtml(author, 18)}<span class="board-research-change-author">${escapeHtml(this.host.authorLabel(author))}</span>`;
    }

    // A row's diff is built the first time the row is opened.
    rowToggled(row) {
        if (!row.open || !row.matches('.board-research-change')) return;
        const diff = row.querySelector('[data-research-diff]');
        const change = this.rows[[...this.list.querySelectorAll('.board-research-change')].indexOf(row)];
        if (change && !diff.childElementCount) diff.innerHTML = diffHtml(change.diff());
    }

    // The owner deletes the research. It is recorded as one more version, so History keeps the text.
    async remove(versionId) {
        if (this.deleting || this.host.busy()) return;
        const cardId = this.host.cardId();
        const live = () => !this.abort.signal.aborted && this.root.isConnected && this.host.cardId() === cardId;
        this.deleting = true;
        try {
            if (!await confirmDialog(CONFIRM_DELETE) || !live() || this.host.busy()) return;
            try {
                await BoardApi.deleteBoardResearchAsync(cardId, versionId);
            } catch (error) {
                if (live()) this.host.failed(error?.message || 'Failed to delete the research.');
            }
            // A conflict means another revision is current. Show it before the owner can try again.
            if (live()) await this.host.changed();
        } finally { this.deleting = false; }
    }
}

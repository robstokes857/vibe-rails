import { escapeHtml } from './utils.js';
import { cardDisplayId } from './board-card-label.js';
import { laneState } from './board-epics.js';
import { dotHtml, laneTagHtml, progressBarHtml, rowPlace, rowPlaceHtml, rowState, rowTitle } from './board-epic-tile.js';

const STORAGE_KEY = 'viberails.board.epics.v1';

const chip = (tone, icon, text) => `<span class="board-epic-chip" data-tone="${tone}"><i class="fa-solid ${icon}" aria-hidden="true"></i>${text}</span>`;

function chipsHtml({ rows, progress }) {
    const count = test => rows.filter(row => row.card && row.state === 'open' && test(row.card)).length;
    const live = count(card => card.live), blocked = count(card => card.blocked), flagged = count(card => card.flagged);
    return (live ? chip('live', 'fa-robot', `${live} working`) : '')
        + (blocked ? chip('blocked', 'fa-ban', `${blocked} blocked`) : '')
        + (flagged ? chip('flagged', 'fa-flag', `${flagged} ${flagged === 1 ? 'needs' : 'need'} you`) : '')
        + (progress.total && progress.done === progress.total ? chip('done', 'fa-check', 'All done') : '');
}

// "Go to agent" and "Start work" are different actions, so a click on a stale button never starts a second agent.
const workButton = (card, action, icon, text) => `<button type="button" class="btn btn-sm btn-outline-success" data-epic-${action}="${escapeHtml(card.id)}"
    aria-label="${text} on ${escapeHtml(cardDisplayId(card))}"><i class="fa-solid ${icon}" aria-hidden="true"></i> ${text}</button>`;

// What a person can do about this card now, or why nothing: only cards of the open project can be started here.
function actionHtml(row, { readOnly, isShared }) {
    const { card } = row;
    if (!card || row.state !== 'open') return '';
    const startable = !readOnly && card.isCurrentProject && !isShared(card.boardId);
    if (card.inDesktopApp) return '<span class="board-epic-note" data-tone="live">In a desktop app</span>';
    if (card.live) return startable ? workButton(card, 'agent', 'fa-terminal', 'Go to agent') : '';
    if (card.blocked) return '<span class="board-epic-note" data-tone="blocked">Blocked</span>';
    if (row.waitsFor) return `<span class="board-epic-note" data-tone="waiting" title="Waits for ${escapeHtml(cardDisplayId(row.waitsFor.card))}">after ${row.waitsFor.number}</span>`;
    return startable && !/review/i.test(card.laneName) ? workButton(card, 'start', 'fa-play', 'Start work') : '';
}

function rowHtml(row, boardId, options) {
    const { card } = row;
    const title = escapeHtml(rowTitle(row));
    return `<li class="board-epic-row board-epic-item" data-state="${rowState(row)}">
        <span class="board-epic-mark">${row.number ?? '•'}</span>${dotHtml(row)}
        <span class="board-key">${escapeHtml(card ? cardDisplayId(card) : row.key)}</span>
        <button type="button" class="board-epic-text" data-epic-open="${escapeHtml(card?.id || '')}" title="${title}" ${card ? '' : 'disabled'}>${title}</button>
        <span class="board-epic-place"><span class="board-epic-lane" title="${escapeHtml(rowPlace(row, boardId))}">${rowPlaceHtml(row, boardId)}</span>
            <span class="board-epic-agent">${card ? options.agentHtml(card) : ''}</span></span>
        <span class="board-epic-action">${actionHtml(row, options)}</span></li>`;
}

export function epicBlockHtml(epic, { open, readOnly, isShared, agentHtml }) {
    const { card, rows, progress } = epic;
    const id = escapeHtml(card.id), title = escapeHtml(card.title);
    return `<section class="board-epic" data-epic-block="${id}" aria-label="${title}">
        <header class="board-epic-head">
            <button type="button" class="board-epic-toggle" data-epic-toggle="${id}" aria-expanded="${open}" aria-controls="board-epic-${id}">
                <i class="fa-solid fa-chevron-right" aria-hidden="true"></i>
                <span class="board-epic-name">${title}</span>
                <span class="board-key">${escapeHtml(cardDisplayId(card))}</span> ${laneTagHtml(card)}</button>
            <span class="board-epic-chips">${chipsHtml(epic)}</span>
            <span class="board-epic-progress">${progressBarHtml(rows)}<span>${progress.done} of ${progress.total} done</span></span>
            ${readOnly ? '' : `<button type="button" class="btn btn-sm btn-outline-secondary" data-epic-add="${id}" aria-label="Add cards to ${title}"><i class="fa-solid fa-plus" aria-hidden="true"></i> Add cards</button>`}
            <button type="button" class="board-icon-btn" data-epic-open="${id}" title="${readOnly ? 'Open' : 'Edit'} epic" aria-label="${readOnly ? 'Open' : 'Edit'} ${title}"><i class="fa-solid ${readOnly ? 'fa-up-right-from-square' : 'fa-pen'}" aria-hidden="true"></i></button>
        </header>
        <ol class="board-epic-rows" id="board-epic-${id}" ${open ? '' : 'hidden'}>${rows.map(row => rowHtml(row, card.boardId, { readOnly, isShared, agentHtml })).join('')}</ol>
    </section>`;
}

/** `isShared` tells a listed card on a read-only board from one that can be started; `agentHtml` draws who has a card. Epics with an agent first, then the most finished. An epic whose own card is in a finished lane folds away at the end. */
export function epicsTabHtml(epics, { isOpen, readOnly = false, isShared = () => false, agentHtml = () => '' }) {
    if (!epics.length) return `<div class="board-epic-empty"><h2>No epics yet</h2>
        <p>An epic is one big piece of work made of several cards. Tick the cards that belong together and give them a name.</p>
        ${readOnly ? '' : '<button type="button" class="btn btn-sm btn-outline-primary" data-epic-new><i class="fa-solid fa-plus" aria-hidden="true"></i> New epic card</button>'}</div>`;
    const live = epic => Number(epic.rows.some(row => row.card?.live));
    const share = epic => epic.progress.done / (epic.progress.total || 1);
    const sorted = [...epics].sort((a, b) => live(b) - live(a) || share(b) - share(a));
    const block = epic => epicBlockHtml(epic, { open: isOpen(epic.card.id), readOnly, isShared, agentHtml });
    const finished = sorted.filter(epic => laneState(epic.card.laneName) !== 'open');
    return sorted.filter(epic => !finished.includes(epic)).map(block).join('') + (finished.length
        ? `<details class="board-epic-finished"><summary>Finished epics (${finished.length})</summary>${finished.map(block).join('')}</details>` : '');
}

/** Lanes | Epics. Which tab shows and which epics are folded is remembered on this computer, like hidden lanes. */
export class BoardEpicsTab {
    constructor(board) {
        this.board = board;
        this.tab = 'lanes';
        this.closed = new Set();
        try {
            const saved = JSON.parse(localStorage.getItem(STORAGE_KEY)) || {};
            if (saved.tab === 'epics') this.tab = 'epics';
            if (Array.isArray(saved.closed)) this.closed = new Set(saved.closed.map(String));
        } catch { /* Start on Lanes. */ }
    }

    save() {
        try { localStorage.setItem(STORAGE_KEY, JSON.stringify({ tab: this.tab, closed: [...this.closed].slice(-200) })); } catch { /* This session only. */ }
    }

    show(tab) {
        if (tab === this.tab) return;
        // A hidden canvas forgets where it was scrolled to.
        if (this.tab === 'lanes') this.scroll = this.board.captureScroll();
        this.tab = tab;
        this.save();
        this.render();
        if (tab === 'lanes' && this.scroll) this.board.restoreScroll(this.scroll);
    }

    render() {
        const { board } = this;
        const host = board.query('[data-board-epics]');
        if (!host) return;
        const picking = board.epicPicker.active;
        // The tab hides the filters and a search with them; both are back with the lanes.
        const shown = this.tab === 'epics' && !picking;
        const epics = [...board.epics.byEpic.values()];
        board.root.classList.toggle('is-epics', shown);
        host.hidden = !shown;
        board.query('[data-board-canvas]').hidden = shown;
        board.query('[data-board-tabs]').hidden = picking;
        board.queryAll('[data-board-tab]').forEach(tab => {
            const selected = tab.dataset.boardTab === this.tab;
            tab.setAttribute('aria-selected', String(selected));
            tab.tabIndex = selected ? 0 : -1;
        });
        board.query('[data-board-epic-total]').textContent = String(epics.length);
        const html = epicsTabHtml(epics, { isOpen: id => !this.closed.has(id), readOnly: Boolean(board.currentBoard()?.shared),
            isShared: id => Boolean(board.boardById(id)?.shared), agentHtml: card => board.cardAgentHtml(card) });
        // Repaint only a change: a poll must not take the focus off a button or close Finished epics.
        if (host === this.host && html === this.html) return;
        const focused = host.contains(document.activeElement) ? document.activeElement : null;
        const finished = host.querySelector('.board-epic-finished')?.open;
        const again = focused && [...focused.attributes].find(attribute => attribute.name.startsWith('data-epic-'));
        host.innerHTML = html;
        this.host = host;
        this.html = html;
        if (finished && host.querySelector('.board-epic-finished')) host.querySelector('.board-epic-finished').open = true;
        if (again) host.querySelector(`[${again.name}="${CSS.escape(again.value)}"]`)?.focus({ preventScroll: true });
    }

    toggle(id) {
        if (this.closed.has(id)) this.closed.delete(id);
        else this.closed.add(id);
        this.save();
        this.render();
    }

    handleClick(event) {
        const target = event.target.closest('[data-board-tab], [data-epic-toggle], [data-epic-open], [data-epic-start], [data-epic-agent], [data-epic-add], [data-epic-new]');
        if (!target) return false;
        const { boardTab, epicToggle, epicOpen, epicStart, epicAgent, epicAdd } = target.dataset;
        if (boardTab) this.show(boardTab);
        else if (epicToggle) this.toggle(epicToggle);
        else if (epicStart) void this.board.startWorkFromFace(epicStart);
        else if (epicAgent) void this.board.goToCardAgent(epicAgent);
        else if (epicOpen !== undefined) { if (epicOpen) void this.board.openEpicCard(epicOpen); }
        else this.board.epicPicker.start(epicAdd ? this.board.epics.byEpic.get(epicAdd)?.card : null);
        return true;
    }

    /** Arrow keys move between the two tabs, as a tab list does. */
    handleKeydown(event) {
        if (!event.target.matches?.('[data-board-tab]') || !['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return false;
        event.preventDefault();
        this.show(event.key === 'Home' ? 'lanes' : event.key === 'End' ? 'epics' : this.tab === 'lanes' ? 'epics' : 'lanes');
        this.board.query(`[data-board-tab="${this.tab}"]`)?.focus();
        return true;
    }
}

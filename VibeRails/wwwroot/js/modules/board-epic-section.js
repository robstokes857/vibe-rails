import { escapeHtml } from './utils.js';
import { cardDisplayId } from './board-card-label.js';
import { BoardApi } from './board-api.js';
import { CardSearchPicker } from './board-card-search-picker.js';
import { epicItem, epicProgress, epicRows } from './board-epics.js';
import { dotHtml, rowPlace, rowPlaceHtml, rowState, rowTitle } from './board-epic-tile.js';

// The card dialog's "Cards in this epic" section (VIBE-443): the list as rows you can order, add to and
// take out of. A saved epic's changes save at once, like Linked cards; a new epic's save with the card.

const ZONES = [['ordered', 'In this order', 'Drag a card here when it has to come before another one.'],
    ['any', 'Any time', 'Cards that can happen any time go here.']];

function sectionHtml() {
    return `<section class="board-block board-epic-edit" aria-labelledby="board-epic-edit-title">
        <h3 class="board-block-label" id="board-epic-edit-title">Cards in this epic <span class="board-count" data-epic-count role="status"></span></h3>
        ${ZONES.map(([name, label, empty]) => `<div class="board-epic-zone-head"><span>${label}</span>${name === 'ordered'
            ? '<button type="button" class="btn btn-sm btn-link" data-epic-order-all hidden></button>' : ''}</div>
        <ol class="board-epic-zone" data-epic-zone="${name}" data-empty="${empty}" aria-label="${label}"></ol>`).join('')}
        <label class="visually-hidden" for="board-epic-add">Add a card</label>
        <input type="search" id="board-epic-add" class="form-control form-control-sm" placeholder="Add a card: type a title or ID"
            maxlength="300" autocomplete="off" data-board-link-search>
        <p class="board-editor-muted" data-board-link-status role="status" aria-live="polite"></p>
        <div class="board-side-list board-epic-results" data-board-link-results></div>
    </section>`;
}

function rowHtml(row, boardId) {
    const id = escapeHtml(row.card ? cardDisplayId(row.card) : row.key), key = escapeHtml(row.key);
    const title = escapeHtml(rowTitle(row));
    return `<li class="board-epic-item board-epic-edit-row" data-epic-key="${key}" data-state="${rowState(row)}">
        <button type="button" class="board-icon-btn board-epic-grip" data-epic-grip="${key}" title="Drag, or use the up and down arrow keys"
            aria-label="Move ${id}. Use the up and down arrow keys."><i class="fa-solid fa-grip-vertical" aria-hidden="true"></i></button>
        <span class="board-epic-mark">${row.number ?? '•'}</span>${dotHtml(row)}
        <span class="board-key">${id}</span>
        <button type="button" class="board-epic-text" data-epic-open-card="${escapeHtml(row.card?.id || '')}" title="${title}" ${row.card ? '' : 'disabled'}>${title}</button>
        <span class="board-epic-lane" title="${escapeHtml(rowPlace(row, boardId))}">${rowPlaceHtml(row, boardId)}${rowState(row) === 'waiting' ? ` <b>after ${row.waitsFor.number}</b>` : ''}</span>
        <button type="button" class="board-icon-btn" data-epic-remove="${key}" title="Take out of the epic" aria-label="Take ${id} out of the epic"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button></li>`;
}

/** A search result (or a loaded card) as a listed card. */
export const listedCard = card => ({ id: card.id, key: card.key, displayId: card.displayId, title: card.title, boardId: card.boardId,
    boardName: card.boardName || '', columnId: card.columnId, laneName: card.laneName ?? card.columnName ?? '', laneColor: card.laneColor || '',
    blocked: Boolean(card.blocked), flagged: Boolean(card.flagged), isCurrentProject: card.isCurrentProject !== false, live: Boolean(card.live) });

const sameItems = (left, right) => JSON.stringify(left) === JSON.stringify(right);
const wire = items => items.map(({ key, ordered }) => ({ key, ordered }));
// A new row says which card was picked, because an older card's key can mean another one in this project.
const wireNew = (items, known) => items.map(({ key, ordered, card }) => known.some(item => item.key === key) || !card ? { key, ordered } : { key, ordered, cardId: card.id });

/** One step up or down. Past either end of the ordered cards, a card gains or loses its place in the order. */
export function moveItem(items, key, step) {
    const ordered = items.filter(item => item.ordered);
    const list = [...ordered, ...items.filter(item => !item.ordered)];
    const at = list.findIndex(item => item.key === key);
    if (at < 0) return items;
    let end = ordered.length;
    // The first any-time card going up, or the last ordered one going down, crosses over without moving.
    const edge = step < 0 ? end : end - 1;
    if (at === edge) end -= step;
    else if (list[at + step]) list.splice(at + step, 0, ...list.splice(at, 1));
    return list.map((item, index) => ({ ...item, ordered: index < end }));
}

/**
 * Mounts the section. `save(items, expected)` stores a saved epic's list and resolves to the list the
 * server now has. For a card that isn't saved yet it resolves to null: the list belongs to the draft,
 * and `items` is read when the card is created. `reload()` resolves to a saved epic's list as it is now.
 */
export class EpicSection {
    constructor(host, { items, card, save, reload = async () => null, isHeld = () => false, openCard, showError, onChange = () => {},
        search = (query, options) => BoardApi.getCardLinkCandidatesAsync(null, query, options) }) {
        this.host = host;
        this.items = items.map(item => ({ ...item }));
        this.card = card;
        this.save = save;
        this.reload = reload;
        this.openCard = openCard;
        this.showError = showError;
        this.onChange = onChange;
        this.isHeld = isHeld;
        this.busy = false;
        this.lifetime = new AbortController();
        host.innerHTML = sectionHtml();
        this.picker = new CardSearchPicker(host, {
            search: async (query, options) => (await search(query, options)).filter(found => found.id !== card.id
                && !this.items.some(item => item.key === found.key || item.card?.id === found.id)),
            onSelect: found => void this.addCard(found),
            isActive: () => !this.held,
            currentBoardId: card.boardId,
            action: 'Add',
            searchOnEmpty: false,
            emptyText: 'No matching cards to add.'
        });
        host.querySelector('[data-board-link-status]').textContent = '';
        host.addEventListener('click', event => this.onClick(event), { signal: this.lifetime.signal });
        host.addEventListener('keydown', event => this.onKeydown(event), { signal: this.lifetime.signal });
        this.render();
        this.bindDrag();
        this.showHeld();
    }

    render() {
        const rows = epicRows(this.items);
        for (const [name] of ZONES) {
            const zone = this.zone(name);
            const html = rows.filter(row => row.ordered === (name === 'ordered')).map(row => rowHtml(row, this.card.boardId)).join('');
            if (zone.innerHTML !== html) zone.innerHTML = html;
        }
        const { done, total } = epicProgress(rows);
        this.host.querySelector('[data-epic-count]').textContent = rows.length ? `${done} of ${total} done` : '';
        const all = this.host.querySelector('[data-epic-order-all]');
        all.hidden = rows.length < 2;
        all.textContent = rows.every(row => row.ordered) ? 'Clear the order' : 'Put all in order';
    }

    zone(name) { return this.host.querySelector(`[data-epic-zone="${name}"]`); }

    /** A list someone else changed, read by the dialog's poll. Never under a drag or a save of our own. */
    update(items) {
        if (this.busy || this.dragging || sameItems(items, this.items)) return;
        const focused = this.host.contains(document.activeElement) ? document.activeElement?.dataset?.epicGrip : null;
        this.items = items.map(item => ({ ...item }));
        this.render();
        if (focused) this.focusGrip(focused);
    }

    /** The list as a request sends it. */
    get cards() { return wireNew(this.items, []); }

    /** True while the list can't be changed: a change is being saved, or the dialog is saving, starting or merging the card with it. */
    get held() { return this.busy || this.isHeld(); }

    change(items) {
        if (this.held || sameItems(wire(items), wire(this.items))) {
            this.render();
            return Promise.resolve(true);
        }
        return this.pending = this.store(items);
    }

    /** Waits for a change that is still on its way. False when it was refused. */
    settled() { return this.busy ? this.pending : Promise.resolve(true); }

    async store(items) {
        const before = this.items;
        this.items = items;
        this.render();
        this.setBusy(true);
        try {
            this.items = await this.save(wireNew(items, before), wire(before)) ?? items;
            this.onChange();
            return true;
        } catch (error) {
            // Said even when the dialog is already closed: the person thinks the change was made.
            this.items = before;
            this.showError(error?.message || 'Could not change the list. Try again.');
            void this.refresh();
            return false;
        } finally {
            if (!this.disposed) {
                this.setBusy(false);
                this.render();
            }
        }
    }

    /** After a refusal, shows the list as someone else left it, so trying again can work. */
    async refresh() {
        try {
            const items = await this.reload();
            if (items && !this.disposed) this.update(items);
        } catch { /* The dialog's own poll reads it again. */ }
    }

    setBusy(busy) {
        this.busy = busy;
        this.showHeld();
    }

    /** The dialog calls this when what it is doing with the card starts or ends. */
    showHeld() {
        if (this.disposed) return;
        this.host.classList.toggle('is-saving', this.held);
        this.sortables?.forEach(sortable => sortable.option('disabled', this.held));
    }

    async addCard(found) {
        const input = this.host.querySelector('[data-board-link-search]');
        this.picker.cancel();
        input.value = '';
        this.host.querySelector('[data-board-link-results]').innerHTML = '';
        this.host.querySelector('[data-board-link-status]').textContent = '';
        // A card joins the way the list is kept: into the order when every card has a place in it.
        const ordered = this.items.length > 0 && this.items.every(item => item.ordered);
        await this.change([...this.items, { ...epicItem(found, ordered), card: listedCard(found) }]);
        if (!this.disposed) input.focus();
    }

    onClick(event) {
        const { epicOpenCard, epicRemove, epicOrderAll } = event.target.closest('button')?.dataset || {};
        if (this.held) return;
        if (epicOpenCard) this.openCard(epicOpenCard);
        else if (epicRemove) {
            void this.change(this.items.filter(item => item.key !== epicRemove));
            this.host.querySelector('[data-epic-remove]')?.focus();
        } else if (epicOrderAll !== undefined) {
            const all = this.items.every(item => item.ordered);
            void this.change(epicRows(this.items).map(({ key, label, card }) => ({ key, ordered: !all, label, card })));
        }
    }

    onKeydown(event) {
        const key = event.target.dataset?.epicGrip;
        if (!key || !['ArrowUp', 'ArrowDown'].includes(event.key)) return;
        event.preventDefault();
        if (this.held) return;
        void this.change(moveItem(this.items, key, event.key === 'ArrowUp' ? -1 : 1)).then(() => this.focusGrip(key));
        this.focusGrip(key);
    }

    focusGrip(key) {
        if (!this.disposed) this.host.querySelector(`[data-epic-grip="${CSS.escape(key)}"]`)?.focus({ preventScroll: true });
    }

    bindDrag() {
        if (typeof window.Sortable === 'undefined') return;
        const animation = window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 0 : 130;
        this.sortables = ZONES.map(([name]) => window.Sortable.create(this.zone(name), {
            group: 'board-epic-items', draggable: '.board-epic-edit-row', handle: '.board-epic-grip', animation,
            ...(window.__viberails_VSCODE__ ? { forceFallback: true, fallbackTolerance: 4, fallbackOnBody: true } : {}),
            onStart: () => { this.dragging = true; },
            onEnd: () => {
                this.dragging = false;
                const read = (zone, ordered) => [...this.zone(zone).querySelectorAll('[data-epic-key]')]
                    .map(node => ({ ...this.items.find(item => item.key === node.dataset.epicKey), ordered }));
                void this.change([...read('ordered', true), ...read('any', false)]);
            }
        }));
    }

    dispose() {
        this.disposed = true;
        this.picker.dispose();
        this.sortables?.forEach(sortable => sortable.destroy());
        this.lifetime.abort();
    }
}

/** The side rail's Epic section on a card that is in one: which epic, its place there, and who waits for whom. */
export function epicMembershipHtml(card) {
    const place = member => {
        const parts = [member.number ? `Card ${member.number} of ${member.orderedCount} in order.` : 'Can be done any time.'];
        if (member.waitsFor) parts.push(`Waits for ${cardDisplayId(member.waitsFor)}, ${member.waitsFor.laneName}.`);
        else if (member.next) parts.push(`${cardDisplayId(member.next)} waits for this one.`);
        return escapeHtml(parts.join(' '));
    };
    const epics = card?.inEpics || [];
    return epics.length ? `<section class="board-side-section" aria-labelledby="board-in-epic-title">
        <h3 class="board-side-label" id="board-in-epic-title"><i class="fa-solid fa-layer-group" aria-hidden="true"></i> Epic</h3>
        <div class="board-side-list">${epics.map(member => `<div class="board-side-row"><button type="button" class="board-side-main" data-epic-open-card="${escapeHtml(member.epic.id)}"
            title="Open ${escapeHtml(member.epic.title)}"><span class="board-side-text"><span class="board-side-title">${escapeHtml(member.epic.title)}</span>
            <span class="board-side-sub">${place(member)}</span></span></button></div>`).join('')}</div></section>` : '';
}

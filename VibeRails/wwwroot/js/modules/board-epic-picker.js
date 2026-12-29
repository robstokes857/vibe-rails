import { escapeHtml } from './utils.js';
import { cardDisplayId, cardLabel } from './board-card-label.js';
import { BoardApi } from './board-api.js';
import { epicItem } from './board-epics.js';

/**
 * Ticking cards in the lanes for a new epic, or for one that exists (VIBE-443). Only New epic card and
 * Add cards start it. Ticks keep their order and survive a search, a filter and a hidden lane, because
 * the cards of one epic are rarely all on screen at once; a board change or leaving the page ends it.
 */
export class BoardEpicPicker {
    constructor(board, { add = (id, items) => BoardApi.updateEpicAsync(id, { add: items }) } = {}) {
        this.board = board;
        this.add = add;
        this.reset();
    }

    reset() {
        this.generation = (this.generation || 0) + 1;
        this.active = false;
        this.epic = null; // The epic that gets the cards; null makes a new one.
        this.ordered = false;
        this.busy = false;
        this.selected = new Map();
    }

    /** A card was created. If it is the epic, its ticks are listed now and the lanes go back to normal behind the dialog. */
    created(epicSection) {
        if (epicSection) this.reset();
    }

    available() {
        return Boolean(this.board.currentBoard()) && !this.board.currentBoard().shared;
    }

    start(epic = null) {
        if (this.active || !this.available()) return;
        this.reset();
        this.active = true;
        this.epic = epic;
        this.board.cardAssign.close();
        this.board.laneAgents.close(false);
        this.repaint();
        const first = this.board.queryAll('[data-board-card-select]').find(input => !input.disabled && input.getClientRects().length);
        (first || this.board.query('[data-epic-pick="cancel"]'))?.focus({ preventScroll: true });
    }

    /** Every tile gets its tick box or loses it, in the lanes and in a search that is on screen. */
    repaint() {
        this.board.renderLanes();
        this.board.boardSearch?.repaint();
    }

    /** Ends picking; the ticks are gone. Focus goes back to a button that is on screen. */
    cancel() {
        const epicId = this.epic?.id;
        this.reset();
        this.repaint();
        const back = [epicId && this.board.query(`[data-epic-add="${CSS.escape(epicId)}"]`), this.board.query('[data-epic-new]'), this.board.query('[data-board-tab][aria-selected="true"]')];
        back.find(button => button?.getClientRects().length)?.focus({ preventScroll: true });
    }

    /** Why this card can't be ticked, or ''. */
    unavailable(card) {
        if (this.board.epics.byEpic.has(card.id)) return 'This is an epic';
        const member = this.board.epics.byMember.get(card.id);
        return member ? `In ${cardDisplayId(member.epic.card)}` : '';
    }

    toggle(cardId, checked) {
        if (!this.active || this.busy) return;
        const card = this.board.cardForTile(cardId);
        if (!checked) this.selected.delete(cardId);
        else if (card?.key && !this.unavailable(card)) this.selected.set(cardId, { ...card });
        this.render();
    }

    async finish() {
        if (!this.active || this.busy || !this.selected.size) return;
        const { epic, generation } = this;
        const changed = this.changedTick();
        if (changed) return this.board.app.showToast('Board', changed, 'warning');
        if (!epic) return this.nameEpic();
        const items = [...this.selected.values()].map(card => epicItem(card, this.ordered));
        this.busy = true;
        this.render();
        try {
            await this.add(epic.id, items.map(({ key, ordered }) => ({ key, ordered })));
            if (generation !== this.generation) return;
            this.reset();
            this.board.app.showToast('Board', `Added ${items.length} ${items.length === 1 ? 'card' : 'cards'} to ${cardDisplayId(epic)}.`, 'success');
            await this.board.refresh();
        } catch (error) {
            if (generation !== this.generation) return;
            this.busy = false;
            this.render();
            this.board.app.showToast('Board', error?.message || 'Could not add the cards. Try again.', 'error');
        }
    }

    /** Why a ticked card can't be added any more, or ''. Someone can make it an epic, or put it in one, after it was ticked. */
    changedTick() {
        for (const card of this.selected.values()) {
            const reason = this.unavailable(card);
            if (reason) return `Untick ${cardDisplayId(card)} to go on: it is ${this.board.epics.byEpic.has(card.id) ? 'an epic' : reason.replace('In ', 'in ')} now.`;
        }
        return '';
    }

    /** Opens the dialog on the ticked cards. The ticks stay until the card is saved, so closing it comes back to them. */
    async nameEpic() {
        const { boardId } = this.board.state;
        const cards = [...this.selected.values()];
        // This board's epics have no tick box. A search also finds other boards' cards, and those are looked up here.
        const elsewhere = cards.filter(card => card.boardId !== boardId);
        if (elsewhere.length && !await this.areOrdinary(elsewhere)) return;
        const items = cards.map(card => ({ ...epicItem(card, this.ordered), card: this.board.epicCardFor(card) }));
        return this.board.openCardEditor(null, { epicItems: items });
    }

    /** False, with the reason on screen and the ticks kept, when one of the cards is an epic itself. */
    async areOrdinary(cards) {
        const { generation } = this;
        this.busy = true;
        this.render();
        let problem = '';
        try {
            await Promise.all(cards.map(card => this.board.requireOrdinaryCard(card)));
        } catch (error) {
            problem = error?.message || 'Could not check the cards. Try again.';
        }
        if (generation !== this.generation) return false;
        this.busy = false;
        this.render();
        if (problem) this.board.app.showToast('Board', problem, 'error');
        return !problem;
    }

    handleClick(event) {
        const trigger = event.target.closest('[data-epic-pick]');
        if (trigger) {
            const action = trigger.dataset.epicPick;
            if (this.busy) return true;
            if (action === 'cancel') this.cancel();
            else if (action === 'finish') void this.finish();
            else if (action === 'remove') {
                this.toggle(trigger.dataset.cardId, false);
                (this.board.query('[data-epic-pick="remove"]') || this.board.query('[data-epic-pick="cancel"]'))?.focus();
            }
            return true;
        }
        // While picking, a tile is only its tick box: it never opens the card or starts work.
        return this.active && Boolean(event.target.closest('.board-card'));
    }

    handleChange(event) {
        if (event.target.matches('[data-board-card-select]')) this.toggle(event.target.dataset.boardCardSelect, event.target.checked);
        else if (event.target.matches('[data-epic-pick-ordered]')) {
            this.ordered = event.target.checked;
            this.render();
        }
    }

    /** The tick box on a tile, or the reason there is none. */
    cardControl(card) {
        if (!this.active) return '';
        const reason = this.unavailable(card);
        const label = escapeHtml(cardLabel(card));
        return reason
            ? `<label class="board-card-select is-taken"><input type="checkbox" disabled aria-label="${label}: ${escapeHtml(reason)}"><span>${escapeHtml(reason)}</span></label>`
            : `<label class="board-card-select"><input type="checkbox" data-board-card-select="${escapeHtml(card.id)}" ${this.selected.has(card.id) ? 'checked' : ''}
                aria-label="Add ${label} to the epic"><span>Add to epic</span></label>`;
    }

    render() {
        const { board } = this;
        if (this.active && !this.available()) this.reset();
        board.root?.classList.toggle('is-picking', this.active);
        board.queryAll('.board-head [data-epic-new]').forEach(button => { button.disabled = this.active || !this.available(); });
        const panel = board.query('[data-board-epic-pick]');
        if (!panel) return;
        panel.hidden = !this.active;
        if (!this.active) return;
        const count = this.selected.size;
        board.query('[data-epic-pick-title]').textContent = this.epic ? `Tick the cards to add to ${this.epic.title}` : 'Tick the cards for the new epic';
        board.query('[data-epic-pick-status]').textContent = count ? `${count} ticked` : '';
        board.query('[data-epic-pick-ordered]').checked = this.ordered;
        const finish = board.query('[data-epic-pick="finish"]');
        finish.disabled = !count || this.busy;
        finish.textContent = !this.epic ? 'Next: name the epic' : this.busy ? 'Adding…' : count ? `Add ${count} ${count === 1 ? 'card' : 'cards'}` : 'Add cards';
        board.query('[data-epic-pick="cancel"]').disabled = this.busy;
        this.renderTicks();
    }

    renderTicks() {
        const { board } = this;
        const order = [...this.selected.keys()];
        const list = board.query('[data-epic-pick-list]');
        const html = [...this.selected.values()].map((card, index) => `<li>${this.ordered ? `<b>${index + 1}</b>` : ''}<span title="${escapeHtml(cardLabel(card))}">${escapeHtml(cardLabel(card))}</span>
            <button type="button" class="board-icon-btn" data-epic-pick="remove" data-card-id="${escapeHtml(card.id)}" aria-label="Untick ${escapeHtml(cardLabel(card))}"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button></li>`).join('');
        list.hidden = !html;
        if (html !== this.listHtml || !list.childElementCount) list.innerHTML = this.listHtml = html;
        for (const input of board.queryAll('[data-board-card-select]')) {
            const at = order.indexOf(input.dataset.boardCardSelect);
            input.checked = at >= 0;
            input.disabled = this.busy;
            input.closest('label').dataset.order = this.ordered && at >= 0 ? at + 1 : '';
            input.closest('.board-card')?.classList.toggle('is-selected', at >= 0);
        }
    }
}

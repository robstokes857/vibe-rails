import { BoardApi } from './board-api.js';
import { escapeHtml, confirmDialog } from './utils.js';
import { cardLabel } from './board-card-label.js';
import { moveFields, mountMovePicker, moveConfirmation } from './board-move-picker.js';

export const cardOrganizeSection = () => `
    <section class="board-side-section" data-board-organize>
        <details><summary class="board-side-label">Move or merge</summary>
            ${moveFields()}
            <button class="btn btn-sm btn-outline-secondary mt-2" type="button" data-move-card>Move card</button>
            <hr>
            <label class="board-editor-label">Merge this card into
                <input class="form-control form-control-sm" data-merge-search placeholder="Find a card by ID or title" autocomplete="off">
            </label>
            <select class="form-select form-select-sm mt-2" data-merge-target aria-label="Merge destination"></select>
            <p class="board-editor-muted mt-2">Keep the destination's title and settings. Combine descriptions, comments and linked activity, then delete this card.</p>
            <button class="btn btn-sm btn-outline-secondary" type="button" data-merge-card>Merge cards</button>
            <p class="board-editor-muted mt-2" data-organize-status role="status"></p>
        </details>
    </section>`;

export function bindCardOrganization(editor, card, { hasDraft, onChanged }) {
    const host = editor.querySelector('[data-board-organize]');
    if (!host || !card?.id) return () => {};
    const details = host.querySelector('details');
    const search = host.querySelector('[data-merge-search]');
    const target = host.querySelector('[data-merge-target]');
    const status = host.querySelector('[data-organize-status]');
    const abort = new AbortController();
    const picker = mountMovePicker(host, card, abort.signal);
    let disposed = false, busy = false, loaded = false, timer, generation = 0;
    const alive = () => !disposed && editor.isConnected !== false;
    async function find() {
        const current = ++generation;
        try {
            const cards = await BoardApi.getProjectCardCandidatesAsync(search.value.trim(), { signal: abort.signal });
            if (!alive() || generation !== current) return;
            target.innerHTML = '<option value="">Choose a card</option>' + cards.filter(item => item.id !== card.id && item.isCurrentProject !== false)
                .map(item => `<option value="${escapeHtml(item.id)}">${escapeHtml(cardLabel(item))} · ${escapeHtml(item.boardName)}</option>`).join('');
        } catch (error) { if (alive() && generation === current) status.textContent = error.message || 'Card search failed.'; }
    }
    async function run(kind) {
        if (busy || !alive()) return;
        if (hasDraft()) { status.textContent = 'Save your card edits and post or clear your comment before moving or merging.'; return; }
        const move = kind === 'move' ? picker.selection() : null;
        const destination = move ? move.columnId : target.value;
        if (!destination) { status.textContent = 'Choose a destination first.'; return; }
        status.textContent = '';
        busy = true;
        editor._boardOrganizing = true;
        let lockedControls = [];
        host.querySelectorAll('button, select, input').forEach(button => { button.disabled = true; });
        picker.lock(true);
        try {
            let message;
            if (move) {
                const plan = await BoardApi.previewBoardMoveAsync(card.id, move.boardId, destination, { signal: abort.signal });
                if (!alive()) return;
                message = moveConfirmation(plan, move, card);
            } else {
                message = `Merge this card into ${target.selectedOptions[0]?.textContent}? Its description, comments, files, sessions, commits and links will be copied. The destination's settings are kept, and this card is deleted.`;
            }
            if (!await confirmDialog({ title: kind === 'move' ? 'Move card' : 'Merge cards', message, confirmLabel: kind === 'move' ? 'Move' : 'Merge', danger: kind === 'merge' })) return;
            if (!alive()) return;
            if (hasDraft()) { status.textContent = 'Save your edits before moving or merging.'; return; }
            // The successful response replaces this editor. Prevent a new draft while the
            // mutation is in flight, after the final draft check and before sending it.
            lockedControls = [...editor.querySelectorAll('button, select, input, textarea')]
                .filter(control => !control.disabled);
            lockedControls.forEach(control => { control.disabled = true; });
            const result = kind === 'move'
                ? await BoardApi.moveBoardCardAsync(card.id, move)
                : await BoardApi.mergeBoardCardsAsync(card.id, destination);
            if (alive()) await onChanged(result, move?.transfer);
        } catch (error) { if (alive()) status.textContent = error.message || 'The card could not be changed.'; }
        finally {
            busy = false;
            editor._boardOrganizing = false;
            lockedControls.forEach(control => { control.disabled = false; });
            if (alive()) host.querySelectorAll('button, select, input').forEach(button => { button.disabled = false; });
            if (alive()) picker.lock(false);
        }
    }
    search.addEventListener('input', () => { ++generation; clearTimeout(timer); timer = setTimeout(find, 200); });
    host.querySelector('[data-move-card]').addEventListener('click', () => void run('move'));
    host.querySelector('[data-merge-card]').addEventListener('click', () => void run('merge'));
    // Fetch the local catalog only for people using Move or merge.
    details.addEventListener('toggle', async () => {
        if (!details.open || loaded || !alive()) return;
        loaded = true;
        void find();
        try { await picker.load(); }
        catch (error) {
            loaded = false;
            if (alive()) status.textContent = error.message || 'Boards could not be loaded.';
        }
    }, { signal: abort.signal });
    return () => { disposed = true; ++generation; abort.abort(); clearTimeout(timer); };
}

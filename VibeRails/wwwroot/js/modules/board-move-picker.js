import { BoardApi } from './board-api.js';
import { escapeHtml, enhanceSelectWithTomSelect } from './utils.js';

export const moveFields = () => ['Project', 'Board', 'Lane'].map(label => {
    const key = label.toLowerCase();
    return `<label class="board-editor-label d-block mt-2" for="board-move-${key}">${label}</label>
        <select class="form-select form-select-sm" id="board-move-${key}" data-move-${key}></select>`;
}).join('') + `
    <label class="form-check mt-2" data-move-research-field hidden>
        <input class="form-check-input" type="checkbox" data-move-research>
        <span class="form-check-label">Refresh research in the new project if eligible</span>
    </label>`;

function fill(select, entries, selected, label) {
    select.tomselect?.destroy();
    select.innerHTML = [...entries].map(([id, name]) =>
        `<option value="${escapeHtml(id)}">${escapeHtml(name)}</option>`).join('');
    select.value = entries.has(selected) ? selected : entries.keys().next().value ?? '';
    if (typeof window === 'undefined') return;
    const picker = enhanceSelectWithTomSelect(select, { searchPlaceholder: `Search ${label}…` });
    // All choices are already local. A deferred search refresh can reopen the menu over
    // the next field if someone chooses an option immediately after typing.
    if (picker) picker.settings.refreshThrottle = 0;
}

export function moveConfirmation(plan, selection, card) {
    const dest = plan.destination;
    if (!dest || dest.projectPath !== selection.path || dest.boardId !== selection.boardId || dest.columnId !== selection.columnId)
        throw new Error('The destination changed. Reopen the card and choose it again.');
    const count = plan.automations.length;
    let message = `Move this card to ${selection.transfer ? dest.projectPath + ' / ' : ''}${dest.boardName} / ${dest.columnName}?`;
    if (selection.transfer) message += ' The permanent ID stays the same. The destination assigns a new display ID.';
    if (dest.boardId !== card.boardId) message += dest.canSync
        ? ' Sync can share this card, attachments and linked activity with destination board members.'
        : ' The destination is not set to sync.';
    if (count) message += ` Entering this lane can run ${count} configured ${count === 1 ? 'Agent or Action' : 'Agents or Actions'}.`;
    if (selection.refreshResearch) message += ' Research will refresh if eligible.';
    return message;
}

export function mountMovePicker(host, card, signal) {
    const project = host.querySelector('[data-move-project]');
    const board = host.querySelector('[data-move-board]');
    const lane = host.querySelector('[data-move-lane]');
    const refresh = host.querySelector('[data-move-research]');
    const refreshField = host.querySelector('[data-move-research-field]');
    const selects = [project, board, lane];
    let destinations = [], source;
    const transferring = () => project.value !== source?.projectPath;
    function boards() {
        const available = destinations.filter(item => item.projectPath === project.value);
        fill(board, new Map(available.map(item => [item.boardId, item.boardName])), card.boardId, 'boards');
        refresh.checked = false;
        // An MCP link to the creator can be automatic. The store checks for subsequent work.
        const hasWork = card.sessions?.some(session => session.origin !== 'mcp' || session.id !== card.agentMadeSessionId);
        refreshField.hidden = !transferring() || !!hasWork;
        lanes();
    }
    function lanes() {
        const available = destinations.filter(item => item.boardId === board.value);
        fill(lane, new Map(available.map(item => [item.columnId, item.columnName])), card.columnId, 'lanes');
    }
    project.addEventListener('change', boards, { signal });
    board.addEventListener('change', lanes, { signal });
    signal.addEventListener('abort', () => selects.forEach(select => select.tomselect?.destroy()), { once: true });
    return {
        async load() {
            destinations = await BoardApi.getMoveDestinationsAsync({ signal });
            if (signal.aborted) return;
            source = destinations.find(item => item.boardId === card.boardId);
            if (!source) throw new Error('This board is unavailable for moves.');
            const paths = new Set([source.projectPath, ...destinations.map(item => item.projectPath)]);
            const names = new Map(), seen = new Map();
            for (const path of paths) {
                const name = path.split(/[\\/]/).filter(Boolean).pop() || path;
                const previous = seen.get(name);
                if (previous) names.set(previous, previous);
                seen.set(name, path);
                names.set(path, previous ? path : name);
            }
            fill(project, names, source.projectPath, 'projects');
            boards();
        },
        selection() {
            return { path: project.value, boardId: board.value, columnId: lane.value, transfer: transferring(),
                refreshResearch: transferring() && !refreshField.hidden && refresh.checked };
        },
        lock(disabled) {
            for (const select of selects) {
                if (disabled) select.tomselect?.disable();
                else select.tomselect?.enable();
            }
        }
    };
}

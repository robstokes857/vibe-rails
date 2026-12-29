// A saved card's identity lives in the card dialog's header (VIBE-409, DESIGN_SYSTEM.md "Card identity
// and cloning"): Display ID and Permanent ID as selectable code values with their own copy buttons, a
// slot for a badge or link another feature adds, and a More actions menu for cloning and research.
// The side rail no longer repeats any of it. Display IDs stay read-only here (VB-69).
import { escapeHtml } from './utils.js';
import { cardDisplayId } from './board-card-label.js';
import { actionMenu } from './action-menu.js';

const COPY_ICON = '<svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><g data-copy-icon><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></g><path data-copy-check d="m5 12 4 4L19 6"/></svg>';
const IDENTITIES = [['display', 'Display ID'], ['permanent', 'Permanent ID']];
const COPIED_MS = 1600;

const identityValue = (card, kind) => kind === 'display' ? cardDisplayId(card) : card.key;

function identityHtml(card, [kind, label]) {
    return `<span class="board-card-id">
        <span class="board-card-id-label">${label}</span>
        <code id="board-card-${kind}-id">${escapeHtml(identityValue(card, kind))}</code>
        <button type="button" class="btn btn-sm btn-outline-secondary board-card-id-copy" data-board-copy-${kind}-id title="Copy ${kind} ID" aria-label="Copy ${kind} ID">${COPY_ICON}</button>
        <span class="visually-hidden board-card-id-status" data-board-${kind}-id-status role="status"></span>
    </span>`;
}

/** The header tools of a saved card; empty for a draft, which has no identity yet. */
export function cardHeaderHtml(card) {
    if (!card?.id) return '';
    return `<div class="board-card-header-tools" data-board-card-header>
        <span class="board-card-identifiers" aria-label="Card identity">${IDENTITIES.map(identity => identityHtml(card, identity)).join('')}</span>
        <span class="board-card-header-extras" data-board-card-header-extras></span>
        <span class="board-card-header-actions" data-board-card-header-actions></span>
    </div>`;
}

/** Where a badge or link belongs in the open card's header, or null when the dialog has no tools. */
export function cardHeaderSlot(header) {
    return header?.querySelector?.('[data-board-card-header-extras]') ?? null;
}

/** One copy button: a check for 1.6 seconds on success, a visible sentence when the clipboard refuses. */
function bindIdentityCopy(tools, getCard, [kind, label]) {
    const button = tools.querySelector(`[data-board-copy-${kind}-id]`);
    const status = tools.querySelector(`[data-board-${kind}-id-status]`);
    if (!button || !status) return () => {};
    let timer, disposed = false;
    const current = () => !disposed && tools.isConnected !== false;
    const reset = () => {
        delete button.dataset.copyState;
        button.title = `Copy ${kind} ID`;
        status.textContent = '';
        status.classList.add('visually-hidden');
    };
    const copied = () => {
        button.dataset.copyState = 'success';
        button.title = 'Copied';
        status.textContent = `${label} copied.`;
        timer = setTimeout(reset, COPIED_MS);
    };
    const refused = () => {
        status.classList.remove('visually-hidden');
        status.textContent = `Could not copy. Select the ${kind} ID and copy it manually.`;
    };
    const copy = async () => {
        if (button.disabled || !current()) return;
        clearTimeout(timer);
        reset();
        button.disabled = true;
        try {
            await navigator.clipboard.writeText(identityValue(getCard(), kind));
            if (current()) copied();
        } catch {
            if (current()) refused();
        } finally {
            if (current()) button.disabled = false;
        }
    };
    button.addEventListener('click', copy);
    return () => {
        disposed = true;
        clearTimeout(timer);
        button.removeEventListener('click', copy);
    };
}

function cloneCommand(onClone) {
    const button = document.createElement('button');
    button.type = 'button';
    button.dataset.boardCloneCard = '';
    button.innerHTML = '<i class="fa-regular fa-clone" aria-hidden="true"></i> Clone card';
    button.addEventListener('click', onClone);
    return button;
}

function epicCommand(onMakeEpic, onRemoved) {
    const button = document.createElement('button');
    button.type = 'button';
    button.dataset.boardMakeEpic = '';
    button.innerHTML = '<i class="fa-solid fa-layer-group" aria-hidden="true"></i> Make this an epic card';
    // Once the dialog shows the epic's list, the command would do nothing. A card that can't be one keeps it.
    button.addEventListener('click', () => {
        if (!onMakeEpic()) return;
        button.remove();
        onRemoved();
    });
    return button;
}

/** Tracker cards can offer research without Clone card. Never leave an empty menu behind. */
function mountActions(host, { onClone, onResearch, onMakeEpic }, close) {
    const clone = onClone ? cloneCommand(onClone) : null;
    const menu = actionMenu('More actions');
    if (!menu) {
        // Without popovers, keep Clone in the header and research in its section.
        if (clone) {
            clone.className = 'btn btn-sm btn-secondary';
            host.append(clone);
        }
        return null;
    }
    if (clone) {
        menu.panel.append(clone);
        host.append(menu.root);
    }
    if (onMakeEpic) {
        menu.panel.append(epicCommand(onMakeEpic, () => {
            if (!menu.panel.childElementCount) menu.root.remove();
        }));
        host.append(menu.root);
    }
    if (!onResearch) return menu;
    const research = document.createElement('button');
    research.type = 'button';
    research.title = 'Research uses the saved card.';
    research.innerHTML = '<i class="fa-solid fa-magnifying-glass" aria-hidden="true"></i> <span></span>';
    research.addEventListener('click', onResearch);
    function setResearchAction(label) {
        if (label) {
            if (research.lastElementChild.textContent !== label) research.lastElementChild.textContent = label;
            if (!research.parentNode) menu.panel.append(research);
            if (!menu.root.parentNode) host.append(menu.root);
        } else if (research.parentNode) {
            const other = [...menu.panel.children].find(command => command !== research);
            if (document.activeElement === research || (!other && document.activeElement === menu.toggle))
                (other || close).focus({ preventScroll: true });
            research.remove();
            if (!other) {
                menu.dispose();
                menu.root.remove();
            }
        }
    }
    return { setResearchAction, dispose: menu.dispose };
}

/**
 * Mounts the tools before the dialog's Close button. `getCard` returns the card as last saved, so a
 * copy never hands out a stale ID. The Research section supplies the current shortcut as status changes.
 */
export function mountCardHeader(header, card, { getCard = () => card, onClone = null, onResearch = null, onMakeEpic = null } = {}) {
    const close = header?.querySelector?.('.btn-close');
    if (!close || !card?.id) return null;
    close.insertAdjacentHTML('beforebegin', cardHeaderHtml(card));
    const tools = header.querySelector('[data-board-card-header]');
    const disposers = IDENTITIES.map(identity => bindIdentityCopy(tools, getCard, identity));
    const actions = onClone || onResearch || onMakeEpic
        ? mountActions(tools.querySelector('[data-board-card-header-actions]'), { onClone, onResearch, onMakeEpic }, close) : null;
    if (actions) disposers.push(actions.dispose);
    return { setResearchAction: actions?.setResearchAction, dispose: () => disposers.forEach(dispose => dispose()) };
}

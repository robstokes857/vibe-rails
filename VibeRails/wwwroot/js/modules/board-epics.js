// Epic cards (VIBE-443): an ordinary card whose description holds a "## Cards in this epic" list.
// "1. !KEY title" is in order, "- !KEY title" can happen any time. That text is the only storage, and
// where each card stands is read from its lane. BoardEpics.cs holds the same rules on the server; both
// are tested against Tests/Fixtures/board-epic-lists.json, so change them together.

export const EPIC_HEADING = 'Cards in this epic';

const HEADING_RE = /^ {0,3}#{1,6}[ \t]+cards in this epic[ \t]*#*[ \t]*$/i;
const FENCE_RE = /^ {0,3}(`{3,}|~{3,})(.*)$/;
// The key is the shape board-text.js turns into a card link. The "!" is optional: the heading already says what the list is.
const ITEM_RE = /^ {0,3}(?:([0-9]{1,9})[.)]|[-+*])[ \t]+!?([A-Za-z][A-Za-z0-9]{0,15}-(?:[A-Za-z0-9]{5,10}-)?[0-9]{1,9})(?![A-Za-z0-9_-])[ \t]*(.*)$/;

function readItems(lines, heading) {
    const items = new Map();
    let last = heading;
    for (let at = heading + 1; at < lines.length; at++) {
        if (!lines[at].trim()) continue;
        const match = lines[at].match(ITEM_RE);
        if (!match) break;
        last = at;
        const key = match[2].toUpperCase();
        if (!items.has(key)) items.set(key, { key, ordered: match[1] !== undefined, label: match[3].trim() });
    }
    return { items: [...items.values()], last };
}

/** { before, items: [{ key, ordered, label }], after }, or null when the text holds no list. A list in a fenced block is an example. */
export function parseEpic(description) {
    const lines = String(description ?? '').replace(/\r\n?/g, '\n').split('\n');
    let fence = '';
    for (let start = 0; start < lines.length; start++) {
        const mark = lines[start].match(FENCE_RE);
        if (mark) {
            if (!fence) fence = mark[1];
            else if (mark[1][0] === fence[0] && mark[1].length >= fence.length && !mark[2].trim()) fence = '';
            continue;
        }
        if (fence || !HEADING_RE.test(lines[start])) continue;
        const { items, last } = readItems(lines, start);
        if (items.length) return { before: lines.slice(0, start).join('\n'), items, after: lines.slice(last + 1).join('\n') };
    }
    return null;
}

/** The description again: the card's own text around the list. No cards leaves an ordinary card. */
export function writeEpic({ before = '', items = [], after = '' }) {
    const line = (item, mark) => `${mark} !${item.key}${item.label ? ` ${item.label}` : ''}`;
    const list = [
        ...items.filter(item => item.ordered).map((item, index) => line(item, `${index + 1}.`)),
        ...items.filter(item => !item.ordered).map(item => line(item, '-'))
    ];
    return [before.trimEnd(), list.length ? `## ${EPIC_HEADING}\n${list.join('\n')}` : '', after.replace(/^\n+/, '').trimEnd()]
        .filter(Boolean).join('\n\n');
}

/** What the card dialog's description field shows: an epic's own text. Its list has a section of its own. */
export function descriptionText(description) {
    const epic = parseEpic(description);
    return epic ? writeEpic({ ...epic, items: [] }) : description || '';
}

/** A card as a list item. A description can be shared, so only a card on the epic's own board gets its title written there. */
export function epicItem(card, { ordered = false, boardId = null } = {}) {
    return { key: String(card.key || '').toUpperCase(), ordered,
        label: card.boardId === boardId ? String(card.title || '').replace(/\s+/g, ' ').trim().slice(0, 160) : '' };
}

// BoardLaneNames.cs has the same words.
const NOT_DOING = ['cancel', 'notdoing', 'wontdo', 'willnotdo', 'wontfix', 'willnotfix', 'notplanned',
    'abandon', 'reject', 'decline', 'dropped', 'discard', 'obsolete', 'duplicate'];

/** 'done', 'dropped' (we decided not to) or 'open', from the lane's name. */
export function laneState(name) {
    const letters = String(name || '').toLowerCase().replace(/[^\p{L}]/gu, '');
    if (NOT_DOING.some(word => letters.includes(word))) return 'dropped';
    return /ship|done|complete/i.test(name || '') ? 'done' : 'open';
}

/**
 * One row per listed card, the ordered ones first. A numbered card waits for the nearest earlier
 * numbered card that is not finished; a deleted or dropped card never holds the next one up.
 */
export function epicRows(items) {
    let number = 0, unfinished = null;
    return [...items.filter(item => item.ordered), ...items.filter(item => !item.ordered)].map(item => {
        const row = { ...item, number: item.ordered ? ++number : null, waitsFor: null,
            state: item.card ? laneState(item.card.laneName) : 'missing' };
        if (row.ordered && row.state === 'open') {
            row.waitsFor = unfinished;
            unfinished = row;
        }
        return row;
    });
}

/** Finished and counted cards. Deleted and dropped cards count toward neither. */
export function epicProgress(rows) {
    const counted = rows.filter(row => row.state === 'open' || row.state === 'done');
    return { done: counted.filter(row => row.state === 'done').length, total: counted.length };
}

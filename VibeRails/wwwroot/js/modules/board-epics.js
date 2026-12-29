// Epic cards (VIBE-443): an ordinary card whose description holds a "## Cards in this epic" list.
// "1. !KEY title" is in order, "- !KEY title" can happen any time. That text is the only storage, and
// where each card stands is read from its lane. BoardEpics.cs holds the same rules on the server; both
// are tested against Tests/Fixtures/board-epic-lists.json, so change them together.

export const EPIC_HEADING = 'Cards in this epic';

const HEADING_RE = /^ {0,3}#{1,6}[ \t]+cards in this epic[ \t]*#*[ \t]*$/i;
// Backticks after the opening ones make it inline code on one line, not a block.
const FENCE_RE = /^ {0,3}(`{3,}(?!.*`)|~{3,})(.*)$/;
// The key is the shape board-text.js turns into a card link. The "!" is optional: the heading already says what the list is.
const ITEM_RE = /^ {0,3}(?:([0-9]{1,9})[.)]|[-+*])[ \t]+!?([A-Za-z][A-Za-z0-9]{0,15}-(?:[A-Za-z0-9]{5,10}-)?[0-9]{1,9})(?![A-Za-z0-9_-])[ \t]*(.*)$/;

/** The fence that is open after this line ('' for none), or null when the line is not a fence. */
function fenceAfter(open, line) {
    const mark = line.match(FENCE_RE);
    if (!mark) return null;
    if (!open) return mark[1];
    return mark[1][0] === open[0] && mark[1].length >= open.length && !mark[2].trim() ? '' : open;
}

// A block left open would swallow the list written under it, and the card would stop being an epic.
function closeFence(text) {
    const open = text.split(/\r\n?|\n/).reduce((fence, line) => fenceAfter(fence, line) ?? fence, '');
    return open ? `${text}\n${open}` : text;
}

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
        const next = fenceAfter(fence, lines[start]);
        if (next !== null) {
            fence = next;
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
    return [list.length ? closeFence(before.trimEnd()) : before.trimEnd(), list.length ? `## ${EPIC_HEADING}\n${list.join('\n')}` : '', after.replace(/^\n+/, '').trimEnd()]
        .filter(Boolean).join('\n\n');
}

/** A new epic's description: its text around the ticked cards. A list pasted into the text joins them instead of hiding them. */
export function epicDescription(text, items) {
    const typed = parseEpic(text) || { before: text, items: [], after: '' };
    return writeEpic({ ...typed, items: [...items, ...typed.items.filter(item => !items.some(known => known.key === item.key))] });
}

/** What the card dialog's description field shows: an epic's own text. Its list has a section of its own. */
export function descriptionText(description) {
    const epic = parseEpic(description);
    return epic ? writeEpic({ ...epic, items: [] }) : description || '';
}

const MAX_LABEL = 160;

/** A title as the text after its key: one line, cut without splitting a character that takes two units, such as an emoji. */
function labelFor(title) {
    const line = String(title || '').replace(/\s+/g, ' ').trim();
    if (line.length <= MAX_LABEL) return line;
    return line.slice(0, /[\uD800-\uDBFF]/.test(line[MAX_LABEL - 1]) ? MAX_LABEL - 1 : MAX_LABEL).trimEnd();
}

/** A card as a list item. A description can be shared, so only a card on the epic's own board gets its title written there. */
export function epicItem(card, { ordered = false, boardId = null } = {}) {
    return { key: String(card.key || '').toUpperCase(), ordered,
        label: card.boardId === boardId ? labelFor(card.title) : '' };
}

// BoardLaneNames.cs has the same words.
const NOT_DOING = ['cancel', 'notdoing', 'wontdo', 'willnotdo', 'wontfix', 'willnotfix', 'notplanned',
    'abandon', 'reject', 'decline', 'dropped', 'discard', 'obsolete', 'duplicate'];

const FINISHED = new Set(['done', 'complete', 'completed', 'ship', 'shipped']);
const NOT_YET = new Set(['not', 'never', 'isn', 'almost', 'nearly', 'partly', 'partially', 'half', 'ready', 'to', 'before', 'until',
    'waiting', 'awaiting', 'pending', 'need', 'needs']);

/** "Done" and "Shipped to users", but not "Not done", "Incomplete" or "Ready to ship". */
function isFinished(name) {
    const words = String(name || '').toLowerCase().split(/[^\p{L}]+/u).filter(Boolean);
    const at = words.findIndex(word => FINISHED.has(word));
    return at >= 0 && !words.slice(0, at).some(word => NOT_YET.has(word));
}

/** 'done', 'dropped' (we decided not to) or 'open', from the lane's name. */
export function laneState(name) {
    const letters = String(name || '').toLowerCase().replace(/[^\p{L}]/gu, '');
    if (NOT_DOING.some(word => letters.includes(word))) return 'dropped';
    return isFinished(name) ? 'done' : 'open';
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

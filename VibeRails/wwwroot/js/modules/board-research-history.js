// Research history for the card dialog (VIBE-410, DESIGN_SYSTEM.md "Automatic card research"): every
// change to a card's research as one row saying who, when and how much, with a diff of plain text
// lines inside. This module is pure: it turns the versions the API returns into rows and escaped
// HTML. board-research-view.js fetches, mounts and keeps what is open. Research text is card data,
// so nothing here builds markup from it except through escapeHtml.
import { escapeHtml } from './utils.js';

/** An unchanged run longer than this is folded to a count, keeping CONTEXT lines beside each change. */
const FOLD_OVER = 6;
const CONTEXT = 2;
/** Past this many comparisons a diff costs more than it shows: the change is listed as two blocks. */
const MAX_CELLS = 1_500_000;
/** Two changed lines are compared word by word when at least this share of their words is common. */
const SIMILAR = 0.3;
/** The API sends one extra version as the base of the oldest change (BoardService.ResearchHistoryLimit). */
const HISTORY_LIMIT = 30;

// Automatic findings may use CRLF. Edits normalize line endings in BoardResearchText.
const linesOf = text => text ? String(text).split(/\r\n?|\n/) : [];
const entry = (type, text) => ({ type, text });
const unchanged = items => items.map(text => entry('same', text));
const removedThenAdded = (a, b) => [...a.map(text => entry('del', text)), ...b.map(text => entry('add', text))];

// One row of longest-common-subsequence lengths, from the row above it.
function nextLengths(above, item, b) {
    const row = new Uint32Array(above.length);
    b.forEach((other, column) => {
        const longer = Math.max(above[column + 1], row[column]);
        row[column + 1] = item === other ? above[column] + 1 : longer;
    });
    return row;
}

function lengthRows(a, b) {
    const rows = [new Uint32Array(b.length + 1)];
    for (const item of a) rows.push(nextLengths(rows.at(-1), item, b));
    return rows;
}

// Which way the walk back from (i, j) goes. A tie takes the addition, so that read forwards a
// removed item always comes before the item that replaced it.
function stepBack(rows, same, i, j) {
    if (i === 0) return 'add';
    if (j === 0) return 'del';
    if (same) return 'same';
    return rows[i][j - 1] >= rows[i - 1][j] ? 'add' : 'del';
}

function walkBack(rows, a, b) {
    const ops = [];
    let i = a.length, j = b.length;
    while (i + j > 0) {
        const type = stepBack(rows, a[i - 1] === b[j - 1], i, j);
        if (type !== 'add') i--;
        if (type !== 'del') j--;
        ops.push(entry(type, type === 'add' ? b[j] : a[i]));
    }
    return ops.reverse();
}

function sequenceDiff(a, b) {
    const comparisons = a.length * b.length;
    if (comparisons === 0 || comparisons > MAX_CELLS) return removedThenAdded(a, b);
    return walkBack(lengthRows(a, b), a, b);
}

function commonStart(a, b) {
    const limit = Math.min(a.length, b.length);
    let count = 0;
    while (count < limit && a[count] === b[count]) count++;
    return count;
}

const reversed = items => [...items].reverse();

function lineChanges(before, after) {
    const a = linesOf(before), b = linesOf(after);
    const start = commonStart(a, b);
    const restA = a.slice(start), restB = b.slice(start);
    const end = commonStart(reversed(restA), reversed(restB));
    const middle = sequenceDiff(restA.slice(0, restA.length - end), restB.slice(0, restB.length - end));
    return [...unchanged(a.slice(0, start)), ...middle, ...unchanged(restA.slice(restA.length - end))];
}

/** A line diff with the changed words marked. Missing text is empty. */
export const diffLines = (before, after) => markWords(lineChanges(before, after));

// Consecutive entries of one type, as `{ type, items }`.
function runsOf(ops) {
    const runs = [];
    for (const item of ops) {
        const last = runs.at(-1);
        if (last?.type === item.type) last.items.push(item);
        else runs.push({ type: item.type, items: [item] });
    }
    return runs;
}

const wordsOf = line => line.match(/\s+|[\p{L}\p{N}_]+|[^\s\p{L}\p{N}_]/gu) || [];
const isWord = item => item.text.trim() !== '';
const countOf = (items, type) => items.filter(item => item.type === type).length;

// Joins a word diff back into the parts of one line: runs of unchanged text and runs of changed text.
function lineParts(ops, own) {
    return runsOf(ops.filter(item => item.type === 'same' || item.type === own))
        .map(run => ({ text: run.items.map(item => item.text).join(''), changed: run.type === own }));
}

function similar(ops) {
    const words = ops.filter(isWord);
    const common = countOf(words, 'same');
    const longest = common + Math.max(countOf(words, 'del'), countOf(words, 'add'));
    return longest > 0 && common / longest >= SIMILAR;
}

// One removed line and the line that replaced it, with the words that differ marked on each.
function markPair(removed, added) {
    const ops = sequenceDiff(wordsOf(removed.text), wordsOf(added.text));
    if (!similar(ops)) return;
    removed.parts = lineParts(ops, 'del');
    added.parts = lineParts(ops, 'add');
}

// Where a run of removed lines is followed by as many added lines, they are the same lines edited.
function markWords(ops) {
    const runs = runsOf(ops);
    runs.forEach((run, index) => {
        const next = runs[index + 1];
        const edited = run.type === 'del' && next?.type === 'add' && next.items.length === run.items.length;
        if (edited) run.items.forEach((line, row) => markPair(line, next.items[row]));
    });
    return ops;
}

/** How many lines a diff added and removed. */
export const diffStats = ops => ({ added: countOf(ops, 'add'), removed: countOf(ops, 'del') });

function foldRun(run, first, last) {
    if (run.length <= FOLD_OVER) return run;
    const head = first ? [] : run.slice(0, CONTEXT);
    const tail = last ? [] : run.slice(run.length - CONTEXT);
    const count = run.length - head.length - tail.length;
    return [...head, { type: 'fold', count }, ...tail];
}

/** Replaces the middle of each long unchanged run with `{ type: 'fold', count }`. */
export function foldUnchanged(ops) {
    const runs = runsOf(ops);
    const last = runs.length - 1;
    return runs.flatMap((run, index) => run.type === 'same' ? foldRun(run.items, index === 0, index === last) : run.items);
}

const SIGN = { same: ' ', del: '−', add: '+' };
const TAG = { same: 'span', del: 'del', add: 'ins' };

const partHtml = part => part.changed ? `<mark>${escapeHtml(part.text)}</mark>` : escapeHtml(part.text);
const textHtml = item => item.parts ? item.parts.map(partHtml).join('') : escapeHtml(item.text);
const plural = (count, noun) => `${count} ${noun}${count === 1 ? '' : 's'}`;

function lineHtml(item) {
    if (item.type === 'fold') return `<div class="board-diff-fold">${plural(item.count, 'unchanged line')}</div>`;
    const tag = TAG[item.type];
    // The sign and the del/ins element say what happened; colour only repeats it.
    const sign = `<span class="board-diff-sign" aria-hidden="true">${SIGN[item.type]}</span>`;
    const text = `<${tag} class="board-diff-text">${textHtml(item) || '&nbsp;'}</${tag}>`;
    return `<div class="board-diff-line is-${item.type}">${sign}${text}</div>`;
}

/** A diff as escaped HTML: removed lines struck through, added lines marked, long unchanged runs folded. */
export const diffHtml = ops => `<div class="board-research-diff">${foldUnchanged(ops).map(lineHtml).join('')}</div>`;

function changeKind(before, after, first) {
    if (after === null) return 'removed';
    if (before !== null) return 'changed';
    return first ? 'created' : 'saved';
}

// One version beside the text it replaced.
function historyRow(version, previous, first) {
    const before = previous?.text ?? null, after = version.text ?? null;
    const lines = lineChanges(before, after);
    // The summary needs only line counts. Compare words once the reader opens this change.
    return { version, kind: changeKind(before, after, first), ...diffStats(lines), diff: () => markWords(lines) };
}

/**
 * The History rows, newest first. `versions` is oldest first, as the API returns them. When it holds
 * fewer than `total`, its first version is only the base the oldest listed change is compared with.
 */
export function historyRows(versions, total = versions.length) {
    const start = Math.max(versions.length < total ? 1 : 0, versions.length - HISTORY_LIMIT);
    const rows = [];
    for (let i = versions.length - 1; i >= start; i--)
        rows.push(historyRow(versions[i], versions[i - 1], i === 0));
    return rows;
}

function statsHtml(row) {
    if (row.kind === 'created') return '<span class="board-research-kind">created</span>';
    if (row.kind === 'removed') return '<span class="board-research-kind is-removed">removed</span>';
    const spoken = `${plural(row.added, 'line')} added, ${row.removed} removed`;
    const counts = `<span class="board-diff-added">+${row.added}</span> <span class="board-diff-removed">−${row.removed}</span>`;
    return `<span class="board-research-stats" role="img" aria-label="${spoken}">${counts}</span>`;
}

function rowHtml(row, format) {
    const { version } = row;
    const when = `<span class="board-research-change-when">${escapeHtml(format.when(version.createdAt))}</span>`;
    const why = version.summary ? `<span class="board-research-change-summary">${escapeHtml(version.summary)}</span>` : '';
    // The diff is drawn when the row is opened: thirty closed rows must not cost thirty diffs.
    return `<details class="board-research-change" data-research-version="${escapeHtml(version.id)}">`
        + `<summary>${format.authorHtml(version.author)}${when}${statsHtml(row)}${why}</summary><div data-research-diff></div></details>`;
}

/** The open History list. `format.authorHtml(author)` and `format.when(iso)` are the caller's own formatters; authorHtml returns escaped markup. */
export function historyHtml(rows, total, format) {
    const note = rows.length < total ? `<p class="board-editor-muted">Showing the newest ${rows.length} of ${total} changes.</p>` : '';
    return note + rows.map(row => rowHtml(row, format)).join('');
}

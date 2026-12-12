import test from 'node:test';
import assert from 'node:assert/strict';
import {
    diffLines, diffStats, foldUnchanged, diffHtml, historyRows, historyHtml
} from '../../../VibeRails/wwwroot/js/modules/board-research-history.js';

const types = ops => ops.map(item => item.type[0] + ':' + item.text).join('|');
const version = (id, text, extra = {}) => ({ id, text, author: { kind: 'agent', label: 'Claude', cli: 'claude' }, createdAt: '2026-12-10T21:07:41Z', ...extra });
const format = { authorHtml: author => `<b>${author.label}</b>`, when: iso => `at ${iso}` };

test('a line diff keeps what is unchanged and puts a removed line before its replacement', () => {
    assert.equal(types(diffLines('a\nb\nc', 'a\nB\nc')), 's:a|d:b|a:B|s:c');
    assert.equal(types(diffLines('a\nb', 'a\nb\nc')), 's:a|s:b|a:c');
    assert.equal(types(diffLines('a\nb\nc', 'c')), 'd:a|d:b|s:c');
    // Two swapped lines: one stays, the other is removed above it and added below.
    assert.equal(types(diffLines('x\ny', 'y\nx')), 'd:x|s:y|a:x');
    assert.deepEqual(diffStats(diffLines('a\nb\nc', 'a\nB\nc\nd')), { added: 2, removed: 1 });
});

test('normalizing provider line endings does not inflate the number of changed lines', () => {
    const before = 'kept\r\nold\r\nalso kept\rlast';
    const after = 'kept\nnew\nalso kept\nlast';
    assert.equal(types(diffLines(before, after)), 's:kept|d:old|a:new|s:also kept|s:last');
    const [row] = historyRows([version('v1', before), version('v2', after)]);
    assert.deepEqual([row.added, row.removed], [1, 1]);
});

test('missing text is empty: a first version is all added and a removal all removed', () => {
    assert.equal(types(diffLines(null, 'one\ntwo')), 'a:one|a:two');
    assert.equal(types(diffLines('one\ntwo', null)), 'd:one|d:two');
    assert.deepEqual(diffLines('', ''), []);
    assert.deepEqual(diffLines('same', 'same').map(item => item.type), ['same']);
});

test('an edited line marks only the words that differ', () => {
    const [removed, added] = diffLines('The store is in a.cs today.', 'The store is in board-sync.cs today.');
    assert.deepEqual(removed.parts, [{ text: 'The store is in ', changed: false }, { text: 'a', changed: true }, { text: '.cs today.', changed: false }]);
    assert.deepEqual(added.parts, [{ text: 'The store is in ', changed: false }, { text: 'board-sync', changed: true }, { text: '.cs today.', changed: false }]);
    // A run of removed lines followed by as many added lines is paired line by line.
    const pairs = diffLines('- reads a.cs\n- writes a.cs', '- reads b.cs\n- writes b.cs');
    assert.deepEqual(pairs.map(item => item.type), ['del', 'del', 'add', 'add']);
    assert.ok(pairs.every(item => item.parts.some(part => part.changed) && item.parts.some(part => !part.changed)));
});

test('lines with little in common, or runs of different length, are not compared word by word', () => {
    const unrelated = diffLines('Completely different sentence here.', 'Nothing shared at all, friend!');
    assert.ok(unrelated.every(item => item.parts === undefined));
    const uneven = diffLines('one line', 'one line changed\nand another');
    assert.ok(uneven.every(item => item.parts === undefined));
});

test('a long unchanged run folds to a count beside two lines of context', () => {
    const before = Array.from({ length: 30 }, (_, index) => `line ${index + 1}`);
    const after = [...before];
    after[14] = 'line 15 changed';
    const folded = foldUnchanged(diffLines(before.join('\n'), after.join('\n')));
    assert.deepEqual(folded.map(item => item.type === 'fold' ? `fold ${item.count}` : item.type),
        ['fold 12', 'same', 'same', 'del', 'add', 'same', 'same', 'fold 13']);
    assert.equal(folded[1].text, 'line 13');
    assert.equal(folded.at(-2).text, 'line 17');
    // Six unchanged lines or fewer stay as they are.
    const short = foldUnchanged(diffLines('a\nb\nc\nd\ne\nf\nold', 'a\nb\nc\nd\ne\nf\nnew'));
    assert.equal(short.some(item => item.type === 'fold'), false);
});

test('a comparison too large to be worth it lists the change as two blocks', () => {
    const before = Array.from({ length: 1300 }, (_, index) => `old ${index}`).join('\n');
    const after = Array.from({ length: 1300 }, (_, index) => `new ${index}`).join('\n');
    const ops = diffLines(before, after);
    assert.deepEqual(diffStats(ops), { added: 1300, removed: 1300 });
    assert.equal(ops.findIndex(item => item.type === 'add'), 1300);
});

test('the diff is escaped text: removed struck through, added marked, signs beside both', () => {
    const html = diffHtml(diffLines('keep\n<img src=x onerror=alert(1)>', 'keep\n<b>safe</b> & sound'));
    assert.doesNotMatch(html, /<img|<b>/);
    assert.match(html, /&lt;img src=x onerror=alert\(1\)&gt;/);
    assert.match(html, /<div class="board-diff-line is-del"><span class="board-diff-sign" aria-hidden="true">−<\/span><del class="board-diff-text">/);
    assert.match(html, /<div class="board-diff-line is-add"><span class="board-diff-sign" aria-hidden="true">\+<\/span><ins class="board-diff-text">/);
    assert.match(html, /<div class="board-diff-line is-same"><span class="board-diff-sign" aria-hidden="true"> <\/span><span class="board-diff-text">keep<\/span>/);
    // An empty line keeps its row.
    assert.match(diffHtml(diffLines('a', 'a\n\nb')), /<ins class="board-diff-text">&nbsp;<\/ins>/);
    assert.match(diffHtml(diffLines('The store is in a.cs', 'The store is in b.cs')), /<del class="board-diff-text">The store is in <mark>a<\/mark>\.cs<\/del>/);
});

test('history rows are newest first and say what each change was', () => {
    const rows = historyRows([
        version('v1', 'one\ntwo', { author: { kind: 'system', label: 'Card research' } }),
        version('v2', 'one\nTWO\nthree', { summary: 'Corrected two' }),
        version('v3', null, { summary: 'Wrong card' }),
        version('v4', 'fresh')
    ]);
    assert.deepEqual(rows.map(row => [row.version.id, row.kind, row.added, row.removed]),
        [['v4', 'saved', 1, 0], ['v3', 'removed', 0, 3], ['v2', 'changed', 2, 1], ['v1', 'created', 2, 0]]);
});

test('when the API holds back older versions, the first one it sent is only the base', () => {
    const rows = historyRows([version('v7', 'a'), version('v8', 'a\nb'), version('v9', 'b')], 9);
    assert.deepEqual(rows.map(row => [row.version.id, row.kind, row.added, row.removed]), [['v9', 'changed', 0, 1], ['v8', 'changed', 1, 0]]);
    const html = historyHtml(rows, 9, format);
    assert.match(html, /Showing the newest 2 of 9 changes\./);
    assert.doesNotMatch(historyHtml(historyRows([version('v1', 'a')]), 1, format), /Showing the newest/);
});

test('exactly 31 versions still use the first as the base for the newest 30 changes', () => {
    const versions = Array.from({ length: 31 }, (_, i) => version('v' + i, 'line ' + i));
    const rows = historyRows(versions);
    assert.equal(rows.length, 30);
    assert.equal(rows.at(-1).version.id, 'v1');
    assert.equal(rows.at(-1).kind, 'changed');
    assert.match(diffHtml(rows.at(-1).diff()), /line <mark>0<\/mark>/);
    assert.match(historyHtml(rows, 31, format), /Showing the newest 30 of 31 changes/);
});

test('a history row names who, when, how much and why, and leaves its diff for when it is opened', () => {
    const rows = historyRows([version('v1', 'one'), version('v2', 'one\ntwo', { summary: 'Added <two>' }), version('v3', null)]);
    const html = historyHtml(rows, 3, format);
    assert.equal(html.match(/<details class="board-research-change"/g).length, 3);
    assert.match(html, /data-research-version="v2"><summary><b>Claude<\/b><span class="board-research-change-when">at 2026-12-10T21:07:41Z<\/span>/);
    assert.match(html, /<span class="board-research-stats" role="img" aria-label="1 line added, 0 removed"><span class="board-diff-added">\+1<\/span> <span class="board-diff-removed">−0<\/span><\/span>/);
    assert.match(html, /<span class="board-research-change-summary">Added &lt;two&gt;<\/span>/);
    assert.match(html, /<span class="board-research-kind is-removed">removed<\/span>/);
    assert.match(html, /<span class="board-research-kind">created<\/span>/);
    // No diff is built until a row is opened.
    assert.doesNotMatch(html, /board-diff-line/);
    assert.equal(html.match(/<div data-research-diff><\/div>/g).length, 3);
});

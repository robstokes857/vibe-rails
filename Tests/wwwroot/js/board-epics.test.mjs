import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { descriptionText, epicItem, epicRows, laneState, parseEpic } from '../../../VibeRails/wwwroot/js/modules/board-epics.js';
import { indexEpics, epicMemberHtml, epicTileHtml, laneBarHtml } from '../../../VibeRails/wwwroot/js/modules/board-epic-tile.js';
import { epicsTabHtml } from '../../../VibeRails/wwwroot/js/modules/board-epics-tab.js';
import { epicMembershipHtml, moveItem } from '../../../VibeRails/wwwroot/js/modules/board-epic-section.js';
import { BoardEpicPicker } from '../../../VibeRails/wwwroot/js/modules/board-epic-picker.js';
import { cardDeletionConfirmation } from '../../../VibeRails/wwwroot/js/modules/board-card-label.js';

// The same cases as BoardEpicsTests.cs.
const fixture = JSON.parse(readFileSync(new URL('../../Fixtures/board-epic-lists.json', import.meta.url), 'utf8'));

for (const item of fixture.lists) test(`list: ${item.name}`, () => {
    const epic = parseEpic(item.description);
    if (item.before === null) return assert.equal(epic, null);
    assert.equal(epic.before, item.before);
    assert.equal(epic.after, item.after);
    assert.deepEqual(epic.items.map(({ key, ordered, label }) => [key, ordered, label]), item.items);
    // What the server writes reads back as the same cards around the same text.
    const sorted = items => [...items.filter(entry => entry.ordered), ...items.filter(entry => !entry.ordered)];
    assert.deepEqual(parseEpic(item.written).items, sorted(epic.items));
    assert.equal(descriptionText(item.written), descriptionText(item.description));
});

test('a code block the server closed above a list does not hide it', () => {
    for (const { name, written } of fixture.fences) assert.deepEqual(parseEpic(written)?.items.map(item => item.key), ['VB-AAAAA-1'], name);
});

test('lane names say where a card stands', () => {
    for (const [name, state] of fixture.lanes) assert.equal(laneState(name), state, name);
});

for (const item of fixture.progress) test(`progress: ${item.name}`, () => {
    const rows = epicRows(item.rows.map(([ordered, laneName], index) => ({ key: `VB-${index + 1}`, ordered, label: '', card: laneName === null ? null : { laneName } })));
    assert.deepEqual(rows.map(row => [row.number, row.state, row.waitsFor?.number ?? null]), item.expect);
    assert.equal(laneBarHtml(rows, 'main').match(/<i /g).length, item.rows.length);
});

const LANES = [{ id: 'ready', name: 'Ready', color: '#3b82f6' }, { id: 'doing', name: 'In Progress', color: '#8b5cf6' }, { id: 'done', name: 'Done', color: '#10b981' }];
const listed = (n, laneName, more = {}) => ({ id: `c${n}`, key: `VB-AAAAA-${n}`, displayId: `VIBE-${n}`, title: `Card ${n}`, boardId: 'main', boardName: 'Main',
    columnId: 'ready', laneName, laneColor: '#3b82f6', blocked: false, flagged: false, isCurrentProject: true, live: false, ...more });
const epic = (n, items, more = {}) => ({ card: listed(n, 'Ready', { title: `Epic ${n}`, ...more }), items: items.map(([card, ordered], index) => ({ key: card?.key || `VB-GONE0-${index}`, ordered, label: '', card })) });

test('loaded cards win over the server summary, and a card keeps its first epic', () => {
    const epics = [epic(1, [[listed(2, 'Ready'), true], [listed(3, 'Ready'), true]]), epic(4, [[listed(2, 'Ready'), false]])];
    const index = indexEpics(epics, [{ id: 'c2', title: 'Renamed', columnId: 'done', activeTabId: null }, { id: 'c3', title: 'Card 3', columnId: 'doing', activeTabId: 'tab' }], LANES);
    const first = index.byEpic.get('c1');
    assert.deepEqual(first.rows.map(row => [row.card.title, row.card.laneName, row.state, row.card.live, row.waitsFor]), [['Renamed', 'Done', 'done', false, null], ['Card 3', 'In Progress', 'open', true, null]]);
    assert.deepEqual([...laneBarHtml(first.rows, 'main').matchAll(/--lane-color:([^"]+)/g)].map(match => match[1]), ['#10b981', '#8b5cf6']);
    assert.equal(index.byMember.get('c2').epic, first);
    assert.equal(indexEpics(undefined, [], []).byEpic.size, 0, 'an older backend sends no epics');
});

test('lane moves recolor the same five segments regardless of lane name and agent activity', () => {
    const cards = [[listed(2, 'Done', { laneColor: '#217f56' }), false],
        [listed(3, 'Review', { laneColor: '#bc66bb', live: true }), false],
        [listed(4, 'Ready'), false], [listed(5, 'Canceled', { laneColor: 'red;display:none' }), false], [null, false]];
    for (const [name, color] of [['Ready', '#432156'], ['NOT DOING', '#dd3222'], ['Parked', '#dd3222']]) {
        const entry = indexEpics([epic(1, cards)], [{ id: 'c4', columnId: 'now' }], [{ id: 'now', name, color }]).byEpic.get('c1');
        const bar = laneBarHtml(entry.rows, 'main');
        assert.deepEqual([...bar.matchAll(/--lane-color:([^"]+)/g)].map(match => match[1]),
            ['#217f56', '#bc66bb', color, 'var(--color-border)', 'var(--color-border)']);
        assert.ok(bar.includes(`VIBE-4 · ${name}`));
        for (const view of [epicTileHtml(entry), epicsTabHtml([entry], { isOpen: () => true })]) {
            assert.ok(view.includes(bar));
            assert.doesNotMatch(view, /\d+ of \d+ done|All done|display:none/);
        }
    }
});

test('a row shows its lane in the lane\'s color, and who has the card as its tile does', () => {
    const elsewhere = listed(4, 'Review', { boardId: 'front', boardName: 'Front-end', laneColor: '#f59e0b', assignee: 'base:grok' });
    const epics = [epic(1, [[listed(2, 'Ready', { assignee: 'base:codex' }), true], [listed(3, 'Ready', { laneColor: 'red' }), false], [elsewhere, false], [null, false]])];
    const loaded = [{ id: 'c2', title: 'Card 2', columnId: 'doing', assignee: 'base:claude' }, { id: 'c3', title: 'Card 3', columnId: 'gone', desktopAppName: 'Codex' }];
    const entry = indexEpics(epics, loaded, LANES).byEpic.get('c1');
    const seen = [];
    const html = epicsTabHtml([entry], { isOpen: () => true, agentHtml: card => { seen.push([card.id, card.assignee, card.desktopAppName]); return `[who ${card.id}]`; } });
    assert.deepEqual(seen, [['c2', 'base:claude', undefined], ['c3', undefined, 'Codex'], ['c4', 'base:grok', undefined]], 'the tile on screen is newer than the server summary');
    for (const page of [html, epicTileHtml(entry)]) {
        assert.match(page, /style="--lane-color:#8b5cf6">In Progress</);
        assert.match(page, /<span class="board-lane-tag">Ready</, 'a color that is not one is left out');
        assert.match(page, /Front-end ·<\/span> <span class="board-lane-tag" style="--lane-color:#f59e0b">Review</);
    }
    assert.match(html, /\[who c4\]/);
    assert.match(html, /board-epic-agent"><\/span>/, 'a card that is gone belongs to nobody');
    assert.doesNotMatch(epicsTabHtml([entry], { isOpen: () => true }), /undefined/);
});

test('a card in a desktop app has no terminal to go to, whether or not its tile is loaded', () => {
    const epics = [epic(1, [[listed(2, 'Ready', { live: true, inDesktopApp: true }), true]])];
    const tile = { id: 'c2', title: 'Card 2', columnId: 'ready', hasActiveDesktopAgent: true };
    for (const loaded of [[], [tile]]) {
        const html = epicsTabHtml([indexEpics(epics, loaded, LANES).byEpic.get('c1')], { isOpen: () => true });
        assert.match(html, /1 working/);
        assert.match(html, /In a desktop app/);
        assert.doesNotMatch(html, /data-epic-agent/);
    }
    assert.match(epicsTabHtml([indexEpics(epics, [{ ...tile, activeTabId: 'tab' }], LANES).byEpic.get('c1')], { isOpen: () => true }), /data-epic-agent="c2"/);
});

test('titles, lanes and colours from cards never become markup', () => {
    const evil = '<img src=x onerror=alert(1)>"';
    const bad = listed(2, evil, { title: evil, boardId: 'other', boardName: evil, laneColor: '#fff" onclick="x', displayId: evil });
    const entry = indexEpics([epic(1, [[bad, true], [listed(3, 'Ready'), true], [null, false]], { title: evil })], [], LANES);
    const all = [epicTileHtml(entry.byEpic.get('c1')), epicMemberHtml(entry.byMember.get('c3')), epicsTabHtml([...entry.byEpic.values()], { isOpen: () => true }),
        epicMembershipHtml({ inEpics: [{ epic: bad, number: 1, orderedCount: 2, waitsFor: bad, next: null }] })].join('');
    assert.doesNotMatch(all, /<img|onclick="x"|#fff" /);
    assert.match(all, /Not found/);
});

test('a tile folds a long epic; the tab says who can start what', () => {
    const cards = Array.from({ length: 14 }, (_, index) => [listed(index + 10, index < 3 ? 'Done' : 'Ready'), true]);
    const long = indexEpics([epic(1, cards)], [], LANES).byEpic.get('c1');
    const tile = epicTileHtml(long);
    assert.ok(tile.includes(laneBarHtml(long.rows, 'main')));
    assert.equal(tile.match(/data-epic-open/g).length, 8);
    assert.match(tile, /3 done<\/li>/);
    assert.match(tile, /\+3 more/);

    const mixed = [[listed(2, 'Ready', { live: true }), true], [listed(3, 'Ready'), true], [listed(4, 'Ready', { blocked: true }), false],
        [listed(5, 'Review'), false], [listed(6, 'Ready', { isCurrentProject: false }), false], [listed(7, 'Ready', { flagged: true }), false], [listed(8, 'Not doing'), false]];
    const entry = indexEpics([epic(1, mixed)], [], LANES).byEpic.get('c1');
    const html = epicsTabHtml([entry], { isOpen: () => true });
    assert.deepEqual([...html.matchAll(/data-epic-start="(\w+)"/g)].map(match => match[1]), ['c7']);
    assert.deepEqual([...html.matchAll(/data-epic-agent="(\w+)"/g)].map(match => match[1]), ['c2'], 'going to an agent is not starting one');
    for (const text of ['1 working', '1 blocked', '1 needs you', 'Go to agent', 'after 1', 'Blocked']) assert.ok(html.includes(text), text);
    const elsewhere = epicsTabHtml([entry], { isOpen: () => true, isShared: id => id === entry.rows.find(row => row.card.id === 'c7').card.boardId });
    assert.doesNotMatch(elsewhere, /data-epic-start|data-epic-agent/, 'cards on a read-only board can\'t be started');
    const shared = epicsTabHtml([entry], { isOpen: () => false, readOnly: true });
    assert.doesNotMatch(shared, /data-epic-start|data-epic-agent|data-epic-add/);
    assert.match(shared, /aria-expanded="false"/);
    assert.match(epicsTabHtml([], { isOpen: () => true }), /data-epic-new/);
    assert.doesNotMatch(epicsTabHtml([], { isOpen: () => true, readOnly: true }), /data-epic-new/);
});

test('epics with an agent come first, then Board order, with finished epics folded away', () => {
    const order = epicsTabHtml([epic(1, [[listed(2, 'Ready'), true]]), epic(3, [[listed(4, 'Done'), true], [listed(5, 'Ready'), true]]),
        epic(6, [[listed(7, 'Ready', { live: true }), true]]), epic(8, [[listed(9, 'Done'), true]], { laneName: 'Shipped' })]
        .map(item => indexEpics([item], [], LANES).byEpic.get(item.card.id)), { isOpen: () => true });
    assert.deepEqual([...order.matchAll(/data-epic-block="(\w+)"/g)].map(match => match[1]), ['c6', 'c1', 'c3', 'c8']);
    assert.doesNotMatch(order, /All done|\d+ of \d+ done/);
    assert.ok(order.indexOf('Finished epics (1)') < order.indexOf('data-epic-block="c8"'));
});

test('the dialog edits an epic\'s text without its list', () => {
    assert.equal(descriptionText('Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1\n\nNotes.'), 'Goal.\n\nNotes.');
    assert.equal(descriptionText('Plain  '), 'Plain  ', 'an ordinary description is untouched');
    assert.equal(descriptionText(undefined), '');
});

test('arrow keys move a card through the order and in and out of it', () => {
    const items = [['A', true], ['B', true], ['C', false]].map(([key, ordered]) => ({ key, ordered }));
    const shape = list => list.map(item => item.key + (item.ordered ? '#' : '-')).join(' ');
    assert.equal(shape(moveItem(items, 'B', -1)), 'B# A# C-');
    assert.equal(shape(moveItem(items, 'B', 1)), 'A# B- C-');
    assert.equal(shape(moveItem(items, 'C', -1)), 'A# B# C#');
    assert.equal(shape(moveItem(items, 'A', -1)), 'A# B# C-');
    assert.equal(shape(moveItem(items, 'C', 1)), 'A# B# C-');
    assert.equal(shape(moveItem([{ key: 'C', ordered: false }], 'C', -1)), 'C#');
    assert.equal(shape(items), 'A# B# C-', 'the caller\'s list is untouched');
});

function pickerHarness({ add = async () => {}, shared = false } = {}) {
    const cards = [1, 2, 3].map(n => ({ id: `c${n}`, key: `VB-AAAAA-${n}`, displayId: `VIBE-${n}`, title: `Card ${n}`, boardId: 'main', columnId: 'ready' }));
    const board = {
        state: { boardId: 'main' }, app: { toasts: [], showToast(...args) { this.toasts.push(args); } }, opened: [], refreshes: 0,
        epics: indexEpics([epic(3, [[listed(2, 'Ready'), true]])], cards, LANES),
        cardAssign: { close() {} }, laneAgents: { close() {} }, currentBoard: () => ({ id: 'main', shared }), cardForTile: id => cards.find(card => card.id === id),
        epicCardFor: card => ({ id: card.id }), openCardEditor(...args) { this.opened.push(args); }, async refresh() { this.refreshes++; }, renderLanes() {}, async requireOrdinaryCard() {}, query: () => null, queryAll: () => []
    };
    const picker = new BoardEpicPicker(board, { add });
    picker.render = () => {};
    return { board, picker };
}

test('only cards outside an epic can be ticked, and ticks keep their order', async () => {
    const { board, picker } = pickerHarness();
    board.cardForTile = id => ({ c1: { id: 'c1', key: 'VB-AAAAA-1', title: 'One', boardId: 'main' }, c9: { id: 'c9', key: 'VRF-BBBBB-9', title: 'Elsewhere', boardId: 'other' } })[id] || { id, key: 'VB-AAAAA-7' };
    picker.start();
    for (const id of ['c9', 'c2', 'c3', 'c1']) picker.toggle(id, true);
    assert.deepEqual([...picker.selected.keys()], ['c9', 'c1'], 'c2 is in an epic and c3 is one');
    picker.ordered = true;
    await picker.finish();
    const [, options] = board.opened[0];
    assert.deepEqual(options.epicItems.map(({ key, ordered }) => [key, ordered]), [['VRF-BBBBB-9', true], ['VB-AAAAA-1', true]]);
    assert.equal(picker.active, true, 'closing the dialog comes back to the ticks');
    picker.toggle('c9', false);
    assert.equal(picker.selected.size, 1);
});

test("another board's epic is refused when the new epic is named, and the ticks stay", async () => {
    const { board, picker } = pickerHarness();
    const found = { c1: { id: 'c1', key: 'VB-AAAAA-1', title: 'One', boardId: 'main' }, c9: { id: 'c9', key: 'VRF-BBBBB-9', title: 'Elsewhere', boardId: 'other' } };
    const checked = [];
    board.cardForTile = id => found[id];
    board.requireOrdinaryCard = async card => { checked.push(card.id); throw new Error('FRNT-9 is an epic.'); };
    picker.start();
    picker.toggle('c1', true);
    picker.toggle('c9', true);
    await picker.finish();
    assert.deepEqual([checked, board.opened.length, picker.active, picker.busy, [...picker.selected.keys()], board.app.toasts[0][1]],
        [['c9'], 0, true, false, ['c1', 'c9'], 'FRNT-9 is an epic.']);
    picker.toggle('c9', false);
    await picker.finish();
    assert.equal(board.opened.length, 1);
    assert.deepEqual(checked, ['c9'], "this board's cards need no look-up");
});

test('a card that changed after it was ticked stops both ways of adding it', async () => {
    const { board, picker } = pickerHarness({ add: () => assert.fail('nothing may be sent') });
    board.cardForTile = id => ({ id, key: `VB-AAAAA-${id.slice(1)}`, displayId: `VIBE-${id.slice(1)}`, title: id, boardId: 'main' });
    const before = board.epics;
    const nowAnEpic = { byEpic: new Map([...before.byEpic, ['c1', {}]]), byMember: before.byMember };
    const nowInOne = { byEpic: before.byEpic, byMember: new Map([['c1', { epic: { card: { displayId: 'VIBE-2' } } }]]) };
    for (const [epicId, after, reason] of [[null, nowAnEpic, 'it is an epic now.'], ['c3', nowAnEpic, 'it is an epic now.'], [null, nowInOne, 'it is in VIBE-2 now.']]) {
        picker.reset();
        picker.start(epicId && before.byEpic.get(epicId).card);
        picker.toggle('c1', true);
        board.epics = after;
        await picker.finish();
        assert.equal(board.app.toasts.at(-1)[1], `Untick VIBE-1 to go on: ${reason}`);
        assert.deepEqual([board.opened.length, picker.active, picker.selected.size], [0, true, 1]);
        board.epics = before;
    }
});

test('adding to an epic sends only keys, once, and keeps the ticks when it fails', async () => {
    const calls = [];
    let fail = true, release;
    const { board, picker } = pickerHarness({ add: (id, items) => { calls.push([id, items]); return new Promise((resolve, reject) => { release = () => fail ? reject(new Error('Busy')) : resolve(); }); } });
    picker.start(board.epics.byEpic.get('c3').card);
    picker.toggle('c1', true);
    const first = picker.finish();
    await picker.finish();
    picker.toggle('c1', false);
    release();
    await first;
    assert.deepEqual(calls, [['c3', [{ key: 'VB-AAAAA-1', ordered: false, cardId: 'c1' }]]]);
    assert.deepEqual([picker.active, picker.busy, picker.selected.size, board.app.toasts[0][1]], [true, false, 1, 'Busy']);
    fail = false;
    const second = picker.finish();
    release();
    await second;
    assert.deepEqual([picker.active, board.refreshes, board.app.toasts[1][1]], [false, 1, 'Added 1 card to VIBE-3.']);

    // Switching boards while a request runs must not touch the new board.
    picker.start(board.epics.byEpic.get('c3').card);
    picker.toggle('c1', true);
    const late = picker.finish();
    picker.reset();
    release();
    await late;
    assert.equal(board.refreshes, 1);
});

test('a shared board offers no picking', () => {
    const { picker } = pickerHarness({ shared: true });
    picker.start();
    assert.equal(picker.active, false);
});

test('deleting a card says what goes with it', () => {
    const confirmation = cardDeletionConfirmation({ displayId: 'VIBE-2', title: 'A card' });
    assert.match(confirmation.message, /VIBE-2 · A card.*discussion, attachments.*Session recordings are kept.*cannot be undone/);
    assert.equal(confirmation.danger, true);
});

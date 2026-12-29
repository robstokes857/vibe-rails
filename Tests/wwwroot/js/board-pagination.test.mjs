import test from 'node:test';
import assert from 'node:assert/strict';
import { BoardController } from '../../../VibeRails/wwwroot/js/modules/board-controller.js';

function harness() {
    const requests = [], toasts = [];
    const controller = new BoardController({
        currentView: 'board',
        apiCall(url, method, body, options) {
            return new Promise((resolve, reject) => requests.push({ url, options, resolve, reject }));
        },
        showToast(...args) { toasts.push(args); }
    });
    controller.root = { isConnected: true };
    controller.epicPicker.render = controller.epicsTab.render = () => {}; // This fixture exercises paging without the epic DOM.
    controller.queryAll = () => [];
    controller.renderLanes = () => {};
    controller.state.boardId = 'main';
    controller.state.cards = [{ id: 'a', columnId: 'done' }];
    controller.cardPage = {
        lanes: [{ columnId: 'done', totalCount: 120, filteredCount: 120, nextOffset: 30, hasMore: true,
            continuationToken: 'order-a' }],
        filteredCount: 120, blockedCount: 2, remainingPoints: 8, flaggedCount: 3,
        tags: ['tag-on-unloaded-card'], assignees: []
    };
    controller._cardPageGeneration = controller._refreshGeneration;
    return { controller, requests, toasts };
}

test('each lane renders flagged cards first while preserving order within each group', () => {
    const { controller } = harness();
    const host = { innerHTML: '' };
    controller.state.columns = ['open', 'done'].map((id, position) => ({ id, position, name: id, color: '#123456' }));
    controller.state.cards = controller.state.columns.flatMap(({ id }) => [
        { id: `${id}-plain-first`, columnId: id, position: 0 },
        { id: `${id}-flag-second`, columnId: id, position: 8, flagged: true },
        { id: `${id}-plain-second`, columnId: id, position: 1, flagged: false },
        { id: `${id}-flag-first`, columnId: id, position: 3, flagged: true }
    ]);
    controller.query = selector => selector === '[data-board-lanes]' ? host : null;
    controller.captureScroll = () => ({});
    controller.restoreScroll = () => {};
    controller.bindDragAndDrop = () => {};
    controller.bindLaneInfiniteScroll = () => {};
    controller.laneAgents = { button: () => '', mount() {}, updateActivity() {} };
    const rendered = [];
    controller.renderCard = card => { rendered.push(card.id); return card.id; };
    BoardController.prototype.renderLanes.call(controller);
    assert.deepEqual(rendered, ['open', 'done'].flatMap(id =>
        [`${id}-flag-first`, `${id}-flag-second`, `${id}-plain-first`, `${id}-plain-second`]));
});

test('scroll requests one page at a time, deduplicates activity, and advances server offset', async () => {
    const { controller, requests } = harness();
    const pending = controller.loadMoreCards('done');
    await controller.loadMoreCards('done');
    assert.equal(requests.length, 1);
    const query = new URL(requests[0].url, 'http://local').searchParams;
    assert.equal(query.get('pageSize'), '30');
    assert.equal(query.get('columnId'), 'done');
    assert.equal(query.get('offset'), '30');
    assert.equal(query.get('continuationToken'), 'order-a');
    requests[0].resolve({ cards: [{ id: 'a', title: 'updated' }, { id: 'b' }],
        lanes: [{ columnId: 'done', nextOffset: 60, hasMore: false, continuationToken: 'order-a' }] });
    await pending;
    assert.deepEqual(controller.state.cards.map(card => card.id), ['a', 'b']);
    assert.equal(controller.state.cards[0].title, 'updated');
    assert.equal(controller.cardPage.lanes[0].nextOffset, 60);
    await controller.loadMoreCards('done');
    assert.equal(requests.length, 1);
});

test('drag scrolling cannot start a page request that would replace the dragged card', async () => {
    const { controller, requests } = harness();
    controller._boardDragging = true;
    await controller.loadMoreCards('done');
    assert.equal(requests.length, 0);
});

test('starting a drag cancels an in-flight page before it can replace the lanes', async () => {
    const { controller, requests } = harness();
    let renders = 0;
    controller.renderLanes = () => { renders++; };
    const pending = controller.loadMoreCards('done');
    controller.beginBoardDrag();
    assert.equal(requests[0].options.signal.aborted, true);
    requests[0].resolve({ cards: [{ id: 'late' }], lanes: [{ columnId: 'done', hasMore: false }] });
    await pending;
    assert.deepEqual(controller.state.cards.map(card => card.id), ['a']);
    assert.equal(renders, 0);
    controller.endBoardDrag();
    assert.equal(renders, 1, 'a cancelled selection restores the page loading button');
});

test('an ordering change restarts paging instead of hiding a promoted card behind the offset', async () => {
    const { controller, requests } = harness();
    let refreshes = 0;
    controller.refresh = async () => { refreshes += 1; };
    const pending = controller.loadMoreCards('done');
    requests[0].resolve({ cards: [{ id: 'promoted' }], lanes: [{ columnId: 'done', nextOffset: 30,
        hasMore: true, continuationToken: 'order-b', restartRequired: true }] });
    await pending;
    assert.equal(refreshes, 1);
    assert.deepEqual(controller.state.cards.map(card => card.id), ['a']);
});

test('a stale page cannot append to another board or a refreshed filter result', async () => {
    for (const invalidate of [c => { c.state.boardId = 'other'; }, c => { c._refreshGeneration++; },
        c => { c.root = { isConnected: true }; }, c => c.cancelPageRequests()]) {
        const { controller, requests } = harness();
        const pending = controller.loadMoreCards('done');
        invalidate(controller);
        requests[0].resolve({ cards: [{ id: 'stale' }] });
        await pending;
        assert.deepEqual(controller.state.cards.map(card => card.id), ['a']);
    }
});

test('failed pages can be retried at the same offset', async () => {
    const { controller, requests, toasts } = harness();
    const first = controller.loadMoreCards('done');
    requests[0].reject(new Error('Temporary error'));
    await first;
    assert.equal(toasts.length, 1);
    const retry = controller.loadMoreCards('done');
    assert.equal(requests[1].url, requests[0].url);
    requests[1].resolve({ cards: [], lanes: [{ columnId: 'done', hasMore: false }] });
    await retry;
});

test('scroll cannot combine a new filter with the preceding page offset during debounce', async () => {
    const { controller, requests } = harness();
    controller.state.filters.q = 'new filter';
    controller.filtersChanged(true);
    clearTimeout(controller._filterTimer);
    await controller.loadMoreCards('done');
    assert.equal(requests.length, 0, 'wait for the first page of the new filter before loading more');
});

test('scroll cannot start an old-offset request while a full refresh is pending', async () => {
    const { controller, requests } = harness();
    controller.setBusy = () => {};
    controller.renderAll = () => {};
    controller.persistBoardSelection = () => {};
    controller._loadedBoardId = 'main';
    const refresh = controller.refresh();
    assert.equal(requests.length, 1, 'board catalog request is pending');
    await controller.loadMoreCards('done');
    assert.equal(requests.length, 1, 'no lane request may use the preceding full page');
    requests[0].resolve({ boards: [{ id: 'main' }] });
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
    const columns = requests.find(request => request.url.includes('/columns'));
    const firstPage = requests.find(request => request.url.includes('/cards?'));
    assert.ok(columns && firstPage);
    columns.resolve({ columns: [{ id: 'done' }] });
    firstPage.resolve({ cards: [{ id: 'fresh' }], lanes: [{ columnId: 'done', nextOffset: 30, hasMore: true }] });
    await refresh;
    const more = controller.loadMoreCards('done');
    assert.equal(requests.length, 4, 'the newly installed first page may now load its continuation');
    requests[3].resolve({ cards: [{ id: 'next' }], lanes: [{ columnId: 'done', nextOffset: 31, hasMore: false }] });
    await more;
    assert.deepEqual(controller.state.cards.map(card => card.id), ['fresh', 'next']);
});

test('the header shows a labeled flagged count for open lanes, including unloaded cards', () => {
    const { controller } = harness();
    const stats = { innerHTML: '' };
    controller.query = selector => selector === '[data-board-stats]' ? stats : null;
    controller.renderToolbar();
    assert.match(stats.innerHTML, /<strong>3<\/strong> flagged/);
    assert.match(stats.innerHTML, /is-flagged/);
    assert.match(stats.innerHTML, /Cards that need your attention/);
    assert.doesNotMatch(stats.innerHTML, /pts/);

    controller.cardPage = null;
    controller.state.columns = [
        { id: 'open', name: 'In Progress' },
        { id: 'done', name: 'Done' }
    ];
    controller.state.cards = [
        { id: 'open-flag', columnId: 'open', flagged: true, blocked: false, points: 5 },
        { id: 'done-flag', columnId: 'done', flagged: true, blocked: false, points: 8 },
        { id: 'open-plain', columnId: 'open', flagged: false, blocked: true, points: 2 }
    ];
    // Same scope as the points total it replaced: the flag on the Done card is not counted.
    assert.deepEqual(controller.stats(), { cards: 3, blocked: 1, flagged: 1 });
    controller.renderToolbar();
    assert.match(stats.innerHTML, /<strong>1<\/strong> flagged/);
});

test('counts, filter options, and search results include unloaded cards', async () => {
    const { controller, requests } = harness();
    controller.state.filters.q = 'deep history';
    assert.deepEqual(controller.stats(), { cards: 120, blocked: 2, flagged: 3 });
    assert.equal(controller.filteredCards().length, 1, 'server-filtered results are not filtered a second time');
    const pending = controller.loadMoreCards('done');
    assert.equal(new URL(requests[0].url, 'http://local').searchParams.get('q'), 'deep history');
    requests[0].resolve({ cards: [] });
    await pending;
});

// VIBE-322: a further page of a long Done lane used to repaint every lane, once per page.
function appendHarness() {
    const h = harness();
    let renders = 0;
    h.controller.renderLanes = () => { renders++; };
    const inserted = [];
    const counts = [{ textContent: '120' }, { textContent: '120' }];
    const more = { disabled: true, textContent: 'Loading…', removed: false,
        insertAdjacentHTML(where, html) { inserted.push([where, html]); }, remove() { this.removed = true; } };
    const tiles = [{ dataset: { cardId: 'a' } }];
    const list = { dataset: { columnId: 'done' },
        querySelector: selector => selector === '[data-board-action="load-more"]' ? more : null,
        querySelectorAll: () => tiles,
        insertAdjacentHTML: () => assert.fail('the Load more button is the anchor'),
        closest: () => ({ querySelectorAll: () => counts }) };
    h.controller.queryAll = selector => selector === '.board-lane-list' ? [list] : [];
    h.controller.query = () => null;
    h.controller.renderCard = card => `<${card.id}>`;
    h.controller.state.cards = [{ id: 'a', columnId: 'done', position: 0 }];
    return { ...h, inserted, counts, more, tiles, renders: () => renders };
}

const nextPage = (cards, lane = {}) => ({ cards, lanes: [{ columnId: 'done', totalCount: 121, filteredCount: 121,
    nextOffset: 33, hasMore: true, continuationToken: 'order-a', ...lane }] });

test('a further lane page is appended to its lane without repainting the board', async () => {
    const h = appendHarness();
    const pending = h.controller.loadMoreCards('done');
    h.requests[0].resolve(nextPage([{ id: 'c', columnId: 'done', position: 2 }, { id: 'b', columnId: 'done', position: 1 }]));
    await pending;
    assert.equal(h.renders(), 0);
    assert.deepEqual(h.inserted, [['beforebegin', '<b><c>']]);
    assert.equal(h.more.disabled, false);
    assert.equal(h.more.textContent, 'Load more (3 of 121)');
    assert.deepEqual(h.counts.map(count => count.textContent), ['121', '121']);
    assert.deepEqual(h.controller.state.cards.map(card => card.id), ['a', 'c', 'b']);
});

test('the last lane page removes Load more', async () => {
    const h = appendHarness();
    const pending = h.controller.loadMoreCards('done');
    h.requests[0].resolve(nextPage([{ id: 'b', columnId: 'done', position: 1 }], { hasMore: false }));
    await pending;
    assert.equal(h.renders(), 0);
    assert.equal(h.more.removed, true);
});

test('a page that does not line up with the rendered lane repaints instead', async () => {
    const cases = [
        ['a card already shown moved into the page', h => h.controller.state.cards.push({ id: 'b', columnId: 'open', position: 0 })],
        ['the rendered tiles are not the loaded cards', h => h.tiles.push({ dataset: { cardId: 'ghost' } })],
        ['the page sorts before the last tile', h => { h.controller.state.cards[0].position = 9; }],
        ['the lane is collapsed', h => h.controller.collapsedLaneIds.add('done')]
    ];
    for (const [name, prepare] of cases) {
        const h = appendHarness();
        prepare(h);
        const pending = h.controller.loadMoreCards('done');
        h.requests[0].resolve(nextPage([{ id: 'b', columnId: 'done', position: 1 }]));
        await pending;
        assert.deepEqual(h.inserted, [], name);
        assert.equal(h.renders(), 1, name);
    }
});

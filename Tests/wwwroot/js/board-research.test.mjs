import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    mountCardResearch, newCardResearchMarkup, researchSectionMarkup, researchStamp, researchStatusText, researchView
} from '../../../VibeRails/wwwroot/js/modules/board-research.js';
import { researchBadgeHtml, researchBadgeLabel, ResearchTiles } from '../../../VibeRails/wwwroot/js/modules/board-research-progress.js';

const turn = () => new Promise(resolve => setImmediate(resolve));
const research = (text, author = { kind: 'system', label: 'Card research' }, versions = 1) =>
    ({ research: { latest: { id: 'v', text, author, createdAt: '2026-12-10T15:41:00Z' }, versions } });

test('the section draws the current research, an agent\'s removal, or nothing', () => {
    assert.equal(researchView(research('Findings')), 'findings');
    assert.equal(researchView(research('', { kind: 'agent', label: 'Claude' })), 'findings', 'empty text is still text');
    // An agent removed it: the owner should see that. The owner deleted it: nothing to draw.
    assert.equal(researchView(research(null, { kind: 'agent', label: 'Codex', cli: 'codex' }, 2)), 'removed');
    assert.equal(researchView(research(null, { kind: 'system', label: 'VibeRails' }, 2)), 'removed');
    assert.equal(researchView(research(null, { kind: 'user', label: 'You' }, 2)), '');
    for (const card of [null, {}, { research: null }, { research: {} }, { comments: [{ author: { kind: 'system', label: 'Card research' } }] }])
        assert.equal(researchView(card), '', 'a card without research, whatever its comments say');
});

test('a card\'s research is identified by its newest version, so an agent\'s change is seen by the open editor', () => {
    const stamp = card => JSON.stringify(researchStamp(card));
    const first = research('Findings');
    assert.equal(stamp(first), stamp(research('Findings')), 'the same version reads the same');
    // A new version has a new id; a removal is a version too.
    const edited = { research: { latest: { ...first.research.latest, id: 'v2', text: 'Corrected' }, versions: 2 } };
    const removed = { research: { latest: { ...first.research.latest, id: 'v3', text: null }, versions: 3 } };
    assert.notEqual(stamp(edited), stamp(first));
    assert.notEqual(stamp(removed), stamp(edited));
    for (const card of [null, {}, { research: null }, { research: {} }])
        assert.equal(researchStamp(card), null, 'no research');
    assert.notEqual(stamp(first), stamp({}), 'research that was deleted is a change');
});

test('the section is visible at once when the card has something to draw, and History starts closed and hidden', () => {
    assert.match(researchSectionMarkup(), /data-card-research data-research-view="" hidden>/);
    assert.match(researchSectionMarkup('findings'), /data-card-research data-research-view="findings">/);
    assert.match(researchSectionMarkup('removed'), /data-card-research data-research-view="removed">/);
    // Only the two known views reach the markup.
    assert.match(researchSectionMarkup('"><script>'), /data-research-view="">/);
    for (const html of [researchSectionMarkup(), researchSectionMarkup('findings'), researchSectionMarkup('removed')]) {
        assert.match(html, /data-research-status role="status" aria-live="polite"/);
        assert.match(html, /data-research-findings/);
        assert.match(html, /<details class="board-research-history" data-research-history hidden>\s*<summary><span data-research-history-label>History<\/span><\/summary>/);
        assert.match(html, /data-research-history-list/);
        assert.match(html, /<button type="button"[^>]+data-research-request hidden>/);
        assert.doesNotMatch(html, /What gets shared\?|linked viberails\.ai account is required|uncommitted files/);
        assert.doesNotMatch(html, /data-research-brief|<details[^>]* open/);
    }
    const source = readFileSync('VibeRails/wwwroot/js/modules/board-research.js', 'utf8');
    assert.doesNotMatch(source, /View findings|renderCommentHtml/, 'the research is drawn once, by the comment renderer');
});

test('status says what the section shows without sending the reader to Comments', () => {
    assert.equal(researchStatusText({ state: 'complete' }, 'findings'), 'Research complete. Check these findings against your current working files.');
    assert.equal(researchStatusText({ state: 'complete' }, 'findings', { author: { kind: 'agent' } }),
        'Check these findings against your current working files.');
    assert.equal(researchStatusText({ state: 'complete' }), "This card's research was deleted.");
    assert.equal(researchStatusText({ state: 'complete' }, 'removed'), 'An agent removed this research. History shows what it said.');
    assert.equal(researchStatusText({ state: 'complete', reason: 'account_required' }, 'findings'), 'Link your viberails.ai account to research cards.');
    assert.equal(researchStatusText({ state: 'running' }), 'Researching…');
    assert.match(researchStatusText({ state: 'queued', reason: 'retry' }), /Trying once more/);
    assert.match(researchStatusText({ state: 'queued', reason: 'changed' }), /research will run again/);
    assert.match(researchStatusText({ state: 'queued' }), /15 seconds without changes/);
    assert.match(researchStatusText({ state: 'queued', progress: { dueUtc: '2000-01-01T00:00:00Z' } }), /is queued/);
    assert.match(researchStatusText({ state: 'waiting' }), /at least 20 characters/);
    assert.equal(researchStatusText({ state: 'off' }), 'This card is ineligible for automatic research.');
    assert.equal(researchStatusText({ state: 'skipped' }), 'Not researched: agent work started on this card first.');
    for (const state of ['complete', 'running', 'queued', 'waiting', 'skipped', 'cancelled', 'stale', 'failed', 'off'])
        assert.doesNotMatch(researchStatusText({ state }, 'findings'), /saved in Comments/);
});

test('badges count down to eligibility and wait for the server to report a running attempt', () => {
    const dueUtc = '2026-12-15T08:00:15Z';
    const due = Date.parse(dueUtc);
    const queued = { state: 'queued', dueUtc };
    assert.equal(researchBadgeLabel(queued, due - 15000), 'Research in 15s');
    assert.equal(researchBadgeLabel(queued, due - 1), 'Research in 1s');
    assert.equal(researchBadgeLabel(queued, due), 'Research queued');
    assert.equal(researchBadgeLabel(queued, due + 90000), 'Research queued');
    assert.equal(researchBadgeLabel({ ...queued, retry: true }, due - 59001), 'Research retry in 60s');
    assert.doesNotMatch(researchBadgeHtml(queued), /vb-spinner|aria-live/);
    assert.match(researchBadgeHtml({ state: 'running' }), /vb-spinner.*Researching/);
    assert.match(researchBadgeHtml({ state: 'failed' }), /Research failed/);
    assert.equal(researchBadgeLabel({ state: 'complete', endedUtc: dueUtc }, due + 1200), 'Research complete');
    assert.equal(researchBadgeLabel({ state: 'complete', endedUtc: dueUtc }, due + 5000), '');
    for (const state of ['skipped', 'off', 'waiting', 'cancelled', 'stale', 'complete', '<script>'])
        assert.equal(researchBadgeHtml({ state }), '');
});

test('only countdowns offer Send now and running steps use the actual start time without ticking announcements', () => {
    const now = Date.parse('2026-12-15T08:00:00Z');
    const pending = { state: 'queued', dueUtc: new Date(now + 15000).toISOString() };
    assert.match(researchBadgeHtml(pending, now), /<button.*Send now/);
    assert.match(researchBadgeHtml({ ...pending, retry: true }, now), /<button.*Send now/);
    assert.doesNotMatch(researchBadgeHtml(pending, now + 15000), /<button/);
    const progress = { state: 'running', startedUtc: new Date(now).toISOString(), step: 3, sourceCount: 2 };
    assert.equal(researchBadgeLabel(progress, now + 74000), 'Researching step 3 · 1:14');
    assert.equal(researchBadgeLabel(progress, now - 2000), 'Researching step 3 · 0:00');
    assert.doesNotMatch(researchBadgeHtml(progress, now), /<button|aria-live/);
    assert.doesNotMatch(researchBadgeHtml({ ...progress, step: '<script>' }, now), /script/);
    assert.equal(researchStatusText({ state: 'running', progress }), 'Step 3 · 2 sources read · Reviewing the results…');
    assert.match(researchStatusText({ state: 'running', progress: { ...progress, sourceCount: 1 } }), /1 source read/);
});

test('a partial activity read updates only pending tiles and a full read drops missing cards', () => {
    const tiles = new ResearchTiles();
    tiles.update(null, [{ id: 'a', researchProgress: { state: 'queued' } }, { id: 'b', researchProgress: { state: 'failed' } }]);
    assert.equal(tiles.polling, true);
    assert.equal(tiles.pending('b'), false);
    tiles.update(null, [{ id: 'a', researchProgress: { state: 'running' } }], ['a']);
    assert.match(tiles.html('a'), /Researching/);
    assert.match(tiles.html('b'), /Research failed/);
    tiles.update(null, [], ['a']);
    assert.equal(tiles.polling, false);
    assert.equal(tiles.html('a'), '');
    tiles.update(null, []);
    assert.equal(tiles.html('b'), '');
});

test('research an agent saved reads as findings even where automatic research never ran', () => {
    // No automatic attempt on this card: the line is about the research the section shows.
    for (const state of ['off', 'skipped'])
        assert.equal(researchStatusText({ state }, 'findings'), 'Check these findings against your current working files.');
    assert.equal(researchStatusText({ state: 'off' }, 'removed'), 'An agent removed this research. History shows what it said.');
    // An attempt in flight, or one that ended without findings, still says so above older research.
    assert.equal(researchStatusText({ state: 'running' }, 'findings'), 'Researching…');
    assert.equal(researchStatusText({ state: 'failed' }, 'findings'), 'Research did not finish. Your card is unchanged.');
    assert.match(researchStatusText({ state: 'stale' }, 'findings'), /findings were not saved/);
    assert.match(researchStatusText({ state: 'stale', reason: 'research_changed' }, 'findings'), /newer version was kept/);
});

test('the new-card editor discloses research sources and retention without a switch', () => {
    const notice = newCardResearchMarkup();
    assert.match(notice, /linked account, Vibe Rails automatically researches/);
    assert.match(notice, /uncommitted files, other projects and personal folders/);
    assert.match(notice, /every eligible card, including imports/);
    assert.match(notice, /skips files ignored by Git and protected paths/);
    assert.match(notice, /project and Board context, attachments/);
    assert.match(notice, /relevant text files to OpenAI through viberails\.ai, which retains these exchanges/);
    assert.match(notice, /Board members can see synced findings/);
    assert.doesNotMatch(notice, /<input|role="switch"|\bPro\b|App settings/);
});

test('research status reports attachment changes and project moves', () => {
    assert.match(researchStatusText({ state: 'queued', reason: 'attachments_changed' }), /Attachments changed/);
    assert.match(researchStatusText({ state: 'queued', reason: 'project_changed' }), /new project/);
    assert.match(researchStatusText({ state: 'stale', reason: 'transferred' }), /different project/);
    assert.match(researchStatusText({ state: 'stale', reason: 'attachments_changed' }), /current files/);
});

function section(view = '') {
    const status = { textContent: '' };
    const request = Object.assign(new EventTarget(), { hidden: true, disabled: false, textContent: '' });
    const elements = { '[data-research-status]': status, '[data-research-request]': request };
    const root = { hidden: true, isConnected: true, dataset: { researchView: view },
        querySelector: selector => elements[selector] };
    return { root, status, request };
}

test('only the server can offer a fresh round, including older cards and cards with deleted findings', async () => {
    for (const [state, view, label, shortcut = null] of [
        ['off', '', 'Research now', 'Research'], ['off', 'findings', '', 'Research again'],
        ['complete', '', 'Research now'], ['complete', 'findings', '', 'Research again'],
        ['failed', '', 'Retry research', 'Retry research'], ['failed', 'findings', 'Retry research', 'Retry research'],
        ['stale', 'findings', '', 'Research again']
    ]) {
        const { root, request, status } = section(view);
        root.dataset.researchOwnerRemoved = String(state === 'complete' && !view);
        let menu;
        const control = mountCardResearch({ apiCall: async () => ({ state, requestToken: 'one' }) }, root, { id: 'c' },
            { onMenuAction: label => { menu = label; } });
        await turn();
        assert.equal(root.hidden, false);
        assert.equal(request.hidden, !label);
        assert.equal(request.textContent, label);
        assert.equal(menu, shortcut);
        assert.doesNotMatch(status.textContent, /ineligible/);
        control.dispose();
    }
    for (const state of ['off', 'skipped', 'waiting', 'queued', 'running', 'complete', 'failed']) {
        const { root, request } = section();
        const control = mountCardResearch({ apiCall: async () => ({ state }) }, root, { id: 'c' });
        await turn();
        assert.equal(request.hidden, true, state);
        assert.equal(root.hidden, state === 'off', state);
        control.dispose();
    }
});

test('Research again is a menu command that reports in the status line, and a section button only without a menu', async () => {
    const dueUtc = new Date(Date.now() + 15000).toISOString();
    for (const [first, route] of [
        [{ state: 'complete', requestToken: 'one' }, 'request?requestToken=one'],
        [{ state: 'queued', reason: 'changed', progress: { state: 'queued', dueUtc } }, `send-now?dueUtc=${encodeURIComponent(dueUtc)}`]
    ]) {
        let value = first, release;
        const posts = [], menu = [];
        const app = { apiCall: async (url, method) => {
            if (method === 'GET') return value;
            posts.push(url);
            return new Promise(resolve => { release = () => { value = { state: 'queued', progress: { state: 'queued' } }; resolve(value); }; });
        } };
        const { root, request, status } = section('findings');
        const control = mountCardResearch(app, root, { id: 'c' }, { onMenuAction: label => menu.push(label) });
        await turn();
        assert.equal(request.hidden, true, 'findings have no button above them');
        assert.equal(menu.at(-1), 'Research again');
        void control.sendNow();
        assert.equal(status.textContent, 'Sending…');
        assert.equal(menu.at(-1), null);
        void control.sendNow();
        release();
        await turn();
        assert.match(status.textContent, /^Research is queued/);
        assert.equal(request.hidden, true);
        assert.deepEqual(posts, [`/api/v1/board/cards/c/research/${route}`]);
        control.dispose();
    }
    const plain = section('findings');
    const control = mountCardResearch({ apiCall: async () => ({ state: 'complete', requestToken: 'one' }) }, plain.root, { id: 'c' });
    await turn();
    assert.equal(plain.request.hidden, false);
    assert.equal(plain.request.textContent, 'Research again');
    control.dispose();
});

test('two controls share one send, preserving the exact retry deadline and dropping stale polls', async () => {
    const { root, request } = section();
    const dueUtc = new Date(Date.now() + 60000).toISOString().replace('Z', '1234Z');
    const initial = { state: 'queued', progress: { state: 'queued', retry: true, dueUtc } };
    const queued = { state: 'queued', progress: { state: 'queued' } };
    const posts = [];
    let release, resolveOld;
    let reads = 0;
    const app = { apiCall: async (url, method) => {
        if (method === 'GET') {
            if (++reads === 1) return initial;
            if (reads === 2) return new Promise(resolve => { resolveOld = resolve; });
            return queued;
        }
        posts.push(url);
        return new Promise(resolve => { release = resolve; });
    } };
    const real = globalThis.setTimeout;
    let poll;
    globalThis.setTimeout = fn => { poll = fn; };
    const control = mountCardResearch(app, root, { id: 'c' });
    try {
        await turn();
        assert.equal(request.textContent, 'Retry now');
        void poll();
        request.dispatchEvent(new Event('click'));
        assert.equal(request.disabled, true);
        await control.sendNow({ disabled: false, textContent: 'Send now' });
        release(queued);
        await turn();
        resolveOld(initial);
        await turn();
        assert.equal(request.hidden, true);
        assert.deepEqual(posts, [`/api/v1/board/cards/c/research/send-now?dueUtc=${encodeURIComponent(dueUtc)}`]);
    } finally {
        control.dispose();
        globalThis.setTimeout = real;
    }
});

test('failed manual request reads current permissions, and closing the card drops a late response', async () => {
    const { root, request } = section();
    const posts = [], errors = [];
    let value = { state: 'failed', requestToken: 'one + /?' };
    let resolvePost;
    const app = {
        apiCall: async (url, method) => {
            if (method === 'GET') return value;
            posts.push(url);
            if (posts.length === 1) {
                value = { state: 'off', requestToken: 'two' };
                throw new Error('The card changed.');
            }
            return new Promise(resolve => { resolvePost = resolve; });
        },
        showToast: (_, message) => errors.push(message)
    };
    let menu;
    const control = mountCardResearch(app, root, { id: 'c 1' }, { onMenuAction: label => { menu = label; } });
    await turn();
    assert.equal(menu, 'Retry research');
    void control.sendNow();
    assert.equal(menu, null);
    await turn();
    assert.deepEqual(errors, ['The card changed.']);
    assert.equal(request.textContent, 'Research now');
    assert.equal(menu, 'Research');
    void control.sendNow();
    request.dispatchEvent(new Event('click'));
    control.dispose();
    resolvePost({ state: 'queued', progress: { state: 'queued' } });
    await turn();
    assert.equal(menu, null);
    assert.equal(request.hidden, false);
    assert.deepEqual(posts, ['/api/v1/board/cards/c%201/research/request?requestToken=one%20%2B%20%2F%3F',
        '/api/v1/board/cards/c%201/research/request?requestToken=two']);
});

test('the status line follows the read, with usage, and keeps findings visible for an ineligible card', async () => {
    let value = { state: 'complete', brief: 'B', inputTokens: 30654, outputTokens: 1706 };
    const calls = [];
    const app = { apiCall: async (url, method) => { calls.push([url, method]); return value; } };
    const shown = section('findings');
    const control = mountCardResearch(app, shown.root, { id: 'card a' });
    await turn();
    assert.deepEqual(calls, [['/api/v1/board/cards/card%20a/research', 'GET']]);
    assert.equal(shown.root.hidden, false);
    assert.equal(shown.status.textContent, `Research complete. Check these findings against your current working files. Used ${(30654).toLocaleString()} input and ${(1706).toLocaleString()} output tokens.`);
    // The owner deletes the research and the section is drawn again: the line stops pointing at it.
    shown.root.dataset.researchView = '';
    control.render();
    assert.match(shown.status.textContent, /^This card's research was deleted\./);
    // An agent removed it instead: the line says so.
    shown.root.dataset.researchView = 'removed';
    control.render();
    assert.match(shown.status.textContent, /^An agent removed this research\./);
    control.dispose();

    value = { state: 'off' };
    const off = section('findings');
    mountCardResearch(app, off.root, { id: 'c' });
    await turn();
    assert.equal(off.root.hidden, false, 'research stays readable on an ineligible card');
    assert.equal(off.status.textContent, 'Check these findings against your current working files.');
    const none = section();
    mountCardResearch(app, none.root, { id: 'c' });
    await turn();
    assert.equal(none.root.hidden, true);
    assert.equal(mountCardResearch(app, null, { id: 'c' }), null);
    assert.equal(mountCardResearch(app, none.root, { id: null }), null);
});

test('another round wakes an idle dialog and drops late responses on close', async () => {
    const updates = [];
    const completed = { state: 'complete', endedUtc: '2026-12-15T10:00:00Z' };
    let value = { state: 'complete', progress: completed };
    let reads = 0;
    const { root } = section('findings');
    const control = mountCardResearch({ apiCall: async () => { reads++; return value; } }, root, { id: 'card' },
        { onProgress: progress => updates.push(progress) });
    await turn();
    control.observeProgress(completed);
    control.observeProgress(undefined);
    assert.equal(reads, 1);
    const queued = { state: 'queued', dueUtc: '2026-12-15T10:10:00Z' };
    value = { state: 'queued', progress: queued };
    control.observeProgress(queued);
    control.observeProgress(queued);
    await turn();
    assert.equal(reads, 2);
    assert.deepEqual(updates, [completed, queued]);
    control.dispose();
    control.observeProgress({ state: 'running' });
    assert.equal(reads, 2);
});

test('idle cards renew permission after a small edit, new research version or linked session even with the same badge', async () => {
    const card = { id: 'c', updatedAt: '2026-12-15T10:00:00Z', sessions: [] };
    const progress = { state: 'failed' };
    let token = 'one', reads = 0;
    const app = { apiCall: async () => {
        reads++;
        return { state: 'failed', requestToken: token, progress };
    } };
    const { root, request } = section();
    const control = mountCardResearch(app, root, card);
    await turn();
    assert.equal(request.hidden, false);
    token = 'two';
    card.updatedAt = '2026-12-15T10:05:00Z';
    control.observeCard(card);
    await turn();
    control.observeCard(card);
    control.observeProgress(progress);
    assert.equal(reads, 2);
    card.research = research(null, { kind: 'user' }, 2).research;
    control.observeCard(card);
    await turn();
    assert.equal(reads, 3);
    token = null;
    card.sessions.push({ id: 'work' });
    control.observeCard(card);
    await turn();
    assert.equal(reads, 4);
    assert.equal(request.hidden, true);
    control.dispose();
});

test('new findings saved while the editor is open ask the owner to read the card again, once', async () => {
    const real = globalThis.setTimeout;
    const timers = [];
    globalThis.setTimeout = fn => { timers.push(fn); return timers.length; };
    try {
        let value = { state: 'running' };
        let read = 0;
        const { root, status } = section();
        const control = mountCardResearch({ apiCall: async () => value }, root, { id: 'c' }, { onFindings: () => read++ });
        await turn();
        assert.equal(read, 0);
        assert.equal(status.textContent, 'Researching…');
        assert.equal(timers.length, 1, 'a running attempt is polled');
        value = { state: 'complete', brief: 'Findings' };
        await timers.pop()();
        assert.equal(read, 1);
        assert.equal(timers.length, 0, 'a finished attempt is not polled');
        // The owner has not drawn the new research yet: the line must not call it deleted.
        assert.equal(status.textContent, 'Research complete. Check these findings against your current working files.');
        // Once the owner has drawn the section, the line speaks for what is in it.
        control.render();
        assert.match(status.textContent, /^This card's research was deleted\./, 'read again, and there was none');
        root.dataset.researchView = 'findings';
        control.render();
        assert.equal(status.textContent, 'Research complete. Check these findings against your current working files.');
        control.dispose();

        // Nobody to draw it (no owner callback): the line says only what is true now.
        value = { state: 'running' };
        const alone = section();
        mountCardResearch({ apiCall: async () => value }, alone.root, { id: 'c' });
        await turn();
        value = { state: 'complete', brief: 'Findings' };
        await timers.pop()();
        assert.match(alone.status.textContent, /^This card's research was deleted\./);

        // Findings that were already saved when the editor opened are part of the card it just read.
        read = 0;
        mountCardResearch({ apiCall: async () => value }, section().root, { id: 'c' }, { onFindings: () => read++ });
        await turn();
        assert.equal(read, 0);
    } finally { globalThis.setTimeout = real; }
});

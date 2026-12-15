import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    mountCardResearch, mountResearchSettings, researchSectionMarkup, researchSettingsMarkup, researchStamp, researchStatusText, researchView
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
    for (const html of [researchSectionMarkup(), researchSectionMarkup('findings')]) {
        assert.match(html, /data-research-status role="status" aria-live="polite"/);
        assert.match(html, /data-research-findings/);
        assert.match(html, /<details class="board-research-history" data-research-history hidden>\s*<summary><span data-research-history-label>History<\/span><\/summary>/);
        assert.match(html, /data-research-history-list/);
        assert.doesNotMatch(html, /<button|data-research-brief|<details[^>]* open/);
    }
    const source = readFileSync('VibeRails/wwwroot/js/modules/board-research.js', 'utf8');
    assert.doesNotMatch(source, /View findings|renderCommentHtml/, 'the research is drawn once, by the comment renderer');
});

test('status says what the section shows without sending the reader to Comments', () => {
    assert.equal(researchStatusText({ state: 'complete' }, 'findings'), 'Check these findings against your current working files.');
    assert.equal(researchStatusText({ state: 'complete' }), "This card's research was deleted.");
    assert.equal(researchStatusText({ state: 'complete' }, 'removed'), 'An agent removed this research. History shows what it said.');
    assert.equal(researchStatusText({ state: 'complete', reason: 'account_required' }, 'findings'), 'Link your viberails.ai account to research cards.');
    assert.equal(researchStatusText({ state: 'running' }), 'Researching…');
    assert.match(researchStatusText({ state: 'queued', reason: 'retry' }), /Trying once more/);
    assert.match(researchStatusText({ state: 'queued', reason: 'changed' }), /research will run again/);
    assert.match(researchStatusText({ state: 'queued' }), /15 seconds without changes/);
    assert.match(researchSettingsMarkup(), /15 seconds without changes/);
    assert.match(researchStatusText({ state: 'queued', progress: { dueUtc: '2000-01-01T00:00:00Z' } }), /is queued/);
    assert.match(researchStatusText({ state: 'waiting' }), /at least 20 characters/);
    assert.equal(researchStatusText({ state: 'off' }), 'Automatic research is off for this card.');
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
    assert.match(researchBadgeHtml({ state: 'running' }), /vb-spinner.*Researching card/);
    assert.match(researchBadgeHtml({ state: 'failed' }), /Research failed/);
    assert.equal(researchBadgeLabel({ state: 'complete', endedUtc: dueUtc }, due + 1200), 'Research complete');
    assert.equal(researchBadgeLabel({ state: 'complete', endedUtc: dueUtc }, due + 5000), '');
    for (const state of ['skipped', 'off', 'waiting', 'cancelled', 'stale', 'complete', '<script>'])
        assert.equal(researchBadgeHtml({ state }), '');
});

test('a partial activity read updates only pending tiles and a full read drops missing cards', () => {
    const tiles = new ResearchTiles();
    tiles.update(null, [{ id: 'a', researchProgress: { state: 'queued' } }, { id: 'b', researchProgress: { state: 'failed' } }]);
    assert.equal(tiles.polling, true);
    assert.equal(tiles.pending('b'), false);
    tiles.update(null, [{ id: 'a', researchProgress: { state: 'running' } }], ['a']);
    assert.match(tiles.html('a'), /Researching card/);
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

function settings() {
    const toggle = { checked: false, disabled: true, addEventListener() {} };
    const message = { textContent: '' };
    const root = { isConnected: true, querySelector: selector => selector === 'input' ? toggle : selector === '[data-research-message]' ? message : null };
    return { root, toggle, message };
}

// Owner decision, 2026-12-11: items pulled from Jira or Azure DevOps are researched like typed cards.
test('Jira and Azure DevOps boards can switch research on; a read-only shared copy cannot', async () => {
    const disclosure = researchSettingsMarkup();
    assert.match(disclosure, /items pulled from Jira or Azure DevOps/);
    assert.match(disclosure, /findings are not posted to Jira or Azure DevOps/);
    const app = { apiCall: async () => ({ enabled: true }) };
    for (const board of [{ id: 'local' }, { id: 'jira', isJiraBoard: true, remoteProvider: 'jira' }, { id: 'ado', remoteProvider: 'ado' }]) {
        const { root, toggle, message } = settings();
        const dispose = mountResearchSettings(app, root, board);
        await turn();
        assert.equal(toggle.disabled, false, board.id);
        assert.equal(toggle.checked, true, board.id);
        assert.equal(message.textContent, 'Requires a linked viberails.ai account.', board.id);
        dispose();
    }
    const shared = settings();
    mountResearchSettings(app, shared.root, { id: 'shared', shared: true });
    await turn();
    assert.equal(shared.toggle.disabled, true);
    assert.equal(shared.message.textContent, 'Research is available on your local boards.');
});

function section(view = '') {
    const status = { textContent: '' };
    const root = { hidden: true, isConnected: true, dataset: { researchView: view },
        querySelector: selector => selector === '[data-research-status]' ? status : null };
    return { root, status };
}

test('the status line follows the read, with usage, and stays visible for research on a board with research off', async () => {
    let value = { state: 'complete', brief: 'B', inputTokens: 30654, outputTokens: 1706 };
    const calls = [];
    const app = { apiCall: async (url, method) => { calls.push([url, method]); return value; } };
    const shown = section('findings');
    const control = mountCardResearch(app, shown.root, { id: 'card a' });
    await turn();
    assert.deepEqual(calls, [['/api/v1/board/cards/card%20a/research', 'GET']]);
    assert.equal(shown.root.hidden, false);
    assert.equal(shown.status.textContent, `Check these findings against your current working files. Used ${(30654).toLocaleString()} input and ${(1706).toLocaleString()} output tokens.`);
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
    assert.equal(off.root.hidden, false, 'research stays readable on a board with research off');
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
        assert.equal(status.textContent, 'Check these findings against your current working files.');
        // Once the owner has drawn the section, the line speaks for what is in it.
        control.render();
        assert.match(status.textContent, /^This card's research was deleted\./, 'read again, and there was none');
        root.dataset.researchView = 'findings';
        control.render();
        assert.equal(status.textContent, 'Check these findings against your current working files.');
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

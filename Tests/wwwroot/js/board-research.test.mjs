import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    isResearchComment, latestResearchComment, mountCardResearch, researchFindingsBody, researchSectionMarkup, researchStatusText
} from '../../../VibeRails/wwwroot/js/modules/board-research.js';
import { renderCommentHtml } from '../../../VibeRails/wwwroot/js/modules/board-text.js';

const turn = () => new Promise(resolve => setImmediate(resolve));
const research = (id, createdAt, body = '## Research\n\n## Findings\n\nText') =>
    ({ id, createdAt, body, author: { kind: 'system', label: 'Card research' } });

test('only the comment VibeRails writes for research counts, and the newest one is the findings', () => {
    assert.equal(isResearchComment(research('a', '2026-12-10T15:41:00Z')), true);
    for (const entry of [null, {}, { author: { kind: 'user', label: 'Card research' } }, { author: { kind: 'system', label: 'VibeRails' } },
        { author: { kind: 'agent', label: 'Card research' } }])
        assert.equal(isResearchComment(entry), false);
    assert.equal(latestResearchComment(null), null);
    assert.equal(latestResearchComment({ comments: [{ id: 'user', author: { kind: 'user' } }] }), null);
    const card = { comments: [research('new', '2026-12-10T16:00:00Z'), { id: 'user', author: { kind: 'user' }, createdAt: '2026-12-10T17:00:00Z' },
        research('old', '2026-12-10T15:41:00Z'), research('tie', '2026-12-10T16:00:00Z')] };
    assert.equal(latestResearchComment(card).id, 'tie', 'same instant: the later id');
    assert.equal(card.comments.length, 4, 'the card is not reordered');
});

test('the findings start at the findings: the comment\'s own Research heading is not repeated', () => {
    assert.equal(researchFindingsBody('## Research\n\n## Findings\n\n**Verified**'), '## Findings\n\n**Verified**');
    assert.equal(researchFindingsBody('## Research\r\n\r\nPlain findings'), 'Plain findings');
    // Only a leading heading that is exactly "Research" goes.
    for (const body of ['## Findings\n\n## Research\n\nlater', '## Research notes\n\ntext', 'Research\n\ntext', ''])
        assert.equal(researchFindingsBody(body), body);
    assert.equal(researchFindingsBody(null), '');
    assert.doesNotMatch(renderCommentHtml(researchFindingsBody('## Research\n\n## Findings\n\nText')), /Research<\/h2>/);
});

test('the section is visible at once when the card has findings, and never offers a disclosure or a button', () => {
    assert.match(researchSectionMarkup(), /data-card-research hidden>/);
    assert.match(researchSectionMarkup(true), /data-card-research>/);
    for (const html of [researchSectionMarkup(), researchSectionMarkup(true)]) {
        assert.match(html, /data-research-status role="status" aria-live="polite"/);
        assert.match(html, /data-research-findings/);
        assert.doesNotMatch(html, /<details|<summary|<button|data-research-brief/);
    }
    const source = readFileSync('VibeRails/wwwroot/js/modules/board-research.js', 'utf8');
    assert.doesNotMatch(source, /View findings|renderCommentHtml/, 'the findings are drawn once, by the comment renderer');
});

test('status says where the findings are without sending the reader to Comments', () => {
    assert.equal(researchStatusText({ state: 'complete' }, true), 'Check these findings against your current working files.');
    assert.equal(researchStatusText({ state: 'complete' }, false), 'Research finished, but its findings are no longer among the comments of this card.');
    assert.equal(researchStatusText({ state: 'complete', reason: 'account_required' }, true), 'Link your viberails.ai account to research cards.');
    assert.equal(researchStatusText({ state: 'running' }), 'Researching…');
    assert.match(researchStatusText({ state: 'queued', reason: 'retry' }), /Trying once more/);
    assert.match(researchStatusText({ state: 'queued', reason: 'changed' }), /research will run again/);
    assert.match(researchStatusText({ state: 'waiting' }), /at least 20 characters/);
    assert.equal(researchStatusText({ state: 'off' }), 'Automatic research is off for this card.');
    for (const state of ['complete', 'running', 'queued', 'waiting', 'skipped', 'cancelled', 'stale', 'failed', 'off'])
        assert.doesNotMatch(researchStatusText({ state }, true), /saved in Comments/);
});

function section({ findings = false } = {}) {
    const status = { textContent: '' };
    const host = { firstElementChild: findings ? {} : null };
    const root = { hidden: true, isConnected: true,
        querySelector: selector => selector === '[data-research-status]' ? status : selector === '[data-research-findings]' ? host : null };
    return { root, status, host };
}

test('the status line follows the read, with usage, and stays visible for findings on a board with research off', async () => {
    let value = { state: 'complete', brief: 'B', inputTokens: 30654, outputTokens: 1706 };
    const calls = [];
    const app = { apiCall: async (url, method) => { calls.push([url, method]); return value; } };
    const shown = section({ findings: true });
    const control = mountCardResearch(app, shown.root, { id: 'card a' });
    await turn();
    assert.deepEqual(calls, [['/api/v1/board/cards/card%20a/research', 'GET']]);
    assert.equal(shown.root.hidden, false);
    assert.equal(shown.status.textContent, `Check these findings against your current working files. Used ${(30654).toLocaleString()} input and ${(1706).toLocaleString()} output tokens.`);
    // The owner deletes the findings comment and renders again: the line stops pointing at them.
    shown.host.firstElementChild = null;
    control.render();
    assert.match(shown.status.textContent, /^Research finished, but its findings are no longer among the comments/);
    control.dispose();

    value = { state: 'off' };
    const off = section({ findings: true });
    mountCardResearch(app, off.root, { id: 'c' });
    await turn();
    assert.equal(off.root.hidden, false, 'findings from an earlier run stay readable');
    const none = section();
    mountCardResearch(app, none.root, { id: 'c' });
    await turn();
    assert.equal(none.root.hidden, true);
    assert.equal(mountCardResearch(app, null, { id: 'c' }), null);
    assert.equal(mountCardResearch(app, none.root, { id: null }), null);
});

test('new findings saved while the editor is open ask the owner to read the card again, once', async () => {
    const real = globalThis.setTimeout;
    const timers = [];
    globalThis.setTimeout = fn => { timers.push(fn); return timers.length; };
    try {
        let value = { state: 'running' };
        let read = 0;
        const { root, status, host } = section();
        const control = mountCardResearch({ apiCall: async () => value }, root, { id: 'c' }, { onFindings: () => read++ });
        await turn();
        assert.equal(read, 0);
        assert.equal(status.textContent, 'Researching…');
        assert.equal(timers.length, 1, 'a running attempt is polled');
        value = { state: 'complete', brief: 'Findings' };
        await timers.pop()();
        assert.equal(read, 1);
        assert.equal(timers.length, 0, 'a finished attempt is not polled');
        // The owner has not drawn the new comment yet: the line must not call the findings missing.
        assert.equal(status.textContent, 'Check these findings against your current working files.');
        // Once the owner has drawn the discussion, the section speaks for what is in it.
        control.render();
        assert.match(status.textContent, /^Research finished, but its findings are no longer among the comments/, 'read again, and the comment was not there');
        host.firstElementChild = {};
        control.render();
        assert.equal(status.textContent, 'Check these findings against your current working files.');
        control.dispose();

        // Nobody to draw them (no owner callback): the line says only what is true now.
        value = { state: 'running' };
        const alone = section();
        mountCardResearch({ apiCall: async () => value }, alone.root, { id: 'c' });
        await turn();
        value = { state: 'complete', brief: 'Findings' };
        await timers.pop()();
        assert.match(alone.status.textContent, /^Research finished, but its findings are no longer among the comments/);

        // Findings that were already saved when the editor opened are part of the card it just read.
        read = 0;
        mountCardResearch({ apiCall: async () => value }, section().root, { id: 'c' }, { onFindings: () => read++ });
        await turn();
        assert.equal(read, 0);
    } finally { globalThis.setTimeout = real; }
});

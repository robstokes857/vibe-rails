import test from 'node:test';
import assert from 'node:assert/strict';
import { CliUpdateOffers, readCliUpdateNotice } from '../../../VibeRails/wwwroot/js/modules/cli-update-offer.js';

const codex = (extra = {}) => ({
    sessionId: 'codex-session', tool: 'codex', toolName: 'Codex', method: 'npm', methodLabel: 'npm',
    command: 'npm install -g @openai/codex', sessionStartedUtc: '2026-12-04T15:00:00Z',
    currentVersion: '0.172.0', latestVersion: '0.173.0', ...extra
});
// Claude Code's notice names no versions.
const claude = (extra = {}) => ({
    sessionId: 'claude-session', tool: 'claude', toolName: 'Claude Code', method: 'brew-upgrade',
    methodLabel: 'Homebrew', command: 'brew upgrade --cask claude-code', sessionStartedUtc: '2026-12-04T15:00:00Z', ...extra
});

function memoryStorage(initial = {}) {
    const values = new Map(Object.entries(initial));
    return {
        getItem: key => (values.has(key) ? values.get(key) : null),
        setItem: (key, value) => { values.set(key, String(value)); },
        values
    };
}

function harness({ storage = memoryStorage(), now = Date.parse('2026-12-04T16:00:00Z'), installerOpens = true } = {}) {
    const state = { toasts: [], opened: [], installerOpens, now };
    const offers = new CliUpdateOffers({
        showToast: (title, message, type, options) => state.toasts.push({ title, message, type, options }),
        openInstaller: (tool, method) => { state.opened.push({ tool, method }); return state.installerOpens; },
        storage,
        now: () => state.now
    });
    return { offers, state, storage };
}

test('every CLI gets the same popup, with versions only when its notice shows them', () => {
    const { offers, state } = harness();
    assert.equal(offers.offer(codex()), true);
    assert.equal(offers.offer(claude()), true);

    const [codexToast, claudeToast] = state.toasts;
    assert.equal(codexToast.title, 'Codex update available');
    assert.equal(codexToast.message, '0.172.0 → 0.173.0\nnpm install -g @openai/codex');
    assert.equal(codexToast.options.action.label, 'Update Codex');
    assert.equal(codexToast.options.requireDismiss, true);
    assert.equal(claudeToast.title, 'Claude Code update available');
    assert.equal(claudeToast.message, 'brew upgrade --cask claude-code');
    assert.equal(claudeToast.options.action.label, 'Update Claude Code');

    // Nothing runs until the button is pressed, and then only catalog IDs leave the page.
    assert.deepEqual(state.opened, []);
    claudeToast.options.action.onClick();
    assert.deepEqual(state.opened, [{
        tool: { id: 'claude', name: 'Claude Code' },
        method: { id: 'brew-upgrade', label: 'Homebrew', command: 'brew upgrade --cask claude-code' }
    }]);
});

test('a notice is offered once, however many sessions and events repeat it', () => {
    const { offers, state } = harness();
    offers.offer(codex());
    offers.offer(codex());
    offers.offer(codex({ sessionId: 'another-codex-tab' }));
    offers.offer(claude());
    offers.offer(claude({ sessionId: 'another-claude-tab' }));
    assert.equal(state.toasts.length, 2);

    // A newer version, or another way to install it, is a different update.
    offers.offer(codex({ latestVersion: '0.174.0' }));
    offers.offer(claude({ method: 'brew-upgrade-latest', command: 'brew upgrade --cask claude-code@latest' }));
    assert.equal(state.toasts.length, 4);
});

test('an incomplete notice is not offered', () => {
    const { offers, state } = harness();
    for (const notice of [null, undefined, {}, 'codex', codex({ tool: '' }), codex({ toolName: null }),
        codex({ method: undefined }), codex({ methodLabel: ' ' }), codex({ command: '' }), codex({ command: 7 })]) {
        assert.equal(offers.offer(notice), false);
        assert.equal(readCliUpdateNotice(notice), null);
    }
    assert.deepEqual(state.toasts, []);
    // One version alone is not a pair to show.
    assert.equal(readCliUpdateNotice(codex({ currentVersion: undefined })).versions, '');
});

test('a busy installer keeps the offer on screen', () => {
    const { offers, state } = harness({ installerOpens: false });
    offers.offer(claude());
    state.toasts[0].options.action.onClick();
    assert.equal(state.toasts.length, 2);
    assert.equal(state.toasts[1].title, 'Claude Code update available');

    state.installerOpens = true;
    state.toasts[1].options.action.onClick();
    assert.equal(state.toasts.length, 2);
    assert.equal(state.opened.length, 2);
});

test('after an update, sessions that started before it are no longer offered', () => {
    const storage = memoryStorage();
    const first = harness({ storage });
    first.offers.offer(claude());
    first.offers.offer(codex());
    first.offers.markUpdated('claude');

    // The page reloads. The old Claude Code tab still shows its notice, and so does one that
    // was started while the update ran.
    const reloaded = harness({ storage, now: Date.parse('2026-12-04T16:05:00Z') });
    assert.equal(reloaded.offers.offer(claude()), false);
    assert.equal(reloaded.offers.offer(claude({ sessionId: 'started-during-update', sessionStartedUtc: '2026-12-04T15:59:30Z' })), false);
    // Codex was not updated.
    assert.equal(reloaded.offers.offer(codex()), true);
    // A session on the updated Claude Code announces the next release.
    assert.equal(reloaded.offers.offer(claude({ sessionId: 'next-release', sessionStartedUtc: '2026-12-04T19:00:00Z' })), true);
    assert.deepEqual(reloaded.state.toasts.map(toast => toast.title), ['Codex update available', 'Claude Code update available']);
});

test('the next release is offered in the page that installed the last one', () => {
    const { offers, state } = harness();
    offers.offer(claude());
    offers.markUpdated('claude');
    assert.equal(offers.offer(claude()), false);
    assert.equal(offers.offer(claude({ sessionId: 'next-release', sessionStartedUtc: '2026-12-05T09:00:00Z' })), true);
    assert.equal(state.toasts.length, 2);
});

test('storage that fails or holds something else does not stop an offer', () => {
    const broken = {
        getItem() { throw new Error('denied'); },
        setItem() { throw new Error('denied'); }
    };
    const blocked = harness({ storage: broken });
    assert.equal(blocked.offers.offer(claude()), true);
    blocked.offers.markUpdated('claude');
    // Remembered for this page even though nothing could be saved.
    assert.equal(blocked.offers.offer(claude({ sessionId: 'old-tab' })), false);

    for (const saved of ['not json', '[]', 'null', '{"claude":"yesterday"}']) {
        const { offers } = harness({ storage: memoryStorage({ 'viberails.cliUpdates.updatedAt': saved }) });
        assert.equal(offers.offer(claude()), true);
    }
    // A notice without a start time (an older backend) is still offered after an update.
    const { offers } = harness({ storage: memoryStorage({ 'viberails.cliUpdates.updatedAt': '{"claude":9999999999999}' }) });
    assert.equal(offers.offer(claude({ sessionStartedUtc: undefined })), true);
});

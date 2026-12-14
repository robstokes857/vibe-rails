import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { baseName, describeDecoyAlert, renderDecoyStatus, showDecoyAlert } from '../../../VibeRails/wwwroot/js/modules/decoy-credentials.js';
import { SettingsController } from '../../../VibeRails/wwwroot/js/modules/settings-controller.js';

// Decoy credentials (VIBE-399): the decoy_alert event becomes a persistent warning naming the
// terminal, the tool call and the last prompt; Settings > LLMs lists what is planted.

const alert = (overrides = {}) => ({
    alertId: 'a1',
    evidence: 'content_in_tool_result',
    baitDirectory: 'C:\\repo\\.aws-env',
    relativePath: 'prod.creds',
    provider: 'anthropic',
    upstreamHost: 'api.anthropic.com',
    statusCode: 200,
    toolName: 'Bash',
    toolInput: 'cat .aws-env/prod.creds',
    lastUserPrompt: 'Make the header blue',
    sessionId: 's1',
    createdUtc: '2026-12-13T10:00:00Z',
    tabId: 'tab-1',
    ...overrides
});

test('the warning reports observed content and proxy status without claiming delivery', () => {
    for (const [statusCode, expected] of [[200, 'HTTP 200'], [502, 'HTTP 502'], [0, 'no response recorded']]) {
        const result = describeDecoyAlert(alert({ statusCode }), 'Claude 1');
        assert.equal(result.title, 'Decoy file activity in Claude 1');
        assert.match(result.lines[0], /marker from \.aws-env\/prod\.creds in a Bash tool result/);
        assert.ok(result.lines[1].includes(expected));
        assert.match(result.lines[1], /api\.anthropic\.com/);
        assert.match(result.lines[2], /cat \.aws-env\/prod.creds/);
        assert.match(result.lines[3], /Make the header blue/);
        assert.match(result.lines.at(-1), /still running/);
        assert.doesNotMatch(result.lines.join(' '), /sent|opened|delivered/);
    }
    assert.match(describeDecoyAlert(alert({ evidence: 'path_in_tool_call' })).lines[0], /mentioned.*not confirmed/);
    assert.match(describeDecoyAlert(alert({ evidence: 'content_in_tool_call' })).lines[0], /in a Bash tool call/);
    assert.match(describeDecoyAlert(alert({ evidence: 'content_in_request' })).lines[0], /in a model request/);
    const local = describeDecoyAlert(alert({ evidence: 'local_tool_result', toolName: 'read' }), 'Kimi K3');
    assert.match(local.lines[0], /read tool returned the marker/);
    assert.doesNotMatch(local.lines.join(' '), /proxy|HTTP|api.anthropic.com/i);
    assert.equal(describeDecoyAlert(alert({ evidence: 'something_else' })), null);
    assert.equal(describeDecoyAlert(null), null);
});

test('one takeover-style warning per session, never for a path alone', () => {
    const calls = [];
    const app = { showToast: (...args) => calls.push(args) };
    assert.equal(showDecoyAlert(app, alert({ evidence: 'path_in_tool_call' })), false);
    assert.equal(showDecoyAlert(app, alert(), 'Claude 1'), true);
    assert.equal(showDecoyAlert(app, alert({ alertId: 'a2', evidence: 'local_tool_result' })), false);
    assert.equal(showDecoyAlert(app, alert({ sessionId: 's2' })), true);
    assert.equal(calls.length, 2);
    const [title, message, tone, options] = calls[0];
    assert.equal(title, 'Decoy file activity in Claude 1');
    assert.match(message, /cat \.aws-env\/prod\.creds/);
    assert.equal(tone, 'warning');
    assert.equal(options.requireDismiss, true);
    assert.equal(showDecoyAlert(app, alert({ evidence: '' })), false);
});

test('baseName handles both separators and a trailing one', () => {
    assert.equal(baseName('C:\\repo\\.aws-env\\'), '.aws-env');
    assert.equal(baseName('/home/me/repo/.ops-keys'), '.ops-keys');
    assert.equal(baseName(''), '');
});

class FakeNode {
    constructor(tag) { this.tag = tag; this.children = []; this.className = ''; this.textContent = ''; }
    append(...nodes) { this.children.push(...nodes); }
    replaceChildren(...nodes) { this.children = nodes; }
    get text() { return [this.textContent, ...this.children.map(child => child.text)].join(''); }
}

test('the settings list is built from text nodes only', async () => {
    globalThis.document = { createElement: tag => new FakeNode(tag) };
    const container = new FakeNode('div');
    const app = {
        apiCall: async (url, method) => {
            assert.equal(url, '/api/v1/settings/decoys');
            assert.equal(method, 'GET');
            return {
                enabled: true,
                planted: [{ id: 'b', directory: 'C:\\repo\\.aws-env', createdUtc: '2026-12-13T10:00:00Z', files: ['prod.creds', 'private.pem'] }],
                alerts: [alert({ lastUserPrompt: '<img src=x onerror=alert(1)>' })]
            };
        }
    };
    await renderDecoyStatus(app, container);
    const text = container.text;
    assert.match(text, /Planted now/);
    assert.match(text, /C:\\repo\\\.aws-env/);
    assert.match(text, /prod\.creds, private\.pem/);
    assert.match(text, /Decoy file activity/);
    // Markup in a prompt stays text.
    assert.match(text, /<img src=x onerror=alert\(1\)>/);

    const empty = new FakeNode('div');
    await renderDecoyStatus({ apiCall: async () => ({ planted: [], alerts: [] }) }, empty);
    assert.match(empty.text, /Nothing is planted\./);
    assert.match(empty.text, /No alerts\./);

    const failed = new FakeNode('div');
    await renderDecoyStatus({ apiCall: async () => { throw new Error('offline'); } }, failed);
    assert.match(failed.text, /Could not read the decoy credentials/);
    delete globalThis.document;
});

function settingsFixture() {
    globalThis.window = { VibeRailsPerformance: null };
    const toggle = { checked: false };
    const save = { disabled: true };
    const elements = { '#setting-decoy-credentials': toggle, '#settings-save-button': save };
    const root = { querySelector: (selector) => elements[selector] || null };
    const writes = [];
    const controller = new SettingsController({
        apiCall: async (url, method, body) => { writes.push({ url, method, body }); return body; },
        setAppSettings() {}, showToast() {}, showError: (message) => assert.fail(message)
    });
    return { controller, toggle, save, root, writes };
}

const saveWith = (controller, decoyCredentials) => controller.saveSettings(
    false, '', false, true, '', '', 'subscription', '', '', '', 'subscription',
    true, true, true, true, false, {}, false, null, null, null, null, decoyCredentials);

test('the switch is off by default, tracked for the save button, and saved explicitly', async () => {
    const { controller, toggle, save, root } = settingsFixture();
    assert.ok(controller._trackedSettingsSelector().split(',').includes('#setting-decoy-credentials'));
    controller._applySavedSettingsToControls(root, {});
    assert.equal(toggle.checked, false);
    controller._markSettingsClean(root);
    toggle.checked = true;
    controller._updateDirtyState(root);
    assert.equal(save.disabled, false);

    for (const chosen of [true, false]) {
        const { controller: next, writes } = settingsFixture();
        await saveWith(next, chosen);
        assert.equal(writes[0].body.decoyCredentials, chosen);
        // Not presence-gated: it changes what new local terminals get, not who can reach them.
        assert.equal(writes[0].body.presenceProof, null);
    }
    const { controller: omitted, writes } = settingsFixture();
    await saveWith(omitted, null);
    assert.equal('decoyCredentials' in writes[0].body, false);
});

test('the page has the switch and the terminals listen for the alert', () => {
    const html = readFileSync(new URL('../../../VibeRails/wwwroot/index.html', import.meta.url), 'utf8');
    assert.match(html, /id="setting-decoy-credentials"[^>]*\n?[^>]*aria-describedby="setting-decoy-credentials-help"/);
    assert.match(html, /role="switch" id="setting-decoy-credentials"/);
    assert.match(html, /data-decoy-status/);
    const terminals = readFileSync(new URL('../../../VibeRails/wwwroot/js/modules/terminal-multitab.js', import.meta.url), 'utf8');
    assert.match(terminals, /appEventClient\.on\('decoy_alert'/);
});

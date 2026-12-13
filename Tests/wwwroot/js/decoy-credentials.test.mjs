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

test('each kind of evidence reads as one plain sentence with the details after it', () => {
    const sent = describeDecoyAlert(alert(), 'Claude 1');
    assert.equal(sent.title, 'Decoy credentials sent to the model');
    assert.equal(sent.lines[0], "In Claude 1, the Bash tool's result carried .aws-env/prod.creds to api.anthropic.com.");
    assert.equal(sent.lines[1], 'Tool call: cat .aws-env/prod.creds');
    assert.equal(sent.lines[2], 'Your last prompt: Make the header blue');
    assert.match(sent.lines.at(-1), /fake/);

    assert.equal(describeDecoyAlert(alert({ evidence: 'path_in_tool_call', relativePath: '' })).lines[0],
        'A Bash call named .aws-env. Its contents were not in the request.');
    assert.equal(describeDecoyAlert(alert({ evidence: 'content_in_tool_call' })).title, 'An agent used a decoy credential');
    assert.equal(describeDecoyAlert(alert({ evidence: 'content_in_request', toolName: null, toolInput: null })).lines[0],
        'A request to api.anthropic.com contained a value from .aws-env/prod.creds.');
    assert.equal(describeDecoyAlert(alert({ evidence: 'something_else' })), null);
    assert.equal(describeDecoyAlert(null), null);
});

test('the alert stays until dismissed and never touches the session', () => {
    const calls = [];
    const app = { showToast: (...args) => calls.push(args) };
    assert.equal(showDecoyAlert(app, alert(), 'Claude 1'), true);
    const [title, message, tone, options] = calls[0];
    assert.equal(title, 'Decoy credentials sent to the model');
    assert.match(message, /Tool call: cat \.aws-env\/prod\.creds/);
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
    assert.match(text, /Decoy credentials sent to the model/);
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

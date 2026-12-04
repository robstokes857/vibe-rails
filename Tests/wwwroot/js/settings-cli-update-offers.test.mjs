import test from 'node:test';
import assert from 'node:assert/strict';
import { SettingsController } from '../../../VibeRails/wwwroot/js/modules/settings-controller.js';

// App settings > "CLI update offers" (autoUpdateHarness) turns the CLI update popup on. It is off
// by default (owner decision, 2026-12-04); the server reads it when a terminal starts.

function fixture() {
    globalThis.window = { VibeRailsPerformance: null };
    const toggle = { checked: false };
    const save = { disabled: true };
    const elements = {
        '#setting-auto-update-harness': toggle,
        '#settings-save-button': save
    };
    const root = { querySelector: (selector) => elements[selector] || null };
    const writes = [];
    const controller = new SettingsController({
        apiCall: async (url, method, body) => { writes.push({ url, method, body }); return body; },
        setAppSettings() {}, showToast() {}, showError: (message) => assert.fail(message)
    });
    return { controller, toggle, save, root, writes };
}

const saveWith = (controller, autoUpdateHarness) => controller.saveSettings(
    false, '', false, true, '', '', 'subscription', '', '', '', 'subscription',
    true, true, true, true, false, {}, false, null, null, null, autoUpdateHarness);

test('the switch is off by default and takes part in the dirty and save state', () => {
    const { controller, toggle, save, root } = fixture();
    assert.ok(controller._trackedSettingsSelector().split(',').includes('#setting-auto-update-harness'));

    // A server that predates the setting sends nothing: off.
    controller._applySavedSettingsToControls(root, {});
    assert.equal(toggle.checked, false);

    controller._markSettingsClean(root);
    toggle.checked = true;
    controller._updateDirtyState(root);
    assert.equal(save.disabled, false);

    controller._applySavedSettingsToControls(root, { autoUpdateHarness: true });
    controller._markSettingsClean(root);
    assert.equal(toggle.checked, true);
    assert.equal(save.disabled, true);
});

test('the choice is saved explicitly, and left alone by a caller that does not pass it', async () => {
    for (const chosen of [true, false]) {
        const { controller, writes } = fixture();
        await saveWith(controller, chosen);
        assert.equal(writes[0].url, '/api/v1/settings');
        assert.equal(writes[0].body.autoUpdateHarness, chosen);
        // Not a presence-gated change: it only decides whether new terminals are watched.
        assert.equal(writes[0].body.presenceProof, null);
    }

    const { controller, writes } = fixture();
    await saveWith(controller, null);
    assert.equal('autoUpdateHarness' in writes[0].body, false, 'an omitted value keeps the saved choice');
    await controller.saveSettings(false, '', false, true, '', '', 'subscription', '', '', '', 'subscription',
        true, true, true, true, false, {}, false);
    assert.equal('autoUpdateHarness' in writes[1].body, false);
});

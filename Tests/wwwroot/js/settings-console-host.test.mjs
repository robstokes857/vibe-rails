import test from 'node:test';
import assert from 'node:assert/strict';
import { SettingsController } from '../../../VibeRails/wwwroot/js/modules/settings-controller.js';

test('old server settings do not introduce a console host preference or modify a settings save', async () => {
    globalThis.window = { VibeRailsPerformance: null };
    const writes = [];
    const controller = new SettingsController({
        apiCall: async (url, method, body) => { writes.push({ url, method, body }); return body; },
        setAppSettings() {}, showToast() {}, showError: (message) => assert.fail(message)
    });
    const root = { querySelector(selector) {
        assert.doesNotMatch(selector, /console-host/);
        return null;
    } };
    controller._applySavedSettingsToControls(root, {
        modernConsoleHost: true, builtInConsoleHost: false, bundledConsoleHostAvailable: true
    });
    assert.doesNotMatch(controller._trackedSettingsSelector(), /console-host/);
    assert.doesNotMatch(controller._captureSettingsSnapshot(root), /consoleHost/i);

    await controller.saveSettings(false, '', false, 'Fixture', '', 'subscription', '', '', '', 'subscription',
        true, true, true, true);
    assert.equal(writes.length, 1);
    assert.equal(writes[0].body.computerName, 'Fixture');
    assert.equal('builtInConsoleHost' in writes[0].body, false);
    assert.equal('modernConsoleHost' in writes[0].body, false);
});

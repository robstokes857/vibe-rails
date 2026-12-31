'use strict';

// Run with a disposable Electron profile. The harness launches only test/vb-fixture.js.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

using temp = fs.mkdtempDisposableSync(path.join(os.tmpdir(), 'studio-smoke-'));
const env = { ...process.env, STUDIO_TEST_NODE: process.execPath, STUDIO_TEST_ROOT: temp.path };
delete env.ELECTRON_RUN_AS_NODE;
const profile = path.join(temp.path, 'profile');
const result = spawnSync(require('electron'), ['--user-data-dir=' + profile, path.join(__dirname, 'smoke-app.js')], {
  cwd: temp.path, env, timeout: 60000, stdio: 'inherit', windowsHide: true
});
if (result.error) throw result.error;
assert.equal(result.status, 0);
const stopped = fs.readFileSync(path.join(temp.path, 'shutdown.log'), 'utf8').trim().split('\n').sort();
assert.deepEqual(stopped, ['home', 'one', 'two', 'two']);
assert.deepEqual(JSON.parse(fs.readFileSync(path.join(profile, 'preferences.json'), 'utf8')), {
  viberails_terminal_theme: 'test-theme'
});
console.log('VibeStudio smoke test passed. All four backends shut down gracefully.');

import test from 'node:test';
import assert from 'node:assert/strict';
import { vscodeMcpSetup } from '../../../VibeRails/wwwroot/js/modules/mcp-client-setup.js';

test('VS Code setup preserves argv and encodes paths without exporting HTTP credentials', () => {
    const input = {
        command: 'C:\\Program Files\\VibeRails\\vb.exe', args: ['mcp'],
        projectPath: 'C:\\projects\\one & “two”', headers: { Authorization: 'secret' }, endpoint: 'https://untrusted/mcp'
    };
    const setup = vscodeMcpSetup(input);
    const installed = JSON.parse(decodeURIComponent(setup.installUrl.split('?')[1]));
    const copied = JSON.parse(setup.configuration).mcpServers['viberails-mcp'];
    assert.equal(installed.command, input.command);
    assert.equal(installed.cwd, input.projectPath);
    assert.deepEqual(installed.args, ['mcp']);
    assert.equal(installed.name, 'viberails-mcp');
    assert.equal(copied.cwd, installed.cwd);
    assert.deepEqual(copied.tools, ['*']);
    assert.ok(Object.values(copied.env).every(value => value === ''));
    assert.equal(copied.env.VIBERAILS_TOOL_CURRENT_SESSION_ID, '');
    assert.doesNotMatch(setup.configuration + setup.installUrl, /secret|untrusted|Authorization/);
});

test('unavailable or invalid setup cannot produce an install link', () => {
    for (const input of [null, {}, { error: 'Install VibeRails' }, { command: '/bin/vb', args: ['shell'], projectPath: '/repo' }]) {
        assert.throws(() => vscodeMcpSetup(input));
    }
});

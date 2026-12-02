import test from 'node:test';
import assert from 'node:assert/strict';
import { bindMcpClientSetup, VSCODE_EXTENSION_URI } from '../../../VibeRails/wwwroot/js/modules/mcp-client-setup.js';

function fixture() {
    const link = new EventTarget();
    link.textContent = 'Add to VS Code';
    return { link, root: { querySelector: () => link } };
}

test('browser action uses the packaged extension without machine paths or setup requests', () => {
    globalThis.window = {};
    const { link, root } = fixture();
    const dispose = bindMcpClientSetup(root);
    assert.equal(link.href, 'vscode:extension/viberails.vscode-viberails');
    assert.equal(link.href, VSCODE_EXTENSION_URI);
    assert.equal(link.textContent, 'Add to VS Code');
    dispose();
    delete globalThis.window;
});

test('embedded action opens Chat once and disposes its handler on navigation', () => {
    let opened = 0;
    globalThis.window = { __viberails_openMcpChat__: () => opened++ };
    const { link, root } = fixture();
    const dispose = bindMcpClientSetup(root);
    const click = new Event('click', { cancelable: true });
    link.dispatchEvent(click);
    assert.equal(opened, 1);
    assert.equal(click.defaultPrevented, true);
    assert.equal(link.textContent, 'Open VS Code Chat');
    dispose();
    link.dispatchEvent(new Event('click'));
    assert.equal(opened, 1);
    delete globalThis.window;
});

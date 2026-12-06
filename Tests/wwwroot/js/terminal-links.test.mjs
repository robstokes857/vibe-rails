import test from 'node:test';
import assert from 'node:assert/strict';
import {
    createTerminalLinkHandler,
    isOpenableTerminalLink,
    openTerminalLink
} from '../../../VibeRails/wwwroot/js/modules/terminal-links.js';

// VB-767KV-466. Without a linkHandler, xterm.js 6.0.0 opens an OSC 8 hyperlink only after a
// native confirm(): a browser dialog, and in a VS Code webview a click that does nothing.
// Rendered behaviour: UITests/tests/terminal-find-links.spec.js.

test('only absolute http(s) links open', () => {
    for (const uri of ['https://example.com/docs', 'http://localhost:5008/x?y=1#z']) {
        assert.equal(isOpenableTerminalLink(uri), true, uri);
    }
    for (const uri of ['javascript:alert(1)', 'file:///C:/secret.txt', 'data:text/html,hi', 'vscode://file/x',
        '/relative/path', 'example.com', '', null, undefined, 42]) {
        assert.equal(isOpenableTerminalLink(uri), false, String(uri));
    }
});

test('openTerminalLink opens http(s) and refuses the rest', () => {
    const opened = [];
    const open = (uri) => opened.push(uri);
    assert.equal(openTerminalLink('https://example.com/a', open), true);
    assert.equal(openTerminalLink('javascript:alert(1)', open), false);
    assert.equal(openTerminalLink('file:///etc/passwd', open), false);
    assert.deepEqual(opened, ['https://example.com/a']);
    assert.equal(openTerminalLink('https://example.com/b', () => { throw new Error('blocked'); }), false);
});

function fakeElement() {
    return {
        title: '',
        removeAttribute(name) {
            if (name === 'title') this.title = '';
        }
    };
}

test('the OSC 8 handler opens on click and shows the real target while hovered', () => {
    const element = fakeElement();
    const opened = [];
    const handler = createTerminalLinkHandler(() => element, (uri) => opened.push(uri));

    assert.equal(handler.allowNonHttpProtocols, false);

    handler.hover({}, 'https://example.com/the-real-target');
    assert.equal(element.title, 'https://example.com/the-real-target');
    handler.leave({}, 'https://example.com/the-real-target');
    assert.equal(element.title, '');

    handler.activate({}, 'https://example.com/the-real-target');
    handler.activate({}, 'javascript:alert(1)');
    assert.deepEqual(opened, ['https://example.com/the-real-target']);
});

test('hovering before the terminal has an element does nothing', () => {
    const handler = createTerminalLinkHandler(() => undefined, () => {});
    assert.doesNotThrow(() => handler.hover({}, 'https://example.com'));
    assert.doesNotThrow(() => handler.leave({}, 'https://example.com'));
});

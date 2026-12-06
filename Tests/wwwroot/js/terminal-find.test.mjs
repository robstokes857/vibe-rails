import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {
    SEARCH_HIGHLIGHT_LIMIT,
    findBarKeyAction,
    findCountText,
    findShortcutFor,
    isMacPlatform,
    parseTerminalColor,
    searchDecorationsFor
} from '../../../VibeRails/wwwroot/js/modules/terminal-find.js';
import { VibeTerminal } from '../../../VibeRails/wwwroot/js/modules/vibe-terminal.js';

// VB-767KV-466. Terminal search used window.prompt(), which a VS Code webview ignores, and its
// shortcut handler swallowed Ctrl+F and Ctrl+G, so neither reached the program. Claude Code and
// Codex open the prompt in an external editor on Ctrl+G. Rendered behaviour, with the real
// xterm.js and app: UITests/tests/terminal-find-links.spec.js.

function key(name, modifiers = {}) {
    return { type: 'keydown', key: name, ctrlKey: false, metaKey: false, shiftKey: false, altKey: false, ...modifiers };
}

test('Windows and Linux: Ctrl+Shift+F opens find, Ctrl+G and Ctrl+F reach the program', () => {
    assert.equal(findShortcutFor(key('F', { ctrlKey: true, shiftKey: true }), false), 'open');
    for (const event of [
        key('g', { ctrlKey: true }),
        key('f', { ctrlKey: true }),
        key('G', { ctrlKey: true, shiftKey: true }),
        key('f', { metaKey: true }),
        key('F', { ctrlKey: true, shiftKey: true, altKey: true }),
        { ...key('F', { ctrlKey: true, shiftKey: true }), type: 'keyup' }
    ]) {
        assert.equal(findShortcutFor(event, false), null, JSON.stringify(event));
    }
});

test('Mac: Cmd+F opens find and Cmd+G steps, Ctrl+G and Ctrl+F reach the program', () => {
    assert.equal(findShortcutFor(key('f', { metaKey: true }), true), 'open');
    assert.equal(findShortcutFor(key('g', { metaKey: true }), true), 'next');
    assert.equal(findShortcutFor(key('G', { metaKey: true, shiftKey: true }), true), 'previous');
    for (const event of [
        key('g', { ctrlKey: true }),
        key('f', { ctrlKey: true }),
        key('F', { metaKey: true, shiftKey: true }),
        key('f', { metaKey: true, ctrlKey: true }),
        key('F', { ctrlKey: true, shiftKey: true })
    ]) {
        assert.equal(findShortcutFor(event, true), null, JSON.stringify(event));
    }
});

test('keys inside the find bar step, close and keep the field selected', () => {
    assert.equal(findBarKeyAction(key('Escape'), false), 'close');
    assert.equal(findBarKeyAction(key('Enter'), false), 'next');
    assert.equal(findBarKeyAction(key('Enter', { shiftKey: true }), false), 'previous');
    assert.equal(findBarKeyAction(key('F3'), false), 'next');
    assert.equal(findBarKeyAction(key('F3', { shiftKey: true }), false), 'previous');
    assert.equal(findBarKeyAction(key('F', { ctrlKey: true, shiftKey: true }), false), 'select');
    assert.equal(findBarKeyAction(key('g', { metaKey: true }), true), 'next');
    assert.equal(findBarKeyAction(key('a'), false), null);
});

test('the platform check reads userAgentData first, then navigator.platform', () => {
    assert.equal(isMacPlatform({ userAgentData: { platform: 'macOS' } }), true);
    assert.equal(isMacPlatform({ platform: 'MacIntel' }), true);
    assert.equal(isMacPlatform({ platform: 'iPad' }), true);
    assert.equal(isMacPlatform({ userAgentData: { platform: 'Windows' }, platform: 'Win32' }), false);
    assert.equal(isMacPlatform({ platform: 'Linux x86_64' }), false);
    assert.equal(isMacPlatform({}), false);
    assert.equal(isMacPlatform(undefined), false);
});

function bundledThemes() {
    const source = readFileSync(path.resolve('VibeRails/wwwroot/assets/xterm/terminal-themes.js'), 'utf8');
    const context = { window: {} };
    vm.runInNewContext(source, context);
    return Object.entries(context.window.CXL_THEMES);
}

test('every bundled theme gives the search addon #RRGGBB match colours', () => {
    // The addon accepts only #RRGGBB backgrounds, and every theme's selection colour is rgba().
    const themes = bundledThemes();
    assert.ok(themes.length >= 10, 'terminal-themes.js defines the themes');
    for (const [name, theme] of [...themes, ['empty', {}], ['unreadable', { background: 'tomato', yellow: 42 }]]) {
        const decorations = searchDecorationsFor(theme);
        for (const [field, colour] of Object.entries(decorations)) {
            assert.match(colour, /^#[0-9a-f]{6}$/, `${name}.${field}: ${colour}`);
        }
        assert.notEqual(decorations.matchBackground, decorations.activeMatchBackground, name);
    }
});

test('colours parse from hex and rgb() forms', () => {
    assert.deepEqual(parseTerminalColor('#fff'), [255, 255, 255]);
    assert.deepEqual(parseTerminalColor('#1e1e2e'), [30, 30, 46]);
    assert.deepEqual(parseTerminalColor('#1e1e2e80'), [30, 30, 46]);
    assert.deepEqual(parseTerminalColor('rgba(47, 51, 73, 0.9)'), [47, 51, 73]);
    assert.deepEqual(parseTerminalColor(' rgb(1,2,3) '), [1, 2, 3]);
    assert.equal(parseTerminalColor('yellow'), null);
    assert.equal(parseTerminalColor(undefined), null);
});

test('the count names the current match and caps at the highlight limit', () => {
    assert.equal(findCountText({ resultIndex: -1, resultCount: 0 }), 'No results');
    assert.equal(findCountText({ resultIndex: 0, resultCount: 3 }), '1 of 3');
    assert.equal(findCountText({ resultIndex: 2, resultCount: 3 }), '3 of 3');
    assert.equal(findCountText({ resultIndex: -1, resultCount: 5 }), '5 matches');
    assert.equal(findCountText({ resultIndex: 4, resultCount: SEARCH_HIGHLIGHT_LIMIT }), `5 of ${SEARCH_HIGHLIGHT_LIMIT}+`);
    assert.equal(findCountText(), 'No results');
});

function terminalForShortcuts({ findHost = {}, mac = false } = {}) {
    const calls = [];
    const target = Object.create(VibeTerminal.prototype);
    Object.assign(target, {
        _searchAddon: {},
        _findHost: findHost,
        _mac: mac,
        _terminal: { getSelection: () => '' },
        openSearch: (seed) => calls.push(['open', seed]),
        _stepSearch: (previous) => calls.push(['step', previous])
    });
    return { target, calls };
}

function pressed(target, event) {
    let prevented = false;
    const result = target._handleFindShortcut({ ...event, preventDefault: () => { prevented = true; } });
    return { result, prevented };
}

test('the terminal hands Ctrl+G and Ctrl+F to the program and opens find on Ctrl+Shift+F', () => {
    const { target, calls } = terminalForShortcuts();
    for (const event of [key('g', { ctrlKey: true }), key('f', { ctrlKey: true })]) {
        assert.deepEqual(pressed(target, event), { result: true, prevented: false }, event.key);
    }
    assert.deepEqual(calls, []);

    assert.deepEqual(pressed(target, key('F', { ctrlKey: true, shiftKey: true })), { result: false, prevented: true });
    assert.deepEqual(calls, [['open', '']]);
});

test('Cmd+G steps on a Mac and cancels the browser\'s own find', () => {
    const { target, calls } = terminalForShortcuts({ mac: true });
    assert.deepEqual(pressed(target, key('G', { metaKey: true, shiftKey: true })), { result: false, prevented: true });
    assert.deepEqual(calls, [['step', true]]);
});

test('a terminal without a find host leaves every key to the program', () => {
    const { target, calls } = terminalForShortcuts({ findHost: null });
    assert.deepEqual(pressed(target, key('F', { ctrlKey: true, shiftKey: true })), { result: true, prevented: false });
    assert.deepEqual(calls, []);
});

test('No first-party frontend module calls window.prompt', () => {
    // window.prompt returns null without showing anything inside the VS Code webview (no
    // allow-modals), as window.confirm does (see the sweep in jobs-controller.test.mjs).
    const jsRoot = path.resolve('VibeRails/wwwroot/js');
    const files = readdirSync(jsRoot, { recursive: true })
        .filter(name => String(name).endsWith('.js'))
        .map(name => path.join(jsRoot, String(name)));
    files.push(path.resolve('VibeRails/wwwroot/app.js'));

    for (const file of files) {
        assert.doesNotMatch(readFileSync(file, 'utf8'), /window\.prompt\s*\(/, `${file} calls window.prompt`);
    }
});

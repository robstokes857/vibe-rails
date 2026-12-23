import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {
    CURSOR_COLORS,
    CURSOR_COLOR_STORAGE_KEY,
    CURSOR_SHAPE_STORAGE_KEY,
    THEME_STORAGE_KEY,
    applyAppearance,
    isDefaultAppearance,
    letterColorFor,
    loadAppearance,
    resolveTerminalTheme,
    saveAppearanceChoice,
    themeFor,
    visibleCursorColor
} from '../../../VibeRails/wwwroot/js/modules/terminal-appearance.js';
import { contrastRatio, parseTerminalColor } from '../../../VibeRails/wwwroot/js/modules/terminal-colors.js';
import { TerminalSettings, renderTerminalSettingsPanelHtml } from '../../../VibeRails/wwwroot/js/modules/terminal-settings.js';
import { DEFAULT_TERMINAL_THEME, VibeTerminal } from '../../../VibeRails/wwwroot/js/modules/vibe-terminal.js';

// Terminal themes and the cursor's color and shape. Past cursor settings fought the programs in the
// terminal and caused flicker, so most of this file is about what a choice may NOT do. The drawn
// result, in the real xterm.js: UITests/tests/terminal-theming.spec.js.

const HIDDEN = 'rgba(0, 0, 0, 0)';
const DEFAULTS = { theme: '', cursorColor: '', cursorShape: 'block' };

const catalogue = { window: {} };
vm.runInNewContext(readFileSync(path.resolve('VibeRails/wwwroot/assets/xterm/terminal-themes.js'), 'utf8'), catalogue);
globalThis.window = { CXL_THEMES: catalogue.window.CXL_THEMES };

function useStorage(values = {}) {
    const stored = new Map(Object.entries(values));
    globalThis.localStorage = {
        getItem: key => stored.get(key) ?? null,
        setItem: (key, value) => { stored.set(key, String(value)); },
        removeItem: key => { stored.delete(key); }
    };
    return stored;
}

const ratio = (first, second) => contrastRatio(parseTerminalColor(first), parseTerminalColor(second));

/** A VibeTerminal over a terminal that records option writes and refuses everything else. */
function recordingTerminal() {
    const writes = [];
    const options = new Proxy({ cursorStyle: 'block', cursorWidth: 1, minimumContrastRatio: 3 }, {
        set(target, name, value) { writes.push(name); target[name] = value; return true; }
    });
    const vibe = Object.create(VibeTerminal.prototype);
    Object.assign(vibe, {
        _cursorSuppressed: false,
        _cursorRestoreTimeoutId: null,
        _theme: { ...DEFAULT_TERMINAL_THEME },
        _outputEl: { classList: { toggle() {} } },
        _terminal: new Proxy({ options, modes: { synchronizedOutputMode: false } }, {
            get(target, name) {
                if (name in target) return target[name];
                throw new Error(`appearance touched terminal.${String(name)}`);
            }
        })
    });
    return { vibe, options, writes };
}

test('nothing saved, unknown values and blocked storage all mean the defaults', () => {
    useStorage();
    assert.deepEqual(loadAppearance(), DEFAULTS);
    assert.ok(isDefaultAppearance(loadAppearance()));

    for (const theme of ['noSuchTheme', 'constructor', '__proto__']) {
        useStorage({ [THEME_STORAGE_KEY]: theme, [CURSOR_COLOR_STORAGE_KEY]: 'red', [CURSOR_SHAPE_STORAGE_KEY]: 'blink' });
        assert.deepEqual(loadAppearance(), DEFAULTS, theme);
    }

    globalThis.localStorage = { getItem() { throw new Error('blocked'); }, setItem() { throw new Error('blocked'); }, removeItem() { throw new Error('blocked'); } };
    assert.deepEqual(loadAppearance(), DEFAULTS);
    assert.doesNotThrow(() => saveAppearanceChoice('theme', 'altiplano'));
});

test('cursor choices from before June 2026 do not come back by themselves', () => {
    useStorage({ viberails_terminal_cursorStyle: 'underline', viberails_terminal_cursorInactiveStyle: 'none', viberails_terminal_cursorBlink: 'true' });
    assert.deepEqual(loadAppearance(), DEFAULTS);
});

test('a choice saves its own key only, and a default is saved as nothing', () => {
    const stored = useStorage({ [THEME_STORAGE_KEY]: 'aThemeFromANewerVersion' });
    saveAppearanceChoice('cursorShape', 'bar');
    saveAppearanceChoice('cursorColor', '#ffba5c');
    assert.deepEqual([...stored], [
        [THEME_STORAGE_KEY, 'aThemeFromANewerVersion'], [CURSOR_SHAPE_STORAGE_KEY, 'bar'], [CURSOR_COLOR_STORAGE_KEY, '#ffba5c']
    ]);
    assert.deepEqual(loadAppearance(), { theme: '', cursorColor: '#ffba5c', cursorShape: 'bar' });

    saveAppearanceChoice('theme', 'glacier');
    saveAppearanceChoice('cursorShape', 'block');
    saveAppearanceChoice('cursorColor', '');
    assert.deepEqual([...stored], [[THEME_STORAGE_KEY, 'glacier']]);
    saveAppearanceChoice('theme', '');
    assert.equal(stored.size, 0);
});

test('the resolved theme is xterm.js colors only, with the chosen cursor inside it', () => {
    assert.deepEqual(resolveTerminalTheme(DEFAULTS), { ...DEFAULT_TERMINAL_THEME });
    const themed = resolveTerminalTheme({ theme: 'altiplano', cursorColor: '' });
    assert.deepEqual(Object.keys(themed).sort(), Object.keys(DEFAULT_TERMINAL_THEME).sort());
    assert.equal(themed.cursor, themeFor('altiplano').cursor);

    const custom = resolveTerminalTheme({ theme: 'altiplano', cursorColor: '#ff789d' });
    assert.equal(custom.cursor, '#ff789d');
    assert.equal(custom.background, themed.background);
});

test('a theme\'s selection reaches xterm.js see-through, and the default one as it always was', () => {
    for (const theme of Object.keys(window.CXL_THEMES)) {
        assert.match(resolveTerminalTheme({ theme, cursorColor: '' }).selectionBackground, /^#[0-9a-f]{6}(?!ff)[0-9a-f]{2}$/, theme);
    }
    for (const cursorColor of ['', '#ff789d']) {
        assert.equal(resolveTerminalTheme({ theme: '', cursorColor }).selectionBackground, DEFAULT_TERMINAL_THEME.selectionBackground);
    }
});

test('whatever cursor color is chosen, it can be seen on every theme and the letter in it read', () => {
    const colors = [...CURSOR_COLORS.map(color => color.value), '#000000', '#1e1e1e', '#808080', '#0000ff', '#ffff00'];
    for (const theme of ['', ...Object.keys(window.CXL_THEMES)]) {
        const { background } = resolveTerminalTheme({ theme, cursorColor: '' });
        for (const cursorColor of colors) {
            const { cursor, cursorAccent } = resolveTerminalTheme({ theme, cursorColor });
            assert.ok(ratio(cursor, background) >= 3, `${cursorColor} on ${theme || 'default'} became ${cursor}`);
            assert.ok(ratio(cursorAccent, cursor) >= 4.5, `letter ${cursorAccent} in ${cursor}`);
            if (ratio(cursorColor, background) >= 3) assert.equal(cursor, cursorColor, 'a visible color is left alone');
        }
    }
    assert.equal(visibleCursorColor('#ffffff', 'not a color'), '#ffffff');
    assert.equal(letterColorFor('#ffffff', DEFAULT_TERMINAL_THEME), DEFAULT_TERMINAL_THEME.background);
});

test('applying a choice writes four repaint-only options and touches nothing else on the terminal', () => {
    const allowed = new Set(['theme', 'minimumContrastRatio', 'cursorStyle', 'cursorWidth']);
    for (const theme of ['', 'altiplano', 'salar', 'dracula']) {
        for (const cursorShape of ['block', 'bar', 'underline', 'nonsense']) {
            const { vibe, options, writes } = recordingTerminal();
            applyAppearance(vibe, { theme, cursorColor: '#ffba5c', cursorShape });
            assert.deepEqual(writes.filter(name => !allowed.has(name)), []);
            assert.equal(options.cursorStyle, cursorShape === 'nonsense' ? 'block' : cursorShape);
            assert.equal(options.cursorWidth, cursorShape === 'bar' ? 2 : 1);
            assert.equal(options.minimumContrastRatio, theme === 'salar' ? 4.5 : 3, 'only light themes ask for more contrast');
            assert.equal('cursorBlink' in options, false);
        }
    }
    assert.doesNotThrow(() => applyAppearance(null, DEFAULTS));
    const disposed = Object.assign(recordingTerminal().vibe, { _terminal: null });
    assert.doesNotThrow(() => applyAppearance(disposed, { theme: 'glacier', cursorColor: '', cursorShape: 'bar' }));
});

test('a new shape never writes the theme, which would undo ANSI colors the program set for itself', () => {
    const { vibe, options, writes } = recordingTerminal();
    const { settings } = settingsWith([vibe], { [THEME_STORAGE_KEY]: 'cochineal' });
    settings.applyAppearanceChoice('cursorShape', 'bar');
    assert.deepEqual(writes, ['cursorStyle', 'cursorWidth']);
    assert.equal(options.cursorStyle, 'bar');

    settings.applyAppearanceChoice('cursorColor', '#ffba5c');
    assert.ok(writes.includes('theme'), 'a cursor color is part of the theme');
});

test('a theme chosen while Codex streams stays hidden, then shows in the chosen color', () => {
    const { vibe, options } = recordingTerminal();
    const timers = [];
    globalThis.window.setTimeout = (callback, delay) => { timers.push({ callback, delay }); return timers.length; };

    vibe.suppressCursorDuringOutput(90);
    assert.deepEqual([options.theme.cursor, options.theme.cursorAccent], [HIDDEN, HIDDEN]);
    applyAppearance(vibe, { theme: 'altiplano', cursorColor: '#ff789d', cursorShape: 'bar' });
    assert.equal(options.theme.background, themeFor('altiplano').background);
    assert.deepEqual([options.theme.cursor, options.theme.cursorAccent], [HIDDEN, HIDDEN], 'still hidden');

    timers.at(-1).callback();
    assert.equal(options.theme.cursor, '#ff789d');
    assert.equal(options.cursorStyle, 'bar');
});

test('a suppressed WebGL cursor can fall back to Canvas and still show the latest color on restore', () => {
    const { vibe, options, writes } = recordingTerminal();
    vibe._rendererListeners = new Set();
    vibe._setActiveRenderer('webgl');
    vibe._setCursorSuppressed(true);
    assert.equal(options.theme.cursor, HIDDEN);
    vibe._setActiveRenderer('canvas');
    assert.equal(options.theme.cursor, DEFAULT_TERMINAL_THEME.cursor);
    applyAppearance(vibe, { theme: 'altiplano', cursorColor: '#ff789d', cursorShape: 'bar' });
    assert.equal(options.theme.cursor, '#ff789d');
    writes.length = 0;
    vibe.restoreSuppressedCursor();
    vibe._setCursorSuppressed(true);
    assert.deepEqual(writes, [], 'Canvas hides the cursor layer without clearing the text');
});

test('Canvas coalesces theme choices until the frame closes or times out, and cancels on disposal', () => {
    for (const release of ['parsed', 'rendered', 'disposed']) {
        const { vibe, options, writes } = recordingTerminal();
        const pending = new Map();
        const subscribe = event => listener => {
            assert.ok(!pending.has(event));
            pending.set(event, listener);
            return { dispose: () => pending.delete(event) };
        };
        vibe._activeRenderer = 'canvas';
        Object.assign(vibe._terminal, {
            modes: { synchronizedOutputMode: true },
            onWriteParsed: subscribe('parsed'), onRender: subscribe('rendered'), dispose() {}
        });
        vibe.setTheme(themeFor('glacier'));
        vibe.setTheme(themeFor('salar'), { minimumContrastRatio: 4.5 });
        pending.get('parsed')();
        assert.deepEqual(writes, []);
        if (release === 'disposed') {
            vibe.dispose();
            assert.deepEqual(writes, []);
        } else {
            vibe._terminal.modes.synchronizedOutputMode = false;
            pending.get(release)();
            assert.deepEqual(writes, ['theme', 'minimumContrastRatio']);
            assert.equal(options.theme.background, themeFor('salar').background);
            assert.equal(options.minimumContrastRatio, 4.5);
        }
        assert.equal(pending.size, 0);
    }
});

function settingsWith(tabs, storage = {}) {
    useStorage(storage);
    const properties = new Map();
    const manager = {
        tabs: new Map(tabs.map((vibeTerminal, index) => [index, { instance: { vibeTerminal } }])),
        terminalContainer: { style: { setProperty: (name, value) => properties.set(name, value), removeProperty: name => properties.delete(name) } }
    };
    return { settings: new TerminalSettings({}, manager), properties };
}

test('a terminal nobody themed is left exactly as it was created', () => {
    const { vibe, writes } = recordingTerminal();
    const { settings } = settingsWith([vibe]);
    settings.applyToTerminal(vibe);
    assert.deepEqual(writes, []);
});

test('a new tab gets the saved choices, and a change reaches every open tab and the space around them', () => {
    const tabs = [recordingTerminal(), recordingTerminal()];
    const { settings, properties } = settingsWith([...tabs.map(tab => tab.vibe), null], { [THEME_STORAGE_KEY]: 'cochineal' });
    settings.applyToTerminal(tabs[0].vibe);
    assert.equal(tabs[0].options.theme.background, themeFor('cochineal').background);

    settings.applyAppearanceChoice('cursorShape', 'underline');
    settings.applyAppearanceChoice('theme', 'glacier');
    for (const { options } of tabs) {
        assert.equal(options.theme.background, themeFor('glacier').background);
        assert.equal(options.cursorStyle, 'underline', 'changing the theme keeps the shape');
    }
    assert.equal(properties.get('--terminal-body-bg'), themeFor('glacier').background);

    settings.applyAppearanceChoice('theme', '');
    settings.applyAppearanceChoice('cursorShape', 'block');
    for (const { options } of tabs) {
        assert.deepEqual({ ...options.theme }, { ...DEFAULT_TERMINAL_THEME }, 'Default is the way back');
        assert.deepEqual([options.cursorStyle, options.cursorWidth, options.minimumContrastRatio], ['block', 1, 3]);
    }
    assert.equal(properties.size, 0);
});

test('the panel offers shape and color, never blinking, and keeps its notes short', () => {
    const html = renderTerminalSettingsPanelHtml();
    assert.match(html, /data-settings-section="cursor"/);
    assert.deepEqual([...html.matchAll(/name="vb-terminal-cursor-shape" value="([^"]*)"/g)].map(match => match[1]), ['block', 'bar', 'underline']);
    assert.equal([...html.matchAll(/name="vb-terminal-cursor-color"/g)].length, CURSOR_COLORS.length + 1);
    assert.doesNotMatch(html, /blink|inactive/i);
    const notes = [...html.matchAll(/class="vb-appearance-note"[^>]*>([^<]*)</g)].map(match => match[1].trim());
    assert.equal(notes.length, 2);
    for (const note of notes) assert.ok(note.split(/\s+/).length <= 14, note);
});

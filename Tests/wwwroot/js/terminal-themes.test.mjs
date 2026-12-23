import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { contrastRatio, mixColors, overlayColor, parseTerminalColor } from '../../../VibeRails/wwwroot/js/modules/terminal-colors.js';
import { DEFAULT_TERMINAL_THEME } from '../../../VibeRails/wwwroot/js/modules/vibe-terminal.js';

// The catalogue in assets/xterm/terminal-themes.js, measured. Before December 2026 the 16 themes had
// 24 defects that nobody could name but everybody saw: selected text as good as invisible in nine,
// a cursor at 2.2:1 with an unreadable letter under it, muted text darker than the box around it.

const HUES = ['red', 'green', 'yellow', 'blue', 'magenta', 'cyan'];
const bright = hue => `bright${hue[0].toUpperCase()}${hue.slice(1)}`;
// Colors Claude Code writes itself (from recorded sessions). No theme can change them.
const CLAUDE_CODE_COLORS = { orange: '#d77757', grey: '#999999', lilac: '#b1b9f9', amber: '#ffc107', rose: '#ff6b80' };

function loadThemes() {
    const context = { window: {} };
    vm.runInNewContext(readFileSync(path.resolve('VibeRails/wwwroot/assets/xterm/terminal-themes.js'), 'utf8'), context);
    // Through JSON: objects made in another realm are never deepEqual to ours.
    return Object.entries(JSON.parse(JSON.stringify(context.window.CXL_THEMES)));
}

const THEMES = loadThemes();
const family = name => THEMES.filter(([, theme]) => theme.family === name);

function measure(theme) {
    const rgb = Object.fromEntries(Object.keys(DEFAULT_TERMINAL_THEME).map(key => [key, parseTerminalColor(theme[key])]));
    const on = key => contrastRatio(rgb[key], rgb.background);
    return {
        rgb, on,
        // xterm.js draws SGR 2 at half strength. Codex writes most of its interface that way.
        dim: contrastRatio(mixColors(rgb.foreground, rgb.background, 0.5), rgb.background),
        selection: contrastRatio(rgb.selectionBackground, rgb.background),
        textOnSelection: contrastRatio(rgb.foreground, rgb.selectionBackground),
        letterInCursor: contrastRatio(rgb.cursorAccent, rgb.cursor)
    };
}

function atLeast(actual, expected, what) {
    assert.ok(actual >= expected, `${what} is ${actual.toFixed(2)}, below ${expected}`);
}

test('no saved choice disappears: every key ever offered is still a theme', () => {
    const keys = THEMES.map(([key]) => key);
    for (const key of ['tokyoNight', 'catppuccinMocha', 'kanagawa', 'dracula', 'nord', 'oneDark', 'ayuDark', 'everforest',
        'gruvbox', 'rosePine', 'shadesOfPurple', 'nightOwl', 'snazzy', 'ayuLight', 'catppuccinLatte', 'solarizedLight',
        'focusDark', 'obsidian', 'carbon', 'greenLlama', 'aurora', 'glacier', 'tide', 'altiplano', 'orchid', 'cochineal',
        'terracotta', 'ember', 'salar', 'frost', 'quinoa', 'parchment']) {
        assert.ok(keys.includes(key), key);
    }
    assert.equal(new Set(THEMES.map(([, theme]) => theme.name)).size, THEMES.length, 'names are unique');
});

test('every theme names all of xterm.js\'s colors as #rrggbb, and nothing else', () => {
    const expected = [...Object.keys(DEFAULT_TERMINAL_THEME), 'name', 'family', 'tone'].sort();
    for (const [key, theme] of THEMES) {
        assert.deepEqual(Object.keys(theme).sort(), expected, key);
        for (const color of Object.keys(DEFAULT_TERMINAL_THEME)) {
            assert.match(theme[color], /^#[0-9a-f]{6}$/, `${key}.${color}`);
        }
        assert.ok(['vibe', 'classic'].includes(theme.family), key);
        const { rgb } = measure(theme);
        const lightBackground = contrastRatio(rgb.background, [0, 0, 0]) > contrastRatio(rgb.background, [255, 255, 255]);
        assert.equal(theme.tone, lightBackground ? 'light' : 'dark', `${key} says what it is`);
    }
});

test('Vibe Rails themes: text, dim text, muted text and every accent are readable', () => {
    assert.ok(family('vibe').length >= 16);
    for (const [key, theme] of family('vibe')) {
        const { on, dim } = measure(theme);
        atLeast(on('foreground'), 10, `${key} text`);
        atLeast(dim, theme.tone === 'dark' ? 4.4 : 3.2, `${key} dim text`);
        atLeast(on('brightBlack'), 4.5, `${key} muted text`);
        // PowerShell types ordinary text in ANSI white, so it has to outrank muted text on light themes too.
        atLeast(on('white'), on('brightBlack') + 0.8, `${key} white against muted`);
        for (const hue of HUES) {
            atLeast(on(hue), 4.5, `${key} ${hue}`);
            atLeast(on(bright(hue)), 4.5, `${key} ${bright(hue)}`);
            assert.notEqual(theme[hue], theme[bright(hue)], `${key} ${hue} has a bright form`);
        }
    }
});

test('Vibe Rails themes: the selection and the cursor stand out and stay readable', () => {
    for (const [key, theme] of family('vibe')) {
        const { on, selection, textOnSelection, letterInCursor } = measure(theme);
        atLeast(selection, 1.5, `${key} selection against the background`);
        atLeast(textOnSelection, 7, `${key} selected text`);
        atLeast(on('cursor'), 4.5, `${key} cursor`);
        atLeast(letterInCursor, 4.5, `${key} letter under the cursor`);
    }
});

// Exercise the vendored contrast code without a browser. Expose only its atlas in the
// test context. terminal-canvas-sync.spec.js checks the full path, including SGR 2.
test('Canvas preserves the highlight and keeps selected text readable across both theme families', () => {
    const source = readFileSync(path.resolve('VibeRails/wwwroot/assets/xterm/addon-canvas.js'), 'utf8');
    const context = { navigator: { userAgent: '', platform: '' }, performance, window: {} };
    vm.runInNewContext(source.replace(/(\w+\.TextureAtlas=\w+);/, 'globalThis.TextureAtlas = $1;'), context);
    const atlas = Object.create(context.TextureAtlas.prototype);
    const trueColor = ([r, g, b]) => 0x03000000 | r << 16 | g << 8 | b;
    for (const [key, theme] of THEMES) {
        const { rgb } = measure(theme);
        const overlay = overlayColor(rgb.selectionBackground, rgb.background);
        const cover = parseInt(overlay.slice(7), 16) / 255;
        assert.ok(cover < 1, `${key}: xterm.js would thin a solid selection to 30%`);
        const over = under => mixColors(parseTerminalColor(overlay), under, cover);
        over(rgb.background).forEach((channel, index) =>
            assert.ok(Math.abs(channel - rgb.selectionBackground[index]) <= 1, `${key} shows its own highlight`));
        const highlight = over(rgb.background);
        const check = (name, ink) => {
            const cell = { fg: trueColor(ink), bg: trueColor(highlight) };
            atlas.ensureSelectedContrast(cell, false);
            const shown = [cell.fg >> 16 & 255, cell.fg >> 8 & 255, cell.fg & 255];
            atLeast(contrastRatio(shown, highlight), 3.5, `${key} selected ${name}`);
            if (contrastRatio(ink, highlight) >= 4) assert.deepEqual(shown, ink);
        };
        for (const name of ['foreground', 'brightBlack', ...HUES, ...HUES.map(bright)]) check(name, rgb[name]);
        for (const [name, color] of Object.entries(CLAUDE_CODE_COLORS)) check(name, parseTerminalColor(color));
    }
});

test('dark Vibe Rails themes keep Claude Code\'s own colors readable', () => {
    for (const [key, theme] of family('vibe').filter(([, { tone }]) => tone === 'dark')) {
        for (const [name, color] of Object.entries(CLAUDE_CODE_COLORS)) {
            atLeast(contrastRatio(parseTerminalColor(color), parseTerminalColor(theme.background)), 4.5, `${key}: Claude Code ${name}`);
        }
    }
});

// Machado, Oliveira and Fernandes (2009), full severity. A diff is unreadable when these two meet.
const COLOR_BLINDNESS = {
    protanopia: [[0.152286, 1.052583, -0.204868], [0.114503, 0.786281, 0.099216], [-0.003882, -0.048116, 1.051998]],
    deuteranopia: [[0.367322, 0.860646, -0.227968], [0.280085, 0.672501, 0.047413], [-0.011820, 0.042940, 0.968881]]
};

function seenAs(rgb, matrix) {
    const linear = rgb.map(channel => (channel / 255 <= 0.04045 ? channel / 255 / 12.92 : ((channel / 255 + 0.055) / 1.055) ** 2.4));
    const [r, g, b] = matrix.map(row => Math.min(1, Math.max(0, row.reduce((sum, weight, index) => sum + weight * linear[index], 0))));
    // Oklab: distances in it match what the eye calls different.
    const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
    const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
    const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
    return [0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
        1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
        0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s];
}

test('Vibe Rails themes: added and removed lines differ for red-green color-blind readers', () => {
    for (const [key, theme] of family('vibe')) {
        for (const [name, matrix] of Object.entries(COLOR_BLINDNESS)) {
            const [red, green] = [theme.red, theme.green].map(color => seenAs(parseTerminalColor(color), matrix));
            atLeast(Math.hypot(...red.map((value, index) => value - green[index])), 0.09, `${key} red against green, ${name}`);
        }
    }
});

test('classics keep their palettes, but nothing in them hides the selection, the cursor or the text', () => {
    // Weaker accents are upstream's own: xterm.js raises them to its minimum contrast when it draws them.
    assert.equal(family('classic').length, 16);
    for (const [key, theme] of family('classic')) {
        const { rgb, on, selection, textOnSelection, letterInCursor } = measure(theme);
        atLeast(on('foreground'), 4.5, `${key} text`);
        atLeast(on('brightBlack'), 2.5, `${key} muted text`);
        // These two classics use dark ANSI 90 so that SGR 2;90 survives the second dimming.
        if (key === 'solarizedLight' || key === 'ayuLight') {
            const dimMuted = mixColors(rgb.brightBlack, rgb.background, 0.5);
            atLeast(contrastRatio(dimMuted, rgb.background), key === 'solarizedLight' ? 3 : 2.8, `${key} dim ANSI 90`);
            assert.ok(contrastRatio(dimMuted, rgb.background) < on('foreground'), `${key} dim ANSI 90 is quieter than text`);
        } else {
            assert.ok(on('brightBlack') < on('foreground'), `${key} muted text is quieter than text`);
        }
        atLeast(selection, 1.4, `${key} selection against the background`);
        atLeast(textOnSelection, 3, `${key} selected text`);
        atLeast(on('cursor'), 3, `${key} cursor`);
        atLeast(letterInCursor, 3, `${key} letter under the cursor`);
    }
});

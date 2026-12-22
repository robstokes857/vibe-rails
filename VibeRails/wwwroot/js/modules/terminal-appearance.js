// How a terminal tab looks: the saved theme, cursor color and cursor shape (Terminal settings).
//
// Everything here ends in xterm.js options that repaint and nothing else: theme, minimumContrastRatio,
// cursorStyle and cursorWidth. None of them changes the grid. Nothing in this module may fit, resize,
// reset, write to or focus a terminal, or send anything to the PTY.
//
// Cursor rules, from the 2026 cursor incidents. Break one and a known bug comes back:
//  - Color and default shape only. The program decides whether the cursor shows and where it is, and
//    may ask for its own shape (DECSCUSR). xterm.js 6 keeps that request apart from the option and
//    lets it win, so a saved shape is what a program that asks for none gets.
//  - No blinking. `cursorBlink` stays false in vibe-terminal.js.
//  - Hiding the cursor belongs to vibe-terminal.js alone, for Codex only (suppressCursorDuringOutput).
//    Canvas hides its separate cursor layer. Other renderers swap the theme's two cursor colors
//    while output streams, so a chosen color travels inside the theme and never as a separate option.
//  - Nothing saved means nothing written: a tab nobody themed keeps the options it was created with.
//  - A new shape writes the shape and nothing else. Writing the theme also puts back every ANSI color the
//    program in the terminal has changed for itself (OSC 4), so only a new theme or cursor color does that.

import { contrastRatio, mixColors, overlayColor, parseTerminalColor, toHexColor } from './terminal-colors.js';
import { DEFAULT_TERMINAL_THEME } from './vibe-terminal.js';

export const THEME_STORAGE_KEY = 'viberails_terminal_theme';
// Not the names used until 2026-06 (…_cursorStyle, …_cursorInactiveStyle, …_cursorBlink): a browser may
// still hold those, and a choice made before the setting was removed must not return by itself.
export const CURSOR_COLOR_STORAGE_KEY = 'viberails_terminal_cursorColor';
export const CURSOR_SHAPE_STORAGE_KEY = 'viberails_terminal_cursorShape';

export const DEFAULT_CURSOR_SHAPE = 'block';
export const CURSOR_SHAPES = Object.freeze([
    Object.freeze({ value: 'block', label: 'Block' }),
    Object.freeze({ value: 'bar', label: 'Bar' }),
    Object.freeze({ value: 'underline', label: 'Underline' })
]);

export const CURSOR_COLORS = Object.freeze([
    Object.freeze({ value: '#81ef55', label: 'Llama green' }),
    Object.freeze({ value: '#79e7fc', label: 'Ice' }),
    Object.freeze({ value: '#b195f7', label: 'Violet' }),
    Object.freeze({ value: '#ff789d', label: 'Rose' }),
    Object.freeze({ value: '#ffba5c', label: 'Amber' }),
    Object.freeze({ value: '#ffffff', label: 'White' })
]);

const MIN_CURSOR_CONTRAST = 3;
const MIN_LETTER_CONTRAST = 4.5;
// A CLI in its dark mode writes pale text, which a light background would swallow at the usual 3.
const LIGHT_THEME_MIN_CONTRAST = 4.5;
const BLACK = [0, 0, 0];
const WHITE = [255, 255, 255];

function readStored(key) {
    try { return localStorage.getItem(key) || ''; } catch { return ''; }
}

const STORAGE_KEYS = Object.freeze({
    theme: THEME_STORAGE_KEY,
    cursorColor: CURSOR_COLOR_STORAGE_KEY,
    cursorShape: CURSOR_SHAPE_STORAGE_KEY
});

/** Saves one choice ('theme', 'cursorColor' or 'cursorShape') and leaves the others alone. A default is stored as nothing. */
export function saveAppearanceChoice(field, value) {
    const isDefault = !value || (field === 'cursorShape' && value === DEFAULT_CURSOR_SHAPE);
    try {
        if (isDefault) localStorage.removeItem(STORAGE_KEYS[field]);
        else localStorage.setItem(STORAGE_KEYS[field], value);
    } catch { /* Storage may be disabled: open tabs still change. */ }
}

/** The theme saved under `key`, or null for the default, an unknown key and a missing catalogue. */
export function themeFor(key, themes = globalThis.window?.CXL_THEMES) {
    return key && themes && Object.hasOwn(themes, key) ? themes[key] : null;
}

/** The saved choices. '' is the default theme and the theme's own cursor color. */
export function loadAppearance() {
    const theme = readStored(THEME_STORAGE_KEY);
    const cursorColor = readStored(CURSOR_COLOR_STORAGE_KEY).toLowerCase();
    const cursorShape = readStored(CURSOR_SHAPE_STORAGE_KEY);
    return {
        theme: themeFor(theme) ? theme : '',
        cursorColor: /^#[0-9a-f]{6}$/.test(cursorColor) ? cursorColor : '',
        cursorShape: CURSOR_SHAPES.some(shape => shape.value === cursorShape) ? cursorShape : DEFAULT_CURSOR_SHAPE
    };
}

export function isDefaultAppearance({ theme, cursorColor, cursorShape }) {
    return !theme && !cursorColor && cursorShape === DEFAULT_CURSOR_SHAPE;
}

/** `color`, moved toward black or white just far enough to be seen on `background`. */
export function visibleCursorColor(color, background) {
    const wanted = parseTerminalColor(color);
    const base = parseTerminalColor(background);
    if (!wanted || !base) return color;
    const away = contrastRatio(WHITE, base) >= contrastRatio(BLACK, base) ? WHITE : BLACK;
    for (let step = 0; step < 20; step++) {
        const candidate = mixColors(away, wanted, step / 20);
        if (contrastRatio(candidate, base) >= MIN_CURSOR_CONTRAST) return toHexColor(candidate);
    }
    return toHexColor(away);
}

/** The color of the letter under a block cursor: the theme's own colors first, then black or white (one always fits). */
export function letterColorFor(cursor, theme) {
    const filled = parseTerminalColor(cursor);
    return [theme.background, theme.foreground, '#000000', '#ffffff']
        .find(color => contrastRatio(parseTerminalColor(color), filled) >= MIN_LETTER_CONTRAST);
}

// xterm.js thins a solid selection to 30%, and its Canvas renderer paints that over the text: as good as
// invisible. Given a see-through color it paints it as it is, so every renderer shows the theme's highlight.
function withSeeThroughSelection(colors) {
    const [selection, background] = [colors.selectionBackground, colors.background].map(parseTerminalColor);
    return { ...colors, selectionBackground: overlayColor(selection, background) };
}

/** The full set of xterm.js colors for the saved choices, with the chosen cursor color in place. */
export function resolveTerminalTheme({ theme, cursorColor }) {
    const chosen = themeFor(theme);
    const { name, family, tone, ...own } = { ...DEFAULT_TERMINAL_THEME, ...chosen };
    const colors = chosen ? withSeeThroughSelection(own) : own;
    if (!cursorColor) return colors;
    const cursor = visibleCursorColor(cursorColor, colors.background);
    return { ...colors, cursor, cursorAccent: letterColorFor(cursor, colors) };
}

/** Puts the saved choices on one terminal (a VibeTerminal): all of them, or what `changed`, one choice, needs. */
export function applyAppearance(vibeTerminal, appearance, changed = '') {
    if (!vibeTerminal) return;
    vibeTerminal.setCursorShape(appearance.cursorShape);
    if (changed === 'cursorShape') return;
    const light = themeFor(appearance.theme)?.tone === 'light';
    vibeTerminal.setTheme(resolveTerminalTheme(appearance),
        light ? { minimumContrastRatio: LIGHT_THEME_MIN_CONTRAST } : {});
}

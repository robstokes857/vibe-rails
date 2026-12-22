import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { contrastRatio, parseTerminalColor } from '../../../VibeRails/wwwroot/js/modules/terminal-colors.js';
import { readScreen } from '../../../VibeRails/wwwroot/session-replay/screen-preview.mjs';

// Up to 720px the session replay hides xterm.js and shows its screen as HTML. xterm.js raises pale text on a
// light theme by itself; this screen has to do it too, or a CLI in its dark mode writes white on white
// (VIBE-436). Against the real xterm.js: session-viewer.spec.js.

const catalogue = { window: {} };
vm.runInNewContext(readFileSync('VibeRails/wwwroot/assets/xterm/terminal-themes.js', 'utf8'), catalogue);
const THEMES = catalogue.window.CXL_THEMES;

const rgb = value => ({ value, rgb: true });
const indexed = value => ({ value, palette: true });

function cell(text, { fg, bg, inverse = false } = {}) {
    const no = () => 0;
    return {
        getChars: () => text, getWidth: () => 1, isInvisible: no, isInverse: () => inverse,
        isBold: no, isItalic: no, isDim: no, isUnderline: no, isStrikethrough: no,
        getFgColor: () => fg?.value ?? 0, isFgRGB: () => !!fg?.rgb, isFgPalette: () => !!fg?.palette,
        getBgColor: () => bg?.value ?? 0, isBgRGB: () => !!bg?.rgb, isBgPalette: () => !!bg?.palette
    };
}

/** The [text color, background] each cell is shown in; null where the theme's own color stands. */
function shown(cells, options) {
    const line = { isWrapped: false, getCell: column => cells[column] };
    const { lines } = readScreen({ rows: 1, cols: cells.length, options, buffer: { active: { type: 'normal', baseY: 0, getLine: () => line } } });
    assert.equal(lines[0].runs.map(run => run.text).join(''), cells.map(each => each.getChars()).join(''), 'the text is the recording\'s');
    return lines[0].runs.flatMap(run => Array(run.text.length).fill([run.style.fg, run.style.bg]));
}

const ratio = (first, second) => contrastRatio(parseTerminalColor(first), parseTerminalColor(second));

test('every light theme: pale text reaches the terminal\'s minimum contrast on its own background', () => {
    const light = Object.entries(THEMES).filter(([, theme]) => theme.tone === 'light');
    assert.ok(light.length >= 7);
    for (const [key, theme] of light) {
        const paper = parseInt(theme.background.slice(1), 16);
        const pale = [cell('a', { fg: rgb(0xffffff) }), cell('b', { fg: indexed(231) }), cell('c', { fg: rgb(paper) }), cell('d', { fg: rgb(0x999999) }),
            cell('e', { fg: indexed(15) }), cell('f', { fg: rgb(0x373737), bg: rgb(0xffffff), inverse: true }), cell('g', { bg: rgb(0x225c2b) })];
        for (const [index, [fg, bg]] of shown(pale, { theme, minimumContrastRatio: 4.5 }).entries()) {
            assert.ok(ratio(fg || theme.foreground, bg || theme.background) >= 4.5, `${key}, cell ${index}: ${fg} on ${bg}`);
        }
    }
});

test('what already reads is left as recorded: dark boxes, the theme\'s own text, and lines and blocks', () => {
    const theme = THEMES.salar;
    assert.deepEqual(shown([
        cell('a', { fg: rgb(0xffffff), bg: rgb(0x373737) }), cell('b'), cell('c', { fg: indexed(1) }), cell('─', { fg: rgb(0xffffff) }), cell('█', { fg: rgb(0xffffff) })
    ], { theme, minimumContrastRatio: 4.5 }), [['#ffffff', '#373737'], [null, null], [theme.red, null], ['#ffffff', null], ['#ffffff', null]]);
});

test('a dark replay asks for no minimum and shows the recorded colors untouched', () => {
    const theme = THEMES.dracula;
    const cells = [cell('a', { fg: rgb(0x282a36) }), cell('b'), cell('c', { fg: indexed(232) }), cell('d', { fg: rgb(0x000000), bg: rgb(0x000000) }), cell('e', { inverse: true })];
    const recorded = [['#282a36', null], [null, null], ['rgb(8,8,8)', null], ['#000000', '#000000'], [theme.background, theme.foreground]];
    for (const options of [{ theme }, { theme, minimumContrastRatio: 1 }]) assert.deepEqual(shown(cells, options), recorded);
});

import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { UnicodeGraphemesAddon } from '../../../VibeRails/wwwroot/assets/xterm/addon-unicode-graphemes.mjs';

// VIBE-391. The backend emulator lays out the screen it serves for reconnects, cursor reports and
// the update watch. A character it counts as one column while the viewer draws two shifts the
// rest of that row: Codex's ✨ left a stale cell that hid its update banner. The emulator's wide
// table (TerminalEmulator/CharWidth.cs) is therefore the viewer's own, read from the same addon.

function viewerProvider() {
    const providers = [];
    new UnicodeGraphemesAddon().activate({ unicode: { register: (p) => providers.push(p), activeVersion: '6' } });
    const provider = providers.find((p) => p.version === '15-graphemes');
    assert.ok(provider, 'the addon registers the 15-graphemes provider vibe-terminal.js activates');
    return provider;
}

function viewerWideRanges() {
    const provider = viewerProvider();
    const ranges = [];
    let start = -1;
    for (let cp = 0; cp <= 0x110000; cp++) {
        const wide = cp <= 0x10FFFF && !(cp >= 0xD800 && cp <= 0xDFFF) && provider.wcwidth(cp) === 2;
        if (wide && start < 0) start = cp;
        if (!wide && start >= 0) {
            ranges.push([start, cp - 1]);
            start = -1;
        }
    }
    return ranges;
}

function emulatorWideRanges() {
    const source = fs.readFileSync(new URL('../../../TerminalEmulator/CharWidth.cs', import.meta.url), 'utf8');
    const table = source.match(/ReadOnlySpan<uint> wide =\s*\[([^\]]*)\];/);
    assert.ok(table, 'the wide table in TerminalEmulator/CharWidth.cs');
    const values = [...table[1].matchAll(/0x[0-9A-F]+/gi)].map((m) => parseInt(m[0], 16));
    assert.equal(values.length % 2, 0, 'the wide table holds (first, last) pairs');
    const ranges = [];
    for (let i = 0; i < values.length; i += 2) ranges.push([values[i], values[i + 1]]);
    return ranges;
}

function asCSharp(ranges) {
    const hex = (n) => '0x' + n.toString(16).toUpperCase().padStart(4, '0');
    const lines = [];
    for (let i = 0; i < ranges.length; i += 4) {
        lines.push('            ' + ranges.slice(i, i + 4).map(([a, b]) => `${hex(a)}, ${hex(b)}`).join(',  ') + ',');
    }
    return lines.join('\n');
}

test('the emulator counts a character as two columns exactly where the viewer does', () => {
    const expected = viewerWideRanges();
    assert.deepEqual(emulatorWideRanges(), expected,
        `Replace the table in TerminalEmulator/CharWidth.cs with:\n${asCSharp(expected)}`);
});

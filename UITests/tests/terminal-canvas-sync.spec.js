const { test, expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');
const { CURSOR, expectCursor, inTab, openTerminal } = require('./terminal-theming-fixtures');

// VIBE-438. A theme change clears the Canvas text layer immediately, even while xterm.js is
// deferring the next paint to the end of a synchronized update. Neither hiding the Codex cursor
// nor restoring it after 90 ms should erase the last complete frame.
test('Canvas keeps the previous Codex frame visible through a split synchronized update', async ({ page }) => {
    const peer = await openTerminal(page, {
        cli: 'codex', renderer: 'canvas', output: '\x1b[2J\x1b[H\r\n  FIRST FRAME\r\n  > \x1b[?25h',
        saved: { viberails_terminal_cursorShape: 'bar', viberails_terminal_cursorColor: CURSOR }
    });
    await inTab(page, 'tab => tab.focusInput()');
    await expectCursor(page).toBe('bar');

    const frame = await inTab(page, `async (tab, vibe, term, start) => {
        const text = term.element.querySelector('.xterm-text-layer');
        const cursor = term.element.querySelector('.xterm-cursor-layer');
        const previous = text.toDataURL();
        const parsed = new Promise(resolve => {
            const listener = term.onWriteParsed(() => {
                if (!term.modes.synchronizedOutputMode) return;
                listener.dispose();
                resolve();
            });
        });
        tab.socket.onmessage({ data: new TextEncoder().encode(start).buffer });
        await parsed;
        const hidden = getComputedStyle(cursor).visibility === 'hidden';
        const keptOnHide = text.toDataURL() === previous;
        document.querySelector('input[name="vb-terminal-theme"][value="salar"]').click();
        document.querySelector('input[name="vb-terminal-cursor-color"][value="#81ef55"]').click();
        const keptOnChoice = text.toDataURL() === previous;
        await new Promise(resolve => setTimeout(resolve, 150));
        return {
            hidden, keptOnHide, keptOnChoice,
            restored: getComputedStyle(cursor).visibility === 'visible',
            keptOnRestore: text.toDataURL() === previous,
            stillWaiting: term.modes.synchronizedOutputMode,
            parsed: term.buffer.active.getLine(1).translateToString(true)
        };
    }`, '\x1b[?2026h\x1b[2;3HSECOND FRAME\x1b[3;5H\x1b[0 q');
    expect(frame).toEqual({
        hidden: true, keptOnHide: true, keptOnChoice: true, restored: true, keptOnRestore: true,
        stillWaiting: true, parsed: '  SECOND FRAME'
    });

    peer.send('\x1b[?2026l');
    await expect.poll(() => inTab(page, '(tab, vibe, term) => term.modes.synchronizedOutputMode')).toBe(false);
    const cursor = await page.evaluate(async () => {
        const { visibleCursorColor } = await import('/js/modules/terminal-appearance.js');
        return visibleCursorColor('#81ef55', '#fafcfd');
    });
    await expect.poll(() => inTab(page, '(tab, vibe, term) => [term.options.theme.background, term.options.theme.cursor, term.options.minimumContrastRatio]'))
        .toEqual(['#fafcfd', cursor, 4.5]);
    await expectCursor(page, cursor).toBe('bar');
    expect(peer.received).toEqual([]);
});

test('Canvas keeps selected ANSI and CLI colors readable, including dim text, in every theme', async ({ page }) => {
    const ansi = Array.from({ length: 16 }, (_, i) => i < 8 ? i + 30 : i + 82);
    const codes = [39, ...ansi, '38;2;215;119;87', '38;2;153;153;153', '38;2;177;185;249', '38;2;255;193;7', '38;2;255;107;128'];
    // Eight characters each. The space at the end lets us sample the highlight, too.
    const samples = codes.flatMap(code => [String(code), `2;${code}`]);
    const lines = [];
    for (let i = 0; i < samples.length; i += 6) {
        lines.push(samples.slice(i, i + 6).map(sgr => `\x1b[${sgr}mOUTPUT  \x1b[0m`).join(''));
    }
    const { received } = await openTerminal(page, {
        cli: 'claude', renderer: 'canvas', output: `\x1b[2J\x1b[H${lines.join('\r\n')}\r\n`
    });
    await inTab(page, 'tab => tab.focusInput()');
    const results = await inTab(page, `async (tab, vibe, term, samples) => {
        const { contrastRatio, parseTerminalColor } = await import('/js/modules/terminal-colors.js');
        const layers = [...term.element.querySelectorAll('.xterm-screen canvas')];
        const cw = layers[0].width / term.cols, ch = layers[0].height / term.rows;
        const canvas = new OffscreenCanvas(48 * cw, Math.ceil(samples.length / 6) * ch);
        const ctx = canvas.getContext('2d', { willReadFrequently: true });
        const paint = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        const failures = [];
        const choices = document.querySelectorAll('input[name="vb-terminal-theme"]');
        for (const input of choices) {
            term.clearSelection();
            input.click();
            await paint();
            term.select(0, 0, (canvas.height / ch - 1) * term.cols + 48);
            await paint();
            // Composite the same layers the user sees. Reading only text would miss an overlay.
            for (const layer of layers) ctx.drawImage(layer, 0, 0);
            const { data, width } = ctx.getImageData(0, 0, canvas.width, canvas.height);
            const pixel = (x, y) => {
                const offset = 4 * (y * width + x);
                return [data[offset], data[offset + 1], data[offset + 2]];
            };
            const theme = input.value ? window.CXL_THEMES[input.value] : term.options.theme;
            const highlight = parseTerminalColor(theme.selectionBackground);
            samples.forEach((sgr, i) => {
                const left = (i % 6) * 8 * cw, top = Math.floor(i / 6) * ch;
                const paper = pixel(left + 7 * cw, top + 2);
                let best = 1;
                for (let y = top + 1; y < top + ch - 1; y++) {
                    for (let x = left + 1; x < left + 6 * cw; x++) {
                        best = Math.max(best, contrastRatio(pixel(x, y), paper));
                    }
                }
                if (best < 3.5 || paper.some((v, index) => Math.abs(v - highlight[index]) > 2)) {
                    failures.push({ theme: input.value, sgr, best, paper, highlight });
                }
            });
        }
        return { count: choices.length, failures };
    }`, samples);
    expect(results.count).toBeGreaterThanOrEqual(33);
    expect(results.failures).toEqual([]);
    expect(received).toEqual([]);
});

test('Canvas follows a selection through scrollback and restores the original pixels on clear', async ({ page }) => {
    const line = '\x1b[2;31mOUTPUT  \x1b[0m\x1b[7;38;5;231mINVERSE \x1b[0m';
    const { received } = await openTerminal(page, {
        cli: 'claude', renderer: 'canvas', output: Array(100).fill(line).join('\r\n'),
        saved: { viberails_terminal_theme: 'shadesOfPurple' }
    });
    const result = await inTab(page, `async (tab, vibe, term) => {
        const text = term.element.querySelector('.xterm-text-layer');
        const ctx = text.getContext('2d');
        const cw = text.width / term.cols, ch = text.height / term.rows;
        const paint = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        const highlight = window.CXL_THEMES.shadesOfPurple.selectionBackground;
        const { parseTerminalColor } = await import('/js/modules/terminal-colors.js');
        const selectedRows = () => Array.from({length: term.rows}, (_, i) => i).filter(row => {
            const bg = ctx.getImageData(7*cw, row*ch + 1, 1, 1).data;
            return parseTerminalColor(highlight).every((channel, i) => Math.abs(channel - bg[i]) <= 2);
        });
        const original = text.toDataURL();
        term.select(0, term.buffer.active.viewportY + 3, 2 * term.cols + 16);
        await paint();
        const steps = [selectedRows()];
        for (const lines of [-5, -term.rows, term.rows + 5]) {
            term.scrollLines(lines);
            await paint();
            steps.push(selectedRows());
        }
        term.clearSelection();
        await paint();
        return { steps, restored: text.toDataURL() === original };
    }`);
    expect(result).toEqual({ steps: [[3, 4, 5], [8, 9, 10], [], [3, 4, 5]], restored: true });
    expect(received).toEqual([]);
});

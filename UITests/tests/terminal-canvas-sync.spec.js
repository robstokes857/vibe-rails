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
        await new Promise(resolve => setTimeout(resolve, 150));
        return {
            hidden, keptOnHide,
            restored: getComputedStyle(cursor).visibility === 'visible',
            keptOnRestore: text.toDataURL() === previous,
            stillWaiting: term.modes.synchronizedOutputMode,
            parsed: term.buffer.active.getLine(1).translateToString(true)
        };
    }`, '\x1b[?2026h\x1b[2;3HSECOND FRAME\x1b[3;5H\x1b[0 q');
    expect(frame).toEqual({
        hidden: true, keptOnHide: true, restored: true, keptOnRestore: true,
        stillWaiting: true, parsed: '  SECOND FRAME'
    });

    peer.send('\x1b[?2026l');
    await expect.poll(() => inTab(page, '(tab, vibe, term) => term.modes.synchronizedOutputMode')).toBe(false);
    await expectCursor(page).toBe('bar');
    expect(peer.received).toEqual([]);
});

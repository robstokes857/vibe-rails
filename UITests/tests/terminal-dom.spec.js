const { test, expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');
const { CURSOR, cellColors, expectCursor, inTab, openTerminal, strongestContrast } = require('./terminal-theming-fixtures');

// VIBE-438. The DOM renderer also draws desktop replays. Its row factory must use the effective
// foreground after inverse video, and keep text separate from drawing glyphs when applying contrast.
test('DOM keeps reversed words and words next to a border readable on a light theme', async ({ page }) => {
    const output = '\x1b[2J\x1b[H\x1b[7;38;5;231mREVERSE\x1b[0m\r\n\x1b[38;5;231m│ HEADING ──\x1b[0m\r\n';
    await openTerminal(page, { cli: 'claude', output, renderer: 'dom', saved: { viberails_terminal_theme: 'salar' } });
    expect(await inTab(page, '(tab, vibe) => vibe.getActiveRenderer()')).toBe('dom');
    for (const [row, col] of [[0, 0], [1, 2]]) {
        const colors = await cellColors(page, row, col, 7);
        expect(await strongestContrast(page, colors, colors[0])).toBeGreaterThanOrEqual(4.5);
    }
    const rows = page.locator('.xterm-rows');
    for (const drawing of ['│', '──']) {
        await expect(rows.locator('span', { hasText: drawing })).toHaveCSS('color', 'rgb(255, 255, 255)');
    }
});

// DomRenderer._setCellUnderline redraws a row on both entering and leaving a link. Both passes
// must use the same program-requested cursor shape and blink as the normal renderRows path.
test('DOM link hover leaves the program cursor intact until DECSCUSR resets it', async ({ page }) => {
    const target = 'https://example.com/guide';
    const output = `\x1b[2J\x1b[H\r\n\x1b]8;;${target}\x07guide\x1b]8;;\x07  \x1b[4 q\x1b[?25h`;
    const peer = await openTerminal(page, { cli: 'claude', output, renderer: 'dom',
        saved: { viberails_terminal_cursorShape: 'bar', viberails_terminal_cursorColor: CURSOR } });
    await inTab(page, 'tab => tab.focusInput()');
    await expectCursor(page).toBe('underline');
    const link = await page.locator('.xterm-rows span', { hasText: 'guide' }).boundingBox();
    const terminal = page.locator('.xterm').first();
    await page.mouse.move(link.x + link.width / 2, link.y + link.height / 2);
    await expect(terminal).toHaveAttribute('title', target);
    await expectCursor(page).toBe('underline');
    peer.send('\x1b[3 q');
    const cursor = terminal.locator('.xterm-cursor');
    await expect(cursor).toHaveClass(/\bxterm-cursor-blink\b/);
    await page.mouse.move(5, 5);
    await expect(terminal).not.toHaveAttribute('title', target);
    await expect(cursor).toHaveClass(/\bxterm-cursor-blink\b/);
    await expect(cursor).toHaveClass(/\bxterm-cursor-underline\b/);
    peer.send('\x1b[0 q');
    await expectCursor(page).toBe('bar');
    await expect(cursor).not.toHaveClass(/\bxterm-cursor-blink\b/);
    expect(peer.received).toEqual([]);
});

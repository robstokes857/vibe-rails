const { test, expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');

// Terminal themes and the cursor's color and shape, in the real app and the real xterm.js, with an
// intercepted WebSocket peer standing in for the PTY. The rules are in terminal-appearance.js. What
// must stay true whatever is chosen:
// - nothing is sent to the PTY, and the grid, the text and the scroll position do not move;
// - the program owns the cursor: hidden stays hidden, and its own shape wins until it resets it;
// - Codex's cursor stays hidden while it streams (its status-line hop), and no other CLI's ever is.
// Colors are read from screenshots, because what is drawn is the point.

const { CURSOR, cellColor, cellColors, choose, drawnShape, expectCursor, inTab, openPanel, openTerminal, rgb, strongestContrast, waitForConnectedTab } =
    require('./terminal-theming-fixtures');

test('every theme, shape and color leaves the PTY, the grid, the text and the scroll position alone', async ({ page }) => {
    const lines = Array.from({ length: 300 }, (_, i) => `\x1b[3${i % 8}mline ${i}\x1b[0m \x1b[2mdim\x1b[0m`).join('\r\n');
    const { received } = await openTerminal(page, { output: lines });
    await inTab(page, '(tab, vibe, term) => term.scrollLines(-120)');
    const snapshot = () => inTab(page, `(tab, vibe, term) => ({ cols: term.cols, rows: term.rows, viewportY: term.buffer.active.viewportY,
        baseY: term.buffer.active.baseY, cursor: [term.buffer.active.cursorX, term.buffer.active.cursorY], text: vibe.getPlainText() })`);
    const before = await snapshot();
    expect(before.baseY).toBeGreaterThan(200);

    await openPanel(page);
    const applied = await page.evaluate(async () => {
        const term = window.app.terminalController.manager.getActiveTab().instance.vibeTerminal.terminal;
        const seen = [];
        for (const input of document.querySelectorAll('.vb-terminal-settings-panel input[type="radio"]')) {
            input.click();
            await new Promise(resolve => requestAnimationFrame(resolve));
            seen.push([input.name, term.options.theme.background, term.options.cursorStyle, term.options.theme.cursor].join(' '));
        }
        return seen;
    });
    // 32 themes and the default, 3 shapes, 7 colors: the walk really changed something each time.
    expect(applied).toHaveLength(43);
    expect(new Set(applied).size).toBeGreaterThan(40);

    // Longer than the resize debounce, so a resize set off by any of it would have been sent by now.
    await page.waitForTimeout(400);
    expect(await snapshot()).toEqual(before);
    expect(received).toEqual([]);
});

for (const renderer of ['webgl', 'canvas', 'dom']) {
    test(`${renderer}: a bundled Shell tab keeps Codex's spinner cursor off screen without answering queries`, async ({ page }) => {
        const peer = await openTerminal(page, {
            cli: 'shell', consoleHost: 'bundled', renderer,
            saved: { viberails_terminal_cursorColor: CURSOR, viberails_terminal_cursorShape: 'bar' }
        });
        await inTab(page, 'tab => tab.focusInput()');
        await expectCursor(page).toBe('bar');
        // Shell has no Codex suppression timer. Only synchronized output protects this redraw.
        peer.send('\x1b[c\x1b[?2026$p\x1b[?2026h\x1b[5;1Hthinking\x1b[6n');
        const cursorRow = () => inTab(page, '(tab, vibe, term) => term.buffer.active.cursorY');
        await expect.poll(cursorRow).toBe(4);
        // drawnShape samples the buffer's current row. The in-progress spinner row must be unpainted.
        expect(await drawnShape(page)).toBe('none');
        peer.send('\x1b[2;8H\x1b[0 q\x1b[?2026l');
        await expect.poll(cursorRow).toBe(1);
        await expectCursor(page).toBe('bar');
        expect(peer.received).toEqual([]);
    });

    test(`${renderer}: the chosen cursor is drawn, and the program can hide it or ask for its own shape`, async ({ page }) => {
        const { send } = await openTerminal(page, { cli: 'claude', renderer, saved: { viberails_terminal_theme: 'altiplano', viberails_terminal_cursorColor: CURSOR } });
        expect(await inTab(page, '(tab, vibe) => vibe.getActiveRenderer()')).toBe(renderer);
        await page.locator('.xterm-screen').click();
        await expectCursor(page).toBe('block');
        for (const shape of ['bar', 'underline', 'block', 'bar']) {
            await choose(page, 'cursor-shape', shape);
            await expectCursor(page).toBe(shape);
        }

        // What the program asks for wins over the saved bar, also over one chosen later, until it resets.
        send('\x1b[4 q');
        await expectCursor(page).toBe('underline');
        send('\x1b[2 q');
        await expectCursor(page).toBe('block');
        for (const shape of ['underline', 'bar']) await choose(page, 'cursor-shape', shape);
        await page.waitForTimeout(200);
        expect(await drawnShape(page)).toBe('block');
        send('\x1b[0 q');
        await expectCursor(page).toBe('bar');

        send('\x1b[?25l');
        await expectCursor(page).toBe('none');
        await choose(page, 'cursor-shape', 'block');
        await choose(page, 'theme', 'glacier');
        await page.waitForTimeout(200);
        expect(await drawnShape(page)).toBe('none');
        send('\x1b[?25h');
        await expectCursor(page).toBe('block');
    });

    test(`${renderer}: selected text stands out in the theme's own highlight and can still be read`, async ({ page }) => {
        await openTerminal(page, { cli: 'claude', renderer, output: '\x1b[2J\x1b[H\r\n  SELECTED WORDS      \r\n  not these' });
        await page.locator('.xterm-screen').click();
        for (const theme of ['focusDark', 'obsidian', 'dracula', 'shadesOfPurple', 'parchment']) {
            await choose(page, 'theme', theme);
            await inTab(page, '(tab, vibe, term) => term.select(2, 1, 20)');
            await page.waitForTimeout(150);
            // Row 1 is two words and then blanks, all selected. The same blanks in row 2 are not.
            const [highlight, paper] = [await cellColor(page, 1, 18, 3), await cellColor(page, 2, 18, 3)];
            const wanted = rgb(await page.evaluate(key => window.CXL_THEMES[key].selectionBackground, theme));
            highlight.forEach((channel, index) => expect(Math.abs(channel - wanted[index]), `${theme}: ${highlight} for ${wanted}`).toBeLessThanOrEqual(2));
            expect(await strongestContrast(page, [highlight], paper), `${theme}: highlight on the page`).toBeGreaterThan(1.4);
            // 3 is the least xterm.js itself lets text have against its background.
            expect(await strongestContrast(page, await cellColors(page, 1, 2, 14), highlight), `${theme}: words on the highlight`).toBeGreaterThan(3);
        }
    });

    test(`${renderer}: selected dim and colored words and dim ANSI 90 on light classics remain legible`, async ({ page }) => {
        const lines = ['2', '31', '38;2;215;119;87', '2;90'].map(sgr => `  \x1b[${sgr}mBUILD OUTPUT\x1b[0m      `);
        await openTerminal(page, { cli: 'claude', renderer, output: `\x1b[2J\x1b[H\r\n${lines.join('\r\n')}\r\n` });
        expect(await inTab(page, '(tab, vibe) => vibe.getActiveRenderer()')).toBe(renderer);
        await page.locator('.xterm-screen').click();
        const contrast = async row => strongestContrast(page, await cellColors(page, row, 2, 12), await cellColor(page, row, 15, 3));

        await choose(page, 'theme', 'obsidian');
        await inTab(page, '(tab, vibe, term) => term.select(2, 1, 2 * term.cols + 18)');
        // Wait for the highlight itself. Unselected words already meet the contrast target.
        const highlight = rgb(await page.evaluate(() => window.CXL_THEMES.obsidian.selectionBackground));
        await expect.poll(async () => {
            const painted = await cellColor(page, 1, 15, 3);
            return Math.max(...painted.map((value, i) => Math.abs(value - highlight[i])));
        }).toBeLessThanOrEqual(2);
        expect(await contrast(1), 'selected dim text').toBeGreaterThanOrEqual(3.5);
        expect(await contrast(2), 'selected ANSI red').toBeGreaterThanOrEqual(3.5);
        expect(await contrast(3), 'selected Claude orange').toBeGreaterThanOrEqual(3.5);

        await inTab(page, '(tab, vibe, term) => term.clearSelection()');
        for (const [theme, least] of [['solarizedLight', 3], ['ayuLight', 2.8]]) {
            await choose(page, 'theme', theme);
            const paper = rgb(await page.evaluate(key => window.CXL_THEMES[key].background, theme));
            await expect.poll(() => cellColor(page, 4, 15, 3)).toEqual(paper);
            expect(await contrast(4), `${theme} dim ANSI 90`).toBeGreaterThanOrEqual(least);
        }
    });

    test(`${renderer}: a new cursor shape keeps the colors a program has set for itself`, async ({ page }) => {
        const { send } = await openTerminal(page, { cli: 'claude', renderer, saved: { viberails_terminal_theme: 'glacier' } });
        send('\x1b]4;1;rgb:12/34/56\x07\x1b[6;3H\x1b[41m        \x1b[0m');
        await expect.poll(() => cellColor(page, 5, 3, 6)).toEqual([0x12, 0x34, 0x56]);
        for (const shape of ['bar', 'underline', 'block']) await choose(page, 'cursor-shape', shape);
        await page.waitForTimeout(200);
        expect(await cellColor(page, 5, 3, 6)).toEqual([0x12, 0x34, 0x56]);
    });

    test(`${renderer}: Codex's cursor stays hidden while it streams, in any shape`, async ({ page }) => {
        await openTerminal(page, { cli: 'codex', renderer, saved: { viberails_terminal_theme: 'cochineal', viberails_terminal_cursorColor: '#81ef55' } });
        await page.locator('.xterm-screen').click();
        for (const shape of ['block', 'bar', 'underline']) {
            await choose(page, 'cursor-shape', shape);
            await expectCursor(page, '#81ef55').toBe(shape);
            // A Codex frame every 20 ms through the tab's own receive path. The timer lives in the page, so
            // a slow machine delays the frames and the 90 ms restore together.
            await inTab(page, `tab => {
                const frame = new TextEncoder().encode('\\x1b[?2026h\\x1b[0 q\\x1b[?2026l').buffer;
                window.codexFrames = setInterval(() => tab.socket.onmessage({ data: frame.slice(0) }), 20);
            }`);
            await page.waitForTimeout(150);
            for (let shot = 0; shot < 3; shot++) expect(await drawnShape(page, '#81ef55')).toBe('none');
            await page.evaluate(() => clearInterval(window.codexFrames));
            await expectCursor(page, '#81ef55').toBe(shape);
        }
    });
}

test('a theme chosen while a tab is hidden is there when the tab is shown, at the same size', async ({ page }) => {
    const { received } = await openTerminal(page, { cli: 'claude', tabCount: 2 });
    const manager = expression => page.evaluate(`window.app.terminalController.manager${expression}`);
    await expect.poll(() => manager(`.tabs.get('theme-fixture-1')?.instance.hasOpenSocket()`), { timeout: 15_000 }).toBe(true);
    const visit = async () => {
        received.length = 0;
        await manager(`.activateTab('theme-fixture-1')`);
        await page.waitForTimeout(400);
        const seen = await inTab(page, '(tab, vibe, term) => ({ grid: [term.cols, term.rows], text: vibe.getPlainText() })');
        return { ...seen, sent: [...received] };
    };
    const untouched = await visit();
    await manager(`.activateTab('theme-fixture-0')`);
    await page.waitForTimeout(400);
    // A hidden terminal's renderer is paused. Light and back is the change that rebuilds it.
    for (const theme of ['salar', 'altiplano']) await choose(page, 'theme', theme);
    await choose(page, 'cursor-color', CURSOR);
    expect(await visit()).toEqual(untouched);
    await inTab(page, 'tab => tab.focusInput()');
    await expectCursor(page).toBe('block');
});

test('no other CLI has its cursor hidden while it streams', async ({ page }) => {
    const { send } = await openTerminal(page, { cli: 'claude', saved: { viberails_terminal_theme: 'terracotta' } });
    await page.evaluate(() => {
        window.hiddenCount = 0;
        const host = document.querySelector('.vb-terminal-element');
        new MutationObserver(() => { if (host.classList.contains('vb-terminal-cursor-suppressed')) window.hiddenCount++; })
            .observe(host, { attributes: true, attributeFilter: ['class'] });
    });
    for (let frame = 0; frame < 12; frame++) {
        send(`\x1b[?2026h\x1b[4;1Hframe ${frame}\x1b[2;8H\x1b[?2026l`);
        await page.waitForTimeout(30);
    }
    expect(await page.evaluate(() => window.hiddenCount)).toBe(0);
});

test('the choice survives a dropped connection, a snapshot replay and a reload', async ({ page }) => {
    const { sockets } = await openTerminal(page, { cli: 'claude' });
    await openPanel(page);
    await page.getByRole('radio', { name: 'Glacier' }).check();
    await choose(page, 'cursor-shape', 'underline');
    await choose(page, 'cursor-color', '#ffba5c');
    const look = () => inTab(page, `(tab, vibe, term) => [term.options.theme.background, term.options.theme.cursor, term.options.cursorStyle]`);
    const chosen = await look();
    expect(chosen.slice(1)).toEqual(['#ffba5c', 'underline']);

    await sockets.at(-1).close({ code: 1011 });
    await expect.poll(() => sockets.length, { timeout: 15_000 }).toBeGreaterThan(1);
    await expect.poll(() => inTab(page, 'tab => tab.hasOpenSocket()')).toBe(true);
    expect(await look()).toEqual(chosen);

    await page.reload();
    await waitForConnectedTab(page);
    expect(await look()).toEqual(chosen);
    await openPanel(page);
    await expect(page.getByRole('radio', { name: 'Glacier' })).toBeChecked();
    await expect(page.locator('#terminal-settings-theme-active')).toHaveText('Glacier');
});

test('Default puts back exactly what an untouched terminal has', async ({ page }) => {
    await openTerminal(page);
    const options = () => inTab(page, `(tab, vibe, term) => Object.fromEntries(Object.keys(term.options)
        .filter(name => !['linkHandler', 'logger', 'documentOverride'].includes(name)).map(name => [name, term.options[name]]))`);
    const surround = () => page.locator('#terminal-container').evaluate(element => getComputedStyle(element).backgroundColor);
    const [untouched, untouchedSurround] = [await options(), await surround()];

    await openPanel(page);
    await page.getByRole('radio', { name: 'Salar' }).check();
    await choose(page, 'cursor-shape', 'bar');
    await choose(page, 'cursor-color', '#b195f7');
    expect(await surround()).toBe('rgb(250, 252, 253)');
    await expect(page.locator('[data-light-theme-note]')).toBeVisible();
    expect((await options()).minimumContrastRatio).toBe(4.5);

    await page.getByRole('radio', { name: 'Default' }).check();
    await choose(page, 'cursor-shape', 'block');
    await choose(page, 'cursor-color', '');
    expect(await options()).toEqual(untouched);
    expect(await surround()).toBe(untouchedSurround);
    await expect(page.locator('[data-light-theme-note]')).toBeHidden();
    expect(await page.evaluate(() => Object.keys(localStorage).filter(key => /_theme$|_cursor/.test(key)))).toEqual([]);
});

test('arrow keys walk the themes and restyle the terminal, and no key reaches the program', async ({ page }) => {
    const { received } = await openTerminal(page);
    await openPanel(page);
    const theme = name => page.getByRole('radio', { name });
    const background = () => inTab(page, '(tab, vibe, term) => term.options.theme.background');
    await theme('Default').focus();
    await page.keyboard.press('ArrowDown');
    await expect(theme('Focus Dark')).toBeChecked();
    await expect(theme('Focus Dark')).toBeFocused();
    expect(await background()).toBe('#0a0a0f');
    await page.keyboard.press('ArrowDown');
    await expect(theme('Obsidian')).toBeChecked();
    await page.keyboard.press('ArrowUp');
    await expect(theme('Focus Dark')).toBeChecked();
    expect(await background()).toBe('#0a0a0f');
    expect(received).toEqual([]);

    // The themes under a closed Classics are out of the way of the keyboard as well.
    await theme('Parchment, light').focus();
    await page.keyboard.press('ArrowDown');
    await expect(theme('Default')).toBeChecked();
});

test('a closed settings panel takes neither the focus nor a key', async ({ page }) => {
    const { received } = await openTerminal(page, { saved: { viberails_terminal_settingsSections: 'theme,cursor' } });
    // Every control in the panel, focused in turn, then the keys that would change a radio or a select.
    const reach = () => page.locator('.vb-terminal-settings-panel').evaluate(panel => [...panel.querySelectorAll('button, input, select, summary')]
        .filter(control => { control.focus(); return document.activeElement === control; }).length);
    const saved = () => page.evaluate(() => Object.keys(localStorage).filter(key => /_theme$|_cursor/.test(key)));
    expect(await reach()).toBe(0);
    await page.keyboard.press('ArrowDown');
    expect(await saved()).toEqual([]);

    await openPanel(page);
    expect(await reach()).toBeGreaterThan(30);
    await page.getByRole('radio', { name: 'Aurora' }).focus();
    await page.locator('#terminal-settings-close').click();
    await expect(page.locator('.xterm-helper-textarea')).toBeFocused();
    received.length = 0;
    expect(await reach()).toBe(0);
    expect(await saved()).toEqual([]);
    expect(received).toEqual([]);
});

test('a saved classic is shown as chosen, and a custom cursor color is kept', async ({ page }) => {
    await openTerminal(page, { saved: { viberails_terminal_theme: 'rosePine', viberails_terminal_cursorColor: '#12ab34', viberails_terminal_settingsSections: 'theme,cursor' } });
    await openPanel(page);
    await expect(page.getByRole('radio', { name: 'Rosé Pine' })).toBeChecked();
    await expect(page.getByRole('radio', { name: 'Rosé Pine' })).toBeVisible();
    await expect(page.getByLabel('Custom cursor color')).toHaveValue('#12ab34');
    await expect(page.locator('input[name="vb-terminal-cursor-color"]:checked')).toHaveCount(0);

    await page.getByLabel('Custom cursor color').fill('#3366ff');
    await expect.poll(() => page.evaluate(() => localStorage.getItem('viberails_terminal_cursorColor'))).toBe('#3366ff');
    await page.getByRole('radio', { name: 'Match the theme' }).check();
    expect(await inTab(page, '(tab, vibe, term) => term.options.theme.cursor')).toBe('#e0def4');
});

test('no theme name is cut off, and touch targets are at least 44px', async ({ page }) => {
    // Over CDP, not a second context: the full suite's context carries the sign-in.
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true });
    await openTerminal(page, { saved: { viberails_terminal_theme: 'nord', viberails_terminal_settingsSections: 'theme,cursor' } });
    expect(await page.evaluate(() => matchMedia('(hover: none) and (pointer: coarse)').matches)).toBe(true);
    await openPanel(page);
    const cut = await page.locator('.vb-theme-card-name').evaluateAll(names =>
        names.filter(name => name.scrollWidth > name.clientWidth).map(name => name.textContent));
    expect(cut).toEqual([]);
    const small = await page.locator('.vb-theme-card, .vb-cursor-shape, .vb-cursor-swatch, .vb-theme-classics > summary').evaluateAll(targets => targets
        .map(target => [target.textContent.trim() || target.title, target.getBoundingClientRect()])
        .filter(([, box]) => Math.min(box.width, box.height) < 44).map(([name]) => name));
    expect(small).toEqual([]);
});

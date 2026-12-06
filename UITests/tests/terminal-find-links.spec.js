const { test, expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');

// VB-767KV-466: terminal find and links, in the real app and the real xterm.js, with an
// intercepted WebSocket peer standing in for the PTY. Rules: terminal-find.js, terminal-links.js.
// - Find opens an in-pane bar (the browser prompt it used is ignored in a VS Code webview), and
//   Ctrl+G / Ctrl+F reach the program (Claude Code and Codex open an external editor on Ctrl+G).
// - An OSC 8 hyperlink opens on click with no native confirm() and shows its target on hover.
// Nothing here checks VS Code's own keybindings: the extension forwards keys to the workbench.

const LINK_TARGET = 'https://example.com/the-real-target';
const PLAIN_URL = 'https://example.com/plain';
const OUTPUT = [
    'first needle here',
    'hay and another needle',
    'the last needle',
    `\x1b]8;;${LINK_TARGET}\x07read the docs\x1b]8;;\x07 and ${PLAIN_URL} too`,
    ''
].join('\r\n');

function apiResponses(tab) {
    return {
        '/api/v1/context': { isInGit: true, rootPath: 'C:/terminal-fixture', launchDirectory: 'C:/terminal-fixture' },
        '/api/v1/settings': {},
        '/api/v1/environments': { environments: [] },
        '/api/v1/agents': { agents: [] },
        '/api/v1/sandboxes': { sandboxes: [] },
        '/api/v1/llm-picker/preferences': { items: [] },
        '/api/v1/terminal/tabs': { tabs: [tab], maxTabs: 8 },
        [`/api/v1/terminal/tabs/${tab.tabId}/status`]: tab
    };
}

async function routeTerminal(page, tab, received) {
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.routeWebSocket('**/api/v1/terminal/tabs/*/ws*', socket => {
        socket.onMessage(message => received.push(String(message)));
        socket.send(Buffer.from(OUTPUT));
    });
    const responses = apiResponses(tab);
    await page.route('**/api/v1/**', route =>
        route.fulfill({ json: responses[new URL(route.request().url()).pathname] || {} }));
}

async function recordOpenedLinksAndDialogs(page) {
    await page.addInitScript(() => {
        window.__openedLinks = [];
        window.open = (...args) => { window.__openedLinks.push(args); return null; };
    });
    const dialogs = [];
    page.on('dialog', dialog => {
        dialogs.push(dialog.type());
        dialog.dismiss().catch(() => {});
    });
    return dialogs;
}

async function waitForConnectedTab(page) {
    const activeTab = () => window.app?.terminalController?.manager?.getActiveTab()?.instance;
    await expect(page.locator('.xterm-helper-textarea')).toBeAttached();
    await expect.poll(() => page.evaluate(`(${activeTab})()?.hasOpenSocket()`)).toBe(true);
    await expect(page.locator('#loading-overlay')).toHaveClass(/\bd-none\b/);
    await expect.poll(() => page.evaluate(`(${activeTab})()._initialConnectActive`)).toBe(false);
    await expect.poll(() => page.evaluate(`(${activeTab})().vibeTerminal.getPlainText()`))
        .toContain('read the docs');
    await page.waitForTimeout(220);
}

async function openTerminal(page) {
    const received = [];
    const tab = { tabId: 'find-fixture', sessionId: 'fixture-session', cli: 'codex',
        hasActiveSession: true, workingDirectory: 'C:/terminal-fixture' };
    const dialogs = await recordOpenedLinksAndDialogs(page);
    await page.addInitScript(() => sessionStorage.setItem('viberails_tab', 'terminal-fixture'));
    await routeTerminal(page, tab, received);
    await page.goto('/');
    await waitForConnectedTab(page);
    await page.locator('.xterm-screen').click();
    // The click refocuses the terminal on a zero-delay timer (terminal-tab.js); let it run first,
    // as it always has by the time a person presses the next key.
    await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 0)));
    received.length = 0;
    return { received, dialogs };
}

const typed = received => received.filter(message => !message.startsWith('__resize__:'));
const findBar = page => page.getByRole('search', { name: 'Find in terminal' });
const findField = page => page.getByRole('textbox', { name: 'Find in terminal' });
const countText = page => findBar(page).locator('[data-find-count]');

// The centre of `text` on screen, from xterm's buffer and the screen element's size.
async function cellCentre(page, text) {
    const spot = await page.evaluate((needle) => {
        const term = window.app.terminalController.manager.getActiveTab().instance.vibeTerminal.terminal;
        const buffer = term.buffer.active;
        for (let row = 0; row < buffer.length; row++) {
            const col = buffer.getLine(row)?.translateToString(true).indexOf(needle) ?? -1;
            if (col >= 0) return { row: row - buffer.viewportY, col, cols: term.cols, rows: term.rows };
        }
        return null;
    }, text);
    expect(spot, `${text} is on screen`).not.toBeNull();
    const box = await page.locator('.xterm-screen').boundingBox();
    const cellWidth = box.width / spot.cols;
    const cellHeight = box.height / spot.rows;
    return { x: box.x + (spot.col + text.length / 2) * cellWidth, y: box.y + (spot.row + 0.5) * cellHeight };
}

test('Ctrl+G and Ctrl+F reach the program and open nothing', async ({ page }) => {
    const { received } = await openTerminal(page);
    await page.keyboard.press('Control+g');
    await page.keyboard.press('Control+f');
    await page.keyboard.type('x');
    await expect.poll(() => typed(received)).toEqual(['\x07', '\x06', 'x']);
    await expect(findBar(page)).toBeHidden();
});

test('Ctrl+Shift+F opens the find bar, which highlights, counts and steps through matches', async ({ page }) => {
    const { received } = await openTerminal(page);
    await page.keyboard.press('Control+Shift+F');
    await expect(findBar(page)).toBeVisible();
    await expect(findField(page)).toBeFocused();

    await page.keyboard.type('needle');
    await expect(countText(page)).toHaveText(/^[123] of 3$/);
    await expect(page.locator('.xterm-find-result-decoration')).not.toHaveCount(0);

    const first = Number((await countText(page).textContent()).split(' ')[0]);
    await page.keyboard.press('Enter');
    await expect(countText(page)).toHaveText(`${(first % 3) + 1} of 3`);
    await page.keyboard.press('Shift+Enter');
    await expect(countText(page)).toHaveText(`${first} of 3`);

    // Nothing typed into the bar reached the program.
    expect(typed(received)).toEqual([]);
});

test('Escape closes the find bar, clears the highlights and returns focus without sending a key', async ({ page }) => {
    const { received } = await openTerminal(page);
    await page.keyboard.press('Control+Shift+F');
    await page.keyboard.type('needle');
    await expect(countText(page)).toHaveText(/of 3$/);

    await page.keyboard.press('Escape');
    await expect(findBar(page)).toBeHidden();
    await expect(page.locator('.xterm-helper-textarea')).toBeFocused();
    await expect(page.locator('.xterm-find-result-decoration')).toHaveCount(0);
    expect(typed(received)).toEqual([]);
});

test('the toolbar Find button opens the bar and opening it never resizes the PTY', async ({ page }) => {
    const { received } = await openTerminal(page);
    await page.getByRole('button', { name: 'Find in terminal', exact: true }).click();
    await expect(findBar(page)).toBeVisible();
    await expect(findField(page)).toBeFocused();
    await page.keyboard.type('last');
    await expect(countText(page)).toHaveText('1 of 1');
    await page.waitForTimeout(400);
    expect(received.filter(message => message.startsWith('__resize__:'))).toEqual([]);
});

test('an OSC 8 link shows its target on hover and opens on click without a dialog', async ({ page }) => {
    const { dialogs } = await openTerminal(page);
    const link = await cellCentre(page, 'read the docs');
    await page.mouse.move(link.x, link.y);
    await expect(page.locator('.xterm').first()).toHaveAttribute('title', LINK_TARGET);
    await page.mouse.click(link.x, link.y);
    await expect.poll(() => page.evaluate(() => window.__openedLinks))
        .toEqual([[LINK_TARGET, '_blank', 'noopener,noreferrer']]);

    await page.mouse.move(5, 5);
    await expect(page.locator('.xterm').first()).not.toHaveAttribute('title', LINK_TARGET);
    expect(dialogs).toEqual([]);
});

test('a plain URL in the output opens through the same handler', async ({ page }) => {
    const { dialogs } = await openTerminal(page);
    const url = await cellCentre(page, PLAIN_URL);
    await page.mouse.move(url.x, url.y);
    await page.mouse.click(url.x, url.y);
    await expect.poll(() => page.evaluate(() => window.__openedLinks))
        .toEqual([[PLAIN_URL, '_blank', 'noopener,noreferrer']]);
    expect(dialogs).toEqual([]);
});

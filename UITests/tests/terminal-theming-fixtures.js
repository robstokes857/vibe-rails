const { expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');

// For terminal-theming.spec.js: the real terminal view over mocked routes, with an intercepted
// WebSocket as the PTY, and the drawn cursor read back from a screenshot.

const CURSOR = '#ff789d';
const PROMPT = '\x1b[2J\x1b[H\r\n  > fix the login test\x1b[2;8H\x1b[?25h';

function fixtureTabs(count, cli) {
    return Array.from({ length: count }, (_, index) => ({
        tabId: `theme-fixture-${index}`, sessionId: `fixture-session-${index}`,
        cli, hasActiveSession: true, workingDirectory: 'C:/terminal-fixture'
    }));
}

function apiResponses(tabs) {
    return {
        '/api/v1/context': { isInGit: true, rootPath: 'C:/terminal-fixture', launchDirectory: 'C:/terminal-fixture' },
        '/api/v1/settings': {},
        '/api/v1/environments': { environments: [] },
        '/api/v1/agents': { agents: [] },
        '/api/v1/sandboxes': { sandboxes: [] },
        '/api/v1/llm-picker/preferences': { items: [] },
        '/api/v1/terminal/tabs': { tabs, maxTabs: 8 },
        ...Object.fromEntries(tabs.map(tab => [`/api/v1/terminal/tabs/${tab.tabId}/status`, tab]))
    };
}

// Seeds localStorage once, so a reload shows what the page itself saved. Without its two canvas
// addons xterm.js draws with DOM nodes, its last fallback.
async function preparePage(page, saved, renderer) {
    await page.addInitScript(({ values, blocked }) => {
        sessionStorage.setItem('viberails_tab', 'terminal-fixture');
        if (!sessionStorage.getItem('seeded')) {
            sessionStorage.setItem('seeded', '1');
            for (const [key, value] of Object.entries(values)) localStorage.setItem(key, value);
        }
        for (const name of blocked) Object.defineProperty(window, name, { get: () => undefined, set: () => {} });
    }, {
        values: { viberails_terminal_webgl: String(renderer !== 'canvas'), ...saved },
        blocked: renderer === 'dom' ? ['WebglAddon', 'CanvasAddon'] : []
    });
}

async function routeTerminal(page, tabs, output) {
    const received = [];
    const sockets = [];
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.routeWebSocket('**/api/v1/terminal/tabs/*/ws*', socket => {
        sockets.push(socket);
        socket.onMessage(message => received.push(String(message)));
        socket.send(Buffer.from(output));
    });
    const responses = apiResponses(tabs);
    await page.route('**/api/v1/**', route =>
        route.fulfill({ json: responses[new URL(route.request().url()).pathname] || {} }));
    return { received, sockets, send: text => sockets.at(-1).send(Buffer.from(text)) };
}

/** Runs `body(tab, vibe, term, argument)`, given as source text, in the page against the active tab. */
const inTab = (page, body, argument) => page.evaluate(`((argument) => {
    const tab = window.app.terminalController.manager.getActiveTab().instance;
    return (${body})(tab, tab.vibeTerminal, tab.vibeTerminal.terminal, argument);
})(${JSON.stringify(argument ?? null)})`);

async function waitForConnectedTab(page) {
    await expect(page.locator('.xterm-helper-textarea').first()).toBeAttached();
    await expect.poll(() => page.evaluate(() =>
        window.app?.terminalController?.manager?.getActiveTab()?.instance?.hasOpenSocket())).toBe(true);
    await expect(page.locator('#loading-overlay')).toHaveClass(/\bd-none\b/);
    await expect.poll(() => inTab(page, 'tab => tab._initialConnectActive')).toBe(false);
    await page.waitForTimeout(220);
}

async function openTerminal(page, { cli = 'codex', output = PROMPT, saved = {}, renderer = 'webgl', tabCount = 1, consoleHost } = {}) {
    await preparePage(page, saved, renderer);
    const tabs = fixtureTabs(tabCount, cli).map(tab => ({ ...tab, consoleHost }));
    const peer = await routeTerminal(page, tabs, output);
    await page.goto('/');
    await waitForConnectedTab(page);
    peer.received.length = 0;
    return peer;
}

const openPanel = page => page.locator('#terminal-settings-btn').click();
const choose = (page, group, value) =>
    page.locator(`input[name="vb-terminal-${group}"][value="${value}"]`).evaluate(input => input.click());

/** Where the cursor's row is on the page, and the size of one cell. */
async function cursorRow(page) {
    const screen = await page.locator('.xterm-screen:visible').boundingBox();
    const [cols, rows, row] = await inTab(page, '(tab, vibe, term) => [term.cols, term.rows, term.buffer.active.cursorY]');
    const cellHeight = screen.height / rows;
    const clip = { x: screen.x, y: Math.round(screen.y + row * cellHeight), width: 220, height: Math.ceil(cellHeight) };
    return { clip, cellHeight, cellWidth: screen.width / cols };
}

const rgb = hex => [1, 3, 5].map(at => parseInt(hex.slice(at, at + 2), 16));
/** Decodes a PNG in the page and lists the [x, y] of every pixel close to `color`. */
const pixelsNear = (page, png, color) => page.evaluate(async ([image, wanted]) => {
    const bitmap = await createImageBitmap(await (await fetch(`data:image/png;base64,${image}`)).blob());
    const context = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
    context.drawImage(bitmap, 0, 0);
    const { data } = context.getImageData(0, 0, bitmap.width, bitmap.height);
    const near = [];
    for (let pixel = 0; pixel < data.length / 4; pixel++) {
        const distance = wanted.reduce((sum, channel, index) => sum + Math.abs(data[pixel * 4 + index] - channel), 0);
        if (distance <= 24) near.push([pixel % bitmap.width, Math.floor(pixel / bitmap.width)]);
    }
    return near;
}, [png.toString('base64'), rgb(color)]);

/** Every color painted in a run of cells, as [r, g, b], the commonest first. */
async function cellColors(page, row, col, cells = 1) {
    const screen = await page.locator('.xterm-screen:visible').boundingBox();
    const [cols, rows] = await inTab(page, '(tab, vibe, term) => [term.cols, term.rows]');
    const [width, height] = [screen.width / cols, screen.height / rows];
    // Two pixels in from every edge: neighbours and the row's own rounding stay out.
    const png = await page.screenshot({ clip: { x: screen.x + col * width + 2, y: screen.y + row * height + 2, width: cells * width - 4, height: height - 4 } });
    return page.evaluate(async image => {
        const bitmap = await createImageBitmap(await (await fetch(`data:image/png;base64,${image}`)).blob());
        const context = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
        context.drawImage(bitmap, 0, 0);
        const { data } = context.getImageData(0, 0, bitmap.width, bitmap.height);
        const seen = new Map();
        for (let at = 0; at < data.length; at += 4) {
            const color = data.slice(at, at + 3).join();
            seen.set(color, (seen.get(color) || 0) + 1);
        }
        return [...seen].sort((a, b) => b[1] - a[1]).map(([color]) => color.split(',').map(Number));
    }, png.toString('base64'));
}

const cellColor = async (page, ...cells) => (await cellColors(page, ...cells))[0];

/** The highest contrast any of `colors` has with `against`: for a word, that of its strokes. */
const strongestContrast = (page, colors, against) => page.evaluate(async ([list, other]) => {
    const { contrastRatio } = await import('/js/modules/terminal-colors.js');
    return Math.max(...list.map(color => contrastRatio(color, other)));
}, [colors, against]);

const extent = values => Math.max(...values) - Math.min(...values) + 1;

/** What is drawn in `color` on the cursor's row: 'block', 'bar', 'underline', 'none' or an odd size. */
async function drawnShape(page, color = CURSOR) {
    const { clip, cellWidth, cellHeight } = await cursorRow(page);
    const pixels = await pixelsNear(page, await page.screenshot({ clip }), color);
    if (!pixels.length) return 'none';
    const width = extent(pixels.map(([x]) => x));
    const height = extent(pixels.map(([, y]) => y));
    const [fullWidth, fullHeight] = [width >= cellWidth - 2, height >= cellHeight - 3];
    if (fullWidth && fullHeight) return 'block';
    if (width <= 3 && fullHeight) return 'bar';
    return height <= 2 && fullWidth ? 'underline' : `odd ${width}x${height}`;
}

const expectCursor = (page, color) => expect.poll(() => drawnShape(page, color));

module.exports = { CURSOR, cellColor, cellColors, choose, drawnShape, expectCursor, inTab, openPanel, openTerminal, rgb, strongestContrast, waitForConnectedTab };

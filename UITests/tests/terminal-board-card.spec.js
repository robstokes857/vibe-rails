const { test, expect } = require('@playwright/test');

// Real frontend and xterm with read-only HTTP/WebSocket fixtures; no CLI, snapshots or database.
async function openTerminal(page, cli = 'codex', boardCard = null) {
    const tab = { tabId: 'ordinary', sessionId: 'ordinary-session', cli, hasActiveSession: true,
        workingDirectory: 'C:/fixture', createdUTC: '2026-10-19T06:00:00Z', boardCard };
    const tabs = new Map([[tab.tabId, tab]]);
    const connections = [];
    await page.addInitScript(() => {
        sessionStorage.setItem('viberails_tab', 'story-fixture');
        sessionStorage.setItem('viberails_terminal_active_tab_id', 'ordinary');
    });
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.routeWebSocket('**/api/v1/terminal/tabs/*/ws*', socket => {
        connections.push(new URL(socket.url()).pathname.split('/')[5]);
        socket.send(Buffer.from('Discussion output stays in this terminal.\r\n'));
    });
    await page.route('**/api/v1/**', route => {
        const path = new URL(route.request().url()).pathname;
        if (path === '/api/v1/terminal/tabs/ordinary/status')
            return route.fulfill({ json: tab });
        const responses = {
            '/api/v1/context': { isInGit: true, rootPath: 'C:/fixture', launchDirectory: 'C:/fixture' },
            '/api/v1/settings': {}, '/api/v1/environments': { environments: [] },
            '/api/v1/agents': { agents: [] }, '/api/v1/sandboxes': { sandboxes: [] },
            '/api/v1/llm-picker/preferences': { items: [] },
            '/api/v1/terminal/tabs': { tabs: [...tabs.values()], maxTabs: 100 }
        };
        return route.fulfill({ json: responses[path] || {} });
    });
    await page.goto('/');
    await expect.poll(() => page.evaluate(() =>
        window.app?.terminalController?.manager?.getActiveTab()?.instance?.hasOpenSocket()
    )).toBe(true);
    await expect.poll(() => page.evaluate(() =>
        window.app.terminalController.manager.getActiveTab().instance._initialConnectActive
    )).toBe(false);
    return { tabs, connections };
}

for (const [width, legacy] of [[1280, false], [390, true]]) {
    test(`Board tab shows generated titles and preserves manual renames at ${width}px`, async ({ page }, testInfo) => {
        await page.setViewportSize({ width, height: 850 });
        const card = { id: 'story', key: 'VB-ABCDE-17', displayId: 'VIBE-17', title: 'Investigate the queue' };
        const label = 'VIBE-17 · Investigate the queue';
        await page.addInitScript(({ label, legacy }) => {
            const key = 'viberails_terminal_tab_meta_ordinary';
            if (!sessionStorage.getItem(key)) sessionStorage.setItem(key, JSON.stringify({
                label, taskKey: 'board-card:story:chat', customLabel: true,
                ...(legacy ? {} : { labelSource: 'launch' })
            }));
        }, { label, legacy });
        const fixture = await openTerminal(page, 'codex', card);
        const tabLabel = page.locator('#vb-terminal-tab-list [data-tab-id="ordinary"] .vb-terminal-tab-label');
        await expect(tabLabel).toHaveText(label);
        const connections = fixture.connections.length;
        let generatedTitle = 'Diagnose queue acknowledgement delays';
        await page.route('**/api/v1/chatHistory**', route => route.fulfill({ json: { items: [{
            id: 'ordinary-session', cli: 'codex', sessionDisplayName: generatedTitle,
            sessionTitleGenerated: true, workingDirectory: 'C:/fixture'
        }] } }));
        await page.evaluate(() => window.app.terminalController.manager.historySidebar.refresh());
        await expect(tabLabel).toHaveText(generatedTitle);
        generatedTitle = 'Fix queue acknowledgements';
        await page.evaluate(() => window.app.terminalController.manager.historySidebar.refresh());
        await expect(tabLabel).toHaveText(generatedTitle);
        expect(fixture.connections).toHaveLength(connections);
        await page.screenshot({ path: testInfo.outputPath(`generated-board-title-${width}.png`) });

        // Even the exact Board label is now a deliberate manual name.
        await tabLabel.dblclick();
        await page.getByRole('textbox', { name: 'Tab name' }).fill(label);
        await page.getByRole('textbox', { name: 'Tab name' }).press('Enter');
        await page.reload();
        await expect(tabLabel).toHaveText(label);
        // The saved label can paint before the terminal history sidebar mounts.
        await page.waitForFunction(() => !!window.app?.terminalController?.manager?.historySidebar);
        generatedTitle = 'Review queue recovery';
        await page.evaluate(() => window.app.terminalController.manager.historySidebar.refresh());
        await expect.poll(() => page.evaluate(() =>
            window.app.terminalController.manager.historySidebar.allItems[0]?.sessionDisplayName
        )).toBe(generatedTitle);
        await expect(tabLabel).toHaveText(label);
    });
}

for (const [cli, logo] of [['claude', 'claude-color.svg'], ['codex', 'openai.svg']]) {
    test(`restored ${cli} terminal uses its provider icon without a saved picker`, async ({ page }) => {
        await openTerminal(page, cli);
        const tab = page.locator('#vb-terminal-tab-list [data-tab-id="ordinary"]');
        await expect(tab.locator('img.vb-tab-brand-logo')).toHaveAttribute('src', new RegExp(logo.replace('.', '\\.')));
        await expect(tab.locator('.vb-tab-brand-fallback')).toHaveCount(0);
    });
}

for (const width of [1280, 390]) {
    test(`terminal story overlay preserves the terminal and links open chats in the footer at ${width}px`, async ({ page }, testInfo) => {
        await page.setViewportSize({ width, height: 850 });
        const fixture = await openTerminal(page);
        const column = { id: 'ready', boardId: 'board', name: 'Ready', position: 0 };
        const card = { id: 'story', key: 'VB-ABCDE-164', displayId: 'VIBE-164', boardId: 'board', columnId: 'ready',
            title: 'Performance and memory review', description: 'Discuss the optimization list.',
            type: 'task', assignee: 'base:codex', workflowMode: 'manual', attachments: [], comments: [], commits: [],
            sessions: [
                { id: 'ordinary-session', tabId: 'ordinary', cli: 'codex', origin: 'chat', active: true,
                    selection: 'base:codex', displayName: 'Performance discussion', createdAt: '2026-10-19T06:00:00Z' },
                { id: 'other-session', tabId: 'other', cli: 'claude', origin: 'chat', active: true,
                    displayName: 'Second discussion', createdAt: '2026-10-19T06:00:00Z' },
                { id: 'automation-session', tabId: 'automation-1', cli: 'shell', isAutomation: true, active: true,
                    displayName: 'Lane automation', createdAt: '2026-10-19T06:00:00Z' },
                { id: 'ended-session', cli: 'codex', active: false, displayName: 'Previous discussion' },
                { id: 'no-tab', cli: 'codex', origin: 'chat', active: true, displayName: 'Another root' }
            ] };
        fixture.tabs.get('ordinary').boardCard = card;
        const writes = [];
        await page.route('**/api/v1/board/**', route => {
            const path = new URL(route.request().url()).pathname;
            if (path === '/api/v1/board/boards') return route.fulfill({ json: { boards: [
                { id: 'default-board', name: 'Default board', position: 0, columns: [] },
                { id: 'board', name: 'VibeRails', position: 1, columns: [column] }
            ] } });
            if (path === '/api/v1/board/columns') return route.fulfill({ json: { columns: [column] } });
            if (path === '/api/v1/board/cards') return route.fulfill({ json: { cards: [card] } });
            if (path === '/api/v1/board/cards/story') {
                if (route.request().method() === 'PUT') {
                    const patch = route.request().postDataJSON();
                    writes.push(patch);
                    Object.assign(card, patch);
                }
                return route.fulfill({ json: card });
            }
            return route.fulfill({ json: {} });
        });
        await page.evaluate(async () => {
            window.overlayTerminal = window.app.terminalController.manager;
            await overlayTerminal.refreshAutomationTabs();
        });
        const storyLink = page.locator('#terminal-card-link-btn');
        await expect(storyLink).toHaveText('VIBE-164');
        await storyLink.click();
        const editor = page.locator('[data-board-card-editor]');
        await expect(editor).toBeVisible();
        await expect(editor).toHaveCSS('display', 'flex');
        const boardLink = page.getByRole('button', { name: 'Open on Board', exact: true });
        await expect(boardLink).toBeVisible();
        await expect(editor.locator('#board-card-lane')).toHaveValue('ready');
        await expect(page.locator('#app-content [data-view="board"]')).toHaveCount(0);
        await expect(editor.locator('[data-board-start-work]')).toHaveText('Start work');
        const footer = editor.locator('[data-board-open-terminals]');
        await expect(footer.locator('button')).toHaveCount(2);
        await expect(footer).toContainText('Codex');
        await expect(footer).toContainText('Claude');
        await expect(footer.locator('[data-board-focus-terminal="automation-session"]')).toHaveCount(0);
        await page.getByRole('button', { name: 'Close dialog', exact: true }).click();
        await expect(editor).toHaveCount(0);
        expect(await page.evaluate(() => window.app.terminalController.manager === overlayTerminal)).toBe(true);
        await storyLink.click();
        await expect(editor).toBeVisible();
        await editor.locator('#board-card-title').fill('My draft title');
        card.sessions[1].active = false;
        await page.evaluate(() => window.app.boardController.refreshSessionActivity());
        await expect(footer.locator('button')).toHaveCount(1);
        await expect(editor.locator('#board-card-title')).toHaveValue('My draft title');
        await boardLink.click();
        await expect(editor.locator('#board-card-title')).toHaveValue('My draft title');
        await expect(page.getByText('Save your changes and post or clear any draft comment before opening the Board.', { exact: true })).toBeVisible();
        await page.locator('.notAToastclsBtn').click();
        await expect(page.locator('.notAToastclsBtn')).toHaveCount(0);
        expect(await page.evaluate(() => window.app.currentView)).toBe('terminal-focus');
        expect(writes).toEqual([]);
        await editor.locator('[data-board-composer="comment"] [data-board-composer-input]').fill('Unposted comment');
        await editor.locator('#board-card-title').fill(card.title);
        await boardLink.click();
        await expect(editor.locator('[data-board-composer="comment"] [data-board-composer-input]')).toHaveValue('Unposted comment');
        expect(await page.evaluate(() => window.app.currentView)).toBe('terminal-focus');
        await page.locator('.notAToastclsBtn').click();
        await expect(page.locator('.notAToastclsBtn')).toHaveCount(0);
        await editor.locator('[data-board-composer="comment"] [data-board-composer-input]').fill('');
        await editor.locator('#board-card-title').fill('My draft title');
        const actions = await editor.locator('.board-editor-actions').boundingBox();
        expect(actions.y + actions.height).toBeLessThanOrEqual(850);
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        await page.screenshot({ path: testInfo.outputPath(`terminal-story-overlay-${width}.png`) });
        await editor.locator('[data-board-save-card]').click();
        await expect(editor).toHaveCount(0);
        expect(writes).toEqual([{ title: 'My draft title' }]);
        await storyLink.click();
        await footer.getByRole('button', { name: 'Open terminal Performance discussion', exact: true }).focus();
        await page.keyboard.press('Enter');
        await expect(editor).toHaveCount(0);
        expect(await page.evaluate(() => ({ same: window.app.terminalController.manager === overlayTerminal,
            view: window.app.currentView, tab: overlayTerminal.activeTabId,
            listeners: window.app.boardController._activityDisposers.length })))
            .toEqual({ same: true, view: 'terminal-focus', tab: 'ordinary', listeners: 0 });
        expect(fixture.connections).toEqual(['ordinary']);

        await storyLink.click();
        await boardLink.focus();
        await page.keyboard.press('Enter');
        await expect(editor).toHaveCount(0);
        await expect(page.locator('#app-content [data-view="board"]')).toBeVisible();
        await expect(page.locator('[data-board-select]')).toHaveValue('board');
        await expect(page.locator('.board-card[data-card-id="story"]')).toBeVisible();
        expect(await page.evaluate(() => window.app.navigationStack.at(-1).data)).toEqual({});
        await page.locator('.board-card[data-card-id="story"]').click();
        await expect(editor).toBeVisible();
        await expect(boardLink).toHaveCount(0);
    });
}

// VIBE-351: two live tabs. Like the server, a second viewer of a tab takes it over from the first,
// so any socket a navigation leaves open raises a "taken over" warning when Terminals reconnects.
async function openLiveTabs(page, { renderer = 'webgl' } = {}) {
    const column = { id: 'ready', boardId: 'board', name: 'Ready', position: 0 };
    const card = { id: 'story', key: 'SCRI-3KGRF-1', displayId: 'SCRI-1', boardId: 'board', columnId: 'ready',
        title: 'Split the project', description: '', type: 'task', assignee: 'base:claude', workflowMode: 'manual',
        attachments: [], comments: [], commits: [], sessions: [] };
    const tabs = new Map(['one', 'two'].map((tabId, index) => [tabId, { tabId, sessionId: `${tabId}-session`, cli: 'claude',
        hasActiveSession: true, workingDirectory: 'C:/fixture', createdUTC: `2026-11-19T0${index}:00:00Z`,
        boardCard: index === 0 ? card : null }]));
    const viewers = new Map();
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
    await page.addInitScript(useWebgl => {
        sessionStorage.setItem('viberails_tab', 'story-fixture');
        sessionStorage.setItem('viberails_terminal_active_tab_id', 'one');
        localStorage.setItem('viberails_terminal_webgl', String(useWebgl));
    }, renderer === 'webgl');
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.routeWebSocket('**/api/v1/terminal/tabs/*/ws*', socket => {
        const tabId = new URL(socket.url()).pathname.split('/')[5];
        const viewer = { socket, open: true };
        socket.onClose(() => { viewer.open = false; });
        const previous = viewers.get(tabId)?.at(-1);
        if (previous?.open) previous.socket.close({ code: 1000, reason: 'Session taken over' });
        viewers.set(tabId, [...(viewers.get(tabId) || []), viewer]);
        socket.send(Buffer.from(`Output of ${tabId}\r\n`));
    });
    await page.route('**/api/v1/**', route => {
        const path = new URL(route.request().url()).pathname;
        const status = path.match(/^\/api\/v1\/terminal\/tabs\/([^/]+)\/status$/);
        if (status) return route.fulfill({ json: tabs.get(status[1]) || {} });
        const responses = {
            '/api/v1/context': { isInGit: true, rootPath: 'C:/fixture', launchDirectory: 'C:/fixture' },
            '/api/v1/settings': {}, '/api/v1/environments': { environments: [] },
            '/api/v1/agents': { agents: [] }, '/api/v1/sandboxes': { sandboxes: [] },
            '/api/v1/llm-picker/preferences': { items: [] },
            '/api/v1/terminal/tabs': { tabs: [...tabs.values()], maxTabs: 100 },
            '/api/v1/board/boards': { boards: [{ id: 'board', name: 'scripts', position: 0, columns: [column] }] },
            '/api/v1/board/columns': { columns: [column] },
            '/api/v1/board/cards': { cards: [card] },
            '/api/v1/board/cards/story': card
        };
        return route.fulfill({ json: responses[path] || {} });
    });
    await page.goto('/');
    const openViewers = () => [...viewers].filter(([, list]) => list.some(viewer => viewer.open)).map(([tabId]) => tabId);
    // The active tab connects first; the background pass then reconnects the other one.
    await expect.poll(openViewers).toEqual(['one', 'two']);
    await expect.poll(() => page.evaluate(() => window.app.terminalController.manager.getActiveTab()
        .instance.vibeTerminal._activeRenderer)).toBe(renderer);
    return { errors, openViewers, takeover: page.getByText(/taken over/i) };
}

test('Open on Board with the Canvas renderer closes every terminal and mounts the Board', async ({ page }) => {
    const fixture = await openLiveTabs(page, { renderer: 'canvas' });
    await page.locator('#terminal-card-link-btn').click();
    await page.getByRole('button', { name: 'Open on Board', exact: true }).click();
    await expect(page.locator('#app-content [data-view="board"]')).toBeVisible();
    await expect(page.locator('#app-content [data-view="terminal-focus"]')).toHaveCount(0);
    await expect.poll(fixture.openViewers).toEqual([]);

    await page.locator('.app-subnav-link[data-view="terminal-focus"]').click();
    await expect.poll(fixture.openViewers).toEqual(['one', 'two']);
    await expect(fixture.takeover).toHaveCount(0);
    expect(fixture.errors).toEqual([]);
});

test('a tab whose xterm fails to dispose does not keep the other terminals connected', async ({ page }) => {
    const fixture = await openLiveTabs(page);
    await page.evaluate(() => {
        const xterm = window.app.terminalController.manager.getActiveTab().instance.vibeTerminal._terminal;
        const dispose = xterm.dispose.bind(xterm);
        xterm.dispose = () => { dispose(); throw new Error('renderer dispose failed'); };
    });
    await page.locator('.app-subnav-link[data-view="board"]').click();
    await expect(page.locator('#app-content [data-view="board"]')).toBeVisible();
    await expect.poll(fixture.openViewers).toEqual([]);
    expect(fixture.errors).toEqual([expect.stringContaining('[TerminalTeardown] Tab one did not dispose cleanly')]);

    await page.locator('.app-subnav-link[data-view="terminal-focus"]').click();
    await expect.poll(fixture.openViewers).toEqual(['one', 'two']);
    await expect(fixture.takeover).toHaveCount(0);
});


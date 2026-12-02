const { test, expect } = require('@playwright/test');

async function fixture(page) {
    const setupRequests = [];
    await page.addInitScript(() => sessionStorage.setItem('viberails_tab', 'mcp-setup-fixture'));
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.route('**/api/v1/**', route => {
        const path = new URL(route.request().url()).pathname;
        if (path === '/api/v1/mcp/status') setupRequests.push(path);
        const payloads = {
            '/api/v1/context': { isInGit: true, rootPath: 'C:/customer/project', launchDirectory: 'C:/customer/project' },
            '/api/v1/settings': { mcpEnabled: true },
            '/api/v1/setup/status': { tools: [{ id: 'codex', name: 'Codex', group: 'agent', state: 'ready', methods: [] }] },
            '/api/v1/environments': { environments: [] },
            '/api/v1/mcp/tools': []
        };
        return route.fulfill({ json: payloads[path] || {} });
    });
    await page.goto('/?view=mcp', { waitUntil: 'domcontentloaded' });
    return setupRequests;
}

test('browser has one install action, no instructions or machine-specific configuration', async ({ page }) => {
    const setupRequests = await fixture(page);
    const link = page.getByRole('link', { name: 'Add to VS Code', exact: true });
    await expect(link).toHaveAttribute('href', 'vscode:extension/viberails.vscode-viberails');
    await link.evaluate(element => element.addEventListener('click', event => {
        event.preventDefault();
        window.installDestination = element.href;
    }, { once: true }));
    await link.click();
    expect(await page.evaluate(() => window.installDestination)).toBe('vscode:extension/viberails.vscode-viberails');
    const view = page.locator('.mcp-view');
    await expect(view.locator('[data-mcp-setup], #mcp-client-json')).toHaveCount(0);
    await expect(view).not.toContainText('Manual Copilot configuration');
    await expect(view).not.toContainText('C:/customer/project');
    await expect(view).not.toContainText('TokenSaver');
    expect(setupRequests).toEqual([]);
    await page.screenshot({ path: 'test-results/mcp-setup-desktop.png', fullPage: true });
    for (const width of [390, 320]) {
        await page.setViewportSize({ width, height: 844 });
        await expect(link).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
        expect((await link.boundingBox()).height).toBeGreaterThanOrEqual(44);
    }
    await page.screenshot({ path: 'test-results/mcp-setup-mobile.png', fullPage: true });
});

test('embedded action opens Chat directly without a setup panel', async ({ page }) => {
    await page.addInitScript(() => { window.__viberails_openMcpChat__ = () => { window.openedMcpChat = (window.openedMcpChat || 0) + 1; }; });
    const setupRequests = await fixture(page);
    await page.getByRole('link', { name: 'Open VS Code Chat', exact: true }).click();
    expect(await page.evaluate(() => window.openedMcpChat)).toBe(1);
    await expect(page.locator('[data-mcp-setup]')).toHaveCount(0);
    expect(setupRequests).toEqual([]);
});

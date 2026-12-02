const { test, expect } = require('@playwright/test');

const setup = { command: 'C:/Program Files/VibeRails/vb.exe', args: ['mcp'], projectPath: 'C:/projects/one & two' };

async function fixture(page, status = () => ({ clientSetup: setup })) {
    await page.addInitScript(() => {
        sessionStorage.setItem('viberails_tab', 'mcp-setup-fixture');
        Object.defineProperty(navigator, 'clipboard', { value: { writeText: async text => { window.copiedSetup = text; } } });
    });
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.route('**/api/v1/**', route => {
        const path = new URL(route.request().url()).pathname;
        if (path === '/api/v1/mcp/status') return route.fulfill({ json: status() });
        const payloads = {
            '/api/v1/context': { isInGit: true, rootPath: setup.projectPath, launchDirectory: setup.projectPath },
            '/api/v1/settings': { mcpEnabled: true },
            '/api/v1/environments': { environments: [] },
            '/api/v1/mcp/tools': []
        };
        return route.fulfill({ json: payloads[path] || {} });
    });
    await page.goto('/?view=mcp', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: 'Connect to VS Code', exact: true }).click();
}

test('browser setup shows a reviewed install link and copies native Copilot config', async ({ page }) => {
    await fixture(page);
    const panel = page.getByRole('region', { name: 'Connect VibeRails to VS Code' });
    await expect(panel.getByRole('status')).toContainText(setup.projectPath);
    const link = panel.getByRole('link', { name: 'Add to VS Code', exact: true });
    const href = await link.getAttribute('href');
    const installed = JSON.parse(decodeURIComponent(href.split('?')[1]));
    expect(installed.command).toBe(setup.command);
    expect(installed.cwd).toBe(setup.projectPath);
    expect(installed.args).toEqual(['mcp']);
    await panel.getByText('Manual Copilot configuration', { exact: true }).click();
    await panel.getByRole('button', { name: 'Copy configuration' }).click();
    expect(JSON.parse(await page.evaluate(() => window.copiedSetup)).mcpServers['viberails-mcp'].cwd).toBe(setup.projectPath);
    await expect(panel.getByRole('status')).toContainText('Configuration copied');
    await page.screenshot({ path: 'test-results/mcp-setup-desktop.png', fullPage: true });
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(link).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await page.screenshot({ path: 'test-results/mcp-setup-mobile.png', fullPage: true });
    await page.getByRole('button', { name: 'Connect to VS Code', exact: true }).click();
    await expect(panel).toBeHidden();
});

test('embedded setup opens fixed VS Code controls and remains useful without an install', async ({ page }) => {
    await page.addInitScript(() => { window.__viberails_openMcpServers__ = () => { window.openedMcp = true; }; });
    await fixture(page, () => ({ clientSetup: { command: null, args: [], projectPath: setup.projectPath, error: 'Install standalone VibeRails for manual setup.' } }));
    const open = page.getByRole('button', { name: 'Open MCP servers', exact: true });
    await expect(open).toBeVisible();
    await open.click();
    expect(await page.evaluate(() => window.openedMcp)).toBe(true);
    await expect(page.getByRole('link', { name: 'Add to VS Code', exact: true })).toBeHidden();
    await expect(page.locator('[data-mcp-setup-status]')).toContainText('Install standalone');
});

test('setup failure is literal text and retry clears the unavailable state', async ({ page }) => {
    let attempt = 0;
    await fixture(page, () => ++attempt === 1
        ? { clientSetup: { error: '<img src=x onerror=alert(1)> unavailable' } }
        : { clientSetup: setup });
    await expect(page.locator('[data-mcp-setup-status]')).toHaveText('<img src=x onerror=alert(1)> unavailable');
    await expect(page.locator('[data-mcp-setup-status] img')).toHaveCount(0);
    await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await expect(page.getByRole('link', { name: 'Add to VS Code', exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Retry', exact: true })).toBeHidden();
});

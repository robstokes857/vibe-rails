const { test, expect } = require('@playwright/test');

// Even a cached response advertising the bundled host must leave the setting retired.

async function openSettings(page, initial) {
    await page.addInitScript(() => sessionStorage.setItem('viberails_tab', 'console-host-fixture'));
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    let settings = { apiKey: '', computerName: '', mcpEnabled: true, ...initial };
    const saves = [];
    await page.route('**/api/v1/**', async route => {
        const request = route.request();
        const path = new URL(request.url()).pathname;
        if (path === '/api/v1/settings') {
            if (request.method() === 'POST') {
                saves.push(request.postDataJSON());
                settings = { ...settings, ...saves.at(-1) };
            }
            return route.fulfill({ json: settings });
        }
        const payloads = {
            '/api/v1/context': { isInGit: false, rootPath: 'C:/fixture', launchDirectory: 'C:/fixture' },
            '/api/v1/settings/pin/status': { isSet: false },
            '/api/v1/settings/remote-link': { status: 'idle' },
            '/api/v1/environments': { environments: [] },
            '/api/v1/llm-picker/preferences': { items: [] }
        };
        return route.fulfill({ json: payloads[path] || {} });
    });
    await page.goto('/?view=settings', { waitUntil: 'domcontentloaded' });
    const root = page.locator('#app-content [data-view="settings"]');
    await expect(root.locator('#settings-save-button')).toBeVisible();
    return { root, saves };
}

for (const width of [1280, 390]) {
    test(`App settings omits the console host choice when loading and saving at ${width}px`, async ({ page }) => {
        await page.setViewportSize({ width, height: 900 });
        const { root, saves } = await openSettings(page, {
            bundledConsoleHostAvailable: true, builtInConsoleHost: false, modernConsoleHost: true
        });
        await expect(root.locator('[id*="console-host"]')).toHaveCount(0);
        await expect(root.getByText(/console host/i)).toHaveCount(0);
        const save = root.locator('#settings-save-button');
        await expect(save).toBeDisabled();
        await root.locator('#setting-computer-name').fill('Fixture');
        await expect(save).toBeEnabled();
        await save.click();
        await expect(root.locator('#settings-save-state')).toHaveText('All changes saved');
        expect(saves).toHaveLength(1);
        expect(saves[0].computerName).toBe('Fixture');
        expect(saves[0]).not.toHaveProperty('builtInConsoleHost');
        expect(saves[0]).not.toHaveProperty('modernConsoleHost');
        await expect(root.getByText(/console host/i)).toHaveCount(0);
    });
}

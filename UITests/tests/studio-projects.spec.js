// Studio's renderer is the normal dashboard. Stand in for the preload bridge and backend only.
const { test, expect } = process.env.VIBERAILS_HEADERS_STATIC === '1'
    ? require('@playwright/test') : require('./fixtures');

async function start(page, { firstRun = false, failOpen = false, recent, context } = {}) {
    const creates = [], browserOpens = [];
    await page.addInitScript(({ firstRun, failOpen }) => {
        sessionStorage.setItem('viberails_tab', 'studio-fixture');
        window.__viberails_firstRun__ = firstRun;
        window.openedProjects = [];
        window.closeRequests = [];
        window.__viberails_closeProject__ = () => window.closeRequests.push('studio');
        window.close = () => window.closeRequests.push('browser');
        window.__viberails_openProject__ = async path => {
            window.openedProjects.push(path);
            return failOpen && window.openedProjects.length === 1 ? 'Could not open this project. Try again.' : null;
        };
    }, { firstRun, failOpen });
    await page.routeWebSocket('**/api/v1/**', () => {});
    await page.route('https://fonts.googleapis.com/**', route => route.abort());
    await page.route('**/api/v1/**', async route => {
        const endpoint = new URL(route.request().url()).pathname;
        if (endpoint === '/api/v1/projects/recent') {
            await recent;
            return route.fulfill({ json: { projects: [] } });
        }
        if (endpoint === '/api/v1/git/open-directory') browserOpens.push(route.request().postDataJSON());
        if (endpoint === '/api/v1/projects/create') {
            const body = route.request().postDataJSON();
            creates.push(body);
            if (body.name === 'existing') {
                return route.fulfill({ status: 409, json: { error: 'That name is already in use. Choose another name or open the existing folder.' } });
            }
            if (body.gitHubUrl && !body.gitHubUrl.startsWith('https://github.com/')) {
                return route.fulfill({ status: 400, json: { error: 'Use a repository URL like https://github.com/owner/project.' } });
            }
            return route.fulfill({ json: { directory: body.parent + '/' + body.name } });
        }
        const responses = {
            '/api/v1/context': { launchDirectory: 'C:/home', isInGit: false, canBeProject: false, isActiveRootBackend: true, ...context },
            '/api/v1/setup/status': { tools: [{ id: 'codex', name: 'Codex', group: 'agent', state: 'ready', methods: [] }] },
            '/api/v1/environments': { environments: [] },
            '/api/v1/llm-picker/preferences': { items: [] },
            '/api/v1/agents': { agents: [] },
            '/api/v1/settings/pin/status': { isSet: false }
        };
        return route.fulfill({ json: responses[endpoint] || {} });
    });
    await page.goto('/', { waitUntil: 'domcontentloaded' });
    const dialog = page.getByRole('dialog', { name: 'Open a project' });
    return { dialog, creates, browserOpens };
}

test('the native menu opens the shared picker and Exit lets Studio decide whether to close', async ({ page }) => {
    const shutdown = [];
    page.on('request', request => {
        if (new URL(request.url()).pathname === '/api/v1/shutdown') shutdown.push(request.method());
    });
    const { dialog } = await start(page, { firstRun: true });
    await expect(page.locator('[data-studio-open]')).toBeVisible();
    await page.evaluate(() => window.dispatchEvent(new Event('viberails:open-project')));
    await expect(dialog).toBeVisible();
    await dialog.getByRole('button', { name: 'Continue here' }).click();
    await expect(dialog).toHaveCount(0);
    await page.getByRole('button', { name: 'Exit', exact: true }).click();
    expect(await page.evaluate(() => window.closeRequests)).toEqual(['studio']);
    expect(shutdown).toEqual([]);
});

test('an expired Studio session shows recovery instructions and keeps the project window open', async ({ page }) => {
    const { dialog } = await start(page, { firstRun: true });
    const redirects = [];
    page.on('request', request => {
        if (new URL(request.url()).pathname === '/auth/bootstrap') redirects.push(request.url());
    });
    await page.route('**/api/v1/projects/recent', route => route.fulfill({ status: 401 }));
    await page.locator('[data-studio-open]').click();
    await expect(dialog).toBeVisible();
    await expect(page.getByText('Close and reopen this project in VibeStudio.', { exact: true })).toBeVisible();
    expect(redirects).toEqual([]);
    expect(await page.evaluate(() => window.closeRequests)).toEqual([]);
});

test('Studio first run opens Setup by itself and lets a newcomer create a folder', async ({ page }) => {
    const { dialog, creates, browserOpens } = await start(page, { firstRun: true });
    const open = page.locator('[data-studio-open]');
    await expect(open).toBeVisible();
    await expect(page.getByRole('tab', { name: 'Setup' })).toHaveAttribute('aria-selected', 'true');
    await expect(dialog).toHaveCount(0);
    await open.click();
    await dialog.getByRole('button', { name: 'Create project' }).click();
    const name = dialog.getByLabel('New folder name');
    await expect(name).toBeFocused();
    await expect(dialog.getByLabel('GitHub repository URL')).toBeHidden();
    await expect(dialog.getByLabel('Create inside')).toHaveValue('C:/home');
    await dialog.getByRole('button', { name: 'Create project' }).click();
    expect(await name.evaluate(input => input.validity.valueMissing)).toBe(true);
    expect(creates).toEqual([]);
    await name.fill('existing');
    await name.press('Enter');
    await expect(dialog.getByRole('status')).toContainText('That name is already in use');
    await expect(name).toHaveValue('existing');
    await name.fill('My project');
    await name.press('Enter');
    await expect(dialog).toHaveCount(0);
    expect(creates).toEqual([{ parent: 'C:/home', name: 'existing' }, { parent: 'C:/home', name: 'My project' }]);
    expect(await page.evaluate(() => window.openedProjects)).toEqual(['C:/home/My project']);
    expect(browserOpens).toEqual([]);
    await expect(open).toBeFocused();
});

test('a later launch offers projects and validates a clone without losing the chosen name', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 320, height: 750 });
    const { dialog, creates, browserOpens } = await start(page);
    const clone = dialog.getByRole('button', { name: 'Clone from GitHub' });
    await expect(dialog).toBeVisible();
    await expect(page.locator('#settings-panel-setup')).toHaveCount(0);
    await clone.click();
    const url = dialog.getByLabel('GitHub repository URL');
    const name = dialog.getByLabel('New folder name');
    await expect(url).toBeFocused();
    await url.fill('https://example.org/team/folder.git');
    await expect(name).toHaveValue('folder');
    await name.fill('My copy');
    await dialog.getByLabel('Create inside').fill('D:/Projects');
    await clone.click();
    await expect(dialog.getByRole('status')).toContainText('Use a repository URL');
    await url.fill('https://github.com/example/project.git');
    await expect(name).toHaveValue('My copy');
    await expect(dialog.getByLabel('Create inside')).toHaveValue('D:/Projects');
    const body = dialog.locator('.modal-body');
    expect(await body.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
    const browse = dialog.getByRole('button', { name: 'Browse', exact: true });
    expect(await browse.evaluate(node => node.scrollWidth - node.clientWidth)).toBeLessThanOrEqual(1);
    await page.screenshot({ path: testInfo.outputPath('clone.png') });
    await clone.click();
    await expect(dialog).toHaveCount(0);
    expect(creates.at(-1)).toEqual({ parent: 'D:/Projects', name: 'My copy', gitHubUrl: 'https://github.com/example/project.git' });
    expect(await page.evaluate(() => window.openedProjects)).toEqual(['D:/Projects/My copy']);
    expect(browserOpens).toEqual([]);
});

test('create and clone start outside the open checkout', async ({ page }) => {
    const { dialog, creates } = await start(page, { context: {
        isInGit: true, canBeProject: true, launchDirectory: 'D:/work/app/src',
        rootPath: 'D:/work/app', newProjectParent: 'D:/work'
    } });
    await page.getByRole('group', { name: 'Project tools' }).getByRole('button', { name: 'Open a project' }).click();
    await dialog.getByRole('button', { name: 'Clone from GitHub' }).click();
    await expect(dialog.getByLabel('Create inside')).toHaveValue('D:/work');
    await dialog.getByRole('button', { name: 'Back' }).click();
    await dialog.getByRole('button', { name: 'Create project' }).click();
    await expect(dialog.getByLabel('Create inside')).toHaveValue('D:/work');
    await dialog.getByLabel('New folder name').fill('notes');
    await dialog.getByRole('button', { name: 'Create project' }).click();
    await expect(dialog).toHaveCount(0);
    expect(creates).toEqual([{ parent: 'D:/work', name: 'notes' }]);
});

test('Cancel clone aborts the pending fetch and preserves the form for retry', async ({ page }) => {
    const { dialog } = await start(page);
    let release;
    const pending = new Promise(resolve => { release = resolve; });
    await page.route('**/api/v1/projects/create', async route => {
        await pending;
        await route.fulfill({ json: { directory: 'C:/home/late' } });
    }, { times: 1 });
    const clone = dialog.getByRole('button', { name: 'Clone from GitHub' });
    await clone.click();
    const url = dialog.getByLabel('GitHub repository URL');
    const name = dialog.getByLabel('New folder name');
    await url.fill('https://github.com/example/project');
    await name.fill('copy');
    const request = page.waitForRequest('**/api/v1/projects/create');
    await clone.click();
    await request;
    await expect(clone).toBeDisabled();
    const cancel = dialog.getByRole('button', { name: 'Cancel clone' });
    await expect(cancel).toBeFocused();
    await cancel.click();
    await expect(dialog.getByRole('status')).toHaveText('Clone canceled.');
    await expect(url).toHaveValue('https://github.com/example/project');
    await expect(name).toHaveValue('copy');
    await expect(clone).toBeEnabled();
    release();
    expect(await page.evaluate(() => window.openedProjects)).toEqual([]);
    await clone.click();
    await expect(dialog).toHaveCount(0);
    expect(await page.evaluate(() => window.openedProjects)).toEqual(['C:/home/copy']);
});

test('a late recent-project list cannot remove the row for retry after a failed open', async ({ page }) => {
    let release;
    const recent = new Promise(resolve => { release = resolve; });
    const { dialog, creates, browserOpens } = await start(page, { failOpen: true, recent });
    await dialog.getByRole('button', { name: 'Clone from GitHub' }).click();
    await dialog.getByLabel('GitHub repository URL').fill('https://github.com/example/project');
    await dialog.getByRole('button', { name: 'Clone from GitHub' }).click();
    await expect(dialog.locator('[data-project-picker-status]')).toContainText('Try again');
    const response = page.waitForResponse('**/api/v1/projects/recent');
    release();
    await (await response).finished();
    await dialog.getByRole('button', { name: /C:\/home\/project/ }).click();
    await expect(dialog).toHaveCount(0);
    expect(creates).toHaveLength(1);
    expect(await page.evaluate(() => window.openedProjects)).toEqual(['C:/home/project', 'C:/home/project']);
    expect(browserOpens).toEqual([]);
});

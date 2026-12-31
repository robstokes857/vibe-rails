// The production shell, Monaco and templates with intercepted project reads only.
const { test, expect } = process.env.VIBERAILS_HEADERS_STATIC === '1'
    ? require('@playwright/test') : require('./fixtures');

const file = { name: 'Read me.md', kind: 'file' };
const directory = { name: 'src', path: 'C:/fixture/src', kind: 'directory' };
const change = { path: 'new & test.js', originalPath: 'old.js', status: 'renamed', staged: true, additions: 1, deletions: 1 };

const sidebar = '.app-layout > .studio-files';
const terminal = '#app-content [data-view="terminal-focus"]';
const models = page => page.evaluate(() => window.monaco?.editor.getModels().map(model => model.getValue()));

async function open(page, { git = true, project = true, host = 'studio' } = {}) {
    const requests = [];
    const studioAssets = [];
    page.on('request', request => {
        const { pathname } = new URL(request.url());
        if (/\/files-git\.(css|js)$/.test(pathname)) studioAssets.push(pathname);
    });
    await page.addInitScript(host => {
        sessionStorage.setItem('viberails_tab', 'files-fixture');
        sessionStorage.setItem('viberails.projectPicker.dismissed', '1');
        if (host === 'vscode') window.__viberails_VSCODE__ = true;
        if (host === 'studio') {
            window.__viberails_firstRun__ = false;
            window.__viberails_openProject__ = async () => null;
            window.__viberails_closeProject__ = () => {};
        }
    }, host);
    await page.routeWebSocket('**/api/v1/**', () => {});
    await page.route('https://fonts.googleapis.com/**', route => route.abort());
    await page.route('**/api/v1/**', route => {
        const url = new URL(route.request().url());
        requests.push(url);
        const path = url.searchParams.get('path');
        const responses = {
            '/api/v1/context': { isInGit: git, canBeProject: project, rootPath: git ? 'C:/fixture' : '', launchDirectory: 'C:/fixture', isActiveRootBackend: true },
            '/api/v1/projects/recent': { projects: [] },
            '/api/v1/setup/status': { tools: [{ id: 'codex', name: 'Codex', group: 'agent', state: 'ready', methods: [] }] },
            '/api/v1/filesystem/entries': path === directory.path
                ? { entries: [{ name: 'test.js', kind: 'file' }] }
                : url.searchParams.has('cursor') ? { entries: [{ name: 'more.md', kind: 'file' }] }
                : { entries: [directory, file, { name: 'link', isSymbolicLink: true }, { name: '.git', kind: 'directory' }], nextCursor: 'next/+=' },
            '/api/v1/board/files': { files: ['src/test.js'] },
            '/api/v1/code-analyzer/source': { exists: true, content: 'contents of ' + path },
            '/api/v1/code-analyzer/changes': { files: [change], count: 1 },
            '/api/v1/code-analyzer/changes/diff': { originalContent: 'before', modifiedContent: 'after', language: 'javascript' },
            '/api/v1/code-analyzer/history': { commits: [{ sha: 'abc012341234', author: 'Test', subject: '<img src=x> as text', dateUtc: '2026-01-01T00:00:00Z' }] },
            '/api/v1/environments': { environments: [] },
            '/api/v1/llm-picker/preferences': { items: [] },
            '/api/v1/agents': { agents: [] },
            '/api/v1/settings/pin/status': { isSet: false }
        };
        return route.fulfill({ json: responses[url.pathname] || {} });
    });
    await page.goto('/?view=files', { waitUntil: 'domcontentloaded' });
    await expect(page.locator(terminal)).toBeVisible();
    await expect(page.locator('[data-view="files"]')).toHaveCount(0);
    if (host === 'studio') await expect(page.locator(sidebar)).toBeVisible();
    else await expect(page.locator('.studio-files, .files-reader')).toHaveCount(0);
    return { requests, studioAssets };
}

for (const host of ['browser', 'vscode']) {
    test(`${host} ignores the old Files link and never loads the Studio sidebar`, async ({ page }) => {
        const { requests, studioAssets } = await open(page, { host });
        await page.locator('[data-settings-nav]').click();
        await expect(page.locator('#app-content [data-view="settings"]')).toBeVisible();
        await expect(page.locator('.studio-files, .files-reader, [data-view="files"]')).toHaveCount(0);
        expect(studioAssets).toEqual([]);
        expect(requests.some(url => url.pathname.endsWith('/entries'))).toBe(false);
    });
}

test('Studio places the activity bar below the header and toggles each tool beside the dashboard', async ({ page }) => {
    await open(page);
    const bar = page.locator(sidebar);
    const panel = bar.locator('.files-panel');
    const main = page.locator('.app-layout > .app-main');
    const header = await page.locator('.app-subnav').boundingBox();
    const expanded = await bar.boundingBox();
    expect(expanded.y).toBeGreaterThanOrEqual(header.y + header.height - 1);
    expect(expanded.x + expanded.width).toBeLessThanOrEqual((await main.boundingBox()).x + 1);
    for (const [list, name] of [['files', 'Explorer'], ['changes', 'Source control'], ['history', 'History']]) {
        const tool = bar.locator(`[data-list="${list}"]`);
        await expect(tool).toHaveAccessibleName(name);
        if (list !== 'files') await tool.click();
        await expect(tool).toHaveAttribute('aria-pressed', 'true');
        await expect(bar.locator('[data-list][aria-pressed="true"]')).toHaveCount(1);
        await expect(panel).toBeVisible();
        await tool.click();
        await expect(tool).toHaveAttribute('aria-pressed', 'false');
        await expect(panel).toBeHidden();
        await expect(bar.locator('[data-open-project]')).toBeVisible();
        expect((await bar.boundingBox()).width).toBeLessThan(expanded.width);
        await expect(page.locator(terminal)).toBeVisible();
    }
    await bar.locator('[data-open-project]').click();
    await expect(page.getByRole('dialog', { name: 'Open a project' })).toBeVisible();
});

test('Studio supports keyboard and pointer resizing without obscuring the preview', async ({ page }) => {
    await open(page);
    const bar = page.locator(sidebar);
    const handle = bar.getByRole('separator', { name: 'Sidebar width' });
    const panel = bar.locator('.files-panel');
    const original = (await panel.boundingBox()).width;
    await handle.press('ArrowRight');
    expect((await panel.boundingBox()).width).toBeGreaterThan(original);
    const bounds = await handle.boundingBox();
    await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + 30);
    await page.mouse.down();
    await page.mouse.move(bounds.x + 60, bounds.y + 30);
    await page.mouse.up();
    expect((await panel.boundingBox()).width).toBeGreaterThan(original + 50);
    await bar.getByRole('button', { name: file.name }).click();
    const reader = bar.locator('.files-reader');
    const expanded = await panel.boundingBox();
    expect((await reader.boundingBox()).x).toBeCloseTo(expanded.x + expanded.width, 0);
    await bar.locator('[data-collapse]').click();
    await expect(panel).toBeHidden();
    await expect(reader).toBeVisible();
    expect((await reader.boundingBox()).x).toBeLessThan(expanded.width);
    await bar.locator('[data-files-close]').press('Escape');
    await expect(reader).toBeHidden();
    await expect(bar.locator('[data-list=files]')).toBeFocused();
    await expect(page.locator('.app-main')).toHaveJSProperty('inert', false);
});

test('the desktop fallback only previews files inside the listed project', async ({ page }) => {
    await open(page);
    await page.route('**/api/v1/cli/launch/vscode', route =>
        route.fulfill({ status: 400, json: { error: 'VS Code unavailable' } }));
    const openFile = path => page.evaluate(path => window.app.agentController.editInVSCode({ path }), path);
    await openFile('C:/elsewhere/src/other.js');
    await expect(page.locator('.files-reader')).toBeHidden();
    await openFile('C:/fixture/src/test.js');
    await expect.poll(() => models(page)).toEqual(['contents of src/test.js']);
    await expect(page.locator('.files-reader [data-file-path]')).toHaveText('src/test.js');
    await expect(page.locator('.app-main')).toHaveJSProperty('inert', true);
    await page.locator('[data-files-close]').click();
    await expect(page.locator(terminal)).toBeVisible();
});

test('a stale project prompts for refresh and never replays a selection against a different root', async ({ page }) => {
    const { requests } = await open(page);
    await page.route('**/api/v1/code-analyzer/source?*', route => route.fulfill({
        status: 409, json: { error: 'The project folder changed. Refresh the file list and try again.' }
    }));
    await page.locator('[data-tree]').getByRole('button', { name: file.name }).click();
    await expect(page.locator('.files-reader [data-source-status]')).toContainText('Refresh the file list');
    await page.route('**/api/v1/context', route => route.fulfill({
        json: { rootPath: 'C:/different', launchDirectory: 'C:/fixture', canBeProject: true, isInGit: true }
    }));
    await page.locator('[data-files-refresh]').click();
    await expect(page.locator('.studio-files [data-project-name]')).toHaveText('different');
    await expect(page.locator('.files-reader')).toBeHidden();
    expect(requests.filter(url => url.pathname.endsWith('/entries')).at(-1).searchParams.get('path')).toBe('C:/different');
});

test('Studio pages and searches folders and disposes read-only source and diff editors', async ({ page }, testInfo) => {
    const { requests } = await open(page);
    const bar = page.locator(sidebar);
    const tree = bar.locator('[data-tree]');
    await expect(tree.getByText('link · Link unavailable')).toBeVisible();
    await expect(tree.getByText('.git', { exact: true })).toHaveCount(0);
    expect(requests.filter(url => url.pathname.endsWith('/entries'))).toHaveLength(1);
    await tree.getByRole('button', { name: 'Show more' }).click();
    await expect(tree.getByRole('button', { name: 'more.md' })).toBeVisible();
    const next = requests.find(url => url.pathname.endsWith('/entries') && url.searchParams.has('cursor'));
    expect(next.searchParams.get('cursor')).toBe('next/+=');
    await tree.locator('summary').press('Enter');
    await tree.getByRole('button', { name: 'test.js' }).click();
    await expect.poll(() => models(page)).toEqual(['contents of src/test.js']);
    expect(requests.find(url => url.pathname.endsWith('/source')).searchParams.get('scope')).toBe('project');
    expect(requests.find(url => url.pathname.endsWith('/source')).searchParams.get('expectedRoot')).toBe('C:/fixture');
    expect(await page.evaluate(() => window.monaco.editor.getEditors()[0].getOption(window.monaco.editor.EditorOption.readOnly))).toBe(true);
    await bar.getByRole('searchbox').fill('test');
    await expect(bar.locator('[data-results]').getByRole('button', { name: 'src/test.js' })).toBeVisible();
    await bar.locator('[data-list="changes"]').click();
    await bar.locator('[data-changes]').getByRole('button', { name: /new & test.js.*renamed/ }).click();
    await expect.poll(() => models(page)).toEqual(['before', 'after']);
    const diff = requests.find(url => url.pathname.endsWith('/changes/diff'));
    expect(diff.searchParams.get('path')).toBe(change.path);
    expect(diff.searchParams.get('original')).toBe(change.originalPath);
    await page.screenshot({ path: testInfo.outputPath('changes.png') });
    await bar.locator('[data-list="history"]').click();
    await expect(bar.locator('[data-history]')).toContainText('<img src=x> as text');
    await expect(bar.locator('[data-history] img')).toHaveCount(0);
    await page.locator('[data-settings-nav]').click();
    await expect(page.locator('#app-content [data-view="settings"]')).toBeVisible();
    await expect(bar.locator('[data-history]')).toBeVisible();
    await expect.poll(() => models(page)).toEqual([]);
});

for (const width of [320, 375, 768, 999, 1000, 1024]) {
    test(`Studio keeps the dashboard mounted through a non-Git file preview at ${width}px`, async ({ page }, testInfo) => {
        await page.setViewportSize({ width, height: 820 });
        const { requests } = await open(page, { git: false });
        const dashboard = await page.locator(terminal).elementHandle();
        const bar = page.locator(sidebar);
        const explorer = bar.locator('[data-list="files"]');
        const panel = bar.locator('.files-panel');
        await expect(explorer).toHaveAttribute('aria-pressed', String(width >= 1000));
        if (width < 1000) {
            await expect(panel).toBeHidden();
            await explorer.click();
        }
        await expect(panel).toBeVisible();
        const row = bar.getByRole('button', { name: file.name });
        await row.click();
        await expect(page.locator('.files-reader .monaco-editor')).toBeVisible();
        expect(await dashboard.evaluate(node => node.isConnected)).toBe(true);
        await page.screenshot({ path: testInfo.outputPath('preview.png') });
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        const back = page.locator('[data-files-back]');
        if (width < 768) {
            await expect(panel).toBeHidden();
            await expect(back).toHaveAccessibleName('Back to list');
            await back.click();
            await expect(row).toBeFocused();
            await row.click();
        } else {
            await expect(panel).toBeVisible();
            await expect(back).toBeHidden();
        }
        const close = page.locator('[data-files-close]');
        await expect(close).toHaveAccessibleName('Close preview');
        await close.click();
        await expect(page.locator('.files-reader')).toBeHidden();
        await expect(row).toBeFocused();
        await expect.poll(() => models(page)).toEqual([]);
        expect(await dashboard.evaluate(node => node.isConnected)).toBe(true);
        await bar.locator('[data-list="changes"]').click();
        await expect(bar.locator('[data-changes]')).toContainText('Open a Git project');
        expect(requests.some(url => url.pathname.endsWith('/changes'))).toBe(false);
    });
}

test('no project never browses the launch profile', async ({ page }) => {
    const { requests } = await open(page, { git: false, project: false });
    const bar = page.locator(sidebar);
    await expect(bar.locator('[data-open-project]')).toBeVisible();
    await expect(bar.locator('.files-panel')).toBeHidden();
    await expect(bar.locator('[data-list][aria-pressed="true"]')).toHaveCount(0);
    expect(requests.some(url => url.pathname.endsWith('/entries'))).toBe(false);
});

test('an unavailable history is distinct from a new repository and Refresh retries it', async ({ page }) => {
    await open(page);
    const bar = page.locator(sidebar);
    const endpoint = '**/api/v1/code-analyzer/history';
    await page.route(endpoint, route => route.fulfill({ status: 400, json: { error: 'Git is busy.' } }));
    await bar.locator('[data-list="history"]').click();
    await expect(bar.locator('[data-history]')).toContainText('Git is busy.');
    await page.route(endpoint, route => route.fulfill({ json: { commits: [] } }));
    await bar.locator('[data-files-refresh]').click();
    await expect(bar.locator('[data-history]')).toContainText('No commits yet.');
});

test('a slow source cannot replace a newer selection or leave a model on exit', async ({ page }) => {
    await open(page);
    let release;
    const stalled = new Promise(resolve => { release = resolve; });
    await page.route('**/api/v1/code-analyzer/source?*', async route => {
        if (new URL(route.request().url()).searchParams.get('path') !== file.name) return route.fallback();
        await stalled;
        return route.fulfill({ json: { exists: true, content: 'too late' } });
    });
    const read = page.waitForRequest('**/api/v1/code-analyzer/source?*');
    const tree = page.locator(sidebar).locator('[data-tree]');
    await tree.getByRole('button', { name: file.name }).click();
    await read;
    await tree.getByRole('button', { name: 'Show more' }).click();
    await tree.getByRole('button', { name: 'more.md' }).click();
    release();
    await expect.poll(() => models(page)).toEqual(['contents of more.md']);
    await page.locator('[data-settings-nav]').click();
    await expect(page.locator('.files-reader')).toBeHidden();
    await expect(tree).toBeVisible();
    await expect.poll(() => models(page)).toEqual([]);
});

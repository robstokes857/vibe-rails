// The production shell, Monaco and templates with intercepted project reads only.
const { test, expect } = process.env.VIBERAILS_HEADERS_STATIC === '1'
    ? require('@playwright/test') : require('./fixtures');

const file = { name: 'Read me.md', kind: 'file' };
const directory = { name: 'src', path: 'C:/fixture/src', kind: 'directory' };
const change = { path: 'new & test.js', originalPath: 'old.js', status: 'renamed', staged: true, additions: 1, deletions: 1 };

async function open(page, { git = true, project = true, webview = false } = {}) {
    const requests = [];
    await page.addInitScript(host => {
        sessionStorage.setItem('viberails_tab', 'files-fixture');
        sessionStorage.setItem('viberails.projectPicker.dismissed', '1');
        window.__viberails_VSCODE__ = host;
    }, webview);
    await page.routeWebSocket('**/api/v1/**', () => {});
    await page.route('https://fonts.googleapis.com/**', route => route.abort());
    await page.route('**/api/v1/**', route => {
        const url = new URL(route.request().url());
        requests.push(url);
        const path = url.searchParams.get('path');
        const responses = {
            '/api/v1/context': { isInGit: git, canBeProject: project, rootPath: git ? 'C:/fixture' : '', launchDirectory: 'C:/fixture' },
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
    return requests;
}

test('loads one folder at a time, pages, searches and disposes read-only sources and diffs', async ({ page }, testInfo) => {
    const requests = await open(page);
    const nav = page.locator('.app-subnav [data-view="files"]');
    await expect(nav).toHaveAttribute('aria-current', 'page');
    await expect(page.getByText('link · Link unavailable')).toBeVisible();
    await expect(page.getByText('.git', { exact: true })).toHaveCount(0);
    expect(requests.filter(url => url.pathname.endsWith('/entries'))).toHaveLength(1);
    await page.getByRole('button', { name: 'Show more' }).click();
    await expect(page.getByRole('button', { name: 'more.md' })).toBeVisible();
    expect(requests.find(url => url.searchParams.has('cursor')).searchParams.get('cursor')).toBe('next/+=');
    await page.locator('[data-tree] summary').press('Enter');
    await page.getByRole('button', { name: 'test.js' }).click();
    const models = () => page.evaluate(() => window.monaco?.editor.getModels().map(model => model.getValue()));
    await expect.poll(models).toEqual(['contents of src/test.js']);
    expect(requests.find(url => url.pathname.endsWith('/source')).searchParams.get('scope')).toBe('project');
    expect(await page.evaluate(() => window.monaco.editor.getEditors()[0].getOption(window.monaco.editor.EditorOption.readOnly))).toBe(true);
    await page.getByRole('searchbox').fill('test');
    await expect(page.getByRole('button', { name: 'src/test.js' })).toBeVisible();
    await page.getByRole('button', { name: 'Changes', exact: true }).click();
    await page.getByRole('button', { name: /new & test.js.*renamed/ }).click();
    await expect.poll(models).toEqual(['before', 'after']);
    const diff = requests.find(url => url.pathname.endsWith('/changes/diff'));
    expect(diff.searchParams.get('path')).toBe(change.path);
    expect(diff.searchParams.get('original')).toBe(change.originalPath);
    await page.screenshot({ path: testInfo.outputPath('changes.png') });
    await page.getByRole('button', { name: 'History', exact: true }).click();
    await expect(page.locator('[data-history]')).toContainText('<img src=x> as text');
    await expect(page.locator('[data-history] img')).toHaveCount(0);
    await page.locator('[data-settings-nav]').click();
    await expect.poll(models).toEqual([]);
});

for (const width of [320, 375, 768, 1024]) {
    test(`non-Git folders keep a readable preview and list at ${width}px`, async ({ page }, testInfo) => {
        await page.setViewportSize({ width, height: 820 });
        const requests = await open(page, { git: false });
        const row = page.getByRole('button', { name: file.name });
        await row.click();
        await expect(page.locator('.files-reader .monaco-editor')).toBeVisible();
        await page.screenshot({ path: testInfo.outputPath('preview.png') });
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        if (width < 768) {
            await page.getByRole('button', { name: 'Back to list' }).click();
            await expect(row).toBeFocused();
        }
        await page.getByRole('button', { name: 'Changes', exact: true }).click();
        await expect(page.locator('[data-changes]')).toContainText('Open a Git project');
        expect(requests.some(url => url.pathname.endsWith('/changes'))).toBe(false);
    });
}

test('no project never browses the launch profile', async ({ page }) => {
    const requests = await open(page, { git: false, project: false });
    await expect(page.locator('.files-git-page [data-open-project]')).toBeVisible();
    await expect(page.locator('.files-workspace')).toBeHidden();
    expect(requests.some(url => url.pathname.endsWith('/entries'))).toBe(false);
});

test('an unavailable history is distinct from a new repository and Refresh retries it', async ({ page }) => {
    await open(page);
    const endpoint = '**/api/v1/code-analyzer/history';
    await page.route(endpoint, route => route.fulfill({ status: 400, json: { error: 'Git is busy.' } }));
    await page.getByRole('button', { name: 'History', exact: true }).click();
    await expect(page.locator('[data-history]')).toContainText('Git is busy.');
    await page.route(endpoint, route => route.fulfill({ json: { commits: [] } }));
    await page.locator('[data-files-refresh]').click();
    await expect(page.locator('[data-history]')).toContainText('No commits yet.');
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
    await page.getByRole('button', { name: file.name }).click();
    await read;
    await page.getByRole('button', { name: 'Show more' }).click();
    await page.getByRole('button', { name: 'more.md' }).click();
    release();
    const models = () => page.evaluate(() => window.monaco?.editor.getModels().map(model => model.getValue()));
    await expect.poll(models).toEqual(['contents of more.md']);
    await page.locator('[data-settings-nav]').click();
    await expect.poll(models).toEqual([]);
});

test('the VS Code host omits Files & Git and its deep link', async ({ page }) => {
    const requests = await open(page, { webview: true });
    await expect(page.locator('#app-content [data-view="terminal-focus"]')).toBeVisible();
    await expect(page.locator('.app-subnav [data-view="files"]')).toBeHidden();
    expect(requests.some(url => url.pathname.endsWith('/entries'))).toBe(false);
});

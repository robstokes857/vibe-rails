const { test, expect } = process.env.VIBERAILS_TERMINAL_INPUT_STATIC === '1'
    ? require('@playwright/test')
    : require('./fixtures');

// What the server sends for any CLI it recognizes; only Codex's notice shows versions.
const started = () => new Date(Date.now() - 60_000).toISOString();
const codexNotice = () => ({
    sessionId: 'cli-update-session', tool: 'codex', toolName: 'Codex', method: 'npm', methodLabel: 'npm',
    command: 'npm install -g @openai/codex', sessionStartedUtc: started(),
    currentVersion: '0.172.0', latestVersion: '0.173.0'
});
const claudeNotice = () => ({
    sessionId: 'cli-update-session', tool: 'claude', toolName: 'Claude Code', method: 'brew-upgrade',
    methodLabel: 'Homebrew', command: 'brew upgrade --cask claude-code', sessionStartedUtc: started()
});

async function waitForTerminal(page, received) {
    await expect.poll(() => Boolean(received.events)).toBe(true);
    await expect(page.locator('.xterm-helper-textarea')).toBeAttached();
    await expect(page.locator('#loading-overlay')).toHaveClass(/\bd-none\b/);
}

async function openTerminal(page, cli, restoredNotice) {
    const tab = { tabId: 'cli-update-tab', sessionId: 'cli-update-session', cli,
        hasActiveSession: true, workingDirectory: 'C:/terminal-fixture', cliUpdate: restoredNotice };
    const setup = { tools: [
        { id: 'codex', name: 'Codex', group: 'agent', state: 'ready', methods: [] },
        { id: 'claude', name: 'Claude Code', group: 'agent', state: 'ready', methods: [] }
    ] };
    const received = { terminalInputs: [], installs: [], installerInputs: [] };
    await page.addInitScript(() => sessionStorage.setItem('viberails_tab', 'terminal-fixture'));
    await page.routeWebSocket('**/api/v1/events/ws*', socket => { received.events = socket; });
    await page.routeWebSocket('**/api/v1/terminal/tabs/*/ws*', socket => {
        socket.onMessage(message => received.terminalInputs.push(message));
        socket.send(Buffer.from('CLI session fixture\r\n'));
    });
    await page.routeWebSocket('**/api/v1/setup/install/ws', socket => {
        received.installer = socket;
        socket.onMessage(message => {
            if (typeof message !== 'string') {
                received.installerInputs.push(message.toString());
                return;
            }
            if (!message.startsWith('{')) return;
            received.installs.push(JSON.parse(message));
            socket.send(received.bundled ? 'ready:bundled' : 'ready');
            if (received.bundled) socket.send(Buffer.from('\x1b[c\x1b[6nInstaller prompt'));
        });
    });
    await page.route('**/api/v1/**', route => {
        const responses = {
            '/api/v1/context': { isInGit: true, rootPath: 'C:/terminal-fixture', launchDirectory: 'C:/terminal-fixture' },
            '/api/v1/settings': {},
            '/api/v1/environments': { environments: [] },
            '/api/v1/agents': { agents: [] },
            '/api/v1/sandboxes': { sandboxes: [] },
            '/api/v1/llm-picker/preferences': { items: [] },
            '/api/v1/terminal/tabs': { tabs: [tab], maxTabs: 8 },
            '/api/v1/terminal/tabs/cli-update-tab/status': tab,
            '/api/v1/setup/status': setup,
            '/api/v1/setup/status/refresh': setup
        };
        return route.fulfill({ json: responses[new URL(route.request().url()).pathname] || {} });
    });
    await page.goto('/');
    await waitForTerminal(page, received);
    return received;
}

test('a live Codex update offers one popup and opens Setup only after approval', async ({ page }) => {
    const notice = codexNotice();
    const received = await openTerminal(page, 'codex');
    const event = JSON.stringify({ type: 'cli_update_available', payload: notice });
    received.events.send(event);
    received.events.send(event);

    const update = page.getByRole('button', { name: 'Update Codex', exact: true });
    await expect(update).toHaveCount(1);
    await expect(page.getByText('0.172.0 → 0.173.0', { exact: false })).toBeVisible();
    await expect(page.getByText(notice.command, { exact: false })).toBeVisible();
    expect(received.installer).toBeUndefined();

    received.bundled = true;
    await update.click();
    const installer = page.getByRole('dialog', { name: 'Updating Codex' });
    await expect(installer.getByRole('status')).toHaveText('Updating…');
    expect(received.installs).toEqual([{ tool: 'codex', method: 'npm', cols: expect.any(Number), rows: expect.any(Number) }]);
    await expect.poll(() => page.evaluate(() => window.app.settingsController._setupInstallWindow.terminal.getPlainText()))
        .toContain('Installer prompt');
    expect(await page.evaluate(() => window.app.settingsController._setupInstallWindow.terminal.terminal.options.windowsPty))
        .toEqual({ backend: 'winpty', buildNumber: 1 });
    await installer.locator('.xterm-screen').click();
    await page.keyboard.type('y');
    await expect.poll(() => received.installerInputs).toEqual(['y']);
    // The popup never types into the CLI's terminal.
    expect(received.terminalInputs.filter(input => typeof input !== 'string' || !input.startsWith('__resize__:'))).toEqual([]);

    received.installer.send('exit:1');
    await expect(installer.getByRole('status')).toHaveText('Update failed (exit 1).');
});

test('a restored Claude Code notice runs the fixed Homebrew upgrade and is not offered again', async ({ page }) => {
    await page.setViewportSize({ width: 375, height: 812 });
    const notice = claudeNotice();
    const received = await openTerminal(page, 'claude', notice);

    const update = page.getByRole('button', { name: 'Update Claude Code', exact: true });
    await expect(update).toHaveCount(1);
    await expect(page.getByText('Claude Code update available', { exact: true })).toBeVisible();
    await expect(page.getByText(notice.command, { exact: false })).toBeVisible();
    expect(received.installer).toBeUndefined();
    await update.click();

    const installer = page.getByRole('dialog', { name: 'Updating Claude Code' });
    await expect(installer.getByRole('status')).toHaveText('Updating…');
    expect(received.installs[0]).toMatchObject({ tool: 'claude', method: 'brew-upgrade' });
    received.installer.send('exit:0');
    await expect(installer.getByRole('status')).toHaveText('Update finished. Open a new Claude Code session to use it.');

    // The old session keeps its notice. After the update a reload must not offer it again.
    // The restored tab's terminal exists only once the tab list, notice included, was read.
    received.events = null;
    await page.reload();
    await waitForTerminal(page, received);
    await expect(page.getByText('Claude Code update available', { exact: true })).toHaveCount(0);
    await expect(update).toHaveCount(0);
});

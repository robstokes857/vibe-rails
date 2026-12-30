const { test, expect } = require('@playwright/test');

async function prepareResume(page) {
    await openHistory(page);
    await page.evaluate(() => {
        const app = historySidebar.app;
        app.closeModal = () => {
            app.modalCleanup?.();
            document.querySelector('#resume-fixture')?.remove();
        };
        app.showModal = (title, body, { onClose } = {}) => {
            app.closeModal();
            const modal = document.createElement('div');
            modal.id = 'resume-fixture';
            // Bootstrap's modal layer, so a confirmation opens above it as it does in the app.
            modal.style.cssText = 'position:fixed;inset:10px;background:white;color:black;padding:20px;z-index:1055;overflow:auto;';
            modal.innerHTML = body;
            document.body.append(modal);
            app.modalCleanup = onClose;
        };
        app.navigate = (view, data) => { window.resumeNavigation = { view, data }; app.closeModal(); };
        app.terminalController = { manager: {
            isDestroyed: () => false,
            startWithOptions: options => { window.resumeLaunch = options; }
        } };
        window.resumeCalls = [];
        window.resumePosts = [];
        // VIBE-363: Send to reads the recording from the replay API, replays it in an off-screen
        // xterm.js and posts the rendered text to the handoff route.
        window.replayFixture = (url, output = 'PS> codex\r\n\x1b[?1049h\x1b[H• fixed the tests\r\n› commit it') => {
            const bytes = new TextEncoder().encode(output);
            if (/\/session-replay\/sessions\/[^/]+$/.test(url)) {
                return { frameSource: 'raw', frameMaxId: 1, frameCount: 1, session: { started: 1000 }, prompts: [],
                    geometry: [{ at: 1000, cols: 80, rows: 10, bytes: bytes.length }] };
            }
            if (url.includes('/frames?')) return { items: [{ id: 1, at: 1000, data: btoa(String.fromCharCode(...bytes)) }], next: 1, done: true };
            return null;
        };
        app.apiCall = async (url, method, data) => {
            resumeCalls.push(url);
            const replay = replayFixture(url);
            if (replay) return replay;
            resumePosts.push({ url, method, text: data?.text });
            return { summary: resumePosts.length > 1 ? 'second handoff' : 'first handoff', maxChars: 20000, boardCards: [
                { id: 'card-a', key: 'VB-ABCDE-1', displayId: 'VIBE-67', title: 'First <img src=x onerror=alert(1)>' },
                { id: 'card-b', key: 'VB-FGHIJ-2', title: 'Second' }
            ] };
        };
        // VIBE-370: alerts are recorded so a test can press their action.
        window.resumeToasts = [];
        app.showToast = (title, message, type, options = {}) => {
            resumeToasts.push({ title, message, type, action: options.action?.label ?? null, requireDismiss: options.requireDismiss === true });
            window.resumeToastAction = options.action?.onClick ?? null;
            return { id: resumeToasts.length };
        };
        historySidebar.activeItem = { id: 'source', cli: 'codex', workingDirectory: 'C:/source' };
    });
}

test('Send To shows all current cards separately and launches the edited recap', async ({ page }) => {
    await prepareResume(page);
    await page.evaluate(() => historySidebar._showResumeModal({ cli: 'codex' }, 'Codex'));
    await expect(page.locator('[data-resume-card]')).toHaveCount(2);
    await expect(page.locator('[data-resume-card="card-a"]')).toContainText('VIBE-67');
    await expect(page.locator('#ch-resume-body')).toContainText('VB-ABCDE-1');
    await expect(page.locator('#ch-resume-body img')).toHaveCount(0);
    await expect(page.locator('#ch-resume-summary')).toHaveValue('first handoff');
    await expect(page.locator('#ch-resume-char-count')).toHaveText('13 / 20,000');
    // VIBE-370: no Regenerate; an unwanted handoff is edited by hand.
    await expect(page.getByRole('button', { name: 'Regenerate' })).toHaveCount(0);
    const posted = await page.evaluate(() => resumePosts[0]);
    expect(posted).toMatchObject({ url: '/api/v1/chatHistory/source/handoff', method: 'POST' });
    // The rendered terminal text, including the full-screen program's screen, not a parsed transcript.
    expect(posted.text).toBe('PS> codex\n=== Full-screen view (at the end of the recording) ===\n• fixed the tests\n› commit it\n=== End of full-screen view ===');
    expect(await page.evaluate(() => resumeCalls.slice(0, 2))).toEqual([
        '/api/v1/session-replay/sessions/source',
        '/api/v1/session-replay/sessions/source/frames?after=0&max=1&source=raw'
    ]);
    await page.locator('#ch-resume-summary').fill('edited recap');
    await page.getByRole('button', { name: 'Launch Terminal' }).click();
    expect(await page.evaluate(() => resumeLaunch)).toMatchObject({ cli: 'codex', resumeSummary: 'edited recap', resumeSessionId: 'source', workingDirectory: 'C:/source' });
    await expect(page.locator('#resume-fixture')).toHaveCount(0);
    await expect(page.locator('.vb-handoff-dock-button')).toHaveCount(0);

    // Sending again replays the recording again rather than reusing anything cached.
    await page.evaluate(() => historySidebar._showResumeModal({ cli: 'claude' }, 'Claude'));
    await expect(page.locator('#ch-resume-summary')).toHaveValue('second handoff');
    expect(await page.evaluate(() => resumeCalls.filter(url => url.endsWith('/session-replay/sessions/source')).length)).toBe(2);
    await page.locator('#ch-resume-summary').fill('kept while reading the card');
    // Opening a card closes the dialog; the finished handoff, with its edits, waits in the dock.
    await page.locator('[data-resume-card="card-b"]').click();
    expect(await page.evaluate(() => resumeNavigation)).toEqual({ view: 'board', data: { openCardId: 'card-b' } });
    await expect(page.locator('.vb-handoff-dock-button')).toHaveText('Send to Claude · Ready');
    await page.locator('.vb-handoff-dock-button').click();
    await expect(page.locator('#ch-resume-summary')).toHaveValue('kept while reading the card');
    await expect(page.locator('.vb-handoff-dock-button')).toHaveCount(0);
    expect(await page.evaluate(() => resumePosts.length)).toBe(2);
});

test('Send To keeps working when minimized and its alert reopens the finished handoff', async ({ page }, testInfo) => {
    await prepareResume(page);
    await page.evaluate(() => {
        const replay = historySidebar.app.apiCall;
        historySidebar.app.apiCall = (url, method, data, options) => method === 'POST'
            ? new Promise(resolve => {
                window.finishHandoff = resolve;
                window.handoffSignal = options?.signal;
            })
            : replay(url, method, data, options);
        window.handoffDone = historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
    });
    await expect(page.locator('#ch-resume-status')).toHaveText('Writing the handoff…');
    await page.getByRole('button', { name: 'Minimize' }).click();
    await expect(page.locator('#resume-fixture')).toHaveCount(0);
    const dock = page.locator('.vb-handoff-dock-button');
    await expect(dock).toHaveText('Send to Codex · Writing');
    await page.screenshot({ path: testInfo.outputPath('send-to-minimized.png') });

    // The dock reopens the dialog while it works; any close but Cancel (Escape, navigation) minimizes.
    await dock.click();
    await expect(page.locator('#ch-resume-status')).toHaveText('Writing the handoff…');
    await expect(dock).toHaveCount(0);
    await page.evaluate(() => historySidebar.app.closeModal());
    await expect(dock).toHaveText('Send to Codex · Writing');
    // Leaving the Terminals view destroys the sidebar; the handoff carries on.
    await page.evaluate(() => historySidebar.destroy());
    expect(await page.evaluate(() => handoffSignal.aborted)).toBe(false);

    // Asking again for the same session and target reopens it instead of starting another.
    await page.evaluate(() => {
        historySidebar.activeItem = { id: 'source', cli: 'codex', workingDirectory: 'C:/source' };
        historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
    });
    await expect(page.locator('#ch-resume-status')).toHaveText('Writing the handoff…');
    await page.getByRole('button', { name: 'Minimize' }).click();

    await page.evaluate(() => finishHandoff({ summary: 'finished while minimized', maxChars: 20000, boardCards: [] }));
    await expect(dock).toHaveText('Send to Codex · Ready');
    expect(await page.evaluate(() => resumeToasts)).toEqual([{ title: 'Handoff ready', type: 'success', action: 'Open',
        requireDismiss: true, message: 'The handoff from “source” for Codex is ready to review.' }]);
    await page.evaluate(() => resumeToastAction());
    await expect(page.locator('#ch-resume-summary')).toHaveValue('finished while minimized');
    await expect(dock).toHaveCount(0);
    await page.getByRole('button', { name: 'Launch Terminal' }).click();
    expect(await page.evaluate(() => resumeLaunch)).toMatchObject({ cli: 'codex', resumeSummary: 'finished while minimized' });
    await page.evaluate(() => handoffDone);
});

test('Send To Cancel stops a minimized handoff before any summary request, and a failure is an alert', async ({ page }) => {
    await prepareResume(page);
    await page.evaluate(() => {
        const replay = historySidebar.app.apiCall;
        historySidebar.app.apiCall = (url, method, data, options) => {
            if (!url.includes('/frames?')) return replay(url, method, data, options);
            resumeCalls.push(url);
            return new Promise(resolve => { window.finishFrames = () => resolve(replayFixture(url)); });
        };
        window.handoffDone = historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
    });
    await expect(page.locator('#ch-resume-status')).toHaveText('Replaying the session…');
    await page.getByRole('button', { name: 'Minimize' }).click();
    await expect(page.locator('.vb-handoff-dock-button')).toHaveText('Send to Codex · Replaying');
    await page.locator('.vb-handoff-dock-button').click();
    await page.getByRole('button', { name: 'Cancel' }).click();
    await expect(page.locator('#resume-fixture')).toHaveCount(0);
    await expect(page.locator('.vb-handoff-dock-button')).toHaveCount(0);
    // The recording arrives after Cancel: nothing is replayed into a summary request.
    await page.evaluate(async () => { finishFrames(); await handoffDone; });
    expect(await page.evaluate(() => resumePosts)).toEqual([]);
    expect(await page.evaluate(() => resumeToasts)).toEqual([]);

    await page.evaluate(() => {
        historySidebar.app.apiCall = async url => replayFixture(url) ?? Promise.reject(new Error('viberails.ai is unavailable.'));
        window.handoffDone = historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
        // Another dialog takes the shared container while the handoff works: it minimizes.
        historySidebar.app.showModal('Another dialog', '<p>Something else</p>');
    });
    await page.evaluate(() => handoffDone);
    expect(await page.evaluate(() => resumeToasts)).toEqual([{ title: 'Handoff failed', type: 'error', action: null, requireDismiss: true,
        message: 'Could not write the handoff from “source”: viberails.ai is unavailable.' }]);
    await expect(page.locator('.vb-handoff-dock-button')).toHaveCount(0);
    await expect(page.locator('#resume-fixture')).toContainText('Something else');
});

test('Send To ignores a late summary from a replaced handoff and handles sessions without cards', async ({ page }) => {
    await prepareResume(page);
    await page.evaluate(() => {
        historySidebar.app.apiCall = (url, method, data, options) => new Promise(resolve => {
            window.finishOld = resolve;
            window.oldSignal = options?.signal;
        });
        window.oldHandoff = historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
        historySidebar.app.apiCall = async (url, method) => replayFixture(url)
            ?? (method === 'POST' ? { summary: 'new session recap', maxChars: 20000, boardCards: [] } : null);
        historySidebar.activeItem = { id: 'new-source', cli: 'claude' };
        window.newHandoff = historySidebar._showResumeModal({ cli: 'claude' }, 'Claude');
    });
    // Only one handoff is written at a time; starting another asks first.
    await expect(page.getByRole('alertdialog')).toContainText('Send to is still writing a handoff from “source”.');
    await page.getByRole('button', { name: 'Stop and start' }).click();
    await page.evaluate(async () => {
        await newHandoff;
        // The replaced handoff's recording arrives late; it is aborted and never shows anything.
        finishOld(replayFixture('/api/v1/session-replay/sessions/source'));
        await oldHandoff;
    });
    expect(await page.evaluate(() => oldSignal.aborted)).toBe(true);
    await expect(page.locator('#ch-resume-summary')).toHaveValue('new session recap');
    await expect(page.locator('[data-resume-card]')).toHaveCount(0);
    await page.locator('#ch-resume-summary').fill('x'.repeat(20001));
    await expect(page.getByRole('button', { name: 'Launch Terminal' })).toBeDisabled();
    await page.locator('#ch-resume-summary').fill('x'.repeat(20000));
    await expect(page.getByRole('button', { name: 'Launch Terminal' })).toBeEnabled();
});

test('Send To reports a session over the token allowance in the dialog, and a new Send to retries', async ({ page }) => {
    await prepareResume(page);
    await page.evaluate(() => {
        let attempt = 0;
        historySidebar.app.apiCall = async (url, method) => {
            const replay = replayFixture(url, 'short session\r\n');
            if (replay) return replay;
            attempt++;
            if (attempt === 1) throw new Error('This session is about 912,345 tokens of text. Send to accepts up to 800,000, so nothing was sent to the model.');
            return { summary: 'retried handoff', maxChars: 20000, boardCards: [] };
        };
        historySidebar._showResumeModal({ cli: 'codex' }, 'Codex');
    });
    await expect(page.locator('#ch-resume-body')).toContainText('Could not write the handoff: This session is about 912,345 tokens');
    await expect(page.getByRole('button', { name: 'Launch Terminal' })).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Regenerate' })).toHaveCount(0);
    await page.getByRole('button', { name: 'Close' }).click();
    await expect(page.locator('.vb-handoff-dock-button')).toHaveCount(0);
    await page.evaluate(() => historySidebar._showResumeModal({ cli: 'codex' }, 'Codex'));
    await expect(page.locator('#ch-resume-summary')).toHaveValue('retried handoff');
});

// Mount the production sidebar and stylesheet with a paged, read-only API fixture.
// This suite neither starts a CLI nor opens an application database.
async function openHistory(page) {
    await page.route('**/history-fixture', route => route.fulfill({ contentType: 'text/html', body: `
        <!doctype html><html><head>
        <link rel="stylesheet" href="/assets/bootstrap.min.css">
        <link rel="stylesheet" href="/assets/fontawesome/all.min.css">
        <link rel="stylesheet" href="/style.css">
        <script src="/assets/xterm/xterm.min.js"></script></head>
        <body style="margin:0;padding:12px;background:#121212"><main id="fixture"></main></body></html>` }));
    await page.goto('/history-fixture');
    await page.evaluate(async () => {
        const { ChatHistorySidebar } = await import('/js/modules/chat-history-sidebar.js');
        const { getCliBrand } = await import('/js/modules/utils.js');
        localStorage.setItem('viberails_history_sidebar_seen', '1');
        localStorage.setItem('viberails_history_sidebar_open', '1');
        const rows = Array.from({ length: 45 }, (_, index) => ({
            id: `session-${index}`, cli: index === 44 ? 'codex' : 'claude',
            environmentName: index === 44 ? 'Review <&>' : null,
            workingDirectory: 'C:/fixture', projectDisplayName: 'Fixture',
            startedUTC: new Date(Date.now() - index * 60000).toISOString(),
            endedUTC: index === 0 ? null : new Date(Date.now() - index * 30000).toISOString(), exitCode: index === 44 ? 2 : 0,
            inputText: index === 44 ? 'You are working on kanban card…' : `Chat ${index}`,
            sessionDisplayName: index === 44 ? 'You are working on kanban card…' : null,
            boardCards: index === 44 ? [{ id: 'card', key: 'VB-M66G2-64', title: 'History filters <img src=x onerror=alert(1)>' }] : []
        }));
        window.historyCalls = [];
        const app = {
            data: { environments: [{ id: 1, cli: 'codex', name: 'Review <&>' }, { id: 2, cli: 'claude', name: 'Review <&>' }],
                configs: { rootPath: 'C:/fixture' } },
            getCliBrand, getProjectNameFromPath: () => 'Fixture',
            showError: message => { throw new Error(message); }, showToast() {},
            async apiCall(url) {
                window.historyCalls.push(url);
                const parsed = new URL(url, location.origin);
                if (parsed.pathname.endsWith('/board/cards/link-candidates')) {
                    const card = { ...rows[44].boardCards[0], boardName: 'VibeRails', columnName: 'In Progress', isCurrentProject: true };
                    const query = (parsed.searchParams.get('q') || '').toLowerCase();
                    return { cards: !query || ['vb-64', 'history', 'filters'].some(word => query.includes(word)) ? [card] : [] };
                }
                const page = Number(parsed.searchParams.get('page') || 1);
                const size = Number(parsed.searchParams.get('pageSize') || 20);
                return { items: rows.slice((page - 1) * size, page * size) };
            }
        };
        const root = document.querySelector('#fixture');
        root.innerHTML = ChatHistorySidebar.renderHtml();
        const element = root.querySelector('.ch-sidebar');
        element.style.cssText = 'width:min(360px,calc(100vw - 24px));height:calc(100vh - 24px);';
        window.historySidebar = new ChatHistorySidebar(app);
        window.historySidebar.mount(root, { onToggle: open => {
            element.classList.toggle('ch-sidebar-collapsed', !open);
            root.classList.toggle('vb-history-under', !open);
        } });
    });
    await expect(page.locator('.ch-item').first()).toBeVisible();
}

test('Actions use the VibeRails logo in expanded and collapsed history', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 1280, height: 960 });
    await openHistory(page);
    await page.evaluate(async () => {
        const root = document.querySelector('#fixture');
        root.classList.add('vb-terminal-focus-layout');
        root.style.height = 'calc(100vh - 24px)';
        document.querySelector('.ch-sidebar').style.width = '';
        const shell = { cli: 'Shell', workingDirectory: 'C:/fixture', projectDisplayName: 'Fixture',
            startedUTC: new Date(Date.now() - 480000).toISOString(), endedUTC: new Date(Date.now() - 420000).toISOString() };
        historySidebar.app.apiCall = async () => ({ items: [
            { ...shell, id: 'scan', isAction: true, sessionDisplayName: 'Action: Code quality scan · Linked commits, minimum C', exitCode: 1 },
            { ...shell, id: 'renamed', isAction: true, sessionDisplayName: 'Check release build' },
            { ...shell, id: 'legacy', sessionDisplayName: 'Action: Rules check' },
            { ...shell, id: 'terminal', isAction: false, sessionDisplayName: 'Action: My terminal' },
            { ...shell, id: 'prompt', inputText: 'Action: Shell prompt' },
            { ...shell, id: 'agent', cli: 'Claude', sessionDisplayName: 'Action: Review findings' }
        ] });
        await historySidebar._load();
    });
    const logos = page.locator('.ch-item-icon img[alt="VibeRails"]');
    await expect(logos).toHaveCount(3);
    for (const id of ['scan', 'renamed', 'legacy']) {
        const logo = page.locator(`[data-id="${id}"] img.ch-item-logo`);
        await expect(logo).toHaveAttribute('src', 'assets/img/logo.png');
        await expect.poll(() => logo.evaluate(img => img.naturalWidth)).toBeGreaterThan(0);
    }
    await expect(page.locator('[data-id="scan"] .ch-item-meta')).toContainText('Exit 1');
    await expect(page.locator('[data-id="terminal"] .fa-terminal')).toBeVisible();
    await expect(page.locator('[data-id="prompt"] .fa-terminal')).toBeVisible();
    await expect(page.locator('[data-id="agent"] img.ch-item-logo')).toHaveAttribute('alt', 'Claude');
    await page.locator('.ch-sidebar').screenshot({ path: testInfo.outputPath('history-actions.png') });
    await page.getByRole('button', { name: 'Collapse chat history' }).click();
    await expect(page.locator('[data-id="scan"] .ch-item-name')).toBeHidden();
    await expect(page.locator('[data-id="scan"] img[alt="VibeRails"]')).toBeVisible();
    await page.locator('.ch-sidebar').screenshot({ path: testInfo.outputPath('history-actions-collapsed.png') });
});

test('Automation lifecycle refreshes remove provisional wrapper rows and preserve real chat icons', async ({ page }) => {
    await openHistory(page);
    await page.evaluate(async () => {
        const { TerminalController } = await import('/js/modules/terminal-multitab.js');
        const sidebar = historySidebar;
        const base = {
            startedUTC: new Date().toISOString(), endedUTC: null,
            workingDirectory: 'C:/fixture', projectDisplayName: 'Fixture',
            boardCards: [{ id: 'card', key: 'VB-1', title: 'Same card' }]
        };
        const chat = { ...base, id: 'chat', cli: 'Codex' };
        const shell = { ...base, id: 'shell', cli: 'Shell', boardCards: [], sessionDisplayName: 'My terminal' };
        window.automationLinked = false;
        sidebar.app.apiCall = async url => {
            if (url.endsWith('/wrapper')) return { ...base, id: 'wrapper', cli: 'Shell', isAutomation: automationLinked };
            if (url.endsWith('/worker')) return { ...base, id: 'worker', cli: 'Codex', isAutomation: true };
            return { items: [chat, shell] };
        };
        await sidebar._load();
        const controller = new TerminalController(sidebar.app);
        controller.manager = { historySidebar: sidebar, tabs: new Map(), refreshAutomationTabs: async () => {} };
        controller.rememberTabLaunch = () => {};
        window.historyEventHandlers = new Map();
        controller.bindSessionEvents({ on: (name, handler) => historyEventHandlers.set(name, handler) });
        // Model session_started winning the race with saving the wrapper's JobRunId.
        historyEventHandlers.get('session_started')({ sessionId: 'wrapper' });
    });
    const chatIcon = page.locator('.ch-item[data-id="chat"] img.ch-item-logo');
    await expect(chatIcon).toHaveAttribute('alt', 'Codex');
    await expect(page.locator('.ch-item[data-id="wrapper"] .fa-terminal')).toBeVisible();

    await page.evaluate(async () => {
        window.automationLinked = true;
        await historyEventHandlers.get('automation_terminal_started')({ tabId: 'auto', sessionId: 'wrapper', jobName: 'Review' });
        historyEventHandlers.get('session_started')({ sessionId: 'worker' });
    });
    await expect(page.locator('.ch-item[data-id="wrapper"]')).toHaveCount(0);
    await expect(page.locator('.ch-item[data-id="worker"]')).toHaveCount(0);
    await expect(chatIcon).toHaveAttribute('alt', 'Codex');
    await expect(page.locator('.ch-item[data-id="shell"] .fa-terminal')).toBeVisible();

    await page.evaluate(async () => {
        historySidebar._softRefreshSessionIds.add('wrapper');
        historySidebar._softRefreshSessionIds.add('worker');
        await historySidebar._runSoftRefresh();
        await historySidebar._load();
    });
    await expect(page.locator('.ch-item')).toHaveCount(2);
    await expect(chatIcon).toHaveAttribute('alt', 'Codex');
});

test('long terminal titles leave room for the full status on normal-width tabs', async ({ page }) => {
    await openHistory(page);
    await page.evaluate(async () => {
        const { TabStatusController } = await import('/js/modules/terminal-tab-status.js');
        const panel = document.createElement('div');
        panel.id = 'vb-terminal-panel';
        document.querySelector('#fixture').append(panel);
        for (const [name, width, ready] of [['thinking', 260, false], ['ready', 260, true], ['compact', 200, false]]) {
            const item = document.createElement('div');
            item.className = 'vb-terminal-tab-item';
            item.style.cssText = `width:${width}px; height:52px; flex:none`;
            const button = document.createElement('button');
            button.className = 'vb-terminal-tab-button';
            item.append(button);
            panel.append(item);
            const state = { label: 'A very long terminal title that needs to be truncated' };
            const status = new TabStatusController(state, { item, button }, { getCliKey: () => 'codex', isActiveTab: () => true });
            status.render();
            status.onSocketOpen();
            status.onTerminalData('\r');
            if (ready) status.onSessionIdle();
            item.dataset.testStatus = name;
        }
    });
    for (const [name, label] of [['thinking', 'Thinking'], ['ready', 'Ready']]) {
        const tab = page.locator(`[data-test-status="${name}"]`);
        const status = tab.locator('.vb-tab-status-text');
        await expect(status).toHaveText(label);
        await expect(status).toBeVisible();
        const layout = await tab.evaluate(item => {
            const text = item.querySelector('.vb-tab-status-text');
            const title = item.querySelector('.vb-terminal-tab-label');
            const icon = item.querySelector('.vb-tab-status-icon');
            return { textWidth: text.clientWidth, textContentWidth: text.scrollWidth,
                titleWidth: title.clientWidth, titleContentWidth: title.scrollWidth,
                iconRight: icon.getBoundingClientRect().right, tabRight: item.getBoundingClientRect().right };
        });
        expect(layout.textWidth).toBeGreaterThanOrEqual(layout.textContentWidth);
        expect(layout.titleWidth).toBeLessThan(layout.titleContentWidth);
        expect(layout.iconRight).toBeLessThanOrEqual(layout.tabRight);
    }
    await expect(page.locator('[data-test-status="compact"] .vb-tab-status-text')).toBeHidden();
    await expect(page.locator('[data-test-status="compact"] .vb-tab-status-icon')).toBeVisible();
});

test('a server title refresh also renames its live terminal tab and preserves its status', async ({ page }) => {
    await openHistory(page);
    await page.evaluate(async () => {
        const { TerminalController, TerminalManager } = await import('/js/modules/terminal-multitab.js');
        const { TabStatusController } = await import('/js/modules/terminal-tab-status.js');
        const app = historySidebar.app;
        historySidebar.destroy();
        const manager = new TerminalManager(app, document.querySelector('#fixture'));
        manager.syncHistoryPanelState = () => {};
        manager.activeTabId = 'selected';
        for (const [id, sessionId] of [['selected', 'session-1'], ['background', 'session-0']]) {
            const item = document.createElement('div');
            const button = document.createElement('button');
            button.id = `title-tab-${id}`;
            item.append(button);
            document.querySelector('#fixture').append(item);
            const state = { id, sessionId, hasActiveSession: true, label: 'Codex', title: 'Codex Terminal',
                ui: { item, button } };
            const statusController = new TabStatusController(state, state.ui, {
                getCliKey: () => 'codex', isActiveTab: () => id === manager.activeTabId
            });
            const tab = { state, instance: { statusController } };
            manager.tabs.set(id, tab);
            manager.renderTabButton(tab);
            statusController.onSocketOpen();
            statusController.onTerminalData('\r');
        }
        const controller = new TerminalController(app);
        controller.manager = manager;
        controller._initChatHistorySidebar(document.querySelector('#fixture'));
        window.historySidebar = manager.historySidebar;
        const handlers = new Map();
        controller.bindSessionEvents({ on: (type, handler) => handlers.set(type, handler) });
        const originalApiCall = app.apiCall;
        const named = item => item.id === 'session-0' ? { ...item, sessionDisplayName: 'Diagnose backup failures',
            sessionTitleGenerated: true } : item;
        app.apiCall = async url => url === '/api/v1/chatHistory/session-0'
            ? named({ id: 'session-0', cli: 'codex', startedUTC: new Date().toISOString() })
            : { items: (await originalApiCall(url)).items.map(named) };
        handlers.get('session_title_updated')({ sessionId: 'session-0' });
        window.titleManager = manager;
    });
    const background = page.locator('#title-tab-background');
    await expect(background.locator('.vb-terminal-tab-label')).toHaveText('Diagnose backup failures');
    await expect(background).toHaveAttribute('title', /Diagnose backup failures/);
    await expect(background.locator('.vb-spinner')).toHaveCount(1);
    await expect(page.locator('#title-tab-selected .vb-terminal-tab-label')).toHaveText('Codex');
    await expect(page.locator('.ch-item-name').filter({ hasText: 'Diagnose backup failures' })).toBeVisible();
    expect(await page.evaluate(() => titleManager.activeTabId)).toBe('selected');
});

test('titles fill the card width without blank rows and collapse to icons only', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 390, height: 900 });
    await openHistory(page);
    await page.evaluate(() => {
        const root = document.querySelector('#fixture');
        root.classList.add('vb-terminal-focus-layout');
        root.style.height = 'calc(100vh - 24px)';
        document.querySelector('.ch-sidebar').style.width = '';
        const base = historySidebar.allItems[0];
        historySidebar.allItems = [
            { ...base, id: 'short', sessionDisplayName: 'Discuss deployment card', boardCards: [
                { id: 'card', key: 'VB-ABCDE-56', displayId: 'VIBE-56', title: 'Deployment' }
            ] },
            { ...base, id: 'long', endedUTC: base.startedUTC,
                sessionDisplayName: 'Diagnose DigitalOcean deployment and implement Azure DevOps Board integration with shared storage helpers and tests' },
            { ...base, id: 'resumed', sessionDisplayName: 'Implement Azure DevOps Board Pull Integration',
                parentSessionId: 'short', parentSessionCli: 'codex', environmentName: 'Review', boardCards: [
                    { id: 'card-a', key: 'VIBE-166', title: 'Storage' },
                    { id: 'card-b', key: 'VIBE-167', title: 'Integration' }
                ] }
        ];
        historySidebar.hasMore = false;
        historySidebar._renderItems();
    });
    for (const width of [268, 360]) {
        await page.locator('#fixture').evaluate((root, width) => root.style.setProperty('--ch-sidebar-width', `${width}px`), width);
        await expect.poll(async () => Math.round((await page.locator('.ch-sidebar').boundingBox()).width)).toBe(width);
        const rows = await page.locator('.ch-item').evaluateAll(items => items.map(item => {
            const title = item.querySelector('.ch-item-name');
            const details = item.querySelector('.ch-item-body');
            const rect = title.getBoundingClientRect();
            return { titleWidth: rect.width, detailsWidth: details.getBoundingClientRect().width,
                titleHeight: rect.height, lineHeight: parseFloat(getComputedStyle(title).lineHeight),
                titleBottom: rect.bottom, detailsTop: details.getBoundingClientRect().top };
        }));
        for (const row of rows) {
            expect(Math.abs(row.titleWidth - row.detailsWidth)).toBeLessThan(1);
            expect(row.detailsTop - row.titleBottom).toBeGreaterThanOrEqual(7);
            expect(row.detailsTop - row.titleBottom).toBeLessThanOrEqual(9);
            expect(row.titleHeight).toBeLessThanOrEqual(row.lineHeight * 4 + 1);
        }
        expect(rows[0].titleHeight).toBeLessThanOrEqual(rows[0].lineHeight + 1);
        expect(rows[1].titleHeight).toBeGreaterThan(rows[1].lineHeight * 2);
        await expect(page.locator('[data-id="long"] .ch-item-name')).toHaveText(/shared storage helpers and tests$/);
        await page.locator('.ch-sidebar').screenshot({ path: testInfo.outputPath(`history-titles-${width}.png`) });
    }
    await page.getByRole('button', { name: 'Collapse chat history' }).click();
    await expect.poll(async () => Math.round((await page.locator('.ch-sidebar').boundingBox()).width)).toBe(44);
    for (const item of await page.locator('.ch-item').all()) {
        await expect(item.locator('.ch-item-name')).toBeHidden();
        await expect(item.locator('.ch-item-meta')).toBeHidden();
        await expect(item.locator('.ch-item-actions')).toBeHidden();
        await expect(item.locator('.ch-item-icon')).toBeVisible();
        expect((await item.boundingBox()).height).toBeLessThanOrEqual(36);
    }
    await page.locator('.ch-sidebar').screenshot({ path: testInfo.outputPath('history-collapsed-icons.png') });
    await page.getByRole('button', { name: 'Expand chat history' }).click();
    await expect.poll(async () => Math.round((await page.locator('.ch-sidebar').boundingBox()).width)).toBe(360);
    await expect(page.locator('[data-id="resumed"] .ch-item-name')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Jump to parent chat' })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
    await page.locator('[data-id="resumed"] .ch-item-menu-btn').click();
    await expect(page.locator('[data-action="get-session"]')).toBeVisible();
});

test('collapsed history keeps scrolled session icons below its fixed label', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 1280, height: 600 });
    await openHistory(page);
    await page.evaluate(() => {
        const root = document.querySelector('#fixture');
        root.classList.add('vb-terminal-focus-layout');
        root.style.height = 'calc(100vh - 24px)';
        document.querySelector('.ch-sidebar').style.width = '';
        historySidebar.body.scrollTop = 600;
    });
    expect(await page.locator('.ch-sidebar-body').evaluate(body => body.scrollTop)).toBeGreaterThan(0);
    await page.getByRole('button', { name: 'Collapse chat history' }).click();
    await expect.poll(async () => Math.round((await page.locator('.ch-sidebar').boundingBox()).width)).toBe(44);
    for (const width of [1280, 390]) {
        await page.setViewportSize({ width, height: 600 });
        const label = await page.locator('.ch-sidebar-rail-label').boundingBox();
        const body = await page.locator('.ch-sidebar-body').boundingBox();
        expect(body.y).toBeGreaterThan(label.y + label.height);
        await expect(page.locator('.ch-item-icon').first()).toBeVisible();
        await page.locator('.ch-sidebar').screenshot({ path: testInfo.outputPath(`history-scrolled-rail-${width}.png`) });
    }
    await page.getByRole('button', { name: 'Expand chat history' }).click();
    await expect(page.locator('.ch-item-name').first()).toBeVisible();
});

test('history card links open each associated card with mouse or keyboard after refresh', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 390, height: 680 });
    await openHistory(page);
    await page.evaluate(() => {
        window.cardNavigations = [];
        historySidebar.app.navigate = (view, data) => cardNavigations.push({ view, data });
        historySidebar.allItems = [
            { ...historySidebar.allItems[0], sessionDisplayName: 'Linked history', boardCards: [
                { id: 'card-1', key: 'VB-ABCDE-1', displayId: 'VIBE-72', title: 'History <img src=x onerror=alert(1)>' },
                { id: 'card-2', key: 'VB-FGHIJ-2', title: 'Second card' }
            ] },
            { ...historySidebar.allItems[1], sessionDisplayName: 'Unlinked history', boardCards: [] }
        ];
        historySidebar.hasMore = false;
        historySidebar._renderItems();
        const rows = historySidebar.allItems;
        historySidebar.app.apiCall = async () => ({ items: rows });
    });
    const linked = page.locator('.ch-item').filter({ has: page.getByText('Linked history', { exact: true }) });
    const first = linked.getByRole('button', { name: 'Open Board card VIBE-72 · History', exact: false });
    const second = linked.getByRole('button', { name: 'Open Board card VB-FGHIJ-2 · Second card', exact: true });
    await expect(first).toHaveText('VIBE-72');
    await expect(linked.locator('.ch-card-meta').first()).toHaveAttribute('title', /VB-ABCDE-1/);
    await expect(linked.locator('img[src="x"]')).toHaveCount(0);
    await expect(page.locator('.ch-item').filter({ hasText: 'Unlinked history' }).locator('.ch-card-link')).toHaveCount(0);
    await linked.getByRole('button', { name: 'Actions', exact: true }).click();
    await expect(page.locator('[data-action="get-session"]')).toBeVisible();
    await first.click();
    await expect(page.locator('.ch-context-menu')).not.toHaveClass(/show/);
    await second.focus();
    await page.keyboard.press('Enter');
    // A history redraw replaces the buttons; navigation must still bind to the new elements.
    await page.evaluate(() => historySidebar._renderItems());
    await first.focus();
    await page.keyboard.press('Space');
    await page.evaluate(() => {
        historySidebar.destroy();
        historySidebar.mount(document.querySelector('#fixture'));
    });
    await second.click();
    expect(await page.evaluate(() => cardNavigations)).toEqual([
        { view: 'board', data: { openCardId: 'card-1' } },
        { view: 'board', data: { openCardId: 'card-2' } },
        { view: 'board', data: { openCardId: 'card-1' } },
        { view: 'board', data: { openCardId: 'card-2' } }
    ]);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
    await page.screenshot({ path: testInfo.outputPath('history-card-links.png') });
});

test('combined filters find an older Board chat and escape metadata', async ({ page }, testInfo) => {
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.setViewportSize({ width: 1100, height: 900 });
    await openHistory(page);
    await page.getByRole('button', { name: 'Filters', exact: true }).click();
    await page.locator('[data-llm-filter="codex"]').click();
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await expect(page.locator('.ch-item-name')).toContainText('VB-M66G2-64 · History filters');
    await expect(page.locator('#ch-environment-filter, #ch-board-filter, #ch-status-filter, #ch-card-filter')).toHaveCount(0);
    await page.getByLabel('Find a card').fill('VB-64');
    await expect(page.locator('[data-board-link-card]')).toHaveCount(1);
    await expect(page.locator('#ch-card-results')).toContainText('VibeRails · In Progress');
    await expect(page.locator('#ch-card-results img')).toHaveCount(0);
    await page.getByLabel('Find a card').press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(page.locator('[data-history-card-selection]')).toContainText('VB-M66G2-64');
    await expect(page.locator('#ch-card-results')).toBeHidden();
    await page.getByRole('button', { name: 'This folder' }).click();
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await expect(page.locator('.ch-item-meta')).toContainText('Exit 2');
    await expect(page.locator('.ch-filter-count-badge')).toHaveText('3');
    await expect(page.locator('#ch-filter-results')).toHaveText('1 chat');
    await expect(page.locator('.ch-item img[src="x"]')).toHaveCount(0);
    expect(await page.evaluate(() => historyCalls.some(url => url.includes('page=3')))).toBe(true);
    await page.screenshot({ path: testInfo.outputPath('history-desktop.png') });

    await page.locator('[data-llm-filter="codex"]').click();
    await page.locator('[data-llm-filter="claude"]').click();
    await expect(page.locator('.ch-empty-title')).toHaveText('No matches');
    await page.getByRole('button', { name: 'Clear all' }).click();
    await expect(page.locator('.ch-item')).toHaveCount(45);
    await expect(page.getByRole('button', { name: 'Clear all' })).toBeDisabled();
    expect(errors).toEqual([]);
});

test('narrow layout keeps card results scrollable and remount preserves the selected card', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 390, height: 680 });
    await openHistory(page);
    await page.getByRole('button', { name: 'Filters', exact: true }).click();
    await page.getByLabel('Find a card').fill('history filters');
    await expect(page.locator('[data-board-link-card]')).toHaveCount(1);
    const dimensions = await page.evaluate(() => {
        const drawer = document.querySelector('#ch-filter-drawer-content');
        const body = document.querySelector('#ch-sidebar-body');
        return { drawerHeight: drawer.clientHeight, drawerScroll: drawer.scrollHeight,
            bodyHeight: body.clientHeight, width: document.documentElement.scrollWidth };
    });
    expect(dimensions.drawerScroll).toBeGreaterThanOrEqual(dimensions.drawerHeight);
    expect(dimensions.bodyHeight).toBeGreaterThan(100);
    expect(dimensions.width).toBeLessThanOrEqual(390);
    await page.locator('[data-board-link-card]').click();
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await page.screenshot({ path: testInfo.outputPath('history-narrow.png') });
    await page.evaluate(() => {
        const root = document.querySelector('#fixture');
        historySidebar.destroy();
        historySidebar.mount(root);
    });
    await expect(page.locator('[data-history-card-selection]')).toContainText('VB-M66G2-64');
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await page.getByRole('button', { name: 'Clear card filter' }).click();
    await expect(page.locator('.ch-item')).toHaveCount(45);
    await expect(page.locator('[data-history-card-selection]')).toBeHidden();
});

test('card search leaves history unchanged until selection and handles empty, failed and foreign results', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 390, height: 680 });
    await openHistory(page);
    await page.evaluate(() => {
        const api = historySidebar.app.apiCall;
        historySidebar.app.apiCall = async (url, ...args) => {
            if (!url.includes('/board/cards/link-candidates')) return api(url, ...args);
            const query = new URL(url, location.origin).searchParams.get('q');
            if (query === 'offline') throw new Error('Search unavailable. Try again.');
            if (query === 'missing') return { cards: [] };
            return { cards: Array.from({ length: 50 }, (_, i) => ({ id: `foreign-${i}`, key: `VB-OTHER-${i}`,
                displayId: `VIBE-${i}`, title: 'Other project card <img src=x>', boardName: 'Other board',
                columnName: 'Done', isCurrentProject: false, projectPath: 'C:/source/another-project' })) };
        };
    });
    await page.getByRole('button', { name: 'Filters', exact: true }).click();
    await page.locator('[data-llm-filter="codex"]').click();
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await page.getByLabel('Find a card').fill('missing');
    await expect(page.locator('[data-board-link-status]')).toHaveText('No matching cards.');
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await page.getByLabel('Find a card').fill('offline');
    await expect(page.locator('[data-board-link-status]')).toContainText('Search unavailable');
    await page.getByLabel('Find a card').fill('other words');
    await expect(page.locator('[data-board-link-card]')).toHaveCount(50);
    await expect(page.locator('[data-board-link-status]')).toContainText('Refine your search');
    await expect(page.locator('#ch-card-results')).toContainText('Another project');
    await expect(page.locator('#ch-card-results img')).toHaveCount(0);
    const dimensions = await page.locator('#ch-card-results').evaluate(el => ({ height: el.clientHeight, scroll: el.scrollHeight }));
    expect(dimensions.scroll).toBeGreaterThan(dimensions.height);
    const drawer = await page.locator('#ch-filter-drawer-content').boundingBox();
    const firstResult = await page.locator('[data-board-link-card]').first().boundingBox();
    expect(firstResult.y + firstResult.height).toBeLessThanOrEqual(drawer.y + drawer.height);
    expect((await page.getByLabel('Find a card').boundingBox()).y).toBeGreaterThanOrEqual(drawer.y);
    expect(await page.locator('#ch-sidebar-body').evaluate(el => el.clientHeight)).toBeGreaterThan(100);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
    await page.screenshot({ path: testInfo.outputPath('history-card-dropdown.png') });
    await page.locator('[data-board-link-card="foreign-0"]').click();
    await expect(page.locator('.ch-empty-title')).toHaveText('No matches');
    await page.getByRole('button', { name: 'Clear card filter' }).click();
    await expect(page.locator('.ch-item')).toHaveCount(1);
    await expect(page.locator('[data-llm-filter="codex"]')).toHaveAttribute('aria-pressed', 'true');
    await page.getByLabel('Find a card').press('Escape');
    await expect(page.locator('#ch-card-results')).toBeHidden();
});

test('late card searches cannot reopen the dropdown or reach a replacement sidebar', async ({ page }) => {
    await openHistory(page);
    await page.evaluate(() => {
        window.pendingCards = [];
        const api = historySidebar.app.apiCall;
        historySidebar.app.apiCall = (url, ...args) => {
            if (!url.includes('/board/cards/link-candidates')) return api(url, ...args);
            return new Promise(resolve => pendingCards.push({ resolve, signal: args[2].signal }));
        };
    });
    await page.getByRole('button', { name: 'Filters', exact: true }).click();
    await page.getByLabel('Find a card').focus();
    await expect.poll(() => page.evaluate(() => pendingCards.length)).toBe(1);
    await page.getByLabel('Find a card').press('Escape');
    await page.evaluate(() => pendingCards[0].resolve({ cards: [{ id: 'late', key: 'VIBE-1', title: 'Late' }] }));
    await expect(page.locator('#ch-card-results')).toBeHidden();
    await expect(page.locator('[data-board-link-card]')).toHaveCount(0);
    await page.getByLabel('Find a card').fill('next query');
    await expect.poll(() => page.evaluate(() => pendingCards.length)).toBe(2);
    await page.evaluate(() => {
        const root = document.querySelector('#fixture');
        historySidebar.destroy();
        root.innerHTML = historySidebar.constructor.renderHtml();
        historySidebar.mount(root);
        pendingCards[1].resolve({ cards: [{ id: 'stale', key: 'VIBE-2', title: 'Stale' }] });
    });
    expect(await page.evaluate(() => pendingCards.every(call => call.signal.aborted))).toBe(true);
    await expect(page.locator('[data-board-link-card]')).toHaveCount(0);
    await expect(page.locator('#ch-card-results')).toBeHidden();
});

const { test, expect } = require('./fixtures');

test('retired MCP Explorer assets and proxy routes return 404 while /mcp still accepts initialization', async ({ context }) => {
    const api = context.request;
    for (const path of [
        '/mcp-remote.html',
        '/js/modules/mcp-controller.js',
        '/js/modules/mcp-client-setup.js',
        '/js/modules/terminal-snapshot-renderer.js',
        '/api/v1/mcp/status',
        '/api/v1/mcp/tools'
    ]) {
        expect((await api.get(path)).status(), path).toBe(404);
    }
    for (const path of ['/api/v1/mcp/inspect', '/api/v1/mcp/tools/list_board_columns']) {
        expect((await api.post(path, { data: {} })).status(), path).toBe(404);
    }

    const headers = { Accept: 'application/json, text/event-stream' };
    const init = await api.post('/mcp', {
        headers,
        data: {
            jsonrpc: '2.0', id: 1, method: 'initialize',
            params: { protocolVersion: '2025-11-25', capabilities: {}, clientInfo: { name: 'dashboard-test', version: '1' } }
        }
    });
    const session = init.headers()['mcp-session-id'];
    try {
        expect(init.status()).toBe(200);
        expect(await init.text()).toContain('viberails-mcp');
    } finally {
        if (session) await api.delete('/mcp', { headers: { ...headers, 'Mcp-Session-Id': session } });
    }
});

test('dashboard entry points serve fresh matching CSP nonces', async ({ page, context }) => {
    test.setTimeout(60000);
    // The page adds its tab header to backend API calls; global fixture headers would
    // also reach Google Fonts and cause its CORS preflight to fail in a fresh browser.
    await context.setExtraHTTPHeaders({});
    const nonces = new Set();
    for (const path of ['/', '/index.html', '/git-guard']) {
        const response = await context.request.get(path);
        expect(response.ok(), `${path}: HTTP ${response.status()}`).toBe(true);
        const policy = response.headers()['content-security-policy'];
        const nonce = policy.match(/script-src 'self' 'nonce-([^']+)'/)[1];
        expect(policy).toContain("connect-src 'self';");
        const html = await response.text();
        expect(html).not.toContain('{{VIBERAILS_CSP_NONCE}}');
        expect([...html.matchAll(/<script nonce="([^"]+)"/g)].map(match => match[1])).toEqual([nonce, nonce]);
        expect(nonces.has(nonce)).toBe(false);
        nonces.add(nonce);
    }
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
        window.cspViolations = [];
        document.addEventListener('securitypolicyviolation', event => window.cspViolations.push(event.effectiveDirective));
    });
    await page.goto('/');
    await page.waitForFunction(() => window.app?.data?.configs?.rootPath && document.querySelector('#app-content [data-view]'));
    await page.evaluate(async () => {
        await document.fonts.ready;
        await document.fonts.load('16px Lato');
    });
    expect(await page.evaluate(() => document.fonts.check('16px Lato'))).toBe(true);
    expect(await page.evaluate(() => window.cspViolations)).toEqual([]);
    expect(errors).toEqual([]);
    expect(await page.evaluate(async () => {
        const { isParentMessage } = await import('/js/modules/parent-message.js');
        return new Promise(resolve => {
            const frame = document.createElement('iframe');
            frame.sandbox = 'allow-scripts';
            window.addEventListener('message', function receive(event) {
                if (event.source !== frame.contentWindow || event.data !== 'forged-parent') return;
                window.removeEventListener('message', receive);
                resolve(isParentMessage(event));
                frame.remove();
            });
            frame.srcdoc = '<script nonce="' + window.__viberails_NONCE__ + '">window.length = 1; window[0] = window.parent; window.parent.postMessage("forged-parent", "*");<\/script>';
            document.body.append(frame);
        });
    })).toBe(false);
    await page.evaluate(() => {
        const script = document.createElement('script');
        script.textContent = 'window.unexpectedInlineScript = true';
        document.body.append(script);
        void fetch('https://example.invalid/blocked').catch(() => {});
    });
    await expect.poll(() => page.evaluate(() => window.cspViolations)).toContain('script-src-elem');
    await expect.poll(() => page.evaluate(() => window.cspViolations)).toContain('connect-src');
    expect(await page.evaluate(() => window.unexpectedInlineScript)).toBeUndefined();
});

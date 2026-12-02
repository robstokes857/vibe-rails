const TERMINAL_CONTEXT = [
    'VIBERAILS_TOOL_API_BASE', 'VIBERAILS_TOOL_SESSION_TOKEN', 'VIBERAILS_TOOL_TAB_TOKEN',
    'VIBERAILS_TOOL_CURRENT_TAB_ID', 'VIBERAILS_TOOL_CURRENT_SESSION_ID',
    'VIBERAILS_LLM_PROXY_BASE', 'VIBERAILS_LLM_PROXY_SESSION_TOKEN',
    'VIBERAILS_LLM_PROXY_TAB_TOKEN', 'VIBERAILS_LLM_PROXY_SESSION_ID'
];

/** Build only local stdio configuration. Explorer endpoints and headers never participate. */
export function vscodeMcpSetup(setup) {
    if (!setup?.command || setup.error) throw new Error(setup?.error || 'Client setup is unavailable. Update VibeRails and try again.');
    if (!Array.isArray(setup.args) || setup.args.length !== 1 || setup.args[0] !== 'mcp'
        || typeof setup.projectPath !== 'string' || !setup.projectPath) throw new Error('Client setup is incomplete.');
    const server = {
        type: 'stdio', command: setup.command, args: ['mcp'], cwd: setup.projectPath,
        env: Object.fromEntries(TERMINAL_CONTEXT.map(key => [key, '']))
    };
    return {
        installUrl: `vscode:mcp/install?${encodeURIComponent(JSON.stringify({ name: 'viberails-mcp', ...server }))}`,
        configuration: JSON.stringify({ mcpServers: { 'viberails-mcp': { ...server, tools: ['*'] } } }, null, 2)
    };
}

/** Bind the local setup disclosure. Stale requests never update a replacement view. */
export function bindMcpClientSetup(root, fetchStatus) {
    const trigger = root.querySelector('[data-mcp-setup-toggle]');
    const panel = root.querySelector('[data-mcp-setup]');
    const status = panel.querySelector('[data-mcp-setup-status]');
    const manual = panel.querySelector('[data-mcp-setup-manual]');
    const output = panel.querySelector('[data-mcp-setup-json]');
    const install = panel.querySelector('[data-mcp-setup-install]');
    const open = panel.querySelector('[data-mcp-setup-open]');
    const retry = panel.querySelector('[data-mcp-setup-retry]');
    const abort = new AbortController();
    const options = { signal: abort.signal };
    let loading = false;
    const embedded = typeof window.__viberails_openMcpServers__ === 'function';
    open.hidden = !embedded;
    install.hidden = embedded;
    panel.querySelector('[data-mcp-setup-browser]').hidden = embedded;

    async function load() {
        if (loading) return;
        loading = true;
        status.textContent = 'Loading connection details…';
        retry.hidden = true;
        manual.hidden = true;
        install.removeAttribute('href');
        try {
            const response = await fetchStatus(abort.signal);
            if (abort.signal.aborted) return;
            const setup = vscodeMcpSetup(response.clientSetup);
            output.value = setup.configuration;
            install.href = setup.installUrl;
            manual.hidden = false;
            status.textContent = `Project: ${response.clientSetup.projectPath}`;
        } catch (error) {
            if (abort.signal.aborted) return;
            status.textContent = error.message;
            retry.hidden = false;
        } finally { loading = false; }
    }

    trigger.addEventListener('click', () => {
        panel.hidden = !panel.hidden;
        trigger.setAttribute('aria-expanded', String(!panel.hidden));
        if (!panel.hidden) void load();
    }, options);
    retry.addEventListener('click', () => void load(), options);
    open.addEventListener('click', () => window.__viberails_openMcpServers__(), options);
    panel.querySelector('[data-mcp-setup-copy]').addEventListener('click', async () => {
        try {
            await navigator.clipboard.writeText(output.value);
            if (!abort.signal.aborted) status.textContent = 'Configuration copied. Merge it into your Copilot configuration.';
        } catch {
            if (abort.signal.aborted) return;
            output.focus();
            output.select();
            status.textContent = 'Copy the selected configuration with your keyboard.';
        }
    }, options);
    return () => abort.abort();
}

export const VSCODE_EXTENSION_URI = 'vscode:extension/viberails.vscode-viberails';

/** One local connection action; the installed extension supplies its own MCP server. */
export function bindMcpClientSetup(root) {
    const link = root.querySelector('[data-mcp-vscode-connect]');
    link.href = VSCODE_EXTENSION_URI;
    const openChat = window.__viberails_openMcpChat__;
    if (typeof openChat !== 'function') return () => {};

    link.textContent = 'Open VS Code Chat';
    const onClick = event => {
        event.preventDefault();
        openChat();
    };
    link.addEventListener('click', onClick);
    return () => link.removeEventListener('click', onClick);
}

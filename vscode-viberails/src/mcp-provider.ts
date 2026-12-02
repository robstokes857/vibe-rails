import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';

export const MCP_PROVIDER_ID = 'viberails.mcp';

/** Match InstalledVibeRails: callbacks prefer the fixed per-user install. */
export function resolveMcpExecutable(install: string, bundled: () => string): string | undefined {
    for (const candidate of [() => install, bundled]) {
        try {
            const executable = candidate();
            if (path.isAbsolute(executable) && fs.statSync(executable).isFile()) return executable;
        } catch { /* A missing install can fall back to this extension's bundle. */ }
    }
    return undefined;
}

/** Blank values survive both editor-managed launches and Copilot forwarding. */
export function mcpEnvironment(environment: NodeJS.ProcessEnv): Record<string, string> {
    const keys = new Set([
        'VIBERAILS_TOOL_API_BASE', 'VIBERAILS_TOOL_SESSION_TOKEN', 'VIBERAILS_TOOL_TAB_TOKEN',
        'VIBERAILS_TOOL_CURRENT_TAB_ID', 'VIBERAILS_TOOL_CURRENT_SESSION_ID',
        'VIBERAILS_LLM_PROXY_BASE', 'VIBERAILS_LLM_PROXY_SESSION_TOKEN',
        'VIBERAILS_LLM_PROXY_TAB_TOKEN', 'VIBERAILS_LLM_PROXY_SESSION_ID',
        ...Object.keys(environment).filter(key => key.toUpperCase().startsWith('VIBERAILS_'))
    ]);
    return Object.fromEntries([...keys].map(key => [key, '']));
}

/** Each workspace folder has an explicit identity; editor focus never retargets a server. */
export function mcpDefinitions(
    folders: readonly vscode.WorkspaceFolder[], trusted: boolean, executable: string | undefined,
    environment: NodeJS.ProcessEnv = process.env,
): vscode.McpStdioServerDefinition[] {
    if (!trusted || !executable) return [];
    let version: string;
    try {
        const stat = fs.statSync(executable);
        // A content-change token, not the extension's version: the install can differ.
        version = `${stat.size}-${stat.mtimeMs}`;
    } catch { return []; }
    return folders.filter(folder => folder.uri.scheme === 'file' || folder.uri.scheme === 'vscode-remote')
        .map(folder => {
            const sameName = folders.filter(other => other.name === folder.name).length > 1;
            const label = `VibeRails (${sameName ? folder.uri.fsPath : folder.name})`;
            const definition = new vscode.McpStdioServerDefinition(label, executable, ['mcp'], mcpEnvironment(environment), version);
            definition.cwd = folder.uri;
            return definition;
        });
}

/** Publish existing stdio servers without starting a backend or changing MCP config files. */
export function registerMcpProvider(context: vscode.ExtensionContext, bundled: () => string): void {
    const install = path.join(os.homedir(), '.vibe_rails', process.platform === 'win32' ? 'vb.exe' : 'vb');
    const changed = new vscode.EventEmitter<void>();
    const notify = () => changed.fire();
    const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(path.dirname(install), path.basename(install)));
    context.subscriptions.push(changed, watcher,
        watcher.onDidCreate(notify), watcher.onDidChange(notify), watcher.onDidDelete(notify),
        vscode.workspace.onDidChangeWorkspaceFolders(notify),
        vscode.workspace.onDidGrantWorkspaceTrust(notify),
        vscode.lm.registerMcpServerDefinitionProvider(MCP_PROVIDER_ID, {
            onDidChangeMcpServerDefinitions: changed.event,
            provideMcpServerDefinitions() {
                return mcpDefinitions(vscode.workspace.workspaceFolders ?? [], vscode.workspace.isTrusted,
                    resolveMcpExecutable(install, bundled));
            }
        }));
}

import * as assert from 'assert/strict';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import { mcpDefinitions, mcpEnvironment, resolveMcpExecutable } from '../../mcp-provider';

suite('MCP provider', () => {
    let directory: string;
    let executable: string;
    setup(() => {
        directory = fs.mkdtempSync(path.join(os.tmpdir(), 'viberails-mcp-'));
        executable = path.join(directory, 'vb.exe');
        fs.writeFileSync(executable, 'test binary');
    });
    teardown(() => fs.rmSync(directory, { recursive: true, force: true }));

    test('prefers the install and uses only an existing absolute fallback', () => {
        assert.equal(resolveMcpExecutable(executable, () => { throw new Error('unused'); }), executable);
        assert.equal(resolveMcpExecutable(path.join(directory, 'missing'), () => executable), executable);
        assert.equal(resolveMcpExecutable('vb.exe', () => 'vb'), undefined);
        assert.equal(resolveMcpExecutable(directory, () => { throw new Error('missing bundle'); }), undefined);
    });

    test('each folder remains explicit, including duplicate names and unusual paths', () => {
        const folder = (name: string, suffix: string, index: number): vscode.WorkspaceFolder => ({
            name, index, uri: vscode.Uri.file(path.join(directory, suffix))
        });
        const folders = [folder('same', 'a space “quote”', 0), folder('same', 'other', 1)];
        const definitions = mcpDefinitions(folders, true, executable, {});
        assert.equal(definitions.length, 2);
        assert.notEqual(definitions[0].label, definitions[1].label);
        assert.deepEqual(definitions.map(d => d.cwd?.fsPath), folders.map(f => f.uri.fsPath));
        assert.deepEqual(definitions[0].args, ['mcp']);
        assert.equal(definitions[0].command, executable);
        assert.deepEqual(mcpDefinitions(folders, false, executable), []);
        assert.deepEqual(mcpDefinitions([], true, executable), []);
        assert.deepEqual(mcpDefinitions(folders, true, undefined), []);
        assert.deepEqual(mcpDefinitions([{ ...folders[0], uri: vscode.Uri.parse('memfs:/repo') }], true, executable), []);
    });

    test('labels stay unique for case-only names and paths without exposing full paths', () => {
        const folders = ['API', 'api', 'API'].map((name, index) => ({
            name, index, uri: vscode.Uri.parse(`vscode-remote://ssh-remote+fixture/work/${index === 0 ? 'API' : index === 1 ? 'api' : 'other'}`)
        }));
        const definitions = mcpDefinitions(folders, true, executable, {});
        assert.equal(new Set(definitions.map(d => d.label.toLowerCase())).size, folders.length);
        assert.deepEqual(definitions.map(d => d.label), ['VibeRails (API)', 'VibeRails (api) [2]', 'VibeRails (API) [3]']);
        assert.deepEqual(definitions.map(d => d.cwd?.toString()), folders.map(f => f.uri.toString()));
        assert.deepEqual(mcpDefinitions([...folders].reverse(), true, executable, {}).map(d => d.label),
            definitions.map(d => d.label).reverse());
    });

    test('clears inherited terminal identity and credentials without exposing unrelated secrets', () => {
        const environment = mcpEnvironment({
            VIBERAILS_TOOL_CURRENT_SESSION_ID: 'wrong-session',
            VIBERAILS_LLM_PROXY_TAB_TOKEN: 'secret',
            viberails_custom_context: 'also-clear',
            OPENAI_API_KEY: 'not part of the definition'
        });
        assert.equal(environment.VIBERAILS_TOOL_CURRENT_SESSION_ID, '');
        assert.equal(environment.VIBERAILS_LLM_PROXY_TAB_TOKEN, '');
        assert.equal(environment.viberails_custom_context, '');
        assert.equal(environment.VIBERAILS_TOOL_API_BASE, '');
        assert.equal(environment.OPENAI_API_KEY, undefined);
        assert.ok(Object.values(environment).every(value => value === ''));
    });

    test('a changed selected binary invalidates the tool version', () => {
        const folders = [{ name: 'repo', index: 0, uri: vscode.Uri.file(directory) }];
        const first = mcpDefinitions(folders, true, executable)[0].version;
        fs.appendFileSync(executable, '-updated');
        assert.notEqual(mcpDefinitions(folders, true, executable)[0].version, first);
    });

    test('VS Code discovers the registered server and calls a real read-only Board tool', async function () {
        if (process.env.VIBERAILS_MCP_SMOKE !== '1') this.skip();
        const extension = vscode.extensions.getExtension('viberails.vscode-viberails');
        assert.ok(extension);
        await extension.activate();
        await vscode.commands.executeCommand('workbench.action.chat.open');
        const workspace = vscode.workspace.workspaceFolders![0];
        assert.equal(fs.existsSync(path.join(workspace.uri.fsPath, 'AGENTS.md')), false, 'use a customer workspace without VibeRails source');
        let tool: vscode.LanguageModelToolInformation | undefined;
        const deadline = Date.now() + 30000;
        while (!tool && Date.now() < deadline) {
            await vscode.commands.executeCommand('workbench.mcp.startServer', '*', { waitForLiveTools: true });
            tool = vscode.lm.tools.find(item => item.name.endsWith('list_board_columns'));
            if (!tool) await new Promise(resolve => setTimeout(resolve, 250));
        }
        assert.ok(tool, `Board tool not discovered; available tools: ${vscode.lm.tools.map(t => t.name).join(', ')}`);
        const result = await vscode.lm.invokeTool(tool.name, { input: {}, toolInvocationToken: undefined });
        const text = result.content.filter(part => part instanceof vscode.LanguageModelTextPart)
            .map(part => (part as vscode.LanguageModelTextPart).value).join('\n');
        assert.ok(text.includes('Board lanes for '), text);
        assert.ok(text.toLowerCase().includes(workspace.uri.fsPath.toLowerCase()), text);
        console.log(`MCP smoke: ${tool.name} returned the intended project's Board lanes.`);
        await vscode.commands.executeCommand('workbench.mcp.stopServer', `${extension.id.toLowerCase()}/VibeRails (${workspace.name})`);
    });
});

import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { spawn } from 'child_process';

async function main(): Promise<void> {
    const extension = path.resolve(__dirname, '../..');
    const executable = process.env.VIBERAILS_VSCODE_CLI
        || path.join(process.env.LOCALAPPDATA || '', 'Programs/Microsoft VS Code/Code.exe');
    if (!path.isAbsolute(executable) || !fs.existsSync(executable)) throw new Error('Set VIBERAILS_VSCODE_CLI to an absolute VS Code executable.');
    const artifacts = path.join(extension, '.vscode-test');
    fs.mkdirSync(artifacts, { recursive: true });
    const profile = fs.mkdtempSync(path.join(artifacts, 'mcp-'));
    const workspace = fs.mkdtempSync(path.join(os.tmpdir(), 'viberails-customer-project-'));
    fs.mkdirSync(path.join(profile, 'User'));
    fs.writeFileSync(path.join(profile, 'User/settings.json'), JSON.stringify({
        'viberails.autoStart': false, 'workbench.startupEditor': 'none', 'chat.mcp.autostart': 'never'
    }));
    const environment = { ...process.env };
    for (const key of Object.keys(environment)) {
        if (key === 'ELECTRON_RUN_AS_NODE' || key.startsWith('VSCODE_') || key.startsWith('VIBERAILS_')) delete environment[key];
    }
    environment.COPILOT_HOME = path.join(profile, 'copilot');
    environment.VIBERAILS_TEST_GREP = 'MCP provider|Webview';
    environment.VIBERAILS_MCP_SMOKE = '1';
    const args = [workspace, '--new-window', '--disable-extensions',
            `--user-data-dir=${profile}`, `--extensions-dir=${path.join(profile, 'extensions')}`,
            `--extensionDevelopmentPath=${extension}`, `--extensionTestsPath=${path.join(extension, 'out/test/suite/index.js')}`,
            '--disable-workspace-trust', '--skip-welcome', '--skip-release-notes', '--disable-updates'];
    const child = spawn(executable, args, { env: environment, shell: false, windowsHide: true, stdio: 'inherit' });
    const code = await new Promise<number>((resolve, reject) => {
        child.once('error', reject);
        child.once('exit', code => resolve(code ?? 1));
    });
    if (code !== 0) throw new Error(`MCP tests exited with code ${code}.`);
}
main().catch(error => { console.error(error); process.exitCode = 1; });

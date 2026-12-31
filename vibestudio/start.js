'use strict';

// The installed binary disables the RunAsNode fuse. The development binary
// still has it, so clear VS Code's terminal setting before launching Electron.
const { spawn } = require('node:child_process');
const env = { ...process.env };
delete env.ELECTRON_RUN_AS_NODE;
const child = spawn(require('electron'), [__dirname, ...process.argv.slice(2)], { env, stdio: 'inherit' });
child.on('exit', code => { process.exitCode = code ?? 1; });

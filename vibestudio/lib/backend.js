'use strict';

const { execFile, spawn } = require('node:child_process');
const os = require('node:os');
const path = require('node:path');
const { addGitFallback } = require('./git-environment');

const PREFIX = 'vs-code-v1=';
const windows = process.platform === 'win32';

// Finder and desktop launchers don't necessarily include the user's CLI installs.
// Read only PATH and run the fixed command in the user's home, never in the project.
let environmentPath;
function loginPath() {
  const shell = process.env.SHELL || (process.platform === 'darwin' ? '/bin/zsh' : '/bin/bash');
  if (windows || !path.isAbsolute(shell)) return process.env.PATH;
  environmentPath ??= new Promise(resolve => {
    const child = execFile(shell, ['-ilc', 'printf "\\nSTUDIO_PATH="; /usr/bin/printenv PATH'],
      { cwd: os.homedir(), timeout: 5000, killSignal: 'SIGKILL', maxBuffer: 256 * 1024 },
      (error, stdout) => resolve((!error && /^STUDIO_PATH=(.+)$/m.exec(stdout)?.[1]) || process.env.PATH));
    child.stdin.end();
  });
  return environmentPath;
}

// Only the existing, single-use bootstrap endpoint on this backend. Never log stdout
// or include a rejected address (or Chromium's loadURL error) in diagnostics.
function bootstrapAddress(value) {
  const url = URL.parse(value);
  if (url?.protocol !== 'http:' || url.hostname !== 'localhost' || !Number(url.port)
      || url.username || url.password || url.pathname !== '/auth/bootstrap'
      || !url.searchParams.get('code') || url.searchParams.size !== 1 || url.hash) return null;
  return url;
}

function readBootstrap(child, timeout = 30000) {
  return new Promise((resolve, reject) => {
    const finish = (url, reason) => {
      pending = '';
      clearTimeout(timer);
      child.off('exit', exited);
      child.stdout.off('data', read);
      child.stdout.resume(); // keep draining without retaining subsequent output
      if (url) resolve(url);
      else reject(new Error(reason || 'Vibe Rails did not provide a valid sign-in link.'));
    };
    const exited = () => finish(null, 'Vibe Rails stopped before it was ready. Try opening the project again.');
    const timer = setTimeout(() => finish(null, 'Vibe Rails took too long to start. Try again.'), timeout);
    let pending = '';
    function read(chunk) {
      const lines = (pending + chunk).split(/\r?\n/);
      pending = lines.pop();
      for (const line of lines) {
        if (line.startsWith(PREFIX)) return finish(bootstrapAddress(line.slice(PREFIX.length)));
      }
      if (pending.length > 65536) finish(null);
    }
    child.once('error', () => finish(null, 'Could not start Vibe Rails. Check the installation.'));
    child.once('exit', exited);
    child.stdout.setEncoding('utf8').on('data', read);
  });
}

function exited(child) {
  return child.exitCode !== null || child.signalCode !== null || !child.pid;
}

function waitForExit(child, timeout) {
  if (exited(child)) return Promise.resolve(true);
  return new Promise(resolve => {
    const done = () => {
      clearTimeout(timer);
      child.off('exit', done);
      resolve(exited(child));
    };
    const timer = setTimeout(done, timeout);
    child.once('exit', done);
  });
}

async function terminate(child) {
  if (exited(child)) return;
  // Windows tab processes are in a job owned by the backend. On Unix, allow
  // the normal SIGTERM handler time to flush recordings before escalating.
  if (!windows) {
    child.kill('SIGTERM');
    if (await waitForExit(child, 3000)) return;
  }
  child.kill('SIGKILL');
  await waitForExit(child, 2000);
}

async function startBackend(executable, folder) {
  if (!path.isAbsolute(executable)) throw new Error('Set VB_PATH to the full path of the Vibe Rails executable.');
  const env = { ...process.env };
  if (!windows) env.PATH = await loginPath();
  if (process.resourcesPath) addGitFallback(env, process.resourcesPath);
  delete env.ELECTRON_RUN_AS_NODE;
  const child = spawn(executable, ['--vs-code-v1', '--owner-pid', String(process.pid)], {
    cwd: folder, env, stdio: ['pipe', 'pipe', 'ignore'], windowsHide: true
  });
  // The backend can exit while a close check or cancellation is being written.
  child.stdin.on('error', () => {});
  try {
    return { child, url: await readBootstrap(child) };
  } catch (error) {
    await terminate(child);
    throw error;
  }
}

// Keep credentials in the project's in-memory session. No renderer-supplied
// URL, redirects, or access to another window's cookies or tab token.
async function request(project, route, body) {
  if (!project.tab || exited(project.child)) return null;
  try {
    const response = await project.session.fetch(project.origin + '/api/v1/' + route, {
      method: body ? 'POST' : 'GET', credentials: 'include', redirect: 'error',
      headers: { viberails_tab: project.tab, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(3500)
    });
    const data = await response.json();
    return response.ok ? data : { error: data?.message || data?.error || 'The request failed.' };
  } catch {
    return null;
  }
}

async function validateProject(project, directory) {
  const result = await request(project, 'git/open-directory', { directory, validateOnly: true });
  if (result?.closeThisWindow !== false || typeof result.directory !== 'string') {
    throw new Error(result?.error || 'Vibe Rails could not check that folder. Try again.');
  }
  return result.directory;
}

// The backend holds starts through confirmation, beforeunload and shutdown. Its
// private pipe works even when the dashboard session has already expired.
function prepareClose(project, timeout = 5000) {
  const { child } = project;
  if (exited(child) || !child.stdin.writable) return Promise.resolve(null);
  const attempt = project.closeAttempt = crypto.randomUUID();
  const prefix = 'studio-close ' + attempt + ' ';
  return new Promise(resolve => {
    let pending = '';
    const finish = status => {
      clearTimeout(timer);
      child.off('exit', failed);
      child.stdin.off('error', failed);
      child.stdout.off('data', read);
      resolve(status);
    };
    const failed = () => finish(null);
    const timer = setTimeout(failed, timeout);
    function read(chunk) {
      const lines = (pending + chunk).split(/\r?\n/);
      pending = lines.pop();
      for (const line of lines) {
        if (line === prefix + 'idle') return finish('idle');
        if (line === prefix + 'busy') return finish('busy');
      }
      if (pending.length > 65536) failed();
    }
    child.once('exit', failed);
    child.stdin.once('error', failed);
    child.stdout.on('data', read);
    child.stdin.write('prepare-close ' + attempt + '\n');
  });
}

function cancelClose(project) {
  const { child, closeAttempt } = project;
  delete project.closeAttempt;
  if (closeAttempt && !exited(child) && child.stdin.writable) {
    child.stdin.write('cancel-close ' + closeAttempt + '\n');
  }
}

async function stopBackend(project) {
  const { child } = project;
  if (exited(child)) return;
  await request(project, 'shutdown', {});
  if (!await waitForExit(child, 8000)) await terminate(child);
}

module.exports = { bootstrapAddress, readBootstrap, exited, startBackend, validateProject, prepareClose, cancelClose, stopBackend };

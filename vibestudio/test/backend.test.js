'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { PassThrough } = require('node:stream');
const { bootstrapAddress, readBootstrap, validateProject, prepareClose, cancelClose, stopBackend } = require('../lib/backend');

const origin = 'http://localhost:54321';
const address = origin + '/auth/bootstrap?code=one-time';

function fixture() {
  return Object.assign(new EventEmitter(), {
    stdin: new PassThrough(), stdout: new PassThrough(), pid: 1, exitCode: null, signalCode: null
  });
}

test('only the local, single-use bootstrap endpoint can open a project window', () => {
  assert.equal(bootstrapAddress(address).href, address);
  for (const url of [
    'not a URL', 'https://localhost:1234/auth/bootstrap?code=x',
    'http://localhost.example.org:1234/auth/bootstrap?code=x', 'http://localhost/auth/bootstrap?code=x',
    'http://user@localhost:1234/auth/bootstrap?code=x', origin + '/auth/bootstrap', origin + '/?code=x',
    address + '&redirect=https://example.org', address + '#fragment'
  ]) assert.equal(bootstrapAddress(url), null);
});

test('the stdout handshake tolerates split lines and continues draining output', async () => {
  const child = fixture();
  const ready = readBootstrap(child);
  child.stdout.write('startup\nvs-code-v1=' + address.slice(0, 24));
  child.stdout.write(address.slice(24) + '\r\nfollowing output\n');
  assert.equal((await ready).href, address);
  assert.equal(child.stdout.readableFlowing, true);
  assert.equal(child.listenerCount('exit'), 0);
});

test('invalid and oversized startup output, early exits and timeouts fail without leaking the link', async () => {
  for (const act of [
    c => c.stdout.write('vs-code-v1=' + address + '&extra=1\n'),
    c => c.stdout.write('x'.repeat(65537)),
    c => c.emit('exit', 1),
    c => c.emit('error', new Error(address)),
    () => {}
  ]) {
    const child = fixture();
    const ready = readBootstrap(child, 20);
    act(child);
    await assert.rejects(ready, error => !error.message.includes('one-time'));
  }
});

function projectFor(responses) {
  const calls = [];
  return {
    origin, child: fixture(), tab: 'tab', calls,
    session: { fetch: async (url, init) => {
      assert.equal(init.credentials, 'include');
      assert.equal(init.headers.viberails_tab, 'tab');
      assert.equal(init.redirect, 'error');
      const route = url.slice((origin + '/api/v1/').length);
      calls.push({ route, method: init.method, body: init.body && JSON.parse(init.body) });
      return Response.json(responses[route] ?? {}, { status: route in responses ? 200 : 403 });
    } }
  };
}

test('the picker uses only the checked canonical directory and never requests a browser launch', async () => {
  const project = projectFor({ 'git/open-directory': { directory: '/checked', closeThisWindow: false } });
  assert.equal(await validateProject(project, '/requested'), '/checked');
  assert.deepEqual(project.calls, [{
    route: 'git/open-directory', method: 'POST', body: { directory: '/requested', validateOnly: true }
  }]);
  await assert.rejects(validateProject(projectFor({}), '/unknown'));
  await assert.rejects(validateProject(projectFor({
    'git/open-directory': { directory: '/checked', closeThisWindow: true }
  }), '/requested'));
});

test('close requires a matching backend decision even with a stale reply or expired sign-in', async () => {
  const child = fixture();
  const project = { child };
  const commands = [];
  child.stdin.on('data', line => commands.push(line.toString()));
  assert.equal(await prepareClose(project, 10), null);
  const first = project.closeAttempt;
  cancelClose(project);
  const decision = prepareClose(project);
  const next = project.closeAttempt;
  assert.notEqual(first, next);
  child.stdout.write('unrelated output\nstudio-close ' + first + ' idle\nstudio-close ' + next.slice(0, 4));
  child.stdout.write(next.slice(4) + ' busy\r\n');
  assert.equal(await decision, 'busy');
  cancelClose(project);
  cancelClose(project);
  assert.deepEqual(commands, [
    'prepare-close ' + first + '\n', 'cancel-close ' + first + '\n',
    'prepare-close ' + next + '\n', 'cancel-close ' + next + '\n'
  ]);
  const idle = prepareClose(project);
  child.stdout.write('studio-close ' + project.closeAttempt + ' idle\n');
  assert.equal(await idle, 'idle');
  assert.equal(child.stdout.listenerCount('data'), 0);
  assert.equal(child.listenerCount('exit'), 0);
});

test('an unavailable close channel never reports idle', async () => {
  const child = fixture();
  const check = prepareClose({ child });
  child.stdin.emit('error', new Error('closed'));
  assert.equal(await check, null);
  child.stdin.end();
  assert.equal(await prepareClose({ child }), null);
});

test('shutdown is authenticated and waits for the backend to exit', async () => {
  const project = projectFor({ shutdown: {} });
  const done = stopBackend(project);
  setImmediate(() => { project.child.exitCode = 0; project.child.emit('exit', 0); });
  await done;
  await stopBackend(project);
  assert.deepEqual(project.calls, [{ route: 'shutdown', method: 'POST', body: {} }]);
});

'use strict';

// Disposable localhost stand-in for packaged vb. No application data or APIs.
// Only this test process can create the mock and only its synthetic projects
// can be selected. Each instance requires its own fresh cookie and tab token.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { randomUUID } = require('node:crypto');

const root = process.env.STUDIO_TEST_ROOT;
const project = path.basename(process.cwd());
assert.ok(['home', 'one', 'two'].includes(project));
assert.equal(path.join(root, project), process.cwd());
const cookie = randomUUID();
const tab = randomUUID();
let bootstrap = '/auth/bootstrap?code=' + randomUUID();

let attempt;
require('node:readline').createInterface({ input: process.stdin }).on('line', line => {
  const [action, id] = line.split(' ');
  if (action === 'prepare-close') {
    assert.equal(attempt, undefined);
    attempt = id;
    fs.writeFileSync('held', id);
    console.log('studio-close', id, fs.existsSync('busy') ? 'busy' : 'idle');
  } else {
    assert.equal(action, 'cancel-close');
    assert.equal(id, attempt);
    attempt = undefined;
    fs.unlinkSync('held');
  }
});

const server = http.createServer((req, res) => {
  const send = value => {
    res.setHeader('Content-Type', 'application/json');
    res.setHeader('Connection', 'close');
    res.end(JSON.stringify(value));
  };
  const reject = () => { res.statusCode = 403; send({ error: 'Refused.' }); };
  if (req.url === bootstrap) {
    bootstrap = null;
    res.setHeader('Set-Cookie', 'viberails_session=' + cookie + '; HttpOnly; Path=/; SameSite=Lax; Secure');
    res.setHeader('Content-Type', 'text/html');
    res.setHeader('Content-Security-Policy', "default-src 'self'; script-src 'nonce-setup'");
    res.end('<script nonce="setup">sessionStorage.setItem("viberails_tab","' + tab + '");location.replace("/")</script>');
    return;
  }
  if (req.headers.cookie !== 'viberails_session=' + cookie) return reject();
  if (req.url === '/') {
    res.setHeader('Content-Type', 'text/html');
    res.setHeader('Content-Security-Policy', "default-src 'self'");
    return res.end('<p>Dashboard</p>');
  }
  if (req.headers.viberails_tab !== tab) return reject();
  switch (req.method + ' ' + req.url) {
    case 'POST /api/v1/git/open-directory': {
      let body = '';
      req.on('data', chunk => { body += chunk; });
      return req.on('end', () => {
        const { validateOnly, directory } = JSON.parse(body);
        if (!validateOnly || !['one', 'two'].some(name => directory === path.join(root, name))) return reject();
        send({ directory, closeThisWindow: false });
      });
    }
    case 'POST /api/v1/shutdown':
      assert.ok(attempt, 'the hold must last through window close');
      fs.unlinkSync('held');
      send({ message: 'Stopping.' });
      return server.close(() => {
        fs.appendFileSync(path.join(root, 'shutdown.log'), project + '\n');
        process.exit(0);
      });
    default:
      return reject();
  }
});
server.listen(0, '127.0.0.1', () => console.log('vs-code-v1=http://localhost:' + server.address().port + bootstrap));
setTimeout(() => process.exit(1), 60000);

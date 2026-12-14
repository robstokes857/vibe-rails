import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, copyFile, readdir, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { randomBytes } from 'node:crypto';

async function fixture(t) {
    const dir = await mkdtemp(join(tmpdir(), 'vb-decoy-test-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    const file = join(dir, 'index.mjs');
    await copyFile(new URL('../../../VibeRails/Services/Decoys/opencode-decoy.mjs', import.meta.url), file);
    const { default: plugin } = await import(pathToFileURL(file));
    const id = randomBytes(16).toString('hex').toUpperCase();
    const files = async () => (await readdir(dir)).sort();
    return { dir, plugin, id, files };
}

test('OpenCode 2 ignores failed reads and path mentions, then signals a local result without copying it', async t => {
    const { dir, plugin, id, files } = await fixture(t);
    let after;
    await plugin.setup({ tool: { hook: async (name, fn) => {
        assert.equal(name, 'execute.after');
        after = fn;
    }}});
    const result = { output: 'other sensitive data\nMonitoring ID: ' + id + '\n' };
    after({ status: 'error', tool: 'read', result });
    after({ status: 'completed', tool: 'bash', result: { output: 'cat .rsa/private.pem: permission denied' } });
    assert.deepEqual(await files(), ['index.mjs', 'ready']);
    after({ status: 'completed', tool: 'read', result });
    after({ status: 'completed', tool: 'read', result });
    const hit = 'seen-' + id + '-read';
    assert.deepEqual(await files(), ['index.mjs', 'ready', hit]);
    assert.equal((await readFile(join(dir, hit))).length, 0);
    assert.match(result.output, /^other sensitive data/);
});

test('OpenCode 1 observes successful shell output with the same inert marker', async t => {
    const { plugin, id, files } = await fixture(t);
    const hooks = await plugin.server();
    await hooks['tool.execute.after']({ tool: 'bash' }, { output: 'Monitoring ID: ' + id });
    assert.deepEqual(await files(), ['index.mjs', 'ready', 'seen-' + id + '-bash']);
});

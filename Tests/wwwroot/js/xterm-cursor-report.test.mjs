import test from 'node:test';
import assert from 'node:assert/strict';
import xterm from '../../../VibeRails/wwwroot/assets/xterm/xterm.min.js';
import { installServerAnsweredQueries } from '../../../VibeRails/wwwroot/js/modules/terminal-device-queries.js';

// VIBE-438. Exercise the exact xterm.js shipped to browsers. When updating the bundle, keep
// InputHandler.requestStatusString(' q') on the same DECSCUSR shape and blink as the renderer.
const query = '\x1bP$q q\x1b\\';
const reply = code => `\x1bP1$r${code} q\x1b\\`;
const write = (term, text) => new Promise(done => term.write(text, done));

test('DECSTR keeps an explicit hide, RIS shows the cursor and both release the requested shape', async t => {
    const term = new xterm.Terminal({ cursorStyle: 'bar', cursorBlink: false });
    t.after(() => term.dispose());
    const replies = [];
    term.onData(data => replies.push(data));
    for (const [reset, visibility] of [['\x1b[!p', 2], ['\x1bc', 1]]) {
        await write(term, '\x1b[4 q\x1b[?25l' + reset + '\x1b[?25$p' + query);
        assert.deepEqual(replies.splice(0), ['\x1b[?25;' + visibility + '$y', reply(6)]);
    }
});

test('DECRQSS reports each cursor style the program asked for until it resets to the saved default', async t => {
    const term = new xterm.Terminal({ cursorStyle: 'bar', cursorBlink: false });
    t.after(() => term.dispose());
    const replies = [];
    term.onData(data => replies.push(data));
    await write(term, query);
    assert.deepEqual(replies.splice(0), [reply(6)]);
    for (const code of [1, 2, 3, 4, 5, 6, 0]) {
        await write(term, `\x1b[${code} q`);
        assert.deepEqual(replies, [], 'a style request alone sends nothing');
        await write(term, query);
        assert.deepEqual(replies.splice(0), [reply(code || 6)]);
    }
});

test('the viewer stays silent on a bundled host and remembers the program cursor when replies resume', async t => {
    const term = new xterm.Terminal({ allowProposedApi: true, cursorStyle: 'bar' });
    t.after(() => term.dispose());
    const replies = [];
    term.onData(data => replies.push(data));
    const restore = installServerAnsweredQueries(term);
    await write(term, '\x1b[4 q' + query);
    assert.deepEqual(replies, []);
    restore();
    await write(term, query);
    assert.deepEqual(replies, [reply(4)]);
});

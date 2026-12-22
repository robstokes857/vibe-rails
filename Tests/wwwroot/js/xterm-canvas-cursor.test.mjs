import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

// A program may ask for its own cursor shape (DECSCUSR). xterm.js 6 keeps the request in
// `decPrivateModes.cursorStyle`, apart from the `cursorStyle` option, and the WebGL and DOM renderers
// let it win. The vendored Canvas addon predates that and read only the option, so a shape saved in
// Terminal settings replaced the one vim or a shell had asked for (VIBE-436). Re-vendoring an
// unpatched bundle must fail here. Rendered behavior: terminal-theming.spec.js.
test('addon-canvas.js asks for the program\'s cursor shape before the saved one, everywhere', () => {
    const source = readFileSync(new URL('../../../VibeRails/wwwroot/assets/xterm/addon-canvas.js', import.meta.url), 'utf8');
    const saved = source.split('this._optionsService.rawOptions.cursorStyle').length - 1;
    const asked = source.split('this._coreService.decPrivateModes.cursorStyle??this._optionsService.rawOptions.cursorStyle').length - 1;
    // The unfocused cursor, the check for "nothing changed", the shape that is drawn, and the remembered one.
    assert.equal(asked, 4);
    assert.equal(saved, asked, 'no read of the saved shape without the program\'s first');
});

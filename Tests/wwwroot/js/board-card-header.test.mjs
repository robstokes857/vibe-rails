import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { cardHeaderHtml, cardHeaderSlot, mountCardHeader } from '../../../VibeRails/wwwroot/js/modules/board-card-header.js';
import { menuPlacement } from '../../../VibeRails/wwwroot/js/modules/action-menu.js';

const card = overrides => ({ id: 'card', key: 'VB-NW72V-297', displayId: 'VIBE-225', title: 'Work', ...overrides });

test('a saved card\'s header carries both IDs as read-only code values with their own copy buttons', () => {
    const html = cardHeaderHtml(card());
    assert.match(html, /<span class="board-card-id-label">Display ID<\/span>\s*<code id="board-card-display-id">VIBE-225<\/code>/);
    assert.match(html, /<span class="board-card-id-label">Permanent ID<\/span>\s*<code id="board-card-permanent-id">VB-NW72V-297<\/code>/);
    for (const kind of ['display', 'permanent']) {
        assert.match(html, new RegExp(`data-board-copy-${kind}-id title="Copy ${kind} ID" aria-label="Copy ${kind} ID"`));
        assert.match(html, new RegExp(`data-board-${kind}-id-status role="status"`));
    }
    assert.doesNotMatch(html, /<input/);
    // A badge or link another feature adds has a place, and so does More actions.
    assert.match(html, /data-board-card-header-extras/);
    assert.match(html, /data-board-card-header-actions/);
});

test('a card without a display ID shows its key in both places, and a draft has no header tools', () => {
    assert.match(cardHeaderHtml(card({ displayId: null })), /<code id="board-card-display-id">VB-NW72V-297<\/code>/);
    for (const draft of [null, undefined, {}, { id: null, key: 'VB-1' }]) assert.equal(cardHeaderHtml(draft), '');
});

test('identity values are escaped', () => {
    const html = cardHeaderHtml(card({ displayId: '<img src=x onerror=alert(1)>', key: '"><script>' }));
    assert.doesNotMatch(html, /<img|<script/);
    assert.match(html, /&lt;img src=x onerror=alert\(1\)&gt;/);
});

test('mounting needs a dialog header with a Close button and a saved card', () => {
    assert.equal(typeof mountCardHeader(null, card()), 'function');
    assert.equal(typeof mountCardHeader({ querySelector: () => null }, card()), 'function');
    let inserted = false;
    const header = { querySelector: selector => selector === '.btn-close' ? { insertAdjacentHTML() { inserted = true; } } : null };
    mountCardHeader(header, { id: null })();
    assert.equal(inserted, false, 'a draft mounts nothing');
    assert.equal(cardHeaderSlot(null), null);
    assert.equal(cardHeaderSlot({ querySelector: () => undefined }), null);
});

test('a menu opens under its trigger, flips above only when that side has the room, and scrolls when neither fits', () => {
    const view = { width: 1200, height: 800 };
    const trigger = { left: 1100, right: 1144, top: 8, bottom: 52 };
    // Under the trigger, hugging its right edge.
    assert.deepEqual(menuPlacement(trigger, { width: 208, height: 50 }, view), { top: 58, left: 936, maxHeight: null });
    // align 'start' opens from the trigger's left edge and stays inside the window.
    assert.deepEqual(menuPlacement({ left: 40, right: 140, top: 200, bottom: 232 }, { width: 432, height: 300 }, view, 'start'),
        { top: 238, left: 40, maxHeight: null });
    assert.equal(menuPlacement({ left: 1000, right: 1100, top: 200, bottom: 232 }, { width: 432, height: 300 }, view, 'start').left, 760);
    assert.equal(menuPlacement({ left: 2, right: 40, top: 200, bottom: 232 }, { width: 432, height: 300 }, view).left, 8);
    // No room below, room above.
    assert.deepEqual(menuPlacement({ left: 40, right: 140, top: 700, bottom: 732 }, { width: 200, height: 300 }, view, 'start'),
        { top: 394, left: 40, maxHeight: null });
    // Taller than both sides: the roomier side, capped, so the panel scrolls instead of leaving the window.
    assert.deepEqual(menuPlacement({ left: 40, right: 140, top: 250, bottom: 282 }, { width: 432, height: 700 }, view, 'start'),
        { top: 288, left: 40, maxHeight: 504 });
    assert.deepEqual(menuPlacement({ left: 40, right: 140, top: 600, bottom: 632 }, { width: 432, height: 700 }, view, 'start'),
        { top: 8, left: 40, maxHeight: 586 });
});

test('the header is compact chrome and the menu follows the action-menu standard', () => {
    const css = readFileSync('VibeRails/wwwroot/style.css', 'utf8');
    const rule = selector => {
        const start = css.indexOf(`${selector} {`);
        assert.ok(start >= 0, `expected a rule for ${selector}`);
        return css.slice(start, css.indexOf('}', start));
    };
    // The name is at the component size and the header has 8px vertical padding (VIBE-409).
    assert.match(rule('.board-card-modal-dialog .modal-header'), /padding:\s*var\(--space-2\) var\(--space-3\) var\(--space-2\) var\(--space-5\)/);
    assert.match(rule('.board-card-modal-dialog .modal-title'), /font-size:\s*var\(--text-component, 18px\)/);
    // Close stays a full touch target while it moves into the corner.
    assert.match(rule('.board-card-modal-dialog .btn-close'), /width:\s*44px;\s*height:\s*44px;\s*margin:\s*0/);
    const panel = rule('.vb-menu-panel');
    assert.match(panel, /position:\s*fixed/);
    assert.match(panel, /overflow-y:\s*auto/);
    assert.match(panel, /background:\s*var\(--color-bg-surface-hover\)/);
    assert.match(panel, /box-shadow:\s*var\(--shadow-menu\)/);
    const menu = readFileSync('VibeRails/wwwroot/js/modules/action-menu.js', 'utf8');
    // Escape must not reach the dialog underneath, and the trigger says whether its panel is open.
    assert.match(menu, /document\.addEventListener\('keydown', onKeydown, true\)/);
    assert.match(menu, /event\.preventDefault\(\);\s*event\.stopPropagation\(\);\s*close\(true\)/);
    assert.match(menu, /toggle\.setAttribute\('aria-expanded', 'false'\)/);
    assert.match(menu, /toggle\.setAttribute\('aria-controls', panel\.id\)/);
});

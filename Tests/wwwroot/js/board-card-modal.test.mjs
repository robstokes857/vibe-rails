import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';

const indexPath = path.resolve('VibeRails/wwwroot/index.html');
const controllerPath = path.resolve('VibeRails/wwwroot/js/modules/board-controller.js');

function boardCss() {
    const html = readFileSync(indexPath, 'utf8');
    const start = html.indexOf('id="board-template"');
    const end = html.indexOf('</template>', start);
    assert.ok(start >= 0 && end > start, 'expected the board template in index.html');
    return html.slice(start, end);
}

function rule(css, selector) {
    const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const match = css.match(new RegExp(`${escaped}\\s*\\{[^}]*\\}`));
    assert.ok(match, `expected a CSS rule for ${selector}`);
    return match[0];
}

test('Board and Agent editors share a single scroller and a sibling footer', () => {
    const shell = readFileSync('VibeRails/wwwroot/js/modules/card-editor.js', 'utf8');
    assert.match(shell, /classList\.remove\('modal-lg', 'modal-dialog-scrollable'\)/);
    assert.match(shell, /classList\.add\('modal-xl', 'board-card-modal-dialog'\)/);
    assert.match(shell, /<div class="board-editor-scroll">[\s\S]*<\/aside>\s*<\/div>\s*<div class="board-editor-actions">/);
    for (const owner of ['board-controller', 'ai-agents-controller']) {
        const source = readFileSync(`VibeRails/wwwroot/js/modules/${owner}.js`, 'utf8');
        assert.match(source, /cardEditorLayout\(/);
        assert.match(source, /configureCardEditorDialog\(/);
    }
});

test('opening a card keeps the id on the editor and ignores a stale fetch', () => {
    const source = readFileSync(controllerPath, 'utf8');
    const open = source.slice(
        source.indexOf('async openCardEditor'),
        source.indexOf('bindCardEditor(editor, card)')
    );
    assert.match(open, /const generation = \+\+this\._openCardGeneration/);
    assert.match(open, /new AbortController\(\)/);
    assert.match(open, /BoardApi\.getBoardCardAsync\(cardId, \{ signal: abort\.signal \}\)/);
    assert.match(open, /if \(generation !== this\._openCardGeneration\) return;/);
    assert.match(open, /data-card-id="\$\{escapeHtml\(card\?\.id \|\| ''\)\}"/);
    assert.doesNotMatch(open, /this\.state\.editingCardId/);
    assert.match(source, /cardIdFromEditor\(editor\)/);
    assert.match(source, /dataset\?\.cardId/);
    assert.doesNotMatch(source, /this\.state\.editingCardId = null/);
});

test('the card editor fills the viewport and only .board-editor-scroll overflows', () => {
    const css = boardCss();
    assert.doesNotMatch(css, /height:\s*min\(\s*74vh\s*,\s*700px\s*\)/);

    const dialog = rule(css, '.board-card-modal-dialog');
    assert.match(dialog, /height:\s*calc\(100% - 2rem\)/);
    assert.match(dialog, /max-height:\s*calc\(100% - 2rem\)/);

    const body = rule(css, '.board-card-modal-dialog .modal-body');
    assert.match(body, /overflow:\s*hidden/);

    const scroller = rule(css, '.board-editor-scroll');
    assert.match(scroller, /overflow-y:\s*auto/);

    assert.match(rule(css, '.board-card-editor .board-editor-main'), /overflow:\s*visible/);
    assert.match(rule(css, '.board-side-scroll'), /overflow:\s*visible/);
    assert.doesNotMatch(rule(css, '.board-comments'), /overflow-y:\s*auto/);
});

test('card prose asks the browser for spell check and identifiers do not', () => {
    const source = readFileSync(controllerPath, 'utf8');
    const open = source.slice(
        source.indexOf('async openCardEditor'),
        source.indexOf('bindCardEditor(editor, card)')
    );
    // Stay inside the opening tag. A later field's attribute must not satisfy this field.
    assert.match(open, /id="board-card-title"[^>]*spellcheck="true"/);
    assert.match(open, /id="board-chat-question"[^>]*spellcheck="true"/);
    const composer = readFileSync('VibeRails/wwwroot/js/modules/card-editor-composer.js', 'utf8');
    assert.match(composer, /data-board-composer-input[^>]*spellcheck="true"/);
    assert.match(open, /name="sha"[^>]*spellcheck="false"/);
    assert.match(open, /name="displayName"[^>]*spellcheck="false"/);
    // The IDs are read-only code values in the dialog header (VIBE-409), never inputs.
    const identity = readFileSync('VibeRails/wwwroot/js/modules/board-card-header.js', 'utf8');
    assert.doesNotMatch(identity, /<input/);
    assert.match(identity, /\['display', 'Display ID'\], \['permanent', 'Permanent ID'\]/);
    assert.match(identity, /<code id="board-card-\$\{kind\}-id">/);
    const html = readFileSync(indexPath, 'utf8');
    assert.match(html, /data-board-search[^>]*spellcheck="false"/);

    const local = readFileSync(path.resolve('VibeRails/wwwroot/js/modules/board-local-card.js'), 'utf8');
    for (const id of ['local-card-title', 'local-card-description', 'local-card-comment']) {
        assert.match(local, new RegExp(`id="${id}"[^>]*spellcheck="true"`));
    }
    const settings = readFileSync(path.resolve('VibeRails/wwwroot/js/modules/board-settings.js'), 'utf8');
    // Every context level's message is prose (VIBE-229).
    assert.match(settings, /id="\$\{id\}"[^>]*spellcheck="true"[^>]*data-context-message="app"/);
    assert.match(settings, /id="\$\{id\}"[^>]*spellcheck="true"[^>]*data-context-message="board"/);
    assert.match(settings, /id="\$\{id\}"[^>]*spellcheck="true"[^>]*data-context-card/);
    assert.match(settings, /data-context-message="\$\{type\}"[^>]*spellcheck="true"/);
});

test('the new-card description stays in document flow while auto-growing', () => {
    const css = boardCss();
    const description = rule(css, '.board-block:first-of-type .board-composer-input');
    assert.match(description, /min-height:\s*240px/);
    assert.match(description, /max-height:\s*none/);
    assert.match(description, /overflow-y:\s*hidden/);
    assert.doesNotMatch(css, /\.board-card-editor\[data-card-id=""\][^{]*\{[^}]*flex:\s*1 1 auto/,
        'the create-card composer must grow with its text, not be constrained to the leftover viewport height');
});

test('card type is present in the editor, filters, tiles and save payload', () => {
    const source = readFileSync(controllerPath, 'utf8');
    const html = readFileSync(indexPath, 'utf8');
    const cardTypes = readFileSync('VibeRails/wwwroot/js/modules/board-card-types.js', 'utf8');
    assert.match(source, /import \{ CARD_TYPES \} from '\.\/board-card-types\.js'/);
    assert.match(cardTypes, /export const CARD_TYPES = \[[\s\S]*research-spike[\s\S]*Chore \/ tech debt/);
    assert.match(source, /id="board-card-type"/);
    assert.match(source, /type: value\('#board-card-type'\)/);
    assert.match(source, /class="board-type-chip" data-type=/);
    assert.match(source, /bindSelect\('\[data-board-filter-type\]', 'type'\)/);
    assert.match(html, /data-board-filter-type/);
    assert.match(html, /\.board-type-chip\[data-type="bug"\]/);
});

test('comments include legacy notes and history stays in settings', () => {
    const source = readFileSync(controllerPath, 'utf8');
    assert.match(source, /data-board-comments/);
    assert.doesNotMatch(source, /data-board-notes-details/);
    assert.match(source, /<summary class="board-side-label">Advanced<\/summary>/);
    assert.match(source, /mountHistory/);
    assert.doesNotMatch(source, /data-board-log-filter|cardLogFilter|cardLogEntries/);
    const render = source.slice(source.indexOf('renderCardDiscussion(editor, card) {'), source.indexOf('applyCommentClamps(host) {'));
    assert.match(render, /card\?\.comments/);
    assert.match(render, /card\?\.notes/);
    assert.doesNotMatch(render, /card\?\.history/);
    // Posted comments share the composer preview's options (Markdown toggle, sessions, commits).
    assert.match(render, /const textOptions = boardTextOptions\(card\);/);
    assert.match(render, /renderCommentHtml\(entry\.body, textOptions\)/);
    assert.match(render, /this\.applyCommentClamps\(host\)/);
});

test('board-api exposes the agent-notes routes', () => {
    const api = readFileSync(path.resolve('VibeRails/wwwroot/js/modules/board-api.js'), 'utf8');
    assert.match(api, /async function getCardNotesAsync\(cardId\)[\s\S]*?\/notes`\)/);
    assert.match(api, /async function addCardNoteAsync\(cardId, body\)[\s\S]*?\/notes`, 'POST', \{ body \}\)/);
    assert.match(api, /getCardNotesAsync,\s*addCardNoteAsync,/);
});

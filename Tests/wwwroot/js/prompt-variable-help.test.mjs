import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
    PROMPT_VARIABLES, PROMPT_VARIABLE_NOTES, insertPromptVariable, mountPromptVariables, promptVariablesSlot
} from '../../../VibeRails/wwwroot/js/modules/prompt-variable-help.js';
import { composerMarkup } from '../../../VibeRails/wwwroot/js/modules/card-editor-composer.js';

const noteText = ([, parts]) => parts.map(part => Array.isArray(part) ? part[0] : part).join('');

test('every supported placeholder is offered with a few words on what it becomes', () => {
    assert.deepEqual(PROMPT_VARIABLES.map(([token]) => token), ['{{user_message}}', '{{name}}', '{{name default="…"}}', '{{datetime}}',
        '{{date}}', '{{time}}', '{{git_branch}}', '{{env_name}}', '{{worktree}}', '{{board_card}}']);
    for (const [token, hint] of PROMPT_VARIABLES) {
        assert.ok(hint.length > 0 && hint.length <= 32, `${token}: "${hint}" fits one menu row`);
        assert.doesNotMatch(hint, /\.$/, 'a label, not a sentence');
    }
    // Retired step placeholders stay out.
    assert.equal(PROMPT_VARIABLES.some(([token]) => token.includes('step')), false);
});

test('the note keeps the facts a row cannot carry, in three short entries', () => {
    assert.deepEqual(PROMPT_VARIABLE_NOTES.map(([lead]) => lead), ['Message', 'Your own', 'Worktree']);
    const [message, own, worktree] = PROMPT_VARIABLE_NOTES.map(noteText);
    // How {{user_message}} behaves when asked for, supplied, omitted or absent from the prompt.
    assert.match(message, /asked for when you start a saved Agent by hand, unless you already gave one/);
    assert.match(message, /Automatic runs leave it empty/);
    assert.match(message, /Without it, your message goes at the end of the prompt/);
    assert.match(own, /Rename name to ask for any value at launch/);
    // Where the checkout goes, the options, and that expiry deletes uncommitted files.
    assert.match(worktree, /checkout of HEAD in your home folder, kept 7 days/);
    assert.match(worktree, /\{\{worktree path="\.\.\/my-task" delete_after_days=14\}\}/);
    assert.match(worktree, /new folder outside the source checkout/);
    assert.match(worktree, /7 or more, or never/);
    assert.match(worktree, /deleted with their uncommitted files while Vibe Rails is open, unless a session is running/);
    assert.match(worktree, /Branches are kept/);
    const words = PROMPT_VARIABLE_NOTES.map(noteText).join(' ').split(/\s+/).length;
    assert.ok(words <= 100, `the note stays short (${words} words)`);
});

test('a composer leaves a toolbar slot for the menu only when asked, and its toolbar is one row', () => {
    assert.equal(promptVariablesSlot(), '<span class="prompt-variables" data-prompt-variables></span>');
    const plain = composerMarkup({ name: 'comment' });
    const prompt = composerMarkup({ name: 'description', variables: true });
    assert.doesNotMatch(plain, /data-prompt-variables/);
    assert.match(prompt, /data-board-composer-action="image"[\s\S]*data-prompt-variables[\s\S]*board-composer-hint[\s\S]*<\/div>\s*<textarea/);
    const html = readFileSync('VibeRails/wwwroot/index.html', 'utf8');
    const toolbar = html.slice(html.indexOf('.board-composer-toolbar {'), html.indexOf('}', html.indexOf('.board-composer-toolbar {')));
    assert.doesNotMatch(toolbar, /flex-wrap/);
    const hint = html.slice(html.indexOf('.board-composer-hint {'), html.indexOf('}', html.indexOf('.board-composer-hint {')));
    assert.match(hint, /margin-left:\s*auto/);
    assert.doesNotMatch(hint, /flex:\s*1 1 100%/);
    // The old strip under the field and its disclosure are gone from both owners.
    for (const owner of ['board-controller', 'ai-agents-controller']) {
        const source = readFileSync(`VibeRails/wwwroot/js/modules/${owner}.js`, 'utf8');
        assert.match(source, /variables: true/);
        assert.match(source, /mountPromptVariables\(/);
        assert.doesNotMatch(source, /promptVariableHelp\(|bindPromptVariableHelp\(/);
    }
});

function field(value, start, end = start, extra = {}) {
    const events = [];
    return { value, selectionStart: start, selectionEnd: end, maxLength: -1, disabled: false, readOnly: false, focused: 0, events,
        ownerDocument: {}, focus() { this.focused++; }, setSelectionRange(a, b) { this.selectionStart = a; this.selectionEnd = b; },
        setRangeText(text, a, b) { this.value = this.value.slice(0, a) + text + this.value.slice(b); this.selectionStart = this.selectionEnd = a + text.length; },
        dispatchEvent(event) { events.push(event.type); }, ...extra };
}

test('a placeholder goes in at the caret or over the selection, through the native field', () => {
    const caret = field('Ship on ', 8);
    assert.equal(insertPromptVariable(caret, '{{date}}'), true);
    assert.equal(caret.value, 'Ship on {{date}}');
    assert.equal(caret.selectionStart, 16);
    assert.deepEqual(caret.events, ['input'], 'dirty tracking hears about it');
    assert.equal(caret.focused, 1);
    const selection = field('Before selected after', 7, 15);
    insertPromptVariable(selection, '{{git_branch}}');
    assert.equal(selection.value, 'Before {{git_branch}} after');
    // Where the browser's own edit command works it is used, so Undo keeps the step.
    const native = field('x', 1, 1, { ownerDocument: { execCommand: (...args) => { native.command = args; return true; } } });
    assert.equal(insertPromptVariable(native, '{{time}}'), true);
    assert.deepEqual(native.command, ['insertText', false, '{{time}}']);
    assert.equal(native.value, 'x');
    assert.deepEqual(native.events, []);
});

test('a read-only, disabled or full field is left alone', () => {
    for (const extra of [{ disabled: true }, { readOnly: true }, { maxLength: 9 }]) {
        const input = field('12345678', 8, 8, extra);
        assert.equal(insertPromptVariable(input, '{{date}}'), false);
        assert.equal(input.value, '12345678');
        assert.equal(input.focused, 0);
    }
    // Replacing a selection frees its room.
    assert.equal(insertPromptVariable(field('12345678', 0, 8, { maxLength: 9 }), '{{date}}'), true);
});

test('without a toolbar slot or a field nothing is mounted', () => {
    assert.equal(typeof mountPromptVariables(null, field('', 0)), 'function');
    assert.equal(typeof mountPromptVariables({ querySelector: () => null }, field('', 0)), 'function');
    assert.equal(typeof mountPromptVariables({ querySelector: () => ({}) }, null), 'function');
});

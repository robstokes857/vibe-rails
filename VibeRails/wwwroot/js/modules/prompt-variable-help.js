// The supported launch-prompt placeholders, offered from one Variables button in a composer's toolbar
// (VIBE-409, DESIGN_SYSTEM.md "Card description tools"). Its menu lists each placeholder with a few
// words on what it becomes, above a short note for what a row cannot say. Nothing sits under the field.
// The hosted Board repeats VARIABLES and NOTES in its board-card-composer.js: change both together.
import { actionMenu } from './action-menu.js';

/** A placeholder and the few words that say what it becomes. */
export const PROMPT_VARIABLES = [
    ['{{user_message}}', 'Your message for this launch'],
    ['{{name}}', 'Ask for a value at launch'],
    ['{{name default="…"}}', 'Ask, with a prefilled answer'],
    ['{{datetime}}', 'Current date and time'],
    ['{{date}}', 'Current date'],
    ['{{time}}', 'Current time'],
    ['{{git_branch}}', 'Current Git branch'],
    ['{{env_name}}', 'Saved configuration name'],
    ['{{worktree}}', 'Start in a new Git worktree'],
    ['{{board_card}}', 'Triggering Board card, if any']
];

/** What a row cannot say in a few words: a lead-in, then text with code as one-item arrays. */
export const PROMPT_VARIABLE_NOTES = [
    ['Message', [['{{user_message}}'], ' is asked for when you start a saved Agent by hand, unless you already gave one. ',
        'Automatic runs leave it empty. Without it, your message goes at the end of the prompt.']],
    ['Your own', ['Rename ', ['name'], ' to ask for any value at launch.']],
    ['Worktree', ['A checkout of HEAD in your home folder, kept 7 days. ', ['{{worktree path="../my-task" delete_after_days=14}}'],
        ' picks a new folder outside the source checkout and how long to keep it (7 or more, or ', ['never'], '). ',
        'Expired worktrees are deleted with their uncommitted files while Vibe Rails is open, unless a session is running. ',
        'Branches are kept.']]
];

/** The toolbar slot a composer leaves for the menu (card-editor-composer.js `variables: true`). */
export const promptVariablesSlot = () => '<span class="prompt-variables" data-prompt-variables></span>';

/** Inserts into the native textarea so dirty tracking, maxlength and Undo stay intact. */
export function insertPromptVariable(input, token) {
    if (input.disabled || input.readOnly) return false;
    const start = input.selectionStart, end = input.selectionEnd;
    if (input.maxLength > 0 && input.value.length - (end - start) + token.length > input.maxLength) return false;
    input.focus({ preventScroll: true });
    input.setSelectionRange(start, end);
    // Chromium's native edit preserves Undo; other hosts use the textarea API.
    if (!input.ownerDocument.execCommand?.('insertText', false, token)) {
        input.setRangeText(token, start, end, 'end');
        input.dispatchEvent(new Event('input', { bubbles: true }));
    }
    return true;
}

function element(doc, tag, className, ...children) {
    const node = doc.createElement(tag);
    if (className) node.className = className;
    node.append(...children);
    return node;
}

function variableRow(doc, input, [token, hint]) {
    const row = element(doc, 'button', 'prompt-variable', element(doc, 'code', '', token), element(doc, 'span', '', hint));
    row.type = 'button';
    row.dataset.promptVariable = token;
    row.setAttribute('aria-label', `Insert ${token}: ${hint}`);
    // The menu closes itself first; this then puts the caret back in the field, after the placeholder.
    row.addEventListener('click', () => insertPromptVariable(input, token));
    return row;
}

function noteEntry(doc, [lead, parts]) {
    return element(doc, 'li', '', element(doc, 'strong', '', `${lead}.`), ' ',
        ...parts.map(part => Array.isArray(part) ? element(doc, 'code', '', part[0]) : part));
}

function variableNote(doc) {
    const icon = element(doc, 'i', 'fa-solid fa-circle-info prompt-variable-note-icon');
    icon.setAttribute('aria-hidden', 'true');
    return element(doc, 'div', 'prompt-variable-note', icon,
        element(doc, 'ul', '', ...PROMPT_VARIABLE_NOTES.map(note => noteEntry(doc, note))));
}

function variableToggle(doc, toggle) {
    const glyph = element(doc, 'span', 'prompt-variable-glyph', '{}');
    glyph.setAttribute('aria-hidden', 'true');
    toggle.className = 'board-composer-btn';
    toggle.removeAttribute('aria-label');
    toggle.title = 'Insert a launch variable at the cursor';
    toggle.replaceChildren(glyph, element(doc, 'span', '', 'Variables'));
}

/**
 * Builds the Variables menu in `root`'s toolbar slot for `input`, with a hidden description `id` the
 * field can name in aria-describedby. Returns the disposer. Where a popover cannot be built there is
 * no button; typing `{{` in the field still offers the same placeholders.
 */
export function mountPromptVariables(root, input, { id = 'launch-prompt-variable-help' } = {}) {
    const host = root?.querySelector?.('[data-prompt-variables]');
    if (!host || !input) return () => {};
    const doc = input.ownerDocument;
    const help = element(doc, 'span', 'visually-hidden', 'Variables, in the toolbar above, inserts a launch placeholder at the cursor. Typing {{ suggests the same placeholders.');
    help.id = id;
    host.append(help);
    const menu = actionMenu('Insert a variable', { align: 'start' });
    if (!menu) return () => help.remove();
    menu.root.classList.add('prompt-variable-menu');
    variableToggle(doc, menu.toggle);
    menu.panel.append(element(doc, 'p', 'prompt-variable-hint', 'Insert at the cursor, or type ', element(doc, 'code', '', '{{'), ' in the text.'),
        ...PROMPT_VARIABLES.map(variable => variableRow(doc, input, variable)), variableNote(doc));
    host.append(menu.root);
    return () => {
        menu.dispose();
        host.replaceChildren();
    };
}

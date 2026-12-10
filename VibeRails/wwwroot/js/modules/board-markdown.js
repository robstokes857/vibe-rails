// A small escape-first Markdown subset. Input is already escaped and code/links/images
// are parked by board-text.js. These transforms only emit fixed, inert markup.

// A fenced code block parked alone on its line (board-text.js parks those with this marker).
const PARKED_BLOCK = /^\u0000F\d+\u0000$/;

const inline = text => text
    .replace(/\*\*([^*\n]+)\*\*|__([^_\n]+)__/g, (_, a, b) => `<strong>${a ?? b}</strong>`)
    .replace(/~~([^~\n]+)~~/g, '<del>$1</del>')
    .replace(/(?<!\*)\*([^*\n]+)\*(?!\*)|(?<![\w_])_([^_\n]+)_(?![\w_])/g, (_, a, b) => `<em>${a ?? b}</em>`);

function listItem(text) {
    const task = text.match(/^\[([ xX])\]\s+(.*)$/);
    if (!task) return `<li>${inline(text)}</li>`;
    const open = task[1] === ' ';
    return `<li><span role="img" aria-label="${open ? 'Unchecked' : 'Checked'}">${open ? '☐' : '☑'}</span> ${inline(task[2])}</li>`;
}

/** One source line that is not a list item: a block (heading, quote, rule, parked code block) or text. */
function plainLine(line) {
    const heading = line.match(/^(#{1,6})\s+(.+)$/);
    if (heading) return { html: `<h${heading[1].length}>${inline(heading[2])}</h${heading[1].length}>`, block: true };
    if (/^&gt;\s?/.test(line)) return { html: `<blockquote>${inline(line.replace(/^&gt;\s?/, ''))}</blockquote>`, block: true };
    if (/^\s{0,3}(?:---+|\*\*\*+)\s*$/.test(line)) return { html: '<hr>', block: true };
    if (PARKED_BLOCK.test(line)) return { html: line, block: true };
    return { html: inline(line), block: false };
}

const isBlank = line => !line.block && line.html === '';

/** Where the run of blank lines that starts at `start` ends: the index of the next line that is not blank. */
function blankRunEnd(lines, start) {
    let end = start;
    while (end < lines.length && isBlank(lines[end])) end++;
    return end;
}

/**
 * The lines without the blank ones that touch a block. Each run of blank lines is judged once, by the
 * lines at its two ends: a comment may hold tens of thousands of them, and looking for every blank
 * line's own neighbours took seconds (VIBE-409 review).
 */
function withoutBlanksBesideBlocks(lines) {
    const kept = [];
    let index = 0;
    while (index < lines.length) {
        const end = blankRunEnd(lines, index);
        if (end === index) {
            kept.push(lines[index++]);
            continue;
        }
        const besideBlock = lines[index - 1]?.block || lines[end]?.block;
        // Pushed one at a time: a run can be longer than the arguments a single call may take.
        if (!besideBlock) for (let at = index; at < end; at++) kept.push(lines[at]);
        index = end;
    }
    return kept;
}

/** A line break is drawn only between two lines of text. */
function breakBefore(previous, line) {
    if (!previous || previous.block || line.block) return '';
    return '\n';
}

/**
 * The rendered body keeps the author's line breaks (`white-space: pre-wrap`), so a break beside a
 * heading, list, quote, rule or code block drew as a blank line on top of that block's own margin:
 * "## A", a blank line, "## B" came out three lines apart (VIBE-409). Blocks carry their own
 * spacing, so the breaks and blank lines that touch one are dropped. Text keeps every break it had.
 */
function joinLines(lines) {
    const kept = withoutBlanksBesideBlocks(lines);
    return kept.map((line, index) => breakBefore(kept[index - 1], line) + line.html).join('');
}

export function styleBoardMarkdown(escaped) {
    let list = null;
    const lines = [];
    const closeList = () => { if (list) lines.push({ html: `</${list}>`, block: true }); list = null; };
    for (const line of escaped.split(/\r?\n/)) {
        const item = line.match(/^\s{0,3}(?:([-+*])|\d+[.)])\s+(.+)$/);
        if (!item) {
            closeList();
            lines.push(plainLine(line));
            continue;
        }
        const kind = item[1] ? 'ul' : 'ol';
        if (kind !== list) { closeList(); lines.push({ html: `<${kind}>`, block: true }); list = kind; }
        lines.push({ html: listItem(item[2]), block: true });
    }
    closeList();
    return joinLines(lines);
}

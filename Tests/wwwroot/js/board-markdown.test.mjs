import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { styleBoardMarkdown } from '../../../VibeRails/wwwroot/js/modules/board-markdown.js';
import { renderCommentHtml } from '../../../VibeRails/wwwroot/js/modules/board-text.js';

// The rendered body keeps line breaks (white-space: pre-wrap), so a break left beside a block element
// draws as a blank line on top of that block's own margin (VIBE-409).

test('line breaks and blank lines that touch a heading, list, quote or rule are dropped', () => {
    assert.equal(styleBoardMarkdown('## Research\n\n## Findings\n\n**Verified**\n- one\n- two\n\n**Next**\n- three'),
        '<h2>Research</h2><h2>Findings</h2><strong>Verified</strong><ul><li>one</li><li>two</li></ul><strong>Next</strong><ul><li>three</li></ul>');
    assert.equal(styleBoardMarkdown('before\n\n\n# Title\n\n\nafter'), 'before<h1>Title</h1>after');
    assert.equal(styleBoardMarkdown('text\n&gt; quote\ntext\n---\nend'), 'text<blockquote>quote</blockquote>text<hr>end');
    assert.equal(styleBoardMarkdown('1. first\n2. second\n\n- other'), '<ol><li>first</li><li>second</li></ol><ul><li>other</li></ul>');
    assert.equal(styleBoardMarkdown('- [x] done\n- [ ] open'),
        '<ul><li><span role="img" aria-label="Checked">☑</span> done</li><li><span role="img" aria-label="Unchecked">☐</span> open</li></ul>');
});

test('plain text keeps every line break and blank line the author typed', () => {
    assert.equal(styleBoardMarkdown('one\ntwo\n\nthree\n\n\nfour'), 'one\ntwo\n\nthree\n\n\nfour');
    assert.equal(styleBoardMarkdown('\nlead and trail\n'), '\nlead and trail\n');
    assert.equal(styleBoardMarkdown('a **bold** line\nand *more*'), 'a <strong>bold</strong> line\nand <em>more</em>');
    assert.equal(styleBoardMarkdown(''), '');
});

test('a run of blank lines is dropped only where a block touches either end of it', () => {
    assert.equal(styleBoardMarkdown('a\n\n\n\nb'), 'a\n\n\n\nb');
    assert.equal(styleBoardMarkdown('a\n\n\n\n- b\n\n\n\nc'), 'a<ul><li>b</li></ul>c');
    assert.equal(styleBoardMarkdown('\n\n# T'), '<h1>T</h1>');
    assert.equal(styleBoardMarkdown('# T\n\n'), '<h1>T</h1>');
    assert.equal(styleBoardMarkdown('a\n\n# T\n\nb\n\nc'), 'a<h1>T</h1>b\n\nc');
});

test('the longest run of blank lines a comment can hold is judged once, not once per line', () => {
    // VIBE-409 review: every blank line looked for its own nearest neighbours, so a run of n lines cost
    // n squared. 49,000 of them fit under the 50,000-character comment limit and took over seven seconds.
    const blanks = '\n'.repeat(49_000);
    const started = performance.now();
    assert.equal(styleBoardMarkdown(`before${blanks}after`), `before${blanks}after`);
    assert.equal(styleBoardMarkdown(`# Title${blanks}after`), '<h1>Title</h1>after');
    assert.equal(styleBoardMarkdown(`before${blanks}- item`), 'before<ul><li>item</li></ul>');
    assert.equal(styleBoardMarkdown(blanks), blanks);
    assert.equal(renderCommentHtml(`before${blanks}after`), `before${blanks}after`);
    const elapsed = performance.now() - started;
    assert.ok(elapsed < 2000, `five bodies of 49,000 blank lines took ${Math.round(elapsed)} ms`);
});

test('a fenced code block alone on its line is a block; inline code alone on a line keeps its breaks', () => {
    const fenced = renderCommentHtml('Before\n\n```js\nconst a = 1;\n```\n\nAfter');
    assert.equal(fenced, 'Before<div class="board-code-wrap"><span class="board-code-lang">js</span><pre class="board-code"><code>const a = 1;</code></pre></div>After');
    // The same fence inside a sentence is not a line of its own: nothing around it is dropped.
    assert.match(renderCommentHtml('see ```x``` here\nnext'), /^see <div class="board-code-wrap">.*<\/div> here\nnext$/s);
    assert.equal(renderCommentHtml('one\n`alone`\ntwo'), 'one\n<code class="board-inline-code">alone</code>\ntwo');
    assert.equal(renderCommentHtml('one\n\n@src/file.cs\n\ntwo'), 'one\n\n<code class="board-file-ref">@src/file.cs</code>\n\ntwo');
});

test('escaped input can never start a block, and Markdown off changes nothing', () => {
    // A typed tag is escaped before this runs, so it is text: its line breaks stay.
    assert.equal(renderCommentHtml('a\n<h2>x</h2>\nb'), 'a\n&lt;h2&gt;x&lt;/h2&gt;\nb');
    assert.equal(renderCommentHtml('# Title\n\ntext', { markdown: false }), '# Title\n\ntext');
    // A sentinel typed by hand cannot exist: control characters are stripped first.
    assert.equal(renderCommentHtml('a\n\u0000F0\u0000\nb'), 'a\nF0\nb');
});

test('the comment body gives blocks their own spacing', () => {
    const html = readFileSync('VibeRails/wwwroot/index.html', 'utf8');
    assert.match(html, /\.board-comment-body :is\(h1,h2,h3,h4,h5,h6\) \{[^}]*margin: \.85em 0 \.3em;/);
    assert.match(html, /\.board-comment-body :is\(ul,ol\) \{[^}]*margin: \.2em 0 \.55em;/);
    assert.match(html, /\.board-comment-body > :first-child \{ margin-top: 0; \}/);
    assert.match(html, /\.board-comment-body > :last-child \{ margin-bottom: 0; \}/);
});

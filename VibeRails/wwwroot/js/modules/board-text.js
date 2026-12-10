// ============================================
// Board text rendering
// ============================================
//
// Turns a comment / description body into display HTML.
//
// THE RULE THIS FILE EXISTS TO ENFORCE: escape first, always. `escapeHtml` runs
// over the whole input before any transform, so raw HTML never enters the
// pipeline and cannot survive to the output. An `<img onerror=...>` typed or
// pasted into a comment renders as visible literal text, never as an element.
// That is why this needs no sanitizer — there is nothing to sanitize, because
// no transform below ever reintroduces markup from user input. Every tag in the
// output is one this file wrote itself.
//
// If you add a transform here, it MUST hold that property. In particular:
//   - never interpolate raw (unescaped) user text into a tag
//   - never let user text decide an attribute value except through an allowlist
//     (see how images resolve through the attachment record, not through the
//      URL in the text)
//
// The supported syntax is deliberately tiny — fenced code, inline code, images,
// file/session/card/commit references and a small, optional Markdown subset.

import { escapeHtml } from './utils.js';
import { styleBoardMarkdown } from './board-markdown.js';

// Sentinels park every generated fragment until parsing is complete, so no
// transform can rewrite generated attributes or code. U+0000 cannot collide:
// control characters are stripped from the input first and tokens cannot cross it.
// A fenced code block is parked as F, not B: board-markdown.js treats one that stands
// alone on its line as a block, so the line breaks around it are not drawn as blank lines.
const BLOCK_OPEN = '\u0000B';
const FENCE_OPEN = '\u0000F';
const BLOCK_CLOSE = '\u0000';

const FENCE_RE = /```([a-zA-Z0-9_+#.-]*)[ \t]*\r?\n?([\s\S]*?)```/g;
const INLINE_CODE_RE = /`([^`\n]+)`/g;
const IMAGE_RE = /!\[([^\]\n]*)\]\(attachment:([A-Za-z0-9_-]+)\)/g;
const CHECK_LINK_RE = /\[([^\]\n]+)\]\(check:[a-f0-9]{32}\)/g;
// Parse inline constructs together: a URL/backtick inside an image caption is
// caption text, and image syntax/URLs inside inline code are code. Trailing URL
// punctuation is excluded so "see https://x.com/a." does not swallow the period.
//
// `[label](check:<32 hex>)` (VIBE-362) is a saved card check: the editor opens its report. The id
// is a strict pattern, so it can sit in an attribute; the label was escaped with the source.
//
// `@path` file references (VB-35) sit right after inline code so `@x` stays code.
// A reference starts the text or follows whitespace — an email or "@claude" in
// the middle of a sentence is prose — and is either `@"a quoted path"` (already
// escaped here, so the quotes read &quot;) or a bare run of non-space characters.
// `&` is excluded from the bare run, so no escaped entity (&lt; &quot; &amp;) can
// ever be part of a token: an `@<img onerror>` stays literal text. Like URLs, a
// trailing period/comma/bracket stays outside the reference. A bare reference
// must also contain a slash or a dot (see the callback), so it looks like a path.
const INLINE_TOKEN_RE = /`(?<code>[^`\n\u0000]+)`|[@!]\[(?<cardLabel>[^\]\n\u0000]+)\]\(card:(?<cardId>[A-Za-z0-9_-]+)\)|\[(?<checkLabel>[^\]\n\u0000]+)\]\(check:(?<checkId>[a-f0-9]{32})\)|(?<![^\s])@(?:&quot;(?<quotedPath>[^\n\u0000]+?)&quot;|(?<barePath>[^\s&`\u0000]*[^\s&`\u0000.,;:!?)\]}]))|!\[(?<alt>[^\]\n\u0000]*)\]\(attachment:(?<id>[A-Za-z0-9_-]+)\)|(?<![^\s])!(?<session>[a-fA-F0-9]{8}-[a-fA-F0-9]{4}-[a-fA-F0-9]{4}-[a-fA-F0-9]{4}-[a-fA-F0-9]{12}|[a-fA-F0-9]{32})(?![\w-])|(?<![^\s])!(?<cardKey>[A-Za-z][A-Za-z0-9]{0,15}-(?:[A-Za-z0-9]{5,10}-)?\d+)(?![\w-])|(?<![^\s])#(?<commit>[a-fA-F0-9]{7,40})(?![\w-])|(?<!!)(?<!\[)\[(?<label>[^\]\n\u0000]+)\]\((?<href>https?:\/\/[^\s()\u0000]+)\)|\bhttps?:\/\/[^\s<>"'`\u0000]+[^\s<>"'`.,;:!?)\]}\u0000]/g;
const BARE_FILE_REF_LOOKS_LIKE_A_PATH = /[./]/;
const RASTER_DATA_URL_RE = /^data:image\/(?:png|jpe?g|gif|webp);base64,[A-Za-z0-9+/=\s]+$/i;

/** Strips control characters that would corrupt the sentinels or the display. */
function stripControlChars(value) {
    // C0 controls except tab, newline and carriage return (real content in a
    // comment body), plus DEL.
    // eslint-disable-next-line no-control-regex
    return String(value ?? '').replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]/g, '');
}

function renderCodeBlock({ lang, body }) {
    // `lang` is matched by a character-class regex, so it is already restricted
    // to safe characters, and it is escaped again here for good measure.
    const label = lang ? `<span class="board-code-lang">${escapeHtml(lang)}</span>` : '';
    // Trailing newline before the closing fence is the author's delimiter, not content.
    const code = body.replace(/\r?\n$/, '');
    return `<div class="board-code-wrap">${label}<pre class="board-code"><code>${code}</code></pre></div>`;
}

/**
 * Renders a comment / description body as display HTML.
 *
 * @param {string} text raw author text (never trusted)
 * @param {{ attachments?: Array<{id: string, url: string, name?: string}> }} options
 *        Images resolve through this list: the id in the text is looked up here
 *        and the *record's* URL is used. A URL written into the text is never
 *        used as a src, so an image can only ever point at our own attachment.
 * @returns {string} HTML safe to assign to innerHTML
 */
export function renderCommentHtml(text, { attachments = [], sessions = [], commits = [], markdown = true, interactiveReferences = true } = {}) {
    const source = stripControlChars(text);
    if (!source.trim()) return '';

    // 1. Escape everything. Nothing below reintroduces markup from user input.
    let work = escapeHtml(source);

    // 2. Park generated markup. No returned fragment is parsed a second time.
    const fragments = [];
    const park = (html, open = BLOCK_OPEN) => {
        const index = fragments.push(html) - 1;
        return `${open}${index}${BLOCK_CLOSE}`;
    };
    work = work.replace(FENCE_RE, (_match, lang, body) => park(renderCodeBlock({ lang, body }), FENCE_OPEN));

    // 3. Only source text is tokenized; generated attributes never enter a regex.
    work = work.replace(INLINE_TOKEN_RE, (match, ...args) => {
        const { code, quotedPath, barePath, alt, id, session, commit, cardId, cardKey, cardLabel, checkId, checkLabel, label, href } = args.at(-1);
        // A local card owned by another repository can display references without
        // sending session/commit requests through the open repository's APIs.
        if (!interactiveReferences && (cardId || cardKey || session || commit)) return park(`<code class="board-inline-code">${match}</code>`);
        // Elsewhere the check's report is not one this card's APIs can open: keep the words only.
        if (!interactiveReferences && checkId) return park(checkLabel);
        if (cardId) return park(`<button type="button" class="board-text-reference" data-board-ref-card="${cardId}">${cardLabel}</button>`);
        if (cardKey) return park(`<button type="button" class="board-text-reference" data-board-ref-card="${cardKey}" data-board-ref-card-key>!${cardKey}</button>`);
        if (checkId) return park(`<button type="button" class="board-text-reference board-check-report-link" data-board-ref-check="${checkId}">`
            + `<i class="fa-solid fa-file-lines" aria-hidden="true"></i> ${checkLabel}</button>`);
        if (session) {
            const linked = sessions.find(item => item.id.replaceAll('-', '').toLowerCase() === session.replaceAll('-', '').toLowerCase());
            return park(`<button type="button" class="board-text-reference" data-board-ref-session="${session}">! ${escapeHtml(linked?.displayName || session)}</button>`);
        }
        if (commit) {
            const linked = commits.find(item => item.sha.startsWith(commit));
            return park(`<button type="button" class="board-text-reference" data-board-ref-commit="${commit}" title="${escapeHtml(linked?.message || commit)}">#${commit.slice(0, 7)}</button>`);
        }
        if (href) return markdown ? park(`<a href="${href}" target="_blank" rel="noopener noreferrer">${label}</a>`) : park(match);
        if (code !== undefined) return park(`<code class="board-inline-code">${code}</code>`);
        if (quotedPath !== undefined || barePath !== undefined) {
            // "@claude" or "@rob" mid-prose: no slash, no extension, not a file.
            if (barePath !== undefined && !BARE_FILE_REF_LOOKS_LIKE_A_PATH.test(barePath)) return match;
            // The whole token is source text that was escaped in step 1; no attribute
            // is built from it (no href in v1), so nothing here can carry markup.
            return park(`<code class="board-file-ref">${match}</code>`);
        }
        if (id !== undefined) {
            const attachment = attachments.find(item => item.id === id);
            // The backend supplies raster data URLs only. Files with authenticated
            // content URLs (and large rasters) open through the separate file viewer.
            if (!attachment) return match;
            if (!RASTER_DATA_URL_RE.test(attachment.url || '')) {
                return /^image\/(png|jpeg|gif|webp)$/.test(attachment.mimeType || '')
                    ? park(`<img class="board-image" alt="${alt}" data-board-image="${escapeHtml(id)}" loading="lazy">`) : match;
            }
            // alt was already escaped with the source; escaping again corrupts names.
            return park(`<img class="board-image" src="${escapeHtml(attachment.url)}" alt="${alt}"`
                + ` data-board-image="${escapeHtml(id)}" loading="lazy">`);
        }
        // Only a literal http(s) source token reaches this branch, already escaped.
        return park(`<a href="${match}" target="_blank" rel="noopener noreferrer">${match}</a>`);
    });

    if (markdown) work = styleBoardMarkdown(work);

    // 4. Reinsert once, after all transforms. Fragments never contain sentinels.
    work = work.replace(/\u0000[BF](\d+)\u0000/g, (_match, index) => fragments[Number(index)]);

    return work;
}

/** One option set for a card's rendered text: its attachments, linked sessions and commits. */
export function boardTextOptions(card) {
    return { attachments: [...(card?.attachments || []), ...(card?.pendingAttachments || []).map(a => ({ ...a, url: a.dataUrl }))],
        sessions: card?.sessions || [], commits: card?.commits || [], markdown: true };
}

/**
 * Plain-text preview for a card tile / list row: strips the little syntax we
 * support so a fenced block does not leak backticks into a one-line summary.
 * `@path` references are left exactly as typed; they read fine in an excerpt.
 */
export function toPlainPreview(text, maxLength = 140) {
    const flat = stripControlChars(text)
        .replace(FENCE_RE, ' [code] ')
        .replace(IMAGE_RE, ' [image] ')
        .replace(CHECK_LINK_RE, '$1')
        .replace(INLINE_CODE_RE, '$1')
        .replace(/\s+/g, ' ')
        .trim();
    return flat.length > maxLength ? `${flat.slice(0, maxLength - 1)}…` : flat;
}

/**
 * Wraps the selected range of a textarea in a fenced code block, or inserts an
 * empty fence at the caret. Returns the new value and where the caret should
 * land, leaving the DOM write to the caller.
 */
export function wrapSelectionAsCode(value, selectionStart, selectionEnd) {
    const before = value.slice(0, selectionStart);
    const selected = value.slice(selectionStart, selectionEnd);
    const after = value.slice(selectionEnd);

    const leadingBreak = before && !before.endsWith('\n') ? '\n' : '';
    const trailingBreak = after && !after.startsWith('\n') ? '\n' : '';
    const body = selected || '';
    const opening = `${leadingBreak}\`\`\`\n`;
    const closing = `\n\`\`\`${trailingBreak}`;

    return {
        value: `${before}${opening}${body}${closing}${after}`,
        // Empty fence: land the caret inside it. With a selection: land after the block.
        selectionStart: before.length + opening.length + (selected ? body.length : 0),
        selectionEnd: before.length + opening.length + (selected ? body.length : 0)
    };
}

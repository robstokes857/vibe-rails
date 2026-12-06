// Find in a terminal tab (VB-767KV-466): the find bar, the shortcuts that open and step it, and
// the colours the search addon draws its matches in.
//
// The bar replaces a browser prompt dialog, which a VS Code webview ignores (no `allow-modals`). It is
// an overlay in the tab panel, a sibling of the xterm host like the toast layer, so the fit addon
// never measures it and opening it never resizes the PTY. Nothing is written to the PTY.
//
// Shortcuts never take a key a program needs: Ctrl+G (Claude Code and Codex open the prompt in an
// external editor) and plain Ctrl+F (readline: forward one character) always reach the program.
// Cmd+F on a Mac and Ctrl+Shift+F elsewhere open the bar; Cmd+G / Cmd+Shift+G step on a Mac.

export const SEARCH_HIGHLIGHT_LIMIT = 1000;

const FALLBACK_BACKGROUND = [30, 30, 30];
const FALLBACK_ACCENT = [220, 220, 170];

export function isMacPlatform(nav = globalThis.navigator) {
    const platform = nav?.userAgentData?.platform || nav?.platform || '';
    return /mac|iphone|ipad|ipod/i.test(platform);
}

export function findShortcutLabel(mac) {
    return mac ? '⌘F' : 'Ctrl+Shift+F';
}

export function findShortcutKeys(mac) {
    return mac ? 'Meta+F' : 'Control+Shift+F';
}

function macFindShortcut(event, key) {
    if (!event.metaKey || event.ctrlKey) return null;
    if (key === 'f') return event.shiftKey ? null : 'open';
    if (key === 'g') return event.shiftKey ? 'previous' : 'next';
    return null;
}

function otherFindShortcut(event, key) {
    const chord = event.ctrlKey && event.shiftKey && !event.metaKey;
    return chord && key === 'f' ? 'open' : null;
}

/**
 * What a keydown in the terminal means for find: 'open', 'next', 'previous', or null when the key
 * belongs to the program.
 */
export function findShortcutFor(event, mac) {
    if (event?.type !== 'keydown' || event.altKey) return null;
    const key = String(event.key || '').toLowerCase();
    return mac ? macFindShortcut(event, key) : otherFindShortcut(event, key);
}

/** What a keydown inside the find bar's field does: 'next', 'previous', 'close' or null. */
export function findBarKeyAction(event, mac) {
    if (event?.key === 'Escape') return 'close';
    if (event?.key === 'Enter' || event?.key === 'F3') return event.shiftKey ? 'previous' : 'next';
    const shortcut = findShortcutFor(event, mac);
    return shortcut === 'open' ? 'select' : shortcut;
}

function parseHex(text) {
    const match = /^#([0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})$/i.exec(text);
    if (!match) return null;
    const digits = match[1].length === 3
        ? [...match[1]].map(digit => digit + digit).join('')
        : match[1].slice(0, 6);
    return [0, 2, 4].map(start => parseInt(digits.slice(start, start + 2), 16));
}

function parseRgb(text) {
    const match = /^rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})/i.exec(text);
    return match ? match.slice(1, 4).map(value => Math.min(255, Number(value))) : null;
}

/** [r, g, b] from a #rgb, #rrggbb, #rrggbbaa, rgb() or rgba() colour (alpha ignored); else null. */
export function parseTerminalColor(value) {
    if (typeof value !== 'string') return null;
    const text = value.trim();
    return parseHex(text) || parseRgb(text);
}

function mix(color, base, weight) {
    return color.map((channel, index) => Math.round(channel * weight + base[index] * (1 - weight)));
}

function toHex(rgb) {
    return `#${rgb.map(channel => channel.toString(16).padStart(2, '0')).join('')}`;
}

/**
 * Search decorations for a terminal theme. The addon takes #RRGGBB only, and every theme's
 * selection colour is rgba(), so the matches are the theme's yellow blended into its background:
 * faint for every match, stronger with a yellow border for the current one.
 */
export function searchDecorationsFor(theme = {}) {
    const background = parseTerminalColor(theme?.background) || FALLBACK_BACKGROUND;
    const accent = parseTerminalColor(theme?.yellow) || FALLBACK_ACCENT;
    return {
        matchBackground: toHex(mix(accent, background, 0.25)),
        matchOverviewRuler: toHex(mix(accent, background, 0.6)),
        activeMatchBackground: toHex(mix(accent, background, 0.45)),
        activeMatchBorder: toHex(accent),
        activeMatchColorOverviewRuler: toHex(accent)
    };
}

/** The bar's count for the addon's onDidChangeResults event (resultIndex -1: none selected). */
export function findCountText({ resultIndex = -1, resultCount = 0 } = {}, limit = SEARCH_HIGHLIGHT_LIMIT) {
    if (!resultCount) return 'No results';
    const total = resultCount >= limit ? `${limit}+` : String(resultCount);
    return resultIndex < 0 ? `${total} matches` : `${resultIndex + 1} of ${total}`;
}

function findBarMarkup(mac) {
    const shortcut = findShortcutLabel(mac);
    return `
        <i class="fa-solid fa-magnifying-glass vb-terminal-find-icon" aria-hidden="true"></i>
        <input type="text" class="vb-terminal-find-input" aria-label="Find in terminal" placeholder="Find"
            autocomplete="off" spellcheck="false" enterkeyhint="search">
        <span class="vb-terminal-find-count" data-find-count aria-live="polite"></span>
        <button type="button" class="vb-terminal-find-btn" data-find-step="previous"
            title="Previous match (Shift+Enter)" aria-label="Previous match"><i class="fa-solid fa-chevron-up" aria-hidden="true"></i></button>
        <button type="button" class="vb-terminal-find-btn" data-find-step="next"
            title="Next match (Enter)" aria-label="Next match"><i class="fa-solid fa-chevron-down" aria-hidden="true"></i></button>
        <button type="button" class="vb-terminal-find-btn" data-find-close
            title="Close (Esc). Open again with ${shortcut}" aria-label="Close find"><i class="fa-solid fa-xmark" aria-hidden="true"></i></button>`;
}

/**
 * The find bar over one terminal. `onFind(term, { previous, incremental })` runs the search
 * (an empty term clears it); `onClose()` runs after the bar hides.
 */
export class TerminalFindBar {
    constructor({ host, mac = isMacPlatform(), onFind, onClose }) {
        this._mac = mac;
        this._onFind = onFind;
        this._onClose = onClose;
        this._root = host.ownerDocument.createElement('div');
        this._root.className = 'vb-terminal-find';
        this._root.setAttribute('role', 'search');
        this._root.setAttribute('aria-label', 'Find in terminal');
        this._root.hidden = true;
        this._root.innerHTML = findBarMarkup(mac);
        this._input = this._root.querySelector('.vb-terminal-find-input');
        this._count = this._root.querySelector('[data-find-count]');
        this._bind();
        host.appendChild(this._root);
    }

    get isOpen() {
        return !this._root.hidden;
    }

    get term() {
        return this._input.value;
    }

    open(seed = '') {
        if (seed) this._input.value = seed;
        this._root.hidden = false;
        this._input.focus();
        this._input.select();
        if (this._input.value) this._find({ incremental: true });
    }

    close() {
        if (!this.isOpen) return;
        this._root.hidden = true;
        this._count.textContent = '';
        this._onClose?.();
    }

    showResults(event) {
        if (this.isOpen && this._input.value) this._count.textContent = findCountText(event);
    }

    dispose() {
        this._root.remove();
    }

    _bind() {
        this._input.addEventListener('input', () => this._find({ incremental: true }));
        this._input.addEventListener('keydown', event => this._onKeydown(event));
        for (const button of this._root.querySelectorAll('[data-find-step]')) {
            button.addEventListener('click', () => this._find({ previous: button.dataset.findStep === 'previous' }));
        }
        this._root.querySelector('[data-find-close]').addEventListener('click', () => this.close());
    }

    _onKeydown(event) {
        const action = findBarKeyAction(event, this._mac);
        if (!action) return;
        // Handled here: the app's Escape handler skips a key whose default was prevented.
        event.preventDefault();
        event.stopPropagation();
        if (action === 'close') this.close();
        else if (action === 'select') this._input.select();
        else this._find({ previous: action === 'previous' });
    }

    _find({ previous = false, incremental = false }) {
        const term = this._input.value;
        if (!term) this._count.textContent = '';
        this._onFind?.(term, { previous, incremental });
    }
}

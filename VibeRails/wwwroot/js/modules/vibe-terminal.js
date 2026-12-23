import { installServerAnsweredQueries, windowsPtyOptionFor } from './terminal-device-queries.js';
import {
    SEARCH_HIGHLIGHT_LIMIT,
    TerminalFindBar,
    findShortcutFor,
    isMacPlatform,
    searchDecorationsFor
} from './terminal-find.js';
import { createTerminalLinkHandler, openTerminalLink } from './terminal-links.js';

/** The colors of a terminal nobody themed. Terminal settings lists them as "Default". */
export const DEFAULT_TERMINAL_THEME = Object.freeze({
    background: '#1e1e1e',
    foreground: '#d4d4d4',
    cursor: '#d4d4d4',
    cursorAccent: '#1e1e1e',
    selectionBackground: '#264f78',
    black: '#1e1e1e',
    red: '#f44747',
    green: '#608b4e',
    yellow: '#dcdcaa',
    blue: '#569cd6',
    magenta: '#c586c0',
    cyan: '#4ec9b0',
    white: '#d4d4d4',
    brightBlack: '#808080',
    brightRed: '#f44747',
    brightGreen: '#608b4e',
    brightYellow: '#dcdcaa',
    brightBlue: '#569cd6',
    brightMagenta: '#c586c0',
    brightCyan: '#4ec9b0',
    brightWhite: '#ffffff'
});

const DEFAULT_TERMINAL_FONT_FAMILY = 'Menlo, Monaco, Consolas, "Cascadia Mono", "Liberation Mono", "Courier New", monospace';
const DEFAULT_TERMINAL_SCROLLBACK = 20000;
const HIDDEN_CURSOR_COLOR = 'rgba(0, 0, 0, 0)';
const DEFAULT_MINIMUM_CONTRAST = 3;
// xterm.js draws a one-pixel bar by default, which is hard to find in a large window.
const CURSOR_WIDTH_FOR_SHAPE = Object.freeze({ block: 1, underline: 1, bar: 2 });

function buildTerminalTheme(theme = null) {
    return {
        ...DEFAULT_TERMINAL_THEME,
        ...(theme && typeof theme === 'object' ? theme : {})
    };
}

function isLikelyMobileViewport() {
    try {
        if (window.matchMedia?.('(hover: none) and (pointer: coarse)')?.matches) {
            return true;
        }

        if (window.matchMedia?.('(max-width: 992px)')?.matches) {
            return true;
        }
    } catch {
        // no-op
    }

    return false;
}

/**
 * Reusable xterm.js renderer for all Web UI terminal surfaces.
 * Handles creation, fit lifecycle, resize listeners, and safe byte writes.
 */
export class VibeTerminal {
    constructor({
        outputEl,
        cols = 120,
        rows = 30,
        fontFamily = DEFAULT_TERMINAL_FONT_FAMILY,
        disableStdin = false,
        desktopFontSize = 14,
        mobileFontSize = 14,
        desktopLineHeight = 1.12,
        mobileLineHeight = 1.2,
        scrollOnWrite = true,
        scrollback = DEFAULT_TERMINAL_SCROLLBACK,
        // Only terminals that may be screenshotted (opt-in push tabs) need a readable WebGL
        // drawing buffer; enabling preserveDrawingBuffer globally costs every renderer. Default
        // off — TerminalTab passes this from the tab's notify opt-in.
        enableImageCapture = false,
        // A positioned element beside outputEl that holds the find bar (TerminalTab passes its tab
        // panel). Without one there is no find bar and the find shortcuts reach the program.
        findHost = null,
        // Copy takes precedence. Only an unselected Ctrl+C asks the host whether
        // xterm should send an interrupt. Other terminal surfaces keep xterm's default.
        onCopy = null,
        onInterrupt = null
    } = {}) {
        if (!outputEl) {
            throw new Error('VibeTerminal requires { outputEl }.');
        }
        if (typeof window.Terminal !== 'function') {
            throw new Error('xterm Terminal global was not found. Load xterm.js before VibeTerminal.');
        }

        this._outputEl = outputEl;
        this._desktopFontSize = desktopFontSize;
        this._mobileFontSize = mobileFontSize;
        this._desktopLineHeight = desktopLineHeight;
        this._mobileLineHeight = mobileLineHeight;
        this._scrollOnWrite = scrollOnWrite;
        this._fontFamily = fontFamily;
        this._enableImageCapture = enableImageCapture === true;
        this._findHost = findHost;
        this._onCopy = onCopy;
        this._onInterrupt = onInterrupt;
        this._findBar = null;
        this._mac = isMacPlatform();
        this._searchDecorations = null;
        this._searchDecorationsTheme = null;
        this._searchResultsDispose = null;

        this._onFitChange = null;
        this._onProgress = null;
        this._lastCols = null;
        this._lastRows = null;
        this._lastFitWidth = null;
        this._lastFitHeight = null;
        this._searchTerm = '';

        this._resizeDebounceId = null;
        this._scrollRafId = null;
        this._fitRafId = null;
        this._cursorRestoreTimeoutId = null;
        this._resizeObserver = null;
        this._windowResizeHandler = null;
        this._visualViewportResizeHandler = null;
        this._visualViewportScrollHandler = null;
        this._customKeyEventHandlers = [];
        this._followOutput = true;
        this._onScrollDispose = null;
        this._theme = buildTerminalTheme();
        this._cancelDeferredTheme = null;
        this._cursorSuppressed = false;
        this._bundledConsoleHost = false;
        this._restoreDeviceQueryReplies = null;

        const metrics = this._getResponsiveMetrics();
        this._terminal = new window.Terminal({
            cols,
            rows,
            fontFamily: this._fontFamily,
            fontSize: metrics.fontSize,
            lineHeight: metrics.lineHeight,
            fontLigatures: false,
            allowProposedApi: true,
            disableStdin,
            convertEol: false,
            scrollback,
            minimumContrastRatio: DEFAULT_MINIMUM_CONTRAST,
            rightClickSelectsWord: true,
            // cursorBlink stays explicitly false. The CLI's own escape sequences own the cursor:
            // whether it shows, where it is and, when it asks, its shape. A saved shape is only the
            // fallback for a program that asks for none (setCursorShape; rules in terminal-appearance.js).
            cursorBlink: false,
            theme: this._getAppliedTheme(),
            // OSC 8 hyperlinks: without a handler xterm.js asks with a native confirm().
            linkHandler: createTerminalLinkHandler(() => this._terminal?.element)
        });

        this._searchAddon = null;
        this._webLinksAddon = null;
        this._progressAddon = null;

        this._terminal.attachCustomKeyEventHandler((event) => this._runCustomKeyEventHandlers(event));

        this._fitAddon = null;
        if (window.FitAddon?.FitAddon) {
            this._fitAddon = new window.FitAddon.FitAddon();
            this._terminal.loadAddon(this._fitAddon);
        }

        if (window.SearchAddon?.SearchAddon) {
            this._searchAddon = new window.SearchAddon.SearchAddon({ highlightLimit: SEARCH_HIGHLIGHT_LIMIT });
            this._terminal.loadAddon(this._searchAddon);
            this._searchResultsDispose = this._searchAddon.onDidChangeResults?.(
                (results) => this._findBar?.showResults(results)) || null;
        }

        if (window.WebLinksAddon?.WebLinksAddon) {
            this._webLinksAddon = new window.WebLinksAddon.WebLinksAddon((_event, uri) => openTerminalLink(uri));
            this._terminal.loadAddon(this._webLinksAddon);
        }

        if (window.UnicodeGraphemesAddon?.UnicodeGraphemesAddon) {
            this._terminal.loadAddon(new window.UnicodeGraphemesAddon.UnicodeGraphemesAddon());
            this._terminal.unicode.activeVersion = '15-graphemes';
        }

        if (window.ProgressAddon?.ProgressAddon) {
            this._progressAddon = new window.ProgressAddon.ProgressAddon();
            this._terminal.loadAddon(this._progressAddon);
            this._progressAddon.onChange((progress) => {
                if (typeof this._onProgress === 'function') {
                    this._onProgress(progress);
                }
            });
        }

        this._bindSearchShortcuts();

        this._terminal.open(this._outputEl);

        // When right-clicking the terminal (especially with WebGL, where a canvas
        // overlays the hidden textarea), ensure the textarea has focus so that the
        // browser's context-menu "Paste" fires the paste event on the textarea
        // where our listener lives.
        this._outputEl.addEventListener('contextmenu', () => {
            this._terminal?.textarea?.focus();
        });

        const preferWebgl = (() => {
            try { return localStorage.getItem('viberails_terminal_webgl') !== 'false'; }
            catch { return true; }
        })();

        // Initialised to null so that whichever renderer wins below — including
        // 'dom' as a final fallback — produces a real transition that fires
        // _rendererListeners. This matters for any listener registered after
        // construction that wants the initial value via change events alone.
        this._activeRenderer = null;
        this._rendererListeners = new Set();

        // CanvasAddon does not expose onContextLoss in its public API, so 2D
        // context loss (rare under memory pressure) is unrecoverable here.
        // WebGL has the event and falls back to canvas → dom on loss.
        const tryCanvas = () => {
            if (!window.CanvasAddon?.CanvasAddon) return false;
            try {
                this._terminal.loadAddon(new window.CanvasAddon.CanvasAddon());
                this._setActiveRenderer('canvas');
                return true;
            } catch (e) {
                console.warn('Canvas addon failed:', e);
                return false;
            }
        };
        const tryWebgl = () => {
            if (!preferWebgl || !window.WebglAddon?.WebglAddon) return false;
            try {
                // preserveDrawingBuffer keeps the WebGL canvas readable via toDataURL/drawImage
                // (otherwise readback is blank after compositing), which captureImage() relies on
                // for screenshot push notifications. Only enabled for capture-eligible tabs so we
                // don't pay the readback cost on every terminal.
                const addon = new window.WebglAddon.WebglAddon(this._enableImageCapture);
                this._terminal.loadAddon(addon);
                addon.onContextLoss(() => {
                    try { addon.dispose(); } catch {}
                    if (!tryCanvas()) this._setActiveRenderer('dom');
                });
                this._setActiveRenderer('webgl');
                return true;
            } catch (e) {
                console.warn('WebGL addon failed:', e);
                return false;
            }
        };
        if (!tryWebgl() && !tryCanvas()) this._setActiveRenderer('dom');

        // Do not load xterm's ClipboardAddon here. It registers an OSC 52 handler,
        // which would let arbitrary PTY output read or overwrite the browser clipboard
        // without a user gesture. User-initiated copy shortcuts are handled below.
        this._onScrollDispose = this._terminal.onScroll(() => {
            this._followOutput = this._isNearBottom(1);
        });

        this._syncCursorVisibilityClass();
        this.patchTextarea();
    }

    _getResponsiveMetrics() {
        const mobile = isLikelyMobileViewport();
        return {
            fontSize: mobile ? this._mobileFontSize : this._desktopFontSize,
            lineHeight: mobile ? this._mobileLineHeight : this._desktopLineHeight
        };
    }

    _notifyFitChange(force = false) {
        if (typeof this._onFitChange !== 'function' || !this._terminal) {
            return;
        }

        const cols = this._terminal.cols;
        const rows = this._terminal.rows;
        if (!force && cols === this._lastCols && rows === this._lastRows) {
            return;
        }

        this._lastCols = cols;
        this._lastRows = rows;
        this._onFitChange(cols, rows);
    }

    _debounceFit(delayMs) {
        if (this._resizeDebounceId) {
            clearTimeout(this._resizeDebounceId);
        }
        this._resizeDebounceId = setTimeout(() => this.fit(), delayMs);
    }

    _runCustomKeyEventHandlers(event) {
        for (const handler of this._customKeyEventHandlers) {
            try {
                if (handler(event) === false) {
                    return false;
                }
            } catch {
                // A failed hint must not forward a key the handler already consumed.
                if (event.defaultPrevented) return false;
            }
        }

        return true;
    }

    _getAppliedTheme() {
        if (!this._cursorSuppressed || this._activeRenderer === 'canvas') {
            return {
                ...this._theme
            };
        }

        return {
            ...this._theme,
            cursor: HIDDEN_CURSOR_COLOR,
            cursorAccent: HIDDEN_CURSOR_COLOR
        };
    }

    _syncCursorVisibilityClass() {
        this._outputEl?.classList.toggle('vb-terminal-cursor-suppressed', this._cursorSuppressed);
    }

    _applyTheme() {
        if (!this._terminal) {
            this._syncCursorVisibilityClass();
            return;
        }

        this._terminal.options.theme = this._getAppliedTheme();
        this._syncCursorVisibilityClass();
    }

    _bindSearchShortcuts() {
        this.addCustomKeyEventHandler((event) => {
            if (event.type !== 'keydown') {
                return true;
            }

            const key = (event.key || '').toLowerCase();
            const hasModifier = event.ctrlKey || event.metaKey;
            if (!hasModifier || event.altKey) {
                return true;
            }

            // xterm maps Ctrl + keyCode 67 to ETX even on layouts where key isn't "c".
            if (key === 'c' || event.keyCode === 67) {
                const selected = this._terminal?.getSelection();
                if (!selected && !event.shiftKey) {
                    // Cmd+C stays with the platform. Only plain Ctrl+C can interrupt.
                    return event.metaKey || this._onInterrupt?.(event) !== false;
                }

                this._onCopy?.();
                if (selected) {
                    navigator.clipboard?.writeText(selected).catch(() => {});
                    if (!event.shiftKey) this._terminal.clearSelection();
                }
                return false;
            }

            return this._handleFindShortcut(event);
        });
    }

    // Ctrl+G and plain Ctrl+F always reach the program; see terminal-find.js for the keys.
    _handleFindShortcut(event) {
        const action = this._searchAddon && this._findHost ? findShortcutFor(event, this._mac) : null;
        if (!action) {
            return true;
        }

        // xterm does not cancel a key its handler declines: stop the browser's own find.
        event.preventDefault?.();
        if (action === 'open') {
            this.openSearch(this._selectedSearchSeed());
        } else {
            this._stepSearch(action === 'previous');
        }
        return false;
    }

    get terminal() {
        return this._terminal;
    }

    get textarea() {
        return this._terminal?.textarea || null;
    }

    get cols() {
        return this._terminal?.cols ?? 80;
    }

    get rows() {
        return this._terminal?.rows ?? 24;
    }

    set onFitChange(callback) {
        this._onFitChange = typeof callback === 'function' ? callback : null;
    }

    set onProgress(callback) {
        this._onProgress = typeof callback === 'function' ? callback : null;
    }

    addCustomKeyEventHandler(handler) {
        if (typeof handler !== 'function') {
            return () => {};
        }

        this._customKeyEventHandlers.push(handler);
        return () => {
            this._customKeyEventHandlers = this._customKeyEventHandlers.filter((item) => item !== handler);
        };
    }

    patchTextarea() {
        const ta = this.textarea;
        if (!ta) return;

        ta.setAttribute('autocorrect', 'off');
        ta.setAttribute('autocapitalize', 'none');
        ta.setAttribute('autocomplete', 'off');
        ta.setAttribute('spellcheck', 'false');
        ta.setAttribute('data-gramm', 'false');
        ta.setAttribute('data-gramm_editor', 'false');
        ta.setAttribute('data-enable-grammarly', 'false');
        ta.spellcheck = false;

        // xterm v6 keeps the helper textarea at the live cursor position for IME.
        // Force the browser caret and focus-ring invisible at runtime so only
        // xterm's canvas cursor is ever visible, even if stylesheet ordering changes.
        ta.style.caretColor = 'transparent';
        ta.style.outline = 'none';
        ta.style.opacity = '0';
        ta.style.pointerEvents = 'none';
    }

    onData(callback) {
        if (!this._terminal || typeof callback !== 'function') {
            return () => {};
        }

        const disposable = this._terminal.onData(callback);
        return () => {
            try {
                disposable?.dispose?.();
            } catch {
                // no-op
            }
        };
    }

    input(data, wasUserInput = true) {
        if (!this._terminal || typeof data !== 'string' || data.length === 0) {
            return false;
        }

        // Public xterm.js API: feed programmatic user input through the same
        // onData pipeline as physical keyboard input. TerminalTab owns the one
        // onData subscription that forwards bytes to the PTY/WebSocket.
        this._terminal.input(data, wasUserInput);
        return true;
    }

    paste(text) {
        if (!this._terminal || typeof text !== 'string' || text.length === 0) {
            return;
        }

        this._terminal.paste(text);
    }

    /**
     * Tells the renderer which Windows console host the session's PTY runs under (VIBE-354).
     * `bundled` is true only for a session the server reported as running on the bundled
     * conpty.dll host. Call it before attaching to a session; it is cheap and idempotent.
     *
     * For such a session two things change, and nothing else:
     *  - xterm.js stops answering terminal queries; the server is the one responder
     *    (terminal-device-queries.js). A second or a late answer types into the program.
     *  - xterm.js stops re-wrapping lines on a resize and grows by adding rows at the bottom
     *    (`windowsPty`). That host repaints nothing after a resize and is told the cursor of the
     *    server's emulator, which lays the screen out that way.
     * Every other session keeps xterm.js's defaults exactly as before.
     */
    setConsoleHost({ bundled = false } = {}) {
        if (!this._terminal) {
            return;
        }

        const next = bundled === true;
        if (next && !this._restoreDeviceQueryReplies) {
            this._restoreDeviceQueryReplies = installServerAnsweredQueries(this._terminal);
        } else if (!next && this._restoreDeviceQueryReplies) {
            this._restoreDeviceQueryReplies();
            this._restoreDeviceQueryReplies = null;
        }

        const windowsPty = windowsPtyOptionFor({ bundled: next });
        const current = this._terminal.options.windowsPty || {};
        if (current.backend !== windowsPty.backend || current.buildNumber !== windowsPty.buildNumber) {
            this._terminal.options.windowsPty = windowsPty;
        }

        this._bundledConsoleHost = next;
    }

    /** True while this renderer is attached to a session on the bundled Windows console host. */
    get usesBundledConsoleHost() {
        return this._bundledConsoleHost === true;
    }

    isBracketedPasteModeEnabled() {
        return this._terminal?.modes?.bracketedPasteMode === true;
    }

    createBracketedPastePayload(text) {
        if (typeof text !== 'string' || text.length === 0) {
            return '';
        }

        if (!this.isBracketedPasteModeEnabled()) {
            return text;
        }

        // Neutralize any bracketed-paste markers embedded in the text itself. Without
        // this, an embedded paste-end marker (ESC[201~) closes paste mode early and the
        // bytes after it reach the shell/agent as live keystrokes — a paste-injection
        // breakout. Strip both markers (the start marker too, so it can't mask bytes).
        const ESC = String.fromCharCode(27);
        text = text.split(ESC + '[200~').join('').split(ESC + '[201~').join('');

        return `\u001b[200~${text}\u001b[201~`;
    }

    attachClipboardPaste(callback) {
        if (!this._terminal) return;

        // Handle ALL paste operations (Ctrl+V and right-click) via the paste event.
        // Using capture + stopImmediatePropagation blocks xterm's own bubble-phase paste
        // listener, which would otherwise also fire onData and cause a double-send.
        const ta = this._terminal.textarea;
        if (ta) {
            ta.addEventListener('paste', (e) => {
                e.preventDefault();
                e.stopImmediatePropagation();
                const text = e.clipboardData?.getData('text/plain') ?? '';
                if (text && typeof callback === 'function') {
                    callback(text);
                }
            }, true);
        }

        // Prevent xterm from processing Ctrl+V as a key; the actual paste text
        // arrives via the paste event above.
        this.addCustomKeyEventHandler((event) => {
            if (event.type === 'keydown'
                && (event.ctrlKey || event.metaKey)
                && !event.altKey
                && (event.key || '').toLowerCase() === 'v') {
                return false;
            }
            return true;
        });
    }

    /** Opens the find bar (terminal-find.js) over this terminal; false when it has none. */
    openSearch(initialQuery = '') {
        const bar = this._ensureFindBar();
        if (!bar) {
            return false;
        }

        bar.open(typeof initialQuery === 'string' && initialQuery ? initialQuery : this._searchTerm);
        return true;
    }

    closeSearch() {
        this._findBar?.close();
    }

    get isSearchOpen() {
        return this._findBar?.isOpen === true;
    }

    _ensureFindBar() {
        if (!this._searchAddon || !this._findHost) {
            return null;
        }

        this._findBar ??= new TerminalFindBar({
            host: this._findHost,
            mac: this._mac,
            onFind: (term, options) => this._findFromBar(term, options),
            onClose: () => this._onFindBarClosed()
        });
        return this._findBar;
    }

    _findFromBar(term, { previous = false, incremental = false } = {}) {
        if (!term.trim()) {
            this._searchTerm = '';
            this._searchAddon?.clearDecorations();
            return false;
        }

        return previous ? this.findPrevious(term) : this.findNext(term, { incremental });
    }

    // Clearing the decorations also forgets the term, which stops the addon searching again
    // after every burst of output while nobody is looking.
    _onFindBarClosed() {
        this._searchAddon?.clearDecorations();
        this.focus();
    }

    _stepSearch(previous) {
        if (!this._findBar?.isOpen || !this._searchTerm) {
            this.openSearch();
            return;
        }

        if (previous) {
            this.findPrevious();
        } else {
            this.findNext();
        }
    }

    _selectedSearchSeed() {
        const selection = this._terminal?.getSelection?.() || '';
        return selection.length <= 200 && !/[\r\n]/.test(selection) ? selection : '';
    }

    _searchDecorationsForTheme() {
        if (this._searchDecorationsTheme !== this._theme) {
            this._searchDecorations = searchDecorationsFor(this._theme);
            this._searchDecorationsTheme = this._theme;
        }
        return this._searchDecorations;
    }

    findNext(term = '', options = {}) {
        return this._runSearch('findNext', term, options);
    }

    findPrevious(term = '', options = {}) {
        return this._runSearch('findPrevious', term, options);
    }

    _runSearch(method, term, options) {
        if (!this._searchAddon) {
            return false;
        }

        if (typeof term === 'string' && term.trim().length > 0) {
            this._searchTerm = term;
        }

        if (!this._searchTerm) {
            return false;
        }

        try {
            return this._searchAddon[method](this._searchTerm, {
                caseSensitive: false,
                regex: false,
                wholeWord: false,
                decorations: this._searchDecorationsForTheme(),
                ...options
            });
        } catch {
            return false;
        }
    }

    write(data) {
        this._writeInternal(data);
    }

    writeAsync(data) {
        return new Promise(resolve => {
            if (!this._terminal || data == null) {
                resolve();
                return;
            }

            this._writeInternal(data, resolve);
        });
    }

    _writeInternal(data, onDone = null) {
        if (!this._terminal || data == null) return;
        const shouldFollow = this._scrollOnWrite && this._followOutput && this._isNearBottom(1);
        const afterWrite = shouldFollow || typeof onDone === 'function'
            ? () => {
                if (shouldFollow) this.scrollToBottom();
                onDone?.();
            }
            : undefined;

        if (typeof data === 'string') {
            this._terminal.write(data, afterWrite);
        } else if (data instanceof ArrayBuffer) {
            this._terminal.write(new Uint8Array(data), afterWrite);
        } else if (ArrayBuffer.isView(data)) {
            this._terminal.write(new Uint8Array(data.buffer, data.byteOffset, data.byteLength), afterWrite);
        } else {
            onDone?.();
        }
    }

    _isNearBottom(threshold = 1) {
        if (!this._terminal?.buffer?.active) {
            return true;
        }

        const buffer = this._terminal.buffer.active;
        const gap = buffer.baseY - buffer.viewportY;
        return gap <= threshold;
    }

    scrollToBottom({ preserveFollow = false } = {}) {
        if (!this._terminal || this._scrollRafId) {
            return;
        }

        if (!preserveFollow) {
            this._followOutput = true;
        }

        this._scrollRafId = requestAnimationFrame(() => {
            this._scrollRafId = null;
            this._terminal?.scrollToBottom();
        });
    }

    setFontSize(size, { fit = true, notify = true, forceNotify = false } = {}) {
        const clamped = Math.max(6, Math.min(72, size));
        this._desktopFontSize = clamped;
        this._mobileFontSize = clamped;
        this._lastFitWidth = null;
        this._lastFitHeight = null;
        this._lastCols = null;
        this._lastRows = null;
        if (this._terminal) {
            this._terminal.options.fontSize = clamped;
            if (fit) {
                this.fit({ force: true, notify, forceNotify });
            }
        }
    }

    setFontFamily(family, { fit = true, notify = true, forceNotify = false } = {}) {
        if (typeof family !== 'string' || family.trim().length === 0) {
            return;
        }

        this._fontFamily = family;
        this._lastFitWidth = null;
        this._lastFitHeight = null;
        this._lastCols = null;
        this._lastRows = null;

        if (this._terminal) {
            this._terminal.options.fontFamily = family;
            if (fit) {
                this.fit({ force: true, notify, forceNotify });
            }
        }
    }

    getFontSize() {
        return this._terminal?.options.fontSize ?? this._desktopFontSize;
    }

    /**
     * Repaints in `theme`'s colors. `minimumContrastRatio` is the least contrast xterm.js lets text
     * have against its own background; light themes ask for more (terminal-appearance.js).
     */
    setTheme(theme, { minimumContrastRatio = DEFAULT_MINIMUM_CONTRAST } = {}) {
        this._cancelDeferredTheme?.();
        // Both options clear the Canvas text layer immediately. Keep the last frame intact
        // until xterm can repaint it. The render event also covers a missing reset and
        // xterm's own synchronized-output timeout, when no more bytes arrive.
        const terminal = this._terminal;
        if (this._activeRenderer === 'canvas' && terminal?.modes.synchronizedOutputMode) {
            const resume = () => {
                if (this._terminal === terminal && !terminal.modes.synchronizedOutputMode) {
                    this.setTheme(theme, { minimumContrastRatio });
                }
            };
            const parsed = terminal.onWriteParsed(resume);
            const rendered = terminal.onRender(resume);
            this._cancelDeferredTheme = () => {
                parsed.dispose();
                rendered.dispose();
                this._cancelDeferredTheme = null;
            };
            return;
        }
        this._theme = buildTerminalTheme(theme);
        this._applyTheme();
        if (this._terminal) this._terminal.options.minimumContrastRatio = minimumContrastRatio;
    }

    /**
     * The cursor's shape for a program that asks for none. xterm.js keeps a program's own request
     * (DECSCUSR) apart from this option and lets it win, until the program resets it.
     */
    setCursorShape(shape) {
        if (!this._terminal) return;
        const cursorStyle = Object.hasOwn(CURSOR_WIDTH_FOR_SHAPE, shape) ? shape : 'block';
        this._terminal.options.cursorStyle = cursorStyle;
        this._terminal.options.cursorWidth = CURSOR_WIDTH_FOR_SHAPE[cursorStyle];
    }

    getActiveRenderer() {
        return this._activeRenderer;
    }

    // Rasterize the current terminal screen to a PNG data URL for screenshot push
    // notifications. Composites the xterm render-layer canvases (WebGL = one canvas,
    // Canvas addon = stacked layers); needs WebglAddon(preserveDrawingBuffer) above.
    // Returns null for the DOM renderer (no canvas) or on any failure — callers treat
    // a missing image as "send the text notification only". Width is capped to keep
    // the upload within the Front's size limit.
    captureImage() {
        // Capture needs a readable drawing buffer, only set up when this terminal was created
        // capture-eligible (see enableImageCapture / tryWebgl). Otherwise a WebGL readback is
        // blank, so report "no image" and let callers fall back to a text-only notification.
        if (!this._enableImageCapture) return null;
        try {
            const screen = this._outputEl?.querySelector('.xterm-screen');
            const layers = screen ? Array.from(screen.querySelectorAll('canvas')) : [];
            if (!layers.length) return null;

            const w = layers[0].width;
            const h = layers[0].height;
            if (!w || !h) return null;

            const maxWidth = 1400;
            const scale = w > maxWidth ? maxWidth / w : 1;

            const out = document.createElement('canvas');
            out.width = Math.round(w * scale);
            out.height = Math.round(h * scale);

            const ctx = out.getContext('2d');
            if (!ctx) return null;
            // Terminal canvases are transparent over the themed background; fill it in
            // so the screenshot isn't black/transparent.
            ctx.fillStyle = this._terminal?.options?.theme?.background || '#1e1e2e';
            ctx.fillRect(0, 0, out.width, out.height);
            ctx.scale(scale, scale);
            for (const c of layers) {
                // drawImage ignores the CSS that hides Canvas's cursor while Codex streams.
                if (this._cursorSuppressed && c.classList.contains('xterm-cursor-layer')) continue;
                try { ctx.drawImage(c, 0, 0); } catch { /* skip unreadable layer */ }
            }
            return out.toDataURL('image/png');
        } catch {
            return null;
        }
    }

    onRendererChange(listener) {
        if (typeof listener !== 'function') return () => {};
        this._rendererListeners.add(listener);
        return () => this._rendererListeners.delete(listener);
    }

    _setActiveRenderer(renderer) {
        if (this._activeRenderer === renderer) return;
        this._activeRenderer = renderer;
        // A lost WebGL context may leave the transparent cursor colors on its Canvas replacement.
        if (renderer === 'canvas' && this._cursorSuppressed) this._applyTheme();
        for (const listener of this._rendererListeners) {
            try { listener(renderer); } catch (e) { console.warn('renderer listener error:', e); }
        }
    }

    _setCursorSuppressed(suppressed) {
        const changed = this._cursorSuppressed !== suppressed;
        this._cursorSuppressed = suppressed;
        // A theme write clears every Canvas layer. During a split synchronized update (?2026h)
        // xterm cannot repaint the text until ?2026l. Hide only the separate cursor layer.
        if (changed && this._activeRenderer !== 'canvas') this._applyTheme();
        else this._syncCursorVisibilityClass();
    }

    suppressCursorDuringOutput(idleMs = 90) {
        const clampedIdleMs = Number.isFinite(idleMs)
            ? Math.max(16, Math.min(1000, Math.round(idleMs)))
            : 90;

        this._setCursorSuppressed(true);

        if (this._cursorRestoreTimeoutId) {
            clearTimeout(this._cursorRestoreTimeoutId);
        }

        this._cursorRestoreTimeoutId = window.setTimeout(() => {
            this._cursorRestoreTimeoutId = null;
            this.restoreSuppressedCursor();
        }, clampedIdleMs);
    }

    restoreSuppressedCursor() {
        if (this._cursorRestoreTimeoutId) {
            clearTimeout(this._cursorRestoreTimeoutId);
            this._cursorRestoreTimeoutId = null;
        }

        if (!this._cursorSuppressed) {
            return;
        }

        this._setCursorSuppressed(false);
    }

    focus() {
        if (!this._terminal) return;
        this._terminal.focus();
        this.patchTextarea();
        this._syncCursorVisibilityClass();
    }

    clearDisplay() {
        if (!this._terminal) {
            return;
        }

        // xterm.js `Terminal.clear()` wipes the visible buffer AND scrollback.
        // This path runs on every shrink-resize via `resetDisplayOnly()`, and
        // TUIs like Claude Code repaint in place with absolute CUP — they never
        // re-scroll old conversation back into the buffer, so a single shrink
        // mid-session was enough to wipe an entire long Claude session's
        // scrollback. Use VT ED2 + CUP home instead: same visible-cell cleanup,
        // scrollback preserved. Regression: UITests/tests/xterm-scrollback.spec.js
        this._terminal.clearSelection?.();
        this._terminal.write('\x1b[2J\x1b[H');
        this.patchTextarea();
        this._followOutput = true;
    }

    resetForSnapshotReplay() {
        if (!this._terminal) return;
        // Full xterm reset: clears buffer + scrollback AND resets parser/mode
        // state (alt-screen, bracketed paste, application cursor, mouse
        // tracking, scroll regions, character sets, attributes). Reconnect
        // needs this baseline so a main-screen snapshot does not paint into a
        // stale alt-screen buffer left over from a prior TUI run. This does not
        // remount the DOM, so cell metrics stay settled for the next fit().
        if (this._cursorRestoreTimeoutId) {
            clearTimeout(this._cursorRestoreTimeoutId);
            this._cursorRestoreTimeoutId = null;
        }
        this._cursorSuppressed = false;
        this._terminal.clearSelection?.();
        this._terminal.reset();
        this._applyTheme();
        this.patchTextarea();
        this._followOutput = true;
        this._searchTerm = '';
    }

    reset() {
        this.resetForSnapshotReplay();
    }

    resetDisplayOnly() {
        if (!this._terminal) {
            return;
        }

        this.clearDisplay();
        this._searchTerm = '';
        this._lastCols = null;
        this._lastRows = null;
    }

    fit({ notify = true, forceNotify = false, force = false } = {}) {
        if (!this._terminal) return false;

        if (this._fitAddon) {
            const rect = this._outputEl.getBoundingClientRect();
            if (rect.width > 0 && rect.height > 0) {
                const metrics = this._getResponsiveMetrics();
                const metricsChanged = this._terminal.options.fontSize !== metrics.fontSize
                    || this._terminal.options.lineHeight !== metrics.lineHeight;
                if (this._terminal.options.fontSize !== metrics.fontSize) {
                    this._terminal.options.fontSize = metrics.fontSize;
                }
                if (this._terminal.options.lineHeight !== metrics.lineHeight) {
                    this._terminal.options.lineHeight = metrics.lineHeight;
                }

                const width = Math.round(rect.width);
                const height = Math.round(rect.height);
                const sizeChanged = this._lastFitWidth !== width || this._lastFitHeight !== height;
                if (!force && !metricsChanged && !sizeChanged) {
                    return false;
                }

                // A terminal opened while its host was display:none (a background tab
                // reconnected after navigation) has no measured cell metrics until
                // xterm re-measures on becoming visible. FitAddon.fit() silently
                // no-ops in that window, so don't record the pass: the next fit
                // (ResizeObserver / scheduled pass) must actually run.
                if (typeof this._fitAddon.proposeDimensions === 'function'
                    && !this._fitAddon.proposeDimensions()) {
                    return false;
                }

                this._lastFitWidth = width;
                this._lastFitHeight = height;

                try {
                    this._fitAddon.fit();
                } catch {
                    return false;
                }
            } else {
                return false;
            }
        }

        if (notify) {
            this._notifyFitChange(forceNotify);
        }
        return true;
    }

    // Pin the grid to a known geometry without measuring the host. Used for a
    // hidden (display:none) tab that reconnects in the background: its panel
    // cannot be fitted, but every tab panel shares the visible tab's container
    // and font, so the visible tab's PTY geometry is the right grid for the
    // incoming snapshot. Returns true when the grid changed.
    resize(cols, rows) {
        if (!this._terminal) return false;
        const nextCols = Math.floor(Number(cols));
        const nextRows = Math.floor(Number(rows));
        if (!Number.isFinite(nextCols) || !Number.isFinite(nextRows) || nextCols < 1 || nextRows < 1) {
            return false;
        }
        if (this._terminal.cols === nextCols && this._terminal.rows === nextRows) {
            return false;
        }
        try {
            this._terminal.resize(nextCols, nextRows);
        } catch {
            return false;
        }
        return true;
    }

    scheduleFitPasses() {
        if (!this._terminal) return;

        if (this._fitRafId) {
            return;
        }

        this._fitRafId = requestAnimationFrame(() => {
            this._fitRafId = null;
            this.fit();
        });
    }

    startResizeHandling({
        debounceMs = 100,
        includeVisualViewport = true,
        includeVisualViewportScroll = false
    } = {}) {
        this.stopResizeHandling();

        this._windowResizeHandler = () => this._debounceFit(debounceMs);
        window.addEventListener('resize', this._windowResizeHandler);

        if (includeVisualViewport && window.visualViewport) {
            this._visualViewportResizeHandler = () => this._debounceFit(debounceMs);
            window.visualViewport.addEventListener('resize', this._visualViewportResizeHandler);

            if (includeVisualViewportScroll) {
                this._visualViewportScrollHandler = () => this._debounceFit(debounceMs);
                window.visualViewport.addEventListener('scroll', this._visualViewportScrollHandler);
            }
        }

        if (typeof ResizeObserver !== 'undefined') {
            this._resizeObserver = new ResizeObserver(() => this._debounceFit(debounceMs));
            this._resizeObserver.observe(this._outputEl);
        }
    }

    stopResizeHandling() {
        if (this._resizeDebounceId) {
            clearTimeout(this._resizeDebounceId);
            this._resizeDebounceId = null;
        }

        if (this._resizeObserver) {
            try {
                this._resizeObserver.disconnect();
            } catch {
                // no-op
            }
            this._resizeObserver = null;
        }

        if (this._windowResizeHandler) {
            window.removeEventListener('resize', this._windowResizeHandler);
            this._windowResizeHandler = null;
        }

        if (window.visualViewport) {
            if (this._visualViewportResizeHandler) {
                window.visualViewport.removeEventListener('resize', this._visualViewportResizeHandler);
                this._visualViewportResizeHandler = null;
            }

            if (this._visualViewportScrollHandler) {
                window.visualViewport.removeEventListener('scroll', this._visualViewportScrollHandler);
                this._visualViewportScrollHandler = null;
            }
        }
    }

    dispose() {
        this.stopResizeHandling();
        this._cancelDeferredTheme?.();

        if (this._cursorRestoreTimeoutId) {
            clearTimeout(this._cursorRestoreTimeoutId);
            this._cursorRestoreTimeoutId = null;
        }

        if (this._cursorSuppressed) {
            this._cursorSuppressed = false;
            this._syncCursorVisibilityClass();
        }

        if (this._scrollRafId) {
            cancelAnimationFrame(this._scrollRafId);
            this._scrollRafId = null;
        }

        if (this._fitRafId) {
            cancelAnimationFrame(this._fitRafId);
            this._fitRafId = null;
        }

        this._restoreDeviceQueryReplies = null;
        this._bundledConsoleHost = false;

        this._findBar?.dispose();
        this._findBar = null;
        try {
            this._searchResultsDispose?.dispose?.();
        } catch {
            // no-op
        }
        this._searchResultsDispose = null;

        if (this._terminal) {
            this._terminal.dispose();
            this._terminal = null;
        }

        if (this._onScrollDispose) {
            try {
                this._onScrollDispose.dispose?.();
            } catch {
                // no-op
            }
            this._onScrollDispose = null;
        }

        this._customKeyEventHandlers = [];

        this._fitAddon = null;
        this._searchAddon = null;
        this._webLinksAddon = null;
        this._progressAddon = null;
        this._onFitChange = null;
        this._onProgress = null;
        this._lastCols = null;
        this._lastRows = null;
        this._lastFitWidth = null;
        this._lastFitHeight = null;
        this._searchTerm = '';
    }

    getPlainText() {
        if (!this._terminal) return '';
        const buffer = this._terminal.buffer.active;
        const lines = [];
        for (let i = 0; i < buffer.length; i++) {
            const line = buffer.getLine(i);
            lines.push(line ? line.translateToString(false) : '');
        }
        let end = lines.length;
        while (end > 0 && lines[end - 1].trim() === '') {
            end--;
        }
        return lines.slice(0, end).join('\n');
    }

    _triggerDownload(blob, filename) {
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = filename;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    }

    downloadAsText(filename = 'terminal-session.txt') {
        const text = this.getPlainText();
        const blob = new Blob([text], { type: 'text/plain;charset=utf-8' });
        this._triggerDownload(blob, filename);
    }

    downloadAsHtml(filename = 'terminal-session.html') {
        const text = this.getPlainText();
        const theme = this._terminal?.options?.theme || {};
        const bg = theme.background || '#1e1e1e';
        const fg = theme.foreground || '#d4d4d4';
        const fontFamily = (this._fontFamily || 'monospace').replace(/"/g, "'");
        const fontSize = this._terminal?.options?.fontSize || 14;
        const escaped = text
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');
        const html = `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<title>Terminal Session</title>
<style>
html, body { margin: 0; padding: 0; background: ${bg}; }
pre { margin: 0; padding: 16px; color: ${fg}; font-family: ${fontFamily}; font-size: ${fontSize}px; line-height: 1.4; white-space: pre-wrap; word-break: break-all; }
</style>
</head>
<body><pre>${escaped}</pre></body>
</html>`;
        const blob = new Blob([html], { type: 'text/html;charset=utf-8' });
        this._triggerDownload(blob, filename);
    }
}

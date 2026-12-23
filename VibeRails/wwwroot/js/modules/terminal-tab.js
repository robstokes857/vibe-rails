import { VibeTerminal } from './vibe-terminal.js';
import { translateOpenCodeMouseWheel } from './terminal-opencode-wheel.js';
import { createGrokPastePayload, isNativeGrokCli } from './terminal-grok-paste.js';
import { CLOSE_KIND, classifySocketClose, TerminalAutoReconnect, isAutoReconnectEnabled } from './terminal-reconnect.js';

const RESIZE_PREFIX = '__resize__:';
const ESCAPE_KEY_COMMAND = '__cmd__:escape';
const INTERRUPT_PRESSES = 3;
const INTERRUPT_WINDOW_MS = 1000;
const INTERRUPT_HINT = `Press Ctrl+C ${INTERRUPT_PRESSES} times within 1 second to interrupt.`;

// Trailing-edge debounce for the outgoing `__resize__` message to the PTY.
// Each new `onFitChange` callback restarts this timer (scheduleResizeToPty()
// calls clearPendingResizeToPty() before scheduling), so the server only sees
// one final resize once the user has been quiet on resize events for the
// chosen window. Default (140 ms) matches the community 150-200 ms norm.
//
// The 2000 ms "extended" value is opt-in via the per-terminal settings
// panel (Rendering → Resize debounce; backed by the
// `viberails_terminal_resizeDebounce` localStorage key). It suppresses the
// stacked-repaints bug during slow panel-drags (each unique cols x rows
// would otherwise fire a SIGWINCH, Claude Code repaints once per SIGWINCH,
// xterm.js renders the rapid repaints mid-reflow and persistent stacked
// copies of the UI appear). Trade-off: Claude Code learns the new terminal
// size ~2 s after the user stops dragging, so fast drag-then-type feels
// briefly off until the size settles. Do NOT reduce the extended
// value below 500 ms without re-running the slow-sidebar-drag repro
// (session fd7ac97f-0b7b-4c0b-9c32-4daf9030392d).
const RESIZE_SYNC_DEBOUNCE_MS_DEFAULT = 140;
const RESIZE_SYNC_DEBOUNCE_MS_EXTENDED = 2000;

function resolveResizeDebounceMs() {
    try {
        return localStorage.getItem('viberails_terminal_resizeDebounce') === 'extended'
            ? RESIZE_SYNC_DEBOUNCE_MS_EXTENDED
            : RESIZE_SYNC_DEBOUNCE_MS_DEFAULT;
    } catch {
        return RESIZE_SYNC_DEBOUNCE_MS_DEFAULT;
    }
}
const OUTPUT_CURSOR_IDLE_MS = 90;
const CONNECT_FOCUS_RETRY_MS = 180;

export function normalizeCodexPasteNewlines(text) {
    if (typeof text !== 'string' || text.length === 0) {
        return text;
    }

    // Codex reads legacy KEY_EVENT records inside ConPTY on Windows. A clipboard
    // CRLF therefore becomes a plain Enter (CR, which submits) followed by a
    // Ctrl+Enter (LF). Keep paste line breaks LF-only so no submit-capable CR can
    // escape into Codex's paste-burst reconstruction. This deliberately differs
    // from xterm's native CR normalization, which assumes the child receives a
    // bracketed-paste event rather than ConPTY-translated key records.
    return text.replace(/\r\n?/g, '\n');
}

// Once the user has typed this many plain characters on a single input line
// (no Enter yet), nudge them toward the "Open in text editor" button — long
// prompts are far nicer to compose in the editor than in a raw TUI line.
const EDITOR_NUDGE_CHAR_THRESHOLD = 120;

export class TerminalTab {
    getSafeTabTokenForWebSocket(tabToken) {
        if (!tabToken || typeof tabToken !== 'string') {
            return '';
        }

        return tabToken
            .replace(/\+/g, '-')
            .replace(/\//g, '_')
            .replace(/=/g, '');
    }

    constructor(manager, state) {
        this.manager = manager;
        this.state = state;
        this.vibeTerminal = null;
        this.terminal = null;
        this.socket = null;
        this.onDataDispose = null;
        this.inputFocusHandler = null;
        this.isActive = false;
        this.lastResizeSignature = null;
        this._pendingResizeSyncTimeoutId = null;
        this._initialConnectActive = false;
        this._connectFocusTimeouts = [];
        this._pendingInterrupt = null;
        this.statusController = null;

        // Auto-reconnect (terminal-reconnect.js). `_autoConnectDeferred` marks a
        // tab the manager wanted to reconnect in the background but could not pin
        // to a trustworthy geometry yet — activation connects it instead. The
        // first-replay promise lets the manager stagger background reconnects
        // behind the active tab's snapshot.
        this._autoConnectDeferred = false;
        this._firstReplayPromise = null;
        this._firstReplayResolve = null;
        this.autoReconnect = new TerminalAutoReconnect({
            attempt: () => { void this.manager?.autoReconnectTab?.(this); },
            canAttempt: () => this.state.hasActiveSession === true
                && !this.hasOpenSocket()
                && this.state.status !== 'connecting'
        });

        // Discovery-nudge counter: length of the current run of plain typed
        // characters since the last Enter. Purely passive — we only count, never
        // buffer the text or send anything to the PTY. Reset on Enter/Ctrl+C.
        this._typedRunLength = 0;
        this._nudgeRequestedThisRun = false;
    }

    hasOpenSocket() {
        return this.socket && this.socket.readyState === WebSocket.OPEN;
    }

    markAutoConnectDeferred() {
        this._autoConnectDeferred = true;
    }

    clearAutoConnectDeferred() {
        this._autoConnectDeferred = false;
    }

    // Activation connects a tab only when auto-reconnect still owes it a
    // connection: the background pass skipped it (nothing visible to pin a grid
    // from) or a retry is counting down. Plain tab selection stays UI-only
    // otherwise (2026-03-07: selection must not imply reconnect).
    wantsConnectOnActivate() {
        if (!this.state.hasActiveSession || this.hasOpenSocket()) {
            return false;
        }
        if (!isAutoReconnectEnabled()) {
            return false;
        }
        return this._autoConnectDeferred || this.autoReconnect?.isPending() === true;
    }

    // Resolves once the current socket has flushed its first chunk (the server
    // snapshot), when it closes, or after timeoutMs — whichever comes first.
    // Never rejects. Resolved immediately when no connect is in flight.
    whenFirstReplay(timeoutMs = 0) {
        const pending = this._firstReplayPromise;
        if (!pending) {
            return Promise.resolve();
        }
        if (!(timeoutMs > 0)) {
            return pending;
        }
        return new Promise((resolve) => {
            const timeoutId = window.setTimeout(resolve, timeoutMs);
            pending.then(() => {
                clearTimeout(timeoutId);
                resolve();
            });
        });
    }

    _resolveFirstReplay() {
        const resolve = this._firstReplayResolve;
        this._firstReplayResolve = null;
        if (resolve) {
            resolve();
        }
    }

    // Inject a block of text into the live PTY exactly as a clipboard paste would
    // (mirrors the attachClipboardPaste handler in ensureTerminal). Bracketed-paste
    // wrapping keeps multi-line text atomic. Paste-only: no trailing newline is
    // appended, so the cursor is left after the text and the user presses Enter
    // themselves. Returns false when there is no open socket to send through.
    injectText(text) {
        if (typeof text !== 'string' || text.length === 0) {
            return false;
        }
        if (!this.socket || this.socket.readyState !== WebSocket.OPEN) {
            return false;
        }
        const payload = this._createPastePayload(text);
        // Defensive cap: the server closes the socket on any single message over
        // TerminalControlProtocol.MaxMessageBytes (256 KiB). Refuse to send an oversized
        // payload rather than kill the session. Callers that want a user-facing message
        // (e.g. the editor modal) pre-check the size before calling.
        if (new TextEncoder().encode(payload).length > 256 * 1024) {
            return false;
        }
        this.socket.send(payload);
        return true;
    }

    // Clipboard paste and "Open in text editor" share this so Grok cannot drift
    // from Ctrl+V. Native Grok is force-wrapped (see terminal-grok-paste.js);
    // every other CLI stays on xterm's ?2004 bit via createBracketedPastePayload.
    _createPastePayload(text) {
        if (isNativeGrokCli(this.state.cli)) {
            return createGrokPastePayload(text);
        }

        const isCodex = (this.state.cli || '').toLowerCase() === 'codex';
        const pasteText = isCodex ? normalizeCodexPasteNewlines(text) : text;
        return this.vibeTerminal?.createBracketedPastePayload(pasteText) ?? pasteText;
    }

    // Passive keystroke counter behind the "Open in text editor" discovery nudge.
    // We only COUNT plain printable characters typed on the current line — we never
    // store the text and never send anything to the PTY, so this cannot affect the
    // terminal. The run resets on Enter (\r/\n) or Ctrl+C (\x03); Backspace shrinks
    // it; any chunk containing a control/escape byte (arrow keys, history recall,
    // bracketed-paste markers, function keys) is ignored rather than counted, since
    // it isn't plain typing. When a single run crosses the threshold we ask the
    // manager to surface the one-time nudge (the manager dedupes + honors dismissal).
    _trackTypingForNudge(data) {
        if (typeof data !== 'string' || data.length === 0) {
            return;
        }

        if (data === '\r' || data === '\n' || data === '\x03') {
            this._typedRunLength = 0;
            this._nudgeRequestedThisRun = false;
            return;
        }

        if (data === '\x7f' || data === '\b') {
            this._typedRunLength = Math.max(0, this._typedRunLength - 1);
            return;
        }

        // Skip anything that isn't a clean run of printable characters.
        if (/[\x00-\x1f\x7f]/.test(data)) {
            return;
        }

        this._typedRunLength += data.length;
        if (this._typedRunLength >= EDITOR_NUDGE_CHAR_THRESHOLD && !this._nudgeRequestedThisRun) {
            this._nudgeRequestedThisRun = true;
            this.manager?.maybeShowEditorNudge();
        }
    }

    _translateOpenCodeMouseWheel(data) {
        return translateOpenCodeMouseWheel(data, {
            cli: this.state.cli,
            cols: this.vibeTerminal?.cols ?? 0,
            rows: this.vibeTerminal?.rows ?? 0
        });
    }

    _cancelInterrupt() {
        const pending = this._pendingInterrupt;
        if (!pending) return;
        this._pendingInterrupt = null;
        clearTimeout(pending.timer);
        pending.hint?.close();
    }

    // VibeTerminal has already handled selection and copy-only shortcuts. Return true
    // on confirmation so xterm emits its usual single Ctrl+C through onData.
    _handleInterrupt(event) {
        const { cli, sessionId } = this.state;
        if (!cli || cli.toLowerCase() === 'shell') return true;

        // A held key can repeat after a copy cleared the selection, or even after
        // confirmation. It must neither start nor extend a confirmation window.
        if (event.repeat || !this.isActive || !this.hasOpenSocket()) {
            event.preventDefault();
            return false;
        }

        const pending = this._pendingInterrupt;
        const now = performance.now();
        if (pending && pending.sessionId === sessionId && now < pending.expiresAt) {
            // Keep the first press's deadline and hint for the whole sequence.
            pending.presses++;
            if (pending.presses === INTERRUPT_PRESSES) {
                this._cancelInterrupt();
                return true;
            }
            event.preventDefault();
            return false;
        }

        event.preventDefault();
        this._cancelInterrupt();
        // The script agent pane also uses TerminalTab, without a per-tab toast layer.
        const hint = this.manager.toast?.showSmallToast(INTERRUPT_HINT, { autoClose: false })
            ?? this.manager.app.showToast(INTERRUPT_HINT, '', 'info', { compact: true, duration: INTERRUPT_WINDOW_MS });
        this._pendingInterrupt = {
            sessionId, hint, presses: 1, expiresAt: now + INTERRUPT_WINDOW_MS,
            timer: setTimeout(() => this._cancelInterrupt(), INTERRUPT_WINDOW_MS)
        };
        return false;
    }

    _handleEscapeKey(event) {
        const isEscape = event.key === 'Escape' || event.keyCode === 27;
        if ((this.state.cli || '').toLowerCase() !== 'codex'
            || !isEscape || event.shiftKey || event.ctrlKey || event.altKey || event.metaKey
            || event.isComposing || event.keyCode === 229
            || (event.type !== 'keydown' && event.type !== 'keypress')) {
            return true;
        }

        // After our Windows Shift+Enter record, ConPTY treats bare ESC as the
        // start of an incomplete sequence. Preserve physical-key intent so the
        // backend can encode Escape explicitly, without rewriting ESC bytes in
        // paste, ANSI replies or fragmented input. This handler belongs to xterm;
        // editor widgets and dialogs retain their own Escape behavior.
        event.preventDefault();
        event.stopPropagation();
        if (event.type === 'keydown') {
            this.statusController?.onTerminalData('\x1b');
            this.vibeTerminal?.scrollToBottom();
            if (this.hasOpenSocket()) {
                this.socket.send(ESCAPE_KEY_COMMAND);
            }
        }
        return false;
    }

    // ---- Console host (VIBE-354) -------------------------------------------------------
    // A session on the bundled Windows console host has its device queries answered by the
    // server, so this viewer must not answer them (vibe-terminal.js setConsoleHost). The host is
    // a property of the session, not of the tab: `consoleHostSessionId` records which session the
    // remembered value describes, so a session started by someone else (a Board launch, an
    // Automation, another window) is never attached with the previous session's answer.
    //   state.consoleHost: 'bundled' | null (known, not bundled) | undefined (not known yet)

    /** Records the console host a status or start response reported for its session. */
    setConsoleHostFromStatus(status) {
        this.state.consoleHost = status?.consoleHost === 'bundled' ? 'bundled' : null;
        this.state.consoleHostSessionId = status?.sessionId || this.state.sessionId || null;
    }

    forgetConsoleHost() {
        this.state.consoleHost = undefined;
        this.state.consoleHostSessionId = null;
    }

    usesBundledConsoleHost() {
        return this._consoleHostIsKnown() && this.state.consoleHost === 'bundled';
    }

    _consoleHostIsKnown() {
        return this.state.consoleHost !== undefined
            && (this.state.consoleHostSessionId || null) === (this.state.sessionId || null);
    }

    // One status read, only when the host of the session about to be attached is not known.
    // Null when the read fails. It changes nothing: connect() decides what a late answer is worth.
    async _readTabStatus() {
        try {
            return await this.manager.app.apiCall(
                `/api/v1/terminal/tabs/${encodeURIComponent(this.state.id)}/status`,
                'GET', null, { showLoading: false }) || null;
        } catch {
            return null;
        }
    }

    // Takes the console host from a status read. False while the host of a session that may be
    // running is still not known: the read failed, or the tab's own process did not answer.
    // connect() must not attach then. With xterm.js's replies on, a bundled-host session would
    // get every answer twice, and the second one is typed into the program.
    _adoptConsoleHost(status) {
        if (!status || status.statusAvailable === false) {
            return false;
        }

        if (status.hasActiveSession !== true) {
            // The tab reports no session, so nothing can ask this viewer anything. The attach
            // goes ahead and is refused the usual way.
            this.setConsoleHostFromStatus({ sessionId: this.state.sessionId });
            return true;
        }

        // The socket attaches to whatever session the tab is running now. That session's host
        // is the one that counts, also when it is not the session this viewer remembered.
        if (status.sessionId) {
            this.state.sessionId = status.sessionId;
        }
        if (status.cli) this.state.cli = status.cli;
        this.setConsoleHostFromStatus(status);
        return this._consoleHostIsKnown();
    }

    _applyConsoleHost() {
        this.vibeTerminal?.setConsoleHost?.({ bundled: this.usesBundledConsoleHost() });
    }

    ensureTerminal() {
        if (this.vibeTerminal || !this.state.ui?.terminalElement) {
            return;
        }

        this.vibeTerminal = new VibeTerminal({
            outputEl: this.state.ui.terminalElement,
            cols: 120,
            rows: 40,
            disableStdin: false,
            desktopFontSize: 14,
            mobileFontSize: 15,
            desktopLineHeight: 1.12,
            mobileLineHeight: 1.2,
            // Only arm a readable (screenshot-capable) renderer when this tab opted into push
            // notifications; toggling notify on later falls back to text-only pushes until the
            // tab is recreated (e.g. page reload), which avoids a global renderer perf hit.
            enableImageCapture: this.state.notifyEnabled === true,
            // The tab panel is positioned and holds the xterm host, so the find bar overlays it
            // without being measured by the fit addon. Script agent panes have no panel.
            findHost: this.state.ui.panel || null,
            onCopy: () => this._cancelInterrupt(),
            onInterrupt: (event) => this._handleInterrupt(event)
        });
        this.vibeTerminal.onFitChange = () => this.scheduleResizeToPty();
        this.vibeTerminal.onProgress = (progress) => this.manager.updateTabProgress(this.state.id, progress);
        this.terminal = this.vibeTerminal.terminal;
        this.vibeTerminal.textarea?.addEventListener('blur', () => this._cancelInterrupt());
        this.manager.applySavedTerminalSettingsForTab(this.state.id);

        this.configureInputTarget();
        this.installInputFocusHandlers();

        this.onDataDispose = this.vibeTerminal.onData((data) => {
            this.statusController?.onTerminalData(data);
            this._trackTypingForNudge(data);
            if (this.socket && this.socket.readyState === WebSocket.OPEN) {
                this.socket.send(this._translateOpenCodeMouseWheel(data));
            }
        });

        this.vibeTerminal.addCustomKeyEventHandler((event) => {
            if (!this._handleEscapeKey(event)) {
                return false;
            }

            const isModifiedEnter = ((event.key || '') === 'Enter' || event.keyCode === 13)
                && !event.altKey
                && !event.metaKey
                && (event.shiftKey || event.ctrlKey);

            const cli = (this.state.cli || '').toLowerCase();
            const usesLineFeedNewline = cli === 'codex' || cli === 'antigravity';
            const canInsertNewline = usesLineFeedNewline
                || this.vibeTerminal?.isBracketedPasteModeEnabled();

            if (!isModifiedEnter || !canInsertNewline) {
                return true;
            }

            if (event.type !== 'keydown' && event.type !== 'keypress') {
                return true;
            }

            // xterm invokes custom handlers for both keydown and keypress.
            // Inject once on keydown, then suppress the follow-up keypress so
            // Enter does not still submit the prompt.
            event.preventDefault();
            event.stopPropagation();

            if (event.type === 'keydown') {
                if (usesLineFeedNewline) {
                    // Codex treats a one-character bracketed paste as pasted whitespace,
                    // and Antigravity (agy) ignores a bracketed LF paste while accepting
                    // bare LF (Ctrl+J) as insert-newline on both Windows ConPTY hosts.
                    // Feed one logical LF through xterm's public input/onData path. On
                    // Windows, TerminalIoRouter additionally rewrites Codex's bare LF to
                    // ConPTY win32-input Shift+Enter; Antigravity receives the raw LF
                    // directly (no Win32 rewrite). History keeps the LF, and plain Enter
                    // remains CR so it still submits.
                    this.vibeTerminal?.input('\n', true);
                } else if (this.socket && this.socket.readyState === WebSocket.OPEN) {
                    // Other TUIs (including OpenCode) already handle a bracketed LF as
                    // multiline input. Preserve that established path and its ?2004 gate.
                    const payload = this.vibeTerminal?.createBracketedPastePayload('\n');
                    if (payload) {
                        this.socket.send(payload);
                    }
                }
            }

            return false;
        });

        this.vibeTerminal.attachClipboardPaste((text) => {
            if (this.socket && this.socket.readyState === WebSocket.OPEN) {
                // Reuse injectText so clipboard and editor injection share both
                // CLI-specific wrapping and the 256 KiB WebSocket message cap.
                // Sending an oversized clipboard payload would make the server
                // close an otherwise healthy terminal session.
                if (!this.injectText(text)) {
                    this.manager?.app?.showError('Paste exceeds the 256 KiB terminal input limit.');
                    return;
                }

                // A long paste is exactly when the editor scratchpad shines, so
                // surface the one-time discovery nudge for pasted prompts too. The
                // typing counter (_trackTypingForNudge) deliberately ignores paste,
                // so without this a big pasted prompt would never trigger the tip.
                if (typeof text === 'string' && text.length >= EDITOR_NUDGE_CHAR_THRESHOLD) {
                    this.manager?.maybeShowEditorNudge();
                }
            }
        });

        if (this.isActive) {
            this.setupResizeHandling();
            this.fitAndSyncTerminal();
            this.scheduleFitPasses();
        }
    }

    // Deliberately no writeData()/local-echo helper. The only bytes that reach the terminal are
    // the ones the server sent (flushPendingChunks) — anything this client invents would be an
    // artifact the server's emulator does not have, drawn into a frame a TUI positions absolutely.
    // Status belongs in the tab chrome. See the socket.onclose comment.

    openSearch() {
        if (!this.vibeTerminal) {
            return false;
        }

        return this.vibeTerminal.openSearch();
    }

    getHelperTextarea() {
        return this.vibeTerminal?.textarea
            || this.state.ui?.terminalElement?.querySelector('.xterm-helper-textarea')
            || null;
    }

    // PNG data URL of the current terminal screen for screenshot push notifications, or null if
    // unavailable (not capture-eligible / DOM renderer / disposed). See VibeTerminal.captureImage.
    captureImage() {
        return this.vibeTerminal?.captureImage?.() ?? null;
    }

    configureInputTarget() {
        const input = this.getHelperTextarea();
        if (!input) {
            return;
        }

        // Mobile keyboards often inject autocorrect/capitalization into shell input.
        input.setAttribute('autocapitalize', 'off');
        input.setAttribute('autocomplete', 'off');
        input.setAttribute('autocorrect', 'off');
        input.setAttribute('spellcheck', 'false');
        input.setAttribute('enterkeyhint', 'enter');
        input.spellcheck = false;
    }

    focusInput() {
        if (!this.vibeTerminal) {
            return;
        }

        this.vibeTerminal.focus({ preventScroll: true });
        this.configureInputTarget();

        const input = this.getHelperTextarea();
        if (!input) {
            return;
        }

        try {
            input.focus({ preventScroll: true });
        } catch {
            input.focus();
        }
    }

    installInputFocusHandlers() {
        if (this.inputFocusHandler || !this.state.ui?.terminalElement) {
            return;
        }

        const element = this.state.ui.terminalElement;
        this.inputFocusHandler = () => {
            this.focusInput();
            this.scheduleFitPasses();

            // Claude's fullscreen/background renderer enables xterm mouse tracking.
            // In VS Code webviews the xterm mouse handler can win the bubble phase,
            // so refocus both before and just after the click is processed.
            window.setTimeout(() => {
                if (this.isActive) {
                    this.focusInput();
                }
            }, 0);
        };

        element.addEventListener('pointerdown', this.inputFocusHandler, { capture: true, passive: true });
        element.addEventListener('mousedown', this.inputFocusHandler, { capture: true, passive: true });
        element.addEventListener('click', this.inputFocusHandler, { capture: true, passive: true });
    }

    teardownInputFocusHandlers() {
        if (!this.inputFocusHandler || !this.state.ui?.terminalElement) {
            return;
        }

        const element = this.state.ui.terminalElement;
        element.removeEventListener('pointerdown', this.inputFocusHandler, { capture: true });
        element.removeEventListener('mousedown', this.inputFocusHandler, { capture: true });
        element.removeEventListener('click', this.inputFocusHandler, { capture: true });
        this.inputFocusHandler = null;
    }

    disconnectSocketOnly() {
        this._cancelInterrupt();
        // connect() reads the session's console host before it creates a socket. A viewer that
        // is released while that read is pending must not attach when it returns.
        this._releaseCount = (this._releaseCount || 0) + 1;
        this.clearConnectFocusTimeouts();
        this.clearPendingResizeToPty();
        this._initialConnectActive = false;
        // Deliberate close: drop any armed retry (the attempt budget is kept) and
        // release anyone waiting on this socket's first replay.
        this.autoReconnect?.cancel();
        this._resolveFirstReplay();
        this.vibeTerminal?.restoreSuppressedCursor?.();
        if (!this.socket) {
            return;
        }

        try {
            this.socket.close();
        } catch (e) {
            // no-op
        }

        this.socket = null;
        this.lastResizeSignature = null;
    }

    disposeTerminalInstance() {
        this._completedOutputSessionId = null;
        // A fetch or xterm write may still be pending. A later activation must
        // own a new request even if the disposed xterm never completes its write.
        this._completedOutputRequest = null;
        if (!this.vibeTerminal) {
            return;
        }

        this.vibeTerminal.dispose();
        this.vibeTerminal = null;
        this.terminal = null;

        if (this.onDataDispose) {
            try { this.onDataDispose(); } catch (e) { /* no-op */ }
            this.onDataDispose = null;
        }
    }

    clearConnectFocusTimeouts() {
        while (this._connectFocusTimeouts.length > 0) {
            const timeoutId = this._connectFocusTimeouts.pop();
            clearTimeout(timeoutId);
        }
    }

    scheduleConnectFocusPasses(socket) {
        if (!this.isActive || this.socket !== socket) {
            return;
        }

        this.clearConnectFocusTimeouts();
        const timeoutId = window.setTimeout(() => {
            if (!this.isActive || this.socket !== socket) {
                return;
            }

            this.focusInput();
        }, CONNECT_FOCUS_RETRY_MS);
        this._connectFocusTimeouts.push(timeoutId);
    }

    disconnect({ disposeTerminal = false, preserveStatus = false } = {}) {
        this.teardownResizeHandling();
        this.disconnectSocketOnly();

        if (disposeTerminal) {
            this.disposeTerminalInstance();
        }

        if (!preserveStatus) {
            this.state.status = this.state.hasActiveSession ? 'disconnected' : 'not-started';
        }
    }

    dispose() {
        this._disposed = true;
        this.disconnect({ disposeTerminal: true, preserveStatus: true });
        this.teardownInputFocusHandlers();
        this.statusController?.dispose();
        this.statusController = null;
    }

    setActive(active) {
        this.isActive = active;

        if (active) {
            this.statusController?.onTabActivated();
        }

        if (!this.vibeTerminal) {
            return;
        }

        if (active) {
            this.setupResizeHandling();
            this.fitAndSyncTerminal();
            this.scheduleFitPasses();
            this.focusInput();
            return;
        }

        this._cancelInterrupt();
        this.clearPendingResizeToPty();
        this.teardownResizeHandling();
    }

    clearPendingResizeToPty() {
        if (this._pendingResizeSyncTimeoutId) {
            clearTimeout(this._pendingResizeSyncTimeoutId);
            this._pendingResizeSyncTimeoutId = null;
        }
    }

    scheduleResizeToPty({ force = false, delayMs = null } = {}) {
        if (!this.isActive || !this.vibeTerminal || !this.socket || this.socket.readyState !== WebSocket.OPEN) {
            return;
        }

        const effectiveDelay = delayMs ?? resolveResizeDebounceMs();
        this.clearPendingResizeToPty();
        this._pendingResizeSyncTimeoutId = window.setTimeout(() => {
            this._pendingResizeSyncTimeoutId = null;
            this.sendResizeToPty({ force });
        }, effectiveDelay);
    }

    sendResizeToPty({ force = false } = {}) {
        if (!this.isActive || !this.vibeTerminal || !this.socket || this.socket.readyState !== WebSocket.OPEN) {
            return;
        }

        const cols = this.vibeTerminal.cols;
        const rows = this.vibeTerminal.rows;

        // Never send geometry the protocol will refuse. TerminalControlProtocol
        // accepts cols 10..1000 and rows 5..500; anything outside that fails to
        // parse server-side, and a rejected `__resize__:` frame used to be routed
        // straight to PTY stdin — typing the literal text into the TUI. A VS Code
        // panel dragged to a sliver really does fit to 4 rows (session 71dee36a
        // sent `__resize__:171,4` twice). Returning BEFORE lastResizeSignature is
        // assigned matters: it keeps the signature at the last good geometry, so
        // the real size still sends once the panel is usable again. Mirrors the
        // preConnectDimsLookSane guard on the WS-URL hint path below.
        if (!Number.isFinite(cols) || !Number.isFinite(rows)
            || cols < 10 || cols > 1000 || rows < 5 || rows > 500) {
            return;
        }

        const signature = `${cols}x${rows}`;
        const signatureChanged = this.lastResizeSignature !== signature;
        if (!force && !signatureChanged) {
            return;
        }

        if (signatureChanged && this.shouldResetDisplayBeforeResize(cols, rows)) {
            // Terminal apps do not always erase stale right-edge cells when their
            // layout shrinks. Only clear on real shrink transitions; doing this
            // on the first post-connect sync causes visible cursor jumping.
            this.vibeTerminal.resetDisplayOnly();
        }

        this.lastResizeSignature = signature;
        this.socket.send(`${RESIZE_PREFIX}${cols},${rows}`);
    }

    getLastResizeGeometry() {
        if (typeof this.lastResizeSignature !== 'string') {
            return null;
        }

        const match = /^(\d+)x(\d+)$/.exec(this.lastResizeSignature);
        if (!match) {
            return null;
        }

        const cols = Number.parseInt(match[1], 10);
        const rows = Number.parseInt(match[2], 10);
        if (!Number.isFinite(cols) || !Number.isFinite(rows)) {
            return null;
        }

        return { cols, rows };
    }

    shouldResetDisplayBeforeResize(nextCols, nextRows) {
        if (!this.isActive || !this.state.hasActiveSession || !this.hasOpenSocket()) {
            return false;
        }

        // The clear relies on the console host built into Windows repainting the whole viewport
        // after every resize. The bundled host sends no repaint (measured, conpty 1.25.2611), so
        // clearing would leave a shell tab blank until the shell next printed (VIBE-354).
        if (this.usesBundledConsoleHost()) {
            return false;
        }

        const previous = this.getLastResizeGeometry();
        if (!previous) {
            return false;
        }

        return nextCols < previous.cols || nextRows < previous.rows;
    }

    fitAndSyncTerminal() {
        if (!this.vibeTerminal || !this.isActive) {
            return;
        }

        // Keep connect/activation deterministic: force a fit pass but emit
        // exactly one resize control frame to avoid redraw churn in TUIs.
        this.vibeTerminal.fit({ force: true, notify: false });
        this.sendResizeToPty({ force: true });
    }

    applyFontSize(size) {
        if (!this.vibeTerminal) {
            return;
        }

        // Reset resize signature so the next fit sends a fresh resize to the PTY.
        // Do NOT clear the display — xterm.js reflow engine preserves scrollback on resize.
        if (this.isActive && this.hasOpenSocket()) {
            this.lastResizeSignature = null;
        }

        this.vibeTerminal.setFontSize(size, { fit: false });

        if (this.isActive) {
            this.fitAndSyncTerminal();
            this.scheduleFitPasses();
        }
    }

    scheduleFitPasses() {
        if (!this.vibeTerminal || !this.isActive) {
            return;
        }

        this.vibeTerminal.scheduleFitPasses();
    }

    setupResizeHandling() {
        if (!this.vibeTerminal) {
            return;
        }

        this.vibeTerminal.startResizeHandling({
            debounceMs: 100,
            includeVisualViewport: true,
            includeVisualViewportScroll: false
        });
    }

    teardownResizeHandling() {
        this.vibeTerminal?.stopResizeHandling();
    }

    async connect({ pinnedGeometry = null } = {}) {
        if (!this.state.hasActiveSession) {
            return false;
        }

        this.disconnectSocketOnly();
        this._autoConnectDeferred = false;
        // The console host must be settled before the first byte reaches xterm.js. The read only
        // happens when this session's host is not already known (a start response and the tab
        // list both carry it), so the usual connect stays synchronous up to the socket.
        const attempt = this._connectAttempt = (this._connectAttempt || 0) + 1;
        if (!this._consoleHostIsKnown()) {
            const released = this._releaseCount;
            const status = await this._readTabStatus();
            // A newer connect, a disconnect, a stop or a dispose took over while the status was
            // read. A released viewer that attached now would take the session from whoever
            // has it (an Automation viewer the user has switched away from, for one).
            if (attempt !== this._connectAttempt || released !== this._releaseCount
                || this._disposed || !this.state.hasActiveSession) {
                return false;
            }

            if (!this._adoptConsoleHost(status)) {
                // Not attached. The retry is the one a dropped socket gets: bounded, with backoff,
                // and Connect starts it over.
                this.state.status = 'disconnected';
                this.manager.updateUi();
                this.autoReconnect?.handleClose({ code: 1006, reason: '', hasActiveSession: true });
                return false;
            }
        }
        // Reuse the live xterm DOM across reconnects. Recreating it remounts
        // xterm's DOM children, and the synchronous fit() below can then
        // measure cell metrics before the browser paints them. Reusing the DOM
        // keeps fit stable, but we still need a full xterm protocol reset so
        // stale modes (alt-screen, bracketed paste, app cursor, mouse tracking)
        // do not leak into the incoming server snapshot.
        const hadExistingTerminal = !!this.vibeTerminal;
        this.ensureTerminal();
        if (hadExistingTerminal) {
            this.vibeTerminal?.resetForSnapshotReplay?.();
        }
        this._applyConsoleHost();
        this.clearConnectFocusTimeouts();
        this._initialConnectActive = true;
        this.lastResizeSignature = null;

        // Fit now that the container is visible (showTerminal was called before
        // connect in activateTab). This gives us the real cols/rows to send to
        // the backend so it can resize the PTY *before* sending the replay.
        //
        // A background (display:none) tab cannot be measured, so the manager pins
        // it to the visible tab's PTY geometry instead: xterm is resized to those
        // dims so the snapshot paints at the right width, and the same dims go in
        // the URL so the server's pre-resize is a same-size no-op. A hidden tab
        // must never fall through to fit(): fit() refuses a 0x0 host, xterm would
        // keep its 120x40 constructor default, and the URL hint would resize the
        // PTY to a size nothing on screen has.
        const pinned = pinnedGeometry && !this.isActive
            && Number.isFinite(pinnedGeometry.cols) && Number.isFinite(pinnedGeometry.rows)
            ? pinnedGeometry
            : null;
        if (this.vibeTerminal) {
            if (pinned) {
                this.vibeTerminal.resize(pinned.cols, pinned.rows);
            } else {
                this.vibeTerminal.fit({ force: true, notify: false });
            }
        }
        const preConnectCols = this.vibeTerminal?.cols;
        const preConnectRows = this.vibeTerminal?.rows;

        // FitAddon can return tiny pre-layout dimensions (e.g. 21x17) when the
        // container hasn't been measured yet — observed on reconnect after the
        // machine wakes from sleep. Sending those in the WS URL pre-resizes the
        // PTY into a useless geometry, the snapshot replays at the wrong size,
        // and the CLI redraws on a bad grid. If the pre-connect fit looks
        // suspicious, skip the URL hint — the post-onopen fit + scheduleFitPasses
        // will send a correct __resize__ once the DOM has settled.
        const preConnectDimsLookSane = preConnectCols >= 32 && preConnectRows >= 8;

        // Prime the resize signature with the pre-connect dimensions. The server
        // receives these in the WebSocket URL and resizes the PTY before sending
        // the replay, so the post-connect fit in onopen must not re-send the same
        // dimensions — a redundant __resize__ triggers SIGWINCH, causing TUI apps
        // to redraw right on top of the just-loaded replay (cursor flicker).
        // When the pre-connect dims aren't trustworthy we leave the signature
        // null so the post-onopen sendResizeToPty *will* fire with real dims.
        this.lastResizeSignature = preConnectDimsLookSane
            ? `${preConnectCols}x${preConnectRows}`
            : null;

        this.state.status = 'connecting';
        this.manager.updateUi();

        const tabToken = this.getSafeTabTokenForWebSocket(
            sessionStorage.getItem('viberails_tab')
        );
        const urlCols = preConnectDimsLookSane ? preConnectCols : 0;
        const urlRows = preConnectDimsLookSane ? preConnectRows : 0;
        const wsUrl = this.manager.getWebSocketUrl(this.state.id, urlCols, urlRows);
        this._firstReplayPromise = new Promise((resolve) => {
            this._firstReplayResolve = resolve;
        });
        const socket = new WebSocket(wsUrl, tabToken ? [tabToken] : []);
        socket.binaryType = 'arraybuffer';
        this.socket = socket;

        let opened = false;

        return await new Promise((resolve) => {
            socket.onopen = () => {
                if (this.socket !== socket) {
                    resolve(false);
                    return;
                }

                opened = true;
                this.state.status = 'connected';
                this.autoReconnect?.handleOpen();
                this.statusController?.onSocketOpen();
                this.manager.updateUi();

                if (this.isActive) {
                    this.setupResizeHandling();
                    // Fit but only send resize if dimensions changed since the
                    // pre-connect fit (signature already primed above). Avoids
                    // a spurious SIGWINCH → TUI redraw over the loaded replay.
                    this.vibeTerminal.fit({ force: true, notify: false });
                    this.sendResizeToPty();
                    this.scheduleFitPasses();
                    this.focusInput();
                    this.scheduleConnectFocusPasses(socket);
                }

                resolve(true);
            };

            // Client-side write coalescing: buffer incoming binary frames and hand them
            // to xterm.write via queueMicrotask, which drains at the end of the current
            // task. Zero delay, no cross-task batching. Immune to occlusion throttling.
            // We do NOT use setTimeout (Chromium clamps it to 1s when the renderer is
            // occluded — VS Code webview is occluded during cold start, before the
            // workbench finishes its first paint — turning every echo into an ~800ms
            // stall). We also do NOT use rAF, because rAF couples byte *processing* to
            // visibility: an occluded webview would accumulate bytes in pendingChunks
            // until visible, then dump them in one big synchronous parse. We also tried
            // scheduler.postTask({ delay: 10 }) as a runtime-selectable alternative for
            // cross-task batching — pulled 2026-05-07 because it felt slow in practice
            // (suspected delay clamping or scheduler queuing under VS Code's webview).
            // Multi-frame TUI redraw tearing is already prevented by the server-side
            // coalesce (NormalCoalesceDelayMs in WebSocketConsumer.cs) and by xterm's
            // per-frame rAF render, not by this client-side gate.
            let replayFocusDone = false;
            let pendingChunks = [];
            let flushQueued = false;
            // [NavPerf] probe: bytes received before the first post-replay render.
            // A huge number here means reconnect replays are what makes navigating
            // back to a terminal view slow on weak machines.
            let replayBytesBeforeFirstRender = 0;

            const flushPendingChunks = () => {
                flushQueued = false;
                if (pendingChunks.length === 0) return;
                if (this.socket !== socket) { pendingChunks = []; return; }

                let data;
                if (pendingChunks.length === 1) {
                    data = pendingChunks[0];
                } else {
                    let total = 0;
                    for (const c of pendingChunks) total += c.byteLength;
                    const merged = new Uint8Array(total);
                    let offset = 0;
                    for (const c of pendingChunks) { merged.set(c, offset); offset += c.byteLength; }
                    data = merged;
                }
                pendingChunks = [];
                this._resolveFirstReplay();
                // Data arrived, so the root→child→PTY path is real: this is what clears the
                // auto-reconnect budget, not the socket merely opening (see terminal-reconnect.js).
                this.autoReconnect?.handleHealthy();
                if (!replayFocusDone) {
                    replayBytesBeforeFirstRender += data.byteLength;
                }

                // Cursor suppression is CODEX-ONLY.
                // Codex's repaints briefly park a visible cursor on its status line,
                // and the in-box Windows ConPTY re-emits that transient state outside
                // the ?2026 sync brackets, so xterm paints it (~10x/sec hop while
                // thinking). Hiding the cursor during output masks it; Codex's ~32ms
                // output cadence stays under the 90ms restore timer, so the timer's
                // own blink artifact doesn't manifest for Codex.
                // Do NOT extend this to Claude: its output gaps straddle 90ms and the
                // suppression itself becomes a ~3Hz blink — the bug fixed in 1.7.3
                // (d1d273d). Claude manages cursor visibility fine via DECTCEM.
                if ((this.state.cli || '').toLowerCase() === 'codex') {
                    this.vibeTerminal?.suppressCursorDuringOutput?.(OUTPUT_CURSOR_IDLE_MS);
                }
                this.vibeTerminal?.write(data);

                // Re-focus once after the replay renders. Scheduled here (after write)
                // so the rAF fires AFTER xterm.js has processed and rendered the data.
                // Any page-level focus event that lands between socket.onopen and the
                // render rAF can steal focus, causing "paste works, keys don't".
                if (!replayFocusDone && this.isActive) {
                    replayFocusDone = true;
                    if (replayBytesBeforeFirstRender >= 128 * 1024) {
                        console.info(`[NavPerf] terminal tab ${this.state.id} initial replay was ${Math.round(replayBytesBeforeFirstRender / 1024)}KB`);
                    }
                    requestAnimationFrame(() => {
                        if (this.socket === socket && this.isActive) {
                            this.manager?.updateFocusContainerHeight?.();
                            this.vibeTerminal?.scrollToBottom?.();
                            this.scheduleFitPasses();
                            this.focusInput();
                        }
                    });
                }
            };

            socket.onmessage = (event) => {
                if (this.socket !== socket) return;

                pendingChunks.push(new Uint8Array(event.data));
                if (!flushQueued) {
                    flushQueued = true;
                    queueMicrotask(flushPendingChunks);
                }

                // Fire first-message init synchronously (before flush) — these actions
                // (fit, focus, resize) don't need the data to be written to xterm yet.
                if (this._initialConnectActive) {
                    this._initialConnectActive = false;
                    if (this.isActive) {
                        this.scheduleFitPasses();
                        this.focusInput();
                        this.scheduleConnectFocusPasses(socket);
                    }
                }
            };

            socket.onclose = (event) => {
                if (this.socket !== socket) return;
                this._cancelInterrupt();

                // Microtasks can't be cancelled, but flushPendingChunks bails out
                // when `this.socket !== socket`, so any queued flush after this no-ops.
                pendingChunks = [];
                flushQueued = false;
                this.teardownResizeHandling();
                this.clearConnectFocusTimeouts();
                this._initialConnectActive = false;
                this.socket = null;
                this.lastResizeSignature = null;

                this.state.status = this.state.hasActiveSession ? 'disconnected' : 'not-started';
                const close = {
                    code: event.code,
                    reason: event.reason,
                    hasActiveSession: this.state.hasActiveSession
                };
                if (classifySocketClose(close) === CLOSE_KIND.TAKEOVER) {
                    const viewer = /remote/i.test(event.reason) ? 'a remote host' : 'another viewer';
                    const title = this.state.label ? `Terminal taken over: ${this.state.label}` : 'Terminal taken over';
                    this.manager.app.showToast(title,
                        `This terminal was taken over by ${viewer}. Select Connect to take it back.`,
                        'warning', { requireDismiss: true });
                }
                this._resolveFirstReplay();
                if (this.state.hasActiveSession) {
                    this.statusController?.onSocketClose();
                    // Unexpected close: retry with backoff — but never after a
                    // takeover (two viewers auto-reconnecting would steal the
                    // session from each other forever) and never for a session
                    // the server says is gone. Our own closes null `this.socket`
                    // first and never reach this handler.
                    this.autoReconnect?.handleClose(close);
                }
                // NOTHING is written into the terminal here, deliberately. This used to print
                // "[reason] (reconnecting in 2s)" into the buffer. A TUI owns the whole screen
                // and draws with absolute cursor positioning, so injecting two newlines and SGR
                // colour mid-frame scrolls the viewport, clobbers the colour state the app was
                // part-way through setting, and leaves an artifact that exists only on this
                // client — the server's emulator never saw it, so the reconnect snapshot paints
                // straight over it and the two disagree until the next full repaint. Disconnect
                // and retry state belong in the tab chrome (state.status + statusController),
                // never in the byte stream the CLI believes it owns.

                this.manager.updateUi();
                if (!opened) {
                    resolve(false);
                }
            };

            socket.onerror = () => {
                if (this.socket !== socket) return;
                this.manager.updateUi();
            };
        });
    }

    async showCompletedOutput() {
        const sessionId = this.state.sessionId;
        if (!sessionId || this.state.hasActiveSession || this._disposed) return false;
        if (this._completedOutputSessionId === sessionId && this.vibeTerminal) return true;
        if (this._completedOutputRequest?.sessionId === sessionId) return this._completedOutputRequest.promise;

        this.autoReconnect?.cancel();
        this.disconnect({ preserveStatus: true });
        const request = { sessionId, promise: null };
        const isCurrent = () => this._completedOutputRequest === request
            && !this._disposed && !this.manager._destroyed && this.isActive
            && !this.state.hasActiveSession && this.state.sessionId === sessionId;
        this._completedOutputRequest = request;
        request.promise = (async () => {
            const snapshot = await this.manager.app.apiCall(
                `/api/v1/agent-tools/terminal/${encodeURIComponent(this.state.id)}/snapshot`,
                'GET', null, { showLoading: false });
            if (!isCurrent()) return false;
            const payload = snapshot?.xterm_ui_bytes;
            if (snapshot?.sessionId !== sessionId || !payload?.base64 || payload.includes_scrollback !== true)
                throw new Error('Completed output is not available yet. Try opening the terminal again.');

            this.ensureTerminal();
            const terminal = this.vibeTerminal;
            this.terminal.options.disableStdin = true;
            terminal.resize(snapshot.cols, snapshot.rows);
            terminal.resetForSnapshotReplay();
            const bytes = Uint8Array.from(atob(payload.base64), char => char.charCodeAt(0));
            await terminal.writeAsync(bytes);
            if (!isCurrent() || this.vibeTerminal !== terminal) return false;
            terminal.fit({ notify: false });
            terminal.scrollToBottom();
            this.setupResizeHandling();
            this._completedOutputSessionId = sessionId;
            this.state.status = 'finished';
            this.manager.updateUi();
            return true;
        })().finally(() => {
            if (this._completedOutputRequest === request) this._completedOutputRequest = null;
        });
        return request.promise;
    }

    async startSession(body) {
        try {
            const response = await this.manager.app.apiCall(
                `/api/v1/terminal/tabs/${encodeURIComponent(this.state.id)}/start`, 'POST', body,
                { preferErrorResponseMessage: true });
            this.state.hasActiveSession = response?.hasActiveSession === true;
            this.state.sessionId = response?.sessionId || null;
            // A session started here has no Board card link yet (VIBE-36); the tab list reports one later.
            this.state.boardCard = null;
            this.state.needsAttention = false;
            this.state.cli = response?.cli || body?.cli || null;
            if (this.state.hasActiveSession) {
                this.setConsoleHostFromStatus(response);
                if (response.cliUpdate?.sessionId === this.state.sessionId)
                    this.manager.app.settingsController?.offerCliUpdate(response.cliUpdate);
            } else {
                this.forgetConsoleHost();
            }
            this.state.workingDirectory = response?.workingDirectory || body?.workingDirectory || this.state.workingDirectory || null;
            if (!this.state.hasActiveSession) {
                this.state.status = 'not-started';
                this.manager.updateUi();
                return false;
            }

            this.state.status = 'connecting';
            this.manager.updateUi();
            this.disconnect({ disposeTerminal: true, preserveStatus: true });
            // A fresh session starts with a fresh retry budget.
            this.autoReconnect?.reset();
            if (body.resumeSessionId) {
                this.statusController?.markResumedSession();
            } else if (this._launchHasInitialPrompt(body)) {
                this.statusController?.markInitialPrompt();
            }
            await this.connect();
            return response || true;
        } catch (error) {
            this.state.hasActiveSession = false;
            this.state.sessionId = null;
            this.state.boardCard = null;
            this.state.needsAttention = false;
            this.state.cli = null;
            this.forgetConsoleHost();
            this.state.status = 'not-started';
            this.manager.updateUi();
            this.manager.app.showToast('Could not start terminal', error.message, 'error', { requireDismiss: true });
            return false;
        }
    }

    async stopSession() {
        try {
            await this.manager.app.apiCall(`/api/v1/terminal/tabs/${encodeURIComponent(this.state.id)}/stop`, 'POST');
        } catch (error) {
            this.manager.app.showError(`Failed to stop terminal: ${error.message}`);
            return false;
        }

        this.state.hasActiveSession = false;
        this.state.sessionId = null;
        this.state.boardCard = null;
        this.state.needsAttention = false;
        this.state.cli = null;
        this.forgetConsoleHost();
        this.state.status = 'not-started';
        this.disconnect({ disposeTerminal: true, preserveStatus: true });
        this.manager.updateUi();
        return true;
    }

    _launchHasInitialPrompt(body) {
        // Mirror the server's env.customPrompt → initialPrompt resolution so the tab
        // can land directly in THINKING when the agent will boot with a pre-filled
        // prompt. Explicit body.initialPrompt wins; otherwise look up the env by name
        // in the already-loaded environments list. Default LLMs (not in the list)
        // fall through to false — they don't carry customPrompt today.
        if (body?.initialPrompt && body.initialPrompt.trim()) return true;
        if (!body?.environmentName) return false;
        const envs = this.manager.app.data?.environments || [];
        const env = envs.find(e => e.name === body.environmentName);
        return !!(env?.customPrompt && env.customPrompt.trim());
    }
}

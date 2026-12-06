// Links in terminal output (VB-767KV-466). Two kinds reach a terminal tab:
//
// - plain URLs in the text, which xterm's web-links addon finds;
// - OSC 8 hyperlinks, which a program prints with link text that may differ from the target.
//
// Both open through openTerminalLink. Without a `linkHandler`, xterm.js 6.0.0 opens an OSC 8 link
// only after a native confirm(): a browser dialog the app avoids everywhere else, and in a VS Code
// webview (no `allow-modals`) confirm() returns false, so the click did nothing. The handler below
// opens the link at once and shows its real target as the terminal's tooltip while the pointer is
// over it, because the text of an OSC 8 link need not be its URL. No PTY byte is read or changed.

const OPENABLE_PROTOCOLS = new Set(['http:', 'https:']);

function openInNewTab(uri) {
    window.open(uri, '_blank', 'noopener,noreferrer');
}

/** True for an absolute http(s) URL; every other scheme stays inert. */
export function isOpenableTerminalLink(uri) {
    if (typeof uri !== 'string' || !uri) return false;
    try {
        return OPENABLE_PROTOCOLS.has(new URL(uri).protocol);
    } catch {
        return false;
    }
}

/** Opens an http(s) link from terminal output in a new tab, without an opener. */
export function openTerminalLink(uri, open = openInNewTab) {
    if (!isOpenableTerminalLink(uri)) return false;
    try {
        open(uri);
        return true;
    } catch {
        return false;
    }
}

function showLinkTarget(element, uri) {
    if (!element) return;
    if (uri) {
        element.title = uri;
    } else {
        element.removeAttribute('title');
    }
}

/**
 * xterm.js `linkHandler` for OSC 8 hyperlinks. `getElement` returns the terminal's root element
 * (it does not exist yet when the options are built). Non-http(s) links are never offered.
 */
export function createTerminalLinkHandler(getElement, open = openInNewTab) {
    return {
        allowNonHttpProtocols: false,
        activate: (_event, uri) => { openTerminalLink(uri, open); },
        hover: (_event, uri) => showLinkTarget(getElement(), uri),
        leave: () => showLinkTarget(getElement(), null)
    };
}

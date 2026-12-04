/**
 * Offers an update a CLI announced on its own screen as one popup, the same way for every CLI.
 * The server found the notice and named a Setup catalog tool and method (the
 * `cli_update_available` event, or a live tab's `cliUpdate` status). The button opens the Setup
 * install window, which runs the catalog's command for those two IDs. Nothing here writes to a
 * terminal, and a newly supported CLI needs no change here.
 */

const UPDATED_KEY = 'viberails.cliUpdates.updatedAt';

const text = value => (typeof value === 'string' ? value.trim() : '');

/** The notice as the popup needs it, or null when it is not a complete notice. */
export function readCliUpdateNotice(notice) {
    const tool = { id: text(notice?.tool), name: text(notice?.toolName) };
    const method = { id: text(notice?.method), label: text(notice?.methodLabel), command: text(notice?.command) };
    if (!tool.id || !tool.name || !method.id || !method.label || !method.command) return null;
    // Codex shows both versions, Claude Code shows none.
    const current = text(notice.currentVersion);
    const latest = text(notice.latestVersion);
    const startedAt = Date.parse(notice.sessionStartedUtc);
    return {
        tool,
        method,
        versions: current && latest ? `${current} → ${latest}` : '',
        startedAt: Number.isFinite(startedAt) ? startedAt : null,
        key: `${tool.id}:${method.id}:${latest}`
    };
}

export class CliUpdateOffers {
    /**
     * @param {{ showToast: Function, openInstaller: (tool: object, method: object) => boolean,
     *           storage?: Storage, now?: () => number }} options
     * `openInstaller` returns false when the installer could not take the update.
     */
    constructor({ showToast, openInstaller, storage, now = Date.now }) {
        this._showToast = showToast;
        this._openInstaller = openInstaller;
        this._storage = storage;
        this._now = now;
        // One popup per tool, method and version while the page is open.
        this._offered = new Set();
        this._updatedHere = {};
    }

    /** Shows the popup for a notice not offered yet. Returns whether it was shown. */
    offer(notice) {
        const offer = readCliUpdateNotice(notice);
        if (!offer) return false;
        // A session that started before the last update still runs the old version and keeps
        // announcing it. Without this a reload offers the update that was just installed.
        if (offer.startedAt !== null && offer.startedAt <= this._updatedAt(offer.tool.id)) return false;
        if (this._offered.has(offer.key)) return false;
        this._offered.add(offer.key);
        this._show(offer);
        return true;
    }

    /** An update of this tool finished successfully. */
    markUpdated(toolId) {
        const id = text(toolId);
        if (!id) return;
        // The next notice comes from a session on the new version, so it is a new update.
        for (const key of [...this._offered]) {
            if (key.startsWith(`${id}:`)) this._offered.delete(key);
        }
        this._updatedHere[id] = this._now();
        try {
            this._store()?.setItem(UPDATED_KEY, JSON.stringify(this._read()));
        } catch {
            // Storage is unavailable: this page still remembers, a reload will ask once more.
        }
    }

    _show(offer) {
        const { tool, method } = offer;
        this._showToast(`${tool.name} update available`,
            offer.versions ? `${offer.versions}\n${method.command}` : method.command, 'info', {
                position: 'bottom-right',
                requireDismiss: true,
                action: {
                    label: `Update ${tool.name}`,
                    // The installer runs one command at a time; a refused click keeps the offer.
                    onClick: () => {
                        if (!this._openInstaller(tool, method)) this._show(offer);
                    }
                }
            });
    }

    _updatedAt(toolId) {
        const value = Number(this._read()[toolId]);
        return Number.isFinite(value) ? value : -Infinity;
    }

    // When each tool was last updated from here, by tool ID (epoch milliseconds).
    _read() {
        let saved = {};
        try {
            const parsed = JSON.parse(this._store()?.getItem(UPDATED_KEY) || '{}');
            if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) saved = parsed;
        } catch {
            // Unreadable storage counts as empty.
        }
        return { ...saved, ...this._updatedHere };
    }

    _store() {
        return this._storage ?? globalThis.localStorage;
    }
}

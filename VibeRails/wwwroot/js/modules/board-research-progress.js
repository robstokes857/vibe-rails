// The server decides eligibility and when the worker can claim a card. A countdown reaching
// zero means queued, even if another card keeps the worker busy for several minutes.
const icons = {
    queued: '<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>',
    complete: '<path d="m5 12 4 4L19 6"/>',
    failed: '<path d="M10.3 3.8 2.5 18a2 2 0 0 0 1.7 3h15.6a2 2 0 0 0 1.7-3L13.7 3.8a2 2 0 0 0-3.4 0ZM12 9v4m0 4h.01"/>'
};

export function researchBadgeLabel(progress, now = Date.now()) {
    switch (progress?.state) {
        case 'queued': {
            const seconds = Math.ceil((Date.parse(progress.dueUtc) - now) / 1000);
            if (!(seconds > 0)) return 'Research queued';
            return progress.retry ? `Research retry in ${seconds}s` : `Research in ${seconds}s`;
        }
        case 'running': {
            const started = Date.parse(progress.startedUtc);
            if (!Number.isFinite(started)) return 'Researching card';
            const seconds = Math.max(0, Math.floor((now - started) / 1000));
            const elapsed = `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
            const step = Number.isInteger(progress.step) ? ` · Step ${progress.step}` : '';
            return `Research${step} · ${elapsed}`;
        }
        case 'complete': return Date.parse(progress.endedUtc) + 5000 > now ? 'Research complete' : '';
        case 'failed': return 'Research failed';
        default: return '';
    }
}

const countingDown = (progress, now) => progress?.state === 'queued' && Date.parse(progress.dueUtc) > now;

// Only fixed labels, numbers and local icons reach the markup. The section owns live announcements.
export function researchBadgeHtml(progress, now = Date.now()) {
    const label = researchBadgeLabel(progress, now);
    if (!label) return '';
    const icon = progress.state === 'running' ? '<span class="vb-spinner vb-spinner-sm" aria-hidden="true"></span>'
        : `<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${icons[progress.state]}</svg>`;
    const send = countingDown(progress, now)
        ? '<button type="button" class="badge board-research-send" data-board-action="send-research" title="Send the saved card for research now">Send now</button>'
        : '';
    return `<span class="badge board-research-badge" data-research-badge="${progress.state}">${icon}<span>${label}</span></span>${send}`;
}

function paint(slot, progress) {
    if (!slot) return;
    const now = Date.now();
    const label = researchBadgeLabel(progress, now);
    const badge = slot.firstElementChild;
    if (!label && !badge) return;
    // Keep keyboard focus and the running spinner across ticks and polls.
    if (label && badge?.dataset.researchBadge === progress.state
        && Boolean(badge.nextElementSibling) === countingDown(progress, now)) {
        if (badge.lastElementChild.textContent !== label) badge.lastElementChild.textContent = label;
    } else slot.innerHTML = researchBadgeHtml(progress, now);
}

/** One clock for the open card, including cards opened from outside the Board. */
export function mountResearchBadge(header, onSend) {
    if (!header) return null;
    const slot = document.createElement('span');
    slot.className = 'board-research-slot';
    slot.addEventListener('click', event => {
        const button = event.target.closest('.board-research-send');
        if (button) onSend(button);
    });
    header.prepend(slot);
    let timer;
    return {
        update(progress) {
            clearTimeout(timer);
            const tick = () => {
                paint(slot, progress);
                if (countingDown(progress, Date.now()) || progress?.state === 'running'
                    || (progress?.state === 'complete' && slot.textContent))
                    timer = setTimeout(tick, 1000);
            };
            tick();
        },
        dispose() { clearTimeout(timer); slot.remove(); }
    };
}

/** Sparse state outside the board snapshot so countdown ticks never replace a tile or a draft. */
export class ResearchTiles {
    #progress = new Map();

    html(id) { return researchBadgeHtml(this.#progress.get(id)); }
    progress(id) { return this.#progress.get(id); }
    pending(id) {
        const state = this.#progress.get(id)?.state;
        return state === 'queued' || state === 'running';
    }
    clear() { this.#progress.clear(); }

    update(root, cards, requestedIds = null) {
        const hadBadges = this.#progress.size > 0;
        // A card that moved away or was deleted is absent from the response.
        if (requestedIds) {
            for (const id of requestedIds) this.#progress.delete(id);
        } else this.clear();
        for (const { id, researchProgress } of cards) {
            if (researchBadgeLabel(researchProgress)) this.#progress.set(id, researchProgress);
        }
        if (hadBadges || this.#progress.size) this.tick(root);
    }

    tick(root) {
        for (const tile of root?.querySelectorAll('.board-card[data-card-id]') || [])
            paint(tile.querySelector('.board-research-slot'), this.#progress.get(tile.dataset.cardId));
        for (const [id, progress] of this.#progress)
            if (!researchBadgeLabel(progress)) this.#progress.delete(id);
    }

    get ticking() {
        for (const progress of this.#progress.values())
            if (progress.state === 'queued' || progress.state === 'running' || progress.state === 'complete') return true;
        return false;
    }

    get polling() {
        for (const id of this.#progress.keys()) if (this.pending(id)) return true;
        return false;
    }
}

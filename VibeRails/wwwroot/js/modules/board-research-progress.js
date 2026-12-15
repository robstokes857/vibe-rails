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
        case 'running': return 'Researching card';
        case 'complete': return Date.parse(progress.endedUtc) + 5000 > now ? 'Research complete' : '';
        case 'failed': return 'Research failed';
        default: return '';
    }
}

// Only fixed labels, an integer and the matching local icon reach the markup. The Research
// section owns live announcements so the countdown never reads out every second.
export function researchBadgeHtml(progress) {
    const label = researchBadgeLabel(progress);
    if (!label) return '';
    const icon = progress.state === 'running' ? '<span class="vb-spinner vb-spinner-sm" aria-hidden="true"></span>'
        : `<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${icons[progress.state]}</svg>`;
    return `<span class="badge board-research-badge" data-research-badge="${progress.state}">${icon}${label}</span>`;
}

function paint(slot, progress) {
    // Leave a running spinner in place across polls.
    if (slot && slot.textContent !== researchBadgeLabel(progress)) slot.innerHTML = researchBadgeHtml(progress);
}

/** One clock for the open card, including cards opened from outside the Board. */
export function mountResearchBadge(header) {
    if (!header) return null;
    const slot = document.createElement('span');
    slot.className = 'board-research-slot';
    header.prepend(slot);
    let timer;
    return {
        update(progress) {
            clearTimeout(timer);
            const tick = () => {
                paint(slot, progress);
                if (Date.parse(progress?.dueUtc) > Date.now() || (progress?.state === 'complete' && slot.textContent))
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
            if (progress.state === 'queued' || progress.state === 'complete') return true;
        return false;
    }

    get polling() {
        for (const id of this.#progress.keys()) if (this.pending(id)) return true;
        return false;
    }
}

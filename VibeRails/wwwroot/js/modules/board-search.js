import { BoardApi } from './board-api.js';
import { escapeHtml } from './utils.js';

/** Shared ownership labels for search results and both sides of a card link. */
export function cardLocationHtml(card, currentBoardId = null) {
    const otherProject = card.isCurrentProject === false;
    const otherBoard = currentBoardId && card.boardId !== currentBoardId;
    return `<span class="board-side-sub">${escapeHtml(card.boardName || '')} · ${escapeHtml(card.columnName || '')}</span>
        ${otherProject ? `<span class="board-search-warning"><i class="fa-solid fa-triangle-exclamation" aria-hidden="true"></i> Another project · ${escapeHtml(card.projectPath || '')}</span>`
            : otherBoard ? '<span class="board-side-sub">Another board in this project</span>' : ''}`;
}

export function searchCardLocationHtml(card) {
    const location = [card.boardName, card.columnName].filter(Boolean).join(' · ');
    const warning = card.isCurrentProject === false
        ? ['Another project', card.projectPath].filter(Boolean).join(' · ') : '';
    if (!location && !warning) return '';
    return `<div class="board-search-location" title="${escapeHtml([location, warning].filter(Boolean).join(' · '))}">
        ${warning ? `<i class="fa-solid fa-triangle-exclamation board-search-warning" aria-hidden="true"></i>
            <span class="visually-hidden">${escapeHtml(warning)}</span>` : ''}
        <span class="board-search-location-label">
            ${card.boardName ? `<strong>${escapeHtml(card.boardName)}</strong>` : ''}
            ${card.boardName && card.columnName ? ' · ' : ''}${escapeHtml(card.columnName || '')}
        </span>
    </div>`;
}

/** Highlight literal query terms without allowing card text or the query to become markup. */
export function highlightSearchText(value, query = '', leadingContext = null) {
    let text = String(value || '');
    const terms = [...new Set(query.trim().split(/\s+/).filter(term => term.length > 1))]
        .slice(0, 12).sort((a, b) => b.length - a.length);
    if (!terms.length) return escapeHtml(text);
    const pattern = new RegExp(terms.map(term => term.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|'), 'giu');
    if (leadingContext !== null) {
        const first = text.search(pattern);
        if (first > leadingContext) {
            const context = text.slice(first - leadingContext, first).replace(/^\S*\s*/u, '');
            text = `…${context}${text.slice(first)}`;
        }
    }
    let html = '', offset = 0;
    for (const match of text.matchAll(pattern)) {
        html += escapeHtml(text.slice(offset, match.index)) + `<mark>${escapeHtml(match[0])}</mark>`;
        offset = match.index + match[0].length;
    }
    return html + escapeHtml(text.slice(offset));
}

/** Abort and generation guards protect typing, navigation and late failed searches. */
export class BoardSearch {
    constructor(root, { currentBoardId, openCard, renderCard, filters = () => ({}), onResults = () => {}, search = BoardApi.searchBoardCardsAsync }) {
        this.root = root;
        this.host = root.querySelector('[data-board-search-results]');
        this.status = this.host?.querySelector('[data-board-search-status]');
        this.results = this.host?.querySelector('[data-board-search-list]');
        this.currentBoardId = currentBoardId;
        this.openCard = openCard;
        this.renderCard = renderCard;
        this.search = search;
        this.getFilters = filters;
        this.onResults = onResults;
        this.query = '';
        this.cards = [];
        this.generation = 0;
        this.lifetime = new AbortController();
        this.revealedCards = new Set();
        this.reveal = this.host && typeof IntersectionObserver === 'function' ? new IntersectionObserver(entries => {
            if (this.disposed) return;
            for (const { isIntersecting, target } of entries) {
                if (!isIntersecting || !this.results.contains(target)) continue;
                this.reveal.unobserve(target);
                this.revealedCards.add(target.dataset.boardSearchCard);
                if (!target.contains(document.activeElement) && window.matchMedia('(prefers-reduced-motion: no-preference)').matches) {
                    target.animate([
                        { opacity: 0.3, transform: 'translateY(16px)' },
                        { opacity: 1, transform: 'translateY(0)' }
                    ], { id: 'board-search-reveal', duration: 240, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
                }
            }
        }, { root: this.host }) : null;
        this.host?.addEventListener('click', event => {
            if (event.target.closest('a[href], [data-board-action]')) return;
            const id = event.target.closest('[data-board-search-card]')?.dataset.boardSearchCard;
            const card = this.cards.find(item => item.id === id);
            if (card) void this.openCard(card);
        }, { signal: this.lifetime.signal });
        this.host?.addEventListener('focusin', event => {
            event.target.closest('[data-board-search-card]')?.getAnimations()
                .find(animation => animation.id === 'board-search-reveal')?.cancel();
        }, { signal: this.lifetime.signal });
    }

    setQuery(value, { force = false, immediate = false } = {}) {
        const query = String(value || '').trim();
        const boardId = this.currentBoardId();
        const currentFilters = this.getFilters();
        const filters = Object.fromEntries(['assignee', 'type', 'priority', 'origin', 'ghost']
            .map(key => [key, currentFilters[key] || '']));
        const filterKey = JSON.stringify(filters);
        const changed = query !== this.query || boardId !== this.boardId || filterKey !== this.filterKey;
        if (this.disposed || !this.host || (!force && !changed)) return;
        this.query = query;
        this.boardId = boardId;
        this.filterKey = filterKey;
        clearTimeout(this.timer);
        this.abort?.abort();
        const generation = ++this.generation;
        const active = Boolean(query);
        this.host.hidden = !active;
        this.root.classList.toggle('is-searching', active);
        this.reveal?.disconnect();
        if (changed) this.revealedCards.clear();
        this.cards = [];
        this.results.innerHTML = '';
        this.status.classList.remove('visually-hidden');
        this.status.textContent = active ? 'Searching…' : '';
        if (!active) return;
        if (immediate) return this.run(query, generation, filters);
        this.timer = setTimeout(() => void this.run(query, generation, filters), 200);
    }

    async run(query, generation, filters) {
        const abort = this.abort = new AbortController();
        const current = () => !this.disposed && !abort.signal.aborted && generation === this.generation;
        try {
            const cards = await this.search(query, { signal: abort.signal, filters });
            if (!current()) return;
            this.cards = cards;
            this.repaint();
            const atLimit = cards.length >= 50;
            this.status.classList.toggle('visually-hidden', cards.length > 0 && !atLimit);
            this.status.textContent = atLimit ? `${cards.length} matches shown. Refine your search for more.`
                : cards.length ? `${cards.length} match${cards.length === 1 ? '' : 'es'}`
                : Object.values(filters).some(Boolean) ? 'No matches with the selected filters.' : 'No matching cards.';
            this.onResults();
        } catch (error) {
            if (current()) this.status.textContent = error?.message || 'Could not search cards. Try again.';
        }
    }

    /** Draws the results there are again, for a change in what a tile offers. It does not search again. */
    repaint() {
        if (this.disposed || !this.host) return;
        this.reveal?.disconnect();
        this.results.innerHTML = this.cards.map(card => this.renderCard(card, this.query)).join('');
        if (!this.reveal) return;
        for (const tile of this.results.children) {
            if (!this.revealedCards.has(tile.dataset.boardSearchCard)) this.reveal.observe(tile);
        }
    }

    dispose() {
        this.disposed = true;
        clearTimeout(this.timer);
        this.abort?.abort();
        this.reveal?.disconnect();
        this.lifetime.abort();
    }
}

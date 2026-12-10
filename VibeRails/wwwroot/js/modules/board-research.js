const base = '/api/v1/board';
const options = signal => ({ signal, showLoading: false, preferErrorResponseMessage: true });

export const researchSettingsMarkup = () => `<section class="mt-3 mb-3" data-research-settings>
    <h3 class="board-editor-label">Card research</h3>
    <p class="board-editor-muted" id="board-research-disclosure">Research sends selected card details, related-card discussion and committed text files through viberails.ai to OpenAI. viberails.ai retains these exchanges. Uncommitted files are excluded. Applies to new cards you create, including cards created on viberails.ai after sync, while this desktop is open. A card is researched once its description has at least 20 characters and it has been unchanged for a minute, and again if the description later changes by more than half. Starting agent work on a card ends its research. Cards made by agents are not researched. Your original description stays unchanged.</p>
    <div class="form-check form-switch"><input class="form-check-input me-2" type="checkbox" id="board-research-enabled" aria-describedby="board-research-disclosure" disabled>
    <label class="form-check-label" for="board-research-enabled">Automatically research new cards</label></div>
    <p class="board-editor-muted" role="status" aria-live="polite" data-research-message>Loading research settings…</p>
</section>`;

export function mountResearchSettings(app, root, board) {
    if (!root) return () => {};
    const abort = new AbortController();
    const toggle = root.querySelector('input');
    const message = root.querySelector('[data-research-message]');
    let enabled = false;
    const live = () => !abort.signal.aborted && root.isConnected;
    const url = `${base}/boards/${encodeURIComponent(board.id)}/research`;
    const writable = !board.shared && !board.isJiraBoard && !board.remoteProvider;
    app.apiCall(url, 'GET', null, options(abort.signal)).then(value => {
        if (!live()) return;
        enabled = toggle.checked = !!value.enabled;
        toggle.disabled = !writable;
        message.textContent = writable ? 'Requires a linked viberails.ai account.' : 'Research is available on your local boards.';
    }).catch(() => { if (live()) message.textContent = 'Could not load research settings.'; });
    toggle.addEventListener('change', async () => {
        toggle.disabled = true;
        message.textContent = 'Saving…';
        try {
            const value = await app.apiCall(url, 'PUT', { enabled: toggle.checked }, options(abort.signal));
            if (!live()) return;
            enabled = toggle.checked = !!value.enabled;
            message.textContent = enabled ? 'New cards will be researched automatically.' : 'Automatic research is off.';
        } catch { if (live()) { toggle.checked = enabled; message.textContent = 'Could not save research settings.'; } }
        finally { if (live()) toggle.disabled = !writable; }
    }, { signal: abort.signal });
    return () => abort.abort();
}

/** Findings are saved as an ordinary comment that the research service writes as VibeRails. */
export const isResearchComment = entry => entry?.author?.kind === 'system' && entry.author.label === 'Card research';

/** The newest research comment: the Research section draws it, so the thread leaves it out (VIBE-409). */
export function latestResearchComment(card) {
    return (card?.comments || []).filter(isResearchComment)
        .sort((a, b) => String(a.createdAt).localeCompare(String(b.createdAt)) || String(a.id).localeCompare(String(b.id)))
        .at(-1) || null;
}

/** The findings without the comment's own leading "Research" heading: the section label already says it. */
export const researchFindingsBody = body => String(body ?? '').replace(/^\s*#{1,6}[ \t]+Research[ \t]*(?:\r?\n)+/, '');

/** `shown`: the card already has findings, so the section is visible before its status arrives. */
export const researchSectionMarkup = (shown = false) => `<section class="board-block board-research" data-card-research${shown ? '' : ' hidden'}>
    <h3 class="board-block-label">Research</h3>
    <p class="board-editor-muted" data-research-status role="status" aria-live="polite"></p>
    <div class="board-research-findings" data-research-findings></div>
</section>`;

// Status only (owner decision, VIBE-402): research starts, retries and stops by itself, so the
// section has no Retry or Cancel. Starting agent work on the card ends further research.
// `shown`: the findings are drawn under this line, so it does not send the reader elsewhere.
export function researchStatusText(value, shown = false) {
    if (value.reason === 'account_required') return 'Link your viberails.ai account to research cards.';
    if (value.state === 'complete') return shown ? 'Check these findings against your current working files.'
        : 'Research finished, but its findings are no longer among the comments of this card.';
    if (value.state === 'queued') return value.reason === 'retry' ? 'Research did not finish. Trying once more in about a minute. Keep this desktop open.'
        : value.reason === 'changed' ? 'The description changed a lot, so research will run again once the card has been unchanged for a minute.'
        : 'Research starts once the card has been unchanged for a minute. Keep this desktop open.';
    const labels = { running: 'Researching…',
        waiting: 'Research starts once the description has at least 20 characters.',
        skipped: 'Not researched: agent work started on this card first.',
        cancelled: 'Research was cancelled. Your card is unchanged.',
        stale: 'The description changed a lot during research, so its findings were not saved.',
        failed: 'Research did not finish. Your card is unchanged.' };
    return labels[value.state] || 'Automatic research is off for this card.';
}

const usageText = value => value.inputTokens || value.outputTokens
    ? ` Used ${Number(value.inputTokens || 0).toLocaleString()} input and ${Number(value.outputTokens || 0).toLocaleString()} output tokens.` : '';

/**
 * Keeps the section's status line current. The owner draws the findings into `[data-research-findings]`
 * (they are a comment, with a comment's actions) and calls `render()` after doing so; `onFindings` fires
 * when an attempt saves new findings while the editor is open, so the owner can read the card again.
 */
export function mountCardResearch(app, root, card, { onFindings = null } = {}) {
    if (!root || !card?.id) return null;
    const abort = new AbortController();
    const status = root.querySelector('[data-research-status]');
    // `arriving`: findings were just saved and the owner is reading the card again to draw them. Until it
    // has, the line must not say they are missing from the card.
    let timer, last = null, lastBrief, arriving = false;
    const live = () => !abort.signal.aborted && root.isConnected;
    const shown = () => Boolean(root.querySelector('[data-research-findings]')?.firstElementChild);
    const url = `${base}/cards/${encodeURIComponent(card.id)}/research`;
    function render() {
        if (!last || !live()) return;
        root.hidden = last.state === 'off' && !shown();
        status.textContent = researchStatusText(last, shown() || arriving) + usageText(last);
    }
    async function refresh() {
        clearTimeout(timer);
        try {
            const value = await app.apiCall(url, 'GET', null, options(abort.signal));
            if (!live()) return;
            const saved = lastBrief !== undefined && Boolean(value.brief) && value.brief !== lastBrief;
            lastBrief = value.brief ?? null;
            last = value;
            arriving = saved && Boolean(onFindings);
            render();
            if (saved) onFindings?.();
            // Pending attempts change within seconds; a waiting card changes when its description is saved.
            if (value.state === 'queued' || value.state === 'running') timer = setTimeout(refresh, 2000);
            else if (value.state === 'waiting') timer = setTimeout(refresh, 5000);
        } catch { if (live()) { root.hidden = false; status.textContent = 'Could not load research status.'; } }
    }
    void refresh();
    // The owner renders after it has drawn the discussion, so from then on the section speaks for itself.
    const drawn = () => { arriving = false; render(); };
    return { render: drawn, dispose: () => { clearTimeout(timer); abort.abort(); } };
}

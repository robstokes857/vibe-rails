import { renderCommentHtml } from './board-text.js';

const base = '/api/v1/board';
const options = signal => ({ signal, showLoading: false, preferErrorResponseMessage: true });

export const researchSettingsMarkup = () => `<section class="mt-3 mb-3" data-research-settings>
    <h3 class="board-editor-label">Card research</h3>
    <p class="board-editor-muted" id="board-research-disclosure">Research sends selected card details, related-card discussion and committed text files through viberails.ai to OpenAI. viberails.ai retains these exchanges. Uncommitted files are excluded. Applies to new cards you create, including cards created on viberails.ai after sync, while this desktop is open. Cards made by agents are not researched. Your original description stays unchanged.</p>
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

export const researchSectionMarkup = () => `<section class="board-block" data-card-research hidden>
    <h3 class="board-block-label">Research</h3>
    <p class="board-editor-muted" data-research-status role="status" aria-live="polite"></p>
    <div data-research-brief></div>
    <button type="button" class="btn btn-sm btn-outline-secondary" data-research-action hidden></button>
</section>`;

export function researchStatusText(value) {
    const labels = { queued: 'Research queued. Keep this desktop open.', running: 'Researching…',
        complete: 'Research saved in Comments. Check findings against your current working files.',
        cancelled: 'Research cancelled. Your card is unchanged.', stale: 'The card changed during research. Retry to use its latest details.',
        failed: 'Research did not finish. Your card is unchanged.' };
    return value.reason === 'account_required' ? 'Link your viberails.ai account, then retry research.'
        : labels[value.state] || 'Automatic research is off for this card.';
}

export function mountCardResearch(app, root, card) {
    if (!root || !card?.id) return () => {};
    const abort = new AbortController();
    const status = root.querySelector('[data-research-status]');
    const brief = root.querySelector('[data-research-brief]');
    const button = root.querySelector('[data-research-action]');
    let timer;
    let action;
    let lastBrief;
    const live = () => !abort.signal.aborted && root.isConnected;
    const url = `${base}/cards/${encodeURIComponent(card.id)}/research`;
    async function refresh() {
        clearTimeout(timer);
        try {
            const value = await app.apiCall(url, 'GET', null, options(abort.signal));
            if (!live()) return;
            root.hidden = value.state === 'off';
            status.textContent = researchStatusText(value) + (value.inputTokens || value.outputTokens
                ? ` Confirmed usage: ${Number(value.inputTokens || 0).toLocaleString()} input / ${Number(value.outputTokens || 0).toLocaleString()} output tokens.` : '');
            const pending = value.state === 'queued' || value.state === 'running';
            action = pending ? 'cancel' : 'retry';
            button.textContent = pending ? 'Cancel research' : 'Retry research';
            button.hidden = value.state === 'off' || value.state === 'complete' || !!card.readOnly || !!card.shared;
            button.disabled = false;
            if (value.brief !== lastBrief) {
                lastBrief = value.brief;
                brief.innerHTML = value.brief ? `<details><summary>View findings</summary><div class="board-comment-body">${renderCommentHtml(value.brief, { interactiveReferences: false })}</div></details>` : '';
            }
            if (pending) timer = setTimeout(refresh, 2000);
        } catch { if (live()) { root.hidden = false; status.textContent = 'Could not load research status.'; } }
    }
    button.addEventListener('click', async () => {
        clearTimeout(timer);
        button.disabled = true;
        try {
            await app.apiCall(`${url}/${action}`, 'POST', null, options(abort.signal));
            if (live()) await refresh();
        } catch { if (live()) { status.textContent = 'Could not update research. Try again.'; button.disabled = false; } }
    }, { signal: abort.signal });
    void refresh();
    return () => { clearTimeout(timer); abort.abort(); };
}

const base = '/api/v1/board';
const options = signal => ({ signal, showLoading: false, preferErrorResponseMessage: true });

export const researchSettingsMarkup = () => `<section class="mt-3 mb-3" data-research-settings>
    <h3 class="board-editor-label">Card research</h3>
    <p class="board-editor-muted" id="board-research-disclosure">Research sends selected card details, related-card discussion and committed text files through viberails.ai to OpenAI. viberails.ai retains these exchanges. Uncommitted files are excluded. Applies to new cards you create, cards created on viberails.ai after sync and items pulled from Jira or Azure DevOps, while this desktop is open. Research queues after 15 seconds without changes once the description has at least 20 characters. It runs again if more than half the description changes. Once agent work starts, no new research starts. Research already running can finish. Cards made by agents are not researched. Your original description stays unchanged, and findings are not posted to Jira or Azure DevOps.</p>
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
    // Jira and Azure DevOps boards research their pulled items too; only a read-only shared copy cannot.
    const writable = !board.shared;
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

/**
 * What the Research section draws for a card (VIBE-410). `card.research` holds the newest version of
 * the card's research and the number of versions; its text is null when that version removed the
 * research. 'findings' is the current research. 'removed' is a removal by an agent, which the owner
 * should see. '' is nothing to draw: no research, or the owner deleted it.
 */
export function researchView(card) {
    const latest = card?.research?.latest;
    if (!latest) return '';
    if (latest.text != null) return 'findings';
    return latest.author?.kind === 'user' ? '' : 'removed';
}

/**
 * What identifies the research a card shows: its newest version and how many there are. A version is
 * never edited, so a different stamp is the only way the research can have changed. The card editor's
 * refresh compares it, so an agent's change reaches a dialog that is already open.
 */
export function researchStamp(card) {
    const latest = card?.research?.latest;
    return latest ? [latest.id, card.research.versions] : null;
}

/** `view`: what the card already has to draw (researchView), so the section is visible before its status arrives. */
export const researchSectionMarkup = (view = '') => `<section class="board-block board-research" data-card-research data-research-view="${view === 'findings' || view === 'removed' ? view : ''}"${view ? '' : ' hidden'}>
    <h3 class="board-block-label">Research</h3>
    <p class="board-editor-muted" data-research-status role="status" aria-live="polite"></p>
    <div class="board-research-findings" data-research-findings></div>
    <details class="board-research-history" data-research-history hidden>
        <summary><span data-research-history-label>History</span></summary>
        <div class="board-research-history-list" data-research-history-list></div>
    </details>
</section>`;

// What an automatic attempt is doing, or how its last one ended without findings.
const ATTEMPT = { running: 'Researching…',
    waiting: 'Research starts once the description has at least 20 characters.',
    cancelled: 'Research was cancelled. Your card is unchanged.',
    stale: 'The description changed a lot during research, so its findings were not saved.',
    failed: 'Research did not finish. Your card is unchanged.' };

function queuedText({ reason, progress }) {
    if (progress && !(Date.parse(progress.dueUtc) > Date.now()))
        return 'Research is queued. Keep this desktop open.';
    if (reason === 'retry') return 'Research did not finish. Trying once more a minute after the first attempt. Keep this desktop open.';
    return reason === 'changed'
        ? 'The description changed a lot, so research will run again after 15 seconds without changes.'
        : 'Research queues after 15 seconds without changes. Keep this desktop open.';
}

// Status only (owner decision, VIBE-402): research starts, retries and stops by itself, so the
// section has no Retry or Cancel. Starting agent work on the card ends further research.
// `view` is what the section draws under this line (researchView), so the line never contradicts it.
export function researchStatusText(value, view = '') {
    if (value.reason === 'account_required') return 'Link your viberails.ai account to research cards.';
    if (value.state === 'stale' && value.reason === 'research_changed')
        return 'Research changed while the check was running. The newer version was kept.';
    if (value.state === 'queued') return queuedText(value);
    if (ATTEMPT[value.state]) return ATTEMPT[value.state];
    // Complete, skipped or off: nothing is in flight, so the line is about what is drawn below it.
    if (view === 'findings') return 'Check these findings against your current working files.';
    if (view === 'removed') return 'An agent removed this research. History shows what it said.';
    if (value.state === 'complete') return "This card's research was deleted.";
    return value.state === 'skipped' ? 'Not researched: agent work started on this card first.' : 'Automatic research is off for this card.';
}

const usageText = value => value.inputTokens || value.outputTokens
    ? ` Used ${Number(value.inputTokens || 0).toLocaleString()} input and ${Number(value.outputTokens || 0).toLocaleString()} output tokens.` : '';

/**
 * Keeps the section's status line current. The owner draws the research into `[data-research-findings]`,
 * records what it drew in the section's `data-research-view` and calls `render()`; `onFindings` fires
 * when an attempt saves new findings while the editor is open, so the owner can read the card again.
 */
export function mountCardResearch(app, root, card, { onFindings = null, onProgress = null } = {}) {
    if (!root || !card?.id) return null;
    const abort = new AbortController();
    const status = root.querySelector('[data-research-status]');
    // `arriving`: findings were just saved and the owner is reading the card again to draw them. Until it
    // has, the line must not say they are missing from the card.
    let timer, last = null, lastBrief, arriving = false, refreshing = false;
    const live = () => !abort.signal.aborted && root.isConnected;
    const view = () => root.dataset.researchView || '';
    const url = `${base}/cards/${encodeURIComponent(card.id)}/research`;
    function render() {
        if (!last || !live()) return;
        const pending = ['waiting', 'queued', 'running'].includes(last.state);
        root.hidden = !view() && (last.state === 'off' || (root.dataset.researchOwnerRemoved === 'true' && !pending));
        const text = researchStatusText(last, view() || (arriving ? 'findings' : '')) + usageText(last);
        if (status.textContent !== text) status.textContent = text;
    }
    function showStatus(value) {
        const saved = lastBrief !== undefined && Boolean(value.brief) && value.brief !== lastBrief;
        lastBrief = value.brief ?? null;
        last = value;
        arriving = saved && Boolean(onFindings);
        onProgress?.(value.progress);
        render();
        if (saved) onFindings?.();
    }
    async function refresh() {
        if (!live() || refreshing) return;
        refreshing = true;
        clearTimeout(timer);
        try {
            const value = await app.apiCall(url, 'GET', null, options(abort.signal));
            if (!live()) return;
            showStatus(value);
            // Pending attempts change within seconds; a waiting card changes when its description is saved.
            if (value.state === 'queued' || value.state === 'running') timer = setTimeout(refresh, 2000);
            else if (value.state === 'waiting') timer = setTimeout(refresh, 5000);
        } catch {
            if (!live()) return;
            onProgress?.(null);
            root.hidden = root.dataset.researchOwnerRemoved === 'true';
            status.textContent = 'Could not load research status.';
            timer = setTimeout(refresh, 5000);
        } finally { refreshing = false; }
    }
    void refresh();
    // An edit elsewhere can start another round after the dialog has stopped polling.
    // The activity batch is only a hint. Read the scoped status for the actual detail.
    function observeProgress(progress) {
        if (!last || ['waiting', 'queued', 'running'].includes(last.state)) return;
        if (progress?.state !== last.progress?.state || progress?.endedUtc !== last.progress?.endedUtc)
            void refresh();
    }
    // The owner renders after it has drawn the discussion, so from then on the section speaks for itself.
    const drawn = () => { arriving = false; render(); };
    return { render: drawn, observeProgress, dispose: () => { clearTimeout(timer); abort.abort(); } };
}

const base = '/api/v1/board';
const options = signal => ({ signal, showLoading: false, preferErrorResponseMessage: true });

// Keep the disclosure consistent in Board settings and both card editors.
const researchSources = 'Research can read uncommitted files, other projects and personal folders for every eligible card, including imports. '
    + 'It skips files ignored by Git and protected paths. '
    + 'Vibe Rails sends selected card details, project and Board context, attachments, related discussion and relevant text files to OpenAI through viberails.ai, which retains these exchanges. '
    + 'Board members can see synced findings.';

export const newCardResearchMarkup = () => `<p class="board-editor-muted">With a linked account, Vibe Rails automatically researches new cards while this desktop is open. ${researchSources}</p>`;

export const researchDisclosureMarkup = () => `<section class="mt-3 mb-3">
    <h3 class="board-editor-label">Automatic card research</h3>
    <p class="board-editor-muted" id="board-research-disclosure">While this desktop is open and linked to viberails.ai, Vibe Rails automatically researches new cards. ${researchSources}</p>
    <details class="board-editor-muted mt-2">
        <summary>Which cards get researched and when?</summary>
        <p class="mt-2 mb-2">Research covers cards you create here, cards from viberails.ai after sync and items pulled from Jira or Azure DevOps. Cards made by agents are excluded. Your description stays unchanged and findings are not posted to Jira or Azure DevOps.</p>
        <p class="mb-2">Research starts after 15 seconds without changes once the description has at least 20 characters. Hover over the countdown or focus it to send the saved card now. Research runs again if attachments change or more than half the description changes.</p>
        <p class="mb-0">If the first attempt fails, research retries once after a minute. Open Research on a saved card to start early, retry a failure or refresh the findings. Once agent work starts, only research already running can finish.</p>
    </details>
</section>`;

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
    <div class="board-research-actions" data-research-actions hidden>
        <button type="button" class="btn btn-sm btn-secondary" data-research-request></button>
        <details class="board-editor-muted">
            <summary>Research uses the saved card. What gets shared?</summary>
            <p class="mt-1 mb-0">A linked viberails.ai account is required. ${researchSources}</p>
        </details>
    </div>
    <div class="board-research-findings" data-research-findings></div>
    <details class="board-research-history" data-research-history hidden>
        <summary><span data-research-history-label>History</span></summary>
        <div class="board-research-history-list" data-research-history-list></div>
    </details>
</section>`;

// What an attempt is doing, or how its last one ended without findings.
const ATTEMPT = { running: 'Researching…',
    waiting: 'Research starts once the description has at least 20 characters.',
    cancelled: 'Research was cancelled. Your card is unchanged.',
    stale: 'The description changed a lot during research, so its findings were not saved.',
    failed: 'Research did not finish. Your card is unchanged.' };

function queuedText({ reason, progress }) {
    if (progress && !(Date.parse(progress.dueUtc) > Date.now()))
        return 'Research is queued. Keep this desktop open.';
    if (reason === 'retry' || progress?.retry) return 'Research did not finish. Trying once more a minute after the first attempt. Keep this desktop open.';
    if (reason === 'attachments_changed') return 'Attachments changed. Research will run again after 15 seconds without changes.';
    if (reason === 'project_changed') return 'Research will run in the new project after 15 seconds without changes.';
    return reason === 'changed'
        ? 'The description changed a lot, so research will run again after 15 seconds without changes.'
        : 'Research queues after 15 seconds without changes. Keep this desktop open.';
}

function runningText({ step, sourceCount }) {
    if (!step) return 'Starting research…';
    if (step === 1) return 'Reviewing the card and its description…';
    const sources = sourceCount > 0 ? ` · ${sourceCount} source${sourceCount === 1 ? '' : 's'} read` : '';
    return `Step ${step}${sources} · Reviewing the results…`;
}

// `view` is what the section draws under this line (researchView), so the line never contradicts it.
export function researchStatusText(value, view = '') {
    if (value.reason === 'account_required') return 'Link your viberails.ai account to research cards.';
    if (value.state === 'stale' && value.reason === 'research_changed')
        return 'Research changed while the check was running. The newer version was kept.';
    if (value.state === 'stale' && value.reason === 'attachments_changed')
        return 'Attachments changed. Review any earlier findings against the current files.';
    if (value.state === 'stale' && ['transferred', 'project_changed'].includes(value.reason))
        return 'The card moved to a different project. Earlier findings may no longer apply.';
    if (value.state === 'queued') return queuedText(value);
    if (value.state === 'running' && value.progress?.startedUtc) return runningText(value.progress);
    if (ATTEMPT[value.state]) return ATTEMPT[value.state];
    // Complete, skipped or off: nothing is in flight, so the line is about what is drawn below it.
    if (view === 'findings') return 'Check these findings against your current working files.';
    if (view === 'removed') return 'An agent removed this research. History shows what it said.';
    if (value.state === 'complete') return "This card's research was deleted.";
    if (value.requestToken) return 'This card has no research yet.';
    return value.state === 'skipped' ? 'Not researched: agent work started on this card first.' : 'This card is ineligible for automatic research.';
}

const usageText = value => value.inputTokens || value.outputTokens
    ? ` Used ${Number(value.inputTokens || 0).toLocaleString()} input and ${Number(value.outputTokens || 0).toLocaleString()} output tokens.` : '';

// A countdown always uses Send now. Only the server can offer a fresh round on an idle card.
function requestLabel(value, view) {
    if (value.state === 'queued') {
        if (!(Date.parse(value.progress?.dueUtc) > Date.now())) return '';
        if (value.progress.retry || value.reason === 'retry') return 'Retry now';
    } else if (!value.requestToken || value.state === 'running') return '';
    if (value.state === 'failed') return 'Retry research';
    return view === 'findings' ? 'Research again' : 'Research now';
}

// An edit, a new research version or the start of work can invalidate a request without changing a badge.
const requestBasis = card => JSON.stringify([card.updatedAt, researchStamp(card), card.sessions?.length,
    card.activeSessionId, card.hasActiveAutomation, card.hasActiveDesktopAgent]);

async function postResearch(app, url, button, signal) {
    const label = button.textContent;
    if (button.style) button.style.minWidth = `${button.getBoundingClientRect().width}px`;
    button.disabled = true;
    button.textContent = 'Sending…';
    try {
        return await app.apiCall(url, 'POST', null, options(signal));
    } catch (error) {
        if (!signal?.aborted) app.showToast('Research', error?.message || 'Could not send the card for research. Check its status.', 'error');
    } finally {
        button.disabled = false;
        button.textContent = label;
        button.style?.removeProperty('min-width');
    }
}

/** Send the server's exact deadline back. Converting to a JS Date would lose sub-millisecond precision. */
export async function sendResearchNow(app, cardId, progress, button, signal) {
    if (button.disabled || progress?.state !== 'queued' || !(Date.parse(progress.dueUtc) > Date.now())) return;
    const url = `${base}/cards/${encodeURIComponent(cardId)}/research/send-now?dueUtc=${encodeURIComponent(progress.dueUtc)}`;
    return postResearch(app, url, button, signal);
}

/**
 * Keeps the section's status line current. The owner draws the research into `[data-research-findings]`,
 * records what it drew in the section's `data-research-view` and calls `render()`; `onFindings` fires
 * when an attempt saves new findings while the editor is open, so the owner can read the card again.
 */
export function mountCardResearch(app, root, card, { onFindings = null, onProgress = null } = {}) {
    if (!root || !card?.id) return null;
    const abort = new AbortController();
    const status = root.querySelector('[data-research-status]');
    const actions = root.querySelector('[data-research-actions]');
    const request = root.querySelector('[data-research-request]');
    // `arriving`: findings were just saved and the owner is reading the card again to draw them. Until it
    // has, the line must not say they are missing from the card.
    let timer, last = null, lastBrief, arriving = false, refreshing = false;
    let revision = 0, sending = false, basis = requestBasis(card);
    const live = () => !abort.signal.aborted && root.isConnected;
    const view = () => root.dataset.researchView || '';
    const url = `${base}/cards/${encodeURIComponent(card.id)}/research`;
    function render() {
        if (!last || !live()) return;
        const pending = ['waiting', 'queued', 'running'].includes(last.state);
        const shown = view() || (arriving ? 'findings' : '');
        const label = requestLabel(last, shown);
        root.hidden = !shown && !label && !pending && (last.state === 'off' || root.dataset.researchOwnerRemoved === 'true');
        actions.hidden = !label;
        if (!sending && request.textContent !== label) request.textContent = label;
        const text = researchStatusText(last, shown) + usageText(last);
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
        if (!live() || refreshing || sending) return;
        const read = revision;
        refreshing = true;
        clearTimeout(timer);
        try {
            const value = await app.apiCall(url, 'GET', null, options(abort.signal));
            if (!live() || read !== revision) return;
            showStatus(value);
            // Pending attempts change within seconds; a waiting card changes when its description is saved.
            if (value.state === 'queued' || value.state === 'running') timer = setTimeout(refresh, 2000);
            else if (value.state === 'waiting') timer = setTimeout(refresh, 5000);
        } catch {
            if (!live() || read !== revision) return;
            onProgress?.(null);
            last = null;
            actions.hidden = true;
            root.hidden = root.dataset.researchOwnerRemoved === 'true';
            status.textContent = 'Could not load research status.';
            timer = setTimeout(refresh, 5000);
        } finally { if (read === revision) refreshing = false; }
    }
    void refresh();
    request.addEventListener('click', () => void sendNow(request), { signal: abort.signal });
    async function sendNow(button) {
        if (!live() || !last || button.disabled || sending) return;
        // The header and section share one submission. Ignore any status read started before it.
        revision++;
        sending = true;
        refreshing = false;
        clearTimeout(timer);
        if (button !== request) request.disabled = true;
        const value = last.requestToken && last.state !== 'queued'
            ? await postResearch(app, `${url}/request?requestToken=${encodeURIComponent(last.requestToken)}`, button, abort.signal)
            : await sendResearchNow(app, card.id, last.progress, button, abort.signal);
        if (!live()) return;
        sending = false;
        request.disabled = false;
        if (value) showStatus(value);
        void refresh();
    }
    // An edit elsewhere can start another round after the dialog has stopped polling.
    // The activity batch is only a hint. Read the scoped status for the actual detail.
    function observeProgress(progress) {
        if (!last || ['waiting', 'queued', 'running'].includes(last.state)) return;
        // The tile drops a completion after five seconds. Its disappearance is not a new attempt.
        if (!progress && last.progress?.state === 'complete') return;
        if (progress?.state !== last.progress?.state || progress?.endedUtc !== last.progress?.endedUtc)
            void refresh();
    }
    function observeCard(saved) {
        const next = requestBasis(saved);
        if (basis === next) return;
        basis = next;
        // A read already in flight may describe the card before this edit.
        revision++;
        refreshing = false;
        void refresh();
    }
    // The owner renders after it has drawn the discussion, so from then on the section speaks for itself.
    const drawn = () => { arriving = false; render(); };
    return { render: drawn, observeProgress, observeCard, refresh, sendNow, dispose: () => { clearTimeout(timer); abort.abort(); } };
}

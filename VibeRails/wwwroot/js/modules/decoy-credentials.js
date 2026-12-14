// One persistent, informational warning per session. Settings keeps the detailed observations.
const text = value => (typeof value === 'string' ? value.trim() : '');
const warnedSessions = new WeakMap();

/** Last path component, for either separator. */
export function baseName(path) {
    const value = text(path).replace(/[\\/]+$/, '');
    const index = Math.max(value.lastIndexOf('/'), value.lastIndexOf('\\'));
    return index >= 0 ? value.slice(index + 1) : value;
}

/**
 * The alert as a title and message lines, or null when the payload is not an alert. `tabLabel`
 * names the terminal when the browser knows the tab.
 */
export function describeDecoyAlert(payload, tabLabel = '') {
    const evidence = text(payload?.evidence);
    const directory = baseName(payload?.baitDirectory);
    const file = text(payload?.relativePath);
    if (!directory && !file) return null;
    const target = [directory, file].filter(Boolean).join('/');
    const tool = text(payload.toolName);
    const source = text(tabLabel) || text(payload.provider);
    const title = source ? `Decoy file activity in ${source}` : 'Decoy file activity';
    const lead = {
        local_tool_result: `The ${tool || 'OpenCode'} tool returned the marker from ${target}.`,
        content_in_tool_result: `The proxy saw the marker from ${target} in a ${tool ? tool + ' ' : ''}tool result.`,
        content_in_tool_call: `The proxy saw the marker from ${target} in a ${tool ? tool + ' ' : ''}tool call.`,
        content_in_request: `The proxy saw the marker from ${target} in a model request.`,
        path_in_tool_call: `A ${tool ? tool + ' ' : ''}tool call mentioned ${target}. A read was not confirmed.`
    };
    if (!Object.hasOwn(lead, evidence)) return null;
    const lines = [lead[evidence]];
    if (evidence !== 'local_tool_result') {
        const host = text(payload.upstreamHost);
        const status = Number(payload.statusCode);
        const outcome = status > 0 ? `HTTP ${status}` : 'no response recorded';
        lines.push(`Proxy status${host ? ' for ' + host : ''} — ${outcome}.`);
    }
    if (text(payload.toolInput)) lines.push(`Tool call — ${text(payload.toolInput)}`);
    if (text(payload.lastUserPrompt)) lines.push(`Your last prompt — ${text(payload.lastUserPrompt)}`);
    lines.push('This file contains no real credentials. The session is still running.');
    return { title, lines };
}

export function showDecoyAlert(app, payload, tabLabel = '') {
    const alert = describeDecoyAlert(payload, tabLabel);
    if (!alert || payload.evidence === 'path_in_tool_call' || typeof app?.showToast !== 'function') return false;
    const key = text(payload.sessionId) || text(payload.tabId) || text(payload.alertId);
    let seen = warnedSessions.get(app);
    if (!seen) warnedSessions.set(app, seen = new Set());
    if (seen.has(key)) return false;
    app.showToast(alert.title, alert.lines.join('\n'), 'warning', { requireDismiss: true });
    seen.add(key);
    return true;
}

function formatTime(value) {
    const time = Date.parse(value);
    return Number.isFinite(time) ? new Date(time).toLocaleString() : '';
}

function element(tag, className, content) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (content !== undefined) node.textContent = content;
    return node;
}

/**
 * Lists what is planted now and the latest alerts inside `container`, from
 * `GET /api/v1/settings/decoys`. Text only: paths, prompts and tool input never become markup.
 */
export async function renderDecoyStatus(app, container) {
    if (!container) return;
    let status;
    try {
        status = await app.apiCall('/api/v1/settings/decoys', 'GET');
    } catch {
        container.replaceChildren(element('small', 'form-text text-muted d-block',
            'Could not read the decoy credentials. Reopen Settings to try again.'));
        return;
    }
    const planted = Array.isArray(status?.planted) ? status.planted : [];
    const alerts = Array.isArray(status?.alerts) ? status.alerts : [];
    const parts = [];

    parts.push(element('div', 'fw-semibold small mb-1', 'Planted now'));
    if (planted.length === 0) {
        parts.push(element('small', 'form-text text-muted d-block mb-3', 'Nothing is planted.'));
    } else {
        const list = element('ul', 'list-unstyled small mb-3');
        for (const item of planted) {
            const row = element('li', 'mb-1');
            row.append(element('code', '', text(item.directory)));
            const files = Array.isArray(item.files) ? item.files.map(text).filter(Boolean) : [];
            if (files.length) row.append(element('span', 'text-muted', ` (${files.join(', ')})`));
            list.append(row);
        }
        parts.push(list);
    }

    parts.push(element('div', 'fw-semibold small mb-1', 'Recent alerts'));
    if (alerts.length === 0) {
        parts.push(element('small', 'form-text text-muted d-block', 'No alerts.'));
    } else {
        const list = element('ul', 'list-unstyled small mb-0');
        for (const alert of alerts) {
            const described = describeDecoyAlert(alert);
            if (!described) continue;
            const row = element('li', 'mb-2');
            const when = formatTime(alert.createdUtc);
            row.append(element('div', 'fw-semibold', when ? `${described.title} · ${when}` : described.title));
            for (const line of described.lines.slice(0, -1)) row.append(element('div', 'text-muted', line));
            list.append(row);
        }
        parts.push(list);
    }
    container.replaceChildren(...parts);
}

/**
 * Decoy credentials (VIBE-399). The server plants fake credential files beside proxied LLM
 * terminals and raises a `decoy_alert` event when the proxy sees them in a model request. This
 * module words the alert and lists what is planted in Settings > LLMs. It only reads: nothing here
 * changes a terminal or stops a session.
 */

const text = value => (typeof value === 'string' ? value.trim() : '');

const EVIDENCE = {
    content_in_tool_result: 'Decoy credentials sent to the model',
    content_in_tool_call: 'An agent used a decoy credential',
    content_in_request: 'Decoy credentials in a model request',
    path_in_tool_call: 'An agent opened a decoy file'
};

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
    const title = EVIDENCE[evidence];
    if (!title) return null;
    const directory = baseName(payload.baitDirectory);
    const file = text(payload.relativePath);
    const target = file ? `${directory}/${file}` : directory;
    const tool = text(payload.toolName);
    const host = text(payload.upstreamHost) || 'the model provider';
    const where = text(tabLabel) ? `In ${text(tabLabel)}, ` : '';
    const lead = {
        content_in_tool_result: `${where}${tool ? `the ${tool} tool's result` : 'a tool result'} carried ${target} to ${host}.`,
        content_in_tool_call: `${where}${tool ? `a ${tool} call` : 'a tool call'} used a value from ${target}, sent to ${host}.`,
        content_in_request: `${where}a request to ${host} contained a value from ${target}.`,
        path_in_tool_call: `${where}${tool ? `a ${tool} call` : 'a tool call'} named ${target}. Its contents were not in the request.`
    }[evidence];
    const lines = [lead[0].toUpperCase() + lead.slice(1)];
    const input = text(payload.toolInput);
    if (input) lines.push(`Tool call: ${input}`);
    const prompt = text(payload.lastUserPrompt);
    if (prompt) lines.push(`Your last prompt: ${prompt}`);
    lines.push('The files are fake. Nothing was stopped; check what the agent was doing.');
    return { title, lines };
}

/** Shows the alert until it is dismissed. Returns whether it was shown. */
export function showDecoyAlert(app, payload, tabLabel = '') {
    const alert = describeDecoyAlert(payload, tabLabel);
    if (!alert || typeof app?.showToast !== 'function') return false;
    app.showToast(alert.title, alert.lines.join('\n'), 'warning', {
        position: 'bottom-right',
        requireDismiss: true
    });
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

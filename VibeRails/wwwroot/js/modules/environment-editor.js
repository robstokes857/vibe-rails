import { agentPurposeOptions } from './agent-purpose.js';
import { getEnabledLlmItems, mountLlmPicker, setLlmPickerValue } from './pickers/llm-picker.js';
import { normalizeSteps, openStepsEditor, renderStepsSummaryButton, serializeSteps, summarizeSteps } from './environment-steps.js';
import { hasStartingMessage } from './launch-kind.js';
import { refreshLlmModelCatalog, renderLlmModelOptions } from './llm-model-catalog.js';

/** A form-scoped lookup, also accepting Document and the lightweight unit-test documents. */
export function environmentField(root, id) {
    return root.getElementById ? root.getElementById(id) : root.querySelector(`#${id}`);
}

// EnvironmentRoutes rejects a name LlmParser resolves to a built-in CLI (any casing, and any
// number, because enum values parse too) and EnvironmentNameValidator's Windows device names.
const RESERVED_WORKER_NAMES = new Set([
    'codex', 'claude', 'antigravity', 'copilot', 'shell', 'opencode', 'glm52', 'grok46', 'glm53', 'glm54',
    'deepseekv4pro', 'kimik3', 'grok', 'deepseek-v4-pro', 'kimi-k3', 'con', 'prn', 'aux', 'nul',
    ...[1, 2, 3, 4, 5, 6, 7, 8, 9].flatMap(digit => [`com${digit}`, `lpt${digit}`])
]);

/** Derive an internal identifier without restricting the Automation's display name. */
export function automationWorkerName(name, environments = []) {
    let base = String(name || '').normalize('NFKD').replace(/[^A-Za-z0-9_\- ]/g, '')
        .replace(/^[^A-Za-z0-9]+/, '').trim().slice(0, 64).trim() || 'Automation';
    if (/^\d+$/.test(base) || RESERVED_WORKER_NAMES.has(base.toLowerCase())) base = `${base.slice(0, 57)} Worker`;
    const used = new Set(environments.map(environment => environment.name.toLowerCase()));
    let candidate = base;
    for (let suffix = 2; used.has(candidate.toLowerCase()); suffix++) {
        const tail = ` ${suffix}`;
        candidate = base.slice(0, 64 - tail.length).trimEnd() + tail;
    }
    return candidate;
}

/**
 * Mount the saved-CLI-setup controls without owning a modal or submit button.
 * Provider catalogs, normalization, argument builders and settings APIs stay on the controller.
 * Nothing is written until save(); dispose() only tears down UI resources.
 *
 * `variant` is what the user is editing. An 'agent' carries a starting message (required when
 * the form belongs to an Automation), work type, workspace and steps. A
 * 'quick-launch' is the same record with settings only: no message field, and the record is
 * saved with an empty message — exactly what submitting the old form with the message blank
 * wrote. `automationWorker` keeps the Automation editor's create flag as it always was.
 */
export function mountEnvironmentEditor(controller, host, {
    env = null, cliSettings = {}, initialName = '', automationWorker = false, getName = null, variant = null
} = {}) {
    const app = controller.app;
    const escape = value => app.escapeHtml(value ?? '');
    const isEdit = Boolean(env);
    const workerOnly = automationWorker || Boolean(env?.automationWorker);
    const isQuickLaunch = (variant || (workerOnly || hasStartingMessage(env) ? 'agent' : 'quick-launch')) === 'quick-launch';
    const initialCli = env?.cli || getEnabledLlmItems(app, 'environment-provider')[0]?.cli || 'claude';
    const workspaceMode = env?.workspaceMode || 0;
    const initialSteps = normalizeSteps(env?.steps);
    let editedSteps = null;
    let stepsEditor = null;
    let disposed = false;
    let savedEnvironment = env;
    let pendingSave = null;
    // Remember successful writes separately: a settings/job failure must not POST a second Worker.
    // An existing Worker starts from its loaded form (set below), so a save that changed none of
    // its controls writes nothing; an Automation rename must not rebuild the Worker's arguments.
    let lastEnvironmentPayload = null;
    let lastSettingsPayload = null;
    const drafts = new Map([[initialCli, cliSettings]]);
    let currentCli = initialCli;

    host.classList.add('environment-editor');
    host.classList.toggle('is-quick-launch', isQuickLaunch);
    host.innerHTML = `
        ${!isEdit && !getName ? `<div class="mb-3"><label class="form-label" for="env-name">${isQuickLaunch ? 'Quick Launch name' : 'Name'}</label><input class="form-control" id="env-name" required maxlength="64" value="${escape(initialName)}"></div>` : ''}
        ${isQuickLaunch ? '' : `<div class="env-editor-presets" ${isEdit || getName ? 'hidden' : ''}><span>Start with</span><div class="env-preset-actions">
            <button type="button" class="btn btn-sm btn-outline-secondary" data-code-review-preset>Code review</button>
        </div></div>`}
        <div class="env-primary-options" data-primary-options>
            <div class="env-provider-field"><label class="form-label" for="env-cli">LLM</label>${isEdit
                ? `<input class="form-control" id="env-cli" value="${escape(env.cli)}" disabled>`
                : '<select class="form-select" id="env-cli" required></select>'}</div>
        </div>
        ${isQuickLaunch
            ? `<p class="env-quick-launch-note text-muted small">Opens <span data-initial-message-cli>${escape(controller.cliDisplayName(initialCli))}</span> with these settings and no starting message.</p>`
            : controller.renderInitialMessageField(initialCli, escape(cliSettings.initialMessage ?? cliSettings.prompt ?? ''))}
        <section class="env-secondary-options" aria-label="Run settings">
            <div class="env-secondary-content">
                ${isQuickLaunch ? '' : `<div class="mb-3 env-purpose-group"><label class="form-label" for="env-purpose">Work type <span class="text-muted">(optional)</span></label>
                    <select id="env-purpose" class="form-select">${agentPurposeOptions(env?.purpose)}</select>
                    <small class="form-text text-muted">Code review also saves a report on the originating card.</small>
                </div>
                ${app.data.isInGit ? `<div class="mb-3 env-workspace-group"><label class="form-label" for="env-workspace-mode">Workspace</label><select class="form-select" id="env-workspace-mode">
                    <option value="0" ${workspaceMode === 0 ? 'selected' : ''}>Project directory</option>
                    ${!workerOnly || workspaceMode === 1 ? `<option value="1" ${workspaceMode === 1 ? 'selected' : ''}>Its own copy of the repo — reused each run</option>` : ''}
                    <option value="2" ${workspaceMode === 2 ? 'selected' : ''}>A clean copy of the repo every run</option>
                </select><small class="form-text text-muted">A clean copy starts from the current branch's last commit. Uncommitted and ignored files are not copied.</small></div>` : ''}`}
                ${!workerOnly && !isQuickLaunch ? `<div class="mb-3 form-check form-switch"><input class="form-check-input" type="checkbox" id="env-hidden" ${env?.hidden ? 'checked' : ''}><label class="form-check-label" for="env-hidden">Hide from Board pickers</label></div>` : ''}
                <div data-cli-settings-slot></div>
                <div class="mb-3" data-custom-args-group><label class="form-label" for="env-custom-args">Extra CLI arguments</label><input class="form-control" id="env-custom-args" value="${escape(env?.customArgs || '')}"></div>
                ${isQuickLaunch ? '' : renderStepsSummaryButton(initialSteps)}
            </div>
        </section>`;
    const get = id => environmentField(host, id);
    const message = get('env-initial-message');
    if (message) {
        message.rows = 3;
        const context = document.createElement('div');
        context.className = 'env-context-options';
        for (const selector of ['.env-purpose-group', '.env-workspace-group']) {
            const field = host.querySelector(selector);
            if (field) context.append(field);
        }
        message.parentElement.before(context);
    }
    const slot = host.querySelector('[data-cli-settings-slot]');
    const primary = host.querySelector('[data-primary-options]');
    const cliSelect = get('env-cli');
    const renderSettings = (cli, settings) => {
        primary.querySelectorAll('[data-primary-cli-field]').forEach(field => field.remove());
        slot.innerHTML = controller.buildCliSettingsHtml(cli, settings);
        // Move the actual controls (including their values), never copies of their catalogs/logic.
        for (const selector of ['[id$="-model"]', '[id$="-effort"]', '[id$="-yolo"], #claude-dangerously-skip-permissions, #copilot-permission-preset']) {
            const input = slot.querySelector(selector);
            const group = input?.closest('.mb-3');
            if (!group) continue;
            group.dataset.primaryCliField = '';
            if (input.type === 'checkbox') group.classList.add('env-primary-permissions');
            const label = group.querySelector('label');
            if (label) label.htmlFor = input.id;
            const help = group.querySelector('small');
            if (help) {
                input.title = help.textContent.trim();
                help.textContent = input.id.endsWith('-model') ? 'Uses this model for each run.'
                    : input.id.endsWith('-effort') ? 'How much reasoning to use.' : 'YOLO skips permission prompts.';
            }
            primary.append(group);
        }
        slot.querySelectorAll(':scope > hr, :scope > h6').forEach(element => element.remove());
        controller.bindCliSettingsInteractions(cli, host);
        host.querySelector('[data-custom-args-group]').hidden = controller.usesManagedCustomArgs(cli);
        const messageField = get('env-initial-message');
        if (messageField) messageField.placeholder = getName ? 'What this agent should do each time it runs.' : controller.initialMessagePlaceholder(cli);
        const cliName = host.querySelector('[data-initial-message-cli]');
        if (cliName) cliName.textContent = controller.cliDisplayName(cli);
    };
    const pickerDisposer = isEdit ? null : mountLlmPicker(app, cliSelect, {
        context: 'environment-provider', placeholder: null, selectedValue: initialCli, includeGroups: false
    });
    renderSettings(initialCli, cliSettings);
    const savedModel = get('codex-model');
    const savedSpeed = get('codex-speed');
    let speedEdited = false;
    const markSpeedEdit = () => { speedEdited = true; };
    savedModel?.addEventListener('change', markSpeedEdit);
    savedSpeed?.addEventListener('change', markSpeedEdit);
    refreshLlmModelCatalog(app).then(changed => {
        if (!changed || disposed) return;
        const model = host.querySelector('select[id$="-model"]');
        if (model) model.innerHTML = renderLlmModelOptions(currentCli, model.value);
        if (currentCli === 'codex' && model) {
            if (!speedEdited && model === savedModel && savedSpeed)
                savedSpeed.value = controller.codexServiceTier(cliSettings || {});
            model.dispatchEvent(new Event('change'));
        }
    });
    cliSelect.addEventListener('change', () => {
        if (savedEnvironment) return;
        drafts.set(currentCli, controller.extractCliSettingsPayload(currentCli, host));
        currentCli = cliSelect.value;
        renderSettings(currentCli, drafts.get(currentCli) || {});
    });
    const purposeField = get('env-purpose');
    purposeField?.addEventListener('change', event => {
        if (!savedEnvironment && event.target.value === 'code_review') {
            if (!get('env-initial-message').value.trim()) get('env-initial-message').value = 'Review the intended changes for correctness, regressions and missing validation. Establish scope from the card handoff and actual checkout. Save the review on the originating card, then follow its workflow instructions.';
        }
    });
    host.querySelector('[data-code-review-preset]')?.addEventListener('click', () => {
        if (!savedEnvironment) {
            setLlmPickerValue(app, cliSelect, 'codex');
            cliSelect.dispatchEvent(new Event('change', { bubbles: true }));
        }
        purposeField.value = 'code_review';
        purposeField.dispatchEvent(new Event('change', { bubbles: true }));
        if (get('env-name') && !get('env-name').value.trim()) get('env-name').value = 'Code review';
    });
    const refreshRefs = message ? controller.bindInitialMessageField(() => editedSteps ?? initialSteps, host) : () => {};
    host.querySelector('[data-env-steps-open]')?.addEventListener('click', event => {
        stepsEditor = openStepsEditor(app, {
            triggerElement: event.currentTarget,
            steps: editedSteps ?? initialSteps,
            workingDirectory: env?.workspacePath || null,
            onSave: steps => {
                editedSteps = steps;
                stepsEditor = null;
                host.querySelector('[data-env-steps-summary]').textContent = summarizeSteps(steps);
                refreshRefs();
            }
        });
    });

    const read = () => {
        const cli = savedEnvironment?.cli || cliSelect.value;
        const settings = controller.extractCliSettingsPayload(cli, host);
        if (isQuickLaunch) {
            // No message field exists, and a stale `prompt` can still arrive from a Codex
            // config.toml through loadEditorSettings; a Quick Launch always saves an empty one.
            if ('prompt' in settings) settings.prompt = '';
            if ('initialMessage' in settings) settings.initialMessage = '';
            const payload = { ...controller.buildEnvironmentSavePayload(cli, settings, host), customPrompt: '' };
            return { cli, settings, payload, name: savedEnvironment?.name || getName?.() || get('env-name')?.value.trim() || '' };
        }
        const purpose = purposeField.value;
        const payload = {
            ...controller.buildEnvironmentSavePayload(cli, settings, host), purpose,
            ...(get('env-hidden') ? { hidden: get('env-hidden').checked } : {}),
            ...(get('env-workspace-mode') ? { workspaceMode: Number(get('env-workspace-mode').value) } : {}),
            ...(editedSteps !== null ? { steps: serializeSteps(editedSteps) } : {})
        };
        return { cli, settings, payload, name: savedEnvironment?.name || getName?.() || get('env-name')?.value.trim() || '' };
    };
    if (isEdit) {
        const loaded = read();
        lastEnvironmentPayload = JSON.stringify(loaded.payload);
        lastSettingsPayload = JSON.stringify(loaded.settings);
    }
    const save = async () => {
        const draft = read();
        const payloadKey = JSON.stringify(draft.payload);
        if (!savedEnvironment) {
            savedEnvironment = await app.apiCall('/api/v1/environments', 'POST', {
                name: draft.name, cli: draft.cli, ...draft.payload,
                ...(workerOnly ? { automationWorker: true } : {})
            }, { preferErrorResponseMessage: true });
            // The POST returns the new record. Keep it before the settings write can fail.
            lastEnvironmentPayload = payloadKey;
            cliSelect.disabled = true;
            cliSelect.tomselect?.disable();
            if (get('env-name')) get('env-name').disabled = true;
        } else if (lastEnvironmentPayload !== payloadKey) {
            savedEnvironment = await app.apiCall(`/api/v1/environments/${encodeURIComponent(savedEnvironment.name)}`, 'PUT', draft.payload, { preferErrorResponseMessage: true });
            lastEnvironmentPayload = payloadKey;
        }
        const settingsKey = JSON.stringify(draft.settings);
        if (lastSettingsPayload !== settingsKey) {
            await controller.saveCliSettings(draft.cli, savedEnvironment.name, draft.settings);
            lastSettingsPayload = settingsKey;
        }
        return savedEnvironment;
    };
    return {
        element: host, read,
        save() {
            if (disposed) return Promise.reject(new Error('The editor was closed.'));
            if (!pendingSave) pendingSave = save().finally(() => { pendingSave = null; });
            return pendingSave;
        },
        dispose() {
            if (disposed) return;
            disposed = true;
            pickerDisposer?.();
            stepsEditor?.close({ restoreFocus: false });
            host.querySelector('.env-step-output-menu')?._vbCloseMenu?.();
        }
    };
}

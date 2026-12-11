import { mountEnvironmentEditor, environmentField } from './environment-editor.js';
import { parseCliArguments } from './cli-arguments.js';
import { codexModelSupportsSpeed, codexModelSupportsEffort, normalizeCodexModelEffort, normalizeLlmModel, renderLlmModelOptions, refreshLlmModelCatalog } from './llm-model-catalog.js';
import { isConfirmDialogOpen } from './utils.js';
import { hasStartingMessage } from './launch-kind.js';
import {
    normalizeSteps,
    stepDisplayName
} from './environment-steps.js';

// Mirrors EnvironmentWorkspaceMode in the backend. Persistent and PerRun are the same
// mechanism — a git clone of the project — differing only in how long a clone survives.
export const WORKSPACE_MODE = Object.freeze({
    PROJECT: 0,
    PERSISTENT: 1,
    PER_RUN: 2
});

export class EnvironmentController {
    constructor(app) {
        this.app = app;
        this.environmentFormRequestGeneration = 0;
        this.environmentFormLifecycleCleanup = null;
    }

    unload() {
        this.environmentFormRequestGeneration += 1;
        this.disposeEnvironmentFormLifecycle();
    }

    disposeEnvironmentFormLifecycle() {
        const cleanup = this.environmentFormLifecycleCleanup;
        this.environmentFormLifecycleCleanup = null;
        cleanup?.();
    }

    beginEnvironmentFormRequest() {
        this.environmentFormRequestGeneration += 1;
        this.disposeEnvironmentFormLifecycle();
        return this.environmentFormRequestGeneration;
    }

    captureEnvironmentFormOrigin() {
        if (typeof document === 'undefined') {
            return { container: null, modal: null, view: this.app.currentView, hasDocument: false };
        }

        const container = document.getElementById('modal-container');
        return {
            container,
            modal: container?.firstElementChild || null,
            view: this.app.currentView,
            hasDocument: true
        };
    }

    environmentFormOriginIsCurrent(origin, requestGeneration) {
        if (requestGeneration !== this.environmentFormRequestGeneration) return false;
        if (origin.view !== this.app.currentView) return false;
        if (!origin.hasDocument) return true;

        const container = document.getElementById('modal-container');
        return container === origin.container
            && (container?.firstElementChild || null) === origin.modal;
    }

    createEnvironment(options = {}) {
        this.beginEnvironmentFormRequest();
        this.showEnvironmentForm({ mode: 'create', ...options });
    }

    async editEnvironment(name, options = {}) {
        const env = this.app.data.environments.find(e => e.name === name);
        if (!env) return false;

        const requestGeneration = this.beginEnvironmentFormRequest();
        const origin = this.captureEnvironmentFormOrigin();

        const cliSettings = await this.loadEditorSettings(env);
        if (!this.environmentFormOriginIsCurrent(origin, requestGeneration)) return false;

        this.showEnvironmentForm({ mode: 'edit', env, cliSettings, ...options });
        return true;
    }

    /** Shared loading and launch-argument normalization for either editing surface. */
    async loadEditorSettings(env) {
        const cliSettings = await this.loadCliSettings(env.cli, env.name);
        // For Codex, env.customPrompt is the source of truth for terminal launch
        // (TerminalRoutes.cs threads it into the initial prompt). The settings panel's
        // "prompt" field represents the same concept; preload it from env.customPrompt
        // so users see the value they'll actually get at launch — and so saving the
        // form doesn't silently clobber a CLI-set prompt with config.toml's empty value.
        const cliLower = (env.cli || '').toLowerCase();
        if (cliLower === 'codex' && env.customPrompt) {
            cliSettings.prompt = env.customPrompt;
        }
        if (cliLower === 'codex') {
            this.mergeCodexSettingsFromCustomArgs(cliSettings, env.customArgs || '');
            if (cliSettings.fastMode || cliSettings.ultrafastMode) await refreshLlmModelCatalog(this.app);
        }
        if (cliLower === 'claude' && env.customPrompt) {
            cliSettings.initialMessage = env.customPrompt;
        }
        if (cliLower === 'claude') {
            this.mergeClaudeSettingsFromCustomArgs(cliSettings, env.customArgs || '');
        }
        if (cliLower === 'antigravity') {
            if (env.customPrompt) {
                cliSettings.initialMessage = env.customPrompt;
            }
            this.mergeAntigravitySettingsFromCustomArgs(cliSettings, env.customArgs || '');
        }
        if (cliLower === 'copilot') {
            if (env.customPrompt) {
                cliSettings.initialMessage = env.customPrompt;
            }
            this.mergeCopilotSettingsFromCustomArgs(cliSettings, env.customArgs || '');
        }
        if (this.isNativeGrokCli(cliLower)) {
            if (env.customPrompt) {
                cliSettings.initialMessage = env.customPrompt;
            }
            this.mergeGrokSettingsFromCustomArgs(cliSettings, env.customArgs || '');
        }
        if (this.isOpencodeBackedCli(cliLower)) {
            if (env.customPrompt) {
                cliSettings.initialMessage = env.customPrompt;
            }
            this.mergeOpencodeSettingsFromCustomArgs(cliSettings, env.customArgs || '');
            // For OpenCode-backed pseudo-CLIs, force the model to the pinned value so
            // the form always reflects the env type's contract — a saved --model that
            // drifted to a different provider would otherwise mislead the user.
            const pinnedModel = this.pinnedModelForCli(cliLower);
            if (pinnedModel) {
                cliSettings.model = pinnedModel;
            }
        }

        return cliSettings;
    }

    /**
     * The one modal for a saved CLI setup. `variant` decides what the user is editing: an
     * `agent` (with its starting message) or a `quick-launch` (settings only). Both write the
     * same record; the quick-launch form simply has no message field.
     */
    showEnvironmentForm({ mode, env = null, cliSettings = {}, initialName = null, automationWorker = false, variant = null, onChanged = null, onCancel = null }) {
        this.disposeEnvironmentFormLifecycle();
        const isEdit = mode === 'edit';
        const resolvedVariant = variant || (automationWorker || Boolean(env?.automationWorker) || hasStartingMessage(env) ? 'agent' : 'quick-launch');
        const noun = resolvedVariant === 'agent' ? 'agent' : 'quick launch';
        const title = isEdit ? `Edit ${noun}: ${env.name}` : `Create ${noun}`;
        this.app.showModal(title, `<form id="env-form"><div data-environment-editor></div>
            <button type="submit" class="btn btn-primary">${isEdit ? 'Save changes' : `Create ${noun}`}</button></form>`);
        const form = document.getElementById('env-form');
        const editor = this.mountEditor(form.querySelector('[data-environment-editor]'), { env, cliSettings, initialName, automationWorker, variant: resolvedVariant });
        const modalContainer = document.getElementById('modal-container');
        const closeButtons = [...(modalContainer?.querySelectorAll('[data-action="close-modal"]') || [])];
        const keydownTarget = typeof window !== 'undefined' ? window : document;
        let completed = false;
        const cleanup = () => {
            completed = true;
            editor.dispose();
            keydownTarget.removeEventListener('keydown', handleEscape, true);
            closeButtons.forEach(button => button.removeEventListener('click', handleCancel));
            if (this.environmentFormLifecycleCleanup === cleanup) this.environmentFormLifecycleCleanup = null;
        };
        const handleCancel = () => {
            if (completed) return;
            completed = true;
            this.environmentFormRequestGeneration += 1;
            cleanup();
            onCancel?.();
        };
        const handleEscape = event => {
            if (event.key !== 'Escape' || completed) return;
            if (isConfirmDialogOpen()) return;
            if (document.querySelector('.env-steps-modal-layer, .env-step-output-menu')) return;
            if (onCancel) {
                event.preventDefault();
                event.stopImmediatePropagation();
                this.app.closeModal();
            }
            handleCancel();
        };
        keydownTarget.addEventListener('keydown', handleEscape, true);
        closeButtons.forEach(button => button.addEventListener('click', handleCancel));
        this.environmentFormLifecycleCleanup = cleanup;
        form.addEventListener('submit', async event => {
            event.preventDefault();
            const button = form.querySelector('[type="submit"]');
            if (button.disabled) return;
            button.disabled = true;
            form.inert = true;
            const generation = this.environmentFormRequestGeneration;
            try {
                await editor.save();
                if (completed || generation !== this.environmentFormRequestGeneration || !form.isConnected) return;
                completed = true;
                cleanup();
                this.app.closeModal();
                await this.refreshEnvironments();
                if (generation !== this.environmentFormRequestGeneration) return;
                if (onChanged) await onChanged();
            } catch (error) {
                if (completed || generation !== this.environmentFormRequestGeneration || !form.isConnected) return;
                this.app.showError(`Failed to ${isEdit ? 'update' : 'create'} the ${noun}: ${error.message}`);
            } finally {
                form.inert = false;
                button.disabled = false;
            }
        });
    }

    /** Mount the same Environment editor inside another form, with caller-owned saving. */
    mountEditor(host, options = {}) {
        return mountEnvironmentEditor(this, host, options);
    }

    cliSettingsEndpoint(cli) {
        const cliLower = (cli || '').toLowerCase();
        // Antigravity (agy) is launch-flag-only — no settings-file API (like Copilot).
        if (cliLower === 'codex' || cliLower === 'claude') {
            return cliLower;
        }
        return null;
    }

    // GLM 5.2, GLM 5.3, GLM 5.4, DeepSeek V4 Pro, and Kimi K3 are OpenCode-backed pseudo-CLIs: they launch
    // `opencode` with a pinned --model flag. They share the OpenCode settings form, env handling,
    // and arg builder, so most call sites route through this helper instead of checking
    // === 'opencode'. Native Grok is NOT OpenCode-backed — use isNativeGrokCli.
    isOpencodeBackedCli(cli) {
        const cliLower = (cli || '').toLowerCase();
        return cliLower === 'opencode'
            || cliLower === 'glm-5.2'
            || cliLower === 'glm-5.3'
            || cliLower === 'glm-5.4'
            || cliLower === 'deepseek-v4-pro'
            || cliLower === 'kimi-k3';
    }

    isNativeGrokCli(cli) {
        const value = (cli || '').toLowerCase();
        return value === 'grok' || value === 'grok-4.6';
    }

    // Returns the pinned provider/model ID for a pseudo-CLI, or null for plain OpenCode
    // (which lets the user pick any model from the dropdown).
    pinnedModelForCli(cli) {
        const cliLower = (cli || '').toLowerCase();
        if (cliLower === 'glm-5.2') return 'zai/glm-5.2';
        if (cliLower === 'glm-5.3') return 'zai-coding-plan/glm-5.3';
        if (cliLower === 'glm-5.4') return 'zai-coding-plan/glm-5.4';
        if (cliLower === 'deepseek-v4-pro') return 'deepseek/deepseek-v4-pro';
        if (cliLower === 'kimi-k3') return 'moonshotai/kimi-k3';
        return null;
    }

    usesManagedCustomArgs(cli) {
        return this.isOpencodeBackedCli(cli)
            || this.isNativeGrokCli(cli)
            || (cli || '').toLowerCase() === 'codex'
            || (cli || '').toLowerCase() === 'claude'
            || (cli || '').toLowerCase() === 'antigravity'
            || (cli || '').toLowerCase() === 'copilot';
    }

    async loadCliSettings(cli, envName) {
        const endpoint = this.cliSettingsEndpoint(cli);
        if (!endpoint) return {};
        try {
            return await this.app.apiCall(`/api/v1/${endpoint}/settings/${encodeURIComponent(envName)}`, 'GET');
        } catch (error) {
            console.warn(`Failed to load ${cli} settings:`, error);
            return {};
        }
    }

    async saveCliSettings(cli, envName, payload = null) {
        const endpoint = this.cliSettingsEndpoint(cli);
        if (!endpoint) return;
        const settingsPayload = payload || this.extractCliSettingsPayload(cli);
        if (!settingsPayload) return;
        await this.app.apiCall(`/api/v1/${endpoint}/settings/${encodeURIComponent(envName)}`, 'PUT', settingsPayload, { preferErrorResponseMessage: true });
    }

    buildEnvironmentSavePayload(cli, settingsPayload = null, root = document) {
        const cliLower = (cli || '').toLowerCase();
        if (cliLower === 'codex') {
            const codexSettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            return {
                customArgs: this.buildCodexCustomArgs(codexSettings),
                customPrompt: codexSettings?.prompt ?? ''
            };
        }

        if (cliLower === 'claude') {
            const claudeSettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            return {
                customArgs: this.buildClaudeCustomArgs(claudeSettings),
                customPrompt: claudeSettings?.initialMessage ?? ''
            };
        }

        if (cliLower === 'antigravity') {
            const antigravitySettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            return {
                customArgs: this.buildAntigravityCustomArgs(antigravitySettings),
                customPrompt: antigravitySettings?.initialMessage ?? ''
            };
        }

        if (cliLower === 'copilot') {
            const copilotSettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            return {
                customArgs: this.buildCopilotCustomArgs(copilotSettings),
                customPrompt: copilotSettings?.initialMessage ?? ''
            };
        }

        if (this.isNativeGrokCli(cliLower)) {
            const grokSettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            return {
                customArgs: this.buildGrokCustomArgs(grokSettings),
                customPrompt: grokSettings?.initialMessage ?? ''
            };
        }

        if (this.isOpencodeBackedCli(cliLower)) {
            const opencodeSettings = settingsPayload || this.extractCliSettingsPayload(cli, root);
            // Pseudo-CLIs always pin their model — override whatever the form had so the
            // saved CustomArgs carry the right --model value.
            const pinnedModel = this.pinnedModelForCli(cliLower);
            if (pinnedModel && opencodeSettings) {
                opencodeSettings.model = pinnedModel;
            }
            return {
                customArgs: this.buildOpencodeCustomArgs(opencodeSettings),
                customPrompt: opencodeSettings?.initialMessage ?? ''
            };
        }

        return {
            customArgs: environmentField(root, 'env-custom-args')?.value || ''
        };
    }

    buildCodexCustomArgs(settings) {
        const s = settings || {};
        const args = [];
        const model = this.normalizeCodexModel(s.model);
        const effort = this.normalizeCodexEffort(model, s.effort);

        if (model) {
            args.push('--model', model);
        }

        if (effort) {
            args.push('-c', `model_reasoning_effort=${effort}`);
        }

        // YOLO Mode for Codex: bypass approvals and sandboxing entirely.
        if (s.yolo) {
            args.push('--dangerously-bypass-approvals-and-sandbox');
        }

        if (s.noAltScreen) {
            args.push('--no-alt-screen');
        }

        const serviceTier = this.codexServiceTier(s);
        if (serviceTier) {
            args.push('-c', `service_tier=${serviceTier}`);
            args.push('-c', 'features.fast_mode=true');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    renderAntigravityModelOptions(selectedModel) {
        return renderLlmModelOptions('antigravity', selectedModel);
    }

    buildAntigravityCustomArgs(settings) {
        const s = settings || {};
        const args = [];

        // Model is typically a base slug from `agy models` (e.g. "gemini-4-neon") so it
        // composes with --effort, though legacy display strings with spaces/parens still
        // survive because quoteCustomArg wraps them as a single argument.
        if (s.model) {
            args.push('--model', s.model);
        }

        if (s.sandboxEnabled) {
            args.push('--sandbox');
        }

        // YOLO Mode for Antigravity (agy): auto-approve all tool permission requests.
        if (s.yoloMode) {
            args.push('--dangerously-skip-permissions');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    mergeAntigravitySettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            // parseArgString already unquoted the token, preserving both base slugs (e.g.
            // "gemini-4-neon") and legacy display strings with spaces/parens.
            if (arg === '--model' && next) {
                settings.model = next;
                i++;
                continue;
            }
            if (arg.startsWith('--model=')) {
                settings.model = arg.slice('--model='.length);
                continue;
            }

            if (arg === '--sandbox') {
                settings.sandboxEnabled = true;
                continue;
            }

            // YOLO Mode for Antigravity (agy).
            if (arg === '--dangerously-skip-permissions') {
                settings.yoloMode = true;
                continue;
            }

            additionalArgs.push(arg);
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    bindCliSettingsInteractions(cli, root = document) {
        if ((cli || '').toLowerCase() !== 'codex') return;

        const modelSelect = environmentField(root, 'codex-model');
        const effortSelect = environmentField(root, 'codex-effort');
        const maxOption = effortSelect?.querySelector('option[value="max"]');
        const speedSelect = environmentField(root, 'codex-speed');
        if (!modelSelect || !effortSelect || !maxOption) return;

        const syncOptionsForModel = () => {
            const model = this.normalizeCodexModel(modelSelect.value);
            for (const level of ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra']) {
                const option = effortSelect.querySelector(`option[value="${level}"]`);
                if (option) option.disabled = !codexModelSupportsEffort(model, level);
            }
            effortSelect.value = this.normalizeCodexEffort(model, effortSelect.value);

            if (speedSelect) {
                for (const tier of ['fast', 'ultrafast']) {
                    const option = speedSelect.querySelector(`option[value="${tier}"]`);
                    if (option) option.disabled = !codexModelSupportsSpeed(model, tier);
                }
                if (!codexModelSupportsSpeed(model, speedSelect.value)) speedSelect.value = '';
            }
        };

        modelSelect.addEventListener('change', syncOptionsForModel);
        syncOptionsForModel();
    }

    mergeCodexSettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        let sawFastFeature = false;
        let speedTier = null;
        // Flags without a control (--sandbox read-only, --search, other -c keys) must survive
        // an edit of the controls that do exist, so they come back as Additional Arguments.
        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            if ((arg === '--model' || arg === '-m') && next) {
                settings.model = this.normalizeCodexModel(next);
                i++;
                continue;
            }

            const inlineConfig = arg.startsWith('--config=') ? arg.slice('--config='.length)
                : arg.startsWith('-c=') ? arg.slice(3) : null;
            if (((arg === '--config' || arg === '-c') && next) || inlineConfig !== null) {
                const [key, value = ''] = (inlineConfig ?? next).split('=');
                const cleanValue = value.replace(/^["']|["']$/g, '');
                if (key === 'model_reasoning_effort') {
                    settings.effort = cleanValue;
                } else if (key === 'service_tier' && ['fast', 'ultrafast', 'default'].includes(cleanValue)) {
                    speedTier = cleanValue;
                } else if (key === 'features.fast_mode') {
                    if (cleanValue.toLowerCase() !== 'false') sawFastFeature = true;
                } else {
                    additionalArgs.push(...(inlineConfig === null ? [arg, next] : [arg]));
                }
                if (inlineConfig === null) i++;
                continue;
            }

            if (arg === '--enable' && next === 'fast_mode') {
                sawFastFeature = true;
                i++;
                continue;
            }

            // YOLO Mode for Codex.
            if (arg === '--dangerously-bypass-approvals-and-sandbox' || arg === '--yolo') {
                settings.yolo = true;
                continue;
            }

            if (arg === '--no-alt-screen') {
                settings.noAltScreen = true;
                continue;
            }

            additionalArgs.push(arg);
        }

        // Older VibeRails builds wrote only `--enable fast_mode`; keep the user's
        // intent when they next edit/save the environment by migrating it to the
        // current `service_tier=fast` launch args.
        if (speedTier !== null) {
            settings.fastMode = speedTier === 'fast';
            settings.ultrafastMode = speedTier === 'ultrafast';
        } else if (sawFastFeature && !settings.ultrafastMode) {
            settings.fastMode = true;
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    parseArgString(value) {
        return parseCliArguments(value);
    }

    normalizeCodexModel(model) {
        return (model || '').trim();
    }

    codexServiceTier(settings) {
        if (settings.ultrafastMode && codexModelSupportsSpeed(settings.model, 'ultrafast')) return 'ultrafast';
        return settings.fastMode && codexModelSupportsSpeed(settings.model, 'fast') ? 'fast' : '';
    }

    codexModelSupportsMaxEffort(model) {
        return codexModelSupportsEffort(model, 'max');
    }

    normalizeCodexEffort(model, effort) {
        return normalizeCodexModelEffort(model, effort);
    }

    renderCodexModelOptions(selectedModel) {
        return renderLlmModelOptions('codex', selectedModel);
    }

    normalizeClaudeModel(model) {
        return normalizeLlmModel('claude', model);
    }

    renderClaudeModelOptions(selectedModel) {
        return renderLlmModelOptions('claude', selectedModel);
    }

    renderCopilotModelOptions(selectedModel) {
        return renderLlmModelOptions('copilot', selectedModel);
    }

    buildCopilotCustomArgs(settings) {
        const s = settings || {};
        const args = [];
        const mode = this.normalizeCopilotMode(s.mode);
        const permissionPreset = this.normalizeCopilotPermissionPreset(s.permissionPreset);

        if (mode) {
            args.push('--mode', mode);
        }

        this.pushStringArg(args, '--model', s.model);

        if (permissionPreset === 'yolo') {
            args.push('--yolo');
        } else if (permissionPreset === 'allow-all-tools') {
            args.push('--allow-all-tools');
        }

        if (s.noAskUser) {
            args.push('--no-ask-user');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    mergeCopilotSettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            if (arg === '--yolo' || arg === '--allow-all') {
                settings.permissionPreset = 'yolo';
                continue;
            }

            if (arg === '--allow-all-tools') {
                settings.permissionPreset = 'allow-all-tools';
                continue;
            }

            if (arg === '--no-ask-user') {
                settings.noAskUser = true;
                continue;
            }

            if (arg === '--plan') {
                settings.mode = 'plan';
                continue;
            }

            if (arg === '--autopilot') {
                settings.mode = 'autopilot';
                continue;
            }

            if (arg.startsWith('--mode=')) {
                settings.mode = this.normalizeCopilotMode(arg.slice('--mode='.length));
                continue;
            }

            if (arg === '--mode' && next) {
                settings.mode = this.normalizeCopilotMode(next);
                i++;
                continue;
            }

            if (arg.startsWith('--model=')) {
                settings.model = arg.slice('--model='.length).trim();
                continue;
            }

            if (arg === '--model' && next) {
                settings.model = next.trim();
                i++;
                continue;
            }

            if (arg.startsWith('--interactive=')) {
                settings.initialMessage ||= arg.slice('--interactive='.length);
                continue;
            }

            if ((arg === '--interactive' || arg === '-i') && next) {
                settings.initialMessage ||= next;
                i++;
                continue;
            }

            additionalArgs.push(arg);
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    normalizeCopilotMode(value) {
        const raw = (value || '').trim().toLowerCase();
        if (['interactive', 'plan', 'autopilot'].includes(raw)) return raw;
        return '';
    }

    normalizeCopilotPermissionPreset(value) {
        const raw = (value || '').trim().toLowerCase();
        if (raw === 'allow-all-tools' || raw === 'yolo') return raw;
        return '';
    }

    renderOpencodeModelOptions(selectedModel) {
        return renderLlmModelOptions('opencode', selectedModel);
    }

    buildOpencodeCustomArgs(settings) {
        const s = settings || {};
        const args = [];

        this.pushStringArg(args, '--model', s.model);
        this.pushStringArg(args, '--agent', s.agent);

        // YOLO Mode for OpenCode: auto-approve permissions not explicitly denied (--auto).
        if (s.yoloMode) {
            args.push('--auto');
        }

        // Run without external plugins (--pure). Useful for isolated/reproducible envs
        // where third-party plugin behavior would otherwise leak in.
        if (s.pureMode) {
            args.push('--pure');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    mergeOpencodeSettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            // YOLO Mode for OpenCode.
            if (arg === '--auto') {
                settings.yoloMode = true;
                continue;
            }

            // Run without external plugins.
            if (arg === '--pure') {
                settings.pureMode = true;
                continue;
            }

            if (arg.startsWith('--model=')) {
                settings.model = arg.slice('--model='.length).trim();
                continue;
            }

            if (arg === '--model' && next) {
                settings.model = next.trim();
                i++;
                continue;
            }

            if (arg.startsWith('--agent=')) {
                settings.agent = arg.slice('--agent='.length).trim();
                continue;
            }

            if (arg === '--agent' && next) {
                settings.agent = next.trim();
                i++;
                continue;
            }

            // Initial message rides on --prompt at launch (see LlmPromptArgvBuilder); preserve
            // it if a user hand-wrote --prompt into the saved args.
            if (arg.startsWith('--prompt=')) {
                settings.initialMessage ||= arg.slice('--prompt='.length);
                continue;
            }

            if (arg === '--prompt' && next) {
                settings.initialMessage ||= next;
                i++;
                continue;
            }

            additionalArgs.push(arg);
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    renderGrokModelOptions(selectedModel) {
        return renderLlmModelOptions('grok', selectedModel);
    }

    normalizeGrokEffort(effort) {
        return (effort || '').trim().toLowerCase();
    }

    renderGrokEffortOptions(selectedEffort) {
        const selected = this.normalizeGrokEffort(selectedEffort);
        // Grok `--effort` / `--reasoning-effort` (live grok 1.0.40, grok-4.6):
        // `use one of: xhigh, high, medium, low`. none/minimal/max are rejected.
        // Unknown saved values still round-trip as `(custom)`. Both pinned models
        // share this list.
        const options = [
            ['', 'Default'],
            ['low', 'Low'],
            ['medium', 'Medium'],
            ['high', 'High'],
            ['xhigh', 'XHigh']
        ];
        const known = new Set(options.map(([value]) => value));
        const rendered = options.map(([value, label]) =>
            `<option value="${this.app.escapeHtml(value)}" ${selected === value ? 'selected' : ''}>${this.app.escapeHtml(label)}</option>`
        );

        if (selected && !known.has(selected)) {
            rendered.push(`<option value="${this.app.escapeHtml(selected)}" selected>${this.app.escapeHtml(selected)} (custom)</option>`);
        }

        return rendered.join('');
    }

    buildGrokCustomArgs(settings) {
        const s = settings || {};
        const args = [];

        this.pushStringArg(args, '-m', (s.model || '').trim());
        this.pushStringArg(args, '--effort', this.normalizeGrokEffort(s.effort));

        if (s.yoloMode) {
            args.push('--yolo');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    mergeGrokSettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            if (arg === '--yolo' || arg === '--always-approve' || arg === '--auto') {
                settings.yoloMode = true;
                continue;
            }

            if (arg === '-m' || arg === '--model') {
                if (next) {
                    settings.model = next.trim();
                    i++;
                }
                continue;
            }

            if (arg.startsWith('-m=')) {
                settings.model = arg.slice('-m='.length).trim();
                continue;
            }

            if (arg.startsWith('--model=')) {
                settings.model = arg.slice('--model='.length).trim();
                continue;
            }

            if (arg.startsWith('--effort=')) {
                settings.effort = this.normalizeGrokEffort(arg.slice('--effort='.length));
                continue;
            }

            if (arg.startsWith('--reasoning-effort=')) {
                settings.effort = this.normalizeGrokEffort(arg.slice('--reasoning-effort='.length));
                continue;
            }

            if ((arg === '--effort' || arg === '--reasoning-effort') && next) {
                settings.effort = this.normalizeGrokEffort(next);
                i++;
                continue;
            }

            if (arg === '--pure' || arg.startsWith('--agent=') || arg === '--agent') {
                if (arg === '--agent' && next) i++;
                continue;
            }

            if (arg.startsWith('--prompt=')) {
                settings.initialMessage ||= arg.slice('--prompt='.length);
                continue;
            }

            if (arg === '--prompt' && next) {
                settings.initialMessage ||= next;
                i++;
                continue;
            }

            additionalArgs.push(arg);
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    mergeClaudeSettingsFromCustomArgs(settings, customArgs) {
        const args = this.parseArgString(customArgs);
        if (args.length === 0) return settings;

        // As for Codex: flags without a control survive an edit as Additional Arguments.
        const additionalArgs = [];

        for (let i = 0; i < args.length; i++) {
            const arg = args[i];
            const next = args[i + 1];

            if (arg === '--model' && next) {
                settings.model = this.normalizeClaudeModel(next);
                i++;
                continue;
            }

            if (arg === '--effort' && next) {
                settings.effort = next;
                i++;
                continue;
            }

            if (arg === '--no-session-persistence') {
                settings.noSessionPersistence = true;
                continue;
            }

            if (arg === '--system-prompt' && next) {
                settings.systemPrompt = next;
                i++;
                continue;
            }

            // YOLO Mode for Claude.
            if (arg === '--dangerously-skip-permissions') {
                settings.dangerouslySkipPermissions = true;
                continue;
            }

            if (arg === '--bare') {
                settings.bare = true;
                continue;
            }

            if (arg === '--debug') {
                settings.debug = true;
                continue;
            }

            additionalArgs.push(arg);
        }

        if (additionalArgs.length > 0) {
            settings.additionalArgs = additionalArgs.map(arg => this.quoteCustomArg(arg)).join(' ');
        }

        return settings;
    }

    buildClaudeCustomArgs(settings) {
        const s = settings || {};
        const args = [];
        const model = this.normalizeClaudeModel(s.model);

        if (model) {
            args.push('--model', model);
        }

        if (s.effort) {
            args.push('--effort', s.effort);
        }

        if (s.noSessionPersistence) {
            args.push('--no-session-persistence');
        }

        this.pushStringArg(args, '--system-prompt', s.systemPrompt);

        // YOLO Mode for Claude: bypass all permission prompts.
        if (s.dangerouslySkipPermissions) {
            args.push('--dangerously-skip-permissions');
        }

        if (s.bare) {
            args.push('--bare');
        }

        if (s.debug) {
            args.push('--debug');
        }

        args.push(...this.parseArgString(s.additionalArgs || ''));

        return args.map(arg => this.quoteCustomArg(arg)).join(' ');
    }

    pushStringArg(args, flag, value) {
        const normalized = this.normalizeCustomArgValue(value);
        if (normalized) {
            args.push(flag, normalized);
        }
    }

    pushListArg(args, flag, value, options = {}) {
        const values = this.splitCustomArgList(value, options);
        if (values.length > 0) {
            args.push(flag, ...values);
        }
    }

    pushRawValue(args, value) {
        const normalized = this.normalizeCustomArgValue(value);
        if (normalized) {
            args.push(normalized);
        }
    }

    splitCustomArgList(value, options = {}) {
        const text = (value || '').trim();
        if (!text) {
            return [];
        }

        if (options.splitWhitespace) {
            return text.split(/\s+/).map(v => this.normalizeCustomArgValue(v)).filter(Boolean);
        }

        return text
            .split(/\r?\n/)
            .map(v => this.normalizeCustomArgValue(v))
            .filter(Boolean);
    }

    normalizeCustomArgValue(value) {
        return (value || '').replace(/\s+/g, ' ').trim();
    }

    quoteCustomArg(value) {
        const text = String(value ?? '');
        if (!text) {
            return '""';
        }

        if (!/[\s"'\\]/.test(text)) {
            return text;
        }

        return `"${text.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"`;
    }

    extractCliSettingsPayload(cli, root = document) {
        const cliLower = (cli || '').toLowerCase();
        // The Initial Message is one shared field under the CLI picker (see
        // renderInitialMessageField); every payload keeps its historical key — `prompt` for
        // Codex, `initialMessage` elsewhere — so the settings PUT endpoints stay untouched.
        const initialMessage = environmentField(root, 'env-initial-message')?.value ?? '';
        if (cliLower === 'antigravity') {
            return {
                initialMessage,
                model: environmentField(root, 'antigravity-model').value,
                sandboxEnabled: environmentField(root, 'antigravity-sandbox').checked,
                yoloMode: environmentField(root, 'antigravity-yolo').checked,
                additionalArgs: environmentField(root, 'antigravity-additional-args').value
            };
        }
        if (cliLower === 'codex') {
            const model = this.normalizeCodexModel(environmentField(root, 'codex-model').value);
            return {
                yolo: environmentField(root, 'codex-yolo').checked,
                noAltScreen: environmentField(root, 'codex-no-alt-screen').checked,
                prompt: initialMessage,
                model,
                effort: this.normalizeCodexEffort(model, environmentField(root, 'codex-effort').value),
                fastMode: codexModelSupportsSpeed(model, 'fast') && environmentField(root, 'codex-speed').value === 'fast',
                ultrafastMode: codexModelSupportsSpeed(model, 'ultrafast')
                    && environmentField(root, 'codex-speed').value === 'ultrafast',
                additionalArgs: environmentField(root, 'codex-additional-args')?.value ?? ''
            };
        }
        if (cliLower === 'claude') {
            return {
                model: this.normalizeClaudeModel(environmentField(root, 'claude-model').value),
                effort: environmentField(root, 'claude-effort').value,
                fastMode: environmentField(root, 'claude-fast-mode').checked,
                initialMessage,
                noSessionPersistence: environmentField(root, 'claude-no-session-persistence').checked,
                systemPrompt: environmentField(root, 'claude-system-prompt').value,
                dangerouslySkipPermissions: environmentField(root, 'claude-dangerously-skip-permissions').checked,
                bare: environmentField(root, 'claude-bare').checked,
                debug: environmentField(root, 'claude-debug').checked,
                additionalArgs: environmentField(root, 'claude-additional-args')?.value ?? ''
            };
        }
        if (cliLower === 'copilot') {
            return {
                initialMessage,
                mode: this.normalizeCopilotMode(environmentField(root, 'copilot-mode').value),
                model: environmentField(root, 'copilot-model').value.trim(),
                permissionPreset: this.normalizeCopilotPermissionPreset(environmentField(root, 'copilot-permission-preset').value),
                noAskUser: environmentField(root, 'copilot-no-ask-user').checked,
                additionalArgs: environmentField(root, 'copilot-additional-args').value
            };
        }
        if (this.isNativeGrokCli(cliLower)) {
            return {
                initialMessage,
                model: (environmentField(root, 'grok-model')?.value || '').trim(),
                effort: this.normalizeGrokEffort(environmentField(root, 'grok-effort').value),
                yoloMode: environmentField(root, 'grok-yolo').checked,
                additionalArgs: environmentField(root, 'grok-additional-args').value
            };
        }
        if (this.isOpencodeBackedCli(cliLower)) {
            return {
                initialMessage,
                model: environmentField(root, 'opencode-model').value.trim(),
                agent: environmentField(root, 'opencode-agent').value.trim(),
                yoloMode: environmentField(root, 'opencode-yolo').checked,
                pureMode: environmentField(root, 'opencode-pure')?.checked ?? false,
                additionalArgs: environmentField(root, 'opencode-additional-args').value
            };
        }
        return null;
    }

    buildCliSettingsHtml(cli, settings) {
        const s = settings || {};
        const cliLower = (cli || '').toLowerCase();

        if (cliLower === 'antigravity') {
            const antigravityYoloMode = Boolean(s.yoloMode);
            const antigravityAdditionalArgs = this.app.escapeHtml(s.additionalArgs || '');
            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">Antigravity CLI Settings</h6>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    <select class="form-select" id="antigravity-model">
                        ${this.renderAntigravityModelOptions(s.model)}
                    </select>
                    <small class="form-text text-muted">Passed as <code>--model</code> when launching agy (names from <code>agy models</code>)</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="antigravity-sandbox" ${s.sandboxEnabled ? 'checked' : ''}>
                        <label class="form-check-label" for="antigravity-sandbox">Sandbox Mode</label>
                    </div>
                    <small class="form-text text-muted">Launches with <code>--sandbox</code> to run with terminal restrictions enabled</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="antigravity-yolo" ${antigravityYoloMode ? 'checked' : ''}>
                        <label class="form-check-label" for="antigravity-yolo">YOLO Mode</label>
                    </div>
                    <small class="form-text text-muted text-warning">Launches with <code>--dangerously-skip-permissions</code>, auto-approving every tool permission request</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Additional Arguments</label>
                    <input type="text" class="form-control" id="antigravity-additional-args" value="${antigravityAdditionalArgs}" placeholder="Optional extra agy flags (e.g. --add-dir ...)">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        if (cliLower === 'codex') {
            const codexModel = this.normalizeCodexModel(s.model);
            const codexEffort = this.normalizeCodexEffort(codexModel, s.effort);
            const codexMaxEffortDisabled = !this.codexModelSupportsMaxEffort(codexModel);
            const codexSpeed = this.codexServiceTier(s);
            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">Codex CLI Settings</h6>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    <select class="form-select" id="codex-model">
                        ${this.renderCodexModelOptions(codexModel)}
                    </select>
                    <small class="form-text text-muted">Passed as <code>--model</code> when launching Codex</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Effort</label>
                    <select class="form-select" id="codex-effort">
                        <option value="" ${codexEffort === '' ? 'selected' : ''}>Default</option>
                        <option value="minimal" ${codexEffort === 'minimal' ? 'selected' : ''} ${codexModelSupportsEffort(codexModel, 'minimal') ? '' : 'disabled'}>Minimal</option>
                        <option value="low" ${codexEffort === 'low' ? 'selected' : ''}>Low</option>
                        <option value="medium" ${codexEffort === 'medium' ? 'selected' : ''}>Medium</option>
                        <option value="high" ${codexEffort === 'high' ? 'selected' : ''}>High</option>
                        <option value="xhigh" ${codexEffort === 'xhigh' ? 'selected' : ''}>XHigh</option>
                        <option value="max" ${codexEffort === 'max' ? 'selected' : ''} ${codexMaxEffortDisabled ? 'disabled' : ''}>Max</option>
                        <option value="ultra" ${codexEffort === 'ultra' ? 'selected' : ''} ${codexModelSupportsEffort(codexModel, 'ultra') ? '' : 'disabled'}>Ultra</option>
                        ${this.renderCustomEffortOption(codexEffort, ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra'])}
                    </select>
                    <small class="form-text text-muted">Passed as <code>-c model_reasoning_effort=&lt;level&gt;</code></small>
                </div>
                <div class="mb-3">
                    <label class="form-label" for="codex-speed">Speed</label>
                    <select class="form-select" id="codex-speed" aria-describedby="codex-speed-help">
                        <option value="" ${codexSpeed === '' ? 'selected' : ''}>Default</option>
                        <option value="fast" ${codexSpeed === 'fast' ? 'selected' : ''} ${codexModelSupportsSpeed(codexModel, 'fast') ? '' : 'disabled'}>Fast (/fast)</option>
                        <option value="ultrafast" ${codexSpeed === 'ultrafast' ? 'selected' : ''} ${codexModelSupportsSpeed(codexModel, 'ultrafast') ? '' : 'disabled'}>Ultrafast (/ultrafast)</option>
                    </select>
                    <small id="codex-speed-help" class="form-text text-muted">Faster modes use more of your usage allowance. Ultrafast requires a supported model and an eligible account.</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="codex-yolo" ${s.yolo ? 'checked' : ''}>
                        <label class="form-check-label" for="codex-yolo">YOLO Mode</label>
                    </div>
                    <small class="form-text text-muted text-warning">Launches with <code>--dangerously-bypass-approvals-and-sandbox</code>, running commands without approvals or sandboxing</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="codex-no-alt-screen" ${s.noAltScreen ? 'checked' : ''}>
                        <label class="form-check-label" for="codex-no-alt-screen">No Alternate Screen</label>
                    </div>
                    <small class="form-text text-muted">Disable alternate screen mode for the TUI</small>
                </div>
                <div class="mb-3">
                    <label class="form-label" for="codex-additional-args">Additional Arguments</label>
                    <input type="text" class="form-control" id="codex-additional-args" value="${this.app.escapeHtml(s.additionalArgs || '')}" placeholder="Optional extra Codex flags (e.g. --sandbox read-only)">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        if (cliLower === 'copilot') {
            const mode = this.normalizeCopilotMode(s.mode);
            const permissionPreset = this.normalizeCopilotPermissionPreset(s.permissionPreset);
            const model = s.model || '';
            const additionalArgs = this.app.escapeHtml(s.additionalArgs || '');

            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">Copilot CLI Settings</h6>
                <div class="mb-3">
                    <label class="form-label">Mode</label>
                    <select class="form-select" id="copilot-mode">
                        <option value="" ${mode === '' ? 'selected' : ''}>Default</option>
                        <option value="interactive" ${mode === 'interactive' ? 'selected' : ''}>Interactive</option>
                        <option value="plan" ${mode === 'plan' ? 'selected' : ''}>Plan</option>
                        <option value="autopilot" ${mode === 'autopilot' ? 'selected' : ''}>Autopilot</option>
                    </select>
                    <small class="form-text text-muted">Passed as <code>--mode</code> when launching Copilot</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    <select class="form-select" id="copilot-model">
                        ${this.renderCopilotModelOptions(model)}
                    </select>
                    <small class="form-text text-muted">Passed as <code>--model</code>; leave blank to use Copilot's default</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Permissions</label>
                    <select class="form-select" id="copilot-permission-preset">
                        <option value="" ${permissionPreset === '' ? 'selected' : ''}>Default prompts</option>
                        <option value="allow-all-tools" ${permissionPreset === 'allow-all-tools' ? 'selected' : ''}>Auto-approve tools</option>
                        <option value="yolo" ${permissionPreset === 'yolo' ? 'selected' : ''}>YOLO: all permissions</option>
                    </select>
                    <small class="form-text text-muted">Uses <code>--allow-all-tools</code> or <code>--yolo</code>; YOLO is equivalent to allowing all permissions</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="copilot-no-ask-user" ${s.noAskUser ? 'checked' : ''}>
                        <label class="form-check-label" for="copilot-no-ask-user">Don't Ask User</label>
                    </div>
                    <small class="form-text text-muted">Disables Copilot's <code>ask_user</code> tool with <code>--no-ask-user</code></small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Additional Arguments</label>
                    <input type="text" class="form-control" id="copilot-additional-args" value="${additionalArgs}" placeholder="Optional extra Copilot flags">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        if (this.isNativeGrokCli(cliLower)) {
            const additionalArgs = this.app.escapeHtml(s.additionalArgs || '');
            const effort = this.normalizeGrokEffort(s.effort);
            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">Grok CLI Settings</h6>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    <select class="form-select" id="grok-model">
                        ${this.renderGrokModelOptions(s.model || '')}
                    </select>
                    <small class="form-text text-muted">Passed as <code>-m</code>. Leave blank for Grok's default. OpenCode still offers <code>xai/grok-4.6</code> in its own model list.</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Effort</label>
                    <select class="form-select" id="grok-effort">
                        ${this.renderGrokEffortOptions(effort)}
                    </select>
                    <small class="form-text text-muted">Passed as <code>--effort</code> (alias of <code>--reasoning-effort</code>). This is the TUI thinking level (<code>/effort</code>); leave blank for Grok's default.</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="grok-yolo" ${s.yoloMode ? 'checked' : ''}>
                        <label class="form-check-label" for="grok-yolo">YOLO Mode</label>
                    </div>
                    <small class="form-text text-muted text-warning">Launches with <code>--yolo</code>, auto-approving tool executions</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Additional Arguments</label>
                    <input type="text" class="form-control" id="grok-additional-args" value="${additionalArgs}" placeholder="Optional extra grok flags">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        if (this.isOpencodeBackedCli(cliLower)) {
            const pinnedModel = this.pinnedModelForCli(cliLower);
            // For OpenCode-backed pseudo-CLIs the model is pinned — show a read-only
            // display of the pinned provider/model instead of the editable dropdown, so
            // users can't accidentally switch the env to a different model.
            const model = pinnedModel || (s.model || '');
            const modelField = pinnedModel
                ? `<input type="text" class="form-control" id="opencode-model" value="${this.app.escapeHtml(pinnedModel)}" disabled>
                   <small class="form-text text-muted">Pinned to <code>${this.app.escapeHtml(pinnedModel)}</code> — this env always launches with this model. Use a plain OpenCode env for other models.</small>`
                : `<select class="form-select" id="opencode-model">
                       ${this.renderOpencodeModelOptions(model)}
                   </select>
                   <small class="form-text text-muted">Passed as <code>--model provider/model</code>; leave blank for OpenCode's default</small>`;
            const headerLabel = `${this.cliDisplayName(cliLower)} CLI Settings`;
            const agent = this.app.escapeHtml(s.agent || '');
            const additionalArgs = this.app.escapeHtml(s.additionalArgs || '');

            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">${headerLabel}</h6>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    ${modelField}
                </div>
                <div class="mb-3">
                    <label class="form-label">Agent</label>
                    <input type="text" class="form-control" id="opencode-agent" value="${agent}" placeholder="Optional, e.g. build, plan, or a custom agent">
                    <small class="form-text text-muted">Passed as <code>--agent</code> when launching OpenCode</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="opencode-yolo" ${s.yoloMode ? 'checked' : ''}>
                        <label class="form-check-label" for="opencode-yolo">YOLO Mode</label>
                    </div>
                    <small class="form-text text-muted text-warning">Launches with <code>--auto</code>, auto-approving permissions not explicitly denied</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="opencode-pure" ${s.pureMode ? 'checked' : ''}>
                        <label class="form-check-label" for="opencode-pure">Run Without Plugins</label>
                    </div>
                    <small class="form-text text-muted">Launches with <code>--pure</code>, skipping external plugins for a clean/reproducible environment</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Additional Arguments</label>
                    <input type="text" class="form-control" id="opencode-additional-args" value="${additionalArgs}" placeholder="Optional extra opencode flags">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        if (cliLower === 'claude') {
            const effort = s.effort || '';
            const claudeModel = this.normalizeClaudeModel(s.model);
            const systemPrompt = this.app.escapeHtml(s.systemPrompt || '');

            return `
                <hr class="my-4">
                <h6 class="text-muted mb-3">Claude CLI Settings</h6>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="claude-dangerously-skip-permissions" ${s.dangerouslySkipPermissions ? 'checked' : ''}>
                        <label class="form-check-label" for="claude-dangerously-skip-permissions">YOLO Mode</label>
                    </div>
                    <small class="form-text text-muted text-warning">Launches with <code>--dangerously-skip-permissions</code>, bypassing all permission prompts</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Model</label>
                    <select class="form-select" id="claude-model">
                        ${this.renderClaudeModelOptions(claudeModel)}
                    </select>
                    <small class="form-text text-muted">Passed as <code>--model</code> when launching Claude</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">Effort</label>
                    <select class="form-select" id="claude-effort">
                        <option value="" ${effort === '' ? 'selected' : ''}>Default</option>
                        <option value="low" ${effort === 'low' ? 'selected' : ''}>Low</option>
                        <option value="medium" ${effort === 'medium' ? 'selected' : ''}>Medium</option>
                        <option value="high" ${effort === 'high' ? 'selected' : ''}>High</option>
                        <option value="xhigh" ${effort === 'xhigh' ? 'selected' : ''}>XHigh</option>
                        <option value="max" ${effort === 'max' ? 'selected' : ''}>Max</option>
                        ${this.renderCustomEffortOption(effort, ['low', 'medium', 'high', 'xhigh', 'max'])}
                    </select>
                    <small class="form-text text-muted">Sets the effort level for this session</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="claude-fast-mode" ${s.fastMode ? 'checked' : ''}>
                        <label class="form-check-label" for="claude-fast-mode">Fast Mode</label>
                    </div>
                    <small class="form-text text-muted">Sets <code>fastMode</code> in settings.json (same as <code>/fast</code>). Opus-only — Claude switches to Opus when on. Research preview; billed via usage credits.</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="claude-no-session-persistence" ${s.noSessionPersistence ? 'checked' : ''}>
                        <label class="form-check-label" for="claude-no-session-persistence">No Session Persistence</label>
                    </div>
                    <small class="form-text text-muted">Do not save sessions to disk for print-mode runs</small>
                </div>
                <div class="mb-3">
                    <label class="form-label">System Prompt</label>
                    <textarea class="form-control" id="claude-system-prompt" rows="3" placeholder="Replace the entire system prompt">${systemPrompt}</textarea>
                    <small class="form-text text-muted">Passed as --system-prompt when launching Claude</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="claude-bare" ${s.bare ? 'checked' : ''}>
                        <label class="form-check-label" for="claude-bare">Bare Mode</label>
                    </div>
                    <small class="form-text text-muted">Skip discovery of hooks, skills, plugins, MCP servers, memory, and CLAUDE.md</small>
                </div>
                <div class="mb-3">
                    <div class="form-check form-switch">
                        <input class="form-check-input" type="checkbox" id="claude-debug" ${s.debug ? 'checked' : ''}>
                        <label class="form-check-label" for="claude-debug">Debug Mode</label>
                    </div>
                    <small class="form-text text-muted">Enable --debug for this launch</small>
                </div>
                <div class="mb-3">
                    <label class="form-label" for="claude-additional-args">Additional Arguments</label>
                    <input type="text" class="form-control" id="claude-additional-args" value="${this.app.escapeHtml(s.additionalArgs || '')}" placeholder="Optional extra Claude flags (e.g. --permission-mode plan)">
                    <small class="form-text text-muted">Preserves advanced flags not covered above</small>
                </div>
            `;
        }

        return '';
    }

    // A saved effort the select does not list stays selected rather than silently becoming Default.
    renderCustomEffortOption(effort, known) {
        if (!effort || known.includes(effort)) return '';
        const value = this.app.escapeHtml(effort);
        return `<option value="${value}" selected>${value} (custom)</option>`;
    }

    // The display names the Initial Message wording uses — matching the product's own voice
    // (the Antigravity CLI is spoken of as "agy", GLM 5.2 / GLM 5.3 / GLM 5.4 / DeepSeek V4 Pro / Kimi K3
    // are not called OpenCode).
    cliDisplayName(cli) {
        const cliLower = (cli || '').toLowerCase();
        if (cliLower === 'claude') return 'Claude';
        if (cliLower === 'codex') return 'Codex';
        if (cliLower === 'copilot') return 'Copilot';
        if (cliLower === 'antigravity') return 'agy';
        if (cliLower === 'glm-5.2') return 'GLM 5.2';
        if (cliLower === 'glm-5.3') return 'GLM 5.3';
        if (cliLower === 'glm-5.4') return 'GLM 5.4';
        if (cliLower === 'deepseek-v4-pro') return 'DeepSeek V4 Pro';
        if (cliLower === 'kimi-k3') return 'Kimi K3';
        if (cliLower === 'grok' || cliLower === 'grok-4.6') return 'Grok';
        if (cliLower === 'opencode') return 'OpenCode';
        return 'the CLI';
    }

    initialMessagePlaceholder(cli) {
        return `Optional. Sent to ${this.cliDisplayName(cli)} as soon as the session starts.`;
    }

    /**
     * The one shared Initial Message block, rendered directly under the CLI picker for every
     * CLI (it backs the single Environments.CustomPrompt column). `escapedValue` is already
     * HTML-escaped by the caller.
     */
    renderInitialMessageField(cli, escapedValue) {
        const cliName = this.app.escapeHtml(this.cliDisplayName(cli));
        return `
                <div class="mb-3">
                    <div class="env-initial-message-head">
                        <label class="form-label" for="env-initial-message">Initial Message</label>
                        <button type="button" class="btn btn-sm btn-outline-secondary" data-insert-step-output aria-haspopup="menu">
                            Insert step output
                        </button>
                    </div>
                    <textarea class="form-control" id="env-initial-message" rows="6" maxlength="6000"
                              placeholder="${this.app.escapeHtml(this.initialMessagePlaceholder(cli))}">${escapedValue}</textarea>
                    <div class="env-initial-message-refs text-muted small d-none" data-initial-message-refs></div>
                    <div class="env-message-help">
                        <p>Sent to <span data-initial-message-cli>${cliName}</span> when the session starts. Click a variable to insert it at the cursor.</p>
                        <div class="env-prompt-variables" role="group" aria-label="Insert a prompt variable">
                            ${[
                                ['{{name}}', 'Ask for a value at launch'],
                                ['{{name default="…"}}', 'Ask for a value with a prefilled answer'],
                                ['{{datetime}}', 'Current date and time'], ['{{date}}', 'Current date'],
                                ['{{time}}', 'Current time'], ['{{git_branch}}', 'Current Git branch'],
                                ['{{env_name}}', 'Saved configuration name'],
                                ['{{worktree}}', 'Create a Git worktree and start here; removed after 7 days'],
                                ['{{board_card}}', 'Triggering Board card number; empty for other launches']
                            ].map(([token, hint]) => `<button type="button" class="env-prompt-variable" data-prompt-variable="${this.app.escapeHtml(token)}" title="${hint}" aria-label="Insert ${this.app.escapeHtml(token)}: ${hint}"><code>${this.app.escapeHtml(token)}</code></button>`).join('')}
                        </div>
                        <p>Name variables ask for a value at launch; a default pre-fills it. Other values fill in automatically. The Board card number is available for Board lane Automations (empty for other launches).</p>
                        <p><code>{{worktree}}</code> creates a new checkout from HEAD in your home folder and starts the agent there. Optional: <code>{{worktree path="../my-task" delete_after_days=14}}</code>. Paths must be new directories outside the source checkout. Retention defaults to 7 days; use 7 or more, or <code>never</code>. Expired worktrees are removed, including uncommitted files, while VibeRails is open; active sessions postpone removal. Git branches are kept.</p>
                    </div>
                </div>`;
    }

    /**
     * Wires the shared Initial Message field: the referenced-steps caption (refreshed on typing)
     * and the "Insert step output" picker. `getSteps` is a closure over the form's live step list
     * (editedSteps ?? initialSteps) so steps added in the editor are insertable before saving.
     * Returns the caption refresher so the steps editor's onSave can re-run it.
     */
    bindInitialMessageField(getSteps, root = document) {
        const textarea = environmentField(root, 'env-initial-message');
        if (!textarea) return () => { };

        const refresh = () => this.updateInitialMessageStepRefs(textarea.value, getSteps(), root);
        textarea.addEventListener('input', refresh);
        root.querySelectorAll('[data-prompt-variable]').forEach(button => {
            button.addEventListener('click', () => {
                const token = button.dataset.promptVariable;
                const start = textarea.selectionStart ?? textarea.value.length;
                const end = textarea.selectionEnd ?? start;
                if (textarea.maxLength > 0 && textarea.value.length - (end - start) + token.length > textarea.maxLength) return;
                textarea.setRangeText(token, start, end, 'end');
                textarea.focus({ preventScroll: true });
                textarea.dispatchEvent(new Event('input', { bubbles: true }));
            });
        });
        refresh();

        root.querySelector('[data-insert-step-output]')?.addEventListener('click', event => {
            this.toggleStepOutputMenu(event.currentTarget, textarea, getSteps, refresh);
        });

        return refresh;
    }

    /** "Uses step output: Run Tests" under the textarea, with a warning for dangling references. */
    updateInitialMessageStepRefs(value, steps, root = document) {
        const refs = root.querySelector('[data-initial-message-refs]');
        if (!refs) return;

        const tokens = [...String(value ?? '').matchAll(/\{\{\s*step\s*:\s*([0-9a-fA-F-]+)\s*\}\}/gi)];
        if (tokens.length === 0) {
            refs.classList.add('d-none');
            refs.innerHTML = '';
            return;
        }

        const list = Array.isArray(steps) ? steps : [];
        const names = [];
        let missing = 0;
        const seen = new Set();
        for (const match of tokens) {
            const id = match[1].toLowerCase();
            if (seen.has(id)) continue;
            seen.add(id);
            const step = list.find(candidate => String(candidate?.id ?? '').toLowerCase() === id);
            if (step) names.push(this.app.escapeHtml(stepDisplayName(step)));
            else missing++;
        }

        const parts = [];
        if (names.length > 0) parts.push(`Uses step output: <strong>${names.join('</strong>, <strong>')}</strong>`);
        if (missing > 0) parts.push(`<span class="text-warning">references ${missing === 1 ? 'a deleted step' : `${missing} deleted steps`}</span>`);
        refs.innerHTML = parts.join(' · ');
        refs.classList.remove('d-none');
    }

    /**
     * A small menu under the "Insert step output" button listing the form's current steps by
     * name; picking one inserts {{step:<id>}} at the cursor. Plain DOM rather than a Bootstrap
     * dropdown so it works inside the modal without extra plumbing.
     */
    toggleStepOutputMenu(button, textarea, getSteps, onInserted) {
        const existing = document.querySelector('.env-step-output-menu');
        if (existing) {
            // Close through the menu's own close() so the two capture-phase document
            // listeners registered on open are removed; a bare .remove() leaked them
            // (and their closures) on every toggle-closed.
            if (typeof existing._vbCloseMenu === 'function') {
                existing._vbCloseMenu();
            } else {
                existing.remove();
            }
            return;
        }

        const steps = (getSteps() || []).filter(step => step?.id);
        const menu = document.createElement('div');
        menu.className = 'env-step-output-menu';
        menu.setAttribute('role', 'menu');
        menu.innerHTML = steps.length === 0
            ? '<div class="env-step-output-empty text-muted small">No steps yet — add one with the Steps button below, then insert its output here.</div>'
            : steps.map(step => `
                <button type="button" class="env-step-output-item" role="menuitem"
                        data-step-id="${this.app.escapeHtml(step.id)}">${this.app.escapeHtml(stepDisplayName(step))}</button>`).join('');
        button.closest('.env-initial-message-head')?.appendChild(menu);

        const close = () => {
            menu.remove();
            document.removeEventListener('click', onDocClick, true);
            document.removeEventListener('keydown', onKeydown, true);
        };
        menu._vbCloseMenu = close;
        const onDocClick = event => {
            if (!menu.contains(event.target) && !button.contains(event.target)) close();
        };
        const onKeydown = event => {
            if (event.key !== 'Escape') return;
            // Swallowed so Escape closes the menu, not the whole environment modal.
            event.stopPropagation();
            close();
            button.focus();
        };
        document.addEventListener('click', onDocClick, true);
        document.addEventListener('keydown', onKeydown, true);

        menu.addEventListener('click', event => {
            const item = event.target.closest('[data-step-id]');
            if (!item) return;
            const token = `{{step:${item.dataset.stepId}}}`;
            const start = textarea.selectionStart ?? textarea.value.length;
            const end = textarea.selectionEnd ?? start;
            textarea.setRangeText(token, start, end, 'end');
            textarea.focus();
            close();
            onInserted();
        });
    }

    async removeEnvironment(name, { onChanged = null, noun = 'quick launch' } = {}) {
        // Steps cascade with the environment row, so say so rather than letting a configured
        // setup chain disappear silently behind a generic "delete this profile".
        const stepCount = (this.app.data.environments.find(env => env.name === name)?.steps || []).length;
        const stepNote = stepCount === 0
            ? ''
            : ` and its ${stepCount} step${stepCount === 1 ? '' : 's'}`;
        const nounTitle = noun.charAt(0).toUpperCase() + noun.slice(1);

        this.app.showModal(`Delete ${noun}`, `
            <div class="text-center py-3">
                <div class="mb-3 text-danger">
                    <svg xmlns="http://www.w3.org/2000/svg" width="48" height="48" fill="currentColor" viewBox="0 0 16 16">
                        <path d="M11 1.5v1h3.5a.5.5 0 0 1 0 1h-.538l-.853 10.66A2 2 0 0 1 11.115 16h-6.23a2 2 0 0 1-1.994-1.84L2.038 3.5H1.5a.5.5 0 0 1 0-1H5v-1A1.5 1.5 0 0 1 6.5 0h3A1.5 1.5 0 0 1 11 1.5m-5 0v1h4v-1a.5.5 0 0 0-.5-.5h-3a.5.5 0 0 0-.5.5M4.5 5.029l.5 8.5a.5.5 0 1 0 .998-.06l-.5-8.5a.5.5 0 1 0-.998.06m6.53-.06a.5.5 0 0 0-.515.479l-.5 8.5a.5.5 0 1 0 .998.06l.5-8.5a.5.5 0 0 0-.484-.539M8 5.5a.5.5 0 0 0-.5.5v8.5a.5.5 0 0 0 1 0V6a.5.5 0 0 0-.5-.5"/>
                    </svg>
                </div>
                <h5>Delete ${this.app.escapeHtml(noun)} "${this.app.escapeHtml(name)}"?</h5>
                <p class="text-muted small px-4">Its saved CLI settings${stepNote} are removed. Terminals already running are not affected. This cannot be undone.</p>
            </div>
            <div class="d-flex gap-2 justify-content-end">
                <button type="button" class="btn btn-secondary" data-action="close-modal">Cancel</button>
                <button type="button" class="btn btn-danger" id="confirm-delete-btn">Delete ${this.app.escapeHtml(noun)}</button>
            </div>
        `);

        // Wait for user confirmation
        document.getElementById('confirm-delete-btn').onclick = async () => {
            this.app.closeModal();
            try {
                await this.app.apiCall(`/api/v1/environments/${encodeURIComponent(name)}`, 'DELETE');
                await this.refreshEnvironments();
                if (onChanged) await onChanged();
            } catch (error) {
                // The server refuses while an Automation still uses it; say so in its words.
                this.app.showError(`${nounTitle} not deleted: ${error.message}`);
            }
        };
    }

    launchEnvironment(name, cli) {
        if (this.app.data.isInGit) {
            // In git repo - launch in current working directory
            this.doLaunchEnvironment(name, cli, this.app.data.configs.launchDirectory);
        } else {
            // Not in git - prompt user for directory
            this.showDirectorySelectModal(name, cli);
        }
    }

    showDirectorySelectModal(envName, cli) {
        this.app.showModal(`Launch ${envName}`, `
            <form id="launch-env-form">
                <div class="mb-3">
                    <label class="form-label">Working Directory</label>
                    <input type="text" class="form-control" id="launch-directory" required placeholder="Enter the project directory path">
                    <small class="form-text text-muted">The directory where the CLI will be launched</small>
                </div>
                <button type="submit" class="btn btn-success">Launch</button>
            </form>
        `);

        document.getElementById('launch-env-form').addEventListener('submit', async (e) => {
            e.preventDefault();
            const directory = document.getElementById('launch-directory').value;
            if (directory) {
                this.app.closeModal();
                await this.doLaunchEnvironment(envName, cli, directory);
            }
        });
    }

    async doLaunchEnvironment(envName, cli, workingDirectory) {
        try {
            const requestBody = {
                workingDirectory: workingDirectory,
                environmentName: envName,
                args: []
            };

            const response = await this.app.apiCall(`/api/v1/cli/launch/${cli.toLowerCase()}`, 'POST', requestBody);

            if (response.success) {
                this.app.showToast('Opened in a separate window', `${envName} is running.`, 'success');
            } else {
                this.app.showToast('Could not open', response.message, 'error');
            }
        } catch (error) {
            this.app.showError(`Could not open ${envName}: ${error.message}`);
        }
    }

    setEnvironments(environments = []) {
        this.app.data.environments = (environments || []).map(env => ({
            id: env.id,
            name: env.name,
            cli: env.cli,
            customArgs: env.customArgs,
            customPrompt: env.customPrompt,
            defaultPrompt: env.defaultPrompt,
            hidden: Boolean(env.hidden),
            automationWorker: Boolean(env.automationWorker),
            purpose: env.purpose || 'work',
            reviewerRouting: env.reviewerRouting || null,
            // null = saved before project scoping (the server lists it in every project); only
            // carried when the API sends it, so an older backend changes nothing.
            ...(env.projectPath !== undefined ? { projectPath: env.projectPath } : {}),
            // Workspace mode is set the moment the environment is created, but the clone is
            // only made on first launch — so a mode of 1/2 with a null sandbox id is the
            // normal "configured, not provisioned yet" state, not an error.
            workspaceMode: Number(env.workspaceMode) || WORKSPACE_MODE.PROJECT,
            workspaceSandboxId: env.workspaceSandboxId ?? null,
            workspacePath: env.workspacePath || null,
            workspaceBranch: env.workspaceBranch || null,
            // Normalized here so the edit form and the delete confirm both read the same shape,
            // whether the row came from the list endpoint or a single-environment fetch.
            steps: normalizeSteps(env.steps),
            lastUsed: env.lastUsed || this.app.formatRelativeTime(env.lastUsedUTC)
        }));
        return this.app.data.environments;
    }

    async refreshEnvironments() {
        try {
            const response = await this.app.apiCall('/api/v1/environments', 'GET');
            this.setEnvironments(response.environments || []);
            await this.app.llmPickerController.refreshFromEnvironments(response.environments || []);
            // The Agents page keeps its own copy for its cards and editor; keep it in step so a
            // setup saved from any other surface shows up there without a reload.
            await this.app.jobController?.environmentChanged?.();
        } catch (error) {
            console.error('Failed to refresh environments:', error);
            // Keep the last known-good profiles. Clearing them after a successful edit can make
            // a Jobs draft silently reopen on the base CLI and drop its environment reference if
            // the user saves before the next refresh succeeds.
        }
    }

    async launchInWebUI(envId, envName, cli) {
        this.app.showToast('Terminal',
            `Opening ${envName} (${cli})…`,
            'info');
        return this.app.terminalController.launchInFocus({
            cli,
            environmentName: envName,
            title: envName,
            tabLabel: envName,
            forceNewTab: true
        }, { preselectedEnvId: envId });
    }
}

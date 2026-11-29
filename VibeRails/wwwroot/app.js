// ============================================ 
// VibeControl Application
// Single Page Application for Agent Management
// ============================================ 

import { AgentController } from './js/modules/agent-controller.js';
import { DashboardController } from './js/modules/dashboard-controller.js';
import { SessionController } from './js/modules/session-controller.js';
import { ConfigController } from './js/modules/config-controller.js';
import { RuleController } from './js/modules/rule-controller.js';
import { CliLauncher } from './js/modules/cli-launcher.js';
import { TerminalController } from './js/modules/terminal-multitab.js';
import { SettingsController } from './js/modules/settings-controller.js';
import { SetupAlert } from './js/modules/setup-panel.js';
import { RemoteAccountLinkPanel } from './js/modules/remote-account-link.js';
import { AccountNavMenu, accountSummary } from './js/modules/account-nav.js';
import { readEntitlements, unknownEntitlements, updateProBadges } from './js/modules/pro-upgrade.js';
import { McpController } from './js/modules/mcp-controller.js';
import { ReviewInboxController } from './js/modules/review-inbox-controller.js';
import { AiAgentsController } from './js/modules/ai-agents-controller.js';
import { PythonScriptWorkbench } from './js/modules/python-script-workbench.js';
import { BoardController } from './js/modules/board-controller.js';
import { LlmPickerController } from './js/modules/llm-picker-controller.js';
import { LaunchMenu as AutomationNavLauncher } from './js/modules/launch-menu.js';
import { AppEventClient } from './js/modules/app-event-client.js';
import { TerminalTokenCompressionMeter, getTokenSaverEnabledSources } from './js/modules/terminal-token-compression.js';
import { openFileExplorer } from './js/modules/file-explorer.js';
import { setupVSCodeScriptImport } from './js/modules/vscode-script-import.js';
import { setupVSCodeLauncherBridge } from './js/modules/vscode-launcher-bridge.js';
import { setupVSCodeReviewBridge } from './js/modules/vscode-review-bridge.js';
import { UiVisibility } from './js/modules/ui-visibility.js';
import { setBoardSpellingEnabled } from './js/modules/board-spelling.js';
import { showAppToast } from './js/modules/toast-service.js';
import { getLlmName, getProjectNameFromPath, formatRelativeTime, getCliBrand, escapeHtml } from './js/modules/utils.js';

export class VibeControlApp {
    constructor() {
        // Install before any controller mounts or the dashboard posts its ready signal.
        this.uiVisibility = new UiVisibility();
        this.currentView = 'terminal-focus';
        this.navigationStack = ['terminal-focus'];
        this.appSettings = this._normalizeAppSettings();
        this.data = {
            agents: [],
            environments: [],
            availableRulesWithDescriptions: [],
            isInGit: false,
            configs: null,
            projectDisplayName: null
        };
        this.llmPickerController = new LlmPickerController(this);
        this.hostUnreachableToastShown = false;
        this.brandClickTimestamps = [];
        
        // Initialize Controllers
        this.agentController = new AgentController(this);
        this.dashboardController = new DashboardController(this);
        this.sessionController = new SessionController(this);
        this.configController = new ConfigController(this);
        this.ruleController = new RuleController(this);
        this.cliLauncher = new CliLauncher(this);
        this.terminalController = new TerminalController(this);
        this.settingsController = new SettingsController(this);
        this.setupAlert = new SetupAlert(this);
        this.mcpController = new McpController(this);
        this.reviewInboxController = new ReviewInboxController(this);
        this.aiAgentsController = new AiAgentsController(this);
        this.jobController = this.aiAgentsController;
        this.pythonScriptWorkbench = new PythonScriptWorkbench(this);
        this.boardController = new BoardController(this);
        this.automationNavLauncher = new AutomationNavLauncher(this);
        this.accountNav = new AccountNavMenu(this);
        // Which hosted Pro features this account may use. "unknown" until read, which locks nothing.
        this.entitlements = unknownEntitlements();
        this.entitlementsReadAt = 0;
        this.appEventClient = new AppEventClient(this);
        this.appEventClient.on('remote-account-linked', () => void this.refreshAccountSettings());
        // Another VibeRails window signed in, switched accounts or removed the key.
        this.appEventClient.on('account_settings_changed', () => void this.refreshSavedAccount());
        this.appEventClient.on('account_key_changed', () => {
            this.showToast('Account security', 'The viberails.ai API key was changed.', 'warning');
            void this.refreshAccountSettings();
        });
        // A changed account needs a new plan read: the backend keeps one answer per account key.
        // account_settings_changed is another window's switch: this page would keep the old plan (VIBE-377).
        for (const event of ['remote-account-linked', 'account_key_changed', 'account_settings_changed']) {
            this.appEventClient.on(event, () => void this.refreshEntitlements());
        }
        // Returning from the Billing page in a browser: read the plan again once the copy is a minute old.
        this.onUiVisible(() => {
            if (Date.now() - this.entitlementsReadAt > 60_000) void this.refreshEntitlements();
        });
        this.lifecycleHeartbeatTimer = null;
        this.lifecycleClientId = this.getOrCreateLifecycleClientId();
        this.navbarsCollapsed = false;
        this.loadingOverlayPendingCount = 0;
        this.loadingOverlayTimer = null;
        this.loadingOverlayVisibleSince = 0;
        this.navigationGuards = new Set();
        this.modalCleanup = null;
        this.modalState = null;
        this.modalSequence = 0;

        this.init();
    }

    isUiHidden() {
        return this.uiVisibility.isHidden();
    }

    onUiVisible(listener) {
        return this.uiVisibility.onVisible(listener);
    }

    async init() {
        this.startLifecycleHeartbeat();
        // Launch pickers render during the initial view mount, so the machine-wide
        // catalog must be resolved before then — but the request is independent of
        // configs/settings, so start it now and await it only after those, keeping
        // it off the serial cold-start path. The controller falls back to canonical
        // defaults if the request fails, so a failure never blocks startup either.
        const llmPickerPreferencesReady = this.llmPickerController.loadPreferences();
        // Never awaited: until it answers, nothing is locked and the server still decides.
        void this.refreshEntitlements();
        await this.fetchConfigs();
        this.applyDocumentTitle();
        await this.applyInitialSettings();
        this.updateAccountNav();
        await llmPickerPreferencesReady;
        this.terminalController.bindSessionEvents(this.appEventClient);

        // Persistent proxy/token-compression indicator. It intentionally listens to the dedicated proxy
        // event only, so terminal output, MCP calls, and other app activity cannot trigger it.
        // The light lives in the terminal controls bar (see renderTerminalPanel); it's created
        // detached and TerminalManager.initialize() re-parents it each time that bar renders.
        this.terminalTokenCompression = new TerminalTokenCompressionMeter({
            title: 'Token saver',
            enabledSources: getTokenSaverEnabledSources(this.appSettings)
        }).connect(this);
        // If the terminal view mounted before this ran, drop the meter into its slot now.
        this.terminalTokenCompression.relocate(document.getElementById('terminal-proxy-activity-slot'));
        // Register every handler before opening the socket so the first fast proxy response cannot
        // race the activity subscription during startup.
        this.appEventClient.start();

        this.applyNavbarsCollapsedState();
        // Git is optional. When not in a git repo, show a small non-blocking helper bar
        // but let the app load and run normally against the launch directory.
        if (!this.data.isInGit) {
            this.showNotInGitHelper();
        }
        // Same moment, same kind of bar: warn while Git, PowerShell 7 (Windows) or every AI CLI
        // is missing. A finished setup is answered from GlobalCache without probing.
        void this.setupAlert.check();
        const initialView = this.consumeRequestedInitialView();
        this.navigationStack = [initialView];
        this.currentView = initialView;
        this.loadView(initialView);
        this.bindGlobalActions();
        this.setupKeyboardShortcuts();
        this.setupVSCodeIntegration();
        // The launcher bridge must listen before script import posts the ready signal that
        // releases messages the extension queued while this page was loading.
        setupVSCodeLauncherBridge(this);
        setupVSCodeReviewBridge(this);
        setupVSCodeScriptImport(this);
        this.startLifecycleHeartbeat();
    }

    async applyInitialSettings() {
        try {
            const settings = await this.apiCall('/api/v1/settings', 'GET');
            this.setAppSettings(settings);
        } catch (error) {
            console.error('Failed to fetch initial settings:', error);
        }
    }

    showNotInGitHelper() {
        const launchDir = this.data.configs?.launchDirectory || 'Unknown directory';
        const isDangerousDir = this._isDangerousDirectory(launchDir);

        const initButtonHtml = isDangerousDir ? '' : `
            <button class="btn btn-sm btn-warning" id="git-init-btn">Initialize Git Here</button>`;

        const content = document.getElementById('app-content');
        if (!content) return;

        // Idempotent: drop any existing helper bar before re-rendering.
        document.getElementById('git-helper-bar')?.remove();

        const bar = document.createElement('div');
        bar.id = 'git-helper-bar';
        // Compact, dismissible bar that sits ABOVE #app-content (which loadView owns),
        // so it never blocks the app the way the old full-screen card did.
        bar.innerHTML = `
            <div class="alert alert-warning d-flex flex-wrap align-items-center gap-2 mb-3" role="alert">
                <span class="flex-grow-1 small mb-0">
                    <strong>No git repository here.</strong>
                    Running against <code style="word-break: break-all;">${escapeHtml(launchDir)}</code> — git-only features (sandboxes, diffs, rules) are unavailable.
                </span>
                <button class="btn btn-sm btn-outline-dark" id="git-open-dir-btn">Open a Different Directory</button>
                <input type="file" id="git-dir-picker" webkitdirectory style="display:none">
                ${initButtonHtml}
                <button type="button" class="btn-close" id="git-helper-dismiss" aria-label="Dismiss"></button>
                <div id="git-confirm-row" class="d-none w-100 mt-2">
                    <div class="input-group input-group-sm">
                        <input type="text" id="git-confirm-path" class="form-control" placeholder="Resolved path">
                        <button class="btn btn-success" id="git-confirm-go">Open</button>
                    </div>
                    <div class="form-text mt-1">Edit the path if needed, then click Open.</div>
                </div>
                <div id="git-banner-error" class="alert alert-danger d-none w-100 mt-2 mb-0 py-1 small" role="alert"></div>
            </div>`;
        content.parentNode.insertBefore(bar, content);

        document.getElementById('git-helper-dismiss')?.addEventListener('click', () => {
            document.getElementById('git-helper-bar')?.remove();
        });

        const errorEl = document.getElementById('git-banner-error');
        const showError = (msg) => {
            errorEl.textContent = msg;
            errorEl.classList.remove('d-none');
        };

        document.getElementById('git-open-dir-btn')?.addEventListener('click', () => {
            document.getElementById('git-dir-picker').click();
        });

        document.getElementById('git-dir-picker')?.addEventListener('change', (e) => {
            const files = e.target.files;
            if (!files || files.length === 0) return;
            const topFolder = files[0].webkitRelativePath.split('/')[0];
            const launchDir = this.data.configs?.launchDirectory || '';
            const fullPath = launchDir.replace(/[\\/]+$/, '') + '/../' + topFolder;
            document.getElementById('git-confirm-path').value = fullPath;
            document.getElementById('git-confirm-row').classList.remove('d-none');
            errorEl.classList.add('d-none');
        });

        document.getElementById('git-confirm-go')?.addEventListener('click', () => {
            const path = document.getElementById('git-confirm-path').value.trim();
            if (!path) return;
            this._openDirectory(path, showError);
        });

        document.getElementById('git-init-btn')?.addEventListener('click', async () => {
            const btn = document.getElementById('git-init-btn');
            if (!btn) return;
            btn.disabled = true;
            btn.textContent = 'Initializing...';
            errorEl.classList.add('d-none');
            try {
                await this.apiCall('/api/v1/git/init', 'POST');
                await this.fetchConfigs();
                if (this.data.isInGit) {
                    // Repo created — re-render the current view in git mode. Route the in-place
                    // reload through the navigation guard so a dirty settings form isn't silently
                    // discarded; if the user opts to keep their edits, leave the view as-is.
                    const reloadView = () => {
                        document.getElementById('git-helper-bar')?.remove();
                        this.loadView(this.currentView);
                    };
                    if (!this.canNavigateTo(this.currentView, {}, reloadView)) {
                        btn.disabled = false;
                        btn.textContent = 'Initialize Git Here';
                        return;
                    }
                    reloadView();
                } else {
                    showError('Git was initialized but the repository could not be detected. Please refresh.');
                    btn.disabled = false;
                    btn.textContent = 'Initialize Git Here';
                }
            } catch (err) {
                const msg = err?.message || 'Failed to initialize git.';
                showError(msg);
                btn.disabled = false;
                btn.textContent = 'Initialize Git Here';
            }
        });
    }

    async _openDirectory(directory, showError) {
        try {
            const result = await this.apiCall('/api/v1/git/open-directory', 'POST', { directory });
            if (result?.url) {
                window.open(result.url, '_blank');
            }
        } catch (err) {
            const msg = err?.message || 'Failed to open directory.';
            if (showError) showError(msg);
        }
    }

    _isDangerousDirectory(path) {
        if (!path) return true;
        const normalized = path.replace(/\\/g, '/').replace(/\/+$/, '');
        // Unix roots
        if (['/', '/home', '/root', '/usr', '/etc', '/bin', '/sbin', '/var', '/tmp'].includes(normalized)) return true;
        // Windows drive roots like C:, C:/ or C:\
        if (/^[A-Za-z]:[\\/]?$/.test(normalized)) return true;
        // Windows system dirs
        const lower = normalized.toLowerCase();
        if (lower.includes('/program files') || lower.includes('/windows') || lower === 'c:/users') return true;
        return false;
    }

    setupVSCodeIntegration() {
        // The top navigation renders the exit button.
        const exitBtns = document.querySelectorAll('.nav-exit-btn-sm');
        exitBtns.forEach((exitBtn) => {
            exitBtn.addEventListener('click', () => {
                if (window.__viberails_VSCODE__ && window.__viberails_close__) {
                    window.__viberails_close__();
                } else {
                    this.apiCall('/api/v1/shutdown', 'POST').catch(() => {});
                    window.close();
                }
            });
        });

        // Apply VS Code-specific UI adjustments when in webview
        if (window.__viberails_VSCODE__) {
            // Hide "Edit in VS Code" button since we're already in VS Code
            const editVsCodeCard = document.querySelector('[data-agent-action="edit-vscode"]');
            if (editVsCodeCard) {
                editVsCodeCard.closest('.col-md-4')?.remove();
            }

            // Hide "Launch in VS Code" card from terminals section
            const launchVsCodeBtn = document.querySelector('[data-action="launch-vscode"]');
            if (launchVsCodeBtn) {
                launchVsCodeBtn.closest('.project-item, .list-group-item')?.remove();
            }
        }
    }

    async fetchConfigs() {
        try {
            const configs = await this.apiCall('/api/v1/context', 'GET');
            this.data.configs = configs;
            this.data.isInGit = configs.isInGit;
            const projectPath = configs.rootPath || configs.launchDirectory;
            this.data.projectDisplayName = projectPath ? this.getProjectNameFromPath(projectPath) : null;
        } catch (error) {
            console.error('Failed to fetch configs:', error);
            this.data.isInGit = false;
        }
    }

    async applyDocumentTitle() {
        const path = this.data.configs?.rootPath || this.data.configs?.launchDirectory;
        let customName = null;
        if (path) {
            // Race the fetch against a 2s timer so a hung backend doesn't block app
            // init forever — we fall back to the folder name and update later if/when
            // the customName fetch eventually returns (we ignore the late result).
            let timeoutHandle = null;
            try {
                const fetchPromise = this.apiCall(`/api/v1/projects/name?path=${encodeURIComponent(path)}`);
                const result = await Promise.race([
                    fetchPromise,
                    new Promise(resolve => { timeoutHandle = setTimeout(() => resolve(null), 2000); }),
                ]);
                customName = result?.customName || null;
            } catch { /* ignore */ }
            finally { if (timeoutHandle) clearTimeout(timeoutHandle); }
        }
        const folderName = path ? this.getProjectNameFromPath(path) : null;
        // Browser tab + VS Code preview title only: custom project name beats the folder
        // name. The "— Vibe Rails" suffix was intentionally dropped (bare name now).
        // Terminal tab labels are separate and unaffected (they use the CLI name).
        const title = customName || folderName || 'Vibe Rails';
        this.data.projectDisplayName = title;
        document.title = title;
        // Browser tab title only; in VS Code, the panel tab is owned by the
        // extension, so notify it via postMessage.
        if (typeof window.__viberails_setTitle__ === 'function') {
            try { window.__viberails_setTitle__(title); } catch { /* ignore */ }
        }
    }

    // ============================================
    // Core Infrastructure
    // ============================================

    cloneTemplate(id) {
        const template = document.getElementById(id);
        if (!template) {
            console.warn(`Template not found: ${id}`);
            return document.createDocumentFragment();
        }
        const fragment = template.content.cloneNode(true);
        // Hoist any <style> blocks out of the clone into <head>, once per template.
        // Re-inserting a <style> node on every view entry rebuilds the CSSOM and
        // forces a full-document style recalc each time (the Vibe AI template alone
        // carries ~78KB of CSS). The blocks are namespaced under their view's root
        // class, so they are inert while that view is unmounted. Head placement
        // keeps them after the style.css link, preserving the old cascade order.
        fragment.querySelectorAll('style').forEach((style, index) => {
            const hoistId = `vb-template-style-${id}-${index}`;
            if (document.getElementById(hoistId)) {
                style.remove();
            } else {
                style.id = hoistId;
                document.head.appendChild(style);
            }
        });
        return fragment;
    }

    bindAction(container, selector, handler) {
        const element = container.querySelector(selector);
        if (element) {
            element.addEventListener('click', handler);
        }
    }

    registerNavigationGuard(guard) {
        if (typeof guard !== 'function') {
            return () => {};
        }

        this.navigationGuards.add(guard);
        return () => this.navigationGuards.delete(guard);
    }

    // `retry` re-runs the exact navigation that was blocked. Guards stay
    // synchronous (return true/false), but one that needs to ASK first — the
    // in-app confirm dialog is async, window.confirm doesn't work in the VS Code
    // webview — can return false now, prompt, and call retry() on a yes.
    canNavigateTo(view, data = {}, retry = null) {
        for (const guard of Array.from(this.navigationGuards)) {
            try {
                if (guard({ from: this.currentView, to: view, data, retry }) === false) {
                    return false;
                }
            } catch (error) {
                console.error('Navigation guard failed:', error);
            }
        }

        return true;
    }

    bindGlobalActions() {
        document.addEventListener('click', (e) => {
            const brandLogo = e.target.closest('.navbar-brand-sm');
            if (brandLogo) {
                this.handleBrandLogoClick();
                return;
            }

            const goBack = e.target.closest('[data-action="go-back"]');
            if (goBack) {
                this.goBack();
            }

            const goHome = e.target.closest('[data-action="navigate-home"]');
            if (goHome) {
                e.preventDefault();
                this.navigate('dashboard', {}, { resetStack: true });
            }

            const launchAutomation = e.target.closest('[data-action="automation-launcher"]');
            if (launchAutomation) {
                e.preventDefault();
                void this.automationNavLauncher.toggle(launchAutomation);
            }

            const account = e.target.closest('[data-action="remote-account"]');
            if (account) {
                e.preventDefault();
                this.openRemoteAccount();
                return;
            }
            if (e.target.closest('[data-action="account-menu"]')) {
                e.preventDefault();
                this.accountNav.toggle();
                return;
            }
            const goNav = e.target.closest('.app-subnav [data-action="navigate"]');
            if (goNav) {
                e.preventDefault();
                const view = goNav.dataset.view;
                if (view) this.navigate(view, {}, { resetStack: true });
            }
        });
    }

    applyNavbarsCollapsedState() {
        window.dispatchEvent(new Event('resize'));
        this.terminalController?.refreshLayout?.();
    }

    bindActions(container, selector, handler) {
        container.querySelectorAll(selector).forEach((element) => {
            element.addEventListener('click', () => handler(element));
        });
    }

    setAppSettings(settings = {}) {
        this.accountSettingsVersion = (this.accountSettingsVersion || 0) + 1;
        this.appSettings = this._normalizeAppSettings({
            ...this.appSettings,
            ...settings
        });
        this.applyVsCodeThemePreference();
        setBoardSpellingEnabled(this.appSettings.vsCodeSpellCheck);
        this.updateAccountNav();
        this.terminalTokenCompression?.setEnabledSources(getTokenSaverEnabledSources(this.appSettings));
    }

    _normalizeAppSettings(settings = {}) {
        return {
            remoteAccess: false,
            apiKey: '',
            useVsCodeTheme: false,
            vsCodeSpellCheck: false,
            mcpEnabled: true,
            computerName: '',
            codexLlmProxyEnabled: false,
            codexLlmProxyMode: 'subscription',
            claudeLlmProxyEnabled: false,
            openCodeLlmProxyEnabled: false,
            claudeTokenSaverEnabled: true,
            codexTokenSaverEnabled: true,
            openCodeTokenSaverEnabled: true,
            machineName: '',
            ...settings
        };
    }

    applyVsCodeThemePreference() {
        if (!window.__viberails_VSCODE__) {
            document.documentElement.removeAttribute('data-viberails-vscode-theme');
            return;
        }

        if (this.appSettings?.useVsCodeTheme === true) {
            document.documentElement.dataset.viberailsVscodeTheme = 'enabled';
        } else {
            document.documentElement.removeAttribute('data-viberails-vscode-theme');
        }
    }

    handleBrandLogoClick() {
        const now = Date.now();
        this.brandClickTimestamps.push(now);
        this.brandClickTimestamps = this.brandClickTimestamps.filter(timestamp => now - timestamp <= 900);

        if (this.brandClickTimestamps.length < 3) {
            return;
        }

        this.brandClickTimestamps = [];
        this.showInternalToolsModal();
    }

    async showInternalToolsModal() {
        if (this.internalToolsOpening) return;
        this.internalToolsOpening = true;
        try {
            // Internal tools do not add requests or initialization to normal app startup.
            const { showInternalToolsModal } = await import('./js/modules/internal-tools-modal.js');
            showInternalToolsModal(this);
        } catch (error) {
            this.showError('Unable to open internal tools: ' + error.message);
        } finally {
            this.internalToolsOpening = false;
        }
    }

    getDuplicateTabView() {
        return this.getDuplicateTabViewName(this.currentView);
    }

    buildDuplicateTabRedirect() {
        const url = new URL(window.location.href);
        const view = this.getDuplicateTabView();

        if (view === 'terminal-focus') {
            url.searchParams.delete('view');
        } else {
            url.searchParams.set('view', view);
        }

        return `${url.pathname}${url.search}${url.hash}`;
    }

    consumeRequestedInitialView() {
        const url = new URL(window.location.href);
        if (url.pathname.replace(/\/+$/, '') === '/git-guard') {
            return 'git-guard';
        }
        const requestedView = (url.searchParams.get('view') || '').trim();
        const initialView = this.getDuplicateTabViewName(requestedView);

        if (url.searchParams.has('view')) {
            url.searchParams.delete('view');
            try {
                window.history.replaceState({}, document.title, url.toString());
            } catch {
                // Ignore history rewrite failures.
            }
        }

        return initialView;
    }

    getDuplicateTabViewName(view) {
        // Detail views and legacy launch URLs land on their shared management page.
        const normalizedView = ['agents', 'rule-files', 'agent-edit', 'agent-create'].includes(view)
            ? 'dashboard'
                : view === 'python-script'
                    ? 'ai-agents'
                    : ['jobs', 'automations'].includes(view)
                        ? 'ai-agents'
                        : view;
        const duplicateableViews = new Set([
            'dashboard',
            'launch-cli',
            'agents',
            'check-violations',
            'git-guard',
            'code-quality',
            'rule-files',
            'config',
            'sessions',
            'settings',
            'account-settings',
            'context',
            'terminal-focus',
            'mcp',
            'ai-agents',
            'automations',
            'review-inbox',
            'board'
        ]);

        return duplicateableViews.has(normalizedView) ? normalizedView : 'terminal-focus';
    }

    async openDuplicateTab() {
        try {
            const redirect = this.buildDuplicateTabRedirect();
            const response = await this.apiCall(
                `/api/v1/auth/duplicate-tab-link?redirect=${encodeURIComponent(redirect)}`,
                'POST',
                null,
                { showLoading: false }
            );

            if (!response?.url) {
                throw new Error('Duplicate tab link was not returned by the server.');
            }

            const duplicateWindow = window.open(response.url, '_blank');
            if (duplicateWindow) {
                duplicateWindow.opener = null;
                this.showToast('Duplicate Tab', 'Opened a new authenticated tab.', 'success');
                return;
            }

            const copied = await this.copyTextToClipboard(response.url);
            if (copied) {
                this.showToast('Duplicate Tab', 'Popup blocked. Copied the duplicate-tab link to the clipboard.', 'warning');
                return;
            }

            throw new Error('Popup blocked. Allow popups and try again.');
        } catch (error) {
            console.error('Failed to duplicate tab:', error);
            this.showToast('Duplicate Tab', error?.message || 'Failed to open duplicate tab.', 'error');
        }
    }

    getCurrentPortNumber() {
        const sources = [window.location.href, this.getApiBaseUrl()];

        for (const source of sources) {
            if (!source) continue;

            try {
                const url = new URL(source, window.location.origin);
                const portValue = url.port
                    || (url.protocol === 'https:' ? '443' : url.protocol === 'http:' ? '80' : '');
                if (!portValue) continue;

                const parsedPort = Number.parseInt(portValue, 10);
                if (!Number.isNaN(parsedPort)) {
                    return parsedPort;
                }
            } catch {
                // Ignore malformed URLs and continue to the next source.
            }
        }

        return null;
    }

    getSessionStorageValue(key) {
        try {
            return window.sessionStorage.getItem(key);
        } catch {
            return null;
        }
    }

    selectElementContents(element) {
        if (!element || !window.getSelection || !document.createRange) {
            return;
        }

        const selection = window.getSelection();
        if (!selection) {
            return;
        }

        const range = document.createRange();
        range.selectNodeContents(element);
        selection.removeAllRanges();
        selection.addRange(range);
    }

    async copyTextToClipboard(text) {
        try {
            if (navigator.clipboard?.writeText) {
                await navigator.clipboard.writeText(text);
                return true;
            }
        } catch {
            // Fall through to legacy copy support.
        }

        try {
            const tempTextArea = document.createElement('textarea');
            tempTextArea.value = text;
            tempTextArea.setAttribute('readonly', 'readonly');
            tempTextArea.style.position = 'fixed';
            tempTextArea.style.opacity = '0';
            document.body.appendChild(tempTextArea);
            tempTextArea.focus();
            tempTextArea.select();
            const copied = document.execCommand('copy');
            tempTextArea.remove();
            return copied;
        } catch {
            return false;
        }
    }

    // ============================================ 
    // Utils Wrappers
    // ============================================ 

    getLlmName(llmEnum) { return getLlmName(llmEnum); }
    getProjectNameFromPath(path) { return getProjectNameFromPath(path); }
    formatRelativeTime(dateString) { return formatRelativeTime(dateString); }
    getCliBrand(cli) { return getCliBrand(cli); }
    escapeHtml(text) { return escapeHtml(text); }

    // ============================================
    // Navigation & Routing
    // ============================================ 

    navigate(view, data = {}, { resetStack = false } = {}) {
        if (!this.canNavigateTo(view, data, () => this.navigate(view, data, { resetStack }))) {
            return false;
        }

        this.closeModal();

        if (resetStack) {
            // Top-level tab switches start a fresh history so "Back" from a detail
            // view returns to its parent tab instead of replaying every tab the
            // user has ever clicked. Detail views (agent-edit, check-violations…)
            // omit this flag, so they push and keep a working Back.
            this.navigationStack = [{ view, data }];
        } else {
            const currentStackItem = this.navigationStack[this.navigationStack.length - 1];
            const currentViewName = typeof currentStackItem === 'string' ? currentStackItem : currentStackItem.view;

            if (currentViewName === view) {
                this.navigationStack[this.navigationStack.length - 1] = { view, data };
            } else {
                this.navigationStack.push({ view, data });
            }
        }

        this.currentView = view;
        this.loadView(view, data);
        return true;
    }

    updateActiveSubNav(view) {
        // Rule editors retain the Rules highlight; Quality has its own destination.
        // The Python workbench and legacy launch URLs belong to AI Agents.
        // The retired Context page is the App settings Context tab.
        const highlightView = ['agents', 'rule-files', 'agent-edit', 'agent-create'].includes(view)
            ? 'dashboard'
            : view === 'python-script'
                    ? 'ai-agents'
                    : ['jobs', 'automations'].includes(view)
                        ? 'ai-agents'
                        : view === 'context'
                            ? 'settings'
                            : view;
        document.querySelectorAll('.app-subnav-link, .app-settings-button').forEach(link => {
            const linkView = link.getAttribute('data-view') || (link.getAttribute('data-action') === 'navigate-home' ? 'dashboard' : '');

            if (linkView === highlightView) {
                link.classList.add('active');
                link.setAttribute('aria-current', 'page');
            } else {
                link.classList.remove('active');
                link.removeAttribute('aria-current');
            }
        });
    }

    // Lets a view that swaps its subject in place (the Python workbench switching
    // scripts) keep Back and duplicate-tab consistent without a full reload.
    updateCurrentViewData(data = {}) {
        const last = this.navigationStack.length - 1;
        if (last < 0) return;
        this.navigationStack[last] = { view: this.currentView, data };
    }

    goBack() {
        if (this.navigationStack.length > 1) {
            const previous = this.navigationStack[this.navigationStack.length - 2];
            const previousView = previous.view || previous;
            const previousData = previous.data || {};

            if (!this.canNavigateTo(previousView, previousData, () => this.goBack())) {
                return false;
            }

            // Back is a navigation path in its own right (it does not call navigate()),
            // so it must release an open dialog's focus/inert lifecycle explicitly.
            this.closeModal();
            this.navigationStack.pop();
            this.currentView = previous.view || previous;
            this.loadView(this.currentView, previous.data);
            return true;
        }

        return false;
    }

    scrollPageToTop() {
        window.scrollTo(0, 0);
        document.documentElement.scrollTop = 0;
        document.body.scrollTop = 0;
    }

    queueScrollPageToTop() {
        this.scrollPageToTop();
        requestAnimationFrame(() => {
            this.scrollPageToTop();
            requestAnimationFrame(() => this.scrollPageToTop());
        });
    }

    loadView(view, data = {}) {
        this.settingsController?.unload?.();
        this.ruleController?.unload?.();
        this.jobController?.unload?.();
        this.pythonScriptWorkbench?.unload?.();
        this.boardController?.unload?.();
        this.updateActiveSubNav(view);
        this.setupAlert?.setView(view);
        this.terminalController?.resetLayoutStateForNavigation();
        // Tear down the MCP Explorer's global listener / xterm instances when navigating away
        // (and before re-entering, which rebuilds them). Idempotent.
        this.mcpController?.unload?.();
        this.reviewInboxController?.unload?.();
        this.applyViewLayoutState(view);
        this.queueScrollPageToTop();
        const views = {
            'dashboard': () => this.dashboardController.loadDashboard(data),
            'launch-cli': () => this.cliLauncher.loadLaunchCLI(),
            'agents': () => this.dashboardController.loadDashboard(data),
            'agent-edit': () => this.agentController.loadAgentEdit(data),
            'agent-create': () => this.agentController.loadAgentCreate(),
            // Dedicated report workspace, separate from Rules and Git Guard.
            'code-quality': () => this.dashboardController.loadDashboard(data),
            'rule-files': () => this.agentController.loadRuleFiles(),
            'check-violations': () => this.ruleController.loadCheckViolations(),
            'git-guard': () => this.ruleController.loadFocusedGitGuard(),
            'config': () => this.configController.loadConfiguration(),
            'sessions': () => this.sessionController.loadSessions(),
            'settings': () => this.settingsController.loadSettings(data),
            'account-settings': () => this.settingsController.loadAccountSettings(data),
            // The retired Context page: old links and duplicated tabs open its App settings tab.
            'context': () => this.settingsController.loadSettings({ ...data, tab: 'context' }),
            'terminal-focus': () => this.terminalController.loadTerminalFocusView(data),
            'mcp': () => this.mcpController.loadView(),
            // Reviews requested of this account (VB-50 slice D); reached from the account menu.
            'review-inbox': () => this.reviewInboxController.loadView(),
            // Legacy launch URLs share the same definition management screen.
            'ai-agents': () => this.aiAgentsController.loadView(data),
            'automations': () => this.aiAgentsController.loadView(data),
            'jobs': () => this.aiAgentsController.loadView(data),
            'python-script': () => this.pythonScriptWorkbench.loadView(data),
            'board': () => this.boardController.loadView(data)
        };

        const loadFunc = views[view];
        if (loadFunc) {
            const navStartedAt = performance.now();
            const loadResult = loadFunc();
            Promise.resolve(loadResult).finally(() => {
                // Rule management opens a full page for creation/details. Its Back
                // destination is the same manager after the parent page has loaded.
                if (this.currentView === view && this.navigationStack.at(-1)?.data === data && data.restoreRuleManager) {
                    this.updateCurrentViewData({ ...data, restoreRuleManager: false });
                    this.agentController.selectedAgentPath = data.selectedAgentPath || null;
                    this.agentController.restoreRuleManager();
                }
                // The view's template is mounted now; show its Pro badges for locked features.
                this.updateProBadges();
                this.queueScrollPageToTop();
                // [NavPerf] probe: view switches should feel instant. When one doesn't,
                // this line plus the slow-API log in apiCall separates "backend was slow"
                // from "rendering was slow" straight from the webview devtools console.
                const elapsedMs = Math.round(performance.now() - navStartedAt);
                if (elapsedMs >= 1000) {
                    console.info(`[NavPerf] view '${view}' took ${elapsedMs}ms to load`);
                }
            });
        } else {
            this.showError('View not found: ' + view);
        }
    }

    applyViewLayoutState(view) {
        const isTerminalFocus = view === 'terminal-focus';
        const isGitGuardFocus = view === 'git-guard';
        // Viewport-filling shell (footer hidden, full-bleed container): the Python
        // script workbench needs it for its editor/terminal split, and the board needs
        // it so the lanes fill the height and scroll sideways while the page does not.
        // Project health is a normal, scrollable page now that its embedded terminal is gone.
        const isFlowingShell = ['python-script', 'board'].includes(view);
        const layoutRoots = [document.documentElement, document.body];

        layoutRoots.forEach((element) => {
            element.classList.toggle('terminal-focus-active', isTerminalFocus);
            element.classList.toggle('vb-terminal-focus-active', isTerminalFocus);
            element.classList.toggle('git-guard-focus-active', isGitGuardFocus);
            element.classList.toggle('vb-rules-workspace-active', isFlowingShell);
            element.classList.toggle('vb-board-active', view === 'board');
            element.classList.toggle('vb-python-workbench-active', view === 'python-script');
        });

        // Removed automatic collapsing of navbars in terminal focus mode
    }

    // ============================================ 
    // Shared Logic (Used by multiple controllers)
    // ============================================ 

    getCurrentProjectDisplayName() {
        const projectPath = this.data.configs?.rootPath || this.data.configs?.launchDirectory;
        return this.dashboardController?._customProjectName ||
            this.data.projectDisplayName ||
            (projectPath ? this.getProjectNameFromPath(projectPath) : null) ||
            'Project';
    }

    getAgentFileViewModel(agent, index) {
        const normalizePath = value => String(value || '').replace(/\\/g, '/').replace(/\/+$/, '');
        const rootPath = normalizePath(this.data.configs?.rootPath || this.data.configs?.launchDirectory);
        const agentPath = normalizePath(agent.path);
        const rootPrefix = rootPath ? `${rootPath}/` : '';
        const relativePath = rootPrefix && agentPath.toLowerCase().startsWith(rootPrefix.toLowerCase())
            ? agentPath.slice(rootPrefix.length)
            : agentPath.split('/').pop();
        const pathParts = String(relativePath || '').split('/').filter(Boolean);
        const fileName = pathParts.pop() || agent.name || 'vc.rules.md';
        const projectName = this.getCurrentProjectDisplayName();
        const scopeLeaf = agent.customName || 'Rules';
        const scopeName = [projectName, ...pathParts, scopeLeaf].filter(Boolean).join('/');
        const ruleCount = Number(agent.ruleCount) || agent.rules?.length || 0;

        return {
            agent,
            index,
            displayName: scopeName,
            shortName: agent.customName || fileName,
            relativePath: [...pathParts, fileName].join('/'),
            scopePath: pathParts.join('/') || '.',
            scopeLabel: pathParts.length ? `${pathParts.join('/')} and its subfolders` : 'Entire repository',
            ruleCount,
            hasRules: ruleCount > 0
        };
    }

    renderAgentFileItem(item, { empty = false } = {}) {
        const ruleLabel = `${item.ruleCount} ${item.ruleCount === 1 ? 'rule' : 'rules'}`;
        const directory = item.scopePath === '.' ? 'Repository root'
            : String(item.scopePath).split('/').map(part => this.escapeHtml(part)).join('/<wbr>');
        return `
            <div class="agent-file-tree-item${empty ? ' agent-file-tree-item--empty' : ''}">
                <button type="button" class="agent-file-tree-open" data-agent-tree-index="${item.index}"
                    aria-label="Open ${this.escapeHtml(item.relativePath)}" title="${this.escapeHtml(item.agent.path)}">
                    <span class="agent-file-tree-icon" aria-hidden="true">
                        <i class="fa-regular fa-file-lines"></i>
                    </span>
                    <span class="agent-file-tree-info">
                        <span class="agent-file-tree-heading">
                            <span class="agent-file-tree-path">${directory}</span>
                            <span class="agent-file-tree-badge${item.hasRules ? ' agent-file-tree-badge--active' : ''}">${ruleLabel}</span>
                        </span>
                        <span class="agent-file-tree-name">${this.escapeHtml(item.shortName)}</span>
                        <span class="agent-file-tree-scope">${item.scopePath === '.' ? 'Entire repository' : 'This folder and its subfolders'}</span>
                    </span>
                </button>
                <button type="button" class="btn btn-sm btn-outline-secondary agent-file-tree-rename"
                    data-agent-rename="${item.index}" title="Set a friendly searchable label for ${this.escapeHtml(item.relativePath)}; the filename remains vc.rules.md">
                    <i class="fa-solid fa-pen" aria-hidden="true"></i>
                    ${item.agent.customName ? 'Edit display name' : 'Set display name'}
                </button>
            </div>`;
    }

    // Pure renderer for the agent-file list. Returns HTML only; callers are
    // responsible for binding handlers (see AgentController.bindAgentListItems).
    renderLocalFileTree() {
        if (this.data.agents.length === 0) {
            return `
                <div class="agent-files-empty py-4">
                    <div class="mb-3 opacity-25">
                        <svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" fill="currentColor" viewBox="0 0 16 16">
                            <path d="M14 4.5V14a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V2a2 2 0 0 1 2-2h5.5zm-3 0V1H4a1 1 0 0 0-1 1v12a1 1 0 0 0 1 1h8a1 1 0 0 0 1-1V4.5z"/>
                        </svg>
                    </div>
                    <p class="text-muted small">No rule files found in this project.</p>
                </div>
            `;
        }

        const files = this.data.agents.map((agent, index) => this.getAgentFileViewModel(agent, index))
            .sort((a, b) => a.relativePath.localeCompare(b.relativePath, undefined, { numeric: true }));
        const configured = files.filter(file => file.hasRules);
        const empty = files.filter(file => !file.hasRules);

        return `
            <div class="agent-files-tree">
                <section class="agent-files-group agent-files-configured" aria-labelledby="configured-agent-files-title">
                    <div class="agent-files-group-heading">
                        <div>
                            <h3 id="configured-agent-files-title">Configured</h3>
                            <p>Rule files currently enforcing one or more rules.</p>
                        </div>
                        <span>${configured.length}</span>
                    </div>
                    <div class="agent-files-list">
                        ${configured.length > 0
                            ? configured.map(item => this.renderAgentFileItem(item)).join('')
                            : '<p class="agent-files-group-empty">No rule files have rules yet.</p>'}
                    </div>
                </section>

                ${empty.length > 0 ? `
                    <details class="agent-files-group agent-files-unconfigured" data-agent-empty-group open>
                        <summary>
                            <span class="agent-files-disclosure-icon" aria-hidden="true">
                                <i class="fa-solid fa-chevron-right"></i>
                            </span>
                            <span class="agent-files-disclosure-copy">
                                <strong>Without rules</strong>
                                <small>Available rule files that are not currently enforcing anything.</small>
                            </span>
                            <span class="agent-files-disclosure-count">${empty.length}</span>
                        </summary>
                        <div class="agent-files-list">
                            ${empty.map(item => this.renderAgentFileItem(item, { empty: true })).join('')}
                        </div>
                    </details>` : ''}
            </div>`;
    }

    async launchCliForProject(projectPath, cliName) {
        const cliType = cliName.toLowerCase();
        try {
            const requestBody = {
                workingDirectory: projectPath,
                environmentName: null,
                args: []
            };

            const response = await this.apiCall(`/api/v1/cli/launch/${cliType}`, 'POST', requestBody);

            if (response.success) {
                this.showToast('CLI Launched', `${cliName} launched for ${this.getProjectNameFromPath(projectPath)}`, 'success');
            } else {
                this.showToast('CLI Error', response.message, 'error');
            }
        } catch (error) {
            this.showError(`Failed to launch ${cliName} CLI`);
        }
    }

    // ============================================
    // Helper Methods & Data
    // ============================================

    showCustomNameModal({ onSaved = null } = {}) {
        const path = this.data.configs?.rootPath || '';
        const currentName = this.data.projectDisplayName || this.getProjectNameFromPath(path);

        this.showModal('Set Custom Project Name', `
            <form id="custom-name-form">
                <div class="mb-3">
                    <label class="form-label">Custom Name</label>
                    <input type="text" class="form-control" id="project-custom-name" value="${this.escapeHtml(currentName)}" placeholder="${this.escapeHtml(currentName)}" required>
                    <small class="form-text text-muted">Enter a friendly name to identify this project in your history.</small>
                </div>
                <div class="d-flex gap-2 justify-content-end">
                    <button type="button" class="btn btn-secondary" data-action="close-modal">Cancel</button>
                    <button type="submit" class="btn btn-primary">Save Custom Name</button>
                </div>
            </form>
        `);

        document.getElementById('custom-name-form').addEventListener('submit', async (e) => {
            e.preventDefault();
            const newName = document.getElementById('project-custom-name').value.trim();
            const path = this.data.configs?.rootPath;

            if (!path) {
                this.showError('Cannot determine project path');
                return;
            }

            try {
                await this.apiCall('/api/v1/projects/name', 'PUT', {
                    path: path,
                    customName: newName
                });

                this.showToast('Success', `Project name updated to "${newName}"`, 'success');
                this.data.projectDisplayName = newName;
                this.dashboardController._customProjectName = newName;
                document.title = newName;
                if (typeof window.__viberails_setTitle__ === 'function') {
                    try { window.__viberails_setTitle__(newName); } catch { /* ignore */ }
                }
                this.closeModal();
                if (typeof onSaved === 'function') onSaved(newName);
            } catch (error) {
                this.showError('Failed to update project name: ' + error.message);
            }
        });
    }

    // ============================================
    // UI Helpers
    // ============================================

    pickFileSystemEntry(options = {}) {
        return openFileExplorer(this, options);
    }

    updateAccountNav() {
        const hasKey = !!this.appSettings?.apiKey;
        const email = hasKey ? this.appSettings.remoteAccountEmail : null;
        const account = accountSummary(this.appSettings);
        const managed = account.state === 'managed';
        for (const link of document.querySelectorAll('[data-account-nav]')) {
            link.hidden = hasKey;
        }
        for (const status of document.querySelectorAll('[data-account-status]')) {
            status.textContent = email ? `Logged in ${email}${managed ? `, managed by ${account.organization}` : ''}`
                : hasKey ? 'API key configured' : 'Sign in to your viberails.ai account.';
        }
        for (const action of document.querySelectorAll('[data-account-settings-action]')) {
            action.textContent = hasKey ? 'Switch account' : 'Sign in';
            // The top-bar menu says why: an organization controls a managed account's sign-in.
            action.disabled = managed;
        }
        this.accountNav?.render(account);
    }

    async refreshAccountSettings() {
        const generation = this.accountRefreshGeneration = (this.accountRefreshGeneration || 0) + 1;
        const version = this.accountSettingsVersion;
        try {
            const settings = await this.apiCall('/api/v1/settings', 'GET', null, { showLoading: false });
            if (generation !== this.accountRefreshGeneration || version !== this.accountSettingsVersion) return;
            this.setAppSettings({
                apiKey: settings.apiKey, remoteAccountEmail: settings.remoteAccountEmail,
                remoteAccountOrganization: settings.remoteAccountOrganization ?? null
            });
            const controller = this.settingsController;
            const root = controller._settingsRoot;
            if (root && settings.apiKey && root.querySelector('#setting-api-key')?.dataset.originalValue !== settings.apiKey) {
                controller._applyLinkedApiKey(root, settings.apiKey);
            } else if (root && !settings.apiKey) {
                controller._applyRemovedApiKey(root);
            }
        } catch {
            // The next Settings visit reads authoritative state again.
        }
    }

    /**
     * Reads which hosted Pro features this account may use (pro-upgrade.js). force asks the
     * backend to check the hosted server again. A failed read leaves "unknown", which locks nothing.
     */
    async refreshEntitlements({ force = false } = {}) {
        const generation = this.entitlementsGeneration = (this.entitlementsGeneration || 0) + 1;
        this.entitlementsReadAt = Date.now();
        const entitlements = await readEntitlements(this, force);
        if (generation === this.entitlementsGeneration) {
            this.entitlements = entitlements;
            this.updateProBadges();
        }
        return this.entitlements;
    }

    /** Shows each "Pro" badge whose feature is locked, in the document or one freshly rendered root. */
    updateProBadges(root) {
        updateProBadges(this, root);
    }

    openRemoteAccount() {
        const template = document.getElementById('remote-account-template');
        if (!template) return;
        let panel;
        this.showModal('viberails.ai account', template.innerHTML, {
            onClose: () => {
                panel?.unload();
                if (this.remoteAccountPanel === panel) this.remoteAccountPanel = null;
            }
        });
        const root = document.querySelector('#modal-container [data-remote-account-link]');
        if (!root) return;
        panel = new RemoteAccountLinkPanel(this, root, {
            onLinked: state => {
                // The link status carries no organization; the linked event's settings read fills it.
                this.setAppSettings({ apiKey: state.keyHint, remoteAccountEmail: state.account?.email, remoteAccountOrganization: null });
                // Sign-in may finish while Settings has an unrelated unsaved draft.
                // Update only the saved credential and its dirty-tracking baseline.
                const settings = this.settingsController;
                if (settings._settingsRoot) settings._applyLinkedApiKey(settings._settingsRoot, state.keyHint);
                this.updateAccountNav();
            }
        });
        this.remoteAccountPanel = panel;
        void panel.mount();
        // This page's copy of the saved account can be older than the file: another window may
        // have signed in or out. Read it again so the dialog never offers sign-in to a signed-in
        // computer, or shows an account that was removed.
        void this.refreshSavedAccount();
    }

    // Reads the saved account again and, when it differs, redraws the open account dialog.
    async refreshSavedAccount() {
        const before = `${this.appSettings?.apiKey ?? ''}\n${this.appSettings?.remoteAccountEmail ?? ''}`;
        await this.refreshAccountSettings();
        const after = `${this.appSettings?.apiKey ?? ''}\n${this.appSettings?.remoteAccountEmail ?? ''}`;
        if (after !== before) void this.remoteAccountPanel?.refresh();
    }

    showModal(title, content, { onClose = null, beforeClose = null } = {}) {
        const modalContainer = document.getElementById('modal-container');
        if (!modalContainer) return;

        // A replacement is a real close followed by a fresh open: the displaced
        // modal gets its cleanup, background state, and original focus restored
        // before the new dialog captures those things for itself.
        if (this.modalState || modalContainer.firstElementChild) {
            if (this.closeModal() === false) return false;
        } else {
            this.runModalCleanup();
        }

        const previousFocus = document.activeElement;
        const background = this.getTopLevelModalBackground(modalContainer).map(element => ({
            element,
            inert: Boolean(element.inert),
            ariaHidden: element.getAttribute('aria-hidden')
        }));
        background.forEach(({ element }) => {
            element.inert = true;
            element.setAttribute('aria-hidden', 'true');
        });

        // Escape title to prevent XSS, content is trusted HTML template
        const escapedTitle = this.escapeHtml(title);
        const titleId = `app-modal-title-${++this.modalSequence}`;
        modalContainer.innerHTML = `
            <div class="modal fade show d-block" tabindex="-1" role="dialog"
                aria-modal="true" aria-labelledby="${titleId}">
                <div class="modal-dialog modal-lg modal-dialog-scrollable">
                    <div class="modal-content">
                        <div class="modal-header">
                            <h5 class="modal-title" id="${titleId}">${escapedTitle}</h5>
                            <button type="button" class="btn-close" data-action="close-modal"
                                aria-label="Close dialog"></button>
                        </div>
                        <div class="modal-body">
                            ${content}
                        </div>
                    </div>
                </div>
            </div>
            <div class="modal-backdrop fade show"></div>
        `;
        const dialog = modalContainer.querySelector('.modal[role="dialog"]');
        const backdrop = modalContainer.querySelector('.modal-backdrop');
        const state = {
            container: modalContainer,
            dialog,
            backdrop,
            background,
            previousFocus,
            keydownHandler: null,
            beforeClose,
            closed: false
        };
        state.keydownHandler = event => this.handleTopLevelModalKeydown(event, state);
        this.modalState = state;
        document.addEventListener('keydown', state.keydownHandler, true);

        // Bind all close buttons without inline handlers (CSP-safe)
        modalContainer.querySelectorAll('[data-action="close-modal"]')
            .forEach(btn => btn.addEventListener('click', () => this.closeModal()));
        this.modalCleanup = typeof onClose === 'function' ? onClose : null;
        this.focusTopLevelModal(state);
    }

    closeModal() {
        const state = this.modalState;
        if (state?.closed) return;
        if (state?.beforeClose?.() === false) return false;
        if (state) {
            state.closed = true;
            if (state.keydownHandler) {
                document.removeEventListener('keydown', state.keydownHandler, true);
            }
            this.modalState = null;
        }

        const modalContainer = state?.container || document.getElementById('modal-container');
        this.runModalCleanup();
        if (modalContainer) modalContainer.innerHTML = '';

        state?.background?.forEach(({ element, inert, ariaHidden }) => {
            if (!element?.isConnected) return;
            element.inert = inert;
            if (ariaHidden == null) element.removeAttribute('aria-hidden');
            else element.setAttribute('aria-hidden', ariaHidden);
        });

        const previousFocus = state?.previousFocus;
        if (previousFocus?.isConnected && typeof previousFocus.focus === 'function') {
            try { previousFocus.focus({ preventScroll: true }); } catch { /* detached or no longer focusable */ }
        }
    }

    getTopLevelModalBackground(modalContainer) {
        const excludedIds = new Set(['modal-container', 'toast-container', 'loading-overlay']);
        const excludedTags = new Set(['SCRIPT', 'STYLE', 'LINK', 'TEMPLATE']);
        return Array.from(document.body?.children || []).filter(element =>
            element !== modalContainer
            && !excludedIds.has(element.id)
            && !excludedTags.has(element.tagName));
    }

    getTopLevelModalFocusables(root) {
        if (!root?.querySelectorAll) return [];
        const selector = [
            'a[href]',
            'area[href]',
            'button:not([disabled])',
            'input:not([disabled]):not([type="hidden"])',
            'select:not([disabled])',
            'textarea:not([disabled])',
            'iframe',
            'object',
            'embed',
            '[contenteditable="true"]',
            '[tabindex]:not([tabindex="-1"])'
        ].join(',');
        return Array.from(root.querySelectorAll(selector)).filter(element => {
            if (element.closest?.('[hidden], [inert], [aria-hidden="true"]')) return false;
            if (typeof element.getClientRects === 'function' && element.getClientRects().length === 0) return false;
            return true;
        });
    }

    hasActiveNestedModalLayer(state = this.modalState) {
        if (!state?.container) return false;
        if (document.querySelector?.('.vb-confirm-overlay')) return true;
        // The board's session replay mounts on document.body (session-viewer.js), not in the container.
        if (document.querySelector?.('.vb-session-replay-layer')) return true;

        return Array.from(state.container.children || []).some(element => {
            if (element === state.dialog || element === state.backdrop) return false;
            if (element.matches?.('.llm-picker-modal-layer, .vb-file-explorer-layer, .env-steps-modal-layer, .vb-diff-modal-layer')) {
                return true;
            }
            return Boolean(element.querySelector?.(
                '[role="dialog"][aria-modal="true"], [role="alertdialog"][aria-modal="true"]'));
        });
    }

    handleTopLevelModalKeydown(event, state = this.modalState) {
        if (event.key !== 'Tab' || event.defaultPrevented || state !== this.modalState) return;
        // Specialized nested layers own their capture-phase focus trap. Since this
        // listener was registered first, it must detect them and stand down before
        // they receive the same Tab event.
        if (this.hasActiveNestedModalLayer(state)) return;

        const focusables = this.getTopLevelModalFocusables(state?.dialog);
        if (focusables.length === 0) {
            event.preventDefault();
            state?.dialog?.focus?.({ preventScroll: true });
            return;
        }

        const first = focusables[0];
        const last = focusables[focusables.length - 1];
        const active = document.activeElement;
        const focusIsInside = Boolean(state?.dialog?.contains?.(active));
        if (!focusIsInside || (event.shiftKey && active === first) || (!event.shiftKey && active === last)) {
            event.preventDefault();
            (event.shiftKey ? last : first).focus?.({ preventScroll: true });
        }
    }

    focusTopLevelModal(state = this.modalState) {
        const focus = () => {
            if (state !== this.modalState || !state?.dialog?.isConnected) return;
            const autofocus = state.dialog.querySelector?.('[autofocus]');
            const body = state.dialog.querySelector?.('.modal-body');
            const initial = (autofocus && this.getTopLevelModalFocusables(state.dialog).includes(autofocus))
                ? autofocus
                : this.getTopLevelModalFocusables(body)[0];
            (initial || state.dialog).focus?.({ preventScroll: true });
        };
        if (typeof requestAnimationFrame === 'function') requestAnimationFrame(focus);
        else focus();
    }

    runModalCleanup() {
        const cleanup = this.modalCleanup;
        this.modalCleanup = null;
        if (typeof cleanup !== 'function') return;
        try {
            cleanup();
        } catch (error) {
            console.warn('Modal cleanup failed:', error);
        }
    }

    showToast(title, message, type = 'info', options = {}) {
        return showAppToast(title, message, type, options);
    }

    showError(message) {
        this.showToast('Error', message, 'error');
    }

    showLoading(show = true) {
        const overlay = document.getElementById('loading-overlay');
        if (!overlay) return;
        if (show) {
            overlay.classList.remove('d-none');
        } else {
            overlay.classList.add('d-none');
        }
    }

    beginLoadingOverlay() {
        this.loadingOverlayPendingCount += 1;
        if (this.loadingOverlayPendingCount > 1) {
            return;
        }

        if (this.loadingOverlayTimer) {
            clearTimeout(this.loadingOverlayTimer);
        }

        this.loadingOverlayTimer = setTimeout(() => {
            this.loadingOverlayTimer = null;
            if (this.loadingOverlayPendingCount <= 0) {
                return;
            }

            this.loadingOverlayVisibleSince = Date.now();
            this.showLoading(true);
        }, 250);
    }

    endLoadingOverlay() {
        this.loadingOverlayPendingCount = Math.max(0, this.loadingOverlayPendingCount - 1);
        if (this.loadingOverlayPendingCount > 0) {
            return;
        }

        if (this.loadingOverlayTimer) {
            clearTimeout(this.loadingOverlayTimer);
            this.loadingOverlayTimer = null;
        }

        const visibleFor = this.loadingOverlayVisibleSince > 0
            ? Date.now() - this.loadingOverlayVisibleSince
            : 0;
        const hideDelay = this.loadingOverlayVisibleSince > 0
            ? Math.max(0, 180 - visibleFor)
            : 0;

        setTimeout(() => {
            if (this.loadingOverlayPendingCount > 0) {
                return;
            }
            this.loadingOverlayVisibleSince = 0;
            this.showLoading(false);
        }, hideDelay);
    }

    getHostUnreachableMessage() {
        return 'Cannot reach the VibeRails host. It may have stopped. Relaunch VibeRails, then refresh this page.';
    }

    isHostUnreachableError(error) {
        if (!error) return false;
        if (error.name === 'HostUnreachableError') return true;
        if (!(error instanceof TypeError)) return false;

        const message = (error.message || '').toLowerCase();
        return message.includes('failed to fetch')
            || message.includes('load failed')
            || message.includes('networkerror')
            || message.includes('network error');
    }

    notifyHostUnreachable() {
        if (this.hostUnreachableToastShown) return;
        this.hostUnreachableToastShown = true;
        this.showToast('Host Unreachable', this.getHostUnreachableMessage(), 'error');
    }

    // ============================================
    // Lifecycle Heartbeat
    // ============================================

    getApiBaseUrl() {
        return window.__viberails_API_BASE__ || '';
    }

    getOrCreateLifecycleClientId() {
        return (window.crypto && typeof window.crypto.randomUUID === 'function')
            ? window.crypto.randomUUID()
            : `client-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
    }

    getLifecycleUrl(path) {
        const baseUrl = this.getApiBaseUrl();
        const clientId = encodeURIComponent(this.lifecycleClientId);
        return `${baseUrl}${path}?clientId=${clientId}`;
    }

    getLifecycleHeaders() {
        const tabToken = sessionStorage.getItem('viberails_tab');
        return {
            ...(tabToken ? { 'viberails_tab': tabToken } : {})
        };
    }

    async sendLifecyclePing() {
        const url = this.getLifecycleUrl('/api/v1/lifecycle/ping');
        try {
            await fetch(url, {
                method: 'POST',
                headers: this.getLifecycleHeaders(),
                credentials: 'include',
                cache: 'no-store'
            });
        } catch (error) {
            // Best-effort only.
        }
    }

    sendLifecycleDisconnect() {
        const url = this.getLifecycleUrl('/api/v1/lifecycle/disconnect');

        const headers = this.getLifecycleHeaders();
        if (!window.__viberails_VSCODE__ && typeof navigator.sendBeacon === 'function' && Object.keys(headers).length === 0) {
            try {
                navigator.sendBeacon(url);
                return;
            } catch (error) {
                // Fallback to fetch below.
            }
        }

        fetch(url, {
            method: 'POST',
            headers,
            credentials: 'include',
            keepalive: true
        }).catch(() => {
            // Best-effort only.
        });
    }

    startLifecycleHeartbeat() {
        if (this.lifecycleHeartbeatTimer) {
            return;
        }

        this.sendLifecyclePing();
        this.lifecycleHeartbeatTimer = setInterval(() => {
            this.sendLifecyclePing();
        }, 30000);

        const onDisconnect = () => {
            this.appEventClient?.stop?.();
            this.sendLifecycleDisconnect();
        };
        window.addEventListener('beforeunload', onDisconnect);
        window.addEventListener('pagehide', onDisconnect);
        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'visible') {
                this.sendLifecyclePing();
            }
        });
    }

    // ============================================ 
    // API Calls
    // ============================================ 

    async apiCall(endpoint, method = 'GET', data = null, requestOptions = {}) {
        const showLoadingOverlay = requestOptions?.showLoading !== false;
        if (showLoadingOverlay) {
            this.beginLoadingOverlay();
        }
        const apiStartedAt = performance.now();
        try {
            const tabToken = sessionStorage.getItem('viberails_tab');
            const options = {
                method,
                headers: {
                    'Content-Type': 'application/json',
                    ...(tabToken ? { 'viberails_tab': tabToken } : {})
                },
                credentials: 'include'  // Send cookies with requests
            };
            if (data) options.body = JSON.stringify(data);
            // Lets callers abort long-running requests without changing the common API wrapper.
            if (requestOptions?.signal) options.signal = requestOptions.signal;
            const baseUrl = window.__viberails_API_BASE__ || '';
            const response = await fetch(baseUrl + endpoint, options);
            this.hostUnreachableToastShown = false;

            if (response.status === 401) {
                if (window.__viberails_VSCODE__) {
                    // In VS Code webview, can't redirect - show error
                    throw new Error('Session expired. Close and reopen the VibeRails panel to re-authenticate.');
                }
                window.location.href = (baseUrl || '') + '/auth/bootstrap';
                throw new Error('Unauthorized');
            }

            if (!response.ok) {
                let message = `API call failed: ${response.statusText}`;
                let errorBody = null;
                if (response.headers?.get('content-type')?.toLowerCase().includes('json')) {
                    try {
                        errorBody = await response.json();
                    } catch {
                        // Keep the stable status-text fallback for malformed/non-JSON errors.
                    }
                }
                if (requestOptions?.preferErrorResponseMessage
                    && typeof errorBody?.error === 'string' && errorBody.error.trim()) {
                    message = errorBody.error.trim();
                }
                const error = new Error(message);
                // A denial names its reason (such as pro_required), so callers can show the
                // matching prompt instead of the bare message.
                for (const key of ['code', 'feature', 'payer', 'status']) {
                    if (errorBody?.[key] != null) error[key] = errorBody[key];
                }
                throw error;
            }
            if (response.status === 204) return null;
            if (requestOptions?.responseType === 'blob') return await response.blob();
            return await response.json();
        } catch (error) {
            if (error?.name === 'AbortError') throw error;
            if (this.isHostUnreachableError(error)) {
                this.notifyHostUnreachable();
                const hostError = new Error(this.getHostUnreachableMessage());
                hostError.name = 'HostUnreachableError';
                throw hostError;
            }
            console.error('API Error:', error);
            throw error;
        } finally {
            // [NavPerf] probe: attribute slow view switches to the specific backend
            // call. In the VS Code webview every request also crosses the port-mapping
            // proxy, so this measures what the front-end actually experienced.
            const apiElapsedMs = Math.round(performance.now() - apiStartedAt);
            if (apiElapsedMs >= 1000) {
                console.info(`[NavPerf] slow API ${method} ${endpoint} took ${apiElapsedMs}ms`);
            }
            if (showLoadingOverlay) {
                this.endLoadingOverlay();
            }
        }
    }

    // ============================================ 
    // Data Refresh
    // ============================================ 

    async refreshDashboardData() {
        // The three data sources below are independent, so they fetch concurrently:
        // a view switch pays for the slowest call instead of the sum of all of them.
        // Each task still owns its error handling — one failing source must not
        // block or blank the others.
        const environmentsTask = (async () => {
            try {
                const catalog = await this.apiCall('/api/v1/launch-catalog', 'GET', null, { showLoading:false });
                const fingerprint = JSON.stringify(catalog.items);
                this.data.launchCatalog = catalog.items;
                if (this._launchCatalogFingerprint !== fingerprint) {
                    this._launchCatalogFingerprint = fingerprint;
                    await this.llmPickerController.loadPreferences({ force:true });
                }
            } catch (error) { console.error('Failed to refresh launch catalog:', error); }
        })();

        const gitTasks = [];
        if (this.data.isInGit) {
            gitTasks.push((async () => {
                try {
                    const agentsResponse = await this.apiCall('/api/v1/agents', 'GET', null, { showLoading: false });
                    this.data.agents = (agentsResponse.agents || []).map((agent, index) => ({
                        id: index + 1,
                        name: agent.name,
                        customName: agent.customName || null,
                        path: agent.path,
                        ruleCount: agent.ruleCount,
                        rules: agent.rules.map(rule => ({
                            text: rule.text,
                            enforcement: rule.enforcement || 'WARN'
                        }))
                    }));
                } catch (error) {
                    console.error('Failed to fetch agents:', error);
                    this.data.agents = [];
                }
            })());

            gitTasks.push((async () => {
                try {
                    const rulesResponse = await this.apiCall('/api/v1/rules/details', 'GET', null, { showLoading: false });
                    this.data.availableRulesWithDescriptions = rulesResponse.rules || [];
                } catch (error) {
                    console.error('Failed to fetch available rules:', error);
                    this.data.availableRulesWithDescriptions = [];
                }
            })());
        } else {
            this.data.agents = [];
        }

        await Promise.all([environmentsTask, ...gitTasks]);
    }

    // Escape inside a terminal or Monaco is never ours: Claude Code interrupts on Esc,
    // Monaco dismisses its suggest widget. Those widgets keep it even with a modal open.
    isEscapeOwnedByWidget(target) {
        return Boolean(target?.closest?.('.xterm, .monaco-editor'));
    }

    // Plain form fields own Escape before it means "back" (a <select> closes its list,
    // a text field drops its IME composition) — but not before it closes an open modal:
    // nearly every showModal form starts with focus in an input, and Esc must still
    // dismiss it. Bubble phase only — the target already handled the key itself.
    isEscapeOwnedByTarget(target) {
        return Boolean(target?.closest?.('input, textarea, select, [contenteditable="true"]'));
    }

    setupKeyboardShortcuts() {
        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                // Order matters: a widget or a handler that already consumed the key
                // wins; then an open modal closes regardless of the focused field;
                // then a plain field keeps it; only then does Escape mean "back".
                if (e.defaultPrevented || this.isEscapeOwnedByWidget(e.target)) {
                    return;
                }
                const modalContainer = document.getElementById('modal-container');
                if (modalContainer?.firstElementChild) {
                    this.closeModal();
                    return;
                }
                if (this.isEscapeOwnedByTarget(e.target)) {
                    return;
                }
                if (this.navigationStack.length > 1) {
                    this.goBack();
                }
            }
        });
    }
}

// Initialize the app — DOM is already ready when this module is executed
// (dynamic import via `await import()` in index.html resolves after DOMContentLoaded)
window.app = new VibeControlApp();

import { VcaConsole, copyVcaConsoleText } from './vca-console.js';
import {
    buildCodeAnalyzerDashboardModel,
    directoryOf
} from './code-analyzer-dashboard.js';
import { CodeReportViewer, prefetchCodeGraph } from './code-report/viewer.js';
import {
    GIT_PREFLIGHT_STEPS,
    GitPreflightRunner,
    createAutorunOnce,
    createGitPreflightState,
    formatPreflightDuration,
    formatPreflightEventForConsole,
    reduceGitPreflightEvent,
    renderMintLintDetails,
    setSafeText,
    statusTone
} from './git-guard-preflight.js';
import { launchProjectHealthFix, mountProjectHealthFixPickers } from './project-health-fix-launcher.js';
import { confirmDialog } from './utils.js';

function normalizeHookStateToken(value) {
    return String(value ?? '').trim().toLowerCase().replace(/[^a-z0-9]+/g, '');
}

function isObject(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function normalizeHookDetail(detail, { fallbackInstalled = false, inGitRepo = true } = {}) {
    if (!inGitRepo) {
        return {
            tone: 'neutral',
            label: 'Unavailable',
            message: 'Open a git repository to inspect this hook.',
            installed: false,
            current: false,
            needsRepair: false
        };
    }

    if (!isObject(detail)) {
        return fallbackInstalled
            ? {
                tone: 'success',
                label: 'Installed',
                message: 'Detailed hook health is not reported by this server.',
                installed: true,
                current: null,
                needsRepair: false
            }
            : {
                tone: 'neutral',
                label: 'Not installed',
                message: 'Install Git Guard to add this hook.',
                installed: false,
                current: false,
                needsRepair: false
            };
    }

    const token = normalizeHookStateToken(detail.state);
    const repairStates = new Set(['needsrepair', 'repair', 'outdated', 'stale', 'modified', 'mismatch', 'mismatched', 'broken', 'invalid', 'partial']);
    const currentStates = new Set(['current', 'healthy', 'installed', 'ready', 'managed']);
    const missingStates = new Set(['missing', 'absent', 'notinstalled', 'uninstalled']);
    const installed = detail.installed === true || detail.current === true || currentStates.has(token) || repairStates.has(token);
    const needsRepair = repairStates.has(token) || (installed && detail.current === false);
    const current = !needsRepair && (detail.current === true || currentStates.has(token));
    const missing = missingStates.has(token) || detail.installed === false || (!installed && detail.current === false);

    let tone = 'neutral';
    let label = 'Unknown';
    let fallbackMessage = 'Hook status could not be determined.';

    if (needsRepair) {
        tone = 'warning';
        label = 'Needs repair';
        fallbackMessage = 'The hook exists but does not match the current VibeRails hook.';
    } else if (current || installed) {
        tone = 'success';
        label = current ? 'Current' : 'Installed';
        fallbackMessage = current ? 'Installed and up to date.' : 'Hook is installed.';
    } else if (missing) {
        label = 'Not installed';
        fallbackMessage = 'Install Git Guard to add this hook.';
    }

    return {
        tone,
        label,
        message: String(detail.message || fallbackMessage),
        installed,
        current,
        needsRepair
    };
}

/**
 * Converts both the current detailed hook response and the original three-field
 * response into one honest UI model. Exported so the compatibility behavior can
 * stay covered without a browser DOM.
 */
export function normalizeHookStatus(status = {}, { isError = false } = {}) {
    const payload = isObject(status) ? status : {};
    const inGitRepo = payload.inGitRepo !== false;
    const reportedInstalled = payload.isInstalled === true;
    const stateToken = normalizeHookStateToken(payload.state);
    const explicitRepair = payload.needsRepair === true ||
        ['needsrepair', 'repair', 'outdated', 'degraded', 'partial', 'broken'].includes(stateToken);

    const preCommit = normalizeHookDetail(payload.preCommit, {
        fallbackInstalled: reportedInstalled,
        inGitRepo
    });
    const prepareCommitMessage = normalizeHookDetail(payload.prepareCommitMessage, {
        fallbackInstalled: reportedInstalled,
        inGitRepo
    });
    const commitMessage = normalizeHookDetail(payload.commitMessage, {
        fallbackInstalled: reportedInstalled,
        inGitRepo
    });
    const postCommit = normalizeHookDetail(payload.postCommit, {
        fallbackInstalled: reportedInstalled,
        inGitRepo
    });
    const hooks = [preCommit, prepareCommitMessage, commitMessage, postCommit];
    const needsRepair = inGitRepo && (explicitRepair || hooks.some(hook => hook.needsRepair));
    const isInstalled = inGitRepo && (reportedInstalled || hooks.every(hook => hook.current === true));
    const anyHookInstalled = hooks.some(hook => hook.installed);

    if (isError) {
        return {
            tone: 'danger',
            badge: 'Unavailable',
            title: 'Hook status unavailable',
            message: String(payload.message || 'VibeRails could not inspect the repository hooks.'),
            inGitRepo: false,
            isInstalled: false,
            needsRepair: false,
            installLabel: 'Install Hooks',
            installDisabled: true,
            uninstallDisabled: true,
            showRepairRemoval: false,
            repositoryPath: '',
            hooksPath: '',
            autoInstall: null,
            preCommit,
            prepareCommitMessage,
            commitMessage,
            postCommit
        };
    }

    let tone = 'neutral';
    let badge = 'Not installed';
    let title = 'Git Guard is off';
    let fallbackMessage = 'Install all four hooks to run VCA checks and post-commit Automations whenever git commit runs.';

    if (!inGitRepo) {
        tone = 'warning';
        badge = 'No repository';
        title = 'Git Guard needs a Git repository';
        fallbackMessage = 'Open a Git repository to install or inspect VCA hooks.';
    } else if (needsRepair) {
        tone = 'warning';
        badge = 'Repair needed';
        title = 'Git Guard needs attention';
        fallbackMessage = 'One or more hooks are missing, outdated, or no longer managed by VibeRails.';
    } else if (isInstalled) {
        tone = 'success';
        badge = 'Protected';
        title = 'Git Guard is on';
        fallbackMessage = 'VCA checks will run automatically during git commit.';
    }

    const uninstallDisabled = !inGitRepo || !(reportedInstalled || anyHookInstalled || needsRepair);

    return {
        tone,
        badge,
        title,
        message: String(payload.message || fallbackMessage),
        inGitRepo,
        isInstalled,
        needsRepair,
        installLabel: needsRepair ? 'Repair Hooks' : isInstalled ? 'Hooks Installed' : 'Install Hooks',
        installDisabled: !inGitRepo || (isInstalled && !needsRepair),
        uninstallDisabled,
        showRepairRemoval: needsRepair && !uninstallDisabled,
        repositoryPath: String(payload.repositoryPath || ''),
        hooksPath: String(payload.hooksPath || ''),
        autoInstall: typeof payload.autoInstallEnabled === 'boolean'
            ? (payload.autoInstallEnabled ? 'Auto-install enabled' : 'Manual installation')
            : null,
        preCommit,
        prepareCommitMessage,
        commitMessage,
        postCommit
    };
}

function formatAnalyzerRating(value) {
    const rating = String(value || '').trim();
    if (!rating) return 'No staged code';
    return rating
        .replace(/([a-z])([A-Z])/g, '$1 $2')
        .replace(/[-_]+/g, ' ')
        .replace(/^./, character => character.toUpperCase());
}

export function buildCodeAnalyzerSummary(response = {}) {
    // healthScore is null when the scan found no changed code to analyze. Number(null)
    // is 0, so the null has to be rejected before coercion or an empty scan reports a
    // zero score (and a danger-toned nav badge) rather than "not scored".
    const health = response?.healthScore;
    const rawScore = health === null || health === undefined || health === ''
        ? Number.NaN
        : Number(health);
    const hasScore = Number.isFinite(rawScore);
    const score = hasScore ? Math.min(100, Math.max(0, rawScore)) : null;
    const analyzedFileCount = Math.max(0, Number.parseInt(response?.analyzedFileCount, 10) || 0);
    const skippedFileCount = Math.max(0, Number.parseInt(response?.skippedFileCount, 10) || 0);
    const tone = score === null
        ? 'neutral'
        : score >= 70 ? 'success' : score >= 45 ? 'warning' : 'danger';

    return {
        score,
        scoreLabel: score === null ? '—' : Number.isInteger(score) ? String(score) : score.toFixed(1),
        rating: formatAnalyzerRating(score === null ? '' : response?.rating),
        analyzedFileCount,
        skippedFileCount,
        tone
    };
}

function normalizeVcaFinding(finding = {}) {
    const status = String(finding?.status || '').trim().toLowerCase();
    // approvedBy (VB-50 slice E): a deferred signature finding a reviewer already approved through a
    // review request over the staged tree. The commit hook applies that approval, so it reads as resolved.
    const approvedBy = typeof finding?.approvedBy === 'string' && finding.approvedBy.trim() ? finding.approvedBy.trim() : null;
    const presentation = (status === 'deferred' && approvedBy)
        ? { label: 'APPROVED', tone: 'success' }
        : {
            blocked: { label: 'STOP', tone: 'danger' },
            acknowledgment_required: { label: 'COMMIT', tone: 'warning' },
            warning: { label: 'WARN', tone: 'warning' },
            deferred: { label: 'LATER', tone: 'info' }
        }[status] || { label: String(finding?.enforcement || 'INFO').toUpperCase(), tone: 'info' };

    return {
        status,
        label: presentation.label,
        tone: presentation.tone,
        enforcement: String(finding?.enforcement || presentation.label).toUpperCase(),
        rule: String(finding?.rule || 'VCA rule'),
        reason: String(finding?.reason || 'The rule did not pass.'),
        sourcePath: String(finding?.sourcePath || ''),
        guidance: String(finding?.guidance || 'Review this finding before committing.'),
        acknowledgment: finding?.acknowledgment ? String(finding.acknowledgment) : null,
        approvedBy: status === 'deferred' ? approvedBy : null
    };
}

/** The line a finding shows when a review request already carries its approval. */
export function describeStoredApproval(finding) {
    return finding?.approvedBy
        ? `Approved by ${finding.approvedBy} through a review request over the staged tree; Git Guard applies that signature at commit.`
        : '';
}

export function buildVcaExplanationViewModel(response = {}) {
    const validation = isObject(response?.validation) ? response.validation : {};
    const findings = Array.isArray(validation.findings)
        ? validation.findings.map(normalizeVcaFinding)
        : [];
    const findingPriority = {
        blocked: 0,
        acknowledgment_required: 1,
        warning: 2,
        deferred: 3
    };
    findings.sort((left, right) =>
        (findingPriority[left.status] ?? 4) - (findingPriority[right.status] ?? 4));
    const count = (key, status) => {
        const supplied = Number(validation[key]);
        return Number.isFinite(supplied)
            ? Math.max(0, Math.trunc(supplied))
            : findings.filter(finding => finding.status === status).length;
    };
    const stopCount = count('stopCount', 'blocked');
    const commitCount = count('commitCount', 'acknowledgment_required');
    const warningCount = count('warningCount', 'warning');
    const deferredCount = count('deferredCount', 'deferred');
    const stagedFileCount = Math.max(0, Number.parseInt(validation.stagedFileCount, 10) || 0);
    const applicableRuleCount = Math.max(0, Number.parseInt(validation.applicableRuleCount, 10) || 0);
    let outcome = String(validation.outcome || '').trim().toLowerCase();
    if (!outcome) {
        outcome = response?.success === false ? 'error' : 'passed';
    }

    let tone = 'success';
    let icon = 'fa-circle-check';
    let title = 'Your changes satisfy your VCA rules';
    let message = applicableRuleCount > 0
        ? `${stagedFileCount} changed file${stagedFileCount === 1 ? '' : 's'} passed ${applicableRuleCount} applicable rule${applicableRuleCount === 1 ? '' : 's'}.`
        : 'No VCA violations were found in your uncommitted changes.';

    if (outcome === 'blocked') {
        tone = 'danger';
        icon = 'fa-circle-xmark';
        title = `Commit blocked — ${stopCount || findings.length} issue${(stopCount || findings.length) === 1 ? ' needs' : 's need'} attention`;
        message = 'Fix the items below, or ask your agent to request a signed exception with a reason. Approval applies only to the staged changes.';
    } else if (outcome === 'attention') {
        tone = 'warning';
        icon = 'fa-triangle-exclamation';
        if (commitCount > 0) {
            title = `${commitCount} commit acknowledgment${commitCount === 1 ? '' : 's'} required`;
            message = warningCount > 0
                ? `The commit-message hook will require the listed acknowledgment${commitCount === 1 ? '' : 's'}; ${warningCount} additional warning${warningCount === 1 ? '' : 's'} will not block.`
                : 'Fix each item, or include its exact token and a meaningful reason in the final commit message.';
        } else {
            title = `${warningCount || findings.length} warning${(warningCount || findings.length) === 1 ? '' : 's'} to review`;
            message = 'These findings will not block the commit, but they may point to work worth addressing.';
        }
    } else if (outcome === 'empty') {
        tone = 'info';
        icon = 'fa-circle-info';
        title = 'No uncommitted changes to validate';
        message = 'Your working tree matches the last commit. Change a file, then run validation again.';
    } else if (outcome === 'error') {
        tone = 'danger';
        icon = 'fa-circle-exclamation';
        title = 'Validation could not finish';
        message = 'The validator itself failed; this does not necessarily mean your code violated a rule. Review the raw details below.';
    } else if (deferredCount > 0) {
        tone = 'info';
        icon = 'fa-clock';
        title = 'Pre-commit rules passed';
        message = `${deferredCount} check${deferredCount === 1 ? '' : 's'} will run later against the final commit message.`;
    }

    const stats = [
        { value: stagedFileCount, label: 'Changed' },
        { value: applicableRuleCount, label: 'Rules' },
        { value: findings.length, label: 'Findings' }
    ];
    const fixBriefLines = [
        `VCA VALIDATION: ${title}`,
        message,
        ...findings.flatMap((finding, index) => [
            '',
            `${index + 1}. [${finding.label}] ${finding.rule}`,
            finding.sourcePath ? `Rule source: ${finding.sourcePath}` : null,
            `Why it failed: ${finding.reason}`,
            `What to do next: ${finding.guidance}`,
            finding.acknowledgment ? `Acknowledgment: ${finding.acknowledgment} Reason: <explain why this is acceptable>` : null,
            finding.approvedBy ? describeStoredApproval(finding) : null
        ].filter(Boolean))
    ];

    return {
        outcome,
        tone,
        icon,
        title,
        message,
        stats,
        findings,
        actionable: outcome === 'blocked' || outcome === 'attention' || outcome === 'error',
        fixBrief: fixBriefLines.join('\n')
    };
}

export function buildProjectHealthFixPrompt(scope = 'all', {
    vcaFixBrief = '',
    codeAnalyzerResponse = null
} = {}) {
    const normalizedScope = ['rules', 'quality', 'all'].includes(String(scope).toLowerCase())
        ? String(scope).toLowerCase()
        : 'all';
    const includeRules = normalizedScope === 'rules' || normalizedScope === 'all';
    const includeQuality = normalizedScope === 'quality' || normalizedScope === 'all';
    const lines = [
        'Work on this repository as a focused project-health repair task.',
        'Read and follow every applicable AGENTS.md and vc.rules.md instruction before changing files.',
        'Use the VibeRails MCP tools already configured in this terminal when they help. validate_vca checks the staged snapshot, so also inspect the current working tree before you finish.'
    ];

    if (includeRules) {
        lines.push(
            '',
            'RULES',
            'Check the current changes against the repository VCA policies and fix the violations in the code. Do not weaken, delete, or bypass a rule merely to make validation pass.'
        );
        const rawBrief = String(vcaFixBrief || '').trim();
        const brief = rawBrief.length > 18_000
            ? `${rawBrief.slice(0, 18_000)}\n[Additional VCA findings omitted from this launch prompt; re-run validation to inspect them.]`
            : rawBrief;
        lines.push(brief || 'No saved VCA finding brief is available. Run the relevant VibeRails validation and inspect vc.rules.md directly.');
    }

    if (includeQuality) {
        lines.push(
            '',
            'CODE QUALITY',
            'Improve the changed code, prioritizing critical and warning maintainability signals. Do not ignore files or suppress findings unless there is a clear, documented reason.'
        );

        if (codeAnalyzerResponse) {
            const model = buildCodeAnalyzerDashboardModel(codeAnalyzerResponse);
            const score = model.health === null ? 'not rated' : `${Math.round(model.health * 10) / 10}/100`;
            lines.push(`Latest VibeRails scan: grade ${model.qualityGrade}, health ${score}, ${model.analyzedFileCount} analyzed file${model.analyzedFileCount === 1 ? '' : 's'}.`);

            const categories = [...model.categories]
                .filter(category => Number.isFinite(category.concern))
                .sort((left, right) => right.concern - left.concern)
                .slice(0, 5)
                .map(category => `${category.name} (${Math.round(category.concern)} risk)`);
            if (categories.length) lines.push(`Highest-risk categories: ${categories.join(', ')}.`);

            const files = [...model.files]
                .filter(file => Number.isFinite(file.concern) && file.concern >= 55)
                .sort((left, right) => right.concern - left.concern)
                .slice(0, 8)
                .map(file => `${file.path} (${Math.round(file.concern)} risk)`);
            if (files.length) lines.push(`Files needing attention: ${files.join(', ')}.`);

            const scanOutput = String(codeAnalyzerResponse?.output || '').trim();
            if (scanOutput) {
                const boundedOutput = scanOutput.length > 6_000
                    ? `${scanOutput.slice(0, 6_000)}\n[Additional scan output omitted.]`
                    : scanOutput;
                lines.push(`Latest scan notes:\n${boundedOutput}`);
            }
        } else {
            lines.push('No saved Code quality scan is available. Inspect the changed source files and run the repository quality tooling before deciding what to change.');
        }
    }

    lines.push(
        '',
        'Make the fixes, run the relevant tests, and re-run validation or quality checks. Finish with a concise summary of what changed and any remaining issues.'
    );
    return lines.join('\n');
}

/** One line for the Code quality header: when the scan ran, how many files it analyzed, how long it took. */
export function describeCodeAnalyzerScan(response, now = Date.now()) {
    if (!response || response.success === false) return '';
    const parts = [];
    const started = Date.parse(response.startedUtc);
    const age = Number.isFinite(started) ? Math.max(0, now - started) : NaN;
    const minutes = Math.round(age / 60_000), hours = Math.round(age / 3_600_000);
    parts.push(!Number.isFinite(age) ? 'Scanned' : age < 45_000 ? 'Scanned just now' : minutes < 60 ? `Scanned ${minutes} min ago`
        : hours < 24 ? `Scanned ${hours} h ago` : `Scanned ${Math.round(hours / 24)} d ago`);
    const files = Number(response.analyzedFileCount);
    if (Number.isInteger(files) && files >= 0) parts.push(`${files} ${files === 1 ? 'file' : 'files'}`);
    const duration = Number(response.durationMs);
    if (Number.isFinite(duration) && duration >= 0) parts.push(duration < 1000 ? `${Math.round(duration)} ms` : `${(duration / 1000).toFixed(1)} s`);
    return parts.join(' · ');
}

export class RuleController {
    constructor(app) {
        this.app = app;
        this.viewRoot = null;
        this.vcaConsole = null;
        this.codeAnalyzerConsole = null;
        this.lastVcaFixBrief = '';
        this.hookStatus = null;
        this.preflightState = createGitPreflightState();
        this.preflightRunner = null;
        this.focusedMode = false;
        // The mounted report owns its graph, details panel, observers and request lifetime.
        this.codeReportViewer = null;
        // The Quality workspace is remounted each time the user navigates away and back. Keep the
        // most recent MintLint response so remounting can restore it without starting another
        // scan. A manual scan (or an ignore/restore that deliberately rescans) replaces this.
        this.codeAnalyzerCache = null;
        this.codeAnalyzerScanInProgress = null;
        // Scan scope survives leaving and remounting Quality, so a rescan started before
        // the scope controls are restored replays the last choice.
        this.lastAnalyzerUnpushed = false;
        this.lastAnalyzerFullScan = false;
        this.disposeHealthFixPickers = null;
        this.healthFixLaunching = false;
        this.hookStatusRequestId = 0;
    }

    loadCheckViolations() {
        return this.loadGitGuard({ focused: false });
    }

    loadFocusedGitGuard() {
        return this.loadGitGuard({ focused: true });
    }

    attachRulesOverview(root) {
        this.unload();
        this.focusedMode = false;
        this.viewRoot = root;
        this.bindGuardControls(root);
        this.bindValidationControls(root);
        this.bindProjectHealthControls(root);
        this.bindActionMenuAutoClose(root);
        this.renderRuleInventorySummary();
        void this.runRulesOverviewChecks(root);
    }

    // The repository map needs nothing the Quality view waits for (hook status, the scan), so its
    // request leaves with the navigation itself. A map this page already has is kept.
    prefetchCodeQuality() {
        if (this.app.data?.isInGit !== false) prefetchCodeGraph(this.app);
    }

    attachCodeQualityOverview(root) {
        this.unload();
        this.focusedMode = false;
        this.viewRoot = root;
        const reportHost = root.querySelector('[data-code-analyzer-report]');
        this.codeReportViewer = reportHost ? new CodeReportViewer(reportHost, this.app, {
            getSourceScope: () => this.lastAnalyzerUnpushed ? 'unpushed' : 'working-tree',
            getWorkingDirectory: () => this.hookStatus?.repositoryPath || this.app.data?.configs?.rootPath || null,
            onIgnoreFile: (file, onReturn) => this.promptIgnoreAnalyzerFile({ path: file.file }, onReturn)
        }) : null;
        this.bindCodeQualityControls(root);
        this.bindProjectHealthControls(root);
        this.bindActionMenuAutoClose(root);
        void this.runCodeQualityOverviewChecks(root);
    }

    bindProjectHealthControls(root) {
        this.disposeHealthFixPickers?.();
        this.disposeHealthFixPickers = mountProjectHealthFixPickers(this.app, root);

        root.querySelectorAll('[data-action="launch-health-fix"]').forEach(button => {
            button.addEventListener('click', () => this.launchProjectHealthFix(button.dataset.fixScope));
        });

        root.querySelectorAll('[data-action="toggle-health-details"]').forEach(button => {
            button.addEventListener('click', () => {
                const details = root.querySelector(`[data-health-details="${button.dataset.healthTarget}"]`);
                if (details) this.setHealthDetailsExpanded(button.dataset.healthTarget, details.hidden);
            });
        });
        this.app.bindAction(root, '[data-action="toggle-code-analyzer-log"]', () => this.toggleCodeAnalyzerLog());
        this.app.bindAction(root, '[data-action="toggle-map-coverage"]', () => this.codeReportViewer?.toggleDiagnostics());
        this.app.bindAction(root, '[data-action="toggle-scan-guide"]', () => this.toggleScanGuide());
    }

    setHealthDetailsExpanded(target, expanded) {
        const details = this.query(`[data-health-details="${target}"]`);
        if (!details) return;
        details.hidden = !expanded;
        this.query(`[data-action="toggle-health-details"][data-health-target="${target}"]`)?.setAttribute('aria-expanded', String(expanded));
        this.query(`[data-health-card="${target}"]`)?.classList?.toggle('is-expanded', expanded);
    }

    toggleCodeAnalyzerLog() {
        const log = this.query('[data-code-analyzer-log]');
        if (!log) return;
        const show = log.hidden;
        log.hidden = !show;
        if (show) {
            log.open = true;
            log.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' });
        }
    }

    // The guide opens between the Quality bar and the map; the viewer measures the remaining
    // space for the map, also accounting for the scan log below it.
    toggleScanGuide() {
        const guide = this.query('[data-code-analyzer-guide]');
        if (!guide) return;
        const show = guide.hidden;
        guide.hidden = !show;
        this.query('[data-action="toggle-scan-guide"]')?.setAttribute('aria-expanded', String(show));
    }

    renderRuleInventorySummary() {
        const agents = Array.isArray(this.app.data?.agents) ? this.app.data.agents : [];
        const rules = agents.flatMap(agent => Array.isArray(agent?.rules) ? agent.rules : []);
        const stopCount = rules.filter(rule => String(rule?.enforcement || '').toUpperCase() === 'STOP').length;
        this.setText('[data-rule-file-count]', agents.length);
        this.setText('[data-rule-count]', rules.length);
        this.setText('[data-stop-rule-count]', stopCount);
    }

    setRulesCardStatus({ tone = 'neutral', icon = 'fa-circle-info', title = '', message = '' } = {}) {
        const status = this.query('[data-rules-card-status]');
        const card = this.query('[data-health-card="rules"]');
        if (status) status.dataset.tone = tone;
        if (card) card.dataset.tone = tone;
        const iconElement = this.query('[data-rules-card-icon]');
        if (iconElement) iconElement.className = `fa-solid ${icon}`;
        this.setText('[data-rules-card-title]', title);
        this.setText('[data-rules-card-message]', message);
    }

    async runRulesOverviewChecks(root) {
        await this.refreshHookStatus();
        if (this.viewRoot !== root || !this.hookStatus?.inGitRepo) return false;
        await this.runHookPreview();
        return true;
    }

    // Restores the last scan from cache so leaving and returning to Quality never
    // re-runs MintLint; a genuinely fresh visit starts one scan. A scan already in flight
    // renders into whichever overview is mounted when it completes.
    async runCodeQualityOverviewChecks(root) {
        await this.refreshHookStatus();
        if (this.viewRoot !== root) return false;
        if (!this.hookStatus?.inGitRepo) {
            this.codeReportViewer?.setError('Code quality needs a Git repository. Open a project repository, then return here to scan its changed source files.');
            return false;
        }

        const repositoryPath = this.hookStatus?.repositoryPath;
        const scanInFlight = Boolean(this.codeAnalyzerScanInProgress)
            && this.codeAnalyzerScanInProgress.repositoryPath === repositoryPath;
        const restoreCachedAnalyzer = this.restoreCodeAnalyzerCache() || scanInFlight;
        // A first scan still running from the previous mount renders here when it completes.
        if (scanInFlight && !this.codeAnalyzerCache) this.renderCodeAnalyzerLoading();
        if (!restoreCachedAnalyzer) await this.runCodeAnalyzer();
        return true;
    }

    restoreCodeAnalyzerCache() {
        const cache = this.codeAnalyzerCache;
        if (!cache || cache.repositoryPath !== this.hookStatus?.repositoryPath) return false;

        this.lastAnalyzerUnpushed = cache.unpushed;
        this.lastAnalyzerFullScan = cache.fullScan === true;
        // Quality owns the toggle; show it the scope the cached scan actually used.
        const fullScanToggle = this.query('[data-code-analyzer-full-scan]');
        if (fullScanToggle) fullScanToggle.checked = this.lastAnalyzerFullScan;
        this.analyzerIgnores = cache.ignoredFiles;
        if (cache.response) this.codeAnalyzerConsole?.complete(cache.response);
        else this.codeAnalyzerConsole?.fail(cache.error || 'The previous code quality scan failed. Scan again to retry.');
        this.renderCodeAnalyzerSummary(cache.response);
        return true;
    }

    // Composition kept for the Git Guard views, which host all three concerns on one
    // root. Rules and Quality bind their own concerns separately. Every binder tolerates
    // absent hosts.
    bindHookControls(root) {
        this.bindGuardControls(root);
        this.bindValidationControls(root);
        this.bindCodeQualityControls(root);
        this.bindActionMenuAutoClose(root);
    }

    bindGuardControls(root) {
        this.app.bindAction(root, '[data-action="toggle-hooks"]', () => this.toggleHooks());
        this.app.bindAction(root, '[data-action="install-hooks"]', () => this.installHooks());
        this.app.bindAction(root, '[data-action="uninstall-hooks"]', () => this.confirmUninstallHooks());
    }

    bindValidationControls(root) {
        this.app.bindAction(root, '[data-action="run-hook-preview"]', () => this.runHookPreview());
        this.app.bindAction(root, '[data-action="copy-hook-output"]', () => this.copyHookOutput());
        this.app.bindAction(root, '[data-action="clear-hook-output"]', () => this.clearHookOutput());
        this.app.bindAction(root, '[data-action="open-fix-terminal"]', () => this.openFixTerminal());
        this.app.bindAction(root, '[data-action="copy-fix-brief"]', () => this.copyVcaFixBrief());
        this.vcaConsole = new VcaConsole(root.querySelector('[data-vca-console]'));
    }

    bindCodeQualityControls(root) {
        this.app.bindAction(root, '[data-action="run-code-analyzer"]', () => this.runCodeAnalyzer());
        this.app.bindAction(root, '[data-action="run-code-analyzer-unpushed"]', () => this.runCodeAnalyzer({ unpushed: true }));
        this.app.bindAction(root, '[data-action="copy-code-analyzer-output"]', () => this.copyCodeAnalyzerOutput());
        this.app.bindAction(root, '[data-action="clear-code-analyzer-output"]', () => this.clearCodeAnalyzerOutput());
        this.app.bindAction(root, '[data-action="manage-analyzer-ignores"]', () => this.openAnalyzerExclusions());
        this.codeAnalyzerConsole = new VcaConsole(root.querySelector('[data-code-analyzer-console]'), {
            defaultMessage: 'Code quality scan ready.\nChange a supported source file, then run the scan.',
            runningMessage: 'Analyzing working-tree source changes…',
            failureMessage: 'The code quality scan could not be completed.',
            failureMeta: 'Code quality scan failed'
        });
    }

    // Any click inside an action menu closes the menu it came from.
    bindActionMenuAutoClose(root) {
        root.querySelectorAll('.rules-action-menu [data-action]').forEach(button => {
            button.addEventListener('click', () => button.closest('details')?.removeAttribute('open'));
        });
    }

    loadGitGuard({ focused = false } = {}) {
        this.unload();
        const content = document.getElementById('app-content');
        if (!content) return;

        this.focusedMode = focused;
        this.preflightState = createGitPreflightState();
        content.innerHTML = '';
        const fragment = this.app.cloneTemplate('check-violations-template');
        const root = fragment.querySelector('[data-view="check-violations"]');

        if (root) {
            this.viewRoot = root;
            root.dataset.mode = focused ? 'focused' : 'dashboard';
            // Back is handled once by app.js's global delegated action listener.
            this.app.bindAction(root, '[data-action="run-git-preflight"]', () => this.runGitPreflight());
            this.app.bindAction(root, '[data-action="cancel-git-preflight"]', () => this.cancelGitPreflight());
            this.app.bindAction(root, '[data-action="exit-git-guard"]', () => this.exitToDashboard());
            this.app.bindAction(root, '[data-action="open-hook-console"]', () => this.openHookConsole());
            this.bindHookControls(root);
        }

        content.appendChild(fragment);
        this.renderPreflightState();
        this.refreshHookStatus();
        if (focused && root) {
            // The once-gate belongs to this rendered view, not the controller lifetime. Capturing
            // the root also prevents an autorun queued by a view that was immediately replaced.
            const autorunFocusedPreflight = createAutorunOnce(() => {
                if (this.viewRoot === root && this.focusedMode) this.runGitPreflight();
            });
            autorunFocusedPreflight();
        }
    }

    unload() {
        this.hookStatusRequestId += 1;
        clearInterval(this.scanMetaTimer);
        this.scanMetaTimer = null;
        this.disposeHealthFixPickers?.();
        this.disposeHealthFixPickers = null;
        this.preflightRunner?.cancel();
        this.preflightRunner = null;
        this.codeReportViewer?.destroy();
        this.codeReportViewer = null;
        this.viewRoot = null;
        this.vcaConsole = null;
        this.codeAnalyzerConsole = null;
        this.lastVcaFixBrief = '';
    }

    exitToDashboard() {
        try {
            const url = new URL(window.location.href);
            url.pathname = '/';
            url.searchParams.delete('view');
            window.history.replaceState({}, document.title, url.toString());
        } catch {
            // Navigation still works when an embedded host does not expose History.
        }
        this.app.navigate('dashboard', {}, { resetStack: true });
    }

    /**
     * Opens the real pre-commit hook popup for this repository. This page already renders the
     * same run as HTML; the console is what a commit actually shows, so it is worth being able
     * to look at it — and to run the staged checks by hand — without making a commit first.
     */
    async openHookConsole() {
        const button = this.query('[data-action="open-hook-console"]');
        this.setButtonBusy(button, true, 'Opening…');

        try {
            const response = await this.app.apiCall(
                '/api/v1/git/preflight/console', 'POST', null, { showLoading: false });
            const succeeded = response?.success === true;
            const message = response?.message || 'Hook console launch finished.';
            this.setHookConsoleMessage(message);
            this.app.showToast(
                succeeded ? 'Hook Console Opened' : 'Hook Console Unavailable',
                message,
                succeeded ? 'success' : 'error');
        } catch (error) {
            const message = `Could not open the hook console: ${error.message}`;
            this.setHookConsoleMessage(message);
            this.app.showError(message);
        } finally {
            this.setButtonBusy(button, false);
        }
    }

    setHookConsoleMessage(message) {
        const target = this.query('[data-hook-console-message]');
        if (target) target.textContent = String(message ?? '');
    }

    async refreshHookStatus() {
        const requestId = ++this.hookStatusRequestId;
        const root = this.viewRoot;
        this.setHookStatusLoading(true);

        try {
            const status = await this.app.apiCall('/api/v1/hooks/status', 'GET', null, { showLoading: false });
            if (requestId !== this.hookStatusRequestId || this.viewRoot !== root) return;
            this.renderHookStatus(status);
        } catch (error) {
            if (requestId !== this.hookStatusRequestId || this.viewRoot !== root) return;
            this.renderHookStatus({
                inGitRepo: false,
                isInstalled: false,
                message: error?.message || 'Unable to check hook status'
            }, true);
        }
    }

    async installHooks() {
        const button = this.query('[data-action="install-hooks"]') || this.query('[data-action="toggle-hooks"]');
        this.setButtonBusy(button, true, this.hookStatus?.needsRepair ? 'Repairing…' : 'Installing…');
        this.setHookActionButtonsDisabled(true);

        try {
            let response = await this.app.apiCall('/api/v1/hooks/install', 'POST', null, { showLoading: false });
            if (response?.requiresConfirmation === true && response.hooksPath) {
                // core.hooksPath is outside .git (a global or checked-in hooks folder). The
                // server wrote nothing; retry only for the exact directory the user approved.
                if (!await this.confirmExternalHooksPath(response.hooksPath)) {
                    this.app.showToast('Hook Install Cancelled', 'No hooks were installed.', 'info');
                    this.vcaConsole?.report('[info] Hook install cancelled: core.hooksPath is outside .git.', {
                        tone: 'warning',
                        state: 'Setup cancelled',
                        meta: response.hooksPath
                    });
                    await this.refreshHookStatus();
                    return;
                }
                response = await this.app.apiCall(
                    `/api/v1/hooks/install?confirmHooksPath=${encodeURIComponent(response.hooksPath)}`,
                    'POST', null, { showLoading: false });
            }
            const succeeded = response?.success === true;
            const responseMessage = response?.message || 'Git hook setup finished.';
            this.app.showToast(
                succeeded ? (this.hookStatus?.needsRepair ? 'Hooks Repaired' : 'Hooks Installed') : 'Hook Install Failed',
                responseMessage,
                succeeded ? 'success' : 'error');
            this.vcaConsole?.report(`${succeeded ? '[pass]' : '[error]'} ${responseMessage}`, {
                tone: succeeded ? 'success' : 'danger',
                state: succeeded ? 'Setup complete' : 'Setup failed',
                meta: responseMessage
            });
            await this.refreshHookStatus();
        } catch (error) {
            this.app.showError(`Failed to install hooks: ${error.message}`);
            this.vcaConsole?.report(`[error] Failed to install hooks: ${error.message}`, {
                tone: 'danger',
                state: 'Setup failed',
                meta: 'Hook installation failed'
            });
            await this.refreshHookStatus();
        } finally {
            this.setButtonBusy(button, false);
        }
    }

    async uninstallHooks() {
        const button = this.query('[data-action="uninstall-hooks"]') || this.query('[data-action="toggle-hooks"]');
        this.setButtonBusy(button, true, 'Removing…');
        this.setHookActionButtonsDisabled(true);

        try {
            const response = await this.app.apiCall('/api/v1/hooks', 'DELETE', null, { showLoading: false });
            const succeeded = response?.success === true;
            const responseMessage = response?.message || 'Git hook removal finished.';
            this.app.showToast(
                succeeded ? 'Hooks Removed' : 'Hook Removal Failed',
                responseMessage,
                succeeded ? 'info' : 'error');
            this.vcaConsole?.report(`${succeeded ? '[pass]' : '[error]'} ${responseMessage}`, {
                tone: succeeded ? 'success' : 'danger',
                state: succeeded ? 'Hooks removed' : 'Removal failed',
                meta: responseMessage
            });
            await this.refreshHookStatus();
        } catch (error) {
            this.app.showError(`Failed to remove hooks: ${error.message}`);
            this.vcaConsole?.report(`[error] Failed to remove hooks: ${error.message}`, {
                tone: 'danger',
                state: 'Removal failed',
                meta: 'Hook removal failed'
            });
            await this.refreshHookStatus();
        } finally {
            this.setButtonBusy(button, false);
        }
    }

    async toggleHooks() {
        if (!this.hookStatus?.inGitRepo) return;
        if (this.hookStatus.isInstalled && !this.hookStatus.needsRepair) {
            this.confirmUninstallHooks();
            return;
        }
        await this.installHooks();
    }

    confirmExternalHooksPath(hooksPath) {
        return confirmDialog({
            title: 'Install hooks outside this repository?',
            message: `Git runs this repository's hooks from ${hooksPath}, which is outside its .git directory. `
                + 'Other repositories or checked-in hook scripts may use that folder. VibeRails will add its '
                + 'hooks there and move any hook it cannot combine aside as a .viberails-chain file.',
            confirmLabel: 'Install there',
            danger: true
        });
    }

    confirmUninstallHooks() {
        const needsRepair = this.hookStatus?.needsRepair === true;
        const heading = needsRepair
            ? 'Remove the broken Git Guard hooks?'
            : 'Are you sure you want to remove this protection?';
        const explanation = needsRepair
            ? 'VibeRails will remove its managed sections from pre-commit, prepare-commit-msg, commit-msg and post-commit instead of trying to repair them.'
            : 'Git Guard runs VCA and commit-message checks before Git creates a commit. Turning it off removes those automatic safeguards.';

        this.app.showModal(needsRepair ? 'Remove Git Guard?' : 'Keep Git Guard enabled?', `
            <div class="git-guard-uninstall-warning">
                <div class="git-guard-uninstall-warning-icon" aria-hidden="true">
                    <i class="fa-solid fa-shield-halved"></i>
                </div>
                <div>
                    <h5>${heading}</h5>
                    <p>${explanation}</p>
                    <p>Other Git hook content is preserved. Startup will not reinstall Git Guard in this repository unless you explicitly install it again.</p>
                    <p class="mb-0"><strong>You can still run either check manually from this page.</strong></p>
                </div>
            </div>
            <div class="d-flex flex-wrap gap-2 justify-content-end mt-4">
                <button type="button" class="btn btn-outline-danger" data-action="confirm-uninstall-hooks">
                    Remove Git Guard
                </button>
                <button type="button" class="btn btn-primary" data-action="close-modal">
                    <i class="fa-solid fa-shield-halved me-1" aria-hidden="true"></i>
                    Keep Git Guard
                </button>
            </div>
        `);

        document.getElementById('modal-container')
            ?.querySelector('[data-action="confirm-uninstall-hooks"]')
            ?.addEventListener('click', async () => {
                this.app.closeModal();
                await this.uninstallHooks();
            }, { once: true });
    }

    renderHookStatus(status, isError = false) {
        const viewModel = normalizeHookStatus(status, { isError });
        this.hookStatus = viewModel;

        const health = this.query('[data-hook-health]');
        const badge = this.query('[data-hook-status-badge]');
        const installButton = this.query('[data-action="install-hooks"]');
        const uninstallButton = this.query('[data-action="uninstall-hooks"]');
        const toggleButton = this.query('[data-action="toggle-hooks"]');
        const previewButton = this.query('[data-action="run-hook-preview"]');
        const analyzerButton = this.query('[data-action="run-code-analyzer"]');

        if (health) {
            health.setAttribute('aria-busy', 'false');
            health.dataset.tone = viewModel.tone;
        }
        if (badge) {
            badge.dataset.tone = viewModel.tone;
            badge.textContent = viewModel.badge;
        }
        this.setText('[data-hook-status-title]', viewModel.title);
        this.setText('[data-hook-status-message]', viewModel.message);
        this.renderHookDetail('pre-commit', viewModel.preCommit);
        this.renderHookDetail('prepare-commit-message', viewModel.prepareCommitMessage);
        this.renderHookDetail('commit-message', viewModel.commitMessage);
        this.renderHookDetail('post-commit', viewModel.postCommit);
        this.renderOptionalValue('[data-hook-repository-row]', '[data-hook-repository-path]', viewModel.repositoryPath);
        this.renderOptionalValue('[data-hook-path-row]', '[data-hook-path]', viewModel.hooksPath);
        this.renderOptionalValue('[data-hook-auto-install-row]', '[data-hook-auto-install]', viewModel.autoInstall);
        const hookDetails = this.query('[data-hook-details]');
        if (hookDetails) {
            hookDetails.hidden = !(viewModel.repositoryPath || viewModel.hooksPath || viewModel.autoInstall);
        }

        if (installButton) {
            installButton.dataset.idleLabel = viewModel.installLabel;
            if (installButton.getAttribute('aria-busy') !== 'true') {
                this.setButtonLabel(installButton, viewModel.installLabel);
            }
            this.setButtonDisabled(installButton, viewModel.installDisabled);
        }
        if (uninstallButton?.hasAttribute('data-repair-only')) {
            uninstallButton.hidden = !viewModel.showRepairRemoval;
        }
        this.setButtonDisabled(uninstallButton, viewModel.uninstallDisabled);
        if (toggleButton) {
            const isOn = viewModel.isInstalled && !viewModel.needsRepair;
            const toggleLabel = isOn
                ? 'Turn Git Guard off'
                : viewModel.needsRepair ? 'Repair Git Guard' : 'Turn Git Guard on';
            toggleButton.setAttribute('aria-checked', String(isOn));
            toggleButton.dataset.tone = viewModel.tone;
            toggleButton.dataset.idleLabel = toggleLabel;
            if (toggleButton.getAttribute('aria-busy') !== 'true') {
                this.setButtonLabel(toggleButton, toggleLabel);
            }
            this.setButtonDisabled(toggleButton, !viewModel.inGitRepo || isError);
        }
        this.setButtonDisabled(previewButton, !viewModel.inGitRepo || isError);
        this.setButtonDisabled(analyzerButton, !viewModel.inGitRepo || isError);
        this.setButtonDisabled(this.query('[data-action="run-code-analyzer-unpushed"]'), !viewModel.inGitRepo || isError);
        this.setHealthFixButtonsDisabled(!viewModel.inGitRepo || isError);
        if (!viewModel.inGitRepo && this.query('[data-health-card="rules"]')) {
            this.setRulesCardStatus({
                tone: 'neutral',
                icon: 'fa-folder-open',
                title: 'Open a Git repository to check rules',
                message: 'Rule validation and Code quality need a local Git working tree.'
            });
        }
        if (this.preflightRunner?.isRunning) this.setHookMutationButtonsDisabled(true);
    }

    setHookStatusLoading(isLoading) {
        const health = this.query('[data-hook-health]');
        const badge = this.query('[data-hook-status-badge]');

        if (!isLoading) return;

        if (health) {
            health.setAttribute('aria-busy', 'true');
            health.dataset.tone = 'neutral';
        }
        if (badge) {
            badge.dataset.tone = 'neutral';
            badge.textContent = 'Checking';
        }
        this.setText('[data-hook-status-title]', 'Checking Git Guard');
        this.setText('[data-hook-status-message]', 'Inspecting the repository hook files…');
        this.renderHookDetail('pre-commit', { tone: 'neutral', label: 'Checking', message: 'Inspecting hook…' });
        this.renderHookDetail('prepare-commit-message', { tone: 'neutral', label: 'Checking', message: 'Inspecting hook…' });
        this.renderHookDetail('commit-message', { tone: 'neutral', label: 'Checking', message: 'Inspecting hook…' });
        this.renderHookDetail('post-commit', { tone: 'neutral', label: 'Checking', message: 'Inspecting hook…' });
        const uninstallButton = this.query('[data-action="uninstall-hooks"][data-repair-only]');
        if (uninstallButton) uninstallButton.hidden = true;
        this.setHookActionButtonsDisabled(true);
        this.setHealthFixButtonsDisabled(true);
    }

    setHookActionButtonsDisabled(disabled) {
        this.viewRoot?.querySelectorAll('[data-action="toggle-hooks"], [data-action="install-hooks"], [data-action="uninstall-hooks"], [data-action="run-hook-preview"], [data-action="run-code-analyzer"], [data-action="run-code-analyzer-unpushed"]')
            .forEach(button => {
                this.setButtonDisabled(button, disabled);
            });
    }

    setHealthFixButtonsDisabled(disabled) {
        this.viewRoot?.querySelectorAll?.('[data-action="launch-health-fix"]')
            .forEach(button => {
                const reason = button.dataset.fixScope === 'quality' ? this.getCodeQualityFixUnavailableReason() : '';
                this.setButtonDisabled(button, disabled || Boolean(reason));
                if (reason) button.setAttribute('title', reason);
                else button.removeAttribute('title');
            });
    }

    getCodeQualityFixUnavailableReason() {
        if (this.codeAnalyzerScanInProgress) return 'Wait for the code quality scan to finish.';
        const cache = this.codeAnalyzerCache;
        if (!cache?.response || cache.response.success === false
            || cache.repositoryPath !== this.hookStatus?.repositoryPath) {
            return 'Run a successful code quality scan before asking an agent to fix it.';
        }
        if (buildCodeAnalyzerSummary(cache.response).analyzedFileCount === 0) {
            return 'No changed source files to fix. Change a supported source file, then scan again.';
        }
        return '';
    }

    async runHookPreview() {
        const root = this.viewRoot;
        const button = this.query('[data-action="run-hook-preview"]');
        this.setButtonBusy(button, true, 'Refreshing…');
        this.setHookMutationButtonsDisabled(true);
        this.setConsoleUtilityButtonsDisabled(true);
        this.vcaConsole?.begin();
        this.renderVcaExplanationLoading();
        try {
            const response = await this.app.apiCall('/api/v1/hooks/preview', 'POST', null, { showLoading: false });
            if (this.viewRoot !== root) return;
            this.vcaConsole?.complete(response);
            this.renderVcaExplanation(response);
        } catch (error) {
            if (this.viewRoot !== root) return;
            this.vcaConsole?.fail(error);
            this.renderVcaExplanation({ success: false, status: 'error' });
        } finally {
            this.setButtonBusy(button, false);
            if (this.viewRoot === root) {
                this.setHookMutationButtonsDisabled(false);
                this.setConsoleUtilityButtonsDisabled(false);
            }
        }
    }

    /**
     * Runs the Code quality scan. The default scope is the working tree (staged +
     * unstaged + untracked changes); pass { unpushed: true } to swap it for the
     * committed-but-not-pushed scope (diff @{upstream}..HEAD).
     */
    async runCodeAnalyzer({ unpushed = false } = {}) {
        const repositoryPath = this.hookStatus?.repositoryPath;
        if (this.codeAnalyzerScanInProgress
            && this.codeAnalyzerScanInProgress.repositoryPath === repositoryPath) return false;

        const flight = this.codeAnalyzerScanInProgress = { repositoryPath };
        this.setHealthFixButtonsDisabled(!this.hookStatus?.inGitRepo);
        // Remember the scope so ignore/restore rescans replay it instead of silently reverting to
        // the working-tree scope, and so the source pane can request the matching revision.
        this.lastAnalyzerUnpushed = unpushed === true;
        // The full-scan toggle only exists while Quality is mounted. A scan started without
        // it must replay the remembered choice instead of quietly falling back off.
        const fullScanToggle = this.query('[data-code-analyzer-full-scan]');
        const fullScan = fullScanToggle ? fullScanToggle.checked === true : this.lastAnalyzerFullScan === true;
        this.lastAnalyzerFullScan = fullScan;
        const button = unpushed
            ? this.query('[data-action="run-code-analyzer-unpushed"]')
            : this.query('[data-action="run-code-analyzer"]');
        this.setButtonBusy(button, true, unpushed ? 'Scanning…' : 'Refreshing…');
        this.setCodeAnalyzerUtilityButtonsDisabled(true);
        this.codeAnalyzerConsole?.begin('code quality');
        this.renderCodeAnalyzerLoading();

        try {
            // Build the query string. scope=unpushed takes precedence over the default
            // working-tree scope; fullScan is independent and can be combined with either.
            const params = [];
            if (fullScan) params.push('fullScan=true');
            if (unpushed) params.push('scope=unpushed');
            const query = params.length ? `?${params.join('&')}` : '';
            const [response] = await Promise.all([
                this.app.apiCall(
                    `/api/v1/code-analyzer${query}`,
                    'POST', null, { showLoading: false }),
                this.fetchAnalyzerIgnores()
            ]);
            if (this.codeAnalyzerScanInProgress !== flight) return false;
            this.codeAnalyzerConsole?.complete(response);
            this.codeAnalyzerCache = {
                repositoryPath,
                response,
                ignoredFiles: this.analyzerIgnores || [],
                unpushed,
                fullScan
            };
            this.renderCodeAnalyzerSummary(response);
        } catch (error) {
            if (this.codeAnalyzerScanInProgress !== flight) return false;
            this.codeAnalyzerConsole?.fail(error);
            // A failed automatic scan should not repeat every time this view remounts. The user
            // can retry it with the refresh button after addressing the reported problem.
            this.codeAnalyzerCache = {
                repositoryPath,
                response: null,
                error: error?.message,
                ignoredFiles: this.analyzerIgnores || [],
                unpushed,
                fullScan
            };
            this.renderCodeAnalyzerSummary(null);
        } finally {
            if (this.codeAnalyzerScanInProgress === flight) {
                this.codeAnalyzerScanInProgress = null;
            }
            this.setButtonBusy(button, false);
            this.setCodeAnalyzerUtilityButtonsDisabled(false);
            this.setHealthFixButtonsDisabled(!this.hookStatus?.inGitRepo);
        }
    }

    renderCodeAnalyzerLoading() {
        this.renderCodeAnalyzerMeta(null);
        this.codeReportViewer?.setLoading();
    }

    // "Scanned 3 min ago · 10 files · 4.2 s" beside the scan controls; the age refreshes while mounted.
    renderCodeAnalyzerMeta(response) {
        clearInterval(this.scanMetaTimer);
        this.scanMetaTimer = null;
        const host = this.query('[data-code-analyzer-meta]');
        if (!host) return;
        host.textContent = describeCodeAnalyzerScan(response);
        if (!host.textContent) return;
        this.scanMetaTimer = setInterval(() => {
            if (host.isConnected) host.textContent = describeCodeAnalyzerScan(response);
            else this.renderCodeAnalyzerMeta(null);
        }, 60_000);
    }

    renderCodeAnalyzerSummary(response) {
        this.setHealthFixButtonsDisabled(!this.hookStatus?.inGitRepo);
        this.renderCodeAnalyzerMeta(response);
        if (!response || response.success === false) {
            this.codeReportViewer?.setError(this.codeAnalyzerCache?.error || response?.output
                || 'Code quality could not be scored. Open Technical details, then scan again.');
            return;
        }
        if (buildCodeAnalyzerSummary(response).analyzedFileCount === 0) {
            this.codeAnalyzerConsole?.write(response.output || 'Scan complete. No changed source files to analyze.');
            this.codeAnalyzerConsole?.finishStream({
                tone: 'neutral', state: 'Complete', meta: 'Scan complete · No changed source files'
            });
        }
        void this.codeReportViewer?.setResponse(response);
    }

    // Scan policy stays on Quality, outside the report inspector.
    async openAnalyzerExclusions() {
        const root = this.viewRoot;
        const ignored = await this.fetchAnalyzerIgnores();
        if (this.viewRoot !== root || !root) return;
        const files = this.codeAnalyzerCache?.response?.report?.files || [];
        const esc = value => this.app.escapeHtml(String(value || ''));
        this.app.showModal('Code quality scan exclusions', `
            <p>Exclude files or folders from future scans. Restore an exclusion to include it again.</p>
            <h3 class="h6">Excluded paths</h3>
            ${ignored.length ? ignored.map((entry, i) => `<div class="d-flex align-items-center gap-2 mb-2"><code class="flex-grow-1">${esc(entry.path)}</code><button type="button" class="btn btn-sm btn-outline-secondary" data-restore-exclusion="${i}">Restore</button></div>`).join('') : '<p>No exclusions.</p>'}
            <h3 class="h6 mt-3">Files in the latest report</h3>
            ${files.map((file, i) => `<div class="d-flex flex-wrap align-items-center gap-2 mb-2"><code class="flex-grow-1">${esc(file.file)}</code><button type="button" class="btn btn-sm btn-outline-secondary" data-exclude-file="${i}">Exclude file</button><button type="button" class="btn btn-sm btn-outline-secondary" data-exclude-folder="${i}">Exclude folder</button></div>`).join('') || '<p>No report files.</p>'}
        `);
        const modal = document.getElementById('modal-container');
        const returnToExclusions = this.createAnalyzerExclusionsReturn();
        modal?.querySelectorAll('[data-restore-exclusion]').forEach(button => button.addEventListener('click', async () => {
            this.app.closeModal();
            await this.restoreAnalyzerFile(ignored[Number(button.dataset.restoreExclusion)]);
            returnToExclusions();
        }));
        modal?.querySelectorAll('[data-exclude-file]').forEach(button => button.addEventListener('click', () =>
            this.promptIgnoreAnalyzerFile({ path: files[Number(button.dataset.excludeFile)].file }, returnToExclusions)));
        modal?.querySelectorAll('[data-exclude-folder]').forEach(button => button.addEventListener('click', () =>
            this.promptIgnoreAnalyzerDirectory({ file: { path: files[Number(button.dataset.excludeFolder)].file } }, returnToExclusions)));
    }

    createAnalyzerExclusionsReturn() {
        const originRoot = this.viewRoot;
        const originView = this.app.currentView;
        return () => {
            if (this.viewRoot !== originRoot || this.app.currentView !== originView) return false;
            if (document.getElementById('modal-container')?.firstElementChild) return false;
            void this.openAnalyzerExclusions();
            return true;
        };
    }

    // ── Code quality ignore list ────────────────────────────────────────────

    async fetchAnalyzerIgnores() {
        try {
            const response = await this.app.apiCall(
                '/api/v1/code-analyzer/ignores', 'GET', null, { showLoading: false });
            this.analyzerIgnores = Array.isArray(response?.files) ? response.files : [];
        } catch {
            // The scan still renders without the list; ignore actions surface their own errors.
            this.analyzerIgnores = this.analyzerIgnores || [];
        }
        return this.analyzerIgnores;
    }

    promptIgnoreAnalyzerFile(file, onReturn = null) {
        const path = String(file?.path || '');
        if (!path) return;
        const safePath = this.app.escapeHtml(path);
        this.showAnalyzerIgnoreModal({
            title: 'Ignore this file?',
            intro: `<p class="analyzer-ignore-intro">
                    <code>${safePath}</code> will be removed from Code quality results until you
                    restore it from the Ignored files list.
                </p>`,
            confirmLabel: 'Ignore file',
            confirmIcon: 'fa-eye-slash',
            onReturn,
            onConfirm: (reasonKind, reasonText) =>
                this.ignoreAnalyzerFile(path, reasonKind, reasonText)
        });
    }

    /**
     * Directory ignore flow. Accepts either a single file (ignore its folder) or a
     * pre-deduplicated list of directory paths. The modal copy makes it clear this
     * is a directory rule that catches everything under the folder, not just the
     * file the user clicked.
     */
    promptIgnoreAnalyzerDirectory(payload, onReturn = null) {
        const directoryPaths = Array.isArray(payload?.directoryPaths) && payload.directoryPaths.length
            ? payload.directoryPaths.filter(Boolean)
            : (payload?.file ? [directoryOf(payload.file.path)] : []);
        const valid = directoryPaths.filter(p => p && p !== 'repository root');
        if (valid.length === 0) return;

        const label = valid.length === 1
            ? this.app.escapeHtml(valid[0])
            : `<strong>${this.app.escapeHtml(String(valid.length))}</strong> directories`;
        this.showAnalyzerIgnoreModal({
            title: valid.length === 1 ? 'Ignore this directory?' : `Ignore ${valid.length} directories?`,
            intro: `<p class="analyzer-ignore-intro">
                    <code>${label}</code> ${valid.length === 1 ? 'and everything underneath it' : 'and everything underneath them'}
                    will be removed from Code quality results until restored from the Ignored files list.
                </p>`,
            confirmLabel: valid.length === 1 ? 'Ignore directory' : `Ignore ${valid.length} directories`,
            confirmIcon: 'fa-folder-tree',
            onReturn,
            onConfirm: (reasonKind, reasonText) =>
                this.ignoreAnalyzerDirectories(valid, reasonKind, reasonText)
        });
    }

    /**
     * Shared reason-modal builder for the ignore flows. Renders the same reason
     * radiogroup + free-text field and calls onConfirm(reasonKind, reasonText)
     * when the user confirms. reasonKind is null for "no reason".
     */
    showAnalyzerIgnoreModal({ title, intro, confirmLabel, confirmIcon, onConfirm, onReturn = null }) {
        let confirming = false;
        this.app.showModal(title, `
            <div class="analyzer-ignore-modal">
                ${intro || ''}
                <div class="form-label mb-2">Reason <span class="text-muted">(optional)</span></div>
                <div class="analyzer-ignore-reasons" role="radiogroup" aria-label="Reason for ignoring">
                    <label><input type="radio" name="analyzer-ignore-reason" value="" checked><span>No reason</span></label>
                    <label><input type="radio" name="analyzer-ignore-reason" value="test"><span>Test files</span></label>
                    <label><input type="radio" name="analyzer-ignore-reason" value="config"><span>Config file</span></label>
                    <label><input type="radio" name="analyzer-ignore-reason" value="other"><span>Other</span></label>
                </div>
                <input type="text" class="form-control form-control-sm analyzer-ignore-text mt-2"
                    data-analyzer-ignore-text placeholder="Why is this ignored?" maxlength="200" disabled>
                <div class="d-flex justify-content-end gap-2 mt-4">
                    <button type="button" class="btn btn-outline-secondary" data-action="close-modal">Cancel</button>
                    <button type="button" class="btn btn-primary" data-analyzer-ignore-confirm>
                        <i class="fa-solid ${confirmIcon || 'fa-eye-slash'} me-1" aria-hidden="true"></i>
                        ${this.app.escapeHtml(confirmLabel || 'Ignore')}
                    </button>
                </div>
            </div>
        `, {
            onClose: () => {
                // app.closeModal clears its DOM after cleanup. Wait until that has
                // finished before opening the report again on Cancel, X, or Escape.
                if (!confirming && onReturn) queueMicrotask(onReturn);
            }
        });

        const modal = document.getElementById('modal-container');
        const textInput = modal?.querySelector('[data-analyzer-ignore-text]');
        modal?.querySelectorAll('input[name="analyzer-ignore-reason"]').forEach(radio => {
            radio.addEventListener('change', () => {
                if (!textInput) return;
                textInput.disabled = radio.value !== 'other';
                if (radio.value === 'other') textInput.focus();
            });
        });
        modal?.querySelector('[data-analyzer-ignore-confirm]')?.addEventListener('click', async () => {
            const reasonKind = modal.querySelector('input[name="analyzer-ignore-reason"]:checked')?.value || '';
            const reasonText = reasonKind === 'other' ? String(textInput?.value || '').trim() : '';
            confirming = true;
            this.app.closeModal();
            await onConfirm(reasonKind || null, reasonText || null);
            onReturn?.();
        }, { once: true });
    }

    async ignoreAnalyzerFile(path, reasonKind, reasonText) {
        try {
            await this.app.apiCall('/api/v1/code-analyzer/ignores', 'POST',
                { path, matchKind: 'file', reasonKind, reasonText }, { showLoading: false });
            this.app.showToast('File Ignored', `${path} is now excluded from Code quality scans.`, 'success');
            // Re-run so the report (scores, overview, roster) is honestly recomputed
            // without the file, not client-side filtered.
            await this.runCodeAnalyzer({ unpushed: this.lastAnalyzerUnpushed === true });
        } catch (error) {
            this.app.showError(`Could not ignore ${path}: ${error.message}`);
        }
    }

    /** Bulk directory-ignore: one POST to /ignores/bulk with matchKind=directory. */
    async ignoreAnalyzerDirectories(directoryPaths, reasonKind, reasonText) {
        if (!Array.isArray(directoryPaths) || directoryPaths.length === 0) return;
        try {
            await this.app.apiCall('/api/v1/code-analyzer/ignores/bulk', 'POST',
                { paths: directoryPaths, matchKind: 'directory', reasonKind, reasonText }, { showLoading: false });
            const label = directoryPaths.length === 1 ? 'directory' : 'directories';
            this.app.showToast(`${directoryPaths.length} ${label} ignored`,
                `${directoryPaths.length} ${label} ${directoryPaths.length === 1 ? 'is' : 'are'} now excluded from Code quality scans.`,
                'success');
            await this.runCodeAnalyzer({ unpushed: this.lastAnalyzerUnpushed === true });
        } catch (error) {
            this.app.showError(`Could not ignore ${directoryPaths.length} director${directoryPaths.length === 1 ? 'y' : 'ies'}: ${error.message}`);
        }
    }

    async restoreAnalyzerFile(entry) {
        const path = String(entry?.path || '');
        if (!path) return;
        try {
            await this.app.apiCall(
                `/api/v1/code-analyzer/ignores?path=${encodeURIComponent(path)}`,
                'DELETE', null, { showLoading: false });
            this.app.showToast('File Restored', `${path} will be scanned again.`, 'info');
            await this.runCodeAnalyzer({ unpushed: this.lastAnalyzerUnpushed === true });
        } catch (error) {
            this.app.showError(`Could not restore ${path}: ${error.message}`);
        }
    }

    async runGitPreflight() {
        if (this.preflightRunner?.isRunning) return false;

        const baseUrl = window.__viberails_API_BASE__ || '';
        const tabToken = this.app.getSessionStorageValue?.('viberails_tab') ??
            globalThis.sessionStorage?.getItem?.('viberails_tab');
        this.preflightState = createGitPreflightState();
        this.preflightState = {
            ...this.preflightState,
            status: 'running',
            message: 'Opening the Git Guard event stream…'
        };
        this.renderPreflightState();
        this.setHookMutationButtonsDisabled(true);
        this.setConsoleUtilityButtonsDisabled(true);
        this.vcaConsole?.begin('git guard preflight');

        this.preflightRunner = new GitPreflightRunner({
            url: `${baseUrl}/api/v1/git/preflight/stream`,
            headers: tabToken ? { viberails_tab: tabToken } : {}
        });

        try {
            const result = await this.preflightRunner.run(event => this.applyPreflightEvent(event));
            if (result.cancelled && this.preflightState.status === 'running') {
                this.applyPreflightEvent({
                    runId: this.preflightState.runId,
                    sequence: this.preflightState.sequence + 1,
                    type: 'run_finished',
                    status: 'cancelled',
                    message: 'Git preflight cancelled.',
                    blocking: false,
                    commitAllowed: false
                });
            } else if (this.preflightState.status === 'running') {
                this.applyPreflightEvent({
                    runId: this.preflightState.runId,
                    sequence: this.preflightState.sequence + 1,
                    type: 'run_finished',
                    status: 'error',
                    message: 'The event stream ended before Git Guard reported a result.',
                    blocking: true,
                    commitAllowed: false
                });
            }
            return true;
        } catch (error) {
            if (error?.status === 401 && !window.__viberails_VSCODE__) {
                window.location.href = `${baseUrl}/auth/bootstrap`;
            }
            this.applyPreflightEvent({
                runId: this.preflightState.runId,
                sequence: this.preflightState.sequence + 1,
                type: 'run_finished',
                status: 'error',
                message: error?.message || 'Git preflight failed.',
                blocking: true,
                commitAllowed: false
            });
            return false;
        } finally {
            this.renderPreflightState();
            this.setHookMutationButtonsDisabled(false);
            this.setConsoleUtilityButtonsDisabled(false);
        }
    }

    cancelGitPreflight() {
        const cancelled = this.preflightRunner?.cancel() === true;
        if (cancelled) {
            this.preflightState = { ...this.preflightState, message: 'Cancelling Git preflight…' };
            this.renderPreflightState();
        }
        return cancelled;
    }

    applyPreflightEvent(event) {
        this.preflightState = reduceGitPreflightEvent(this.preflightState, event);
        const line = formatPreflightEventForConsole(event);
        if (line) this.vcaConsole?.writeLine(line);
        this.renderPreflightState();

        if (String(event?.type || '').toLowerCase() === 'run_finished') {
            const tone = statusTone(this.preflightState.status);
            const metaDuration = formatPreflightDuration(this.preflightState.durationMs);
            this.vcaConsole?.finishStream({
                tone,
                state: this.preflightState.commitAllowed === true
                    ? 'Commit allowed'
                    : this.preflightState.status === 'cancelled' ? 'Cancelled' : 'Commit blocked',
                meta: [this.preflightState.message, metaDuration].filter(Boolean).join(' · ')
            });
        }
    }

    renderPreflightState() {
        if (!this.viewRoot) return;
        const state = this.preflightState;
        const running = state.status === 'running';
        const runButton = this.query('[data-action="run-git-preflight"]');
        const cancelButton = this.query('[data-action="cancel-git-preflight"]');

        if (runButton) {
            runButton.disabled = running;
            this.setTextWithin(runButton, '[data-button-label]', running ? 'Running…' : 'Run Again');
        }
        if (cancelButton) cancelButton.disabled = !running;

        const runState = this.query('[data-preflight-run-state]');
        if (runState) {
            runState.dataset.tone = statusTone(state.status);
            runState.textContent = this.formatStatusLabel(state.status);
        }
        this.setText('[data-preflight-message]', state.message);

        const stagedCount = state.staged.count;
        this.setText('[data-preflight-staged-count]', stagedCount === null
            ? 'Waiting for staged snapshot'
            : `${stagedCount} staged file${stagedCount === 1 ? '' : 's'}`);
        this.renderStagedFiles(state.staged.files);

        for (const stepDefinition of GIT_PREFLIGHT_STEPS) {
            const step = state.steps[stepDefinition.id];
            const card = this.query(`[data-preflight-step="${stepDefinition.id}"]`);
            if (!card) continue;
            card.dataset.status = step.status;
            card.dataset.tone = statusTone(step.status);
            const badge = card.querySelector('[data-preflight-step-status]');
            if (badge) {
                badge.dataset.tone = statusTone(step.status);
                badge.textContent = this.formatStatusLabel(step.status);
            }
            setSafeText(card.querySelector('[data-preflight-step-message]'), step.message);
            const duration = formatPreflightDuration(step.durationMs);
            const durationElement = card.querySelector('[data-preflight-step-duration]');
            if (durationElement) {
                durationElement.hidden = !duration;
                durationElement.textContent = duration;
            }
            const output = card.querySelector('[data-preflight-step-output]');
            if (output) {
                output.hidden = !step.output;
                output.textContent = step.output;
            }

            if (stepDefinition.id === 'mintlint') {
                const detailsContainer = card.querySelector('[data-mintlint-details]');
                const disclosure = card.querySelector('[data-mintlint-disclosure]');
                const fileCount = renderMintLintDetails(detailsContainer, step.details);
                if (disclosure) disclosure.hidden = fileCount === 0;
            }
        }

        this.renderFinalPreflightResult(state);
    }

    renderStagedFiles(files) {
        const container = this.query('[data-preflight-staged-files]');
        if (!container) return;
        container.replaceChildren();
        for (const file of files) {
            const item = document.createElement('li');
            item.textContent = file;
            container.append(item);
        }
        container.hidden = files.length === 0;
    }

    renderFinalPreflightResult(state) {
        const result = this.query('[data-preflight-result]');
        if (!result) return;
        const complete = state.status !== 'idle' && state.status !== 'running';
        result.dataset.tone = statusTone(state.status);
        result.setAttribute('aria-busy', String(state.status === 'running'));
        this.setText('[data-preflight-result-title]', !complete
            ? (state.status === 'running' ? 'Checking this commit…' : 'Commit decision pending')
            : state.commitAllowed === true ? 'Commit allowed' : state.status === 'cancelled' ? 'Check cancelled' : 'Commit blocked');
        this.setText('[data-preflight-result-message]', complete
            ? state.message
            : state.status === 'running'
                ? 'Git Guard is running every configured safeguard.'
                : 'Run the preflight to decide whether Git may create this commit.');
        const decision = this.query('[data-preflight-decision]');
        if (decision) {
            decision.dataset.tone = statusTone(state.status);
            decision.textContent = !complete ? (state.status === 'running' ? 'In progress' : 'Not checked')
                : state.commitAllowed === true ? 'Allowed' : state.status === 'cancelled' ? 'Cancelled' : 'Blocked';
        }
    }

    formatStatusLabel(status) {
        const value = String(status || 'pending').replace(/[-_]+/g, ' ');
        return value.charAt(0).toUpperCase() + value.slice(1);
    }

    setTextWithin(root, selector, value) {
        const element = root?.querySelector(selector);
        if (element) element.textContent = value;
    }

    // Kept as a compatibility alias for callers that used the former method name.
    runVCAValidation() {
        return this.runHookPreview();
    }

    async copyHookOutput() {
        const copied = await this.vcaConsole?.copy();
        this.app.showToast(
            copied ? 'Console Copied' : 'Copy Unavailable',
            copied ? 'Hook output copied to the clipboard.' : 'Select the console text and copy it manually.',
            copied ? 'success' : 'warning');
    }

    clearHookOutput() {
        if (this.vcaConsole?.clear()) {
            const explanation = this.query('[data-vca-explanation]');
            if (explanation) explanation.hidden = true;
            this.lastVcaFixBrief = '';
        }
    }

    renderVcaExplanationLoading() {
        this.setRulesCardStatus({
            tone: 'neutral',
            icon: 'fa-spinner fa-spin',
            title: 'Checking your rules…',
            message: 'Matching uncommitted changes to every applicable policy.'
        });
        const explanation = this.query('[data-vca-explanation]');
        const verdict = this.query('[data-vca-explanation-verdict]');
        if (!explanation) return;
        explanation.hidden = false;
        if (verdict) verdict.dataset.tone = 'neutral';
        this.setText('[data-vca-explanation-title]', 'Checking your changes…');
        this.setText('[data-vca-explanation-message]', 'Matching each changed file against the applicable rules.');
        this.setVcaExplanationIcon('fa-spinner fa-spin');
        this.query('[data-vca-explanation-stats]')?.replaceChildren();
        this.query('[data-vca-finding-list]')?.replaceChildren();
        const queue = this.query('[data-vca-action-queue]');
        if (queue) queue.hidden = true;
        const actions = this.query('[data-vca-explanation-actions]');
        if (actions) actions.hidden = true;
    }

    renderVcaExplanation(response) {
        const explanation = this.query('[data-vca-explanation]');
        if (!explanation) return null;
        const model = buildVcaExplanationViewModel(response);
        this.lastVcaFixBrief = model.fixBrief;
        explanation.hidden = false;
        this.setRulesCardStatus({
            tone: model.tone,
            icon: model.icon,
            title: model.title,
            message: model.message
        });
        // Findings open on their own; a clean pass keeps the card to its verdict row.
        this.setHealthDetailsExpanded('rules', model.tone === 'danger' || model.tone === 'warning');

        const verdict = this.query('[data-vca-explanation-verdict]');
        if (verdict) verdict.dataset.tone = model.tone;
        this.setVcaExplanationIcon(model.icon);
        this.setText('[data-vca-explanation-title]', model.title);
        this.setText('[data-vca-explanation-message]', model.message);

        const stats = this.query('[data-vca-explanation-stats]');
        if (stats) {
            stats.replaceChildren(...model.stats.map(stat => {
                const item = document.createElement('span');
                item.className = 'vca-explanation-stat';
                const value = document.createElement('strong');
                value.textContent = String(stat.value);
                const label = document.createElement('span');
                label.textContent = stat.label;
                item.append(value, label);
                return item;
            }));
        }

        const list = this.query('[data-vca-finding-list]');
        if (list) {
            list.replaceChildren(...model.findings.map(
                (finding, index) => this.createVcaFindingElement(finding, { expanded: index === 0 })));
        }
        const queue = this.query('[data-vca-action-queue]');
        if (queue) {
            queue.hidden = model.findings.length === 0;
            queue.dataset.tone = model.tone;
        }
        this.setText(
            '[data-vca-action-queue-count]',
            `${model.findings.length} ${model.findings.length === 1 ? 'item' : 'items'}`);

        const actions = this.query('[data-vca-explanation-actions]');
        if (actions) actions.hidden = !model.actionable;
        return model;
    }

    createVcaFindingElement(finding, { expanded = false } = {}) {
        const item = document.createElement('details');
        item.className = 'vca-finding';
        item.dataset.tone = finding.tone;
        item.open = Boolean(expanded);

        const summary = document.createElement('summary');
        summary.className = 'vca-finding-summary';

        const badge = document.createElement('span');
        badge.className = 'vca-finding-badge';
        badge.textContent = finding.label;

        const summaryCopy = document.createElement('span');
        summaryCopy.className = 'vca-finding-summary-copy';
        const title = document.createElement('strong');
        title.className = 'vca-finding-title';
        title.textContent = finding.rule;
        summaryCopy.appendChild(title);
        if (finding.sourcePath) {
            const source = document.createElement('span');
            source.className = 'vca-finding-source';
            source.textContent = `Rule defined in ${finding.sourcePath}`;
            summaryCopy.appendChild(source);
        }
        const reason = document.createElement('span');
        reason.className = 'vca-finding-reason';
        reason.textContent = finding.reason;
        summaryCopy.appendChild(reason);
        if (finding.approvedBy) {
            const approved = document.createElement('span');
            approved.className = 'vca-finding-approved';
            approved.textContent = describeStoredApproval(finding);
            summaryCopy.appendChild(approved);
        }

        const chevron = document.createElement('i');
        chevron.className = 'fa-solid fa-chevron-down vca-finding-chevron';
        chevron.setAttribute('aria-hidden', 'true');
        summary.append(badge, summaryCopy, chevron);

        const content = document.createElement('div');
        content.className = 'vca-finding-expanded';
        const guidanceLabel = document.createElement('strong');
        guidanceLabel.textContent = 'Next step';
        const guidance = document.createElement('p');
        guidance.textContent = finding.guidance;
        content.append(guidanceLabel, guidance);

        if (finding.acknowledgment) {
            const token = document.createElement('code');
            token.className = 'vca-finding-token';
            token.textContent = `${finding.acknowledgment} Reason: <explain why this is acceptable>`;
            content.appendChild(token);
        }

        item.append(summary, content);
        return item;
    }

    setVcaExplanationIcon(iconClass) {
        const icon = this.query('[data-vca-explanation-verdict] .vca-explanation-icon i');
        if (icon) icon.className = `fa-solid ${iconClass}`;
    }

    async launchProjectHealthFix(scope = 'all') {
        if (this.healthFixLaunching) return false;
        if (this.hookStatus?.inGitRepo === false) {
            this.app.showToast(
                'Project health',
                'Open a local Git repository before asking an agent to repair rules or Code quality.',
                'info');
            return false;
        }

        const normalizedScope = ['rules', 'quality', 'all'].includes(String(scope).toLowerCase())
            ? String(scope).toLowerCase()
            : 'all';
        if (normalizedScope === 'quality') {
            const reason = this.getCodeQualityFixUnavailableReason();
            if (reason) {
                this.app.showToast('Code quality', reason, 'info');
                return false;
            }
        }
        const prompt = buildProjectHealthFixPrompt(normalizedScope, {
            vcaFixBrief: this.lastVcaFixBrief,
            codeAnalyzerResponse: this.codeAnalyzerCache?.response || null
        });
        const labels = {
            rules: 'Fix rules',
            quality: 'Fix code quality',
            all: 'Fix project health'
        };

        const root = this.viewRoot;
        const select = this.query(`[data-project-health-fix-agent][data-fix-scope="${normalizedScope}"]`);
        const button = this.query(`[data-action="launch-health-fix"][data-fix-scope="${normalizedScope}"]`);
        const buttonHtml = button?.innerHTML;
        const wasDisabled = button?.disabled;
        this.healthFixLaunching = true;
        if (button) {
            button.disabled = true;
            button.textContent = 'Opening…';
        }
        try {
            return await launchProjectHealthFix(this.app, {
                workingDirectory: this.hookStatus?.repositoryPath || this.app.data?.configs?.rootPath || null,
                title: labels[normalizedScope],
                prompt,
                selectionValue: select?.value || ''
            });
        } finally {
            this.healthFixLaunching = false;
            if (button && this.viewRoot === root) {
                button.disabled = wasDisabled;
                button.innerHTML = buttonHtml;
            }
        }
    }

    // Compatibility alias for older markup/tests that used the VCA-only action name.
    openFixTerminal() {
        return this.launchProjectHealthFix('rules');
    }

    async copyVcaFixBrief() {
        const copied = await copyVcaConsoleText(this.lastVcaFixBrief);
        this.app.showToast(
            copied ? 'Fix Brief Copied' : 'Copy Unavailable',
            copied ? 'Paste the brief into the agent terminal below.' : 'Select the findings and copy them manually.',
            copied ? 'success' : 'warning');
    }

    async copyCodeAnalyzerOutput() {
        const copied = await this.codeAnalyzerConsole?.copy();
        this.app.showToast(
            copied ? 'Results Copied' : 'Copy Unavailable',
            copied ? 'Scan summary copied to the clipboard.' : 'Select the result text and copy it manually.',
            copied ? 'success' : 'warning');
    }

    // Clears only the Technical details transcript; the report above it keeps the last scan.
    clearCodeAnalyzerOutput() {
        this.codeAnalyzerConsole?.clear();
    }

    setConsoleUtilityButtonsDisabled(disabled) {
        this.viewRoot?.querySelectorAll('[data-action="copy-hook-output"], [data-action="clear-hook-output"]')
            .forEach(button => {
                button.disabled = Boolean(disabled);
            });
    }

    setCodeAnalyzerUtilityButtonsDisabled(disabled) {
        this.viewRoot?.querySelectorAll('[data-action="copy-code-analyzer-output"], [data-action="clear-code-analyzer-output"]')
            .forEach(button => {
                button.disabled = Boolean(disabled);
            });
    }

    setHookMutationButtonsDisabled(disabled) {
        const installButton = this.query('[data-action="install-hooks"]');
        const uninstallButton = this.query('[data-action="uninstall-hooks"]');
        const toggleButton = this.query('[data-action="toggle-hooks"]');
        this.setButtonDisabled(
            installButton,
            disabled || !this.hookStatus || this.hookStatus.installDisabled);
        this.setButtonDisabled(
            uninstallButton,
            disabled || !this.hookStatus || this.hookStatus.uninstallDisabled);
        this.setButtonDisabled(
            toggleButton,
            disabled || !this.hookStatus || !this.hookStatus.inGitRepo);
    }

    renderHookDetail(key, detail) {
        const badge = this.query(`[data-hook-detail="${key}"] [data-hook-detail-badge]`);
        const message = this.query(`[data-hook-detail="${key}"] [data-hook-detail-message]`);
        if (badge) {
            badge.dataset.tone = detail?.tone || 'neutral';
            badge.textContent = detail?.label || 'Unknown';
        }
        if (message) message.textContent = detail?.message || '';
    }

    renderOptionalValue(rowSelector, valueSelector, value) {
        const row = this.query(rowSelector);
        const valueElement = this.query(valueSelector);
        if (row) row.hidden = !value;
        if (valueElement) valueElement.textContent = value || '';
    }

    setButtonBusy(button, isBusy, busyLabel = 'Working…') {
        if (!button) return;
        const spinner = button.querySelector('[data-button-spinner]');
        const icon = button.querySelector('[data-button-icon]');
        if (isBusy && button.getAttribute('aria-busy') !== 'true') {
            button.dataset.restingDisabled = String(button.disabled);
        }
        button.setAttribute('aria-busy', String(Boolean(isBusy)));
        button.disabled = isBusy || button.dataset.restingDisabled === 'true';
        if (spinner) spinner.hidden = !isBusy;
        if (icon) icon.hidden = Boolean(isBusy);
        this.setButtonLabel(button, isBusy ? busyLabel : (button.dataset.idleLabel || 'Run Hook Check'));
    }

    setButtonDisabled(button, disabled) {
        if (!button) return;
        button.dataset.restingDisabled = String(Boolean(disabled));
        button.disabled = button.getAttribute('aria-busy') === 'true' || Boolean(disabled);
    }

    setButtonLabel(button, label) {
        const labelElement = button?.querySelector('[data-button-label]');
        if (labelElement) labelElement.textContent = label;
    }

    setText(selector, value) {
        const element = this.query(selector);
        if (element) element.textContent = value ?? '';
    }

    query(selector) {
        return this.viewRoot?.querySelector(selector) || null;
    }

}

import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import path from 'node:path';

const consoleModule = path.resolve('VibeRails/wwwroot/js/modules/vca-console.js');
const controllerModule = path.resolve('VibeRails/wwwroot/js/modules/rule-controller.js');

const {
    VcaConsole,
    buildVcaPreviewViewModel,
    copyVcaConsoleText,
    formatVcaDuration,
    normalizeVcaConsoleText
} = await import(pathToFileURL(consoleModule).href);
const {
    RuleController,
    buildCodeAnalyzerSummary,
    buildProjectHealthFixPrompt,
    buildVcaExplanationViewModel,
    describeStoredApproval,
    normalizeHookStatus
} = await import(pathToFileURL(controllerModule).href);
const { mountProjectHealthFixPickers, launchProjectHealthFix } = await import(
    pathToFileURL(path.resolve('VibeRails/wwwroot/js/modules/project-health-fix-launcher.js')).href);

test('detailed current hook status produces a protected health model', () => {
    const model = normalizeHookStatus({
        inGitRepo: true,
        isInstalled: true,
        needsRepair: false,
        state: 'Healthy',
        repositoryPath: 'C:\\source\\project',
        hooksPath: 'C:\\source\\project\\.git\\hooks',
        autoInstallEnabled: true,
        preCommit: {
            state: 'Current',
            installed: true,
            current: true,
            message: 'Pre-commit is current.'
        },
        prepareCommitMessage: {
            state: 'Current',
            installed: true,
            current: true,
            message: 'Prepare-commit-msg is current.'
        },
        commitMessage: {
            state: 'Current',
            installed: true,
            current: true,
            message: 'Commit message is current.'
        },
        postCommit: {
            state: 'Current',
            installed: true,
            current: true,
            message: 'Post-commit is current.'
        }
    });

    assert.equal(model.badge, 'Protected');
    assert.equal(model.tone, 'success');
    assert.equal(model.installDisabled, true);
    assert.equal(model.uninstallDisabled, false);
    assert.equal(model.showRepairRemoval, false);
    assert.equal(model.preCommit.label, 'Current');
    assert.equal(model.prepareCommitMessage.label, 'Current');
    assert.equal(model.commitMessage.label, 'Current');
    assert.equal(model.postCommit.label, 'Current');
    assert.equal(model.autoInstall, 'Auto-install enabled');
});

test('partial or stale hooks expose Repair Hooks instead of claiming protection', () => {
    const model = normalizeHookStatus({
        inGitRepo: true,
        isInstalled: false,
        needsRepair: true,
        state: 'NeedsRepair',
        preCommit: {
            state: 'Outdated',
            installed: true,
            current: false
        },
        commitMessage: {
            state: 'Missing',
            installed: false,
            current: false
        },
        postCommit: {
            state: 'Missing',
            installed: false,
            current: false
        }
    });

    assert.equal(model.badge, 'Repair needed');
    assert.equal(model.installLabel, 'Repair Hooks');
    assert.equal(model.installDisabled, false);
    assert.equal(model.uninstallDisabled, false);
    assert.equal(model.showRepairRemoval, true);
    assert.equal(model.preCommit.label, 'Needs repair');
    assert.equal(model.commitMessage.label, 'Not installed');
    assert.equal(model.postCommit.label, 'Not installed');
});

test('original minimal status payload remains useful without inventing detailed health', () => {
    const model = normalizeHookStatus({
        inGitRepo: true,
        isInstalled: true,
        message: null
    });

    assert.equal(model.badge, 'Protected');
    assert.equal(model.preCommit.label, 'Installed');
    assert.equal(model.prepareCommitMessage.label, 'Installed');
    assert.equal(model.postCommit.label, 'Installed');
    assert.match(model.preCommit.message, /not reported/i);
    assert.equal(model.repositoryPath, '');
    assert.equal(model.autoInstall, null);
});

test('no-repository state disables all hook mutations', () => {
    const model = normalizeHookStatus({
        inGitRepo: false,
        isInstalled: false,
        message: 'Not in a git repository'
    });

    assert.equal(model.badge, 'No repository');
    assert.equal(model.installDisabled, true);
    assert.equal(model.uninstallDisabled, true);
    assert.equal(model.showRepairRemoval, false);
    assert.equal(model.preCommit.label, 'Unavailable');
});

test('Project health renders zero-valued rule inventory counts', () => {
    const nodes = new Map([
        ['[data-rule-file-count]', { textContent: 'stale' }],
        ['[data-rule-count]', { textContent: 'stale' }],
        ['[data-stop-rule-count]', { textContent: 'stale' }]
    ]);
    const controller = new RuleController({ data: { agents: [] } });
    controller.viewRoot = { querySelector: selector => nodes.get(selector) || null };

    controller.renderRuleInventorySummary();

    assert.equal(nodes.get('[data-rule-file-count]').textContent, 0);
    assert.equal(nodes.get('[data-rule-count]').textContent, 0);
    assert.equal(nodes.get('[data-stop-rule-count]').textContent, 0);
});

test('Project health includes a direct remove action for a broken Git Guard', async () => {
    const html = await readFile('VibeRails/wwwroot/index.html', 'utf8');
    const settingStart = html.indexOf('<section class="project-health-guard"');
    const settingEnd = html.indexOf('</section>', settingStart);
    const setting = html.slice(settingStart, settingEnd);

    assert.ok(settingStart >= 0);
    assert.ok(settingEnd > settingStart);
    assert.match(setting, /data-action="uninstall-hooks"/);
    assert.match(setting, /data-repair-only/);
    assert.match(setting, />Remove</);
});

test('Rules overview runs validation without starting code analysis', async () => {
    const controller = new RuleController({});
    const root = {};
    const calls = [];
    controller.viewRoot = root;
    controller.refreshHookStatus = async () => {
        controller.hookStatus = { inGitRepo: true };
    };
    controller.runHookPreview = async () => calls.push('validation');
    controller.runCodeAnalyzer = async () => calls.push('analysis');

    assert.equal(await controller.runRulesOverviewChecks(root), true);
    assert.deepEqual(calls, ['validation']);
});

test('Quality restores its MintLint result without rescanning or running rules', async () => {
    const controller = new RuleController({});
    // Restoring a cached scan reads the view's own controls, so the stub root answers queries.
    const root = { querySelector: () => null };
    const calls = [];
    const cachedResponse = { healthScore: 90 };
    controller.viewRoot = root;
    controller.codeAnalyzerCache = {
        repositoryPath: 'C:\\source\\project',
        response: cachedResponse,
        ignoredFiles: [],
        unpushed: false
    };
    controller.refreshHookStatus = async () => {
        controller.hookStatus = { inGitRepo: true, repositoryPath: 'C:\\source\\project' };
    };
    controller.runHookPreview = async () => calls.push('validation');
    controller.runCodeAnalyzer = async () => calls.push('analysis');
    controller.renderCodeAnalyzerSummary = response => calls.push(response === cachedResponse ? 'restored' : 'wrong-response');

    assert.equal(await controller.runCodeQualityOverviewChecks(root), true);
    assert.deepEqual(calls, ['restored']);
});

test('focused Git Guard autoruns again when the view is reopened', async () => {
    const root = { dataset: {} };
    const fragment = { querySelector: () => root };
    const content = {
        innerHTML: '',
        appendChild() { }
    };
    const originalDocument = globalThis.document;
    globalThis.document = { getElementById: () => content };

    try {
        const controller = new RuleController({
            bindAction() { },
            cloneTemplate: () => fragment
        });
        let runs = 0;
        controller.bindHookControls = () => { };
        controller.renderPreflightState = () => { };
        controller.refreshHookStatus = () => { };
        controller.runGitPreflight = () => { runs += 1; };

        controller.loadFocusedGitGuard();
        await Promise.resolve();
        controller.loadCheckViolations();
        controller.loadFocusedGitGuard();
        await Promise.resolve();

        assert.equal(runs, 2);
    } finally {
        globalThis.document = originalDocument;
    }
});

test('turning off an installed Git Guard requires confirmation', async () => {
    const controller = new RuleController({});
    let confirmationCount = 0;
    let uninstallCount = 0;
    controller.hookStatus = { inGitRepo: true, isInstalled: true, needsRepair: false };
    controller.confirmUninstallHooks = () => { confirmationCount += 1; };
    controller.uninstallHooks = async () => { uninstallCount += 1; };

    await controller.toggleHooks();
    assert.equal(confirmationCount, 1);
    assert.equal(uninstallCount, 0);
});

test('code analyzer converts concern output into a bounded health summary', () => {
    assert.deepEqual(buildCodeAnalyzerSummary({
        healthScore: 82.5,
        rating: 'NeedsWork',
        analyzedFileCount: 4,
        skippedFileCount: 2
    }), {
        score: 82.5,
        scoreLabel: '82.5',
        rating: 'Needs Work',
        analyzedFileCount: 4,
        skippedFileCount: 2,
        tone: 'success'
    });

    const empty = buildCodeAnalyzerSummary({ analyzedFileCount: 0, skippedFileCount: 3 });
    assert.equal(empty.score, null);
    assert.equal(empty.scoreLabel, '—');
    assert.equal(empty.rating, 'No staged code');
    assert.equal(empty.tone, 'neutral');

    // An explicit null is what the backend actually sends when nothing was analyzed;
    // Number(null) is 0, so this must not read as a zero score.
    const nulled = buildCodeAnalyzerSummary({
        healthScore: null,
        rating: null,
        analyzedFileCount: 0,
        skippedFileCount: 3
    });
    assert.equal(nulled.score, null);
    assert.equal(nulled.scoreLabel, '—');
    assert.equal(nulled.tone, 'neutral');
});

test('VCA STOP findings explain why the commit is blocked and how to fix it', () => {
    const model = buildVcaExplanationViewModel({
        success: false,
        validation: {
            outcome: 'blocked',
            stagedFileCount: 2,
            applicableRuleCount: 3,
            stopCount: 1,
            findings: [{
                status: 'blocked',
                enforcement: 'STOP',
                rule: 'Tests must accompany behavior changes',
                reason: 'src/widget.cs changed without a matching test file.',
                sourcePath: 'vc.rules.md',
                guidance: 'Add or update the relevant test, then stage it.'
            }]
        }
    });

    assert.equal(model.tone, 'danger');
    assert.match(model.title, /commit blocked/i);
    assert.match(model.message, /signed exception with a reason/i);
    assert.equal(model.findings[0].label, 'STOP');
    assert.match(model.findings[0].reason, /without a matching test/i);
    assert.match(model.fixBrief, /what to do next: add or update/i);
    assert.deepEqual(model.stats.map(stat => stat.value), [2, 3, 1]);
});

test('a deferred signature finding with a stored approval reads as approved by that reviewer', () => {
    const model = buildVcaExplanationViewModel({
        success: true,
        validation: {
            outcome: 'passed',
            stagedFileCount: 1,
            applicableRuleCount: 2,
            deferredCount: 2,
            findings: [
                { status: 'deferred', enforcement: 'STOP', rule: "Signed Approval('db.cs', 'lead@example.test')",
                    reason: 'Deferred: changes need a signed approval.', sourcePath: 'vc.rules.md', guidance: 'Sign in the popup.',
                    approvedBy: ' lead@example.test ' },
                { status: 'deferred', enforcement: 'STOP', rule: 'Human verified', reason: 'Deferred.', sourcePath: 'vc.rules.md', guidance: 'Sign.' },
                { status: 'warning', enforcement: 'WARN', rule: 'Other', reason: 'Nope.', approvedBy: 'ignored@example.test' }
            ]
        }
    });

    const byRule = rule => model.findings.find(finding => finding.rule === rule);
    const approved = byRule("Signed Approval('db.cs', 'lead@example.test')");
    const deferred = byRule('Human verified');
    const warning = byRule('Other');
    assert.equal(warning.approvedBy, null, 'only a deferred finding carries a stored approval');
    assert.equal(deferred.label, 'LATER');
    assert.equal(deferred.approvedBy, null);
    assert.equal(approved.label, 'APPROVED');
    assert.equal(approved.tone, 'success');
    assert.equal(approved.approvedBy, 'lead@example.test');
    assert.equal(describeStoredApproval(approved), 'Approved by lead@example.test through a review request over the staged tree; Git Guard applies that signature at commit.');
    assert.equal(describeStoredApproval(deferred), '');
    assert.match(model.fixBrief, /Approved by lead@example\.test through a review request/);
});

test('VCA action queue puts blockers before acknowledgments and warnings', () => {
    const model = buildVcaExplanationViewModel({
        success: false,
        validation: {
            outcome: 'blocked',
            findings: [
                { status: 'warning', enforcement: 'WARN', rule: 'Warning' },
                { status: 'acknowledgment_required', enforcement: 'COMMIT', rule: 'Acknowledge' },
                { status: 'blocked', enforcement: 'STOP', rule: 'Blocker' }
            ]
        }
    });

    assert.deepEqual(model.findings.map(finding => finding.rule), ['Blocker', 'Acknowledge', 'Warning']);
});

function projectHealthLauncherHarness(t, { remembered = '', launch = () => true } = {}) {
    const previousStorage = globalThis.localStorage;
    const selects = new Map(['all', 'rules', 'quality'].map(scope => {
        const handlers = new Map();
        return [scope, {
            value: '', dataset: { fixScope: scope }, isConnected: true, handlers,
            addEventListener: (type, handler) => handlers.set(type, handler),
            removeEventListener: (type, handler) => {
                if (handlers.get(type) === handler) handlers.delete(type);
            }
        }];
    }));
    const buttons = new Map(['all', 'rules', 'quality'].map(scope => {
        const attributes = new Map();
        return [scope, {
            dataset: { fixScope: scope }, isConnected: true, disabled: false,
            innerHTML: 'Fix', textContent: 'Fix', querySelector: () => null,
            setAttribute: (key, value) => attributes.set(key, value),
            getAttribute: key => attributes.get(key) ?? null,
            removeAttribute: key => attributes.delete(key)
        }];
    }));
    const root = {
        querySelectorAll: selector => selector.includes('data-project-health-fix-agent') ? [...selects.values()]
            : selector.includes('launch-health-fix') ? [...buttons.values()] : [],
        querySelector: selector => {
            const scope = selector.match(/data-fix-scope="([^"]+)"/)?.[1];
            return (selector.includes('data-project-health-fix-agent') ? selects : buttons).get(scope) || null;
        }
    };
    let stored = remembered;
    globalThis.localStorage = { getItem: () => stored, setItem: (_key, value) => { stored = value; } };
    t.after(() => { globalThis.localStorage = previousStorage; });
    const launches = [];
    const toasts = [];
    const catalog = [
        { cli: 'codex', key: 'base:codex' },
        { cli: 'claude', key: 'base:claude' },
        { cli: 'opencode', key: 'preset:preset_7:opencode' }
    ];
    const state = { mounted: 0, disposed: 0 };
    const app = {
        data: {
            configs: { rootPath: 'C:\\source\\project' },
            environments: [{ id: 7, name: 'Quality reviewer', cli: 'opencode' }]
        },
        llmPickerController: {
            getEnabledItems(context) { assert.equal(context, 'assignee'); return catalog; },
            mount(element, options) {
                assert.equal(options.context, 'assignee');
                element.value = options.selectedValue;
                state.mounted += 1;
                return () => { state.disposed += 1; };
            },
            setValue(element, value) { element.value = value; }
        },
        async apiCall(path, method, body) {
            if (path === '/api/v1/presets/preset_7') return { name: 'Quality reviewer', initialPrompt: 'Review code.', revision: 3 };
            assert.equal(path, '/api/v1/runs');
            assert.equal(method, 'POST');
            launches.push(body);
            return await launch(body)
                ? { id: 'run', tabId: null, sessionId: 'session', status: 'running' }
                : { id: 'run', status: 'failed' };
        },
        terminalController: {
            launchInFocus(options) { launches.push(options); return launch(options); },
            async adoptLaunchedTab() { assert.fail('Saved agents must not open an in-app tab'); }
        },
        showModal() { assert.fail('Fix should launch directly without a modal'); },
        showToast(...args) { toasts.push(args); }
    };
    const controller = new RuleController(app);
    controller.viewRoot = root;
    controller.hookStatus = { inGitRepo: true, repositoryPath: 'C:\\source\\project' };
    controller.codeAnalyzerCache = {
        repositoryPath: controller.hookStatus.repositoryPath,
        response: { success: true, analyzedFileCount: 1, healthScore: 60 },
        ignoredFiles: [], unpushed: false
    };
    return {
        controller, launches, selects, buttons, root, state, catalog, app, toasts,
        stored: () => stored,
        choose(scope, value) {
            const select = selects.get(scope);
            select.value = value;
            select.handlers.get('change')?.({ target: select, currentTarget: select });
        }
    };
}

test('Fix rules directly launches the inline selected agent with the VCA brief', async t => {
    const { controller, launches, choose } = projectHealthLauncherHarness(t);
    controller.lastVcaFixBrief = 'VCA VALIDATION: Commit blocked\n1. [STOP] Add tests';
    choose('rules', 'base:claude');
    assert.equal(await controller.openFixTerminal(), true);

    assert.equal(launches.length, 1);
    assert.equal(launches[0].cli, 'claude');
    assert.equal(launches[0].forceNewTab, true);
    assert.equal(launches[0].workingDirectory, 'C:\\source\\project');
    assert.match(launches[0].initialPrompt, /RULES/);
    assert.match(launches[0].initialPrompt, /Add tests/);
    assert.match(launches[0].initialPrompt, /Do not weaken, delete, or bypass a rule/i);
});

test('inline fix pickers share preferences, synchronize choices, and dispose their listeners', t => {
    const { app, root, selects, launches, choose, state, stored } = projectHealthLauncherHarness(t);
    const dispose = mountProjectHealthFixPickers(app, root);
    assert.equal(state.mounted, 3);
    assert.deepEqual([...selects.values()].map(select => select.value), ['base:codex', 'base:codex', 'base:codex']);
    assert.equal(launches.length, 0);
    choose('quality', 'preset:preset_7:opencode');
    assert.deepEqual([...selects.values()].map(select => select.value), ['preset:preset_7:opencode', 'preset:preset_7:opencode', 'preset:preset_7:opencode']);
    assert.equal(stored(), 'preset:preset_7:opencode');
    dispose();
    assert.equal(state.disposed, 3);
    assert.ok([...selects.values()].every(select => select.handlers.size === 0));
    const disposeAgain = mountProjectHealthFixPickers(app, root);
    assert.deepEqual([...selects.values()].map(select => select.value), ['preset:preset_7:opencode', 'preset:preset_7:opencode', 'preset:preset_7:opencode']);
    disposeAgain();
});

test('Project health launches the selected global preset natively with the quality brief', async t => {
    const { controller, launches, choose } = projectHealthLauncherHarness(t);
    choose('quality', 'preset:preset_7:opencode');
    assert.equal(await controller.launchProjectHealthFix('quality'), true);
    assert.equal(launches[0].definitionId, 'preset_7');
    assert.equal(launches[0].definitionType, 'preset');
    assert.equal(launches[0].nativeTerminal, true);
    assert.equal(launches[0].expectedRevision, 3);
    assert.equal(launches[0].initialPrompt, 'Review code.');
    assert.match(launches[0].promptPrefix, /CODE QUALITY/);
    assert.doesNotMatch(launches[0].promptPrefix, /\nRULES\n/);
});

test('empty, pending, failed, and different-repository scans disable and guard Fix code quality', async t => {
    const { controller, buttons, launches, choose } = projectHealthLauncherHarness(t);
    choose('quality', 'base:claude');
    for (const state of ['empty', 'pending', 'failed', 'other-repository', 'not-scanned']) {
        controller.codeAnalyzerScanInProgress = state === 'pending' ? {} : null;
        controller.codeAnalyzerCache = state === 'not-scanned' ? null : {
            repositoryPath: state === 'other-repository' ? 'C:\\other' : controller.hookStatus.repositoryPath,
            response: { success: state !== 'failed', analyzedFileCount: state === 'empty' ? 0 : 1 }
        };
        controller.setHealthFixButtonsDisabled(false);
        assert.equal(buttons.get('quality').disabled, true, state);
        assert.equal(buttons.get('rules').disabled, false, 'rules remain independently fixable');
        assert.equal(await controller.launchProjectHealthFix('quality'), false, state);
    }
    assert.equal(launches.length, 0);
});

test('a successful scan with source changes enables Fix code quality after scanning finishes', t => {
    const { controller, buttons } = projectHealthLauncherHarness(t);
    controller.codeAnalyzerScanInProgress = {};
    controller.setHealthFixButtonsDisabled(false);
    assert.equal(buttons.get('quality').disabled, true);
    controller.codeAnalyzerScanInProgress = null;
    controller.setHealthFixButtonsDisabled(false);
    assert.equal(buttons.get('quality').disabled, false);
    assert.equal(buttons.get('quality').getAttribute('title'), null);
});

test('QUALITY binds its scan actions and console when its overview is mounted', () => {
    const actions = new Map();
    const root = { querySelector: () => null, querySelectorAll: () => [] };
    const controller = new RuleController({
        data: {}, bindAction: (_root, selector, action) => actions.set(selector, action)
    });
    controller.runCodeQualityOverviewChecks = async () => true;
    controller.attachCodeQualityOverview(root);
    assert.ok(controller.codeAnalyzerConsole instanceof VcaConsole);
    let scans = 0;
    controller.runCodeAnalyzer = () => { scans += 1; };
    actions.get('[data-action="run-code-analyzer"]')();
    actions.get('[data-action="run-code-analyzer-unpushed"]')();
    assert.equal(scans, 2);
});

test('restoring a cached empty scan completes the new console instead of leaving it waiting', () => {
    const output = fakeElement();
    const meta = fakeElement('Waiting for analysis');
    const root = fakeElement();
    root.querySelector = selector => ({
        '[data-code-analyzer-console]': root,
        '[data-vca-console-output]': output,
        '[data-vca-console-meta]': meta
    })[selector] || null;
    root.querySelectorAll = () => [];
    const controller = new RuleController({ bindAction() {} });
    controller.viewRoot = root;
    controller.hookStatus = { inGitRepo: true, repositoryPath: 'C:\\source\\project' };
    controller.codeAnalyzerCache = {
        repositoryPath: controller.hookStatus.repositoryPath,
        response: { success: true, analyzedFileCount: 0, output: 'No changed C# files.' }
    };
    controller.bindCodeQualityControls(root);
    assert.equal(controller.restoreCodeAnalyzerCache(), true);
    assert.equal(output.textContent, 'No changed C# files.');
    assert.equal(meta.textContent, 'Scan complete · No changed source files');
    assert.equal(root.getAttribute('aria-busy'), 'false');
});

test('an older hook status cannot switch Git Guard off after a newer status was rendered', async () => {
    const pending = [];
    const rendered = [];
    const controller = new RuleController({ apiCall: () => new Promise(resolve => pending.push(resolve)) });
    controller.setHookStatusLoading = () => {};
    controller.renderHookStatus = status => rendered.push(status);
    const first = controller.refreshHookStatus();
    const second = controller.refreshHookStatus();
    pending[1]({ isInstalled: true });
    await second;
    pending[0]({ isInstalled: false });
    await first;
    assert.deepEqual(rendered, [{ isInstalled: true }]);
});

test('the Git Guard badge and toggle agree for protected, missing, and stale hooks', () => {
    const badge = fakeElement();
    const toggle = fakeElement();
    toggle.querySelector = () => null;
    const controller = new RuleController({});
    controller.viewRoot = {
        querySelector: selector => ({
            '[data-hook-status-badge]': badge,
            '[data-action="toggle-hooks"]': toggle
        })[selector] || null,
        querySelectorAll: () => []
    };
    for (const [status, expectedBadge, checked] of [
        [{ isInstalled: true }, 'Protected', 'true'],
        [{ isInstalled: false }, 'Not installed', 'false'],
        [{ isInstalled: true, needsRepair: true }, 'Repair needed', 'false']
    ]) {
        controller.renderHookStatus({ inGitRepo: true, ...status });
        assert.equal(badge.textContent, expectedBadge);
        assert.equal(toggle.getAttribute('aria-checked'), checked);
    }
});

test('hook status checks from a closed view cannot overwrite the reopened QUALITY view', async () => {
    let finish;
    const controller = new RuleController({ apiCall: () => new Promise(resolve => { finish = resolve; }) });
    controller.setHookStatusLoading = () => {};
    controller.renderHookStatus = () => assert.fail('stale status must not render');
    controller.viewRoot = {};
    const pending = controller.refreshHookStatus();
    controller.unload();
    controller.viewRoot = {};
    finish({ isInstalled: false });
    await pending;
});

test('Project health keeps the selected agent after a launch failure and permits retry', async t => {
    let shouldFail = true;
    const { controller, launches, choose, selects, buttons, toasts } = projectHealthLauncherHarness(t, {
        launch() { if (shouldFail) throw new Error('Terminal unavailable'); return true; }
    });
    choose('quality', 'preset:preset_7:opencode');
    assert.equal(await controller.launchProjectHealthFix('quality'), false);
    assert.match(toasts[0][1], /Terminal unavailable/);
    assert.equal(buttons.get('quality').disabled, false);
    assert.equal(selects.get('quality').value, 'preset:preset_7:opencode');
    shouldFail = false;
    assert.equal(await controller.launchProjectHealthFix('quality'), true);
    assert.equal(launches.length, 2);
});

test('a pending Fix launch prevents duplicate launches and restores its button after failure', async t => {
    let finish;
    const { controller, launches, choose, buttons } = projectHealthLauncherHarness(t, {
        launch: () => new Promise(resolve => { finish = resolve; })
    });
    choose('quality', 'base:codex');
    const pending = controller.launchProjectHealthFix('quality');
    assert.equal(buttons.get('quality').disabled, true);
    assert.equal(await controller.launchProjectHealthFix('quality'), false);
    assert.equal(launches.length, 1);
    finish(false);
    assert.equal(await pending, false);
    assert.equal(buttons.get('quality').disabled, false);
});

test('Project health rejects missing environments without silently launching their base CLI', async t => {
    const { controller, launches, choose, toasts } = projectHealthLauncherHarness(t);
    choose('quality', 'env:99:codex');
    assert.equal(await controller.launchProjectHealthFix('quality'), false);
    assert.equal(launches.length, 0);
    assert.ok(toasts.length > 0);
});

test('Project health picker replaces an unavailable remembered target with the shared first agent', t => {
    const { app, root, selects } = projectHealthLauncherHarness(t, { remembered: 'env:99:codex' });
    const dispose = mountProjectHealthFixPickers(app, root);
    assert.equal(selects.get('quality').value, 'base:codex');
    dispose();
});

test('direct fix launch refuses empty selections and plain shells without choosing a fallback', async t => {
    const { app, launches, toasts } = projectHealthLauncherHarness(t);
    for (const selectionValue of ['', 'base:shell']) {
        assert.equal(await launchProjectHealthFix(app, {
            title: 'Fix code quality', prompt: 'Fix this file.', workingDirectory: 'C:\\source\\project', selectionValue
        }), false);
    }
    assert.equal(launches.length, 0);
    assert.equal(toasts.length, 2);
});

test('Project health does not launch an agent outside a Git repository', async () => {
    const launches = [];
    const toasts = [];
    const controller = new RuleController({
        aiAgentsController: { launch(id, type, options) { const input = { id, type, ...options }; launches.push(input); return launch(input); } },
        terminalController: { launchInFocus(options) { launches.push(options); } },
        data: { configs: {} },
        showToast(...args) { toasts.push(args); }
    });
    controller.hookStatus = { inGitRepo: false };

    assert.equal(await controller.launchProjectHealthFix('all'), false);
    assert.equal(launches.length, 0);
    assert.match(toasts[0][1], /Open a local Git repository/i);
});

function analyzerIgnoreHarness(t) {
    const previousDocument = globalThis.document;
    const modal = {
        firstElementChild: null,
        querySelector: selector => selector === '[data-analyzer-ignore-confirm]'
            ? { addEventListener: (_type, handler) => { confirm = handler; } }
            : selector === 'input[name="analyzer-ignore-reason"]:checked' ? { value: 'test' } : null,
        querySelectorAll: () => []
    };
    globalThis.document = { getElementById: () => modal };
    t.after(() => { globalThis.document = previousDocument; });
    let cleanup;
    let confirm;
    let returned = 0;
    const app = {
        currentView: 'dashboard',
        escapeHtml: value => value,
        showModal(title, _content, options = {}) {
            this.closeModal();
            modal.firstElementChild = { title };
            cleanup = options.onClose;
        },
        closeModal() {
            const onClose = cleanup;
            cleanup = null;
            onClose?.();
            modal.firstElementChild = null;
        }
    };
    const controller = new RuleController(app);
    controller.viewRoot = {};
    controller.codeAnalyzerCache = { response: { success: true } };
    controller.openAnalyzerExclusions = () => {
        returned += 1;
        modal.firstElementChild = { title: 'Code quality scan exclusions' };
    };
    return { controller, app, modal, confirm: () => confirm(), returned: () => returned };
}

test('cancelling an exclusion returns after the reason dialog closes', async t => {
    const { controller, app, returned } = analyzerIgnoreHarness(t);
    controller.promptIgnoreAnalyzerFile({ path: 'src/Widget.cs' }, controller.createAnalyzerExclusionsReturn());
    app.closeModal();
    assert.equal(returned(), 0, 'must not reopen while closeModal is still clearing its DOM');
    await Promise.resolve();
    assert.equal(returned(), 1);
});

test('leaving the page while dismissing ignore does not reopen exclusions', async t => {
    const { controller, app, returned } = analyzerIgnoreHarness(t);
    controller.promptIgnoreAnalyzerFile({ path: 'src/Widget.cs' }, controller.createAnalyzerExclusionsReturn());
    app.closeModal();
    app.currentView = 'terminal-focus';
    await Promise.resolve();
    assert.equal(returned(), 0);
});

test('a remounted page or a replacement dialog prevents a stale exclusions return', async t => {
    const { controller, app, modal, returned } = analyzerIgnoreHarness(t);
    const returnToOriginal = controller.createAnalyzerExclusionsReturn();
    controller.viewRoot = {};
    assert.equal(returnToOriginal(), false);
    controller.promptIgnoreAnalyzerDirectory({ directoryPaths: ['src'] }, controller.createAnalyzerExclusionsReturn());
    app.showModal('An error needs attention', 'Keep this dialog visible.');
    await Promise.resolve();
    assert.equal(returned(), 0);
    assert.equal(modal.firstElementChild.title, 'An error needs attention');
});

test('confirming a directory ignore waits for its scan before returning to exclusions', async t => {
    const { controller, confirm, returned } = analyzerIgnoreHarness(t);
    let resolveMutation;
    const completed = new Promise(resolve => { resolveMutation = resolve; });
    controller.ignoreAnalyzerDirectories = async (paths, reasonKind, reasonText) => {
        assert.deepEqual(paths, ['src']);
        assert.equal(reasonKind, 'test');
        assert.equal(reasonText, null);
        await completed;
    };
    controller.promptIgnoreAnalyzerDirectory({ directoryPaths: ['src'] }, controller.createAnalyzerExclusionsReturn());
    const pending = confirm();
    await Promise.resolve();
    assert.equal(returned(), 0);
    resolveMutation();
    await pending;
    assert.equal(returned(), 1);
});

test('an ignore failure dialog stays visible after the awaited operation returns', async t => {
    const { controller, app, modal, confirm, returned } = analyzerIgnoreHarness(t);
    controller.ignoreAnalyzerFile = async () => {
        await Promise.resolve();
        app.showModal('Could not ignore file', 'Request failed.');
    };
    controller.promptIgnoreAnalyzerFile({ path: 'src/Widget.cs' }, controller.createAnalyzerExclusionsReturn());
    await confirm();
    assert.equal(returned(), 0);
    assert.equal(modal.firstElementChild.title, 'Could not ignore file');
});

test('navigating during an ignore request prevents its completed scan from reopening exclusions', async t => {
    const { controller, app, confirm, returned } = analyzerIgnoreHarness(t);
    let finish;
    controller.ignoreAnalyzerFile = () => new Promise(resolve => { finish = resolve; });
    controller.promptIgnoreAnalyzerFile({ path: 'src/Widget.cs' }, controller.createAnalyzerExclusionsReturn());
    const pending = confirm();
    app.currentView = 'terminal-focus';
    controller.viewRoot = null;
    finish();
    await pending;
    assert.equal(returned(), 0);
});

test('project-health prompts stay useful when one or both scans have no cached result', () => {
    const quality = buildProjectHealthFixPrompt('quality');
    assert.match(quality, /CODE QUALITY/);
    assert.match(quality, /No saved Code quality scan is available/);
    assert.doesNotMatch(quality, /\nRULES\n/);

    const both = buildProjectHealthFixPrompt('all', {
        vcaFixBrief: 'VCA VALIDATION: 1 STOP finding'
    });
    assert.match(both, /\nRULES\n/);
    assert.match(both, /VCA VALIDATION: 1 STOP finding/);
    assert.match(both, /\nCODE QUALITY\n/);
    assert.match(both, /validate_vca checks the staged snapshot/);

    const withScan = buildProjectHealthFixPrompt('quality', {
        codeAnalyzerResponse: {
            success: true,
            healthScore: 64,
            rating: 'NeedsWork',
            analyzedFileCount: 1,
            output: 'Top issue: cyclomatic complexity in src/Widget.cs',
            report: { score: 36, rating: 'NeedsWork', files: [], overview: [], scorecard: [] }
        }
    });
    assert.match(withScan, /grade D, health 64\/100/);
    assert.match(withScan, /Top issue: cyclomatic complexity in src\/Widget\.cs/);
});

test('VCA COMMIT and WARN findings clearly distinguish acknowledgement from advice', () => {
    const model = buildVcaExplanationViewModel({
        success: true,
        validation: {
            outcome: 'attention',
            commitCount: 1,
            warningCount: 1,
            findings: [{
                status: 'acknowledgment_required',
                rule: 'Document public API changes',
                reason: 'The public contract changed without documentation.',
                guidance: 'Update the API documentation or acknowledge the exception.',
                acknowledgment: '[VCA-ACK:docs]'
            }, {
                status: 'warning',
                rule: 'Keep methods focused',
                reason: 'One method is longer than the preferred limit.',
                guidance: 'Consider extracting a helper.'
            }]
        }
    });

    assert.equal(model.tone, 'warning');
    assert.match(model.title, /acknowledgment required/i);
    assert.match(model.message, /will not block/i);
    assert.equal(model.findings[0].label, 'COMMIT');
    assert.equal(model.findings[1].label, 'WARN');
    assert.match(model.fixBrief, /\[VCA-ACK:docs\] Reason:/);
});

test('VCA pass and empty states are calm, explicit results', () => {
    const passed = buildVcaExplanationViewModel({
        success: true,
        validation: { outcome: 'passed', stagedFileCount: 4, applicableRuleCount: 7, findings: [] }
    });
    const empty = buildVcaExplanationViewModel({
        success: true,
        validation: { outcome: 'empty', stagedFileCount: 0, findings: [] }
    });

    assert.equal(passed.tone, 'success');
    assert.match(passed.title, /satisfy your VCA rules/i);
    assert.equal(passed.actionable, false);
    assert.equal(empty.tone, 'info');
    assert.match(empty.title, /no uncommitted changes/i);
    assert.equal(empty.actionable, false);
});

test('VCA explanatory data remains plain text even when a rule contains markup', () => {
    const model = buildVcaExplanationViewModel({
        validation: {
            outcome: 'blocked',
            findings: [{
                status: 'blocked',
                rule: '<img src=x onerror=alert(1)>',
                reason: '<script>unsafe()</script>',
                guidance: 'Use textContent only.'
            }]
        }
    });

    assert.equal(model.findings[0].rule, '<img src=x onerror=alert(1)>');
    assert.match(model.fixBrief, /<script>unsafe\(\)<\/script>/);
});

test('console helpers normalize output and summarize preview completion', () => {
    assert.equal(normalizeVcaConsoleText('one\r\ntwo\rthree\0'), 'one\ntwo\nthree');
    assert.equal(formatVcaDuration(42.4), '42 ms');
    assert.equal(formatVcaDuration(1250), '1.3 s');

    const result = buildVcaPreviewViewModel({
        success: true,
        exitCode: 0,
        status: 'Passed',
        title: 'VCA preview',
        output: 'PASS: safe <markup>\r\n',
        durationMs: 1250
    });

    assert.equal(result.tone, 'success');
    assert.equal(result.output, 'PASS: safe <markup>');
    assert.equal(result.meta, 'Finished in 1.3 s · Exit code 0');
});

test('non-zero preview exits are rendered as failures even if status text is absent', () => {
    const result = buildVcaPreviewViewModel({
        success: false,
        exitCode: 3,
        output: '[block] commit blocked'
    });

    assert.equal(result.tone, 'danger');
    assert.equal(result.status, 'Failed');
});

test('commit-level warnings stay visibly distinct from a clean pass', () => {
    const result = buildVcaPreviewViewModel({
        success: true,
        exitCode: 0,
        status: 'warning',
        output: '[warn] Commit acknowledgments are required.'
    });

    assert.equal(result.tone, 'warning');
    assert.equal(result.status, 'warning');
});

function fakeElement(textContent = '') {
    return {
        textContent,
        dataset: {},
        attributes: new Map(),
        classList: {
            values: new Set(),
            toggle(name, force) {
                if (force) this.values.add(name);
                else this.values.delete(name);
            }
        },
        setAttribute(name, value) {
            this.attributes.set(name, String(value));
        },
        getAttribute(name) {
            return this.attributes.get(name) ?? null;
        },
        scrollTop: 0,
        scrollHeight: 120
    };
}

test('VcaConsole writes untrusted hook output as text and exposes busy state', () => {
    const output = fakeElement('');
    const state = fakeElement('');
    const meta = fakeElement('');
    const spinner = { hidden: true };
    const root = fakeElement('');
    root.querySelector = (selector) => ({
        '[data-vca-console-output]': output,
        '[data-vca-console-state]': state,
        '[data-vca-console-meta]': meta,
        '[data-vca-console-spinner]': spinner
    })[selector] || null;

    const hookConsole = new VcaConsole(root);
    hookConsole.begin();
    assert.equal(root.attributes.get('aria-busy'), 'true');
    assert.equal(spinner.hidden, false);
    assert.match(output.textContent, /Starting VCA hook check/);
    assert.equal(hookConsole.clear(), false, 'clear must not contradict an active busy state');
    assert.match(output.textContent, /Starting VCA hook check/);

    hookConsole.complete({
        success: true,
        exitCode: 0,
        status: 'Passed',
        output: '<img src=x onerror=alert(1)>'
    });

    assert.equal(output.textContent, '<img src=x onerror=alert(1)>');
    assert.equal(root.attributes.get('aria-busy'), 'false');
    assert.equal(spinner.hidden, true);
    assert.equal(root.dataset.tone, 'success');
    assert.equal(state.textContent, 'Passed');

    hookConsole.report('[error] setup failed', {
        tone: 'danger',
        state: 'Setup failed',
        meta: 'Hook files were not changed'
    });
    assert.equal(root.dataset.tone, 'danger');
    assert.equal(state.textContent, 'Setup failed');
    assert.equal(meta.textContent, 'Hook files were not changed');
    assert.match(output.textContent, /\[error\] setup failed$/);

    assert.equal(hookConsole.clear(), true);
    assert.equal(root.dataset.tone, 'neutral');
    assert.equal(state.textContent, 'Ready');
});

test('copy helper uses an injected clipboard and preserves plain text', async () => {
    const writes = [];
    const copied = await copyVcaConsoleText('line 1\r\nline 2', {
        clipboard: { writeText: async (value) => writes.push(value) }
    });

    assert.equal(copied, true);
    assert.deepEqual(writes, ['line 1\nline 2']);
});

test('button progress preserves the resting disabled state produced by a status refresh', () => {
    const label = { textContent: '' };
    const spinner = { hidden: true };
    const icon = { hidden: false };
    const attributes = new Map();
    const button = {
        dataset: { idleLabel: 'Install Hooks' },
        disabled: false,
        getAttribute: (name) => attributes.get(name) ?? null,
        setAttribute: (name, value) => attributes.set(name, String(value)),
        querySelector: (selector) => ({
            '[data-button-label]': label,
            '[data-button-spinner]': spinner,
            '[data-button-icon]': icon
        })[selector] || null
    };
    const controller = new RuleController({});

    controller.setButtonBusy(button, true, 'Installing…');
    assert.equal(button.disabled, true);
    assert.equal(attributes.get('aria-busy'), 'true');
    assert.equal(label.textContent, 'Installing…');
    assert.equal(spinner.hidden, false);
    assert.equal(icon.hidden, true);

    // A completed status request says the installed button should now rest disabled.
    controller.setButtonDisabled(button, true);
    controller.setButtonBusy(button, false);
    assert.equal(button.disabled, true);
    assert.equal(attributes.get('aria-busy'), 'false');
    assert.equal(label.textContent, 'Install Hooks');
    assert.equal(spinner.hidden, true);
    assert.equal(icon.hidden, false);
});

function hookInstallController(responses) {
    const calls = [];
    const toasts = [];
    const controller = new RuleController({
        apiCall: async (url, method) => {
            calls.push({ url, method });
            return responses.shift();
        },
        showToast: (title, message, tone) => toasts.push({ title, message, tone }),
        showError: message => toasts.push({ title: 'error', message, tone: 'error' })
    });
    controller.query = () => null;
    controller.setButtonBusy = () => {};
    controller.setHookActionButtonsDisabled = () => {};
    controller.refreshHookStatus = async () => {};
    return { controller, calls, toasts };
}

test('installing into a core.hooksPath outside .git retries only for the confirmed directory', async () => {
    const hooksPath = 'C:\\Users\\rob\\.githooks & co';
    const { controller, calls, toasts } = hookInstallController([
        { success: false, requiresConfirmation: true, hooksPath, message: 'outside' },
        { success: true, message: 'installed' }
    ]);
    const confirmed = [];
    controller.confirmExternalHooksPath = async path => { confirmed.push(path); return true; };

    await controller.installHooks();

    assert.deepEqual(confirmed, [hooksPath]);
    assert.deepEqual(calls.map(call => call.url), [
        '/api/v1/hooks/install',
        `/api/v1/hooks/install?confirmHooksPath=${encodeURIComponent(hooksPath)}`
    ]);
    assert.equal(toasts.at(-1).tone, 'success');
});

test('declining the outside-.git hooks directory installs nothing', async () => {
    const { controller, calls, toasts } = hookInstallController([
        { success: false, requiresConfirmation: true, hooksPath: '/home/rob/.githooks', message: 'outside' }
    ]);
    controller.confirmExternalHooksPath = async () => false;

    await controller.installHooks();

    assert.equal(calls.length, 1);
    assert.equal(toasts.at(-1).title, 'Hook Install Cancelled');
});

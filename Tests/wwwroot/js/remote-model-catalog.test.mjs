import test from 'node:test';
import assert from 'node:assert/strict';
import { applyRemoteModelCatalog, renderLlmModelOptions, refreshLlmModelCatalog, codexModelSupportsSpeed } from '../../../VibeRails/wwwroot/js/modules/llm-model-catalog.js';
import { EnvironmentController } from '../../../VibeRails/wwwroot/js/modules/environment-controller.js';
import { normalizeBoardLaunchOptions } from '../../../VibeRails/wwwroot/js/modules/board-launch-options.js';

test('remote names replace pinned lists, preserve saved custom choices and escape labels', () => {
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 2, models: [
        { cli: 'codex', value: 'gpt-67', label: '<Codex 67>' },
        { cli: 'claude', value: 'claude-fable-67[1m]', label: 'Fable 67' }
    ] }), true);
    const rendered = renderLlmModelOptions('codex', 'gpt-old');
    assert.match(rendered, /&lt;Codex 67&gt;/);
    assert.match(rendered, /gpt-old \(custom\)/);
    assert.doesNotMatch(rendered, /gpt-6-astra/);
    assert.equal(codexModelSupportsSpeed('gpt-67', 'ultrafast'), false, 'names never create new launch capabilities');
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 1, models: [] }), false, 'old revisions cannot roll back');
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 3, models: [{ cli: '__proto__', value: 'bad', label: 'Bad' }] }), false);
    assert.match(renderLlmModelOptions('codex'), /gpt-67/);
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 3, models: [] }), true);
    assert.doesNotMatch(renderLlmModelOptions('codex'), /gpt-67/, 'empty is a valid managed list');
});

test('concurrent UI refreshes share one authenticated local read', async () => {
    let calls = 0;
    let finish;
    const app = { apiCall(path) { calls++; assert.equal(path, '/api/v1/llm-picker/models'); return new Promise(resolve => { finish = resolve; }); } };
    const first = refreshLlmModelCatalog(app);
    const second = refreshLlmModelCatalog(app);
    await Promise.resolve();
    finish({ version: 1, revision: 4, models: [{ cli: 'codex', value: 'gpt-68', label: 'Next' }] });
    await Promise.all([first, second]);
    await refreshLlmModelCatalog(app);
    assert.equal(calls, 1);
    assert.match(renderLlmModelOptions('codex'), /gpt-68/);
});

test('catalog tiers replace bundled rules in launch options and saved environments', () => {
    const next = { cli: 'codex', value: 'gpt-68', label: 'Next', speeds: ['ultrafast'] };
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 5, models: [
        next, { ...next, value: 'gpt-6-astra', speeds: [] }, { ...next, value: 'gpt-6-luna' }
    ] }), true);
    const controller = new EnvironmentController({ escapeHtml: value => String(value) });
    assert.equal(controller.buildCodexCustomArgs({ model: 'gpt-68', fastMode: true }), '--model gpt-68');
    assert.match(controller.buildCodexCustomArgs({ model: 'gpt-68', ultrafastMode: true }), /service_tier=ultrafast/);
    assert.equal(normalizeBoardLaunchOptions('base:codex', { model: 'gpt-6-astra', speed: 'fast' }).speed, '');
    assert.equal(normalizeBoardLaunchOptions('base:codex', { model: 'gpt-6-luna', effort: 'ultra' }).effort, 'max');
    for (const bad of [{ speeds: 'fast' }, { speeds: ['fast', 'fast'] }, { speeds: ['turbo'] }, { cli: 'claude' }])
        assert.equal(applyRemoteModelCatalog({ version: 1, revision: 6, models: [{ ...next, ...bad }] }), false);
    assert.equal(codexModelSupportsSpeed('gpt-68', 'ultrafast'), true);
    assert.equal(codexModelSupportsSpeed('gpt-6-astra', 'ultrafast'), false);
    assert.equal(codexModelSupportsSpeed('GPT-6-ASTRA', 'ultrafast'), false);
    assert.equal(codexModelSupportsSpeed('GPT-68', 'ultrafast'), true);
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 6, models: [
        next, { ...next, value: 'GPT-68', speeds: ['fast'] }
    ] }), true);
    assert.equal(codexModelSupportsSpeed('gpt-68', 'ultrafast'), true);
    assert.equal(codexModelSupportsSpeed('GPT-68', 'fast'), true);
    assert.equal(codexModelSupportsSpeed('Gpt-68', 'fast'), false);
    const other = { ...next, value: 'GPT-68', speeds: null };
    for (const models of [[other, next], [next, other]]) {
        assert.equal(applyRemoteModelCatalog({ version: 1, revision: 7, models }), true);
        assert.equal(codexModelSupportsSpeed('gpt-68', 'ultrafast'), true);
        assert.equal(codexModelSupportsSpeed('Gpt-68', 'ultrafast'), false);
    }
    for (const bad of [{ cli: ['codex'], speeds: null }, { label: ' Next' }])
        assert.equal(applyRemoteModelCatalog({ version: 1, revision: 8, models: [{ ...next, ...bad }] }), false);
    assert.equal(applyRemoteModelCatalog({ version: 1, revision: 2_147_483_648, models: [] }), false);
    assert.equal(codexModelSupportsSpeed('gpt-68', 'ultrafast'), true);
});

const { test, expect } = require('@playwright/test');
const { readFileSync } = require('node:fs');
const path = require('node:path');

// Epic cards (VIBE-443) on the real Board page with a synthetic API. The stand-in server reads lists with
// the page's own parser, which BoardEpicsTests.cs holds to the same cases as the real one.
const LANES = [['backlog', 'Backlog', '#64748b'], ['ready', 'Ready', '#3b82f6'], ['progress', 'In Progress', '#8b5cf6'], ['review', 'Review', '#06b6d4'], ['done', 'Done', '#10b981']]
    .map(([id, name, color], position) => ({ id, name, color, position }));
const card = (n, columnId, title, more = {}) => ({ id: `card-${n}`, key: `VB-AAAAA-${n}`, displayId: `VIBE-${n}`, boardId: 'main', isCurrentProject: true, title,
    description: 'What this card needs.', columnId, position: 0, type: 'task', priority: 'medium', tags: [], assignee: 'base:claude', commentCount: 0,
    comments: [], commits: [], sessions: [], attachments: [], linkedCards: [], ...more });
const list = (...lines) => `Build in order.\n\n## Cards in this epic\n${lines.join('\n')}`;
const FOREIGN = { id: 'front-110', key: 'VRF-BBBBB-110', displayId: 'FRNT-108', title: 'Hosted board: owner writes only', boardId: 'front', boardName: 'Front-end',
    columnId: 'x', laneName: 'Review', laneColor: '#06b6d4', blocked: false, flagged: false, isCurrentProject: false, live: false, assignee: 'base:codex' };
const DROPPED = { ...FOREIGN, id: 'front-111', key: 'VRF-BBBBB-111', displayId: 'FRNT-109', title: 'Retired import',
    columnId: 'retired', laneName: 'NOT DOING', laneColor: '#dc2626' };
const EPICS = [
    card(165, 'progress', 'Azure DevOps board: pull work items into a dedicated board', { type: 'feature', description:
        list('1. !VB-AAAAA-166 A', '2. !VB-AAAAA-167 B', '3. !VB-AAAAA-168 C', '4. !VB-AAAAA-169 D', '- !VB-AAAAA-171 Badges') }),
    card(442, 'ready', 'Make the local board the source of truth', { type: 'feature', assignee: '', description: list('1. !VRF-BBBBB-110', '2. !VB-AAAAA-235 Desktop', '- !VB-AAAAA-236 Tracker') })];
const CARDS = [
    card(167, 'progress', 'ADO board B: client, pull service and scheduler', { activeTabId: 'tab', activeSessionId: 'session' }),
    card(168, 'ready', 'ADO board C: comment and session delivery'), card(169, 'ready', 'ADO board D: settings panel, badges and docs'),
    card(207, 'ready', 'Review requests C: send requests and sessions'), card(208, 'ready', 'Review requests D: reviewer desktop list'),
    card(209, 'ready', 'Review requests E: Request review from a card'), card(235, 'ready', 'Desktop: stop collaborator writes'),
    card(236, 'ready', 'Tracker pulls only create cards', { blocked: true }), card(171, 'backlog', 'Tracker badges: link the issue', { type: 'bug' }),
    card(396, 'backlog', 'Add Homebrew installation through a tap', { type: 'feature' }), card(441, 'review', 'Have agents move review-ready work', { type: 'bug' }),
    card(166, 'done', 'ADO board A: shared tracker helpers'), card(164, 'done', 'Performance and memory review')];
const laneOf = item => LANES.find(lane => lane.id === item.columnId);

/** The text the real server writes (BoardEpics.Write), without the special cases its own tests cover. */
function writeEpic({ before = '', items = [], after = '' }) {
    const line = (item, mark) => `${mark} !${item.key}${item.label ? ` ${item.label}` : ''}`;
    const lines = [...items.filter(item => item.ordered).map((item, index) => line(item, `${index + 1}.`)), ...items.filter(item => !item.ordered).map(item => line(item, '-'))];
    return [before.trimEnd(), lines.length ? `## Cards in this epic\n${lines.join('\n')}` : '', after.trim()].filter(Boolean).join('\n\n');
}

/** The Board's server, in memory: just the routes this page uses, with lists kept in the descriptions. */
class FakeBoard {
    constructor(lib, { epics, shared, failing, cards }) {
        Object.assign(this, { lib, shared, failing, created: [], lists: [], saved: [], errors: [], elsewhere: [], next: 443 });
        this.cards = structuredClone([...(epics ? EPICS : []), ...CARDS]).map((item, position) => ({ ...item, ...cards[item.id.slice(5)], position }));
    }

    find(id) { return this.cards.find(item => item.id === id); }
    /** "#168 -171": the numbers an epic lists, "#" in order and "-" any time. */
    epicOf(id) { return this.lib.parseEpic(this.find(id).description)?.items.map(entry => `${entry.ordered ? '#' : '-'}${entry.key.split('-').at(-1)}`).join(' '); }

    listed(item) {
        const lane = laneOf(item);
        return { id: item.id, key: item.key, displayId: item.displayId, title: item.title, boardId: 'main', boardName: 'VibeRails', columnId: lane.id, laneName: lane.name,
            laneColor: lane.color, blocked: Boolean(item.blocked), flagged: Boolean(item.flagged), isCurrentProject: true, live: Boolean(item.activeTabId || item.hasActiveDesktopAgent),
            inDesktopApp: Boolean(item.hasActiveDesktopAgent && !item.activeTabId), assignee: item.assignee };
    }

    byKey(key) {
        const item = this.cards.find(entry => entry.key === key);
        return item ? this.listed(item) : [FOREIGN, DROPPED].find(other => other.key === key) ?? null;
    }

    epic(item) {
        const parsed = this.lib.parseEpic(item.description);
        return parsed && { card: this.listed(item), items: parsed.items.map(entry => ({ ...entry, card: this.byKey(entry.key) })) };
    }

    membership(epic, id) {
        const rows = this.lib.epicRows(epic.items), row = rows.find(entry => entry.card?.id === id);
        return row ? [{ epic: epic.card, number: row.number, orderedCount: rows.filter(entry => entry.number).length, waitsFor: row.waitsFor?.card || null,
            next: rows.find(entry => entry.waitsFor === row)?.card || null }] : [];
    }

    detail(item) {
        const epics = this.cards.map(other => this.epic(other)).filter(Boolean);
        return { ...item, epic: this.epic(item) || undefined, inEpics: epics.flatMap(epic => this.membership(epic, item.id)) };
    }

    async changeList(id, body) {
        const target = this.find(id);
        this.lists.push(body);
        await this.hold; // A test keeps the answer back to act while a change is on its way.
        if (this.failing) return { status: 409, json: { error: this.failing } };
        target.description = this.withList(target.description, items => body.items || [...items, ...body.add]);
        return { json: this.detail(target) };
    }

    withList(text, change) {
        const parsed = this.lib.parseEpic(text) || { before: text, items: [], after: '' };
        return writeEpic({ ...parsed, items: change(parsed.items).map(({ key, ordered }) => ({ key, ordered, label: this.byKey(key)?.title || '' })) });
    }

    async create({ epicCards = [], ...body }) {
        this.created.push({ ...body, epicCards });
        await this.hold;
        if (this.failing) return { status: 400, json: { error: this.failing } };
        const description = this.withList(body.description, items => [...items, ...epicCards.filter(({ key }) => !items.some(item => item.key === key))]);
        const saved = card(this.next++, body.columnId || 'ready', body.title, { ...body, description, columnId: body.columnId || 'ready' });
        this.cards.unshift(saved);
        return { json: this.detail(saved) };
    }

    async update(id, body) {
        const { epicText, ...fields } = body, target = this.find(id);
        this.saved.push(body);
        await this.holdSave;
        Object.assign(target, fields);
        if (epicText !== undefined) target.description = writeEpic({ before: epicText, items: this.lib.parseEpic(target.description)?.items || [] });
        return { json: this.detail(target) };
    }

    // A tile's excerpt never holds the list, so the page must take it from `epics`.
    tile(item) { return { ...item, description: item.description.slice(0, 15) }; }

    page(query) {
        const match = this.cards.filter(item => !query.get('type') || item.type === query.get('type'));
        const lanes = LANES.map(lane => {
            const count = match.filter(item => item.columnId === lane.id).length;
            return { columnId: lane.id, totalCount: this.cards.filter(item => item.columnId === lane.id).length, filteredCount: count, nextOffset: count, hasMore: false, continuationToken: 'x' };
        });
        return { json: { cards: match.map(item => this.tile(item)), epics: this.cards.map(item => this.epic(item)).filter(Boolean), lanes,
            totalCount: this.cards.length, filteredCount: match.length, flaggedCount: 0, blockedCount: 1, assignees: [] } };
    }

    search(query) {
        const hits = [...this.cards, ...this.elsewhere].filter(item => item.title.toLowerCase().includes(query.get('q').toLowerCase()));
        return { json: { cards: hits.map(item => ({ ...this.tile(item), projectPath: 'C:/fixture', boardName: 'VibeRails', columnName: laneOf(item).name, snippet: '' })),
            tiles: hits.map(item => ({ card: this.tile(item), isCurrentProject: true })) } };
    }

    activity({ cardIds }) {
        const cards = this.cards.filter(item => cardIds.includes(item.id)).map(({ id, activeTabId = null, activeSessionId = null, hasActiveDesktopAgent = false }) =>
            ({ id, activeTabId, activeSessionId, hasActiveAutomation: false, hasWaitingAutomation: false, hasActiveDesktopAgent }));
        return { json: { cards, activeAutomationColumnIds: [], changeToken: 'same' } };
    }

    local(id) {
        const card = this.find(id) || this.elsewhere.find(item => item.id === id);
        return { json: { card: this.detail(card), isCurrentProject: card.isCurrentProject, boardName: 'VibeRails', columns: LANES } };
    }

    /** Routes in match order; `id` is the first group and `body` the request's JSON. */
    routes() {
        return [
            ['PUT', /^\/cards\/([^/]+)\/epic$/, (id, body) => this.changeList(id, body)],
            ['POST', /^\/cards$/, (id, body) => this.create(body)],
            ['GET', /^\/cards$/, (id, body, query) => this.page(query)],
            ['POST', /^\/cards\/activity$/, (id, body) => this.activity(body)],
            ['GET', /^\/cards\/(?:search|link-candidates)$/, (id, body, query) => this.search(query)],
            ['GET', /^\/local-cards\/([^/]+)$/, id => this.local(id)],
            ['PUT', /^\/cards\/([^/]+)$/, (id, body) => this.update(id, body)],
            ['GET', /^\/cards\/([^/]+)$/, id => ({ json: this.find(id) ? this.detail(this.find(id)) : {} })],
            ['GET', /^\/columns$/, () => ({ json: { columns: LANES } })],
            ['GET', /^\/boards$/, () => ({ json: { boards: [{ id: 'main', name: 'VibeRails', position: 0, shared: this.shared, columns: LANES }] } })]
        ];
    }

    answer(request) {
        const url = new URL(request.url());
        if (url.pathname === '/api/v1/context') return { json: { isInGit: true, rootPath: 'C:/fixture' } };
        const path = url.pathname.replace('/api/v1/board', '');
        const [, pattern, run] = this.routes().find(([method, route]) => method === request.method() && route.test(path)) || [];
        return run ? run(path.match(pattern)[1], request.postData() ? request.postDataJSON() : null, url.searchParams) : { json: {} };
    }
}

async function mount(page, { epics = true, shared = false, tab = 'epics', failing = null, cards = {} } = {}) {
    // The page's modules have no package.json, so Node can't import the file itself.
    const source = readFileSync(path.resolve(__dirname, '../../VibeRails/wwwroot/js/modules/board-epics.js'), 'utf8');
    const board = new FakeBoard(await import(`data:text/javascript,${encodeURIComponent(source)}`), { epics, shared, failing, cards });
    await page.addInitScript(saved => {
        sessionStorage.setItem('viberails_tab', 'board-fixture');
        if (!localStorage.getItem('viberails.board.epics.v1')) localStorage.setItem('viberails.board.epics.v1', JSON.stringify({ tab: saved, closed: [] }));
    }, tab);
    await page.routeWebSocket('**/api/v1/events/ws*', () => {});
    await page.route('**/api/v1/**', async route => route.fulfill(await board.answer(route.request())));
    page.on('pageerror', error => board.errors.push(error.message));
    await page.goto('/?view=board', { waitUntil: 'domcontentloaded' });
    await expect(page.locator('.board-view')).not.toHaveClass(/is-loading/, { timeout: 15000 });
    await expect(page.locator('.board-lane')).toHaveCount(5);
    await page.addStyleTag({ content: '[class*="setup"], [id*="setup"] { display: none !important; }' });
    return board;
}

const tab = (page, name) => page.getByRole('tab', { name });
const tick = (page, n) => page.locator(`[data-board-lanes] [data-board-card-select="card-${n}"]`);
const tile = (page, n) => page.locator(`[data-board-lanes] [data-card-id="card-${n}"]`);
const block = (page, n) => page.locator(`[data-epic-block="card-${n}"]`);
const head = page => page.locator('.board-head');
const row = (page, n) => page.locator(`[data-epic-key="VB-AAAAA-${n}"]`);
const save = page => page.locator('[data-board-save-card]');
const fits = page => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth);

const adoLanes = ['done', 'progress', 'ready', 'ready', 'backlog'];
const laneColors = new Map(LANES.map(lane => [lane.id, lane.color]));
laneColors.set(FOREIGN.columnId, FOREIGN.laneColor);
laneColors.set(DROPPED.columnId, DROPPED.laneColor);

async function expectLaneBar(host, lanes) {
    await expect(host.getByRole('img', { name: `${lanes.length} cards`, exact: true })).toBeVisible();
    await expect(host).not.toContainText(/\d+ of \d+ done/);
    const segments = host.locator('.board-epic-bar > i');
    await expect(segments).toHaveCount(lanes.length);
    const { colors, neutral, widths } = await segments.evaluateAll(nodes => {
        // Normalize the browser's computed rgb() colors to the same hex values as the Board response.
        const context = new OffscreenCanvas(1, 1).getContext('2d');
        const color = value => { context.fillStyle = value; return context.fillStyle; };
        return {
            colors: nodes.map(node => color(getComputedStyle(node).backgroundColor)),
            neutral: color(getComputedStyle(nodes[0]).getPropertyValue('--color-border')),
            widths: nodes.map(node => node.getBoundingClientRect().width)
        };
    });
    expect(colors).toEqual(lanes.map(lane => lane === null ? neutral : laneColors.get(lane)));
    expect(Math.min(...widths)).toBeGreaterThan(0);
    expect(Math.max(...widths) - Math.min(...widths)).toBeLessThan(1);
}

test('the Epics tab lists every epic, folds each one and is remembered', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const state = await mount(page, { tab: 'lanes' });
    await expect(page.locator('[data-board-epics]')).toBeHidden();
    await tab(page, /Epics/).focus();
    await tab(page, 'Lanes').focus();
    await page.keyboard.press('ArrowRight');
    await expect(tab(page, /Epics\s*2/)).toBeFocused();
    await expect(page.locator('[data-board-canvas]')).toBeHidden();
    await expectLaneBar(block(page, 165), adoLanes);
    await expect(block(page, 165)).toContainText('after 2');
    await expect(block(page, 165)).toContainText('1 working');
    await expect(block(page, 165).getByRole('button', { name: 'Go to agent on VIBE-167' })).toBeVisible();
    await expect(block(page, 165).getByRole('button', { name: 'Start work on VIBE-171' })).toBeVisible();
    await expect(block(page, 442)).toContainText('Front-end · Review');
    await expect(block(page, 442)).toContainText('1 blocked');
    await page.screenshot({ path: testInfo.outputPath('epics-tab.png') });
    await page.locator('[data-epic-toggle="card-165"]').press('Enter');
    await expect(page.locator('#board-epic-card-165')).toBeHidden();
    await expect(page.locator('[data-epic-toggle="card-165"]')).toBeFocused();
    await page.goto('/?view=board', { waitUntil: 'domcontentloaded' });
    await expect(page.locator('#board-epic-card-442')).toBeVisible({ timeout: 15000 });
    await expect(page.locator('#board-epic-card-165')).toBeHidden();
    // A filter narrows the lanes; it never hides an epic or changes its count.
    await tab(page, 'Lanes').click();
    await page.locator('[data-board-filter-type]').selectOption('bug');
    await expect(tile(page, 171)).toBeVisible();
    await expect(tile(page, 168)).toHaveCount(0);
    await tab(page, /Epics/).click();
    await expectLaneBar(block(page, 165), adoLanes);
    expect(state.errors).toEqual([]);
});

test('the tile and tab keep every lane color in row order, even for folded, live, dropped and missing cards', async ({ page }) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const description = list('- !VB-AAAAA-171 Badges', '1. !VB-AAAAA-166 A', '2. !VB-AAAAA-167 B',
        '3. !VRF-BBBBB-111 Retired', '4. !VB-AAAAA-999 Deleted', '5. !VB-AAAAA-168 C',
        '- !VB-AAAAA-169 D', '- !VB-AAAAA-207 Requests', '- !VB-AAAAA-441 Review');
    const state = await mount(page, { tab: 'lanes', cards: { 165: { description } } });
    // Numbered cards come first. The any-time card at the top of the text comes after them.
    const lanes = ['done', 'progress', 'retired', null, 'ready', 'backlog', 'ready', 'ready', 'review'];
    await expect(tile(page, 165).locator('.board-epic-item')).toHaveCount(8);
    await expectLaneBar(tile(page, 165), lanes);
    await tab(page, /Epics/).click();
    const epic = block(page, 165);
    await expect(epic.locator('.board-epic-row')).toHaveCount(lanes.length);
    await expect(epic).toContainText('1 working');
    await expect(epic).toContainText('NOT DOING');
    await expect(epic).toContainText('Not found');
    await expectLaneBar(epic, lanes);
    await epic.getByRole('button', { name: /^Edit/ }).click();
    await expect(page.locator('[data-epic-count]')).toHaveText(String(lanes.length));
    expect(state.errors).toEqual([]);
});

test('a lane tag is readable in any lane color, and every row says who has its card', async ({ page }) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const state = await mount(page);
    const agent = title => page.locator('.board-epic-row', { hasText: title }).locator('.board-epic-agent');
    await expect(agent('ADO board B')).toHaveText('Agent: Claude');
    await expect(agent('Hosted board: owner writes only')).toHaveText('Agent: Codex');
    await expect(agent('ADO board B').locator('img')).toHaveAttribute('src', /claude/);
    const contrast = () => page.locator('.board-lane-tag').evaluateAll(tags => {
        const context = new OffscreenCanvas(1, 1).getContext('2d', { willReadFrequently: true });
        const light = color => {
            context.fillStyle = color;
            context.fillRect(0, 0, 1, 1);
            const [r, g, b] = [...context.getImageData(0, 0, 1, 1).data].map(value => value / 255).map(value => value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        };
        const ratios = ['#000000', '#ffffff', '#ff0000', '#00ff00', '#0000ff', '#ffff00', '#64748b'].map(color => {
            tags[0].style.setProperty('--lane-color', color);
            const style = getComputedStyle(tags[0]), [high, low] = [light(style.color), light(style.backgroundColor)].sort((a, b) => b - a);
            return (high + 0.05) / (low + 0.05);
        });
        return Math.min(...ratios);
    });
    expect(await contrast()).toBeGreaterThan(4.5);
    expect(state.errors).toEqual([]);
});

test('a filter on the lanes never changes who is working, and an epic keeps its name beside its chips', async ({ page }) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const state = await mount(page, { tab: 'lanes', cards: { 168: { hasActiveDesktopAgent: true, flagged: true }, 169: { blocked: true } } });
    const seen = async () => {
        await tab(page, /Epics/).click();
        const text = await block(page, 165).innerText();
        await tab(page, 'Lanes').click();
        return text;
    };
    const before = await seen();
    expect(before).toContain('2 working');
    expect(before).toContain('In a desktop app');
    await page.locator('[data-board-filter-type]').selectOption('bug');
    await expect(tile(page, 168)).toHaveCount(0);
    expect(await seen()).toBe(before);
    await tab(page, /Epics/).click();
    for (const width of [1200, 1040, 1000, 900, 855, 800, 390]) {
        await page.setViewportSize({ width, height: 930 });
        const name = await block(page, 165).locator('.board-epic-name').boundingBox();
        expect(name.width, `at ${width}px`).toBeGreaterThan(120);
        expect(await fits(page)).toBe(true);
    }
    expect(state.errors).toEqual([]);
});

test('listed cards keep their tiles, and nothing on the Board selects or bulk-deletes cards', async ({ page }) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const state = await mount(page, { tab: 'lanes' });
    await expect(page.locator('[data-board-lanes] .board-card')).toHaveCount(state.cards.length);
    await expect(page.getByRole('button', { name: /Select cards|Delete selected/ })).toHaveCount(0);
    await expect(tile(page, 165).locator('.board-type-chip')).toHaveText('Epic');
    await expectLaneBar(tile(page, 165), adoLanes);
    await expect(tile(page, 168).locator('.board-epic-member')).toContainText('after VIBE-167');
    await expect(tile(page, 207).locator('.board-epic-member')).toHaveCount(0);
    // The epic's rows open the card they name, not the epic behind them.
    await tile(page, 165).getByRole('button', { name: /^VIBE-168:/ }).click();
    await expect(page.locator('#board-card-title')).toHaveValue('ADO board C: comment and session delivery');
    await expect(page.locator('[data-board-in-epics]')).toContainText('Card 3 of 4 in order. Waits for VIBE-167, In Progress.');
    await page.locator('[data-board-in-epics]').getByRole('button').click();
    await expect(page.locator('#board-card-title')).toHaveValue(/^Azure DevOps board/);
    expect(state.errors).toEqual([]);
});

test('Share card warns about commits and recordings on both the epic and its listed cards', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await page.route('**/cards/*/sharing-links', route => route.fulfill({ json: { success: true, links: [] } }));
    const panel = page.locator('[data-card-sharing]');
    const warning = panel.locator('[data-card-share-epic-warning]');
    for (const id of [165, 168, 207]) {
        await tile(page, id).locator('.board-card-title').click();
        await panel.locator('summary').click();
        await expect(panel.getByRole('button', { name: 'Create link' })).toBeEnabled();
        if (id === 207) await expect(warning).toBeHidden();
        else {
            await expect(warning).toBeVisible();
            await expect(warning).toContainText('commits and session recordings may show work from other cards in this epic');
            await panel.getByLabel('Only people I list').check();
            await expect(warning).toBeVisible();
        }
        await page.locator('.modal .btn-close').click();
        await expect(panel).toHaveCount(0);
    }
    expect(state.errors).toEqual([]);
});

test('New epic card is on the Epics tab only, whatever the width', async ({ page }) => {
    await mount(page, { tab: 'lanes' });
    for (const width of [390, 1024, 1101, 1440, 1920]) {
        await page.setViewportSize({ width, height: 900 });
        await tab(page, 'Lanes').click();
        await expect(head(page).getByRole('button', { name: 'Create card' })).toBeVisible();
        await expect(page.getByRole('button', { name: 'New epic card' }), `Lanes at ${width}`).toHaveCount(0);
        await tab(page, /Epics/).click();
        await expect(head(page).getByRole('button', { name: 'New epic card' }), `Epics at ${width}`).toBeInViewport({ ratio: 1 });
    }
});

test('New epic card: tick across lanes and a search, keep the order, name it, and it is there', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 1640, height: 930 });
    const state = await mount(page);
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await expect(page.locator('[data-board-canvas]')).toBeVisible();
    await expect(head(page).getByRole('button', { name: 'New epic card' })).toBeHidden(); // Pressing it again would lose the ticks.
    // Cancel drops the ticks and has to be found at a glance, so it has the danger look instead of muted text.
    const cancel = page.getByRole('button', { name: 'Cancel', exact: true });
    await expect(cancel).toHaveCSS('color', 'rgb(252, 165, 165)');
    await expect(cancel).toHaveCSS('border-top-color', 'rgb(164, 82, 97)');
    await expect(tick(page, 168)).toHaveCount(0);
    await expect(tile(page, 168).locator('.is-taken')).toHaveText('In VIBE-165');
    await expect(tile(page, 165).locator('.is-taken')).toHaveText('This is an epic');
    await page.getByLabel('Keep the order I tick them in').check();
    await tick(page, 208).check();
    await tick(page, 441).check();
    await tile(page, 441).locator('.board-card-title').click(); // A tile is only its tick box now.
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    await page.screenshot({ path: testInfo.outputPath('picking.png') });
    await page.locator('[data-board-search]').fill('Homebrew');
    await page.locator('[data-board-search-results] [data-board-card-select="card-396"]').check();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    await page.locator('[data-board-search]').fill('');
    await page.locator('[data-board-filter-type]').selectOption('bug');
    await expect(page.locator('.board-view')).not.toHaveClass(/is-loading/);
    await expect(page.locator('[data-epic-pick-status]')).toHaveText('3 ticked');
    await expect(tile(page, 441).locator('.board-card-select')).toHaveAttribute('data-order', '2');
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(page.locator('.modal-title')).toHaveText('New epic card');
    await expect(page.locator('#board-card-type')).toBeHidden();
    await page.screenshot({ path: testInfo.outputPath('new-epic.png') });
    // Closing the dialog comes back to the ticks.
    await page.locator('.modal .btn-close').click();
    const leave = page.getByRole('alertdialog').getByRole('button', { name: /Discard|Leave|Close/ });
    if (await leave.count()) await leave.first().click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    await expect(page.locator('[data-epic-pick-list] li')).toHaveCount(3);
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await row(page, 396).getByRole('button', { name: /^Move/ }).press('ArrowUp');
    await page.locator('#board-card-title').fill('Release week');
    await page.locator('[data-board-composer="description"] [data-board-composer-input]').fill('Ship it.');
    await save(page).click();
    await expect.poll(() => state.created.length).toBe(1);
    expect(state.created[0].type).toBe('feature');
    expect(state.created[0]).toMatchObject({ description: 'Ship it.', epicCards: [208, 396, 441].map(n => ({ key: `VB-AAAAA-${n}`, ordered: true, cardId: `card-${n}` })) });
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.find('card-443').description).toBe('Ship it.\n\n## Cards in this epic\n1. !VB-AAAAA-208 Review requests D: reviewer desktop list\n2. !VB-AAAAA-396 Add Homebrew installation through a tap\n3. !VB-AAAAA-441 Have agents move review-ready work');
    await expect(page.locator('[data-board-epic-pick]')).toBeHidden();
    await expectLaneBar(block(page, 443), ['ready', 'backlog', 'review']);
    expect(state.errors).toEqual([]);
});

test('Add cards sends only the ticks, and a refused request keeps them', async ({ page }) => {
    const state = await mount(page, { failing: 'The Board is busy.' });
    await page.locator('[data-epic-add="card-442"]').click();
    await expect(page.locator('[data-epic-pick-title]')).toHaveText('Tick the cards to add to Make the local board the source of truth');
    await tick(page, 207).check();
    await tick(page, 209).check();
    await page.getByRole('button', { name: 'Add 2 cards' }).click();
    await expect(page.getByText('The Board is busy.')).toBeVisible();
    await expect(tick(page, 209)).toBeChecked();
    state.failing = null;
    await page.getByRole('button', { name: 'Add 2 cards' }).click();
    await expectLaneBar(block(page, 442), [FOREIGN.columnId, 'ready', 'ready', 'ready', 'ready']);
    expect(state.lists.at(-1)).toEqual({ add: [207, 209].map(n => ({ key: `VB-AAAAA-${n}`, ordered: false, cardId: `card-${n}` })) });
    await page.locator('[data-epic-add="card-442"]').click();
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await expect(page.locator('[data-epic-add="card-442"]')).toBeFocused();
    expect(state.errors).toEqual([]);
});

test('the card dialog orders, adds and removes cards at once, and saves the text apart from the list', async ({ page }, testInfo) => {
    await page.setViewportSize({ width: 1440, height: 950 });
    const state = await mount(page);
    await block(page, 165).getByRole('button', { name: /^Edit/ }).click();
    const text = page.locator('[data-board-composer="description"] [data-board-composer-input]');
    await expect(text).toHaveValue('Build in order.');
    await expect(page.locator('#board-card-type')).toBeHidden();
    await expect(page.locator('[data-epic-count]')).toHaveText('5');
    await page.screenshot({ path: testInfo.outputPath('epic-dialog.png') });

    const grip = row(page, 169).getByRole('button', { name: /^Move/ });
    await grip.press('ArrowUp');
    await expect.poll(() => state.epicOf('card-165')).toBe('#166 #167 #169 #168 -171');
    await expect(grip).toBeFocused();
    expect(state.lists[0].expected.map(item => item.key.split('-').at(-1))).toEqual(['166', '167', '168', '169', '171']);
    await row(page, 166).getByRole('button', { name: /^Take/ }).click();
    await expect.poll(() => state.epicOf('card-165')).toBe('#167 #169 #168 -171');
    await expect(page.locator('[data-epic-count]')).toHaveText('4');
    await page.getByRole('button', { name: 'Put all in order' }).click();
    await expect.poll(() => state.epicOf('card-165')).toBe('#167 #169 #168 #171');
    await page.locator('#board-epic-add').fill('homebrew');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VIBE-396/ }).click();
    await expect.poll(() => state.epicOf('card-165')).toBe('#167 #169 #168 #171 #396');
    await expect(page.locator('[data-epic-count]')).toHaveText('5');
    await expect(page.locator('#board-epic-add')).toBeFocused();

    // Drag by the handle, from the order to Any time.
    await page.locator('#board-epic-add').scrollIntoViewIfNeeded(); // Both lists above it are on screen.
    const from = await row(page, 167).getByRole('button', { name: /^Move/ }).boundingBox(), to = await page.locator('[data-epic-zone="any"]').boundingBox();
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(from.x + from.width / 2, from.y + 40, { steps: 4 });
    // Rows slide aside for 130 ms and ignore the pointer meanwhile, so keep moving until this one lands.
    await expect.poll(async () => {
        await page.mouse.move(to.x + 40 + Math.random() * 20, to.y + to.height / 2, { steps: 3 });
        return page.locator('[data-epic-zone="any"] [data-epic-key="VB-AAAAA-167"]').count();
    }).toBe(1);
    await page.mouse.up();
    await expect.poll(() => state.epicOf('card-165')).toBe('#169 #168 #171 #396 -167');

    // A list someone else changed is refused, said out loud, and put back.
    state.failing = 'This epic\'s list changed while you were editing it. Check it and try again.';
    await row(page, 396).getByRole('button', { name: /^Take/ }).click();
    await expect(page.getByText('This epic\'s list changed while you were editing it.')).toBeVisible();
    await expect(row(page, 396)).toBeVisible();
    state.failing = null;

    await text.fill('A better goal.');
    await save(page).click();
    await expect.poll(() => state.saved.length).toBe(1);
    expect(state.saved[0]).toEqual({ epicText: 'A better goal.' });
    expect(state.epicOf('card-165')).toBe('#169 #168 #171 #396 -167');
    expect(state.errors).toEqual([]);
});

test('an ordinary card becomes an epic from More actions, and back when its list is empty', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await tile(page, 207).locator('.board-card-title').click();
    await expect(page.locator('.board-epic-edit')).toHaveCount(0);
    await page.getByRole('button', { name: 'More actions' }).click();
    await page.getByRole('button', { name: 'Make this an epic card' }).click();
    await expect(page.locator('#board-epic-add')).toBeFocused();
    // Nothing is listed yet, so neither empty list may claim there are cards.
    await expect(page.locator('[data-epic-zone="any"]')).toHaveAttribute('data-empty', 'Cards that can happen any time go here.');
    await page.keyboard.type('homebrew');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VIBE-396/ }).click();
    await expect.poll(() => state.epicOf('card-207')).toBe('-396');
    await expect(page.locator('[data-card-share-epic-warning]')).not.toHaveAttribute('hidden');
    await expect(page.locator('#board-card-type')).toBeHidden();
    expect(state.find('card-207').description).toMatch(/^What this card needs\.\n\n## Cards in this epic\n/);
    await expect(tile(page, 207).locator('.board-type-chip')).toHaveText('Epic');
    await expect(page.locator('[data-board-make-epic]')).toHaveCount(0);
    await row(page, 396).getByRole('button', { name: /^Take/ }).click();
    await expect.poll(() => state.find('card-207').description).toBe('What this card needs.');
    await expect(page.locator('#board-card-type')).toBeVisible();
    await expect(page.locator('[data-card-share-epic-warning]')).toHaveAttribute('hidden');
    // Nothing else changed, so closing asks nothing and saves nothing.
    await page.locator('.modal .btn-close').click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.saved).toEqual([]);
    expect(state.errors).toEqual([]);
});

test('Share card warns as soon as a refused first change shows the list someone else saved', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await page.route('**/cards/*/sharing-links', route => route.fulfill({ json: { success: true, links: [] } }));
    await tile(page, 207).locator('.board-card-title').click();
    const panel = page.locator('[data-card-sharing]');
    const warning = panel.locator('[data-card-share-epic-warning]');
    await panel.locator('summary').click();
    await expect(warning).toBeHidden();
    await page.getByRole('button', { name: 'More actions' }).click();
    await page.getByRole('button', { name: 'Make this an epic card' }).click();
    // Another window lists a card on it first, so this dialog's first change is refused and it reads the list again.
    state.find('card-207').description = state.withList(state.find('card-207').description, () => [{ key: 'VB-AAAAA-208', ordered: false }]);
    state.failing = 'This epic\'s list changed while you were editing it. Check it and try again.';
    await page.locator('#board-epic-add').fill('homebrew');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VIBE-396/ }).click();
    await expect(row(page, 208)).toBeVisible();
    // The list on screen and the warning come from the same read, not from the dialog's next poll.
    expect(await warning.isVisible()).toBe(true);
    expect(state.epicOf('card-207')).toBe('-208');
    expect(state.errors).toEqual([]);
});

test('an agent starting or stopping moves the epic without repainting the lanes', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    const poll = () => page.evaluate(() => window.app.boardController.refreshSessionActivity());
    await tile(page, 208).evaluate(node => { node.dataset.kept = 'yes'; });
    await expect(tile(page, 165).locator('.board-epic-item[data-state="live"]')).toHaveCount(1);
    Object.assign(state.find('card-167'), { activeTabId: null, activeSessionId: null });
    await poll();
    await expect(tile(page, 165).locator('.board-epic-item[data-state="live"]')).toHaveCount(0);
    await tab(page, /Epics/).click();
    await expect(block(page, 165)).not.toContainText('working');
    await expect(tile(page, 208)).toHaveAttribute('data-kept', 'yes');
});

test('a shared board shows its epics and offers no changes', async ({ page }) => {
    const state = await mount(page, { shared: true });
    await expectLaneBar(block(page, 165), adoLanes);
    await expect(head(page).getByRole('button', { name: 'New epic card' })).toBeDisabled();
    await expect(page.locator('[data-epic-add], [data-epic-start]')).toHaveCount(0);
    await block(page, 165).getByRole('button', { name: /^Open/ }).click();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(5);
    await expect(page.locator('[data-epic-grip]').first()).toBeHidden();
    await expect(page.locator('#board-epic-add')).toBeDisabled();
    expect(state.errors).toEqual([]);
});

test('no epics yet, and every width from a phone up', async ({ page }, testInfo) => {
    await mount(page, { epics: false });
    await expect(page.locator('.board-epic-empty')).toContainText('No epics yet');
    await page.locator('.board-epic-empty').getByRole('button', { name: 'New epic card' }).click();
    await expect(page.locator('[data-board-epic-pick]')).toBeVisible();
    for (const width of [320, 390, 768, 1024, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        expect(await fits(page), `picking at ${width}`).toBeTruthy();
        await expect(page.getByRole('button', { name: 'Next: name the epic' })).toBeInViewport();
    }
    const full = await page.context().newPage();
    const state = await mount(full);
    for (const width of [320, 390, 768, 1024, 1440]) {
        await full.setViewportSize({ width, height: 900 });
        expect(await fits(full), `Epics tab at ${width}`).toBeTruthy();
        await expect(head(full).getByRole('button', { name: 'New epic card' })).toBeInViewport();
        if (width === 390) await full.screenshot({ path: testInfo.outputPath('epics-phone.png') });
    }
    expect(state.errors).toEqual([]);
});

test('Go to agent never starts an agent, even when its terminal has just closed', async ({ page }) => {
    const state = await mount(page);
    const launches = [];
    page.on('request', request => { if (request.method() === 'POST' && /launch/.test(request.url())) launches.push(request.url()); });
    // The button is on screen; the agent ends before the click.
    Object.assign(state.find('card-167'), { activeTabId: null, activeSessionId: null });
    await block(page, 165).getByRole('button', { name: 'Go to agent on VIBE-167' }).click();
    await expect(page.locator('#board-card-title')).toHaveValue(/ADO board B/);
    await page.locator('.modal .btn-close').click();
    // An agent in a desktop app has no terminal here to go to, and the row must not offer a second one.
    state.find('card-171').hasActiveDesktopAgent = true;
    await page.evaluate(() => window.app.boardController.refreshSessionActivity());
    const listed = block(page, 165).locator('.board-epic-row', { hasText: 'VIBE-171' });
    await expect(listed).toContainText('In a desktop app');
    await expect(listed.getByRole('button', { name: /agent|Start work/ })).toHaveCount(0);
    expect(launches).toEqual([]);
});

test('a poll that changes nothing leaves an epic tile alone', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    const poll = () => page.evaluate(() => window.app.boardController.refreshSessionActivity());
    const summary = id => tile(page, id).locator('[data-epic-summary]');
    await summary(442).evaluate(node => { node.kept = true; });
    Object.assign(state.find('card-167'), { activeTabId: null, activeSessionId: null });
    await poll();
    await expect(tile(page, 165).locator('.board-epic-item[data-state="live"]')).toHaveCount(0);
    expect(await summary(442).evaluate(node => node.kept === true)).toBe(true);
});

/** Removes a card from epic 165 and keeps the server's answer back until the returned function is called. */
async function removeWithoutAnAnswer(page, state) {
    await block(page, 165).getByRole('button', { name: /^Edit/ }).click();
    let answer;
    state.hold = new Promise(resolve => { answer = resolve; });
    await row(page, 171).getByRole('button', { name: /^Take/ }).click();
    await expect.poll(() => state.lists.length).toBe(1);
    return answer;
}

test('Save waits for a list change, and stays open when it is refused', async ({ page }) => {
    const state = await mount(page);
    const answer = await removeWithoutAnAnswer(page, state);
    await save(page).click();
    await page.waitForTimeout(300);
    expect(state.saved).toEqual([]);
    state.failing = 'This epic\'s list changed while you were editing it. Check it and try again.';
    answer();
    await expect(page.getByText('This epic\'s list changed while you were editing it.')).toBeVisible();
    await expect(row(page, 171)).toBeVisible();
    await expect(page.locator('#board-card-title')).toBeVisible();
    expect(state.saved).toEqual([]);
    // The next Save has nothing to wait for.
    state.failing = null;
    await save(page).click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.saved.length).toBe(1);
});

test('Save goes through once the list change is stored', async ({ page }) => {
    const state = await mount(page);
    const answer = await removeWithoutAnAnswer(page, state);
    await save(page).click();
    answer();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.epicOf('card-165')).toBe('#166 #167 #168 #169');
    expect(state.saved.length).toBe(1);
});

test('Start work does not start on a list that was refused, and closing the dialog does not hide it', async ({ page }) => {
    const state = await mount(page);
    const launches = [];
    page.on('request', request => { if (request.method() === 'POST' && /launch/.test(request.url())) launches.push(request.url()); });
    const answer = await removeWithoutAnAnswer(page, state);
    await page.locator('[data-board-start-work]').click();
    await page.locator('.modal .btn-close').click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    state.failing = 'This epic\'s list changed while you were editing it.';
    answer();
    await expect(page.getByText(state.failing)).toBeVisible();
    await page.waitForTimeout(300);
    expect(launches).toEqual([]);
    expect(state.saved).toEqual([]);
});

test('a new epic keeps its ticked cards beside a pasted list, and lists no other epic', async ({ page }) => {
    const state = await mount(page);
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await tick(page, 208).check();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await page.locator('#board-epic-add').fill('source of truth');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VIBE-442/ }).click();
    await expect(page.getByText('VIBE-442 is an epic. An epic lists ordinary cards.')).toBeVisible();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(1);
    await page.locator('#board-card-title').fill('Pasted');
    await page.locator('[data-board-composer="description"] [data-board-composer-input]').fill('Goal.\n\n## Cards in this epic\n- !VB-AAAAA-207 C');
    await save(page).click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.epicOf('card-443')).toBe('-207 -208');
});

test('the Epics tab shows while a search has text, and the search is back with the lanes', async ({ page }) => {
    await mount(page, { tab: 'lanes' });
    const results = page.locator('[data-board-search-results]');
    await page.locator('[data-board-search]').fill('review');
    await expect(results.locator('.board-card').first()).toBeVisible();
    await tab(page, /Epics/).click();
    await expect(block(page, 165)).toBeVisible();
    await expect(results).toBeHidden();
    await tab(page, 'Lanes').click();
    await expect(results.locator('.board-card').first()).toBeVisible();
    await expect(page.locator('[data-board-search]')).toHaveValue('review');
});

test('a search on screen gets its tick boxes when picking starts, and loses them when it ends', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    const results = page.locator('[data-board-search-results]');
    const found = results.locator('.board-card', { hasText: 'Homebrew' });
    const box = found.locator('[data-board-card-select]');
    await page.locator('[data-board-search]').fill('Homebrew');
    await expect(found).toBeVisible();
    await expect(box).toHaveCount(0);
    // Picking starts on the Epics tab, with the search out of sight, and brings it back.
    await tab(page, /Epics/).click();
    await expect(found).toBeHidden();
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await box.check();
    await expect(page.locator('[data-epic-pick-status]')).toHaveText('1 ticked');
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await expect(head(page).getByRole('button', { name: 'New epic card' })).toBeFocused();
    await tab(page, 'Lanes').click();
    await expect(found).toBeVisible();
    await expect(box).toHaveCount(0);
    await found.locator('.board-search-open').click();
    await expect(page.locator('#board-card-title')).toHaveValue('Add Homebrew installation through a tap');
    await page.locator('.modal .btn-close').click();
    // The same for Add cards.
    await tab(page, /Epics/).click();
    await page.locator('[data-epic-add="card-442"]').click();
    await box.check();
    await page.getByRole('button', { name: 'Add 1 card' }).click();
    await expect.poll(() => state.epicOf('card-442')).toContain('-396');
    await tab(page, 'Lanes').click();
    await expect(found).toBeVisible();
    await expect(box).toHaveCount(0);
    expect(state.errors).toEqual([]);
});

test("another board's epic can't be ticked into a new epic", async ({ page }) => {
    const state = await mount(page);
    state.elsewhere.push({ ...card(900, 'ready', 'Elsewhere: a whole epic'), boardId: 'front', description: list('- !VB-AAAAA-207 C') });
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await page.locator('[data-board-search]').fill('Elsewhere');
    await page.locator('[data-board-search-results] [data-board-card-select="card-900"]').check();
    await page.locator('[data-board-search]').fill('');
    await tick(page, 208).check();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(page.getByText('VIBE-900 is an epic. An epic lists ordinary cards.')).toBeVisible();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    await expect(page.locator('[data-epic-pick-list] li')).toHaveCount(2);
    await page.getByRole('button', { name: /^Untick VIBE-900/ }).click();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(1);
    expect(state.errors).toEqual([]);
});

test('text saved from a dialog that was open first keeps a list someone added since', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await tile(page, 207).locator('.board-card-title').click();
    await page.locator('[data-board-composer="description"] [data-board-composer-input]').fill('Better text.');
    state.find('card-207').description = 'What this card needs.\n\n## Cards in this epic\n1. !VB-AAAAA-396 Homebrew';
    await save(page).click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.saved).toEqual([{ epicText: 'Better text.' }]);
    expect(state.epicOf('card-207')).toBe('#396');
    expect(state.find('card-207').description).toMatch(/^Better text\./);
});

test('a card that is in an epic says so instead of becoming one', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await tile(page, 168).locator('.board-card-title').click();
    await page.getByRole('button', { name: 'More actions' }).click();
    await page.getByRole('button', { name: 'Make this an epic card' }).click();
    await expect(page.getByText('VIBE-168 is in the epic VIBE-165. Take it out of that one first.')).toBeVisible();
    await expect(page.locator('.board-epic-edit')).toHaveCount(0);
    await page.getByRole('button', { name: 'More actions' }).click();
    await expect(page.getByRole('button', { name: 'Make this an epic card' })).toBeVisible();
    expect(state.lists).toEqual([]);
});

test('a ticked card that became an epic meanwhile has to be unticked first', async ({ page }) => {
    const state = await mount(page);
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await tick(page, 208).check();
    await tick(page, 207).check();
    state.find('card-208').description = list('- !VB-AAAAA-396 Homebrew');
    await page.evaluate(() => window.app.boardController.refresh());
    await expect(tile(page, 208)).toContainText('This is an epic');
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(page.getByText('Untick VIBE-208 to go on: it is an epic now.')).toBeVisible();
    await expect(page.locator('[data-epic-pick-list] li')).toHaveCount(2);
    await page.getByRole('button', { name: /^Untick VIBE-208/ }).click();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(1);
});

test('the list stays as it is while a new epic is being created, and is free again when that fails', async ({ page }) => {
    const state = await mount(page);
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await tick(page, 208).check();
    await tick(page, 207).check();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await page.locator('#board-card-title').fill('Slow');
    let answer;
    state.hold = new Promise(resolve => { answer = resolve; });
    state.failing = 'VIBE-208 is an epic. An epic lists ordinary cards.';
    await save(page).click();
    await expect.poll(() => state.created.length).toBe(1);
    const take = row(page, 207).getByRole('button', { name: /^Take/ });
    await take.click();
    await row(page, 207).getByRole('button', { name: /^Move/ }).press('ArrowUp');
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(2);
    answer();
    await expect(page.getByText(state.failing)).toBeVisible();
    // Refused: the dialog, the ticks and the list are all still there to put right.
    await take.click();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(1);
    state.failing = null;
    await save(page).click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.epicOf('card-443')).toBe('-208');
    expect(state.lists).toEqual([]);
    expect(state.errors).toEqual([]);
});

test('the list stays as it is while work starts on an epic, and is free again when that fails', async ({ page }) => {
    const state = await mount(page);
    const launches = [];
    await page.route('**/api/v1/board/cards/card-165/launch', route => {
        launches.push(state.epicOf('card-165'));
        return route.fulfill({ status: 500, json: { error: 'No terminal could be opened.' } });
    });
    await block(page, 165).getByRole('button', { name: /^Edit/ }).click();
    let answer;
    state.holdSave = new Promise(resolve => { answer = resolve; });
    await page.locator('[data-board-start-work]').click();
    await expect.poll(() => state.saved.length).toBe(1);
    const take = row(page, 171).getByRole('button', { name: /^Take/ });
    await take.click();
    await expect(row(page, 171)).toBeVisible();
    answer();
    await expect(page.getByText('No terminal could be opened.')).toBeVisible();
    // What was on screen is what the agent would have been given, and nothing changed under it.
    expect(launches).toEqual(['#166 #167 #168 #169 -171']);
    expect(state.lists).toEqual([]);
    await take.click();
    await expect.poll(() => state.epicOf('card-165')).toBe('#166 #167 #168 #169');
});

test('a list that appears while the card is being saved waits too', async ({ page }) => {
    const state = await mount(page, { tab: 'lanes' });
    await tile(page, 207).locator('.board-card-title').click();
    await page.locator('#board-card-title').fill('Renamed');
    let answer;
    state.holdSave = new Promise(resolve => { answer = resolve; });
    await save(page).click();
    await expect.poll(() => state.saved.length).toBe(1);
    await page.getByRole('button', { name: 'More actions' }).click();
    await page.getByRole('button', { name: 'Make this an epic card' }).click();
    await page.locator('#board-epic-add').fill('homebrew');
    await page.waitForTimeout(500);
    await expect(page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VIBE-396/ })).toHaveCount(0);
    answer();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.lists).toEqual([]);
});

test('an older card of another project is refused by name, and one with a permanent ID is taken', async ({ page }) => {
    const state = await mount(page);
    const older = { ...card(1, 'ready', 'Older shop card'), id: 'shop-1', key: 'VB-1', displayId: 'VB-1', boardId: 'shop', isCurrentProject: false };
    state.elsewhere.push(older, { ...older, id: 'shop-2', key: 'VB-CCCCC-2', displayId: 'SHOP-2', title: 'Newer shop card' });
    const refusal = page.getByText('VB-1 "Older shop card" is an older card without a permanent ID, so only an epic in its own project can list it.').last();
    await head(page).getByRole('button', { name: 'New epic card' }).click();
    await page.locator('[data-board-search]').fill('shop card');
    const box = id => page.locator(`[data-board-search-results] [data-board-card-select="${id}"]`);
    await box('shop-1').check();
    await box('shop-2').check();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    await expect(refusal).toBeVisible();
    await box('shop-1').uncheck();
    await page.getByRole('button', { name: 'Next: name the epic' }).click();
    // The dialog's own search, before the epic is saved.
    await page.locator('#board-epic-add').fill('Older');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VB-1/ }).click();
    await expect(page.locator('.board-epic-edit-row')).toHaveCount(1);
    await expect(refusal).toBeVisible();
    await page.locator('#board-card-title').fill('Shop work');
    await save(page).click();
    await expect(page.locator('#board-card-title')).toHaveCount(0);
    expect(state.created[0].epicCards).toEqual([{ key: 'VB-CCCCC-2', ordered: false, cardId: 'shop-2' }]);
    // A saved epic says which card was picked and leaves the rest to the server.
    await block(page, 442).getByRole('button', { name: /^Edit/ }).click();
    await page.locator('#board-epic-add').fill('Older');
    await page.locator('[data-board-epic-section]').getByRole('button', { name: /^Add VB-1/ }).click();
    await expect.poll(() => state.lists.length).toBe(1);
    expect(state.lists[0].items.at(-1)).toEqual({ key: 'VB-1', ordered: false, cardId: 'shop-1' });
    expect(state.lists[0].items[0]).toEqual({ key: 'VRF-BBBBB-110', ordered: true });
    expect(state.errors).toEqual([]);
});

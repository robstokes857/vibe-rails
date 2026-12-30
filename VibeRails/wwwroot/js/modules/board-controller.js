import { attachmentSection, createEditorAttachments } from './card-editor-attachments.js';
import { composerMarkup, bindCardComposer } from './card-editor-composer.js';
import { cardEditorLayout, configureCardEditorDialog } from './card-editor.js';
import { keepShorterColumnInView } from './card-editor-columns.js';
import { codeLinksSection, renderCodeLinks } from './board-code-links.js';
import { AGENT_PURPOSES, agentPurposeLabel, matchesCommentFilter } from './agent-purpose.js';
import { cardChecksSection, bindCardChecks } from './board-card-checks.js';
import { openCheckReport, closeCheckReport } from './board-check-report.js';
import { previousWorkHtml } from './board-previous-work.js';
// ============================================
// Board (view 'board')
// ============================================
//
// A lane board for the current project: drag cards between lanes, drag lanes to
// reorder, filter the whole board down to a slice, and open a card for the full
// editor with comments.
//
// Data comes from board-api.js, a thin client over /api/v1/board/* (boards are
// per project; the server scopes every call). A project can hold several boards
// (sprints, sub-projects): the picker top-left switches between them, and the
// card editor's Lane field lists every board's lanes so a card can move across.
// Card keys (VB-n) are unique across the project. Cards are work items for LLMs: the
// assignee is an LLM picker key (base:claude / env:7:codex), "Start work" opens a
// terminal tab with the card prepended to that LLM's initial message, and the
// LLM reads/updates the card over the viberails-mcp board tools. A card's
// Sessions rail lists those terminals; a live one shows a dot on the lane card.
//
// TODO(board): "Auto Launch" — an option on the card (and/or a lane) so that
// dropping an assigned card into that lane starts work by itself. Not built yet;
// see the plan from 2026-09-09. The server side would live next to the launch
// route (BoardLaunchService).
//
// UI conventions this view follows (shared with the rest of the app):
//   - app.showModal / app.closeModal for the card and lane editors
//   - confirmDialog() for destructive confirmation, never window.confirm
//   - app.showToast for success/failure, never a bespoke toast stack
//   - Font Awesome icons and the --color-* theme tokens

import { escapeHtml, cssHexColor, confirmDialog, parseLlmSelection, getCliBrand, canonicalLlmSelection } from './utils.js';
import { mountLlmPicker, setLlmPickerValue, getEnabledLlmItems, getAllLlmItems } from './pickers/llm-picker.js';
import { launchKind } from './launch-kind.js';
import { BoardApi } from './board-api.js';
import { BoardEpicPicker } from './board-epic-picker.js';
import { BoardEpicsTab } from './board-epics-tab.js';
import { EPIC_CHIP, epicMemberHtml, epicTileHtml, indexEpics } from './board-epic-tile.js';
import { EpicSection, epicMembershipHtml, listedCard } from './board-epic-section.js';
import { descriptionText, parseEpic } from './board-epics.js';
import { BoardPicker, openBoardOrderManager } from './board-picker.js';
import { boardBrandLogo, boardTracker, cardTracker, trackerLabel } from './board-brand.js';
import { BoardLaneAgents } from './board-lane-agents.js';
import { BoardCardAssign, ASSIGN_ACTION } from './board-card-assign.js';
import { BOARD_SELECTION_STORAGE_KEY } from './board-selection.js';
import { laneAutomationSection, mountLaneAutomation, boardSettingsNavigation, newBoardNavigation, mountBoardSettingsNavigation, boardSyncSection, mountBoardSync, boardManagerSection, mountBoardManager } from './board-settings.js';
import { mountBoardManagerChip } from './board-manager.js';
import { boardJiraSection, BoardJiraPanel } from './board-jira.js';
import { boardAdoSection, BoardAdoPanel } from './board-ado.js';
import { cardOrganizeSection, bindCardOrganization } from './board-card-organize.js';
import { openBoardSharing } from './board-sharing.js';
import { openRemoteBoards } from './board-remote.js';
import { renderCardLinksSection, bindCardLinks } from './board-card-links.js';
import { BoardSearch, highlightSearchText, searchCardLocationHtml } from './board-search.js';
import { openLocalCardEditor } from './board-local-card.js';
import { cardAutomationControls, bindCardAutomations } from './board-card-automations.js';
import { cardSharingSection, bindCardSharing, updateEpicSharingWarning } from './board-card-sharing.js';
import { requestReviewSection, bindRequestReview, commitApprovalBadge } from './board-card-request-review.js';
import { cardReviewsSection, bindCardReviews } from './board-card-reviews.js';
import { contextSectionMarkup, bindCardContext } from './board-card-context.js';
import { newCardResearchMarkup, researchSectionMarkup, mountCardResearch, researchView, researchStamp, sendResearchNow } from './board-research.js';
import { mountResearchBadge, ResearchTiles } from './board-research-progress.js';
import { ResearchSection } from './board-research-view.js';
import { cardDeletionConfirmation, cardDisplayId, cardLabel } from './board-card-label.js';
import { agentMadeSummary, bindAgentProvenance } from './board-agent-provenance.js';
import { cardProvenanceHtml, ghostKeyHtml, ghostSettingHtml, ghostSummary, readGhostField } from './board-ghost.js';
import { cardHeaderSlot, mountCardHeader } from './board-card-header.js';
import { boardTextOptions, renderCommentHtml, toPlainPreview } from './board-text.js';
import { historySection, mountHistory } from './board-history.js';
import { bindBoardReferences, canonicalSessionId } from './board-references.js';
import { bindPromptReferenceHighlights } from './prompt-reference-highlights.js';
import { mountPromptVariables } from './prompt-variable-help.js';
import { bindBoardSpelling } from './board-spelling.js';
import { createBoardImagePreviews } from './board-image-previews.js';
import { openDiffModal } from './diff-modal.js';
import * as SessionDebug from './session-viewer.js';
import { renderBoardLaunchOptions, readBoardLaunchOptions, bindBoardLaunchOptions, waitForBoardLaunchDefaults, loadBoardLaunchDefaults, prepareSavedCardSpeeds } from './board-launch-options.js';
import { openBoardAttachment, disposeBoardAttachmentPreview } from './board-attachments.js';

import { CARD_TYPES } from './board-card-types.js';
// The values update_board_card accepts, so a person and an agent set the same things.
const CARD_PRIORITIES = [
    { value: 'critical', label: 'Critical' },
    { value: 'high', label: 'High' },
    { value: 'medium', label: 'Medium' },
    { value: 'low', label: 'Low' }
];
const CARD_POINTS = [1, 2, 3, 5, 8, 13];
const CARD_TAG_LIMIT = 20;
const CARD_TAG_LENGTH = 40;
// Codex and Grok have a white mark.
const WHITE_MARK_RE = /\/(?:openai|grok)\.svg$/;
const LANE_COLORS = ['#64748b', '#3b82f6', '#06b6d4', '#f59e0b', '#10b981', '#a855f7', '#ec4899'];
// A word in a desktop app's name -> the getCliBrand key whose mark it wears (BoardTool.Author.cs ClientNameWords).
const DESKTOP_APP_BRANDS = { claude: 'claude', codex: 'codex', chatgpt: 'chatgpt', openai: 'openai', grok: 'grok',
    copilot: 'copilot', opencode: 'opencode', antigravity: 'antigravity', agy: 'antigravity' };
const FILTERS_STORAGE_KEY = 'viberails.board.filters.v1';
const COLLAPSED_LANES_STORAGE_KEY = 'viberails.board.collapsedLanes.v1';
// The last board the user looked at (see board-selection.js).
const BOARD_STORAGE_KEY = BOARD_SELECTION_STORAGE_KEY;

const emptyFilters = () => ({ q: '', assignee: '', type: '', priority: '', origin: '', ghost: '' });
// Task-key namespace for the terminal tab that works a card (see wwwroot/AGENTS.md).
const CARD_TASK_KEY = cardId => `board-card:${cardId}`;
// The poll skips lanes, card pages and the editor's card while the server's change stamps hold
// (VIBE-322), but rereads them at least this often in case a change reached neither stamp.
const BOARD_SNAPSHOT_MAX_AGE_MS = 60000;

function cardType(value) {
    return CARD_TYPES.find(item => item.value === value) || CARD_TYPES[0];
}

/** "None" plus the point values; a tracker import's other value stays selectable so opening a card never changes it. */
function cardPointOptions(points) {
    const current = Number.isFinite(Number(points)) && points !== null && points !== '' ? Number(points) : null;
    const values = current !== null && !CARD_POINTS.includes(current) ? [...CARD_POINTS, current].sort((a, b) => a - b) : CARD_POINTS;
    return `<option value=""${current === null ? ' selected' : ''}>None</option>`
        + values.map(value => `<option value="${value}"${value === current ? ' selected' : ''}>${value}</option>`).join('');
}

/** Comma-separated tags as the list the server stores: trimmed, no blanks, no repeats (case-insensitive). */
function parseCardTags(text) {
    const seen = new Set();
    return String(text || '').split(',').map(tag => tag.trim().slice(0, CARD_TAG_LENGTH)).filter(tag => {
        const key = tag.toLowerCase();
        if (!tag || seen.has(key)) return false;
        seen.add(key);
        return true;
    }).slice(0, CARD_TAG_LIMIT);
}

function cardActivitySnapshot(card) {
    return JSON.stringify([card?.comments, card?.notes, card?.sessions, card?.attachments, card?.commits, card?.codeLinks, card?.ghostReason,
        researchStamp(card), card?.epic, card?.inEpics]);
}

// What the activity poll keeps current on a loaded card between snapshots.
const CARD_ACTIVITY_FIELDS = ['activeSessionId', 'activeTabId', 'hasActiveAutomation', 'hasWaitingAutomation', 'hasActiveDesktopAgent', 'desktopAppName'];

/** What the card dialog says and starts from, for an epic (saved, or a draft with ticked cards) or an ordinary card. */
function cardFormCopy(card, epicItems) {
    const isEpic = Boolean(card?.epic || epicItems);
    return {
        heading: card ? cardLabel(card) : isEpic ? 'New epic card' : 'Create card',
        titleHint: isEpic ? 'What are these cards for?' : 'What needs to happen',
        textHint: isEpic ? 'The goal, and anything every card should follow.' : 'Context, repro steps, links. Use Code for a snippet.',
        text: descriptionText(card?.description),
        type: card?.type || (isEpic ? 'feature' : 'task'),
        typeHidden: isEpic ? ' hidden' : '',
        // An epic is never researched; what its card already has still shows.
        research: card ? researchSectionMarkup(researchView(card)) : isEpic ? '' : newCardResearchMarkup()
    };
}

// Outbound activity to the card's tracker. Older responses carry only the Jira list.
function remoteDeliveries(card, tracker = cardTracker(card)) {
    if (!tracker) return [];
    if (card.remoteDeliveries?.length) return card.remoteDeliveries;
    return tracker.provider === 'jira' ? card.jiraDeliveries || [] : [];
}

export class BoardController {
    constructor(app) {
        this.app = app;
        this.root = null;
        this.sortables = [];
        // Nested layers opened from the card editor. Both must be torn down on
        // navigation: the diff one owns a Monaco editor and two models.
        this.diffModal = null;
        this.sessionLayer = null;
        // Shared LLM pickers for assignment and the independent discussion target.
        this.assigneePickerDispose = null;
        this.managerPickerDispose = null;
        this.managerLaunchOptionsDispose = null;
        this.chatPickerDispose = null;
        this.launchOptionsDispose = null;
        this.cardLinksDispose = null;
        // One per bound composer (description, comment): the `@` file popups of the open editor.
        this.composerDisposers = [];
        this._openCardGeneration = 0;
        this._openCardAbort = null;
        this._refreshGeneration = 0;
        this._cardPageGeneration = -1;
        this._loadedBoardId = null;
        this._pageRequests = new Map();
        this._filterTimer = null;
        this._refreshAbort = null;
        this.cardPage = null;
        this._activityDisposers = [];
        this._activityGeneration = 0;
        this.researchTiles = new ResearchTiles();
        this._startingCards = new Map();
        // Epic cards (VIBE-443): what each lists, the Epics tab, and ticking cards for one.
        this.epics = indexEpics([], [], []);
        this.epicsTab = new BoardEpicsTab(this);
        this.epicPicker = new BoardEpicPicker(this);
        this.collapsedLaneIds = this.readCollapsedLaneIds();
        this._laneScrollTops = new Map();
        BoardApi.attach(app);
        this.laneAgents = new BoardLaneAgents(app);
        // The lane card's assignee menu (VIBE-145): rows wear the same brand marks as the chips.
        this.cardAssign = new BoardCardAssign(app, {
            avatar: row => this.avatarHtml(this.assigneeInfo(row.key), 18),
            assign: (card, selection) => this.assignCardFromFace(card, selection)
        });
        this.state = {
            boards: [],
            boardId: null,
            columns: [],
            cards: [],
            filters: emptyFilters(),
            editingColumnId: null,
            editingColumnColor: LANE_COLORS[1],
            // The current board's manager status (board-manager.js keeps it current), null while
            // Settings > AI board manager is off. The card editor reads it to offer "Use the board
            // manager"; aiBoardManager decides whether Board settings shows its Manager tab.
            boardManager: null,
            aiBoardManager: false
        };
    }

    // ============================================
    // View lifecycle
    // ============================================

    async loadView(data = {}) {
        // One-shot (VIBE-36): a terminal tab's card link opens that card. Deleted from the
        // navigation entry so Back or a remount of this view does not open it again.
        const openCardId = typeof data?.openCardId === 'string' ? data.openCardId.trim() : '';
        if (data && Object.prototype.hasOwnProperty.call(data, 'openCardId')) delete data.openCardId;
        const boardId = typeof data?.boardId === 'string' ? data.boardId.trim() : '';
        if (data && Object.prototype.hasOwnProperty.call(data, 'boardId')) delete data.boardId;
        const content = document.getElementById('app-content');
        if (!content) return;

        this.destroySortables();
        this.boardPicker?.dispose();
        this.boardPicker = null;
        this.boardOrderDispose?.();
        content.innerHTML = '';
        const fragment = this.app.cloneTemplate('board-template');
        this.root = fragment.querySelector('[data-view="board"]');
        content.appendChild(fragment);
        if (!this.root) return;

        this.state.filters = this.readStoredFilters();
        this.bindShell();

        this.state.columns = [];
        this.state.cards = [];
        if (openCardId) await this.openCardFromNavigation(openCardId);
        else {
            if (boardId) this.state.boardId = boardId;
            await this.refresh({ restoreSelection: !boardId });
        }
        if (this.root?.isConnected && this.app.currentView === 'board') this.bindSessionActivity();
    }

    // Opens the editor over the card's own board, so closing it leaves the user on the card's lane.
    // An unreadable card (deleted since the link was drawn) loads the default board.
    async openCardFromNavigation(cardId) {
        const root = this.root;
        let card = null;
        let isCurrentProject = false;
        try {
            // History can refer to another local project. Resolve immutable identity first.
            const detail = await BoardApi.getLocalBoardCardAsync(cardId);
            card = detail.card;
            isCurrentProject = detail.isCurrentProject === true;
        } catch (error) {
            if (root === this.root) this.app.showToast('Board', error?.message || 'That card could not be opened.', 'error');
        }
        if (root !== this.root || !root?.isConnected || this.app.currentView !== 'board') return;
        if (card?.boardId && isCurrentProject) this.state.boardId = card.boardId;
        await this.refresh({ restoreSelection: !card?.boardId || !isCurrentProject });
        if (card && root === this.root && root.isConnected && this.app.currentView === 'board') {
            if (isCurrentProject) await this.openCardEditor(card.id);
            else await this.openLocalCard(card.id);
        }
    }

    unload() {
        this.epicPicker.reset();
        this.boardPicker?.dispose();
        this.boardPicker = null;
        this.boardOrderDispose?.();
        this.boardOrderDispose = null;
        this.boardSearch?.dispose();
        this.boardSearch = null;
        this.localCardDispose?.();
        this.localCardDispose = null;
        this.laneAgents.dispose();
        this.cardAssign.dispose();
        this.sharingDispose?.();
        this.sharingDispose = null;
        this.disposeSessionActivity();
        clearTimeout(this._filterTimer);
        this.cancelPageRequests();
        this._refreshAbort?.abort();
        this.boardSettingsDispose?.();
        this.boardSettingsDispose = null;
        this.managerChip?.dispose();
        this.managerChip = null;
        this._refreshGeneration += 1;
        this._openCardGeneration += 1;
        this._openCardAbort?.abort();
        this._openCardAbort = null;
        for (const request of this._startingCards.values()) request?.abort();
        this.destroySortables();
        this.closeDiffModal();
        this.closeSessionModal();
        this.disposeCardPickers();
        this.disposeComposers();
        this.cardLinksDispose?.();
        this.cardLinksDispose = null;
        disposeBoardAttachmentPreview();
        this.root = null;
    }

    bindSessionActivity() {
        this.disposeSessionActivity();
        let queued = false, disposed = false, forceDetail = false;
        // A session event rereads the open card even when its stamp has not caught up yet.
        const refresh = (force = false) => {
            forceDetail ||= force;
            if (queued || disposed) return;
            queued = true;
            queueMicrotask(() => {
                queued = false;
                const force = forceDetail;
                forceDetail = false;
                if (!disposed && !this.app.isUiHidden()) void this.refreshSessionActivity({ forceDetail: force });
            });
        };
        this._activityDisposers.push(() => { disposed = true; });
        for (const event of ['automation_terminal_started', 'session_started', 'session_completed']) {
            const dispose = this.app.appEventClient?.on(event, () => refresh(true));
            if (dispose) this._activityDisposers.push(dispose);
        }
        refresh();
        // Also catches launches in another root and a final event missed during a reconnect.
        this._activityPoll = setInterval(() => void this.refreshVisibleBoard(), 10000);
        // Seconds advance locally. Between normal activity reads, poll only cards in flight.
        let seconds = 0;
        this._researchClock = setInterval(() => {
            if (this.app.isUiHidden() || !this.root?.isConnected) return;
            if (this.researchTiles.ticking) this.researchTiles.tick(this.root);
            if (++seconds % 2 === 0 && this.researchTiles.polling)
                void this.refreshSessionActivity({ researchOnly: true });
        }, 1000);
        this._activityDisposers.push(this.app.onUiVisible(() => void this.refreshVisibleBoard()));
    }

    disposeSessionActivity() {
        clearInterval(this._activityPoll);
        this._activityPoll = null;
        clearInterval(this._researchClock);
        this.researchTiles.clear();
        this._activityAbort?.abort();
        this._researchAbort?.abort();
        this._activityAbort = this._researchAbort = null;
        this._activityForced = false;
        this._boardPollAbort?.abort();
        for (const dispose of this._activityDisposers) dispose();
        this._activityDisposers = [];
        this._activityGeneration++;
    }

    async refreshVisibleBoard() {
        if (this.app.isUiHidden() || this._boardPollPending) return;
        this._boardPollPending = true;
        try {
            // Activity first: it carries the Board change token, read before anything else on the
            // server (VIBE-322). Lanes and card pages are reread only when that token moved since the
            // last complete snapshot, and at least once a minute.
            const changeToken = await this.refreshSessionActivity();
            if (this.app.isUiHidden()) return;
            if (this.boardSnapshotStale(changeToken)) await this.refreshBoardSnapshot(changeToken);
            // The snapshot polls the manager chip; without one the round still does, as before.
            else if (this.root?.isConnected && this.app.currentView === 'board' && this.state.boardId) void this.managerChip?.poll();
        } finally { this._boardPollPending = false; }
    }

    boardSnapshotStale(changeToken) {
        const seen = this._boardSnapshotSeen;
        return !changeToken || !seen || seen.token !== changeToken || seen.generation !== this._refreshGeneration
            || seen.boardId !== this.state.boardId || Date.now() - seen.at >= BOARD_SNAPSHOT_MAX_AGE_MS;
    }

    // Refresh lane membership and summaries without replacing the editor or resetting loaded pages.
    // changeToken is the Board change token read before this snapshot; a complete snapshot records it.
    async refreshBoardSnapshot(changeToken = null) {
        const root = this.root;
        if (!root?.isConnected || this.app.currentView !== 'board' || !this.state.boardId
            || this._cardPageGeneration !== this._refreshGeneration || this._pageRequests.size || this._boardDragging) return;
        const generation = this._refreshGeneration;
        const boardId = this.state.boardId;
        // The manager chip rides the same ten-second poll (once a minute while it is hidden); its request is its own.
        void this.managerChip?.poll();
        this._boardPollAbort?.abort();
        const abort = this._boardPollAbort = new AbortController();
        const current = () => !abort.signal.aborted && root === this.root && root.isConnected
            && this.app.currentView === 'board' && boardId === this.state.boardId
            && generation === this._refreshGeneration && !this._boardDragging && !this._pageRequests.size;
        const filters = { ...this.state.filters };
        const loaded = new Map((this.cardPage?.lanes || []).map(lane => [lane.columnId, lane.nextOffset]));
        try {
            const [boards, columns, page] = await Promise.all([
                BoardApi.getBoardsAsync({ signal: abort.signal }),
                BoardApi.getBoardColumnsAsync(boardId, { signal: abort.signal }),
                // Tiles need only a description excerpt; the editor reads the full card (VIBE-321).
                BoardApi.getBoardCardPageAsync(boardId, filters, { signal: abort.signal, excerpt: true })
            ]);
            if (!current()) return;
            if (!boards.some(board => board.id === boardId)) { await this.refresh(); return; }
            const cards = new Map((page.cards || []).map(card => [card.id, card]));
            for (const lane of page.lanes || []) {
                while (lane.hasMore && lane.nextOffset < (loaded.get(lane.columnId) || 0)) {
                    // Re-read what is already on screen in as few requests as the server allows:
                    // exactly the loaded remainder, up to 100 a request, never beyond it. Every
                    // request also recounts the whole board, so 30 at a time cost three times more.
                    const response = await BoardApi.getBoardCardPageAsync(boardId, filters, {
                        columnId: lane.columnId, offset: lane.nextOffset,
                        continuationToken: lane.continuationToken, signal: abort.signal, excerpt: true,
                        pageSize: Math.min(100, (loaded.get(lane.columnId) || 0) - lane.nextOffset)
                    });
                    if (!current()) return;
                    const next = response.lanes?.find(item => item.columnId === lane.columnId);
                    // A concurrent reorder invalidates this snapshot; retry at the next poll.
                    if (!next || next.restartRequired || next.nextOffset <= lane.nextOffset) return;
                    for (const card of response.cards || []) cards.set(card.id, card);
                    Object.assign(lane, next);
                }
            }
            if (!current()) return;
            const nextCards = [...cards.values()];
            const changed = JSON.stringify([this.state.boards, this.state.columns, this.state.cards, this.cardPage])
                !== JSON.stringify([boards, columns, nextCards, page.lanes ? { ...page, cards: nextCards } : null]);
            const previousCards = this.state.cards;
            this.state.boards = boards;
            this.state.columns = columns;
            this.state.cards = nextCards;
            this.cardPage = page.lanes ? { ...page, cards: nextCards } : null;
            this._boardSnapshotSeen = changeToken ? { token: changeToken, generation, boardId, at: Date.now() } : null;
            if (changed) this.renderAll(); // renderLanes preserves horizontal and lane scroll positions.
            // Activity was read before the snapshot. A new MCP or imported card would otherwise
            // miss up to two ten-second polls, longer than the entire research countdown.
            if (changed && this._activityPoll) {
                const previous = new Set(previousCards.map(card => card.id));
                const added = nextCards.filter(card => !previous.has(card.id));
                if (added.length) void this.refreshSessionActivity({ researchOnly: true, added });
            }
        } catch (error) {
            if (current()) console.warn('Could not refresh Board cards:', error);
        }
    }

    /** Patches one tile's agent and Automation marks, so a poll never repaints a lane for them. */
    updateTileActivity(tile, card, appNameChanged) {
        tile.classList.toggle('is-live', Boolean(card.activeTabId || card.hasActiveDesktopAgent));
        tile.classList.toggle('is-desktop-live', Boolean(card.hasActiveDesktopAgent && !card.activeTabId));
        const aside = tile.querySelector('.board-card-aside');
        aside?.querySelector('.board-automation-running')?.remove();
        tile.querySelector('.board-automation-waiting')?.remove();
        if (card.hasWaitingAutomation) tile.querySelector('.board-card-title')?.insertAdjacentHTML('afterend', this.waitingAutomationIndicator());
        aside?.querySelector('.board-live-dot')?.remove();
        aside?.querySelector('.board-desktop-active')?.remove();
        if (card.hasActiveAutomation) aside?.insertAdjacentHTML('afterbegin', this.automationIndicator());
        if (card.activeTabId) aside?.insertAdjacentHTML('beforeend', '<span class="board-live-dot" title="A terminal session is working this card" aria-label="Session open"></span>');
        aside?.insertAdjacentHTML('beforeend', this.desktopAgentIndicator(card));
        if (appNameChanged && !card.assignee) this.updateAssigneeChip(tile, card);
        this.updateStartWorkButton(tile, card);
    }

    // Full polls include the editor even if its tile isn't loaded. The faster research poll
    // follows pending or newly discovered tiles. Neither reads unloaded history.
    async readActivityBatches(activityCards, { boardId, cardId, researchOnly, current, signal }) {
        const empty = { cards: [], columnIds: [], changeToken: null };
        if (!boardId) return empty;
        const loaded = new Set(activityCards.map(card => card.id));
        if (!researchOnly && cardId) loaded.add(cardId);
        const ids = [...loaded];
        if (researchOnly && !ids.length) return { ...empty, requestedIds: [] };
        const cards = [];
        let columnIds = [], changeToken = null;
        for (let offset = 0; offset < Math.max(1, ids.length); offset += 100) {
            if (!current() || signal.aborted) return empty;
            const activity = await BoardApi.getBoardCardActivityAsync(boardId, ids.slice(offset, offset + 100), { signal });
            // The first read's token is the oldest: everything read after it is at least as new.
            if (offset === 0) changeToken = activity.changeToken;
            cards.push(...activity.cards);
            columnIds = activity.activeAutomationColumnIds;
        }
        return { cards, columnIds, changeToken, requestedIds: researchOnly ? ids : null };
    }

    updateResearchProgress(activity, editor, cardId) {
        this.researchTiles.update(this.root, activity.cards, activity.requestedIds);
        if (!cardId || !editor?.isConnected || editor.dataset.cardId !== cardId) return;
        const card = activity.cards.find(item => item.id === cardId);
        if (card) editor._boardResearch?.observeProgress(card.researchProgress);
    }

    // Returns the Board change token of this round's first activity read, if it read any (VIBE-322).
    async refreshSessionActivity({ forceDetail = false, researchOnly = false, added = null } = {}) {
        if (this.app.isUiHidden()) return;
        const root = this.root;
        const editor = document.querySelector('[data-board-card-editor]');
        const onBoard = root?.isConnected && this.app.currentView === 'board' && this.state.boardId;
        if (!onBoard && !editor?.isConnected) return;
        // The two-second research poll has its own slot, so it never holds back a full read (which
        // covers research too and cancels it). A session event that finds a full read in flight
        // rereads the open card once that read ends, instead of being dropped.
        if (this._activityAbort || (researchOnly && !added && this._researchAbort)) {
            if (forceDetail || added) this._activityForced = true;
            return;
        }
        if (!researchOnly || added) this._researchAbort?.abort();
        const generation = this._activityGeneration;
        const refreshGeneration = this._refreshGeneration;
        const boardId = this.state.boardId;
        const view = this.app.currentView;
        const cardId = editor?.dataset.cardId;
        const editorActivity = cardActivitySnapshot(editor?._boardCard);
        const current = () => generation === this._activityGeneration && refreshGeneration === this._refreshGeneration
            && boardId === this.state.boardId && view === this.app.currentView
            && (onBoard ? root === this.root && root.isConnected
                : editor.isConnected && editor === document.querySelector('[data-board-card-editor]'));
        const abort = new AbortController();
        if (researchOnly) this._researchAbort = abort;
        else this._activityAbort = abort;
        const searchCards = onBoard ? this.boardSearch?.cards?.filter(card =>
            card.isCurrentProject && card.boardId === boardId) || [] : [];
        const activityCards = added ?? [...this.state.cards, ...searchCards];
        const requested = researchOnly && !added ? activityCards.filter(card => this.researchTiles.pending(card.id)) : activityCards;
        const activityRead = this.readActivityBatches(requested, {
            boardId: onBoard ? boardId : null, cardId, researchOnly, current, signal: abort.signal
        });
        // With a stamp seen for this editor, read the activity first and fetch the card only when
        // its stamp moved, or once a minute (VIBE-322). Without one (a new editor, a session event)
        // the card is read alongside the activity, and the next round records its stamp.
        const seen = onBoard && cardId && !forceDetail && editor._boardDetailSeen?.cardId === cardId ? editor._boardDetailSeen : null;
        let detailStamp = null, detailSkipped = false;
        const detailRead = !cardId || researchOnly ? null : !seen ? BoardApi.getBoardCardAsync(cardId, { signal: abort.signal })
            : activityRead.then(activity => {
                detailStamp = activity.cards.find(card => card.id === cardId)?.stamp || null;
                if (!current() || abort.signal.aborted) return null;
                detailSkipped = Boolean(detailStamp) && detailStamp === seen.stamp && Date.now() - seen.at < BOARD_SNAPSHOT_MAX_AGE_MS;
                return detailSkipped ? null : BoardApi.getBoardCardAsync(cardId, { signal: abort.signal });
            });
        try {
            const [activity, detail] = await Promise.all([activityRead, detailRead]);
            if (abort.signal.aborted || !current()) return;
            const { cards, columnIds } = activity;
            if (onBoard) this.updateResearchProgress(activity, editor, cardId);
            if (researchOnly) return;
            if (onBoard) {
                this._activeAutomationColumnIds = columnIds;
                this.laneAgents.updateActivity(columnIds);
            }
            const byId = new Map(cards.map(card => [card.id, card]));
            const laneTiles = new Map(), searchTiles = new Map();
            for (const tile of root?.querySelectorAll('[data-card-id]') || []) {
                (tile.dataset.boardSearchCard ? searchTiles : laneTiles).set(tile.dataset.cardId, tile);
            }
            let agentsChanged = false;
            for (const card of onBoard ? activityCards : []) {
                const fresh = byId.get(card.id);
                if (!fresh) continue;
                const changed = CARD_ACTIVITY_FIELDS.filter(field => card[field] !== fresh[field]);
                if (!changed.length) continue;
                for (const field of changed) card[field] = fresh[field];
                agentsChanged = true;
                const tile = (searchCards.includes(card) ? searchTiles : laneTiles).get(card.id);
                if (tile) this.updateTileActivity(tile, card, changed.includes('desktopAppName'));
            }
            if (agentsChanged) this.refreshEpics();
            // Update only the rails and live controls. Never replace the user's draft fields.
            if (detail && editor.isConnected && editor === document.querySelector('[data-board-card-editor]') && editor.dataset.cardId === cardId
                && !editor._boardUploading && !editor._boardSaving && !editor._boardCodeLinkBusy
                // Local comment/rail writes can finish while this GET is in flight. Keep their newer data.
                && cardActivitySnapshot(editor._boardCard) === editorActivity) {
                const card = editor._boardCard || detail;
                const changed = card === detail || JSON.stringify(card.sessions) !== JSON.stringify(detail.sessions)
                    || card.activeSessionId !== detail.activeSessionId || card.activeTabId !== detail.activeTabId;
                const attachmentsChanged = JSON.stringify(card.attachments) !== JSON.stringify(detail.attachments);
                const commitsChanged = JSON.stringify(card.commits) !== JSON.stringify(detail.commits);
                const codeLinksChanged = JSON.stringify(card.codeLinks) !== JSON.stringify(detail.codeLinks);
                const discussionChanged = cardActivitySnapshot(card) !== cardActivitySnapshot(detail)
                    || JSON.stringify(card.jiraDeliveries) !== JSON.stringify(detail.jiraDeliveries)
                    || JSON.stringify(card.remoteDeliveries) !== JSON.stringify(detail.remoteDeliveries);
                Object.assign(card, { sessions: detail.sessions, activeSessionId: detail.activeSessionId,
                    activeTabId: detail.activeTabId, hasActiveAutomation: detail.hasActiveAutomation,
                    hasActiveDesktopAgent: detail.hasActiveDesktopAgent, desktopAppName: detail.desktopAppName,
                    comments: detail.comments, notes: detail.notes, attachments: detail.attachments, commits: detail.commits, codeLinks: detail.codeLinks,
                    research: detail.research, epic: detail.epic ?? null, inEpics: detail.inEpics || [],
                    jiraDeliveries: detail.jiraDeliveries, jiraIssueUrl: detail.jiraIssueUrl,
                    remoteDeliveries: detail.remoteDeliveries, remoteIssueUrl: detail.remoteIssueUrl, agentSkip: detail.agentSkip });
                if (changed) this.renderSessionsPanel(editor, card);
                editor._boardResearch?.observeCard(detail);
                if (attachmentsChanged) this.renderAttachmentsPanel(editor, card);
                if (commitsChanged) this.renderCommitsPanel(editor, card);
                if (codeLinksChanged) renderCodeLinks(editor, card);
                if (card.ghostReason !== detail.ghostReason) this.updateGhostState(editor, detail);
                if (editor._boardEpic) editor._boardEpic.update(detail.epic?.items || []);
                // It became one while the dialog was open. A shared board's card stays as it was drawn, locked.
                else if (detail.epic && !this.boardById(card.boardId)?.shared) this.mountEpicSection(editor, detail.epic.items);
                if (editor._boardEpic) this.showEpicType(editor);
                this.renderEpicMembership(editor, detail);
                if (discussionChanged) {
                    this.renderCardDiscussion(editor, card);
                }
                editor._boardDetailSeen = { cardId, stamp: detailStamp, at: Date.now() };
                this.refreshCardRails(editor);
            } else if (detailSkipped && editor.isConnected && editor === document.querySelector('[data-board-card-editor]')
                && editor.dataset.cardId === cardId) {
                // The card is unchanged; its rails may still be due (VIBE-327).
                this.refreshCardRails(editor, byId.get(cardId));
            }
            return activity.changeToken;
        } catch (error) {
            if (current() && !abort.signal.aborted) console.warn('Could not refresh Board session activity:', error);
        } finally {
            if (this._researchAbort === abort) this._researchAbort = null;
            if (this._activityAbort === abort) {
                this._activityAbort = null;
                if (this._activityForced) {
                    this._activityForced = false;
                    void this.refreshSessionActivity({ forceDetail: true });
                }
            }
        }
    }

    renderEpicMembership(editor, card) {
        updateEpicSharingWarning(editor, card);
        const host = editor.querySelector('[data-board-in-epics]');
        const html = epicMembershipHtml(card);
        if (host && editor._boardInEpicsHtml !== html) host.innerHTML = editor._boardInEpicsHtml = html;
    }

    // Refreshes the editor's run and review rails. With `unchanged`, the card's activity from a round
    // whose stamp did not move, they read stores the stamp does not cover (launches.db, lane events),
    // so they refresh while a run is active or waiting on the card, and otherwise once a minute
    // (VIBE-327). A lane or review run starting, finishing or queueing flips those flags, which moves
    // the stamp, and a session event in this window rereads the card at once.
    refreshCardRails(editor, unchanged = null) {
        if (unchanged && !unchanged.hasActiveAutomation && !unchanged.hasWaitingAutomation
            && Date.now() - editor._boardRailsAt < BOARD_SNAPSHOT_MAX_AGE_MS) return;
        editor._boardRailsAt = Date.now();
        void this.cardAutomations?.refresh();
        void this.cardReviews?.refresh();
    }

    automationIndicator() {
        return '<button type="button" class="board-icon-btn board-automation-running" data-board-action="go-to-automation" title="Go to running Automation" aria-label="Go to running Automation"><i class="fa-solid fa-robot" aria-hidden="true"></i></button>';
    }

    desktopAgentIndicator(card) {
        if (!card.desktopAppName && !card.hasActiveDesktopAgent) return '';
        const action = card.hasActiveDesktopAgent ? 'is working on this card' : 'worked on this card';
        const label = escapeHtml(`${card.desktopAppName || 'Desktop app'} ${action}`);
        return `<span class="board-desktop-active" title="${label}" role="img" aria-label="${label}"><i class="fa-solid fa-desktop" aria-hidden="true"></i></span>`;
    }

    // An agent skipped a lane step with a reason (VIBE-338). It stays until a person dismisses it in
    // the card's Automations rail, the way a flag stays until it is cleared.
    agentSkipIndicator(skip) {
        if (!skip) return '';
        const more = skip.openCount > 1 ? ` (+${skip.openCount - 1} more)` : '';
        const title = `Skipped by agent: ${skip.stepName}${more}. ${skip.reason}`;
        return `<span class="board-agent-skip-badge" title="${escapeHtml(title)}"><i class="fa-solid fa-forward-step" aria-hidden="true"></i> Skipped by agent<span class="visually-hidden">: ${escapeHtml(skip.stepName)}. ${escapeHtml(skip.reason)}</span></span>`;
    }

    waitingAutomationIndicator() {
        return '<button type="button" class="board-automation-waiting" data-board-action="waiting-automation" title="View waiting Automations or continue without a run"><i class="fa-solid fa-hourglass-half" aria-hidden="true"></i> Waiting for Automation</button>';
    }

    async goToCardAutomation(cardId, sessionId = null) {
        const root = this.root;
        const boardId = this.state.boardId;
        const generation = this._activityGeneration;
        try {
            const card = await BoardApi.getBoardCardAsync(cardId);
            if (root !== this.root || !root?.isConnected || boardId !== this.state.boardId
                || generation !== this._activityGeneration) return;
            const session = card.sessions?.find(item => item.active && item.isAutomation && item.tabId && (!sessionId || item.id === sessionId));
            if (session) await this.focusSessionTab(card, session);
            else this.app.showToast('Board', card.hasActiveAutomation
                ? 'This Automation is running in another VibeRails window. Open it there to view the live terminal.'
                : 'This Automation has finished. Its recording is available on the card.', 'info');
        } catch (error) {
            if (root === this.root && root?.isConnected) this.app.showError(error.message);
        }
    }

    disposeCardPickers() {
        this.cardReviews?.dispose();
        this.cardReviews = null;
        this.cardChecks?.dispose();
        this.cardChecks = null;
        this.cardAutomations?.dispose();
        this.cardAutomations = null;
        this.cardSharing?.dispose();
        this.cardSharing = null;
        this.cardRequestReview?.dispose();
        this.cardRequestReview = null;
        try { this.launchOptionsDispose?.(); } catch { /* already torn down */ }
        this.launchOptionsDispose = null;
        try { this.assigneePickerDispose?.(); } catch { /* already torn down */ }
        this.assigneePickerDispose = null;
        try { this.managerPickerDispose?.(); } catch { /* already torn down */ }
        this.managerPickerDispose = null;
        try { this.managerLaunchOptionsDispose?.(); } catch { /* already torn down */ }
        this.managerLaunchOptionsDispose = null;
        try { this.chatPickerDispose?.(); } catch { /* already torn down */ }
        this.chatPickerDispose = null;
    }

    // Separate from disposeCardPickers(): bindCardEditor re-runs that one AFTER the composers
    // are wired (to reset the assignee/chat pickers), which would tear the `@` popups down before
    // they ever opened. Composers live exactly as long as the editor: close or replacement.
    disposeComposers() {
        this.cardOrganizeDispose?.();
        this.cardOrganizeDispose = null;
        this.cardHistoryDispose?.();
        this.cardHistoryDispose = null;
        for (const dispose of this.composerDisposers.splice(0)) {
            try { dispose(); } catch { /* already torn down */ }
        }
    }

    setBusy(busy) {
        this.root?.classList.toggle('is-loading', Boolean(busy));
    }

    // ============================================
    // Filter persistence
    // ============================================

    readStoredFilters() {
        try {
            const raw = localStorage.getItem(FILTERS_STORAGE_KEY);
            if (!raw) return emptyFilters();
            const saved = JSON.parse(raw);
            return Object.fromEntries(Object.keys(emptyFilters()).map(key =>
                [key, typeof saved?.[key] === 'string' ? saved[key] : '']));
        } catch {
            return emptyFilters();
        }
    }

    persistFilters() {
        try {
            localStorage.setItem(FILTERS_STORAGE_KEY, JSON.stringify(this.state.filters));
        } catch {
            // Storage blocked: filters simply do not survive a reload.
        }
    }

    readCollapsedLaneIds() {
        try {
            const saved = JSON.parse(localStorage.getItem(COLLAPSED_LANES_STORAGE_KEY));
            return new Set(Array.isArray(saved) ? saved.filter(id => typeof id === 'string') : []);
        } catch {
            return new Set();
        }
    }

    toggleLane(columnId) {
        if (!this.state.columns.some(column => column.id === columnId)) return;
        if (this.collapsedLaneIds.has(columnId)) this.collapsedLaneIds.delete(columnId);
        else this.collapsedLaneIds.add(columnId);
        try {
            localStorage.setItem(COLLAPSED_LANES_STORAGE_KEY, JSON.stringify([...this.collapsedLaneIds]));
        } catch {
            // Storage blocked: collapsing still works for this view.
        }
        this.renderLanes();
        this.queryAll('[data-board-action="toggle-lane"]')
            .find(button => button.dataset.columnId === columnId && !button.closest('[hidden]'))?.focus({ preventScroll: true });
    }

    // ============================================
    // Board selection
    // ============================================

    persistBoardSelection() {
        try {
            if (this.state.boardId) localStorage.setItem(BOARD_STORAGE_KEY, this.state.boardId);
        } catch {
            // Storage blocked: the first board opens next time.
        }
    }

    // The top board in the saved order is the default on every Board view load.
    pickBoardId(boards) {
        const sorted = boards.slice().sort((a, b) => a.position - b.position);
        return sorted[0]?.id || null;
    }

    boardById(id) {
        return this.state.boards.find(board => board.id === id) || null;
    }

    currentBoard() {
        return this.boardById(this.state.boardId);
    }

    async switchBoard(boardId) {
        if (!boardId || boardId === this.state.boardId) return;
        this.epicPicker.reset();
        this.state.boardId = boardId;
        this.persistBoardSelection();
        await this.refresh();
    }

    // ============================================
    // Derived data
    // ============================================

    /** One line under the assignee picker for a saved setup; nothing for a built-in CLI. */
    assigneeLaunchHint(selection) {
        const parsed = parseLlmSelection(canonicalLlmSelection(selection), this.app.data?.environments || []);
        if (parsed?.kind !== 'environment') return '';
        const environment = (this.app.data?.environments || []).find(env => Number(env.id) === Number(parsed.envId));
        if (!environment) return 'This saved setup is no longer available.';
        return launchKind(environment) === 'agent'
            ? 'Agent: uses its saved settings and adds its starting message to the card prompt.'
            : 'Quick Launch: uses its saved model and permissions.';
    }

    // An assignee is an LLM picker key. Label comes from the picker catalog
    // (which knows environment names, hidden ones included), then from the raw key;
    // the avatar is the CLI's brand mark, the closest thing an LLM has to a face.
    assigneeInfo(selection) {
        const key = canonicalLlmSelection(selection);
        if (!key) return null;
        let item = null;
        try {
            item = getAllLlmItems(this.app, 'assignee').find(entry => entry.key === key) || null;
        } catch {
            item = null;
        }
        const parsed = parseLlmSelection(key, this.app.data?.environments || []);
        const cli = item?.cli || parsed?.cli || '';
        const brand = getCliBrand(cli);
        const label = item?.label || parsed?.displayName || parsed?.environmentName || brand?.label || key;
        return { key, cli, label, logo: brand?.logo || '', logoFilter: brand?.logoFilter || '', color: brand?.accentColor || '#64748b' };
    }

    // A desktop app named only by MCP ("Codex", "Claude Desktop", "ChatGPT") wears its CLI's mark,
    // matched by word as BoardTool.Author.cs matches a handshake; any other app keeps initials.
    desktopAppInfo(name) {
        const word = name.toLowerCase().split(/[^a-z0-9]+/).find(part => Object.hasOwn(DESKTOP_APP_BRANDS, part));
        const brand = word ? getCliBrand(DESKTOP_APP_BRANDS[word]) : null;
        return { label: name, logo: brand?.logo || '', logoFilter: brand?.logoFilter || '',
            color: brand?.accentColor || 'var(--color-primary)' };
    }

    // Comment authors are the user ("You"), an agent session, or VibeRails itself (a saved check's
    // receipt, VIBE-338), which wears the VibeRails mark instead of a generic "AI" disc.
    authorInfo(author) {
        if (!author) return null;
        if (author.kind === 'user') {
            return { key: 'user', cli: '', label: author.label || 'You', logo: '', logoFilter: '', color: '#3b82f6', initials: 'ME' };
        }
        if (author.kind === 'system') {
            // The VS Code webview serves assets from its own base, as getCliBrand's logos do.
            const base = typeof window !== 'undefined' ? window.__viberails_ASSETS_BASE__ : '';
            return { key: 'system', cli: '', label: author.label || 'VibeRails', logo: `${base ? `${base}/` : ''}assets/img/logo.png`, logoFilter: '',
                color: 'var(--color-accent, #06b6d4)', initials: 'VR' };
        }
        const brand = getCliBrand(author.cli || '');
        return {
            key: `agent:${author.cli || ''}`,
            cli: author.cli || '',
            label: author.label || 'Agent',
            logo: brand?.logo || '',
            logoFilter: brand?.logoFilter || '',
            color: brand?.accentColor || '#64748b',
            initials: 'AI'
        };
    }

    columnById(id) {
        return this.state.columns.find(c => c.id === id) || null;
    }

    cardMatches(card) {
        const filters = this.state.filters;
        const query = filters.q.trim().toLowerCase();
        if (query) {
            const type = cardType(card.type);
            const haystack = [card.displayId, card.key, card.title, card.description, type.value, type.label, ...(card.tags || [])].join(' ').toLowerCase();
            if (!haystack.includes(query)) return false;
        }
        if (filters.assignee && canonicalLlmSelection(card.assignee) !== canonicalLlmSelection(filters.assignee)) return false;
        if (filters.type && cardType(card.type).value !== filters.type) return false;
        if (filters.priority && card.priority !== filters.priority) return false;
        if (filters.ghost === 'true' && !card.ghostReason) return false;
        if (filters.ghost === 'false' && card.ghostReason) return false;
        if (filters.origin === 'agent' && !card.agentMade) return false;
        if (filters.origin === 'remote' && !card.remoteCreated) return false;
        // Human-made excludes cards received from hosted sync or either tracker.
        if (filters.origin === 'human' && (card.agentMade || card.remoteCreated || cardTracker(card))) return false;
        if ((filters.origin === 'jira' || filters.origin === 'ado') && cardTracker(card)?.provider !== filters.origin) return false;
        return true;
    }

    filteredCards() {
        // Paged responses are filtered against the complete board by the server,
        // including cards that have never been loaded in this browser.
        if (this.cardPage) return this.state.cards;
        return this.state.cards.filter(card => this.cardMatches(card));
    }

    // Keep current-board, search-result and selected assignees available in the filter.
    allAssignees() {
        const seen = new Map();
        const selections = [...(this.cardPage?.assignees || this.state.cards.map(card => card.assignee)),
            ...(this.boardSearch?.cards || []).map(card => card.assignee), this.state.filters.assignee];
        for (const selection of selections) {
            const key = canonicalLlmSelection(selection);
            if (!key || seen.has(key)) continue;
            const info = this.assigneeInfo(key);
            if (info) seen.set(key, info);
        }
        return [...seen.values()].sort((a, b) => a.label.localeCompare(b.label));
    }

    hasActiveFilters() {
        const { q, assignee, type, priority, origin, ghost } = this.state.filters;
        return Boolean(q.trim() || assignee || type || priority || origin || ghost);
    }

    stats() {
        if (this.state.filters.q.trim() && this.boardSearch) {
            const matches = this.boardSearch.cards;
            return {
                cards: matches.length,
                flagged: matches.filter(card => card.flagged && !this.isDoneLane({ name: card.columnName })).length,
                blocked: matches.filter(card => card.blocked).length
            };
        }
        // The flagged count replaced the remaining-points total and keeps its scope: active
        // filters, cards that paging has not loaded yet, and open lanes only. A flag left on a
        // completed card is not a call for attention. The server page applies the same lane rule.
        if (this.cardPage) return {
            cards: this.cardPage.filteredCount,
            flagged: Number(this.cardPage.flaggedCount) || 0,
            blocked: this.cardPage.blockedCount
        };
        const visible = this.filteredCards();
        const open = visible.filter(card => {
            const column = this.columnById(card.columnId);
            return column && !this.isDoneLane(column);
        });
        return {
            cards: visible.length,
            flagged: open.filter(card => card.flagged).length,
            blocked: visible.filter(card => card.blocked).length
        };
    }

    isDoneLane(column) {
        return /ship|done|complete/i.test(column?.name || '');
    }

    // ============================================
    // Dates
    // ============================================

    formatDateTime(iso) {
        const date = new Date(iso);
        if (Number.isNaN(date.getTime())) return '';
        return date.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
    }

    // ============================================
    // Shell binding
    // ============================================

    query(selector) {
        return this.root?.querySelector(selector) || null;
    }

    queryAll(selector) {
        return Array.from(this.root?.querySelectorAll(selector) || []);
    }

    bindShell() {
        this.boardSearch?.dispose();
        this.boardSearch = new BoardSearch(this.root, {
            currentBoardId: () => this.state.boardId,
            filters: () => this.state.filters,
            onResults: () => {
                this.renderToolbar();
                if (this.boardSearch.cards.some(card => card.isCurrentProject && card.boardId === this.state.boardId))
                    void this.refreshSessionActivity();
            },
            renderCard: (card, query) => this.renderCard(card, { query }),
            // While cards are being ticked for an epic, a result is only its tick box.
            openCard: card => this.epicPicker.active ? null : card.isCurrentProject === true
                ? this.openCardEditor(card.id) : this.openLocalCard(card.id)
        });
        this.root.addEventListener('click', event => this.onClick(event));
        this.root.addEventListener('keydown', event => this.onKeydown(event));
        this.root.addEventListener('change', event => this.epicPicker.handleChange(event));

        const search = this.query('[data-board-search]');
        search?.addEventListener('input', () => {
            this.state.filters.q = search.value;
            this.persistFilters();
            this.filtersChanged(true);
        });

        const bindSelect = (selector, key) => {
            const select = this.query(selector);
            select?.addEventListener('change', () => {
                this.state.filters[key] = select.value;
                this.persistFilters();
                this.filtersChanged();
            });
        };
        bindSelect('[data-board-filter-assignee]', 'assignee');
        bindSelect('[data-board-filter-type]', 'type');
        bindSelect('[data-board-filter-priority]', 'priority');
        bindSelect('[data-board-filter-origin]', 'origin');
        bindSelect('[data-board-filter-ghost]', 'ghost');

        const picker = this.query('[data-board-select]');
        picker?.addEventListener('change', () => this.switchBoard(picker.value));

        this.managerChip?.dispose();
        this.managerChip = mountBoardManagerChip(this.app, this.query('[data-board-ai-manager]'), {
            boardId: () => this.state.boardId,
            describe: selection => this.assigneeInfo(selection),
            openSettings: tab => this.openBoardSettingsTab(tab),
            focusTab: (tabId, selection) => this.focusManagerTab(tabId, selection),
            openCard: cardId => this.openCardEditor(cardId),
            onStatus: status => {
                const enabled = status?.enabled === true;
                const before = this.state.boardManager;
                const changed = enabled !== this.state.aiBoardManager
                    || (enabled ? status.selection || null : null) !== (before?.selection || null)
                    || (enabled ? status.active?.tabId || null : null) !== (before?.active?.tabId || null);
                this.state.aiBoardManager = enabled;
                this.state.boardManager = enabled ? status : null;
                // Tiles of board-managed cards follow the manager: its name in the foot, and Start
                // work or Go to manager. Repaint only when that changes, never mid-drag.
                if (changed && this.root?.isConnected !== false && !this._boardDragging && this.state.cards.some(card => this.isBoardManaged(card)))
                    this.renderLanes();
            }
        });
    }

    // ============================================
    // Rendering
    // ============================================

    renderAll() {
        this.renderBoardPicker();
        this.renderToolbar();
        this.renderLanes();
        void this.managerChip?.refresh();
    }

    // Board names stay uncluttered; counts belong in the stats and lane headers.
    renderBoardPicker() {
        const select = this.query('[data-board-select]');
        if (!select) return;
        if (this.boardPicker?.select !== select) {
            this.boardPicker?.dispose();
            this.boardPicker = new BoardPicker(select, () => this.manageBoards());
        }
        this.boardPicker.update(this.state.boards, this.state.boardId);
        const settings = this.query('[data-board-action="edit-board"]');
        if (settings) settings.title = `Settings for ${this.currentBoard()?.name || 'this board'}`;
        this.renderSharedNotice();
    }

    // A copy of another account's shared board (VIBE-235): kept locally, never synced.
    renderSharedNotice() {
        const notice = this.query('[data-board-shared-notice]');
        if (!notice) return;
        const board = this.currentBoard();
        notice.hidden = !board?.shared;
        if (!board?.shared) { notice.innerHTML = ''; return; }
        // The link is built by the local service; still refuse anything but a plain https URL.
        let url = null;
        try { const candidate = new URL(board.sharedUrl); if (candidate.protocol === 'https:' && !candidate.username && !candidate.password) url = candidate.href; } catch { /* No link. */ }
        notice.innerHTML = `<i class="fa-solid fa-eye" aria-hidden="true"></i>
            <span><strong>Shared with you (read-only).</strong> This retained copy cannot be edited or used to start work. View the current board on viberails.ai.</span>
            ${url ? `<a href="${escapeHtml(url)}" target="_blank" rel="noopener noreferrer">Open on viberails.ai</a>` : ''}`;
    }

    manageBoards() {
        this.boardOrderDispose?.();
        this.boardOrderDispose = openBoardOrderManager(this.app, boards => {
            this.state.boards = boards;
            this.renderBoardPicker();
            void this.refresh();
        });
    }

    renderToolbar() {
        const readOnly = this.currentBoard()?.shared === true;
        this.queryAll('[data-board-action="new-card"], [data-board-action="add-lane"], [data-board-action="edit-board"]')
            .forEach(button => { button.disabled = readOnly; });
        const stats = this.stats();
        const statsHost = this.query('[data-board-stats]');
        if (statsHost) {
            statsHost.innerHTML = `
                <span class="board-stat"><strong>${stats.cards}</strong> ${stats.cards === 1 ? 'card' : 'cards'}</span>
                <span class="board-stat${stats.flagged ? ' is-flagged' : ''}" title="Cards that need your attention"><strong>${stats.flagged}</strong> flagged</span>
                <span class="board-stat${stats.blocked ? ' is-warn' : ''}"><strong>${stats.blocked}</strong> blocked</span>`;
        }

        const assignee = this.query('[data-board-filter-assignee]');
        if (assignee) {
            const options = '<option value="">Anyone</option>'
                + this.allAssignees().map(info =>
                    `<option value="${escapeHtml(info.key)}">${escapeHtml(info.label)}</option>`).join('');
            if (assignee.innerHTML !== options) assignee.innerHTML = options;
            assignee.value = this.state.filters.assignee;
            assignee.title = assignee.selectedOptions[0]?.textContent || '';
        }

        const priority = this.query('[data-board-filter-priority]');
        if (priority) priority.value = this.state.filters.priority;

        const type = this.query('[data-board-filter-type]');
        if (type) type.value = this.state.filters.type;

        const origin = this.query('[data-board-filter-origin]');
        if (origin) origin.value = this.state.filters.origin || '';
        const ghost = this.query('[data-board-filter-ghost]');
        if (ghost) ghost.value = this.state.filters.ghost || '';

        const search = this.query('[data-board-search]');
        if (search && document.activeElement !== search) search.value = this.state.filters.q;
        this.boardSearch?.setQuery(this.state.filters.q);

        const clear = this.query('[data-board-clear-filters]');
        if (clear) clear.hidden = !this.hasActiveFilters();
        this.epicPicker.render();
    }

    // info comes from assigneeInfo()/authorInfo(). A CLI brand mark when there is
    // one, initials on the brand colour otherwise. Always inert: the lane card's
    // assignee chip around it is the control (VIBE-145).
    avatarHtml(info, size = 22) {
        if (!info) {
            return `<span class="board-avatar is-empty" style="width:${size}px;height:${size}px"
                title="Unassigned" aria-label="Unassigned">?</span>`;
        }
        const fontSize = Math.max(9, Math.round(size * 0.38));
        const initials = info.initials || info.label.replace(/[^A-Za-z0-9]/g, '').slice(0, 2).toUpperCase() || '?';
        const logoStyle = info.logoFilter ? ` style="filter:${escapeHtml(info.logoFilter)}"` : '';
        const face = info.logo
            ? `<img class="board-avatar-logo" src="${escapeHtml(info.logo)}" alt="" loading="lazy"${logoStyle}>`
            : escapeHtml(initials);
        // A logo needs contrast with its own brand colour (Claude's orange mark on Claude's orange
        // accent is a blank disc), so it sits on the surface inside an accent ring. The white
        // marks keep the dark surface in a light theme too.
        const paint = info.logo
            ? `background:${WHITE_MARK_RE.test(info.logo) ? '#14141d' : 'var(--color-bg-surface, #1e1e1e)'};border-color:${escapeHtml(info.color)}`
            : `background:${escapeHtml(info.color)}`;
        return `<span class="board-avatar${info.logo ? ' has-logo' : ''}" title="${escapeHtml(info.label)}"
            style="width:${size}px;height:${size}px;${paint};font-size:${fontSize}px"
            >${face}</span>`;
    }

    // "Jira · APP-7" or "Azure DevOps · #123". Links only to an https page without credentials.
    remoteBadge(card) {
        const tracker = cardTracker(card);
        if (!tracker) return '';
        const label = trackerLabel(tracker.provider);
        const badge = `<span class="badge text-bg-primary" title="Imported from ${label}: ${escapeHtml(tracker.key)}">${boardBrandLogo(tracker.provider, '')} ${label} · ${escapeHtml(tracker.key)}</span>`;
        try {
            const url = new URL(tracker.url);
            if (url.protocol === 'https:' && !url.username && !url.password)
                return `<a href="${escapeHtml(url.href)}" target="_blank" rel="noopener noreferrer" aria-label="Open ${escapeHtml(tracker.key)} in ${label}">${badge}</a>`;
        } catch { /* Unlinked or older card response. */ }
        return badge;
    }

    // Comments post to the card's linked issue unless unchecked (syncToRemote=false).
    remoteSyncChoice(card) {
        const label = trackerLabel(cardTracker(card)?.provider);
        if (!label) return '';
        return `<label class="form-check mb-2"><input class="form-check-input" type="checkbox" data-board-remote-sync checked> Post this comment to ${label}</label>`
            + `<p class="board-editor-muted">Uncheck for an internal note. Linked sessions get a public replay link posted to ${label}.</p>`;
    }

    /** Who has a card: its assignee, else the desktop app that works on it. Null for nobody. */
    cardAgent(card) {
        return this.assigneeInfo(card.assignee) || (card.desktopAppName ? this.desktopAppInfo(card.desktopAppName) : null);
    }

    /** The mark alone, where there is no room for the chip and its name. */
    cardAgentHtml(card) {
        const agent = this.cardAgent(card);
        return `<span aria-hidden="true">${this.avatarHtml(agent, 24)}</span><span class="visually-hidden">${escapeHtml(agent ? `Agent: ${agent.label}` : 'Unassigned')}</span>`;
    }

    // A desktop app's name identifies its work even when no launch target is saved.
    // Keep the chip itself mounted when a poll changes that name so its menu and focus survive.
    assigneeChipFace(card) {
        const member = this.assigneeInfo(card.assignee);
        const id = cardDisplayId(card);
        const name = member?.label || card.desktopAppName || 'Unassigned';
        const avatar = this.cardAgent(card);
        const title = member ? name + ' — click to change the assignee' : name + ' — click to assign';
        const accessibleName = member ? `Change assignee of ${id} (${name})`
            : card.desktopAppName ? `Assign ${id}, desktop app ${name}` : `Assign ${id}`;
        return { title, accessibleName, empty: !avatar,
            content: `${this.avatarHtml(avatar, 18)}<span class="board-assignee-name">${escapeHtml(name)}</span><i class="fa-solid fa-chevron-down board-assign-caret-mark" aria-hidden="true"></i>` };
    }

    updateAssigneeChip(tile, card) {
        const chip = tile?.querySelector('.board-assignee-chip');
        if (!chip) return;
        const face = this.assigneeChipFace(card);
        chip.classList.toggle('is-empty', face.empty);
        chip.title = face.title;
        chip.setAttribute('aria-label', face.accessibleName);
        chip.innerHTML = face.content;
    }

    renderCard(card, search = null) {
        const text = search ? value => highlightSearchText(value, search.query) : escapeHtml;
        const manager = card.workflowMode === 'agent' ? this.assigneeInfo(card.managerSelection) : null;
        // VIBE-204: an Agent card without its own manager is run by the board manager.
        const boardManager = !manager && this.isBoardManaged(card) && this.boardManagerAvailable(card.boardId)
            ? this.assigneeInfo(this.state.boardManager.selection) : null;
        const type = cardType(card.type);
        const live = card.activeTabId
            ? `<span class="board-live-dot" title="A terminal session is working this card" aria-label="Session open"></span>`
            : '';
        const epic = this.epics.byEpic.get(card.id);
        const member = search ? null : this.epics.byMember.get(card.id);
        const excerpt = search
            ? highlightSearchText(card.snippet, search.query, 28)
            : escapeHtml(toPlainPreview(card.description || '', 110));
        const commentCount = Number(card.commentCount) || 0;
        const comments = commentCount > 0
            ? `<span class="board-card-comments" title="${commentCount} comment${commentCount === 1 ? '' : 's'}">
                <i class="fa-regular fa-comment" aria-hidden="true"></i>${commentCount}</span>`
            : '';
        // The assignee is an LLM, and which one is the point of the card — so it gets a name, not
        // just a mark. The whole chip is one button that opens the assignee menu (VIBE-145); it
        // never filters the board, so a click meant to reassign cannot make cards vanish. The
        // toolbar's assignee filter is the way to filter.
        const displayId = cardDisplayId(card);
        const id = escapeHtml(displayId);
        const ghost = ghostSummary(card);
        const running = this.hasRunningSession(card);
        const startLabel = running ? (card.workflowMode === 'agent' ? 'Go to manager' : 'Go to agent') : 'Start work';
        const readOnly = (search && card.isCurrentProject !== true) || card.shared === true || this.boardById(card.boardId)?.shared === true;
        const startWork = readOnly ? '' : `<button type="button" class="btn btn-sm btn-outline-success board-card-start-work"
                data-board-action="start-work" data-board-start-card-work
                aria-label="${startLabel} on ${id}" ${this._startingCards.has(card.id) ? 'disabled' : ''}>
                <i class="fa-solid ${running ? 'fa-terminal' : 'fa-play'}" aria-hidden="true"></i>
                <span data-board-start-work-label>${startLabel}</span></button>`;
        const face = this.assigneeChipFace(card);
        const chipClass = `board-assignee-chip${face.empty ? ' is-empty' : ''}`;
        const assignee = `<button type="button" class="${chipClass}" data-board-action="${ASSIGN_ACTION}" ${search ? '' : 'tabindex="-1"'} ${readOnly ? 'disabled' : ''}
                aria-haspopup="dialog" aria-expanded="false"
                title="${escapeHtml(face.title)}" aria-label="${escapeHtml(face.accessibleName)}"
                >${face.content}</button>`;
        const label = escapeHtml(`${displayId}: ${card.title}${card.agentMade ? ` — ${agentMadeSummary(card)}` : ''}${card.flagged ? ' — Needs your attention' : ''}${epic ? ` — Epic, ${epic.progress.done} of ${epic.progress.total} done` : ''}${ghost ? ` — ${ghost}` : ''}`);
        const cardAttributes = search ? `data-board-search-card="${escapeHtml(card.id)}"`
            : `${this.epicPicker.active ? 'role="group"' : 'tabindex="0" role="button"'} aria-label="${label}"`;
        const title = search ? `<button type="button" class="board-search-open" title="${escapeHtml(card.title)}"
                aria-label="${label}" aria-haspopup="dialog">${text(card.title)}</button>` : text(card.title);
        const pin = `<button type="button" class="board-icon-btn board-card-pin${card.pinned ? ' is-pinned' : ''}" data-board-action="toggle-pin" ${readOnly ? 'disabled' : ''}
                            aria-label="${card.pinned ? 'Unpin' : 'Pin'} ${id}" aria-pressed="${Boolean(card.pinned)}"
                            title="${card.pinned ? 'Unpin: allow activity to move this card' : 'Pin this card in place'}">
                            <i class="fa-solid fa-thumbtack" aria-hidden="true"></i>
                        </button>`;

        // is-live paints the marching "an agent is on this" border (see the template CSS).
        return `
            <article class="board-card${epic && !search ? ' is-epic' : ''}${card.flagged ? ' is-flagged' : ''}${card.blocked ? ' is-blocked' : ''}${card.activeTabId || card.hasActiveDesktopAgent ? ' is-live' : ''}${card.hasActiveDesktopAgent && !card.activeTabId ? ' is-desktop-live' : ''}" data-card-id="${escapeHtml(card.id)}" ${cardAttributes}>
                <span class="board-card-rail" data-priority="${escapeHtml(card.priority)}"
                    title="${escapeHtml(card.priority)} priority"></span>
                <div class="board-card-body">
                    ${this.epicPicker.cardControl(card)}
                    <div class="board-card-top">
                        <span class="board-key${ghost ? ' has-ghost' : ''}"${ghost ? ` title="${escapeHtml(ghost)}"` : ''}>${ghostKeyHtml(`${card.flagged ? '<i class="fa-solid fa-flag board-attention-flag" title="Needs your attention" aria-hidden="true"></i> ' : ''}${card.agentMade ? `<i class="fa-solid fa-robot board-agent-mark" title="${escapeHtml(agentMadeSummary(card))}" aria-label="${escapeHtml(agentMadeSummary(card))}"></i> ` : ''}${text(displayId)}`, card)}</span>
                        <span class="board-research-slot">${readOnly ? '' : this.researchTiles.html(card.id)}</span>
                        ${pin}
                    </div>
                    ${search ? searchCardLocationHtml(card) : ''}
                    ${cardTracker(card) ? `<div class="board-card-origin">${this.remoteBadge(card)}</div>` : ''}
                    ${member ? epicMemberHtml(member) : ''}
                    <h3 class="board-card-title">${title}</h3>
                    ${card.hasWaitingAutomation ? this.waitingAutomationIndicator() : ''}
                    ${this.agentSkipIndicator(card.agentSkip)}
                    ${epic && !search ? epicTileHtml(epic) : excerpt ? `<p class="board-card-excerpt">${excerpt}</p>` : ''}
                    <div class="board-card-meta">
                        <span class="board-card-badges">
                            ${epic ? EPIC_CHIP : `<span class="board-type-chip" data-type="${escapeHtml(type.value)}"
                                title="${escapeHtml(type.label)}">${escapeHtml(type.label)}</span>`}
                            ${card.workflowMode === 'agent' ? '<span class="board-workflow-chip" title="A manager coordinates this card through the pipeline"><i class="fa-solid fa-diagram-project" aria-hidden="true"></i> Agent</span>' : ''}
                            <span class="board-priority-chip" data-priority="${escapeHtml(card.priority)}">${escapeHtml(card.priority)}</span>
                        </span>
                        <div class="board-card-aside">
                            ${card.hasActiveAutomation ? this.automationIndicator() : ''}
                            ${live}
                            ${this.desktopAgentIndicator(card)}
                            ${card.blocked ? `<i class="fa-solid fa-triangle-exclamation board-blocked"
                                title="Blocked" aria-hidden="true"></i>` : ''}
                            ${comments}
                        </div>
                    </div>
                    <div class="board-card-foot">${manager ? `<span class="board-manager-chip" title="Manager: ${escapeHtml(manager.label)}">${this.avatarHtml(manager, 18)}<span class="board-assignee-name">Manager · ${escapeHtml(manager.label)}</span></span>`
                        : boardManager ? `<span class="board-manager-chip is-board-manager" title="Run by the board manager (${escapeHtml(boardManager.label)})"><i class="fa-solid fa-diagram-project" aria-hidden="true"></i><span class="board-assignee-name">Board manager · ${escapeHtml(boardManager.label)}</span></span>` : ''}<div class="board-card-controls">${assignee}${startWork}</div></div>
                </div>
            </article>`;
    }

    emptyLaneCopy(column, filteredOut) {
        if (filteredOut) return 'No cards match these filters.';
        if (this.isDoneLane(column)) return 'Nothing done yet.';
        if (/review/i.test(column.name)) return 'Park a card here when it is ready for eyes.';
        if (/build|progress/i.test(column.name)) return 'Drag work in, or use Create card.';
        if (/ready|next/i.test(column.name)) return 'Queue the next thing to build.';
        return 'Nothing here. Create a card or drag one in.';
    }

    renderLanes() {
        // Replacing these nodes also destroys Sortable's active drag. Keep the
        // latest state and paint it once the card/lane has been released.
        if (this._boardDragging) {
            this._boardRenderPending = true;
            return;
        }
        const scroll = this.captureScroll();
        this.indexEpics();
        const selectionFocus = globalThis.document?.activeElement?.dataset?.boardCardSelect;
        const visible = this.filteredCards();

        const html = this.state.columns
            .slice()
            .sort((a, b) => a.position - b.position)
            .map(column => {
                const collapsed = this.collapsedLaneIds.has(column.id);
                const cards = visible
                    .filter(card => card.columnId === column.id)
                    .sort((a, b) => Number(Boolean(b.flagged)) - Number(Boolean(a.flagged))
                        || a.position - b.position);
                const page = this.cardPage?.lanes?.find(lane => lane.columnId === column.id);
                const total = page?.totalCount ?? this.state.cards.filter(card => card.columnId === column.id).length;
                const more = page?.hasMore ? `<button type="button" class="btn btn-sm btn-outline-secondary board-load-more w-100"
                    data-board-action="load-more" data-column-id="${escapeHtml(column.id)}"
                    ${this._pageRequests.has(column.id) ? 'disabled' : ''}>${this._pageRequests.has(column.id) ? 'Loading…' : `Load more (${cards.length} of ${page.filteredCount})`}</button>` : '';
                const list = cards.map(card => this.renderCard(card)).join('')
                    || `<p class="board-lane-empty">${escapeHtml(this.emptyLaneCopy(column, total > 0))}</p>`;

                return `
                    <section class="board-lane${collapsed ? ' is-collapsed' : ''}" data-column-id="${escapeHtml(column.id)}"
                        style="--lane-color:${cssHexColor(column.color)}">
                        ${this.laneAgents.button(column)}
                        <header class="board-lane-head" ${collapsed ? 'hidden' : ''}>
                            <button type="button" class="board-lane-grip" title="Drag to reorder this lane"
                                aria-label="Reorder ${escapeHtml(column.name)}">
                                <i class="fa-solid fa-grip-vertical" aria-hidden="true"></i>
                            </button>
                            <h2 class="board-lane-title">${escapeHtml(column.name)}</h2>
                            <span class="board-card-count" title="Cards in lane">${total}</span>
                            <button type="button" class="board-icon-btn" data-board-action="toggle-lane"
                                data-column-id="${escapeHtml(column.id)}" title="Hide lane"
                                aria-label="Hide ${escapeHtml(column.name)} lane" aria-expanded="true"
                                aria-controls="board-lane-cards-${escapeHtml(column.id)}">
                                <i class="fa-solid fa-angles-left" aria-hidden="true"></i>
                            </button>
                            <button type="button" class="board-icon-btn" data-board-action="edit-lane"
                                data-column-id="${escapeHtml(column.id)}" title="Lane settings"
                                aria-label="Settings for ${escapeHtml(column.name)}">
                                <i class="fa-solid fa-ellipsis-vertical" aria-hidden="true"></i>
                            </button>
                        </header>
                        <button type="button" class="board-lane-restore" data-board-action="toggle-lane"
                            data-column-id="${escapeHtml(column.id)}" title="Show ${escapeHtml(column.name)} lane"
                            aria-label="Show ${escapeHtml(column.name)} lane" aria-expanded="false"
                            aria-controls="board-lane-cards-${escapeHtml(column.id)}" ${collapsed ? '' : 'hidden'}>
                            <i class="fa-solid fa-angles-right" aria-hidden="true"></i>
                            <span class="board-card-count" title="Cards in lane">${total}</span>
                            <span class="board-lane-restore-name">${escapeHtml(column.name)}</span>
                        </button>
                        <div class="board-lane-list" id="board-lane-cards-${escapeHtml(column.id)}"
                            data-column-id="${escapeHtml(column.id)}" ${collapsed ? 'hidden' : ''}>${list}${more}</div>
                    </section>`;
            })
            .join('');

        const host = this.query('[data-board-lanes]');
        if (host) host.innerHTML = html;
        this.epicPicker.render();
        this.epicsTab.render();
        if (host) {
            this.laneAgents.mount(host);
            this.laneAgents.updateActivity(this._activeAutomationColumnIds);
            this.cardAssign.mount(host, this.state.cards);
        }
        this.restoreScroll(scroll);
        this.bindDragAndDrop();
        this.queryAll('.board-lane-list').forEach(list => {
            list.addEventListener('scroll', () => {
                if (list.hidden) return;
                if (list.scrollHeight - list.scrollTop - list.clientHeight < 240) {
                    void this.loadMoreCards(list.dataset.columnId);
                }
            }, { passive: true });
        });
        if (selectionFocus) this.queryAll('[data-board-card-select]')
            .find(input => input.dataset.boardCardSelect === selectionFocus)?.focus({ preventScroll: true });
    }

    cancelPageRequests() {
        for (const request of this._pageRequests.values()) request.abort();
        this._pageRequests.clear();
    }

    filtersChanged(debounce = false) {
        this.boardSearch?.setQuery(this.state.filters.q);
        this._boardPollAbort?.abort();
        clearTimeout(this._filterTimer);
        // Invalidate both list and page requests immediately, before the debounce.
        this._refreshGeneration += 1;
        this._refreshAbort?.abort();
        this.cancelPageRequests();
        // Ticks for an epic stay: finding its cards takes more than one search.
        this.epicsTab.render();
        if (debounce) this._filterTimer = setTimeout(() => void this.refresh(), 200);
        else void this.refresh();
    }

    async loadMoreCards(columnId) {
        // A scroll can fire during a filter debounce or refresh. Its old offset
        // belongs to the previous full result, even after old requests were aborted.
        if (this._boardDragging || this._cardPageGeneration !== this._refreshGeneration) return;
        const lane = this.cardPage?.lanes?.find(item => item.columnId === columnId);
        if (!lane?.hasMore || this._pageRequests.has(columnId)) return;
        this._boardPollAbort?.abort();
        const generation = this._refreshGeneration;
        const root = this.root;
        const boardId = this.state.boardId;
        const request = new AbortController();
        this._pageRequests.set(columnId, request);
        const isCurrent = () => !request.signal.aborted && generation === this._refreshGeneration
            && root === this.root && root?.isConnected && boardId === this.state.boardId;
        const button = this.queryAll('[data-board-action="load-more"]').find(item => item.dataset.columnId === columnId);
        if (button) { button.disabled = true; button.textContent = 'Loading…'; }
        let page = null;
        try {
            const response = await BoardApi.getBoardCardPageAsync(boardId, this.state.filters, {
                columnId, offset: lane.nextOffset, continuationToken: lane.continuationToken, signal: request.signal, excerpt: true
            });
            if (!isCurrent()) return;
            const next = response.lanes?.find(item => item.columnId === columnId);
            if (next?.restartRequired) {
                await this.refresh();
                return;
            }
            const cards = new Map(this.state.cards.map(card => [card.id, card]));
            // Only cards new to this browser can be appended; one already shown elsewhere moved.
            page = (response.cards || []).every(card => !cards.has(card.id)) ? response.cards || [] : null;
            for (const card of response.cards || []) cards.set(card.id, card);
            this.state.cards = [...cards.values()];
            if (next) Object.assign(lane, next);
            else lane.hasMore = false;
        } catch (error) {
            if (isCurrent()) this.app.showToast('Board', error?.message || 'Could not load more cards. Try again.', 'error');
        } finally {
            if (this._pageRequests.get(columnId) === request) this._pageRequests.delete(columnId);
            if (isCurrent() && !(page && this.appendLanePage(columnId, page))) this.renderLanes();
        }
    }

    // A further page of a lane is appended to it instead of repainting every lane (VIBE-322): paging
    // through a long Done lane repainted the whole board once per page. Anything that does not line
    // up with what is on screen falls back to renderLanes, which is always correct.
    appendLanePage(columnId, cards) {
        if (this._boardDragging || this.collapsedLaneIds.has(columnId)) return false;
        const lane = this.cardPage?.lanes?.find(item => item.columnId === columnId);
        const list = this.queryAll('.board-lane-list').find(item => item.dataset.columnId === columnId);
        if (!lane || !list || list.querySelector('.board-lane-empty')) return false;
        const order = (a, b) => Number(Boolean(b.flagged)) - Number(Boolean(a.flagged)) || a.position - b.position;
        const added = [...cards].sort(order);
        const laneCards = this.filteredCards().filter(card => card.columnId === columnId);
        const tiles = [...list.querySelectorAll('.board-card[data-card-id]')];
        const last = laneCards.find(card => card.id === tiles.at(-1)?.dataset.cardId);
        const more = list.querySelector('[data-board-action="load-more"]');
        if (added.some(card => card.columnId !== columnId) || tiles.length + added.length !== laneCards.length
            || (tiles.length && !last) || (last && added.length && order(last, added[0]) > 0) || (lane.hasMore && !more)) return false;
        const html = added.map(card => this.renderCard(card)).join('');
        if (more) more.insertAdjacentHTML('beforebegin', html);
        else list.insertAdjacentHTML('beforeend', html);
        if (lane.hasMore) {
            more.disabled = false;
            more.textContent = `Load more (${laneCards.length} of ${lane.filteredCount})`;
        } else more?.remove();
        const total = lane.totalCount ?? this.state.cards.filter(card => card.columnId === columnId).length;
        for (const count of list.closest('.board-lane')?.querySelectorAll('.board-card-count') || []) count.textContent = String(total);
        this.epicPicker.render();
        const host = this.query('[data-board-lanes]');
        if (host) this.cardAssign.mount(host, this.state.cards);
        return true;
    }

    captureScroll() {
        const map = { board: this.query('[data-board-canvas]')?.scrollLeft || 0, lanes: {} };
        this.queryAll('.board-lane').forEach(lane => {
            const id = lane.dataset.columnId;
            if (!lane.classList.contains('is-collapsed')) {
                this._laneScrollTops.set(id, lane.querySelector('.board-lane-list')?.scrollTop || 0);
            }
            map.lanes[id] = this._laneScrollTops.get(id) || 0;
        });
        return map;
    }

    restoreScroll(map) {
        if (!map) return;
        const canvas = this.query('[data-board-canvas]');
        if (canvas) canvas.scrollLeft = map.board;
        this.queryAll('.board-lane').forEach(lane => {
            const list = lane.querySelector('.board-lane-list');
            const top = map.lanes[lane.dataset.columnId];
            if (list && top != null) list.scrollTop = top;
        });
    }

    // ============================================
    // Drag and drop
    // ============================================

    beginBoardDrag() {
        this._boardDragging = true;
        this._boardPollAbort?.abort();
        // Restore a cancelled page's loading button even if this is just a
        // click, so there is no drop refresh to repaint it.
        if (this._pageRequests.size) this._boardRenderPending = true;
        this.cancelPageRequests();
    }

    endBoardDrag() {
        this._boardDragging = false;
        if (this._boardRenderPending) {
            this._boardRenderPending = false;
            if (this.root?.isConnected) this.renderLanes();
        }
    }

    destroySortables() {
        this.sortables.forEach(sortable => {
            try {
                sortable.destroy();
            } catch {
                // Already torn down with its DOM.
            }
        });
        this.sortables = [];
        this._boardDragging = false;
        this._boardDropPending = false;
        this._boardRenderPending = false;
    }

    bindDragAndDrop() {
        this.destroySortables();
        if (this.epicPicker?.active) return;
        if (this.currentBoard()?.shared) return;
        if (typeof window.Sortable === 'undefined') return;
        const animation = window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 0 : 160;
        const dragOptions = {
            // Native Chromium drags can get stuck across the entire VS Code window.
            // Keep webview drags in Sortable's pointer mode, outside lane clipping.
            ...(window.__viberails_VSCODE__ ? {
                forceFallback: true,
                fallbackTolerance: 4,
                fallbackOnBody: true
            } : {}),
            filter: () => Boolean(this._boardDropPending),
            onChoose: () => this.beginBoardDrag(),
            onUnchoose: () => queueMicrotask(() => {
                // Sortable unchooses before dispatching onEnd. A simple click
                // has no onEnd, but a real drop keeps the guard through its save.
                if (!this._boardDropPending) this.endBoardDrag();
            })
        };

        this.queryAll('.board-lane-list').forEach(list => {
            this.sortables.push(window.Sortable.create(list, {
                ...dragOptions,
                group: 'board-cards',
                disabled: list.hidden || this.hasActiveFilters(),
                animation,
                draggable: '.board-card',
                ghostClass: 'is-ghost',
                chosenClass: 'is-chosen',
                dragClass: 'is-dragging',
                emptyInsertThreshold: 12,
                onMove: () => {
                    this.queryAll('.board-lane').forEach(lane => lane.classList.remove('is-drop-target'));
                },
                onChange: event => {
                    this.queryAll('.board-lane').forEach(lane => lane.classList.remove('is-drop-target'));
                    event.to.closest('.board-lane')?.classList.add('is-drop-target');
                },
                onEnd: async event => {
                    this._boardDropPending = true;
                    try { await this.onCardDropped(event); }
                    finally { this._boardDropPending = false; this.endBoardDrag(); }
                }
            }));
        });

        const lanes = this.query('[data-board-lanes]');
        if (!lanes) return;
        this.sortables.push(window.Sortable.create(lanes, {
            ...dragOptions,
            animation,
            handle: '.board-lane-grip',
            draggable: '.board-lane',
            onEnd: async () => {
                this._boardDropPending = true;
                try { await this.onLanesReordered(); }
                finally { this._boardDropPending = false; this.endBoardDrag(); }
            }
        }));
    }

    async onCardDropped(event) {
        this.queryAll('.board-lane').forEach(lane => lane.classList.remove('is-drop-target'));
        const cardId = event.item.dataset.cardId;
        const columnId = event.to.dataset.columnId;
        if (!cardId || !columnId) return;

        event.to.querySelector('.board-lane-empty')?.remove();
        const position = Array.from(event.to.querySelectorAll('.board-card')).indexOf(event.item);

        try {
            await BoardApi.moveBoardCardAsync(cardId, { columnId, position });
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to move the card.', 'error');
        }
        await this.refresh();
    }

    async onLanesReordered() {
        const orderedIds = this.queryAll('.board-lane').map(lane => lane.dataset.columnId);
        try {
            await BoardApi.reorderBoardColumnsAsync(orderedIds, this.state.boardId);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to reorder lanes.', 'error');
        }
        await this.refresh();
    }

    async refresh({ restoreSelection = false } = {}) {
        this.boardSearch?.setQuery(this.state.filters.q, { force: true });
        this._boardPollAbort?.abort();
        clearTimeout(this._filterTimer);
        this.cancelPageRequests();
        this._refreshAbort?.abort();
        const abort = this._refreshAbort = new AbortController();
        const generation = ++this._refreshGeneration;
        const root = this.root;
        const requestedBoardId = this.state.boardId;
        const isCurrent = () => generation === this._refreshGeneration && root === this.root
            && root?.isConnected && this.app.currentView === 'board' && requestedBoardId === this.state.boardId;
        this.setBusy(true);
        if (requestedBoardId !== this._loadedBoardId) {
            // The picker already names the new board. Old lanes must not remain actionable.
            this.researchTiles.clear();
            this.state.columns = [];
            this.state.cards = [];
            this._activeAutomationColumnIds = [];
            this.cardPage = null;
            this.renderAll();
        }
        try {
            const boards = await BoardApi.getBoardsAsync();
            if (!isCurrent()) return;
            // The selected board may have been deleted (here or from another tab).
            const boardId = !restoreSelection && boards.some(board => board.id === requestedBoardId)
                ? requestedBoardId : this.pickBoardId(boards);
            const [columns, page] = await Promise.all([
                BoardApi.getBoardColumnsAsync(boardId),
                BoardApi.getBoardCardPageAsync(boardId, this.state.filters, { signal: abort.signal, excerpt: true })
            ]);
            if (!isCurrent()) return;
            this.state.boards = boards;
            if (this.state.boardId !== boardId) this.epicPicker.reset();
            this.state.boardId = boardId;
            this.state.columns = columns;
            this.state.cards = page.cards || [];
            this.cardPage = page.lanes ? page : null;
            this._cardPageGeneration = generation;
            this._loadedBoardId = boardId;
            this.persistBoardSelection();
            this.renderAll();
            // Include newly saved or imported cards immediately, even with the editor closed.
            if (this._activityPoll) void this.refreshSessionActivity({ forceDetail: Boolean(this._activityAbort) });
        } catch (error) {
            if (isCurrent()) this.app.showToast('Board', error?.message || 'Failed to refresh the board.', 'error');
        } finally {
            if (generation === this._refreshGeneration && root === this.root) this.setBusy(false);
        }
    }

    // ============================================
    // Events
    // ============================================

    /** Epics as the lanes show them now. The server's lists come with the first page of the Board. */
    indexEpics() {
        this.epics = indexEpics(this.cardPage?.epics, this.state.cards, this.state.columns);
    }

    // An agent started or stopped on a listed card: its epic's rows follow, without repainting the lanes.
    refreshEpics() {
        if (!this.epics.byEpic.size) return;
        this.indexEpics();
        this.epicsTab.render();
        for (const summary of this.queryAll('[data-epic-summary]')) {
            const epic = this.epics.byEpic.get(summary.dataset.epicSummary);
            if (!epic) continue;
            const next = document.createElement('template');
            next.innerHTML = epicTileHtml(epic);
            if (!summary.isEqualNode(next.content.firstElementChild)) summary.replaceWith(next.content.firstElementChild);
        }
    }

    /** Ticking cards comes first: while it runs, a tile is only its tick box. */
    handleEpicClick(event) {
        return this.epicPicker.handleClick(event) || this.epicsTab.handleClick(event);
    }

    /** Opens a card an epic lists, which can belong to another local project. */
    openEpicCard(cardId) {
        const loaded = this.state.cards.some(card => card.id === cardId);
        return loaded ? this.openCardEditor(cardId) : this.openLocalCard(cardId);
    }

    /** A loaded card or search result as an epic lists it, before the server has seen the list. */
    epicCardFor(card) {
        const column = this.columnById(card.columnId);
        return listedCard({ ...card, laneName: column?.name ?? card.columnName, laneColor: column?.color,
            boardName: card.boardName ?? this.boardById(card.boardId)?.name, live: card.activeTabId || card.hasActiveDesktopAgent });
    }

    cardForTile(cardId) {
        return this.boardSearch?.cards?.find(card => card.id === cardId) || this.state.cards.find(card => card.id === cardId);
    }

    onClick(event) {
        if (this.handleEpicClick(event)) return;
        const trigger = event.target.closest('[data-board-action]');
        const action = trigger?.dataset.boardAction;
        const cardEl = event.target.closest('.board-card');
        if (action !== 'lane-agents') this.laneAgents.close(false);

        // The assignee chip opens the menu; the card body behind it must not open the editor.
        if (action === ASSIGN_ACTION && cardEl) {
            event.stopPropagation();
            const card = this.cardForTile(cardEl.dataset.cardId);
            if (card) this.cardAssign.open(trigger, card);
            return;
        }

        if (cardEl && !trigger) {
            // A link on the tile (the tracker badge) opens its own page, not the editor too.
            if (cardEl.dataset.cardId && !cardEl.dataset.boardSearchCard && !event.target.closest('a[href]'))
                this.openCardEditor(cardEl.dataset.cardId);
            return;
        }

        switch (action) {
            case 'send-research':
                event.stopPropagation();
                if (cardEl) void this.sendResearchFromTile(cardEl.dataset.cardId, trigger);
                break;
            case 'toggle-pin': {
                event.stopPropagation();
                if (cardEl) void this.toggleCardPin(cardEl.dataset.cardId, trigger);
                break;
            }
            case 'start-work':
                event.stopPropagation();
                if (cardEl) void this.startWorkFromFace(cardEl.dataset.cardId);
                break;
            case 'waiting-automation':
                if (cardEl) void this.openCardEditor(cardEl.dataset.cardId);
                break;
            case 'lane-agents':
                this.laneAgents.open(trigger, this.state.columns.find(column => column.id === trigger.dataset.columnId));
                break;
            case 'go-to-automation':
                event.stopPropagation();
                if (cardEl) void this.goToCardAutomation(cardEl.dataset.cardId);
                break;
            case 'load-more':
                void this.loadMoreCards(trigger.dataset.columnId);
                break;
            case 'new-card':
                this.openCardEditor(null);
                break;
            case 'add-lane':
                this.openLaneEditor(null);
                break;
            case 'edit-lane':
                this.openLaneEditor(trigger.dataset.columnId);
                break;
            case 'toggle-lane':
                this.toggleLane(trigger.dataset.columnId);
                break;
            case 'new-board':
                this.openBoardEditor(null);
                break;
            case 'share-board':
                this.sharingDispose?.();
                this.sharingDispose = openBoardSharing(this.app, this.state.boardId);
                break;
            case 'remote-boards':
                this.sharingDispose?.();
                this.sharingDispose = openRemoteBoards(this.app, () => this.refreshBoardSnapshot());
                break;
            case 'edit-board':
                this.openBoardEditor(this.state.boardId);
                break;
            case 'clear-filters':
                this.state.filters = emptyFilters();
                this.persistFilters();
                this.filtersChanged();
                break;
            default:
                break;
        }
    }

    onKeydown(event) {
        if (this.epicsTab.handleKeydown(event) || this.epicPicker.active) return;
        if ((event.key === 'Enter' || event.key === ' ') && event.target.classList?.contains('board-card')
            && event.target.dataset.cardId && !event.target.dataset.boardSearchCard) {
            event.preventDefault();
            this.openCardEditor(event.target.dataset.cardId);
        }
    }

    // Assign (or unassign) from the lane card's menu (VIBE-145). Base CLIs carry their saved
    // defaults, just like a new selection in the editor; environments keep their own options.
    // The lane repaints from the server's card so the chip, the toolbar's assignee filter and
    // a paged board all agree; a failure throws so the menu stays open for another try.
    async assignCardFromFace(card, selection) {
        const root = this.root;
        const assignee = canonicalLlmSelection(selection);
        // The menu may hold a summary from before a background refresh; the no-op test reads the
        // board's current one so a choice that differs from what is saved is never dropped.
        const current = this.cardForTile(card.id) || card;
        if (assignee === canonicalLlmSelection(current.assignee)) return;
        let saved;
        try {
            const baseLlmOptions = await loadBoardLaunchDefaults(this.app, assignee);
            if (root !== this.root || !root?.isConnected) return;
            const patch = baseLlmOptions ? { assignee, baseLlmOptions } : { assignee };
            saved = await BoardApi.updateBoardCardAsync(card.id, patch);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Could not change the assignee.', 'error');
            throw error;
        }
        const label = assignee ? this.assigneeInfo(assignee)?.label || assignee : '';
        this.app.showToast('Board', assignee ? `${cardDisplayId(card)} assigned to ${label}.` : `${cardDisplayId(card)} unassigned.`, 'success');
        if (root !== this.root || !root?.isConnected) return;
        const listed = this.state.cards.find(item => item.id === card.id);
        const changes = { assignee: saved?.assignee ?? (assignee || null), baseLlmOptions: saved?.baseLlmOptions ?? null };
        if (listed) Object.assign(listed, changes);
        const searchCard = this.boardSearch?.cards?.find(item => item.id === card.id);
        if (searchCard) {
            Object.assign(searchCard, changes);
            const tile = this.queryAll('[data-board-search-card]').find(element => element.dataset.boardSearchCard === card.id);
            this.updateAssigneeChip(tile, searchCard);
        }
        this.renderAll();
        await this.refreshBoardSnapshot();
    }

    // ============================================
    // Card editor
    // ============================================
    //
    // Laid out like a Jira / older Azure DevOps work item rather than a tabbed
    // dialog: the body flows top to bottom (title, description, then the comment
    // thread at the bottom) and everything *about* the card — the fields, its
    // commits and its sessions — sits in the right-hand rail.

    async openLocalCard(cardId) {
        const generation = ++this._openCardGeneration;
        this._openCardAbort?.abort();
        const abort = this._openCardAbort = new AbortController();
        try {
            const detail = await BoardApi.getLocalBoardCardAsync(cardId, { signal: abort.signal });
            if (abort.signal.aborted || generation !== this._openCardGeneration) return;
            if (detail.isCurrentProject === true) return this.openCardEditor(detail.card.id);
            this.localCardDispose?.();
            this.localCardDispose = openLocalCardEditor(this.app, detail, {
                openCard: id => this.openLocalCard(id),
                onChanged: () => this.boardSearch?.setQuery(this.state.filters.q, { force: true })
            });
        } catch (error) {
            if (!abort.signal.aborted && generation === this._openCardGeneration)
                this.app.showToast('Board', error?.message || 'That card could not be opened.', 'error');
        }
    }

    async openCardEditor(cardId, { overlay = false, cloneFrom = null, epicItems = null } = {}) {
        const generation = ++this._openCardGeneration;
        this._openCardAbort?.abort();
        const abort = new AbortController();
        this._openCardAbort = abort;

        let card = null;
        if (cardId) {
            // Always the server's copy: the lane list carries summaries only, and an
            // LLM may have commented on or moved this card since the board loaded.
            try {
                const [detail, boards] = await Promise.all([
                    BoardApi.getBoardCardAsync(cardId, { signal: abort.signal }),
                    overlay ? BoardApi.getBoardsAsync({ signal: abort.signal }) : null
                ]);
                await prepareSavedCardSpeeds(this.app, detail);
                if (abort.signal.aborted || generation !== this._openCardGeneration) return;
                card = detail;
                // The terminal stays mounted. Load the editor's lane/board context without
                // mounting the Board page or changing its persisted selection.
                if (boards) {
                    this.state.boards = boards;
                    this.state.boardId = card.boardId;
                    this.state.columns = boards.find(board => board.id === card.boardId)?.columns || [];
                }
            } catch (error) {
                if (abort.signal.aborted || error?.name === 'AbortError' || generation !== this._openCardGeneration)
                    return;
                this.app.showToast('Board', error?.message || 'That card could not be opened.', 'error');
                return;
            }
        }

        if (generation !== this._openCardGeneration) return;

        const draftColumns = (cloneFrom && this.boardById(cloneFrom.boardId)?.columns) || this.state.columns;
        const columnId = card?.columnId || draftColumns.find(column => column.isDefaultForNewCards)?.id
            || draftColumns[0]?.id || '';
        const outsideBoard = this.app.currentView !== 'board';
        // cloneTemplate hoists the shared styles once; the Board page itself is not mounted.
        if (outsideBoard) this.app.cloneTemplate('board-template');
        const copy = cardFormCopy(card, epicItems);

        this.app.showModal(copy.heading, `
            <div class="board-card-editor" data-board-card-editor data-card-id="${escapeHtml(card?.id || '')}">
                ${cardEditorLayout({
                    main: `
                    ${this.remoteBadge(card)}
                    ${card && card.boardId !== this.state.boardId ? `<div class="alert alert-info" role="note">This card is on another board: <strong>${escapeHtml(this.boardById(card.boardId)?.name || '')}</strong>. Changes are saved to that board.</div>` : ''}
                    <input type="text" class="form-control board-editor-title" id="board-card-title"
                        placeholder="${copy.titleHint}" value="${escapeHtml(card?.title || '')}"
                        aria-label="Card title" spellcheck="true">

                    <section class="board-block">
                        <h3 class="board-block-label">Description</h3>
                        ${this.composerMarkup({
                            name: 'description',
                            value: copy.text,
                            placeholder: copy.textHint,
                            variables: true
                        })}
                    </section>
                    <div data-board-epic-section></div>
                    ${copy.research}

`,
                    attachments: attachmentSection(card?.attachments?.length || 0),
                    activity: `
                    <section class="board-block board-activity">
                        <h3 class="board-block-label">Comments <span class="board-count" data-board-count="comments">${card?.comments?.length || 0}</span></h3>
                        ${card ? `<label class="board-editor-label" for="board-comment-filter">Show comments</label>
                        <select class="form-select form-select-sm mb-2" id="board-comment-filter" data-board-comment-filter>
                            <option value="all">All comments</option>
                            <option value="human">Hide agent comments</option>
                            <option value="agent">Agent comments</option>
                            ${AGENT_PURPOSES.map(([value, label]) => `<option value="${value}">${escapeHtml(label)} agent comments</option>`).join('')}
                        </select>
                        <p class="board-editor-muted">Attention comments always appear first.</p>` : ''}
                        <div data-board-remote-delivery-status></div>
                        <div class="board-comments" data-board-comments></div>
                        ${this.remoteSyncChoice(card)}
                        ${card ? this.composerMarkup({
                            name: 'comment',
                            value: '',
                            placeholder: 'Write a comment. Ctrl+Enter to post.',
                            submitLabel: 'Save'
                        }) : '<p class="board-editor-muted">Save the card to start a comment thread.</p>'}
                    </section>
`,
                    sidebar: `
                    ${cardProvenanceHtml(card)}
                    <div class="board-side-fields">
                        <div data-board-type-field${copy.typeHidden}>
                            <label class="board-editor-label" for="board-card-type">Type</label>
                            <select class="form-select form-select-sm" id="board-card-type">
                                ${CARD_TYPES.map(type => `
                                    <option value="${type.value}"${type.value === copy.type ? ' selected' : ''}>${escapeHtml(type.label)}</option>
                                `).join('')}
                            </select>
                        </div>
                        <div class="board-side-pair">
                            <div>
                                <label class="board-editor-label" for="board-card-priority">Priority</label>
                                <select class="form-select form-select-sm" id="board-card-priority">
                                    ${CARD_PRIORITIES.map(priority => `
                                        <option value="${priority.value}"${priority.value === (card?.priority || 'medium') ? ' selected' : ''}>${priority.label}</option>
                                    `).join('')}
                                </select>
                            </div>
                            <div>
                                <label class="board-editor-label" for="board-card-points">Points</label>
                                <select class="form-select form-select-sm" id="board-card-points" aria-label="Story points">
                                    ${cardPointOptions(card?.points)}
                                </select>
                            </div>
                        </div>
                        <div>
                            <label class="board-editor-label" for="board-card-lane">Lane</label>
                            <select class="form-select form-select-sm" id="board-card-lane">
                                ${this.laneOptionsHtml(columnId)}
                            </select>
                        </div>
                        <div>
                            <label class="board-editor-label" for="board-card-workflow">Workflow</label>
                            <select class="form-select form-select-sm" id="board-card-workflow">
                                <option value="manual"${card?.workflowMode !== 'agent' ? ' selected' : ''}>Manual</option>
                                <option value="agent"${card?.workflowMode === 'agent' ? ' selected' : ''}>Agent</option>
                            </select>
                        </div>
                        <div data-board-manager-fields${card?.workflowMode === 'agent' ? '' : ' hidden'}>
                            ${this.boardManagerAvailable() ? `<div class="form-check mb-2">
                                <input class="form-check-input" type="checkbox" id="board-card-use-board-manager"${card?.managerSelection ? '' : ' checked'}>
                                <label class="form-check-label" for="board-card-use-board-manager">Use the board manager (${escapeHtml(this.boardManagerLabel())})</label>
                            </div>` : ''}
                            <div data-board-own-manager-fields${this.boardManagerAvailable() && !card?.managerSelection ? ' hidden' : ''}>
                                <label class="board-editor-label" for="board-card-manager">Manager agent</label>
                                <select class="form-select form-select-sm" id="board-card-manager" aria-label="Manager agent"></select>
                                <p class="board-editor-muted mt-2">${this.boardManagerAvailable()
                                    ? 'A manager of its own takes this card out of the board manager\'s hands.'
                                    : 'The manager guides this card through the pipeline, coordinates workers and checks their results until the card is closed.'}</p>
                                <div data-board-manager-launch-options></div>
                            </div>
                        </div>
                        <div>
                            <label class="board-editor-label" for="board-card-assignee" data-board-assignee-label>${card?.workflowMode === 'agent' ? 'Worker' : 'Assignee'}</label>
                            <div class="board-assignee-row">
                                <select class="form-select form-select-sm" id="board-card-assignee" aria-label="Assignee"></select>
                                <button type="button" class="board-side-remove board-assignee-clear" data-board-clear-assignee
                                    title="Unassign" aria-label="Unassign">
                                    <i class="fa-solid fa-xmark" aria-hidden="true"></i>
                                </button>
                            </div>
                        </div>
                        <div data-board-worker-launch-options data-board-launch-options></div>
                    </div>

                    <div data-board-in-epics>${epicMembershipHtml(card)}</div>
                    ${renderCardLinksSection(card)}

                    ${card ? `<section class="board-side-section board-discussion" aria-labelledby="board-discussion-title">
                        <h3 class="board-discussion-title" id="board-discussion-title">Discuss this card</h3>
                        <div>
                            <label class="board-editor-label" for="board-chat-question">Initial question <span class="text-muted">(optional)</span></label>
                            <textarea id="board-chat-question" class="form-control" data-board-chat-question maxlength="1000" rows="2" spellcheck="true" placeholder="e.g. Where did we leave off?" aria-describedby="board-chat-help"></textarea>
                            <p class="board-editor-muted" id="board-chat-help">Leave blank for an open discussion.</p>
                        </div>
                        <div>
                            <label class="board-editor-label" for="board-chat-agent">Discuss with</label>
                            <div class="board-chat-controls">
                                <select id="board-chat-agent" class="form-select" data-board-chat-agent aria-label="Agent for card discussion"></select>
                            </div>
                        </div>
                        <button type="button" class="btn btn-primary" data-board-chat>
                            <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M7.9 20A9 9 0 1 0 4 16.1L2 22Z"/></svg>
                            Start discussion
                        </button>
                    </section>` : ''}


                    <section class="board-side-section board-card-status" aria-label="Card status">
                        <label class="card-editor-switch-row" for="board-card-flagged">
                            <span>Needs your attention</span>
                            <input type="checkbox" role="switch" class="card-editor-switch" id="board-card-flagged"
                                data-board-flagged${card?.flagged ? ' checked' : ''} aria-describedby="board-card-status-help">
                        </label>
                        <label class="card-editor-switch-row" for="board-card-blocked">
                            <span>Blocked</span>
                            <input type="checkbox" role="switch" class="card-editor-switch" id="board-card-blocked"
                                data-board-blocked${card?.blocked ? ' checked' : ''} aria-describedby="board-card-status-help">
                        </label>
                        <p class="board-editor-muted" id="board-card-status-help">Applied when you save.</p>
                    </section>

                    <div data-board-previous-work>${previousWorkHtml(card)}</div>
                    ${card ? cardOrganizeSection() : ''}
                    ${codeLinksSection(card)}

                    <section class="board-side-section">
                        <h3 class="board-side-label">
                            <i class="fa-solid fa-code-branch" aria-hidden="true"></i>
                            Commits <span class="board-count" data-board-count="commits">${card?.commits?.length || 0}</span>
                        </h3>
                        <div class="board-side-list" data-board-commits></div>
                        ${card ? `
                        <form class="board-side-form" data-board-add-commit>
                            <input type="text" class="form-control form-control-sm" name="sha"
                                placeholder="Link a commit sha" autocomplete="off" spellcheck="false" aria-label="Commit sha">
                            <input type="hidden" name="message" value="">
                            <button type="submit" class="board-side-add" title="Link this commit" aria-label="Link this commit">
                                <i class="fa-solid fa-plus" aria-hidden="true"></i>
                            </button>
                        </form>` : ''}
                    </section>

                    <section class="board-side-section">
                        <h3 class="board-side-label">
                            <i class="fa-solid fa-terminal" aria-hidden="true"></i>
                            Sessions <span class="board-count" data-board-count="sessions">${(card?.sessions || []).filter(session => !session.isAutomation && !session.isReview && session.origin !== 'code_review').length}</span>
                        </h3>
                        <div class="board-side-list" data-board-sessions></div>
                        <p class="board-side-empty">Link the same session to every card it is working on.</p>
                        ${card ? `
                        <form class="board-side-form" data-board-add-session>
                            <input type="text" class="form-control form-control-sm" name="displayName"
                                placeholder="Paste a session id" autocomplete="off" spellcheck="false" aria-label="Session id or name">
                            <button type="submit" class="board-side-add" title="Add this session" aria-label="Add this session">
                                <i class="fa-solid fa-plus" aria-hidden="true"></i>
                            </button>
                        </form>` : ''}
                    </section>

                    <section class="board-side-section">
                        <h3 class="board-side-label">
                            <i class="fa-solid fa-robot" aria-hidden="true"></i>
                            Agent &amp; Automation runs <span class="board-count" data-board-count="automations">${(card?.sessions || []).filter(session => session.isAutomation || session.isReview || session.origin === 'code_review').length}</span>
                        </h3>
                        ${cardAutomationControls(Boolean(card))}
                        <div class="board-side-list" data-board-automations></div>
                    </section>

                    ${cardReviewsSection(card, { readOnly: true })}
                    ${requestReviewSection(Boolean(card))}
                    ${cardSharingSection(Boolean(card), this.app)}

                    ${card ? `<section class="board-side-section"><details data-board-advanced>
                        <summary class="board-side-label">Advanced</summary>
                        <div class="board-card-tags-field">
                            <label class="board-editor-label" for="board-card-tags">Tags</label>
                            <input type="text" class="form-control form-control-sm" id="board-card-tags" autocomplete="off" spellcheck="false"
                                maxlength="${CARD_TAG_LIMIT * (CARD_TAG_LENGTH + 2)}" placeholder="payments, checkout" value="${escapeHtml((card.tags || []).join(', '))}"
                                aria-describedby="board-card-tags-help">
                            <p class="board-editor-muted" id="board-card-tags-help">Comma-separated, up to ${CARD_TAG_LIMIT}. Search matches them. Applied when you save.</p>
                        </div>
                        <div data-board-ghost-controls>${ghostSettingHtml(card)}</div>
                        ${cardChecksSection()}
                        ${contextSectionMarkup()}${historySection()}
                    </details></section>` : ''}

`,
                    footer: `
                        ${card ? `<button type="button" class="btn btn-sm btn-outline-danger" data-board-delete-card>
                            <i class="fa-solid fa-trash" aria-hidden="true"></i> Delete
                        </button>` : '<span></span>'}
                        <span class="board-editor-open-terminals" data-board-open-terminals role="group" aria-label="Open terminals" hidden></span>
                        <span class="board-editor-actions-main">
                            ${card ? `<button type="button" class="btn btn-sm btn-outline-success" data-board-start-work
                                title="Start the assigned LLM in the background with this card as its first message">
                                <i class="fa-solid fa-play" aria-hidden="true"></i> <span data-board-start-work-label>Start work</span>
                            </button>` : ''}
                            <button type="button" class="btn btn-sm btn-outline-primary" data-board-save-card>Save</button>
                        </span>
`
                })}
            </div>
        `, { onClose: () => {
            if (outsideBoard) this.disposeSessionActivity();
            this.disposeCardPickers();
            this.disposeComposers();
            this.cardLinksDispose?.();
            this.cardLinksDispose = null;
            this.cardContextDispose?.();
            this.cardContextDispose = null;
            disposeBoardAttachmentPreview();
        } });

        if (generation !== this._openCardGeneration) return;

        const container = document.getElementById('modal-container');
        configureCardEditorDialog(container);

        const editor = container?.querySelector('[data-board-card-editor]');
        if (!editor) return;
        const draft = cloneFrom ? {
            id: null, boardId: cloneFrom.boardId, assignee: cloneFrom.assignee || '',
            attachments: [], pendingAttachments: [], linkedCards: [{
                id: cloneFrom.id, key: cloneFrom.key, displayId: cloneFrom.displayId,
                title: cloneFrom.title, boardId: cloneFrom.boardId,
                boardName: this.boardById(cloneFrom.boardId)?.name || '',
                columnName: draftColumns.find(column => column.id === cloneFrom.columnId)?.name || ''
            }]
        } : null;
        this.bindCardEditor(editor, card || draft, epicItems);
        if (outsideBoard && card) this.addOpenOnBoardLink(editor);
        if (outsideBoard) this.bindSessionActivity();
    }

    // The dialog header carries a saved card's IDs and More actions (VIBE-409); a draft has neither.
    mountCardHeader(editor, card) {
        const board = this.boardById(card.boardId);
        const shared = card.shared || board?.shared;
        const cloneable = !(shared || boardTracker(board) || cardTracker(card));
        return mountCardHeader(editor.closest('.modal-content')?.querySelector('.modal-header'), card, {
            getCard: () => editor._boardCard || card,
            onClone: cloneable ? () => void this.cloneCard(editor) : null,
            onResearch: shared ? null : () => void editor._boardResearch?.sendNow(),
            onMakeEpic: shared || card.epic ? null : () => this.makeEpic(editor)
        });
    }

    /** The epic a card is in opens from the rail; a card that is one shows its list. */
    bindEpics(editor, items) {
        editor.querySelector('[data-board-in-epics]')?.addEventListener('click', event => {
            const epicId = event.target.closest('[data-epic-open-card]')?.dataset.epicOpenCard;
            if (epicId) void this.openLinkedCard(editor, epicId);
        });
        if (items) this.mountEpicSection(editor, items);
    }

    /**
     * The dialog's epic section (VIBE-443). The description field beside it holds only the epic's own text.
     */
    mountEpicSection(editor, items) {
        const card = editor._boardCard;
        const section = editor._boardEpic = new EpicSection(editor.querySelector('[data-board-epic-section]'), {
            items,
            card: { id: card.id, boardId: card.boardId || this.state.boardId },
            save: async (list, expected) => {
                if (!card.id) {
                    await this.requireOrdinaryCard(section.items.find(item => !expected.some(({ key }) => key === item.key))?.card);
                    return null;
                }
                const saved = await BoardApi.updateEpicAsync(card.id, { items: list, expected });
                editor._boardCard.epic = saved.epic ?? null;
                editor._boardCard.description = saved.description;
                updateEpicSharingWarning(editor, saved);
                return saved.epic?.items || [];
            },
            // The Share card warning follows the list it shows (VIBE-451), here too after a refused change.
            reload: async () => {
                if (!card.id) return null;
                const detail = await BoardApi.getBoardCardAsync(card.id);
                updateEpicSharingWarning(editor, detail);
                return detail.epic?.items || [];
            },
            isHeld: () => Boolean(editor._boardSaving || editor._boardStarting || editor._boardOrganizing),
            openCard: id => void this.openLinkedCard(editor, id),
            showError: message => this.app.showToast('Board', message, 'error'),
            onChange: () => {
                this.showEpicType(editor);
                editor._boardContext?.refresh();
                if (!card.id) editor._boardHasEdits = true;
                else if (this.root?.isConnected) void this.refreshBoardSnapshot();
            }
        });
        this.composerDisposers.push(() => section.dispose());
        return section;
    }

    /** An epic has no type to choose; it gets one back when its list is empty. */
    showEpicType(editor) {
        const field = editor.querySelector('[data-board-type-field]');
        if (field) field.hidden = editor._boardEpic.items.length > 0;
    }

    /** An epic lists ordinary cards. The server checks a saved epic; a draft's list is checked as it is made. */
    async requireOrdinaryCard(added) {
        if (!added) return;
        const { card, isCurrentProject } = await BoardApi.getLocalBoardCardAsync(added.id);
        if (card.epic) throw new Error(`${cardDisplayId(card)} is an epic. An epic lists ordinary cards.`);
        // PREFIX-RANDOM-12 is permanent. An older card's PREFIX-12 means another card here, or none.
        if (isCurrentProject === false && card.key.split('-').length < 3)
            throw new Error(`${cardDisplayId(card)} "${card.title}" is an older card without a permanent ID, so only an epic in its own project can list it.`);
    }

    /**
     * Save and Start work wait for a list change that is still on its way. False when it was refused:
     * the dialog stays open on the list, with the reason on screen.
     */
    async epicListSaved(editor) {
        return await editor._boardEpic.settled() && editor.isConnected !== false;
    }

    /** True once the dialog shows an epic's list. */
    makeEpic(editor) {
        if (editor._boardEpic) return true;
        const [member] = editor._boardCard.inEpics || [];
        if (member) {
            this.app.showToast('Board', `${cardDisplayId(editor._boardCard)} is in the epic ${cardDisplayId(member.epic)}. Take it out of that one first.`, 'warning');
            return false;
        }
        this.mountEpicSection(editor, []);
        editor.querySelector('#board-epic-add')?.focus();
        return true;
    }

    // Opened over another view, the card offers a way to its Board beside the header's other tools.
    addOpenOnBoardLink(editor) {
        const header = editor.closest('.modal-content')?.querySelector('.modal-header');
        const link = document.createElement('button');
        link.type = 'button';
        link.className = 'btn btn-sm btn-link';
        link.dataset.boardOpenBoard = '';
        link.textContent = 'Open on Board';
        link.addEventListener('click', () => this.openCardBoard(editor));
        const slot = cardHeaderSlot(header);
        if (slot) slot.append(link);
        else header?.querySelector('.btn-close')?.before(link);
    }

    openCardBoard(editor) {
        const boardId = editor?._boardCard?.boardId;
        if (!boardId || !editor.isConnected) return;
        if (this.cardHasDraft(editor)) {
            this.app.showToast('Board', 'Save your changes and post or clear any draft comment before opening the Board.', 'warning');
            return;
        }
        this.app.navigate('board', { boardId });
    }

    // Cards stay on their board. A different board starts with a new card.
    laneOptionsHtml(selectedId) {
        const option = column => `<option value="${escapeHtml(column.id)}"${column.id === selectedId ? ' selected' : ''}>${escapeHtml(column.name)}</option>`;
        const board = this.state.boards.find(board => (board.columns || []).some(column => column.id === selectedId));
        return (board?.columns || this.state.columns).slice()
            .sort((a, b) => a.position - b.position).map(option).join('');
    }

    // The card id lives on the editor (data-card-id), not on controller state.
    // showModal replacement runs the previous editor's onClose, which used to
    // clear a shared editingCardId and turn the next Save into a create.
    cardIdFromEditor(editor) {
        return String(editor?.dataset?.cardId || '').trim() || null;
    }

    /**
     * True while the editor is busy or holds anything unsaved: field edits, a draft comment or
     * attachments not yet uploaded. The one "save first" rule behind organizing and sharing a card.
     */
    cardHasDraft(editor, { ignoreOrganizing = false } = {}) {
        return Boolean(editor._boardSaving || editor._boardUploading || editor._boardStarting || editor._boardEpic?.busy
            || (!ignoreOrganizing && editor._boardOrganizing)
            || Object.keys(this.cardChanges(editor, this.readCardForm(editor))).length > 0
            || editor.querySelector('[data-board-composer="comment"] [data-board-composer-input]')?.value.trim()
            || editor._boardCard?.pendingAttachments?.length);
    }

    bindCardEditor(editor, card, epicItems = null) {
        card = card || { id: null, attachments: [], pendingAttachments: [] };
        editor._boardCard = card;
        this.bindEpics(editor, card.epic?.items || epicItems);
        editor.addEventListener('click', event => {
            const target = event.target.closest('[data-board-ref-session], [data-board-ref-commit], [data-board-ref-card], [data-board-ref-check], [data-board-image]');
            if (!target) return;
            event.preventDefault();
            // A saved check's report (VIBE-362): from its comment, Code reviews or Advanced > Checks.
            if (target.dataset.boardRefCheck) openCheckReport({ app: this.app, cardId: card.id, checkId: target.dataset.boardRefCheck });
            else if (target.dataset.boardRefSession) {
                const id = canonicalSessionId(target.dataset.boardRefSession);
                const session = (card.sessions || []).find(s => canonicalSessionId(s.id) === id) || { id };
                if (session.active && session.tabId) void this.focusSessionTab(card, session);
                else this.openSessionReplay(session);
            } else if (target.dataset.boardRefCommit) void this.openCommitDiff(card, target.dataset.boardRefCommit);
            else if (target.dataset.boardRefCard) {
                void this.openLinkedCard(editor, target.dataset.boardRefCard, { byKey: target.dataset.boardRefCardKey !== undefined });
            } else {
                const attachment = card.attachments?.find(a => a.id === target.dataset.boardImage);
                if (attachment) void openBoardAttachment(this.app, card.id, attachment);
            }
        });
        this.cardOrganizeDispose?.();
        this.cardOrganizeDispose = bindCardOrganization(editor, card, {
            // Organization owns this busy flag; its confirmation must still check real drafts.
            hasDraft: () => this.cardHasDraft(editor, { ignoreOrganizing: true }),
            onChanged: async (result, anotherProject) => {
                this.app.closeModal();
                if (anotherProject) {
                    await this.refresh();
                    return this.openLocalCard(result.id);
                }
                if (result.boardId !== this.state.boardId) await this.switchBoard(result.boardId);
                else await this.refresh();
                await this.openCardEditor(result.id);
            }
        });
        this.cardLinksDispose = bindCardLinks(editor, card, {
            openCard: id => this.openLinkedCard(editor, id),
            showError: message => this.app.showToast('Board', message, 'error'),
            onChanged: () => editor._boardContext?.refresh()
        });
        // Link navigation replaces this editor. Track form edits separately from link search.
        const trackEdits = event => {
            if (event.target.closest('.board-side-fields, .board-card-status, .board-card-tags-field, [data-board-composer="description"], #board-card-title'))
                editor._boardHasEdits = true;
        };
        editor.addEventListener('input', trackEdits);
        editor.addEventListener('change', trackEdits);
        this.composerDisposers.push(bindBoardSpelling(editor.querySelector('#board-card-title')));
        this.composerDisposers.push(keepShorterColumnInView(editor));
        this.composerDisposers.push(closeCheckReport);
        editor._boardDiscussionImages = createBoardImagePreviews(() => editor._boardCard,
            () => this.applyCommentClamps(editor.querySelector('[data-board-comments]')));
        this.composerDisposers.push(() => editor._boardDiscussionImages.dispose());
        editor.querySelector('[data-board-comment-filter]')?.addEventListener('change', () => {
            this.renderCardDiscussion(editor, editor._boardCard);
        });
        this.renderCardDiscussion(editor, card);
        if (card) this.cardHistoryDispose = mountHistory(editor.querySelector('[data-board-history-view]'), card.boardId, card.id);
        this.renderCommitsPanel(editor, card);
        renderCodeLinks(editor, card);
        this.renderSessionsPanel(editor, card);
        this.renderAttachmentsPanel(editor, card);
        // Agent context (VB-63): what an agent launched on this card would read, measured server-side
        // when the Advanced section is opened, and again after rail changes while it stays open.
        this.cardContextDispose?.();
        const cardContext = bindCardContext(editor, card);
        editor._boardContext = cardContext;
        this.cardContextDispose = cardContext ? () => cardContext.dispose() : null;
        editor.querySelector('[data-board-add-files]')?.addEventListener('click', () => editor.querySelector('[data-board-files]')?.click());
        editor.querySelector('[data-board-files]')?.addEventListener('change', event => {
            const files = Array.from(event.target.files || []);
            event.target.value = '';
            this.attachImages(editor.querySelector('[data-board-composer="description"]'),
                editor.querySelector('[data-board-composer="description"] [data-board-composer-input]'), card, files, { inline: false });
        });
        this.bindComposer(editor.querySelector('[data-board-composer="description"]'), { card });
        this.bindComposer(editor.querySelector('[data-board-composer="comment"]'), {
            card,
            onSubmit: text => this.postComment(editor, text)
        });

        editor.querySelector('[data-board-save-card]')?.addEventListener('click', () => this.saveCard(editor));
        editor.querySelector('[data-board-delete-card]')?.addEventListener('click', () => this.deleteCurrentCard(editor));
        editor.querySelector('[data-board-start-work]')?.addEventListener('click', () => this.startWork(editor, card));
        editor.querySelector('[data-board-chat]')?.addEventListener('click', () => this.startWork(editor, card, 'chat'));

        // The Assignee field is the app-wide launch picker ('assignee' context: built-in
        // CLIs, Quick Launches and Agents; never a shell, never an Automation Worker). It lists
        // targets hidden from the launch picker too: hiding curates launching, not assignment.
        this.disposeCardPickers();
        const assigneeSelect = editor.querySelector('#board-card-assignee');
        this.cardChecks = bindCardChecks(editor, card, this.app);
        this.cardReviews = bindCardReviews(editor, card, this.app, null, {
            readOnly: true,
            onOpenSession: id => {
                const session = editor._boardCard.sessions?.find(item => item.id === id) || { id };
                if (session.active && session.tabId) this.focusSessionTab(editor._boardCard, session);
                else this.openSessionReplay(session);
            }
        });
        this.cardSharing = bindCardSharing(editor, card, { app: this.app, hasDraft: () => this.cardHasDraft(editor) });
        // Request review (VB-50 slice E). Approvals over linked commits' trees decorate the Commits rail.
        this.cardRequestReview?.dispose();
        this.cardRequestReview = bindRequestReview(editor, card, {
            app: this.app,
            hasDraft: () => this.cardHasDraft(editor),
            onCommitApprovals: approvals => {
                card.reviewApprovals = approvals;
                if (editor.isConnected) this.renderCommitsPanel(editor, card);
            }
        });
        bindAgentProvenance(editor.querySelector('[data-board-agent-provenance]'),
            (sessionId, seekToUtc) => this.openSessionReplay({ id: sessionId }, { seekToUtc }));
        editor.querySelector('[data-board-recheck-ghost]')?.addEventListener('click', () => void this.recheckCardGhost(editor));
        const header = this.mountCardHeader(editor, card);
        if (header) this.composerDisposers.push(header.dispose);
        this.mountResearch(editor, card, header?.setResearchAction);
        this.cardAutomations = bindCardAutomations(editor, card, {
            app: this.app,
            onQueued: () => void this.refreshSessionActivity(),
            // The Runs rows above already offer these recordings; the list below must not repeat them.
            onRuns: runs => {
                editor._boardRuns = runs;
                // Only that list: the rest of the sessions panel (Start work, Discuss, open terminals) is untouched.
                if (editor.isConnected !== false && editor._boardCard?.id) this.renderRecordings(editor, editor._boardCard);
            }
        });
        if (assigneeSelect) {
            this.assigneePickerDispose = mountLlmPicker(this.app, assigneeSelect, {
                context: 'assignee',
                includeHidden: true,
                placeholder: 'Unassigned',
                selectedValue: card?.assignee || ''
            });
            const renderOptions = (options, selection = assigneeSelect.value) => {
                this.launchOptionsDispose?.();
                const host = editor.querySelector('[data-board-worker-launch-options]');
                if (!host) return;
                host.innerHTML = renderBoardLaunchOptions(selection, options);
                // A saved setup brings its own settings; say which kind so the missing
                // model/effort controls read as intended, not broken.
                const hint = this.assigneeLaunchHint(selection);
                if (hint) host.insertAdjacentHTML('beforeend', `<p class="board-editor-muted board-assignee-hint">${escapeHtml(hint)}</p>`);
                this.launchOptionsDispose = bindBoardLaunchOptions(host, selection, { app: this.app, useDefaults: options == null });
            };
            // A saved null is also an explicit all-default/YOLO-off choice, not inheritance.
            renderOptions(card.id ? card.baseLlmOptions || {} : card.baseLlmOptions, card.assignee || '');
            assigneeSelect.addEventListener('change', () => renderOptions());
            editor.querySelector('[data-board-clear-assignee]')?.addEventListener('click', () => {
                setLlmPickerValue(this.app, assigneeSelect, '');
                renderOptions({}, '');
            });
        }

        const managerSelect = editor.querySelector('#board-card-manager');
        if (managerSelect) {
            this.managerPickerDispose = mountLlmPicker(this.app, managerSelect, {
                context: 'assignee',
                includeHidden: true,
                placeholder: 'Choose a manager agent…',
                selectedValue: card.managerSelection || ''
            });
            const renderManagerOptions = (options, selection = managerSelect.value) => {
                this.managerLaunchOptionsDispose?.();
                const host = editor.querySelector('[data-board-manager-launch-options]');
                if (!host) return;
                host.innerHTML = renderBoardLaunchOptions(selection, options, { idPrefix: 'board-manager-launch' });
                const hint = this.assigneeLaunchHint(selection);
                if (hint) host.insertAdjacentHTML('beforeend', `<p class="board-editor-muted board-assignee-hint">${escapeHtml(hint)}</p>`);
                this.managerLaunchOptionsDispose = bindBoardLaunchOptions(host, selection, { app: this.app, useDefaults: options == null });
            };
            renderManagerOptions(card.id ? card.managerBaseLlmOptions || {} : card.managerBaseLlmOptions, card.managerSelection || '');
            managerSelect.addEventListener('change', () => renderManagerOptions());
        }
        const workflowSelect = editor.querySelector('#board-card-workflow');
        const useBoardManager = editor.querySelector('#board-card-use-board-manager');
        const updateWorkflow = () => {
            const agent = workflowSelect?.value === 'agent';
            const managerFields = editor.querySelector('[data-board-manager-fields]');
            if (managerFields) managerFields.hidden = !agent;
            // With the board manager checked the card needs no manager of its own.
            const shared = Boolean(useBoardManager?.checked);
            const ownFields = editor.querySelector('[data-board-own-manager-fields]');
            if (ownFields) ownFields.hidden = shared;
            if (managerSelect) managerSelect.required = agent && !shared;
            const workerLabel = editor.querySelector('[data-board-assignee-label]');
            if (workerLabel) workerLabel.textContent = agent ? 'Worker' : 'Assignee';
            this.updateStartWorkButton(editor, card);
        };
        workflowSelect?.addEventListener('change', updateWorkflow);
        useBoardManager?.addEventListener('change', updateWorkflow);
        updateWorkflow();

        // Chat can use any launch target without changing the card's assignment.
        const chatSelect = editor.querySelector('[data-board-chat-agent]');
        if (chatSelect) {
            this.chatPickerDispose = mountLlmPicker(this.app, chatSelect, {
                context: 'assignee',
                placeholder: 'Choose a CLI, Quick Launch or Agent…',
                selectedValue: card.sessions?.filter(session => session.origin === 'chat').at(-1)?.selection || (card.workflowMode === 'agent' ? card.managerSelection : card.assignee) || getEnabledLlmItems(this.app, 'assignee')[0]?.key || ''
            });
        }

        editor.querySelector('[data-board-code-links]')?.addEventListener('click', event => {
            const button = event.target.closest('[data-board-remove-code-link]');
            if (button) void this.changeCodeLink(editor, card, null, button.dataset.boardRemoveCodeLink);
        });
        editor.querySelector('[data-board-add-code-link]')?.addEventListener('submit', event => {
            event.preventDefault();
            void this.changeCodeLink(editor, card, new FormData(event.currentTarget).get('url'));
        });
        editor.querySelector('[data-board-add-commit]')?.addEventListener('submit', event => {
            event.preventDefault();
            this.addCommit(editor, new FormData(event.currentTarget));
        });
        editor.querySelector('[data-board-add-session]')?.addEventListener('submit', event => {
            event.preventDefault();
            this.addSession(editor, new FormData(event.currentTarget));
        });

        // Ctrl+Enter saves the card from anywhere except the comment composer,
        // which owns the shortcut for posting (see bindComposer).
        editor.addEventListener('keydown', event => {
            if (this.boardById(card.boardId)?.shared) return;
            if (!(event.ctrlKey || event.metaKey) || event.key !== 'Enter') return;
            if (event.target.closest('[data-board-composer="comment"]')) return;
            event.preventDefault();
            this.saveCard(editor);
        });

        editor._boardFormBaseline = this.readCardForm(editor);
        if (this.boardById(card.boardId)?.shared) this.lockSharedCardEditor(editor);
        editor.querySelector('#board-card-title')?.focus();
    }

    lockSharedCardEditor(editor) {
        const readActions = '[data-board-open-session], [data-board-open-diff], [data-board-view-attachment], '
            + '[data-board-comment-jump], [data-board-ref-session], [data-board-ref-commit], [data-board-ref-card], [data-board-ref-check], '
            + '[data-board-image], [data-board-open-linked-card], [data-epic-open-card], [data-board-comment-more], '
            + '[data-review-view], [data-review-compare], [data-review-refresh], [data-review-more], [data-board-copy-permanent-id], [data-board-copy-display-id]';
        const lock = () => {
            editor.querySelectorAll('input, textarea, select').forEach(control => {
                if (control.matches('[data-board-comment-filter]')) return;
                control.disabled = true;
                if (control.tomselect && !control.tomselect.isDisabled) control.tomselect.disable();
            });
            editor.querySelectorAll('button').forEach(button => {
                if (button.matches(readActions) || button.closest('[data-board-history-view]')) return;
                button.disabled = true;
                button.hidden = true;
            });
        };
        const notice = document.createElement('p');
        notice.className = 'alert alert-info';
        notice.textContent = 'Shared with you (read-only). Editing and starting work are unavailable for this retained copy.';
        editor.prepend(notice);
        lock();
        // Activity refreshes replace rail controls. Keep those replacements read-only too.
        const observer = new MutationObserver(lock);
        observer.observe(editor, { childList: true, subtree: true });
        this.composerDisposers.push(() => observer.disconnect());
    }

    async cloneCard(editor) {
        const parent = editor._boardCard;
        if (!parent?.id || parent.shared || this.boardById(parent.boardId)?.shared || boardTracker(this.boardById(parent.boardId)) || cardTracker(parent)
            || editor._boardSaving || editor._boardUploading || editor._boardStarting || editor._boardOrganizing
            || editor._boardOpeningLink) return;
        editor._boardOpeningLink = true;
        try {
            if (this.cardHasDraft(editor) && !await confirmDialog({
                title: 'Clone card', message: 'Discard unsaved changes and open a linked card draft?',
                confirmLabel: 'Discard and clone', danger: true
            })) return;
            if (editor.isConnected !== false) await this.openCardEditor(null, { cloneFrom: parent });
        } finally { editor._boardOpeningLink = false; }
    }

    async openLinkedCard(editor, cardId, { byKey = false } = {}) {
        if (editor._boardSaving || editor._boardUploading || editor._boardStarting || editor._boardOpeningLink) return;
        editor._boardOpeningLink = true;
        try {
            const comment = editor.querySelector('[data-board-composer="comment"] [data-board-composer-input]')?.value.trim();
            // Composer tools and the picker's Unassign button can change values silently.
            const description = editor.querySelector('[data-board-composer="description"] [data-board-composer-input]')?.value;
            const assignee = editor.querySelector('#board-card-assignee')?.value;
            const changed = editor._boardHasEdits || comment
                || description !== descriptionText(editor._boardCard?.description)
                || assignee !== (editor._boardCard?.assignee || '');
            if (changed && !await confirmDialog({
                title: 'Open linked card',
                message: 'You have unsaved edits on this card. Discard them and open the linked card?',
                confirmLabel: 'Discard and open',
                danger: true
            })) return;
            // Bare readable keys also cover legacy project-local IDs such as VB-12.
            // Resolve those in this project before using the global row-ID navigation.
            if (byKey) cardId = (await BoardApi.getBoardCardAsync(cardId)).id;
            if (editor.isConnected !== false) await this.openLocalCard(cardId);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'That card could not be opened.', 'error');
        } finally {
            editor._boardOpeningLink = false;
        }
    }

    // ============================================
    // Composer (shared by the description and comments)
    // ============================================

    composerMarkup(options) { return composerMarkup(options); }

    bindComposer(composer, { card = null, onSubmit = null } = {}) {
        if (!composer) return;
        const isDescription = composer.dataset.boardComposer === 'description';
        if (isDescription) {
            const input = composer.querySelector('[data-board-composer-input]');
            input.setAttribute('aria-describedby', 'board-description-variable-help');
            this.composerDisposers.push(mountPromptVariables(composer, input, { id: 'board-description-variable-help' }));
        }
        this.composerDisposers.push(bindCardComposer(composer, {
            onSubmit,
            onAttach: (input, files) => this.attachImages(composer, input, card, files),
            bindHighlights: isDescription ? bindPromptReferenceHighlights : null,
            bindReferences: input => bindBoardReferences(input, { app: this.app, host: composer, card,
            onLink: async item => {
                if (item.kind === 'session' && card.sessions?.some(s => canonicalSessionId(s.id) === canonicalSessionId(item.session.id))) return;
                if (item.kind === 'commit' && card.commits?.some(c => c.sha === item.commit.sha)) return;
                if (!card.id) {
                    card.pendingReferences ||= [];
                    card.pendingReferences.push(item);
                    if (item.kind === 'session') (card.sessions ||= []).push(item.session);
                    else (card.commits ||= []).push(item.commit);
                    return;
                }
                const editor = composer.closest('[data-board-card-editor]');
                if (item.kind === 'session') {
                    const session = await BoardApi.addCardSessionAsync(card.id, { id: item.session.id, displayName: item.session.displayName || item.session.sessionDisplayName });
                    item.session = session;
                    card.sessions = [...(card.sessions || []).filter(s => s.id !== session.id), session];
                    if (editor?.isConnected) this.renderSessionsPanel(editor, card);
                } else {
                    const commit = await BoardApi.addCardCommitAsync(card.id, { sha: item.commit.sha });
                    item.commit = commit;
                    card.commits = [...(card.commits || []).filter(c => c.sha !== commit.sha), commit];
                    if (editor?.isConnected) this.renderCommitsPanel(editor, card);
                }
                void editor?._boardResearch?.refresh();
            }
        }),
        }));
    }

    attachmentPanel(editor) {
        if (!editor._attachmentPanel) {
            editor._attachmentPanel = createEditorAttachments({
                editor,
                getOwner: () => editor._boardCard,
                isBusy: () => editor._boardUploading || editor._boardSaving || editor._boardStarting,
                setBusy: value => { editor._boardUploading = value; },
                upload: payload => BoardApi.addCardAttachmentAsync(editor._boardCard.id, payload),
                remove: attachment => BoardApi.deleteCardAttachmentAsync(editor._boardCard.id, attachment.id),
                preview: attachment => openBoardAttachment(this.app, editor._boardCard.id, attachment),
                confirmRemove: attachment => confirmDialog({ title: 'Delete attachment', message: `Delete ${attachment.name} from this card? This also removes its inline previews.`, confirmLabel: 'Delete', danger: true }),
                onChanged: () => {
                    editor._boardContext?.refresh();
                    this.renderCardDiscussion(editor, editor._boardCard);
                    void editor._boardResearch?.refresh();
                },
                showError: message => this.app.showToast('Board', message, 'error')
            });
            this.composerDisposers.push(() => editor._attachmentPanel.dispose());
        }
        return editor._attachmentPanel;
    }

    async attachImages(composer, input, card, files, options = {}) {
        const editor = composer?.closest('[data-board-card-editor]');
        if (editor) await this.attachmentPanel(editor).addFiles(composer, input, files, options);
    }

    renderAttachmentsPanel(editor, card) {
        if (editor) this.attachmentPanel(editor).render();
    }

    // ============================================
    // Comments
    // ============================================

    // The Research section (VIBE-409, VIBE-410). board-research.js keeps its status line and
    // board-research-view.js draws the research and its History; the comment thread never holds
    // research. renderCardDiscussion draws it again whenever the card is read.
    mountResearch(editor, card, onMenuAction) {
        const root = editor.querySelector('[data-card-research]');
        const header = editor.closest('.modal-content')?.querySelector('.modal-header');
        const badge = root && card?.id ? mountResearchBadge(cardHeaderSlot(header), button => research.sendNow(button)) : null;
        const research = mountCardResearch(this.app, root, card, {
            onMenuAction,
            onProgress: progress => {
                badge?.update(progress);
                // A request can wake a previously idle tile between full activity polls.
                if (this.root?.isConnected && this.state.boardId === card.boardId)
                    this.researchTiles.update(this.root, [{ id: card.id, researchProgress: progress }], [card.id]);
            },
            onFindings: () => void this.refreshCardDiscussion(editor)
        });
        editor._boardResearch = research;
        if (!research) return;
        const section = new ResearchSection(root, this.researchHost(editor));
        editor._boardResearchSection = section;
        this.composerDisposers.push(() => { section.dispose(); research.dispose(); badge?.dispose(); });
        this.renderResearch(editor, card, boardTextOptions(card));
    }

    // What the section needs from the editor: this card, the comment renderer and the editor's state.
    researchHost(editor) {
        return {
            cardId: () => this.cardIdFromEditor(editor),
            commentHtml: (entry, textOptions) => this.cardLogCommentHtml(entry, textOptions),
            avatarHtml: (author, size) => this.avatarHtml(this.authorInfo(author), size),
            authorLabel: author => this.authorInfo(author)?.label || 'Someone',
            when: iso => this.formatDateTime(iso),
            drawn: host => { editor._boardDiscussionImages?.hydrate(host); this.applyCommentClamps(host); },
            busy: () => Boolean(editor._boardSaving || editor._boardStarting || editor._boardDeletingComment),
            changed: async () => { await this.refreshCardDiscussion(editor); await this.refresh(); },
            failed: message => this.app.showToast('Board', message, 'error')
        };
    }

    // New findings were saved while the editor was open: read the card's discussion again.
    async refreshCardDiscussion(editor) {
        try {
            const card = await this.reloadEditingCard(editor);
            if (card && editor.isConnected !== false) this.renderCardDiscussion(editor, card);
        } catch { /* The ten-second activity poll reads the card again. */ }
    }

    // The section draws the card's research, then the status line says what it shows.
    renderResearch(editor, card, textOptions) {
        // Later local redraws (such as changing the comment filter) use the editor's cached card.
        if (card?.id && editor._boardCard?.id === card.id) editor._boardCard.research = card.research;
        editor._boardResearchSection?.render(card, textOptions);
        editor._boardResearch?.render();
    }

    bindCommentDeletes(editor, host) {
        host.querySelectorAll('[data-board-delete-comment]').forEach(button => {
            button.addEventListener('click', () => this.deleteComment(editor, button.dataset.boardDeleteComment));
        });
    }

    // Legacy note rows join the shared comment stream.
    // History has an explicit settings request and never enters this response.
    renderCardDiscussion(editor, card) {
        const host = editor.querySelector('[data-board-comments]');
        if (!host) return;
        // Markdown, attachments, session and commit labels are shared with the comment composer.
        const textOptions = boardTextOptions(card);
        this.renderResearch(editor, card, textOptions);
        const deliveryStatus = editor.querySelector('[data-board-remote-delivery-status]');
        if (deliveryStatus) {
            const tracker = cardTracker(card);
            const label = trackerLabel(tracker?.provider);
            const deliveries = remoteDeliveries(card, tracker);
            const issues = deliveries.filter(d => ['failed', 'uncertain'].includes(d.status));
            const pending = deliveries.filter(d => ['pending', 'sending'].includes(d.status)).length;
            deliveryStatus.innerHTML = issues.map(d => `<p class="text-warning">${label} ${d.kind === 'session' ? 'session link' : 'comment'}: ${escapeHtml(d.message || d.status)}</p>`).join('')
                + (pending ? `<p class="board-editor-muted">${pending} ${label} update${pending === 1 ? '' : 's'} waiting for delivery.</p>` : '');
        }
        const comments = [...new Map([...(card?.comments || []), ...(card?.notes || [])].map(entry => [entry.id, entry])).values()]
            .sort((a, b) => Number(b.isAttention === true) - Number(a.isAttention === true)
                || String(a.createdAt).localeCompare(String(b.createdAt)) || String(a.id).localeCompare(String(b.id)));
        this.updateSectionCount(editor, 'comments', comments.length);
        const filter = editor.querySelector('[data-board-comment-filter]')?.value || 'all';
        const visible = comments.filter(entry => matchesCommentFilter(entry, filter));
        // The card's own board decides the label, never a retained issue key or the selected board.
        const tracker = card?.boardId ? boardTracker(this.boardById(card.boardId)) : null;
        host.innerHTML = visible.length
            ? visible.map(entry => this.cardLogCommentHtml(entry, textOptions, tracker)).join('')
            : `<p class="board-editor-muted">${comments.length ? 'No comments match this filter.' : 'No comments yet.'}</p>`;
        editor._boardDiscussionImages?.hydrate(host);
        this.bindCommentDeletes(editor, host);

        editor.querySelectorAll('[data-board-comment-jump]').forEach(button => {
            button.addEventListener('click', event => {
                event.stopPropagation();
                this.openSessionReplay({ id: button.dataset.boardCommentJump }, { seekToUtc: button.dataset.boardCommentAt || null });
            });
        });

        // Measure NOW: reading scrollHeight forces a synchronous layout, so this
        // does not need to wait for a frame. That matters because
        // requestAnimationFrame does not fire at all while the page is occluded —
        // a backgrounded VS Code webview — which would otherwise leave every long
        // comment unclamped for the life of the dialog with nothing to re-measure
        // it later. The frame callback is a second pass for the case where the
        // dialog genuinely has no layout yet; it is a refinement, not the mechanism.
        this.applyCommentClamps(host);
        requestAnimationFrame(() => {
            this.applyCommentClamps(host);
            const findings = editor.querySelector('[data-research-findings]');
            if (findings) this.applyCommentClamps(findings);
        });
    }

    // Human and agent entries share the same discussion.
    // tracker: the provider of the card's dedicated board ('jira' or 'ado'), or null.
    cardLogCommentHtml(entry, textOptions, tracker = null) {
        const author = this.authorInfo(entry.author);
        // An agent entry knows the terminal session that wrote it and when: the link replays
        // that session seeked to this moment (session-viewer.js seekToUtc).
        const sessionId = entry.author?.kind === 'agent' ? String(entry.author.sessionId || '') : '';
        const jump = sessionId
            ? `<button type="button" class="board-comment-jump" data-board-comment-jump="${escapeHtml(sessionId)}"
                data-board-comment-at="${escapeHtml(entry.createdAt || '')}"
                title="Replay the session at the moment this was written">
                <i class="fa-solid fa-clock-rotate-left" aria-hidden="true"></i> in session</button>`
            : '';
        return `
            <article class="board-comment${entry.author?.kind === 'agent' ? ' is-agent' : ''}${entry.isAttention === true ? ' is-attention' : ''}">
                ${this.avatarHtml(author, 28)}
                <div class="board-comment-content">
                    <div class="board-comment-meta">
                        <span class="board-comment-author">${escapeHtml(author?.label || 'Someone')}</span>
                        ${trackerLabel(tracker) && entry.syncToJira === false ? `<span class="badge text-bg-secondary">Not sent to ${trackerLabel(tracker)}</span>` : ''}
                        ${entry.purpose && entry.purpose !== 'work' ? `<span class="badge text-bg-secondary">${escapeHtml(agentPurposeLabel(entry.purpose))}</span>` : ''}
                        <span class="board-comment-when">${jump}${escapeHtml(this.formatDateTime(entry.createdAt))}<button type="button" class="btn btn-link btn-sm text-danger" data-board-delete-comment="${escapeHtml(entry.id)}" aria-label="Delete comment" title="Delete comment"><i class="fa-solid fa-trash" aria-hidden="true"></i></button></span>
                    </div>
                    ${entry.isAttention === true ? '<div class="board-comment-attention"><i class="fa-solid fa-flag" aria-hidden="true"></i> Needs your attention</div>' : ''}
                    <div class="board-comment-body" data-board-comment-body>${renderCommentHtml(entry.body, textOptions)}</div>
                    <button type="button" class="board-comment-more" data-board-comment-more hidden>Show more</button>
                </div>
            </article>`;
    }

    // A long comment is clamped to a readable height with an expander, so one
    // wall of text cannot bury the rest of the thread.
    applyCommentClamps(host) {
        if (!host.isConnected) return;
        const entries = [...host.querySelectorAll('[data-board-comment-body]')]
            .map(body => ({ body, more: body.parentElement.querySelector('[data-board-comment-more]') }))
            .filter(({ body, more }) => more && !body.classList.contains('is-expanded'));
        // Clamp FIRST, then measure. Measuring an unclamped body always reports
        // scrollHeight === clientHeight, so the old order could never detect
        // overflow and nothing was ever clamped. All clamps, then all reads, then
        // all writes: one layout for the thread instead of one per comment (VIBE-322).
        for (const { body } of entries) body.classList.add('is-clamped');
        const overflowing = entries.map(({ body }) => body.scrollHeight > body.clientHeight + 4);
        entries.forEach(({ body, more }, index) => {
            more.hidden = !overflowing[index];
            if (!overflowing[index]) {
                body.classList.remove('is-clamped');
                return;
            }
            more.onclick = () => {
                const expanded = body.classList.toggle('is-expanded');
                body.classList.toggle('is-clamped', !expanded);
                more.textContent = expanded ? 'Show less' : 'Show more';
            };
        });
    }

    async deleteComment(editor, commentId) {
        if (editor._boardDeletingComment || editor._boardSaving || editor._boardStarting) return;
        editor._boardDeletingComment = true;
        try {
            if (!await confirmDialog({ title: 'Delete comment', message: 'Delete this comment from the discussion?', confirmLabel: 'Delete', danger: true })) return;
            if (editor.isConnected === false) return;
            await BoardApi.deleteBoardCommentAsync(this.cardIdFromEditor(editor), commentId);
            const card = await this.reloadEditingCard(editor);
            if (card && editor.isConnected !== false) this.renderCardDiscussion(editor, card);
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to delete the comment.', 'error');
        } finally { editor._boardDeletingComment = false; }
    }

    async postComment(editor, body) {
        const cardId = this.cardIdFromEditor(editor);
        if (!cardId) return;
        const composerInput = editor.querySelector('[data-board-composer="comment"] [data-board-composer-input]');
        try {
            await BoardApi.addBoardCommentAsync(cardId, { body, syncToRemote: editor.querySelector('[data-board-remote-sync]')?.checked !== false });
            const card = await this.reloadEditingCard(editor);
            if (!card) return;
            if (composerInput) {
                composerInput.value = '';
                composerInput.style.height = 'auto';
                composerInput.dispatchEvent(new Event('input', { bubbles: true }));
            }
            this.renderCardDiscussion(editor, card);
            // The thread is at the bottom of a single scrolling body, so bring the
            // new comment into view rather than leaving the reader where they were.
            // Synchronous for the same reason as the clamps: no frame is delivered
            // while the page is occluded.
            const scroller = editor.querySelector('.board-editor-scroll');
            if (scroller) scroller.scrollTop = scroller.scrollHeight;
            composerInput?.focus();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to post the comment.', 'error');
        }
    }

    updateSectionCount(editor, name, count) {
        const badge = editor.querySelector(`[data-board-count="${name}"]`);
        if (badge) badge.textContent = String(count);
    }

    // ============================================
    // GitHub references save independently without replacing the surrounding drafts.
    async changeCodeLink(editor, card, url, removeId = null) {
        if (editor._boardCodeLinkBusy || editor._boardSaving) return;
        editor._boardCodeLinkBusy = true;
        const host = editor.querySelector('[data-board-code-links]');
        host.querySelectorAll('button, input').forEach(control => { control.disabled = true; });
        try {
            if (removeId) {
                await BoardApi.removeCodeLinkAsync(card.id, removeId);
                card.codeLinks = (card.codeLinks || []).filter(link => link.id !== removeId);
            } else {
                const link = await BoardApi.addCodeLinkAsync(card.id, String(url || '').trim());
                card.codeLinks = [...(card.codeLinks || []).filter(item => item.id !== link.id), link];
                host.querySelector('form')?.reset();
            }
            if (!editor.isConnected) return;
            Object.assign(editor._boardCard, { codeLinks: card.codeLinks });
            renderCodeLinks(editor, card);
            await this.reloadEditingCard(editor);
            editor._boardContext?.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Could not save the GitHub link.', 'error');
        } finally {
            editor._boardCodeLinkBusy = false;
            host.querySelectorAll('button, input').forEach(control => { control.disabled = false; });
        }
    }

    // Commits (right rail)
    // ============================================

    renderCommitsPanel(editor, card) {
        const host = editor.querySelector('[data-board-commits]');
        if (!host) return;
        const commits = [...(card?.commits || [])]
            .sort((a, b) => String(b.committedAt).localeCompare(String(a.committedAt)));

        if (!commits.length) {
            host.innerHTML = '<p class="board-side-empty">No commits linked.</p>';
            return;
        }

        host.innerHTML = commits.map(commit => `
            <div class="board-side-row" data-commit-sha="${escapeHtml(commit.sha)}">
                <button type="button" class="board-side-main" data-board-open-diff="${escapeHtml(commit.sha)}"
                    title="${escapeHtml(commit.message)} — ${escapeHtml(commit.author)}">
                    <i class="fa-solid fa-code-branch board-side-icon" aria-hidden="true"></i>
                    <span class="board-side-text">
                        <span class="board-sha">${escapeHtml(commit.shortSha)}</span>${commitApprovalBadge(card?.reviewApprovals?.[String(commit.sha || '').toLowerCase()])}
                        <span class="board-side-sub">${escapeHtml(commit.message)}</span>
                    </span>
                </button>
                <button type="button" class="board-side-remove" data-board-remove-commit="${escapeHtml(commit.sha)}"
                    title="Unlink ${escapeHtml(commit.shortSha)}" aria-label="Unlink commit ${escapeHtml(commit.shortSha)}">
                    <i class="fa-solid fa-xmark" aria-hidden="true"></i>
                </button>
            </div>`).join('');

        host.querySelectorAll('[data-board-open-diff]').forEach(button => {
            button.addEventListener('click', () => this.openCommitDiff(card, button.dataset.boardOpenDiff));
        });
        host.querySelectorAll('[data-board-remove-commit]').forEach(button => {
            button.addEventListener('click', () => this.removeCommit(editor, card, button.dataset.boardRemoveCommit));
        });
    }

    async openCommitDiff(card, sha) {
        try {
            const commit = (card.commits || []).find(c => c.sha === sha);
            const diff = await BoardApi.getCommitDiffAsync(card.id, sha);
            this.closeDiffModal();
            // A nested layer, so the card editor underneath survives and gets focus back.
            this.diffModal = openDiffModal({
                title: `${commit?.shortSha || sha.slice(0, 7)} · ${commit?.message || 'Changes'}`,
                files: diff.files,
                onClose: () => { this.diffModal = null; }
            });
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to load the diff.', 'error');
        }
    }

    closeDiffModal() {
        this.diffModal?.close();
        this.diffModal = null;
    }

    async addCommit(editor, formData) {
        const sha = String(formData.get('sha') || '').trim();
        try {
            // The server reads author/message/date from the project's git history.
            const cardId = this.cardIdFromEditor(editor);
            if (!cardId) return;
            await BoardApi.addCardCommitAsync(cardId, { sha });
            const card = await this.reloadEditingCard(editor);
            if (!card) return;
            this.renderCommitsPanel(editor, card);
            this.updateSectionCount(editor, 'commits', card.commits.length);
            editor.querySelector('[data-board-add-commit]')?.reset();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to add the commit.', 'error');
        }
    }

    async removeCommit(editor, card, sha) {
        try {
            await BoardApi.removeCardCommitAsync(card.id, sha);
            const fresh = await this.reloadEditingCard(editor);
            if (!fresh) return;
            this.renderCommitsPanel(editor, fresh);
            this.updateSectionCount(editor, 'commits', fresh.commits.length);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to remove the commit.', 'error');
        }
    }

    // ============================================
    // Sessions (right rail)
    // ============================================

    renderSessionsPanel(editor, card) {
        this.updateStartWorkButton(editor, card);
        this.renderOpenTerminals(editor, card);
        const sessions = card?.sessions || [];
        this.renderSessionList(editor, card, sessions.filter(session => !session.isAutomation && !session.isReview && session.origin !== 'code_review'), 'sessions');
        this.renderRecordings(editor, card);
    }

    // The Agent & Automation recordings under the Runs rows. An ended recording that a Runs row
    // already links ("Recorded terminal") is listed once, there. A live one stays: its row is the
    // way to the running terminal.
    renderRecordings(editor, card) {
        const runs = editor._boardRuns;
        const recordings = (card?.sessions || []).filter(session => (session.isAutomation || session.isReview || session.origin === 'code_review')
            && (session.active || !runs?.sessionIds.has(session.id)));
        this.renderSessionList(editor, card, recordings, 'automations');
        if (runs?.count) {
            this.updateSectionCount(editor, 'automations', runs.count + recordings.length);
            if (!recordings.length) editor.querySelector('[data-board-automations]')?.replaceChildren();
        }
    }

    renderOpenTerminals(editor, card) {
        const host = editor.querySelector('[data-board-open-terminals]');
        if (!host) return;
        const sessions = [...new Map((card?.sessions || [])
            .filter(session => session.active && session.tabId && !session.isAutomation)
            .map(session => [session.tabId, session])).values()];
        host.hidden = sessions.length === 0;
        host.innerHTML = sessions.length ? `<span class="board-editor-terminals-label">Open terminals</span>${sessions.map(session => `
            <button type="button" class="btn btn-sm btn-link" data-board-focus-terminal="${escapeHtml(session.id)}"
                title="${escapeHtml(session.displayName || 'Terminal')}" aria-label="${escapeHtml(`Open terminal ${session.displayName || session.id}`)}">
                <i class="fa-solid fa-terminal" aria-hidden="true"></i>
                ${escapeHtml(getCliBrand(session.cli)?.label || 'Terminal')}
            </button>`).join('')}` : '';
        host.querySelectorAll('[data-board-focus-terminal]').forEach(button => {
            button.addEventListener('click', async () => {
                const session = sessions.find(item => item.id === button.dataset.boardFocusTerminal);
                try { await this.focusSessionTab(card, session); }
                catch (error) { this.app.showToast('Board', error?.message || 'Failed to open the terminal.', 'error'); }
            });
        });
    }

    renderSessionList(editor, card, sessions, section) {
        const host = editor.querySelector(`[data-board-${section}]`);
        if (!host) return;
        this.updateSectionCount(editor, section, sessions.length);
        if (!sessions.length) {
            host.innerHTML = `<p class="board-side-empty">${section === 'automations' ? 'No recordings yet.' : 'No sessions linked.'}</p>`;
            return;
        }

        host.innerHTML = sessions.map(session => {
            const when = this.formatDateTime(session.createdAt);
            const status = session.active ? 'open' : 'ended';
            const role = session.origin === 'agent_manager' ? 'Manager' : session.origin === 'agent_worker_planning' ? 'Worker (planning)' : session.origin === 'agent_worker' ? 'Worker' : '';
            const sub = [when, role, session.cli ? getCliBrand(session.cli)?.label || session.cli : '', status].filter(Boolean).join(' · ');
            return `
            <div class="board-side-row${session.active ? ' is-live' : ''}" data-session-id="${escapeHtml(session.id)}">
                <button type="button" class="board-side-main" data-board-open-session="${escapeHtml(session.id)}"
                    title="${escapeHtml(session.active ? 'Open this terminal tab' : 'Replay this session')}">
                    <i class="fa-solid ${session.isAutomation ? 'fa-robot' : session.active ? 'fa-terminal' : 'fa-clock-rotate-left'} board-side-icon${session.isAutomation && session.active ? ' board-automation-running' : ''}" aria-hidden="true"></i>
                    <span class="board-side-text">
                        <span class="board-side-title">${session.active ? '<span class="board-live-dot" aria-hidden="true"></span>' : ''}${escapeHtml(session.displayName)}</span>
                        <span class="board-side-sub">${escapeHtml(sub)}</span>
                    </span>
                </button>
                <button type="button" class="board-side-remove" data-board-remove-session="${escapeHtml(session.id)}"
                    title="Remove this session" aria-label="Remove session ${escapeHtml(session.displayName)}">
                    <i class="fa-solid fa-xmark" aria-hidden="true"></i>
                </button>
            </div>`;
        }).join('');

        host.querySelectorAll('[data-board-open-session]').forEach(button => {
            button.addEventListener('click', () => {
                const session = sessions.find(item => item.id === button.dataset.boardOpenSession);
                if (!session) return;
                if (session.active && session.tabId) {
                    this.focusSessionTab(card, session);
                } else {
                    this.openSessionReplay(session);
                }
            });
        });
        host.querySelectorAll('[data-board-remove-session]').forEach(button => {
            button.addEventListener('click', () => this.removeSession(editor, card, button.dataset.boardRemoveSession));
        });
    }

    // A live session's row jumps to its terminal tab: adopt it into whatever
    // terminal panel is on screen, else go to the Terminals view with it focused
    // (the same fallback the Python "run interactive" flow uses).
    async focusSessionTab(card, session) {
        const terminal = this.app.terminalController;
        const tabId = session.tabId;
        if (!terminal || !tabId) return;
        terminal.rememberTabLaunch?.(tabId, {
            selection: session.selection || null,
            label: card?.key ? cardLabel(card, card.title || session.displayName) : session.displayName,
            title: cardLabel(card, card?.title || session.displayName),
            taskKey: `${CARD_TASK_KEY(card?.id || session.id)}${session.origin === 'chat' ? ':chat' : ''}`,
            workingDirectory: null
        });
        this.app.closeModal();
        if (!(await terminal.adoptLaunchedTab?.(tabId))) {
            this.app.navigate?.('terminal-focus', { preferredTabId: tabId, preferredSelection: session.selection || null });
        }
    }

    // An ended session replays in the shared terminal replay modal (session-viewer.js — the same
    // one the chat history sidebar's "Replay Session" opens). It mounts its own overlay on
    // document.body above the card editor, so the editor survives; what it lacks is Escape
    // handling and a way to close it from here, so this wraps it: Escape (captured, so the
    // editor's own handler never sees it) closes the replay, and navigation closes it too.
    openSessionReplay(session, { seekToUtc = null } = {}) {
        this.closeSessionModal();
        const before = document.body.lastElementChild;
        void SessionDebug.showReplayModal(session.id, { seekToUtc });
        const overlay = document.body.lastElementChild;
        if (!overlay || overlay === before) return;
        overlay.classList.add('vb-session-replay-layer');

        const onKeydown = event => {
            if (event.key !== 'Escape' || event.defaultPrevented) return;
            if (!overlay.isConnected) {
                document.removeEventListener('keydown', onKeydown, true);
                this.sessionLayer = null;
                return;
            }
            event.preventDefault();
            event.stopImmediatePropagation();
            close();
        };
        const close = () => {
            document.removeEventListener('keydown', onKeydown, true);
            // The replay modal's own close (disposes the xterm instance) hangs off its × button.
            if (overlay.isConnected) overlay.querySelector('button')?.click();
            this.sessionLayer = null;
        };
        document.addEventListener('keydown', onKeydown, true);
        this.sessionLayer = { close };
    }

    closeSessionModal() {
        this.sessionLayer?.close();
        this.sessionLayer = null;
    }

    // Links a session by hand. A pasted session id (dashed GUID or 32 hex chars) becomes the link
    // itself, so a terminal that was not started from the card can still be replayed from it;
    // anything else is just a name for a placeholder entry.
    async addSession(editor, formData) {
        const text = String(formData.get('displayName') || '').trim();
        const isSessionId = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$|^[0-9a-f]{32}$/i.test(text);
        try {
            const cardId = this.cardIdFromEditor(editor);
            if (!cardId) return;
            await BoardApi.addCardSessionAsync(cardId, isSessionId
                ? { id: text, displayName: `Session ${text.slice(0, 8)}` }
                : { displayName: text });
            const card = await this.reloadEditingCard(editor);
            if (!card) return;
            this.renderSessionsPanel(editor, card);
            editor.querySelector('[data-board-add-session]')?.reset();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to add the session.', 'error');
        }
    }

    async removeSession(editor, card, sessionId) {
        try {
            await BoardApi.removeCardSessionAsync(card.id, sessionId);
            const fresh = await this.reloadEditingCard(editor);
            if (!fresh) return;
            this.renderSessionsPanel(editor, fresh);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to remove the session.', 'error');
        }
    }

    // Re-reads the open card and keeps the board's copy in step, so a panel
    // re-render and the tile behind the dialog never disagree.
    async reloadEditingCard(editor) {
        const cardId = this.cardIdFromEditor(editor);
        if (!cardId) return null;
        const codeLinksSnapshot = JSON.stringify(editor._boardCard?.codeLinks);
        const card = await BoardApi.getBoardCardAsync(cardId);
        // A link write can finish while this GET is in flight. Keep its newer result,
        // and let the next activity poll reconcile any other remote link changes.
        if (editor._boardCard && (editor._boardCodeLinkBusy
            || JSON.stringify(editor._boardCard.codeLinks) !== codeLinksSnapshot)) {
            card.codeLinks = editor._boardCard.codeLinks;
        }
        const index = this.state.cards.findIndex(c => c.id === card.id);
        if (index >= 0) this.state.cards[index] = card;
        // Every rail mutation that reloads the card (comment, commit, session) changed what an
        // agent would read; the Agent context section re-measures rather than going stale.
        if (editor._boardCard) {
            const codeLinksChanged = JSON.stringify(editor._boardCard.codeLinks) !== JSON.stringify(card.codeLinks);
            Object.assign(editor._boardCard, {
                comments: card.comments, notes: card.notes, sessions: card.sessions, commits: card.commits, codeLinks: card.codeLinks, attachments: card.attachments
            });
            editor._boardResearch?.observeCard(card);
            this.updateGhostState(editor, card);
            if (codeLinksChanged) renderCodeLinks(editor, editor._boardCard);
        }
        editor._boardContext?.refresh();
        return card;
    }

    updateGhostState(editor, card) {
        if (!editor._boardCard) return;
        const wasDismissed = editor.querySelector('[data-board-ghost]')?.checked === false;
        editor._boardCard.ghostReason = card.ghostReason;
        const controls = editor.querySelector('[data-board-ghost-controls]');
        if (controls) {
            controls.innerHTML = ghostSettingHtml(card);
            const checkbox = controls.querySelector('[data-board-ghost]');
            if (checkbox && wasDismissed) checkbox.checked = false;
            if (editor._boardFormBaseline) {
                if (checkbox) editor._boardFormBaseline.clearGhost = false;
                else delete editor._boardFormBaseline.clearGhost;
            }
        }
        const summary = ghostSummary(card);
        const button = editor.querySelector('[data-board-recheck-ghost]');
        if (button) button.hidden = !summary;
        const status = editor.querySelector('[data-board-ghost-status]');
        if (status) status.textContent = summary;
    }

    async recheckCardGhost(editor) {
        const button = editor.querySelector('[data-board-recheck-ghost]');
        if (!button || button.hidden || button.disabled) return;
        const status = editor.querySelector('[data-board-ghost-status]');
        button.disabled = true;
        if (status) status.textContent = 'Checking code landing…';
        try {
            const result = await BoardApi.recheckCardGhostAsync(this.cardIdFromEditor(editor));
            if (!editor.isConnected) return;
            await this.reloadEditingCard(editor);
            if (editor.isConnected && status) status.textContent = result.message;
        } catch (error) {
            if (editor.isConnected && status) status.textContent = error?.message || 'Could not verify code landing. Try again.';
        } finally {
            if (editor.isConnected) button.disabled = false;
        }
    }

    readCardForm(editor) {
        const value = selector => editor.querySelector(selector)?.value ?? '';
        return {
            ...(this.cardIdFromEditor(editor) ? {} : { linkedCardIds: (editor._boardCard?.linkedCards || []).map(card => card.id) }),
            title: value('#board-card-title').trim(),
            ...this.readDescription(editor),
            columnId: value('#board-card-lane'),
            type: value('#board-card-type'),
            // Agents set these over MCP; a person sets them here. An untouched value equals its
            // baseline, so a save of something else never sends (or rewrites) it.
            priority: value('#board-card-priority') || editor._boardCard?.priority || 'medium',
            points: value('#board-card-points') === '' ? null : Number(value('#board-card-points')),
            tags: editor.querySelector('#board-card-tags') ? parseCardTags(value('#board-card-tags')) : (editor._boardCard?.tags || []),
            assignee: value('#board-card-assignee'),
            baseLlmOptions: readBoardLaunchOptions(editor.querySelector('[data-board-worker-launch-options]') || editor, value('#board-card-assignee')),
            workflowMode: value('#board-card-workflow') === 'agent' ? 'agent' : 'manual',
            // An empty manager with Agent workflow means "the board manager" (the store checks the board has one).
            managerSelection: editor.querySelector('#board-card-use-board-manager')?.checked ? '' : value('#board-card-manager'),
            managerBaseLlmOptions: editor.querySelector('#board-card-use-board-manager')?.checked ? null
                : readBoardLaunchOptions(editor.querySelector('[data-board-manager-launch-options]') || editor, value('#board-card-manager')),
            blocked: Boolean(editor.querySelector('[data-board-blocked]')?.checked),
            flagged: Boolean(editor.querySelector('[data-board-flagged]')?.checked),
            ...readGhostField(editor)
        };
    }

    /**
     * The description field. A saved card sends the text it shows, without a list, as `epicText`: the server
     * puts it around the list the card has by then, so a save never undoes someone else's change to it. A new
     * epic sends its cards beside the text, and the server checks them and writes the list.
     */
    readDescription(editor) {
        const text = editor.querySelector('[data-board-composer="description"] [data-board-composer-input]')?.value ?? '';
        if (this.cardIdFromEditor(editor)) return { epicText: text };
        return { description: text, ...(editor._boardEpic ? { epicCards: editor._boardEpic.cards } : {}) };
    }

    validateCardTitle(editor, payload) {
        if (!payload.title) {
            this.app.showToast('Board', 'A card needs a title.', 'warning');
            editor.querySelector('#board-card-title')?.focus();
            return false;
        }
        // Only a new Agent card, or a change to the workflow or manager, needs a manager now. A saved
        // board-managed card stays editable after the AI board manager is turned off or its board's
        // manager is removed, exactly as the store allows (VIBE-204); Start work explains the rest.
        const baseline = editor._boardFormBaseline;
        const assignmentUnchanged = Boolean(this.cardIdFromEditor(editor) && baseline)
            && baseline.workflowMode === payload.workflowMode && (baseline.managerSelection || '') === (payload.managerSelection || '');
        if (payload.workflowMode === 'agent' && !payload.managerSelection && !this.boardManagerAvailable() && !assignmentUnchanged) {
            this.app.showToast('Board', this.state.aiBoardManager
                ? 'Choose a manager agent for the Agent workflow, or set up this board\'s manager in Board settings > Manager.'
                : 'Choose a manager agent for the Agent workflow.', 'warning');
            const manager = editor.querySelector('#board-card-manager');
            if (manager?.tomselect) manager.tomselect.focus();
            else manager?.focus();
            return false;
        }
        return true;
    }

    cardChanges(editor, payload) {
        const baseline = editor._boardFormBaseline;
        if (!baseline) return payload;
        return Object.fromEntries(Object.entries(payload)
            .filter(([field, value]) => JSON.stringify(value) !== JSON.stringify(baseline[field])));
    }

    async saveCard(editor) {
        if (editor._boardLoadingDefaults) return;
        const defaults = waitForBoardLaunchDefaults(editor);
        if (defaults) {
            editor._boardLoadingDefaults = true;
            try { await defaults; } finally { editor._boardLoadingDefaults = false; }
            if (editor.isConnected !== false) return this.saveCard(editor);
            return;
        }
        if (editor._boardEpic?.busy && !await this.epicListSaved(editor)) return;
        if (editor._boardSaving || editor._boardUploading || editor._boardStarting || editor._boardOrganizing) return;
        const payload = this.readCardForm(editor);
        if (!this.validateCardTitle(editor, payload)) return;
        editor._boardSaving = true;
        editor._boardEpic?.showHeld();
        let saved = null;
        try {
            const cardId = this.cardIdFromEditor(editor);
            if (cardId) {
                saved = await BoardApi.updateBoardCardAsync(cardId, this.cardChanges(editor, payload));
                editor._boardFormBaseline = payload;
                this.app.showToast('Board', 'Card saved.', 'success');
            } else {
                saved = await BoardApi.createBoardCardAsync(payload);
                editor.dataset.cardId = saved.id;
                this.epicPicker.created(editor._boardEpic);
                if (editor._boardCard) Object.assign(editor._boardCard, saved);
                this.showCreatedEpic(editor, saved);
                this.app.showToast('Board', `Created ${cardDisplayId(saved)}.`, 'success');
            }
            const pending = editor._boardCard?.pendingAttachments || [];
            while (pending.length) {
                const attachment = await BoardApi.addCardAttachmentAsync(saved.id, pending[0]);
                const uploaded = pending.shift();
                const description = editor.querySelector('[data-board-composer="description"] [data-board-composer-input]');
                if (uploaded.id && description.value.includes(`attachment:${uploaded.id}`)) {
                    description.value = description.value.replaceAll(`attachment:${uploaded.id}`, `attachment:${attachment.id}`);
                    const text = this.readDescription(editor);
                    await BoardApi.updateBoardCardAsync(saved.id, text);
                    Object.assign(editor._boardFormBaseline, text);
                }
                editor._boardCard.attachments ||= [];
                editor._boardCard.attachments.push(attachment);
                this.renderAttachmentsPanel(editor, editor._boardCard);
            }
            const references = editor._boardCard?.pendingReferences || [];
            while (references.length) {
                const item = references[0];
                if (item.kind === 'session') await BoardApi.addCardSessionAsync(saved.id, { id: item.session.id, displayName: item.session.displayName || item.session.sessionDisplayName });
                else await BoardApi.addCardCommitAsync(saved.id, { sha: item.commit.sha });
                references.shift();
            }
            if (editor.isConnected !== false) this.app.closeModal();
            await this.refresh();
        } catch (error) {
            // The card itself may already be saved and only a queued upload failed — saying the
            // card failed to save sends the user looking for a card that exists. Keep the saved
            // id and remaining upload queue so Save can retry the unfinished uploads.
            this.app.showToast('Board', saved
                ? `${cardDisplayId(saved)} was saved, but an attachment or reference did not finish. ${error?.message || ''}`.trim()
                : error?.message || 'Failed to save the card.', saved ? 'warning' : 'error');
        } finally {
            editor._boardSaving = false;
            editor._boardEpic?.showHeld();
        }
    }

    /** The dialog stays open when an attachment of a new card fails. It goes on from the list and text the server stored. */
    showCreatedEpic(editor, saved) {
        if (!editor._boardEpic) return;
        editor._boardEpic.update(saved.epic?.items || []);
        const input = editor.querySelector('[data-board-composer="description"] [data-board-composer-input]');
        if (input && parseEpic(input.value)) input.value = descriptionText(saved.description);
    }

    // "Start work": the server opens a terminal tab for the assignee with the card
    // prepended to that environment's Initial Message, links the session to the
    // card, and hands back the tab id. Unsaved edits in the editor are saved first
    // so the LLM reads what is on screen.
    // The working agent is a live linked session that is not an Automation's. A lane Automation
    // (and the CLI it spawned) stays on the card it came from, but once the launched agent's tab
    // is gone the card is back to Start work, never "Go to agent" into the review terminal.
    isWorkingSession(session) {
        return Boolean(session?.active && !session.isAutomation && !['chat', 'code_review'].includes(session.origin));
    }

    hasRunningSession(card, workflowMode = card?.workflowMode) {
        return Boolean((workflowMode !== 'agent' || card?.workflowMode === 'agent') && card?.activeSessionId
            || card?.sessions?.some(session => this.isWorkingSession(session)
            && (workflowMode !== 'agent' || session.origin === 'agent_manager'))
            || workflowMode === 'agent' && this.isBoardManaged(card) && this.boardManagerAvailable(card?.boardId) && this.state.boardManager.active);
    }

    /** The board's manager is usable: Settings > AI board manager is on and this board has one saved (VIBE-204). */
    boardManagerAvailable(boardId = this.state.boardId) {
        return (!boardId || boardId === this.state.boardId)
            && this.state.boardManager?.enabled === true && Boolean(this.state.boardManager.selection);
    }

    /** An Agent card without a manager of its own belongs to the board manager. */
    isBoardManaged(card) {
        return card?.workflowMode === 'agent' && !card.managerSelection;
    }

    boardManagerLabel() {
        const selection = this.state.boardManager?.selection;
        return this.assigneeInfo(selection)?.label || selection || 'Board manager';
    }

    updateCardStartWorkButtons(card) {
        for (const tile of this.root?.querySelectorAll('.board-card') || []) {
            if (tile.dataset.cardId === card.id) this.updateStartWorkButton(tile, card);
        }
    }

    // Fetch the saved card before launching: lane summaries and assignments may be stale.
    async startWorkFromFace(cardId) {
        if (this._startingCards.has(cardId)) return;
        const root = this.root;
        const boardId = this.state.boardId;
        const current = () => root === this.root && root?.isConnected && boardId === this.state.boardId
            && this.app.currentView === 'board';
        const request = new AbortController();
        this._startingCards.set(cardId, request);
        const listed = this.cardForTile(cardId);
        if (listed) this.updateCardStartWorkButtons(listed);
        try {
            const card = await BoardApi.getBoardCardAsync(cardId, { signal: request.signal });
            if (!current()) return;
            if (this.hasRunningSession(card)) {
                await this.goToAgent(null, card);
                return;
            }
            const manager = card.workflowMode === 'agent';
            // A board-managed card sends no selection: the server starts or joins the board manager.
            const boardManaged = manager && this.isBoardManaged(card) && this.boardManagerAvailable(card.boardId);
            const selection = boardManaged ? this.state.boardManager.selection : manager ? card.managerSelection : card.assignee;
            if (!selection) {
                this._startingCards.delete(cardId);
                await this.openCardEditor(cardId);
                return;
            }
            const { info } = await this.launchCardAgent(card, boardManaged ? null : selection, manager ? 'manager' : 'work');
            if (!current()) return;
            this.app.showToast('Board', boardManaged
                ? `The board manager (${info?.label || 'the LLM'}) is handling ${cardDisplayId(card)}. Open it from the board header.`
                : `${cardDisplayId(card)} started with ${info?.label || 'the LLM'}. Open it from Sessions when ready.`, 'success');
            void this.managerChip?.refresh();
            await this.refreshBoardSnapshot();
        } catch (error) {
            if (current() && !request.signal.aborted)
                this.app.showToast('Board', error?.message || 'Failed to start work on the card.', 'error');
        } finally {
            if (this._startingCards.get(cardId) === request) this._startingCards.delete(cardId);
            const card = this.cardForTile(cardId);
            if (current() && card) this.updateCardStartWorkButtons(card);
        }
    }

    async launchCardAgent(card, selection, intent, question) {
        const result = await BoardApi.launchBoardCardAsync(card.id, { selection, intent, ...(question ? { question } : {}) });
        const tabId = String(result?.tabId || '').trim();
        if (!tabId) throw new Error('The launch did not return a terminal tab.');
        const info = this.assigneeInfo(result.selection || selection);
        // Delegated to the board manager: its one tab belongs to the board, not to this card.
        const boardManager = intent === 'manager' && !selection && this.isBoardManaged(card);
        const managerTitle = `${this.currentBoard()?.name || 'Board'} · Manager`;
        this.app.terminalController?.rememberTabLaunch?.(tabId, {
            selection: result.selection || selection,
            label: boardManager ? managerTitle : cardLabel(card),
            title: boardManager ? managerTitle : cardLabel(card),
            taskKey: intent === 'chat' ? `${CARD_TASK_KEY(card.id)}:chat` : boardManager ? `board-manager:${this.state.boardId}` : CARD_TASK_KEY(card.id),
            accentColor: info?.color || null,
            workingDirectory: result.workingDirectory || null
        });
        return { result, tabId, info };
    }

    updateStartWorkButton(editor, card) {
        const chat = editor.querySelector('[data-board-chat]');
        if (chat) {
            chat.disabled = Boolean(editor._boardStarting);
            chat.title = 'Open a terminal to discuss this card with the selected LLM';
        }
        const button = editor.querySelector('[data-board-start-work]') || editor.querySelector('[data-board-start-card-work]');
        if (!button) return;
        const agent = (editor.querySelector('#board-card-workflow')?.value || card?.workflowMode) === 'agent';
        const running = this.hasRunningSession(card, agent ? 'agent' : 'manual');
        button.disabled = Boolean(editor._boardStarting || this._startingCards.has(card?.id));
        button.title = running
            ? `Go to the ${agent ? 'manager' : 'agent'} terminal for this card`
            : agent ? 'Start the manager to coordinate this card through the pipeline'
                : 'Start the assigned LLM in the background with this card as its first message';
        const label = button.querySelector?.('[data-board-start-work-label]');
        const face = button.dataset?.boardAction === 'start-work';
        const text = running ? (agent ? 'Go to manager' : 'Go to agent') : (agent && !face ? 'Start Agent workflow' : 'Start work');
        if (label) label.textContent = text;
        if (face) button.setAttribute('aria-label', `${text} on ${cardDisplayId(card)}`);
        const icon = button.querySelector?.('i');
        if (icon) icon.className = `fa-solid ${running ? 'fa-terminal' : 'fa-play'}`;
    }

    /** Board settings opened on one tab, e.g. the header chip's "Set up board manager". */
    openBoardSettingsTab(tab) {
        if (!this.state.boardId) return;
        this.openBoardEditor(this.state.boardId);
        document.getElementById('modal-container')?.querySelector(`[data-board-settings-tab="${tab}"]`)?.click();
    }

    /** The board manager's terminal: not a card session, so it is focused by tab alone. */
    async focusManagerTab(tabId, selection) {
        const terminal = this.app.terminalController;
        if (!terminal || !tabId) return;
        terminal.rememberTabLaunch?.(tabId, {
            selection: selection || null,
            label: `${this.currentBoard()?.name || 'Board'} · Manager`,
            title: `${this.currentBoard()?.name || 'Board'} · Manager`,
            taskKey: `board-manager:${this.state.boardId}`,
            workingDirectory: null
        });
        if (!(await terminal.adoptLaunchedTab?.(tabId))) {
            this.app.navigate?.('terminal-focus', { preferredTabId: tabId, preferredSelection: selection || null });
        }
    }

    /** "Go to agent" from the Epics tab: the agent's terminal, or the card when it has none any more. It never starts one. */
    async goToCardAgent(cardId) {
        const root = this.root;
        try {
            const card = await BoardApi.getBoardCardAsync(cardId);
            if (root !== this.root || !root?.isConnected) return;
            if (this.hasRunningSession(card)) await this.goToAgent(null, card);
            else await this.openCardEditor(cardId);
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Could not open the agent.', 'error');
        }
    }

    async goToAgent(editor, card) {
        const manager = (editor?.querySelector('#board-card-workflow')?.value || card.workflowMode) === 'agent';
        // The board manager's one tab belongs to the board: focus it under the board's name, never
        // relabel it as whichever card asked.
        if (manager && this.isBoardManaged(card) && this.boardManagerAvailable(card.boardId) && this.state.boardManager.active?.tabId) {
            await this.focusManagerTab(this.state.boardManager.active.tabId, this.state.boardManager.selection);
            return;
        }
        const workingSession = item => this.isWorkingSession(item) && item.tabId && (!manager || item.origin === 'agent_manager');
        const selection = manager ? card.managerSelection : card.assignee;
        let session = card.sessions?.find(workingSession);
        if (!session && card.activeTabId) {
            session = { id: card.activeSessionId, tabId: card.activeTabId, selection, displayName: card.title };
        }
        if (!session) {
            const fresh = await BoardApi.getBoardCardAsync(card.id);
            Object.assign(card, fresh);
            if (editor) this.renderSessionsPanel(editor, card);
            session = card.sessions?.find(workingSession);
            if (!session && card.activeTabId)
                session = { id: card.activeSessionId, tabId: card.activeTabId, selection, displayName: card.title };
        }
        if (session) await this.focusSessionTab(card, session);
        else if (manager && this.isBoardManaged(card) && this.boardManagerAvailable(card.boardId) && this.state.boardManager.active?.tabId)
            await this.focusManagerTab(this.state.boardManager.active.tabId, this.state.boardManager.selection);
        else this.app.showToast('Board', 'The agent terminal is no longer available. You can replay its session from Sessions.', 'info');
    }

    async startWork(editor, card, intent = 'work') {
        if (editor._boardLoadingDefaults) return;
        const defaults = waitForBoardLaunchDefaults(editor);
        if (defaults) {
            editor._boardLoadingDefaults = true;
            try { await defaults; } finally { editor._boardLoadingDefaults = false; }
            if (editor.isConnected !== false) return this.startWork(editor, card, intent);
            return;
        }
        if (!card?.id) return;
        if (editor._boardEpic?.busy && !await this.epicListSaved(editor)) return;
        if (this._startingCards.has(card.id)) return;
        if (editor._boardSaving || editor._boardUploading || editor._boardStarting || editor._boardOrganizing) return;
        const workflowMode = editor.querySelector('#board-card-workflow')?.value || card.workflowMode || 'manual';
        if (intent !== 'chat' && this.hasRunningSession(card, workflowMode)) {
            this.updateStartWorkButton(editor, card);
            try { await this.goToAgent(editor, card); }
            catch (error) { this.app.showToast('Board', error?.message || 'Failed to open the agent terminal.', 'error'); }
            return;
        }
        const button = editor.querySelector(intent === 'chat' ? '[data-board-chat]' : '[data-board-start-work]');
        if (button?.disabled) return;
        const payload = this.readCardForm(editor);
        if (!this.validateCardTitle(editor, payload)) return;
        if (intent === 'work' && payload.workflowMode === 'agent') intent = 'manager';
        // A card without its own manager is the board manager's: the launch sends no selection, so
        // the server starts (or focuses) the board manager instead of a per-card one.
        const boardManaged = intent === 'manager' && !payload.managerSelection && this.boardManagerAvailable();
        const selection = intent === 'chat' ? editor.querySelector('[data-board-chat-agent]')?.value
            : intent === 'manager' ? (payload.managerSelection || (boardManaged ? this.state.boardManager.selection : '')) : payload.assignee;
        if (!selection) {
            this.app.showToast('Board', intent === 'chat' ? 'Choose who to chat with.' : 'Assign a CLI, Quick Launch or Agent to this card first.', 'warning');
            const select = editor.querySelector(intent === 'chat' ? '[data-board-chat-agent]' : '#board-card-assignee');
            if (select?.tomselect) select.tomselect.focus();
            else select?.focus();
            return;
        }
        if (button) button.disabled = true;
        editor._boardStarting = true;
        editor._boardEpic?.showHeld();
        this._startingCards.set(card.id, null);
        this.updateCardStartWorkButtons(card);
        try {
            const saved = await BoardApi.updateBoardCardAsync(card.id, this.cardChanges(editor, payload));
            editor._boardFormBaseline = payload;
            if (intent !== 'chat' && this.hasRunningSession(saved, payload.workflowMode)) {
                Object.assign(card, saved);
                editor._boardStarting = false;
                this.updateStartWorkButton(editor, saved);
                await this.goToAgent(editor, card);
                return;
            }
            const question = intent === 'chat' ? editor.querySelector('[data-board-chat-question]')?.value?.trim() : undefined;
            const { result, tabId, info } = await this.launchCardAgent({ ...card, ...saved, title: payload.title || card.title }, boardManaged ? null : selection, intent, question);
            if (intent === 'chat') {
                if (editor.isConnected !== false) {
                    this.app.closeModal();
                    if (!(await this.app.terminalController?.adoptLaunchedTab?.(tabId))) {
                        this.app.navigate?.('terminal-focus', { preferredTabId: tabId, preferredSelection: result.selection || selection });
                    }
                }
                return;
            }
            if (editor.isConnected !== false) this.app.closeModal();
            this.app.showToast('Board', boardManaged
                ? `The board manager (${info?.label || 'the LLM'}) is handling ${cardDisplayId({ ...card, ...saved })}. Open it from the board header.`
                : `${cardDisplayId({ ...card, ...saved })} started with ${info?.label || 'the LLM'}. Open it from Sessions when ready.`, 'success');
            void this.managerChip?.refresh();
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to start work on the card.', 'error');
            if (button) button.disabled = false;
        } finally {
            editor._boardStarting = false;
            editor._boardEpic?.showHeld();
            this._startingCards.delete(card.id);
            if (editor.isConnected !== false) this.updateStartWorkButton(editor, card);
            this.updateCardStartWorkButtons(this.state.cards.find(item => item.id === card.id) || card);
        }
    }

    async sendResearchFromTile(id, button) {
        const progress = this.researchTiles.progress(id);
        const result = await sendResearchNow(this.app, id, progress, button);
        // Do not overwrite a newer edit or an attempt already discovered by the activity poll.
        if (result && progress?.dueUtc === this.researchTiles.progress(id)?.dueUtc)
            this.researchTiles.update(this.root, [{ id, researchProgress: result.progress }], [id]);
        if (this.researchTiles.pending(id)) void this.refreshSessionActivity({ researchOnly: true });
    }

    async toggleCardPin(cardId, button) {
        const card = this.cardForTile(cardId);
        if (!card || button.disabled) return;
        button.disabled = true;
        try {
            const saved = await BoardApi.setBoardCardPinnedAsync(card.id, !card.pinned);
            if (!this.root?.isConnected) return;
            card.pinned = saved.pinned;
            const listed = this.state.cards.find(item => item.id === cardId);
            if (listed) listed.pinned = saved.pinned;
            button.classList.toggle('is-pinned', Boolean(card.pinned));
            button.setAttribute('aria-pressed', String(Boolean(card.pinned)));
            button.setAttribute('aria-label', `${card.pinned ? 'Unpin' : 'Pin'} ${cardDisplayId(card)}`);
            button.title = card.pinned ? 'Unpin: allow activity to move this card' : 'Pin this card in place';
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Could not change the card pin.', 'error');
        } finally {
            button.disabled = false;
        }
    }

    async deleteCurrentCard(editor) {
        const cardId = this.cardIdFromEditor(editor);
        if (!cardId || editor._deletingCard) return;
        editor._deletingCard = true;
        const card = this.state.cards.find(c => c.id === cardId);
        try {
            if (!await confirmDialog(cardDeletionConfirmation(card)) || !editor.isConnected) return;
            await BoardApi.deleteBoardCardAsync(cardId);
            this.app.closeModal();
            this.app.showToast('Board', 'Card deleted.', 'success');
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to delete the card.', 'error');
        } finally {
            editor._deletingCard = false;
        }
    }

    // ============================================
    // Board editor (new / rename / delete)
    // ============================================

    openBoardEditor(boardId) {
        const board = boardId ? this.boardById(boardId) : null;
        // A new Jira or Azure DevOps board is made by connecting a local board, as its settings do.
        const source = board ? null : this.trackerSourceBoard();
        // The Manager tab appears only while Settings > AI board manager is on.
        const manager = Boolean(board && this.state.aiBoardManager);
        this.app.showModal(board ? `Board · ${board.name}` : 'Create board', `
            <div class="board-lane-editor" data-board-board-editor>
                ${board ? boardSettingsNavigation({ manager }) : source ? newBoardNavigation() : ''}
                <section id="board-settings-general" data-board-settings-panel="general" ${board || source ? 'role="tabpanel" aria-labelledby="board-settings-tab-general"' : ''}>
                <label class="board-editor-label" for="board-board-name">Board name</label>
                <input type="text" class="form-control form-control-sm mb-3" id="board-board-name" maxlength="60"
                    placeholder="Sprint 12, Website, Q4 bugs…" value="${escapeHtml(board?.name || '')}">
                <label class="board-editor-label" for="board-display-prefix">Card display ID prefix</label>
                <input class="form-control form-control-sm mb-2" id="board-display-prefix" maxlength="8" placeholder="Defaults to the repository name" value="${escapeHtml(board?.displayPrefix || '')}">
                <p class="board-editor-muted">New cards use this prefix followed by a number. Existing card IDs stay as they are. Clear it to go back to the repository default.</p>
                <p class="board-editor-muted mb-3">${board
                    ? 'Create a new card to work on another board. Cards can move between lanes on this board.'
                    : 'A new board starts with the default lanes. Card keys stay unique across the whole project.'}</p>
                ${board ? boardSyncSection() : '<p class="board-editor-muted">New boards stay local until you enable viberails.ai sync in Board settings. Save the board to configure its agent context.</p>'}
                <div class="board-editor-actions mt-4">
                    ${board ? `<button type="button" class="btn btn-sm btn-outline-danger" data-board-delete-board>
                        <i class="fa-solid fa-trash" aria-hidden="true"></i> Delete board
                    </button>` : '<span></span>'}
                    <button type="button" class="btn btn-sm btn-outline-primary" data-board-save-board>${board ? 'Save board' : 'Create board'}</button>
                </div>
                </section>
                ${board ? `
                    <section id="board-settings-jira" role="tabpanel" aria-labelledby="board-settings-tab-jira" data-board-settings-panel="jira" hidden>${boardJiraSection()}</section>
                    <section id="board-settings-ado" role="tabpanel" aria-labelledby="board-settings-tab-ado" data-board-settings-panel="ado" hidden>${boardAdoSection()}</section>
                    ${manager ? `<section id="board-settings-manager" role="tabpanel" aria-labelledby="board-settings-tab-manager" data-board-settings-panel="manager" hidden>${boardManagerSection()}</section>` : ''}
                    <section id="board-settings-context" role="tabpanel" aria-labelledby="board-settings-tab-context" data-board-settings-panel="context" hidden>
                        <button type="button" class="btn btn-link p-0" data-open-context>Edit launch context for this board</button>
                    </section>
                    <section id="board-settings-history" role="tabpanel" aria-labelledby="board-settings-tab-history" data-board-settings-panel="history" hidden>${historySection()}</section>
                ` : source ? `
                    <section id="board-settings-jira" role="tabpanel" aria-labelledby="board-settings-tab-jira" data-board-settings-panel="jira" hidden>${boardJiraSection({ lanesFrom: source.name })}</section>
                    <section id="board-settings-ado" role="tabpanel" aria-labelledby="board-settings-tab-ado" data-board-settings-panel="ado" hidden>${boardAdoSection({ lanesFrom: source.name })}</section>
                ` : '<p class="board-editor-muted">A Jira or Azure DevOps board copies a local board\'s lanes. Create a local board first, then connect it from its Board settings.</p>'}
            </div>
        `, { onClose: () => { this.boardSettingsDispose?.(); this.boardSettingsDispose = null; } });

        const container = document.getElementById('modal-container');
        const editor = container?.querySelector('[data-board-board-editor]');
        if (!editor) return;
        if (board) {
            this.app.bindAction(editor, '[data-open-context]', event => {
                event.preventDefault();
                this.app.navigate('settings', { tab: 'context', boardId: board.id });
            });
            const disposeManager = manager ? mountBoardManager(this.app, editor.querySelector('[data-board-manager-settings]'), board.id,
                { onSaved: () => { void this.managerChip?.refresh(); } }) : () => {};
            const disposeHistory = mountHistory(editor.querySelector('[data-board-history-view]'), board.id);
            const header = container.querySelector('.modal-header');
            header.classList.add('board-settings-header');
            const close = header.querySelector('[data-action="close-modal"]');
            // The boards this dialog has shown: the opened one and any a connection made here moved
            // to. Connecting Jira and then Azure DevOps follows both; a board the user switched to
            // elsewhere is never replaced (VIBE-423).
            const followed = new Set([board.id]);
            const trackers = [['jira', BoardJiraPanel], ['ado', BoardAdoPanel]].map(([provider, Panel]) => {
                const root = editor.querySelector(`[data-${provider}-panel]`);
                const panel = new Panel(this.app, root, board, (action, destination) => {
                    if (!followed.has(this.state.boardId) && this.state.boardId !== destination) return;
                    if (destination && destination !== this.state.boardId) {
                        this.state.boardId = destination;
                        followed.add(destination);
                        this.persistBoardSelection();
                    }
                    // Keep the modal and its other sections' unsaved drafts. Only the tracker panel
                    // follows the connection; General and the Context link still target the opened board.
                    // A moved connection no longer determines the opened board's branding or sync
                    // controls. Refresh that board's status without replacing its settings drafts.
                    // A local board that kept the connection became the tracker board itself
                    // (nothing else used it), so its settings, title and picker logo follow.
                    const tookOver = action === 'test' && destination === board.id && !boardTracker(this.boardById(board.id));
                    if ((action === 'unlink' && destination === board.id) || tookOver
                        || (destination && destination !== board.id)) reloadSync();
                    if (action === 'pull' || action === 'unlink' || tookOver || destination !== board.id) void this.refresh().then(() => {
                        if (editor.isConnected && destination) {
                            const label = root.querySelector(`[data-${provider}-board]`);
                            if (label) label.textContent = this.boardById(destination)?.name || `${trackerLabel(provider)} board`;
                        }
                    });
                });
                // The connection status sits in the dialog header while its panel is visible.
                const heading = root.querySelector(`[data-${provider}-heading]`);
                header.insertBefore(heading, close);
                heading.hidden = true;
                return { provider, panel, heading };
            });
            const navigation = mountBoardSettingsNavigation(editor, (tab, visibleTracker) => {
                for (const { provider, panel, heading } of trackers) {
                    heading.hidden = provider !== visibleTracker;
                    if (provider === visibleTracker) void panel.activate();
                }
                if (tab === 'history') editor.querySelector('[data-board-history-view]').open = true;
            });
            let disposeSync = () => {};
            const reloadSync = () => {
                disposeSync();
                disposeSync = mountBoardSync(this.app, editor.querySelector('[data-board-sync]'), board.id, status => {
                    const title = header.querySelector('.modal-title');
                    const provider = boardTracker(status);
                    if (provider) title.innerHTML = `Board · <span class="d-inline-block">${boardBrandLogo(provider)} ${escapeHtml(board.name)}</span>`;
                    else title.textContent = `Board · ${board.name}`;
                    navigation.followProvider(provider);
                });
            };
            reloadSync();
            this.boardSettingsDispose = () => {
                navigation.dispose();
                disposeSync();
                trackers.forEach(({ panel }) => panel.dispose());
                disposeManager();
                disposeHistory();
            };
        } else if (source) {
            this.mountNewTrackerBoards(editor, container, source);
        }
        editor.querySelector('[data-board-save-board]')?.addEventListener('click', () => this.saveBoard(editor, board));
        editor.querySelector('[data-board-delete-board]')?.addEventListener('click', () => this.deleteBoard(board));
        editor.addEventListener('keydown', event => {
            if (event.key !== 'Enter' || event.target.id !== 'board-board-name') return;
            event.preventDefault();
            this.saveBoard(editor, board);
        });
        editor.querySelector('#board-board-name')?.focus();
    }

    /** The local board a new tracker board copies its lanes from: the open board, else the first local one. */
    trackerSourceBoard() {
        return [this.currentBoard(), ...this.state.boards].find(board => board && !boardTracker(board)) || null;
    }

    // The Create board dialog's Jira and Azure DevOps tabs. Connect saves the connection on the
    // source board with newBoard, so the server always copies that board's lanes into a new
    // dedicated board and moves the connection there (EnsureDedicated…BoardAsync), never turning
    // the source board itself into it; the panel follows. The dialog stays open on the result and
    // the first pull, with the new board selected behind it.
    mountNewTrackerBoards(editor, container, source) {
        const header = container.querySelector('.modal-header');
        header.classList.add('board-settings-header');
        const close = header.querySelector('[data-action="close-modal"]');
        const trackers = [['jira', BoardJiraPanel], ['ado', BoardAdoPanel]].map(([provider, Panel]) => {
            const root = editor.querySelector(`[data-${provider}-panel]`);
            const panel = new Panel(this.app, root, source, (action, destination) => {
                if (!destination || destination === source.id) return;
                this.state.boardId = destination;
                this.persistBoardSelection();
                void this.refresh().then(() => {
                    const created = this.boardById(destination);
                    const title = header.querySelector('.modal-title');
                    if (!editor.isConnected || !created || !title) return;
                    // Unlinking from this dialog leaves the new board local again.
                    const tracker = boardTracker(created);
                    if (tracker) title.innerHTML = `Board · <span class="d-inline-block">${boardBrandLogo(tracker)} ${escapeHtml(created.name)}</span>`;
                    else title.textContent = `Board · ${created.name}`;
                });
            }, { newBoard: true });
            const heading = root.querySelector(`[data-${provider}-heading]`);
            header.insertBefore(heading, close);
            heading.hidden = true;
            return { provider, panel, heading };
        });
        const navigation = mountBoardSettingsNavigation(editor, (tab, visibleTracker) => {
            for (const { provider, panel, heading } of trackers) {
                heading.hidden = provider !== visibleTracker;
                if (provider === visibleTracker) void panel.activate();
            }
        });
        this.boardSettingsDispose = () => {
            navigation.dispose();
            trackers.forEach(({ panel }) => panel.dispose());
        };
    }

    async saveBoard(editor, board) {
        const name = editor.querySelector('#board-board-name')?.value.trim();
        if (!name) {
            this.app.showToast('Board', 'A board needs a name.', 'warning');
            editor.querySelector('#board-board-name')?.focus();
            return;
        }
        // The field shows the effective prefix, so only a change is sent and an untouched default
        // stays a default. An emptied field is sent as '' to return the board to that default.
        const typedPrefix = editor.querySelector('#board-display-prefix')?.value.trim() ?? '';
        const displayPrefix = !board ? typedPrefix || undefined
            : typedPrefix.toUpperCase() === String(board.displayPrefix || '').toUpperCase() ? undefined
            : typedPrefix;
        try {
            if (board) {
                // Unchanged fields are omitted, so this save cannot undo a rename made elsewhere meanwhile.
                await BoardApi.updateBoardAsync(board.id, { name: name === board.name ? undefined : name, displayPrefix });
                this.app.showToast('Board', 'Board saved.', 'success');
            } else {
                const created = await BoardApi.createBoardAsync({ name, displayPrefix });
                // Open the new board straight away: that is what "add" was for.
                this.state.boardId = created.id;
                this.persistBoardSelection();
                this.app.showToast('Board', `Created board ${created.name}.`, 'success');
            }
            this.app.closeModal();
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to save the board.', 'error');
        }
    }

    async deleteBoard(board) {
        if (!board) return;
        if (this.state.boards.length <= 1) {
            this.app.showToast('Board', 'The project needs at least one board.', 'warning');
            return;
        }
        const count = Number(board.cardCount) || 0;
        const confirmed = await confirmDialog({
            title: 'Delete board',
            message: `Delete the ${board.name} board?${count ? ` Its ${count} ${count === 1 ? 'card goes' : 'cards go'} with it.` : ''} This cannot be undone.`,
            confirmLabel: 'Delete',
            danger: true
        });
        if (!confirmed) return;

        try {
            await BoardApi.deleteBoardAsync(board.id);
            if (this.state.boardId === board.id) this.state.boardId = null;
            this.app.closeModal();
            this.app.showToast('Board', 'Board deleted.', 'success');
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to delete the board.', 'error');
        }
    }

    // ============================================
    // Lane editor
    // ============================================

    openLaneEditor(columnId) {
        const column = columnId ? this.columnById(columnId) : null;
        this.state.editingColumnId = column?.id || null;
        this.state.editingColumnColor = column?.color?.toLowerCase() || LANE_COLORS[1];

        this.app.showModal(column ? `Lane · ${column.name}` : 'Create lane', `
            <div class="board-lane-editor" data-board-lane-editor>
                <div class="board-lane-default">
                    <label class="card-editor-switch-row" for="board-lane-default">
                        <span>Newly created cards land here</span>
                        <input type="checkbox" role="switch" class="card-editor-switch" id="board-lane-default"
                            aria-describedby="board-lane-default-help" ${column?.isDefaultForNewCards ? 'checked' : ''}>
                    </label>
                    <p class="board-editor-muted" id="board-lane-default-help">Used when no lane is chosen, even while this lane is collapsed. Save to replace this board's current default.</p>
                </div>

                <label class="board-editor-label" for="board-lane-name">Name</label>
                <input type="text" class="form-control form-control-sm mb-3" id="board-lane-name"
                    placeholder="Lane name" value="${escapeHtml(column?.name || '')}">


                <span class="board-editor-label">Colour</span>
                <div class="board-swatches" data-board-swatches role="group" aria-label="Lane colour">
                    ${LANE_COLORS.map(color => `
                        <button type="button" class="board-swatch${color === this.state.editingColumnColor ? ' is-on' : ''}"
                            data-board-color="${color}" style="background:${color}"
                            aria-label="Lane colour ${color}" aria-pressed="${color === this.state.editingColumnColor}"></button>
                    `).join('')}
                </div>
                <div class="d-flex align-items-center flex-wrap gap-2 mt-3">
                    <label class="board-editor-label mb-0" for="board-lane-color">Custom colour</label>
                    <input type="color" class="form-control form-control-color" id="board-lane-color"
                        value="${escapeHtml(this.state.editingColumnColor)}">
                    <output for="board-lane-color" class="small font-monospace" data-board-color-value>${escapeHtml(this.state.editingColumnColor)}</output>
                </div>

                <div class="board-editor-actions mt-4">
                    ${column ? `<button type="button" class="btn btn-sm btn-outline-danger" data-board-delete-lane>
                        <i class="fa-solid fa-trash" aria-hidden="true"></i> Delete lane
                    </button>` : '<span></span>'}
                    <button type="button" class="btn btn-sm btn-outline-primary" data-board-save-lane>${column ? 'Save lane' : 'Create lane'}</button>
                </div>
                ${column ? laneAutomationSection() : '<p class="board-editor-muted mt-3">Save the lane to configure an Automation.</p>'}
            </div>
        `, { beforeClose: () => this.boardSettingsDispose?.beforeClose?.(() => this.app.closeModal()),
            onClose: () => { this.state.editingColumnId = null; this.boardSettingsDispose?.(); this.boardSettingsDispose = null; } });

        const container = document.getElementById('modal-container');
        const editor = container?.querySelector('[data-board-lane-editor]');
        if (!editor) return;
        editor._boardDefaultLaneBaseline = column?.isDefaultForNewCards === true;
        // The run order saves on each change; Save lane covers the name, colour and default destination.
        if (column) this.boardSettingsDispose = mountLaneAutomation(this.app, editor.querySelector('[data-lane-automation]'), column.id,
            settings => this.laneAgents.updateColumnCount(column.id, settings));

        const colorInput = editor.querySelector('#board-lane-color');
        const selectColor = color => {
            this.state.editingColumnColor = color;
            colorInput.value = color;
            editor.querySelector('[data-board-color-value]').textContent = color;
            editor.querySelectorAll('[data-board-color]').forEach(button => {
                const on = button.dataset.boardColor === color;
                button.classList.toggle('is-on', on);
                button.setAttribute('aria-pressed', String(on));
            });
        };
        colorInput.addEventListener('input', () => selectColor(colorInput.value));
        colorInput.addEventListener('change', () => selectColor(colorInput.value));
        editor.querySelector('[data-board-swatches]')?.addEventListener('click', event => {
            const swatch = event.target.closest('[data-board-color]');
            if (swatch) selectColor(swatch.dataset.boardColor);
        });

        editor.querySelector('[data-board-save-lane]')?.addEventListener('click', () => this.saveLane(editor));
        editor.querySelector('[data-board-delete-lane]')?.addEventListener('click', () => this.deleteCurrentLane());
        editor.querySelector('#board-lane-name')?.focus();
    }

    async saveLane(editor) {
        const name = editor.querySelector('#board-lane-name')?.value.trim();
        if (!name) {
            this.app.showToast('Board', 'A lane needs a name.', 'warning');
            editor.querySelector('#board-lane-name')?.focus();
            return false;
        }
        const color = this.state.editingColumnColor;
        const isDefaultForNewCards = editor.querySelector('#board-lane-default')?.checked === true;
        const wasDefault = editor._boardDefaultLaneBaseline === true;
        const changes = { name, color };
        if (isDefaultForNewCards !== wasDefault) changes.isDefaultForNewCards = isDefaultForNewCards;

        try {
            if (this.state.editingColumnId) {
                await BoardApi.updateBoardColumnAsync(this.state.editingColumnId, changes);
                this.app.showToast('Board', 'Lane saved.', 'success');
            } else {
                await BoardApi.createBoardColumnAsync({ ...changes, boardId: this.state.boardId });
                this.app.showToast('Board', 'Lane added.', 'success');
            }
            editor._boardDefaultLaneBaseline = isDefaultForNewCards;
            this.app.closeModal();
            await this.refresh();
            return true;
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to save the lane.', 'error');
            return false;
        }
    }

    async deleteCurrentLane() {
        if (!this.state.editingColumnId) return;
        const column = this.columnById(this.state.editingColumnId);
        const count = this.state.cards.filter(card => card.columnId === this.state.editingColumnId).length;
        const suffix = count
            ? ` ${count} ${count === 1 ? 'card moves' : 'cards move'} to the first remaining lane.`
            : '';
        const confirmed = await confirmDialog({
            title: 'Delete lane',
            message: `Delete the ${column?.name || 'selected'} lane?${suffix}`,
            confirmLabel: 'Delete',
            danger: true
        });
        if (!confirmed) return;

        try {
            await BoardApi.deleteBoardColumnAsync(this.state.editingColumnId);
            this.app.closeModal();
            this.app.showToast('Board', 'Lane deleted.', 'success');
            await this.refresh();
        } catch (error) {
            this.app.showToast('Board', error?.message || 'Failed to delete the lane.', 'error');
        }
    }
}

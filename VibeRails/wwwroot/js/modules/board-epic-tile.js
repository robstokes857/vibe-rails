import { cssHexColor, escapeHtml } from './utils.js';
import { cardDisplayId } from './board-card-label.js';
import { epicRows } from './board-epics.js';

// What an epic card adds to the lanes (VIBE-443): the list on its own tile, and one line on every card it lists.

/** The type chip of an epic card. Its stored type stays an ordinary one, because the hosted Board accepts five. */
export const EPIC_CHIP = '<span class="board-type-chip" data-type="epic" title="Epic card"><i class="fa-solid fa-layer-group" aria-hidden="true"></i> Epic</span>';

/**
 * The Board's epics, and which epic each card is in. The server sends every epic with its cards;
 * the cards loaded in the lanes are newer (their agents are polled), so they win.
 */
export function indexEpics(epics, cards, columns) {
    const lanes = new Map(columns.map(column => [column.id, column]));
    const loaded = new Map(cards.map(card => [card.id, card]));
    const current = card => {
        const tile = card && loaded.get(card.id);
        if (!tile) return card;
        const lane = lanes.get(tile.columnId);
        return { ...card, title: tile.title, columnId: tile.columnId, blocked: Boolean(tile.blocked), flagged: Boolean(tile.flagged),
            assignee: tile.assignee, desktopAppName: tile.desktopAppName,
            laneName: lane?.name ?? card.laneName, laneColor: lane?.color ?? card.laneColor,
            live: Boolean(tile.activeTabId || tile.hasActiveDesktopAgent), inDesktopApp: Boolean(tile.hasActiveDesktopAgent && !tile.activeTabId) };
    };
    const byEpic = new Map(), byMember = new Map();
    for (const epic of epics || []) {
        const rows = epicRows(epic.items.map(item => ({ ...item, card: current(item.card) })));
        const entry = { card: current(epic.card), rows };
        byEpic.set(epic.card.id, entry);
        for (const row of rows) if (row.card && !byMember.has(row.card.id)) byMember.set(row.card.id, { epic: entry, row });
    }
    return { byEpic, byMember };
}

export const rowTitle = row => row.card?.title || row.label || row.key;
/** The row's look: waiting for an earlier card, an agent on it, or its lane's state. */
export const rowState = row => row.card?.live ? 'live' : row.waitsFor ? 'waiting' : row.state;

/** The lane a listed card is in, with its board's name when that is another board. */
export function rowPlace(row, boardId) {
    if (!row.card) return 'Not found';
    return row.card.boardId === boardId ? row.card.laneName : `${row.card.boardName} · ${row.card.laneName}`;
}

/** A lane's name in the lane's own color. */
export function laneTagHtml(card) {
    const color = cssHexColor(card.laneColor);
    return `<span class="board-lane-tag"${color ? ` style="--lane-color:${color}"` : ''}>${escapeHtml(card.laneName)}</span>`;
}

/** rowPlace with the lane as its tag. */
export function rowPlaceHtml(row, boardId) {
    if (!row.card) return rowPlace(row, boardId);
    return `${row.card.boardId === boardId ? '' : `<span class="board-epic-board">${escapeHtml(row.card.boardName)} ·</span> `}${laneTagHtml(row.card)}`;
}

export const epicCardCount = rows => `${rows.length} ${rows.length === 1 ? 'card' : 'cards'}`;

/** One lane color per row, even when the tile folds rows or a card can't be found. */
export function laneBarHtml(rows, boardId) {
    const segments = rows.map(row => {
        const id = row.card ? cardDisplayId(row.card) : row.key;
        const title = escapeHtml(`${id} · ${rowPlace(row, boardId)}`);
        const color = cssHexColor(row.card?.laneColor) || 'var(--color-border)';
        return `<i title="${title}" style="--lane-color:${color}"></i>`;
    });
    return `<span class="board-epic-bar" role="img" aria-label="${epicCardCount(rows)}">${segments.join('')}</span>`;
}

export const dotHtml = row => `<span class="board-epic-dot" style="--dot:${row.card ? cssHexColor(row.card.laneColor) : 'transparent'}" aria-hidden="true"></span>`;

function tileRowHtml(row, boardId) {
    const place = rowPlace(row, boardId);
    const waiting = rowState(row) === 'waiting';
    const tip = `${row.card ? cardDisplayId(row.card) : row.key}: ${rowTitle(row)}, ${place}${waiting ? `. Waits for ${cardDisplayId(row.waitsFor.card)}` : ''}`;
    return `<li class="board-epic-item" data-state="${rowState(row)}">
        <button type="button" data-epic-open="${escapeHtml(row.card?.id || '')}" title="${escapeHtml(tip)}" aria-label="${escapeHtml(tip)}" ${row.card ? '' : 'disabled'}>
            <span class="board-epic-mark">${row.number ?? '•'}</span>${dotHtml(row)}
            <span class="board-epic-text">${escapeHtml(rowTitle(row))}</span>
            <span class="board-epic-where">${waiting ? `after ${row.waitsFor.number}` : rowPlaceHtml(row, boardId)}</span>
        </button></li>`;
}

// A long epic stays a tile: its finished cards fold into one line, then eight open ones and a count.
const MAX_ROWS = 8;

/** The list on an epic's tile, in place of the description excerpt. */
export function epicTileHtml({ card, rows }) {
    const folded = rows.length > MAX_ROWS;
    const open = folded ? rows.filter(row => row.state !== 'done') : rows;
    const done = rows.length - open.length, more = Math.max(0, open.length - MAX_ROWS);
    return `<div class="board-epic-summary" data-epic-summary="${escapeHtml(card.id)}">
        ${laneBarHtml(rows, card.boardId)}
        <ul class="board-epic-items">${done ? `<li class="board-epic-rest"><i class="fa-solid fa-check" aria-hidden="true"></i> ${done} done</li>` : ''}${
        open.slice(0, MAX_ROWS).map(row => tileRowHtml(row, card.boardId)).join('')}${more ? `<li class="board-epic-rest">+${more} more</li>` : ''}</ul></div>`;
}

/** The one line a listed card's tile gets: its epic, and the card it waits for. */
export function epicMemberHtml({ epic, row }) {
    const waits = rowState(row) === 'waiting' ? cardDisplayId(row.waitsFor.card) : '';
    return `<div class="board-epic-member" title="${escapeHtml(`Epic: ${epic.card.title}${waits ? `. Waits for ${waits}` : ''}`)}">
        <i class="fa-solid fa-layer-group" aria-hidden="true"></i><span class="visually-hidden">Epic:</span>
        <span class="board-epic-member-name">${escapeHtml(epic.card.title)}</span>${waits ? `<span class="board-epic-wait">after ${escapeHtml(waits)}</span>` : ''}</div>`;
}

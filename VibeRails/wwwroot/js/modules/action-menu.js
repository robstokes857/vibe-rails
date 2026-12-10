// A button-triggered action menu (DESIGN_SYSTEM.md, Dropdowns and action menus): a popover of ordinary
// buttons, not an ARIA menu. Escape, or a click or focus outside, closes it; Escape returns focus to the
// trigger and never reaches the dialog underneath. The panel renders in the top layer, so a clipping or
// scrolling ancestor such as the card editor never cuts it off. Styled by `.vb-menu` in style.css.
const DOTS = '<svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false"><circle cx="5" cy="12" r="1"/><circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/></svg>';
const GAP = 6, EDGE = 8;
let nextId = 0, open = null, listening = false;

function close(returnFocus) {
    if (!open) return;
    const { toggle, panel } = open;
    open = null;
    if (panel.matches?.(':popover-open')) panel.hidePopover();
    toggle.setAttribute('aria-expanded', 'false');
    if (returnFocus && toggle.isConnected) toggle.focus({ preventScroll: true });
}

/**
 * Where a panel of `box` size goes against its trigger's `anchor` rectangle in a `view`-sized window:
 * under the trigger, or above it when only that side has room. A panel taller than both takes the
 * roomier side with `maxHeight` set, so it scrolls instead of running past the window's edge.
 * `align: 'start'` opens from the trigger's left edge; the default hugs its right edge.
 */
export function menuPlacement(anchor, box, view, align = 'end') {
    const below = view.height - EDGE - anchor.bottom - GAP, above = anchor.top - GAP - EDGE;
    const under = box.height <= below || (box.height > above && below >= above);
    const maxHeight = box.height > Math.max(below, above) ? Math.max(under ? below : above, 0) : null;
    const height = maxHeight ?? box.height;
    const left = align === 'start' ? anchor.left : anchor.right - box.width;
    return {
        top: under ? anchor.bottom + GAP : anchor.top - GAP - height,
        left: Math.max(EDGE, Math.min(left, view.width - box.width - EDGE)),
        maxHeight
    };
}

function place({ toggle, panel, align }) {
    // Measuring lifts the height cap for a moment, which scrolls a capped panel back to its first row.
    const scrolled = panel.scrollTop;
    panel.style.maxHeight = '';
    const spot = menuPlacement(toggle.getBoundingClientRect(), panel.getBoundingClientRect(),
        { width: window.innerWidth, height: window.innerHeight }, align);
    if (spot.maxHeight !== null) panel.style.maxHeight = `${spot.maxHeight}px`;
    panel.style.top = `${spot.top}px`;
    panel.style.left = `${spot.left}px`;
    panel.scrollTop = scrolled;
}

// The panel's own scrolling moves nothing it is placed against. Placing it again on each of those
// events kept a panel taller than the window at its first row (VIBE-409 review).
const scrolledBehind = event => open && !open.panel.contains(event.target);

function show(menu) {
    close(false);
    listen();
    open = menu;
    menu.panel.showPopover();
    menu.toggle.setAttribute('aria-expanded', 'true');
    // A menu opens at its first row, which takes the focus, wherever it was scrolled when it closed.
    menu.panel.scrollTop = 0;
    place(menu);
    menu.panel.querySelector('button:not([hidden], :disabled)')?.focus({ preventScroll: true });
}

const outside = event => open && !open.root.contains(event.target);

// Capture phase: the app's own Escape handler closes the open dialog unless the key was already taken.
function onKeydown(event) {
    if (event.key !== 'Escape' || !open) return;
    event.preventDefault();
    event.stopPropagation();
    close(true);
}

function listen() {
    if (listening) return;
    listening = true;
    document.addEventListener('click', event => { if (outside(event)) close(false); });
    document.addEventListener('focusin', event => { if (outside(event)) close(false); });
    document.addEventListener('keydown', onKeydown, true);
    // The panel is fixed to the window, so it follows its trigger while anything scrolls or resizes.
    window.addEventListener('resize', () => { if (open) place(open); });
    window.addEventListener('scroll', event => { if (scrolledBehind(event)) place(open); }, { capture: true, passive: true });
    window.addEventListener('pagehide', () => close(false));
}

/**
 * Builds a menu named `label`. Place `root` in the page and append ordinary buttons to `panel`. A caller
 * may replace the trigger's dots and label (the description's Variables button does). `dispose()` closes
 * the menu when its owner goes away. Returns null without popover support, so the caller can keep its
 * actions in the page.
 */
export function actionMenu(label, { align = 'end' } = {}) {
    if (typeof HTMLElement === 'undefined' || !('popover' in HTMLElement.prototype)) return null;
    const root = document.createElement('div');
    root.className = 'vb-menu';
    const panel = document.createElement('div');
    panel.className = 'vb-menu-panel';
    panel.id = `vb-menu-${++nextId}`;
    panel.popover = 'manual';
    panel.setAttribute('role', 'group');
    panel.setAttribute('aria-label', label);
    const toggle = document.createElement('button');
    toggle.type = 'button';
    toggle.className = 'vb-menu-toggle';
    toggle.setAttribute('aria-label', label);
    toggle.setAttribute('aria-expanded', 'false');
    toggle.setAttribute('aria-controls', panel.id);
    toggle.innerHTML = DOTS;
    const menu = { root, toggle, panel, align, dispose: () => { if (open === menu) close(false); } };
    toggle.addEventListener('click', () => { if (open === menu) close(false); else show(menu); });
    // Close before the chosen action runs, so a confirmation or a field it focuses takes focus from the trigger.
    panel.addEventListener('click', event => { if (open === menu && event.target.closest('button')) close(true); }, true);
    root.append(toggle, panel);
    return menu;
}

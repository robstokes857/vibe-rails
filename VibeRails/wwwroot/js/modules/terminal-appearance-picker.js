// The Theme and Cursor controls in Terminal settings: markup, events and what is shown as chosen.
// What a choice means is in terminal-appearance.js; terminal-settings.js saves it and restyles the tabs.
//
// Every choice is a native radio, so arrow keys walk the themes and restyle the open terminal as they go.
// While this panel has the focus xterm.js draws its cursor as an outline, whatever the shape, which is
// why the cursor controls carry their own preview.

import {
    CURSOR_COLORS,
    CURSOR_SHAPES,
    letterColorFor,
    resolveTerminalTheme,
    themeFor
} from './terminal-appearance.js';
import { escapeHtml } from './utils.js';

const RIBBON = Object.freeze(['red', 'yellow', 'green', 'cyan', 'blue', 'magenta']);
const DEFAULT_THEME_NAME = 'Default';
const CUSTOM_SWATCH = 'custom';

export function renderThemePickerHtml() {
    return `
        <fieldset class="vb-theme-picker">
            <legend class="visually-hidden">Terminal theme</legend>
            <div class="vb-theme-grid" data-theme-grid="vibe"></div>
            <details class="vb-theme-classics" data-theme-classics>
                <summary>Classics</summary>
                <div class="vb-theme-grid" data-theme-grid="classic"></div>
            </details>
        </fieldset>
        <p class="vb-appearance-note" data-light-theme-note role="status" hidden>Your CLI has its own colors. Run /theme in it to match.</p>`;
}

function shapeHtml({ value, label }) {
    return `
        <label class="vb-cursor-shape">
            <input type="radio" name="vb-terminal-cursor-shape" value="${value}">
            <span class="vb-cursor-shape-face"><span class="vb-cursor-cell" data-cursor-shape="${value}" aria-hidden="true">a</span>${label}</span>
        </label>`;
}

// `data-idle-icon` is what a swatch shows while it is not the chosen one; the chosen one shows a check.
function swatchFaceHtml(swatch, idleIcon = '') {
    return `<span class="vb-cursor-swatch-face" data-cursor-swatch="${swatch}" data-idle-icon="${idleIcon}"><i aria-hidden="true"></i></span>`;
}

function swatchHtml({ value, label, idleIcon }) {
    return `
        <label class="vb-cursor-swatch" title="${label}">
            <input type="radio" name="vb-terminal-cursor-color" value="${value}">
            ${swatchFaceHtml(value, idleIcon)}
            <span class="visually-hidden">${label}</span>
        </label>`;
}

export function renderCursorPickerHtml() {
    return `
        <div class="vb-cursor-preview" data-cursor-preview aria-hidden="true">❯ npm run <span class="vb-cursor-cell" data-cursor-preview-cell>d</span>ev</div>
        <fieldset class="vb-cursor-shapes">
            <legend>Shape</legend>
            <div class="vb-cursor-shape-row">${CURSOR_SHAPES.map(shapeHtml).join('')}</div>
        </fieldset>
        <fieldset class="vb-cursor-colors">
            <legend>Color</legend>
            <div class="vb-cursor-swatch-row">
                ${[{ value: '', label: 'Match the theme', idleIcon: 'fa-palette' }, ...CURSOR_COLORS].map(swatchHtml).join('')}
                <label class="vb-cursor-swatch" title="Custom color">
                    <input type="color" data-cursor-custom aria-label="Custom cursor color">
                    ${swatchFaceHtml(CUSTOM_SWATCH, 'fa-plus')}
                </label>
            </div>
        </fieldset>
        <p class="vb-appearance-note">Programs can still change or hide it.</p>`;
}

function themeCardHtml(key, name, tone) {
    return `
        <label class="vb-theme-card" data-theme="${escapeHtml(key)}">
            <input type="radio" name="vb-terminal-theme" value="${escapeHtml(key)}" aria-label="${escapeHtml(name)}${tone === 'light' ? ', light' : ''}">
            <span class="vb-theme-card-face">
                <span class="vb-theme-card-name">${escapeHtml(name)}</span>
                <span class="vb-theme-card-sample" aria-hidden="true"><span class="vb-theme-card-prompt">❯</span> npm test<span class="vb-theme-card-cursor"></span></span>
                <span class="vb-theme-card-ribbon" aria-hidden="true">${RIBBON.map(hue => `<span data-hue="${hue}"></span>`).join('')}</span>
            </span>
            <i class="fa-solid fa-check vb-theme-card-check" aria-hidden="true"></i>
        </label>`;
}

function paintThemeCard(card, colors) {
    for (const [property, color] of [['bg', 'background'], ['fg', 'foreground'], ['prompt', 'magenta'], ['cursor', 'cursor']]) {
        card.style.setProperty(`--card-${property}`, colors[color]);
    }
    for (const stripe of card.querySelectorAll('[data-hue]')) {
        stripe.style.backgroundColor = colors[stripe.dataset.hue];
    }
}

export class TerminalAppearancePicker {
    /** `onChange(field, value)` gets one choice: 'theme' (a key), 'cursorColor' (#rrggbb) or 'cursorShape'; '' is the default. */
    constructor(container, onChange) {
        this._container = container;
        this._onChange = onChange;
        this._colors = null;
    }

    mount(appearance) {
        this._renderThemes('vibe', [['', { name: DEFAULT_THEME_NAME, tone: 'dark' }], ...this._family('vibe')]);
        this._renderThemes('classic', this._family('classic'));
        this._find('[data-theme-classics]')?.toggleAttribute('open', themeFor(appearance.theme)?.family === 'classic');
        this._bind();
        this.update(appearance);
    }

    update(appearance) {
        const colors = resolveTerminalTheme(appearance);
        this._colors = colors;
        this._check('vb-terminal-theme', appearance.theme);
        this._check('vb-terminal-cursor-shape', appearance.cursorShape);
        this._check('vb-terminal-cursor-color', appearance.cursorColor);
        this._setText('#terminal-settings-theme-active', themeFor(appearance.theme)?.name || DEFAULT_THEME_NAME);
        this._setText('#terminal-settings-cursor-active', CURSOR_SHAPES.find(shape => shape.value === appearance.cursorShape)?.label);
        const note = this._find('[data-light-theme-note]');
        if (note) note.hidden = themeFor(appearance.theme)?.tone !== 'light';
        this._paintSwatches(appearance);
        this._paintPreview(colors, appearance.cursorShape);
    }

    _family(family) {
        return Object.entries(window.CXL_THEMES || {}).filter(([, theme]) => theme.family === family);
    }

    _renderThemes(family, entries) {
        const grid = this._find(`[data-theme-grid="${family}"]`);
        if (!grid) return;
        grid.innerHTML = entries.map(([key, theme]) => themeCardHtml(key, theme.name, theme.tone)).join('');
        for (const card of grid.querySelectorAll('[data-theme]')) {
            paintThemeCard(card, resolveTerminalTheme({ theme: card.dataset.theme, cursorColor: '' }));
        }
    }

    _bind() {
        for (const [name, field] of [['vb-terminal-theme', 'theme'], ['vb-terminal-cursor-shape', 'cursorShape'], ['vb-terminal-cursor-color', 'cursorColor']]) {
            for (const input of this._radios(name)) {
                input.addEventListener('change', () => this._onChange(field, input.value));
            }
        }
        const custom = this._find('[data-cursor-custom]');
        // `input` fires for every step of a drag in the color dialog: only this preview follows it.
        custom?.addEventListener('input', () => this._previewCustom(custom.value));
        custom?.addEventListener('change', () => this._onChange('cursorColor', custom.value.toLowerCase()));
    }

    _previewCustom(color) {
        const colors = { ...this._colors, cursor: color, cursorAccent: letterColorFor(color, this._colors) };
        this._paintPreview(colors, this._find('[data-cursor-preview-cell]')?.dataset.cursorShape);
    }

    _paintSwatches({ theme, cursorColor }) {
        const own = resolveTerminalTheme({ theme, cursorColor: '' });
        const listed = ['', ...CURSOR_COLORS.map(color => color.value)];
        const chosen = listed.includes(cursorColor) ? cursorColor : CUSTOM_SWATCH;
        for (const face of this._container.querySelectorAll('[data-cursor-swatch]')) {
            const swatch = face.dataset.cursorSwatch;
            const active = swatch === chosen;
            const color = swatch === CUSTOM_SWATCH ? (active ? cursorColor : '') : swatch || own.cursor;
            const icon = active ? 'fa-check' : face.dataset.idleIcon;
            face.toggleAttribute('data-active', active);
            face.style.backgroundColor = color;
            face.style.color = color && letterColorFor(color, own);
            face.firstElementChild.className = icon && `fa-solid ${icon}`;
        }
        const custom = this._find('[data-cursor-custom]');
        if (custom) custom.value = cursorColor || own.cursor;
    }

    _paintPreview(colors, shape) {
        const preview = this._find('[data-cursor-preview]');
        const cell = this._find('[data-cursor-preview-cell]');
        if (!preview || !cell) return;
        preview.style.backgroundColor = colors.background;
        preview.style.color = colors.foreground;
        cell.dataset.cursorShape = shape;
        cell.style.setProperty('--cursor-color', colors.cursor);
        cell.style.setProperty('--cursor-letter', colors.cursorAccent);
    }

    _check(name, value) {
        for (const input of this._radios(name)) input.checked = input.value === value;
    }

    _radios(name) {
        return this._container.querySelectorAll(`input[name="${name}"]`);
    }

    _setText(selector, text) {
        const element = this._find(selector);
        if (element) element.textContent = text || '';
    }

    _find(selector) {
        return this._container.querySelector(selector);
    }
}

export function getLlmName(llmEnum) {
    const names = {
        0: 'Unknown',
        1: 'Codex',
        2: 'Claude',
        3: 'Antigravity',
        4: 'Copilot',
        6: 'OpenCode',
        7: 'GLM 5.2',
        8: 'Grok',
        9: 'GLM 5.3',
        10: 'DeepSeek V4 Pro',
        11: 'Kimi K3',
        12: 'GLM 5.4'
    };
    return names[llmEnum] || 'Unknown';
}

export function getProjectNameFromPath(path) {
    if (!path) return 'Unknown Project';
    // Handle both Windows and Unix paths
    const parts = path.replace(/\\/g, '/').split('/').filter(p => p);
    return parts[parts.length - 1] || 'Unknown Project';
}

export function formatDuration(totalSeconds) {
    if (totalSeconds < 60) return `${totalSeconds}s`;
    const hours = Math.floor(totalSeconds / 3600);
    const minutes = Math.floor((totalSeconds % 3600) / 60);
    if (hours > 0) return minutes > 0 ? `${hours}h ${minutes}m` : `${hours}h`;
    return `${minutes}m`;
}

export function formatRelativeTime(dateString) {
    if (!dateString) return '';
    const date = new Date(dateString);
    const now = new Date();
    const diffMs = now - date;
    const diffMins = Math.floor(diffMs / 60000);
    const diffHours = Math.floor(diffMs / 3600000);
    const diffDays = Math.floor(diffMs / 86400000);

    if (diffMins < 1) return 'Just now';
    if (diffMins < 60) return `${diffMins} minute${diffMins !== 1 ? 's' : ''} ago`;
    if (diffHours < 24) return `${diffHours} hour${diffHours !== 1 ? 's' : ''} ago`;
    if (diffDays < 7) return `${diffDays} day${diffDays !== 1 ? 's' : ''} ago`;
    return date.toLocaleDateString();
}

export function canonicalLlmCli(cli) {
    const value = (cli || '').toString().trim().toLowerCase();
    return value === 'grok-4.6' ? 'grok' : value;
}

// Saved picker keys from when Grok's wire name was grok-4.6. Other keys keep their
// spelling; only that retired CLI id is rewritten.
export function canonicalLlmSelection(selection) {
    const value = (selection || '').toString().trim();
    if (!value) return '';
    const lower = value.toLowerCase();
    if (lower.startsWith('base:')) return `base:${canonicalLlmCli(value.slice(5))}`;
    if (lower.startsWith('env:')) {
        const parts = value.split(':');
        if (parts.length >= 3) return `env:${parts[1]}:${canonicalLlmCli(parts.slice(2).join(':'))}`;
    }
    if (lower === 'grok-4.6') return 'grok';
    return value;
}

export function getCliBrand(cli) {
    const key = canonicalLlmCli(cli);
    const isLightSurface = typeof document !== 'undefined'
        && (document.body?.classList.contains('vscode-light')
            || document.body?.classList.contains('vscode-high-contrast-light'));

    // Helper to get asset path (works in both browser and VS Code webview)
    const getAssetPath = (relativePath) => {
        if (window.__viberails_ASSETS_BASE__) {
            return `${window.__viberails_ASSETS_BASE__}/${relativePath}`;
        }
        return relativePath;
    };

    const brands = {
        codex: {
            label: 'Codex',
            logo: getAssetPath('assets/img/openai.svg'),
            className: 'badge-cli-codex',
            accentColor: '#70a597',
            logoFilter: 'brightness(0) invert(1)'
        },
        chatgpt: {
            label: 'ChatGPT',
            logo: getAssetPath('assets/img/openai.svg'),
            className: 'badge-cli-codex',
            accentColor: '#70a597',
            logoFilter: 'brightness(0) invert(1)'
        },
        openai: {
            label: 'OpenAI',
            logo: getAssetPath('assets/img/openai.svg'),
            className: 'badge-cli-codex',
            accentColor: '#70a597',
            logoFilter: 'brightness(0) invert(1)'
        },
        claude: {
            label: 'Claude',
            logo: getAssetPath('assets/img/claude-color.svg'),
            className: 'badge-cli-claude',
            accentColor: '#c47055'
        },
        antigravity: {
            label: 'Antigravity',
            logo: getAssetPath('assets/img/agy.png'),
            className: 'badge-cli-antigravity',
            accentColor: '#4d9de0'
        },
        copilot: {
            label: 'Copilot',
            logo: getAssetPath('assets/img/copilot.svg'),
            className: 'badge-cli-copilot',
            accentColor: '#ab7df8'
        },
        opencode: {
            label: 'OpenCode',
            logo: getAssetPath('assets/img/opencode.svg'),
            className: 'badge-cli-opencode',
            // Warm silver drawn from the OpenCode logo (#F1ECEC off-white /
            // #4B4646 dark — the brand is monochrome). The previous amber
            // (#e0a530) read as an ugly yellow on the tab strip and collided
            // with the WAITING state's fixed yellow #f9e2af.
            accentColor: '#c9c6c6'
        },
        'glm-5.2': {
            label: 'GLM 5.2',
            logo: getAssetPath('assets/img/z-ai.svg'),
            className: 'badge-cli-glm',
            // Brand blue pulled from the z-ai.svg logo (#1F63EC appears
            // throughout the SVG's style block).
            accentColor: '#1F63EC'
        },
        'glm-5.3': {
            label: 'GLM 5.3',
            logo: getAssetPath('assets/img/z-ai.svg'),
            className: 'badge-cli-glm',
            accentColor: '#1F63EC'
        },
        'glm-5.4': {
            label: 'GLM 5.4',
            logo: getAssetPath('assets/img/z-ai.svg'),
            className: 'badge-cli-glm',
            accentColor: '#1F63EC'
        },
        'deepseek-v4-pro': {
            label: 'DeepSeek V4 Pro',
            logo: getAssetPath('assets/img/deepseek-color.png'),
            className: 'badge-cli-deepseek',
            // Brand blue drawn from deepseek-color.png.
            accentColor: '#4D6BFE'
        },
        'kimi-k3': {
            label: 'Kimi K3',
            // Kimi supplies monochrome marks for both surfaces. VS Code applies these body
            // classes before the dashboard renders, so every shared brand-logo renderer gets
            // the contrasting asset without needing surface-specific markup.
            logo: getAssetPath(`assets/img/${isLightSurface ? 'kimi_dark' : 'kimi'}.png`),
            className: 'badge-cli-kimi',
            accentColor: isLightSurface ? '#000000' : '#ffffff'
        },
        grok: {
            label: 'Grok',
            logo: getAssetPath('assets/img/grok.svg'),
            className: 'badge-cli-grok',
            // Cool off-white so the mark reads on the dark tab strip without
            // colliding with OpenCode's warmer silver.
            accentColor: '#e8e8e8'
        },
        viberails: {
            label: 'VibeRails',
            logo: getAssetPath('assets/img/logo.png'),
            accentColor: 'var(--color-accent)'
        },
        shell: {
            label: 'Terminal',
            logo: getAssetPath('assets/img/terminal.svg'),
            className: 'badge-cli-shell',
            accentColor: '#3fb950',
            logoFilter: 'brightness(0) invert(1)'
        }
    };

    return brands[key] || { label: cli || 'Unknown', logo: '', className: '', accentColor: null };
}

export const BASE_LLM_CHOICES = Object.freeze([
    { cli: 'claude', label: 'Claude' },
    { cli: 'codex', label: 'Codex' },
    { cli: 'glm-5.2', label: 'GLM 5.2' },
    { cli: 'glm-5.3', label: 'GLM 5.3' },
    { cli: 'glm-5.4', label: 'GLM 5.4' },
    { cli: 'deepseek-v4-pro', label: 'DeepSeek V4 Pro' },
    { cli: 'kimi-k3', label: 'Kimi K3' },
    { cli: 'grok', label: 'Grok' },
    { cli: 'opencode', label: 'OpenCode' },
    { cli: 'copilot', label: 'Copilot' },
    { cli: 'antigravity', label: 'Antigravity' }
]);

// Plain shell — a no-agent terminal. Kept out of BASE_LLM_CHOICES so it only surfaces
// where explicitly opted in (the in-app terminal tab picker), not in multi-run /
// chat-history / sandbox pickers where a bare shell has no meaning.
export const SHELL_LLM_CHOICE = Object.freeze({ cli: 'shell', label: 'Terminal' });

function normalizeCliValue(value) {
    return (value || '').toString().trim().toLowerCase();
}

function formatCliDisplayName(cli) {
    if (!cli) return '';
    return cli.charAt(0).toUpperCase() + cli.slice(1);
}

export function buildLlmSelectionValue(cli, environmentId = null) {
    const normalizedCli = normalizeCliValue(cli);
    if (!normalizedCli) return '';

    const normalizedEnvironmentId = Number.parseInt(environmentId, 10);
    if (Number.isFinite(normalizedEnvironmentId)) {
        return `env:${normalizedEnvironmentId}:${normalizedCli}`;
    }

    return `base:${normalizedCli}`;
}

export function buildLlmSelectionOptions(environments = [], options = {}) {
    const {
        includeGroups = true,
        includeDefaultSuffix = true,
        includeShell = false,
        includeBase = true,
        includeHidden = false,
        // A saved setup with a starting message is an Agent. Lists that only want
        // settings-only Quick Launches (chat history's "Send to…", whose summary would
        // override the message anyway) pass false.
        includeAgents = true
    } = options;

    const items = [];

    (Array.isArray(environments) ? environments : []).forEach((environment) => {
        const cli = normalizeCliValue(environment?.cli);
        const environmentId = Number.parseInt(environment?.id, 10);
        if (!cli || !Number.isFinite(environmentId)) {
            return;
        }

        // Automation Workers stay out of these selects; the server-resolved picker
        // catalog excludes them too, so the two never disagree.
        if (environment?.automationWorker) {
            return;
        }

        // Hidden environments are kept out of the dropdowns to keep them tractable. A
        // currently-selected hidden env is preserved separately by populateLlmSelectionSelect
        // so an existing reference (e.g. an Automation) is never silently dropped.
        if (!includeHidden && environment?.hidden) {
            return;
        }

        const isAgent = String(environment?.customPrompt ?? '').trim() !== '';
        if (isAgent && !includeAgents) {
            return;
        }

        const environmentName = (environment?.name || '').toString().trim();
        const displayName = environmentName || `Env ${environmentId}`;
        items.push({
            group: includeGroups ? (isAgent ? 'Agents' : 'Quick Launches') : null,
            value: buildLlmSelectionValue(cli, environmentId),
            label: `${displayName} (${cli})`,
            cli,
            environmentId,
            environmentName: environmentName || null,
            kind: 'environment'
        });
    });

    if (includeBase) {
        BASE_LLM_CHOICES.forEach((baseCli) => {
            items.push({
                group: includeGroups ? 'Built-in CLIs' : null,
                value: buildLlmSelectionValue(baseCli.cli),
                label: includeDefaultSuffix ? `${baseCli.label} (default)` : baseCli.label,
                cli: baseCli.cli,
                environmentId: null,
                environmentName: null,
                kind: 'base'
            });
        });
    }

    if (includeShell) {
        items.push({
            group: includeGroups ? 'Built-in CLIs' : null,
            value: buildLlmSelectionValue(SHELL_LLM_CHOICE.cli),
            label: SHELL_LLM_CHOICE.label,
            cli: SHELL_LLM_CHOICE.cli,
            environmentId: null,
            environmentName: null,
            kind: 'base'
        });
    }

    return items;
}

export function groupLlmSelectionOptions(optionItems = []) {
    const groups = [];
    const groupMap = new Map();

    optionItems.forEach((item) => {
        const groupName = item?.group || '';
        if (!groupMap.has(groupName)) {
            const group = {
                label: groupName,
                options: []
            };
            groupMap.set(groupName, group);
            groups.push(group);
        }

        groupMap.get(groupName).options.push(item);
    });

    return groups;
}

export function buildLlmSelectionOptionsMarkup(optionItems = [], options = {}) {
    const {
        placeholder = 'Select LLM...',
        selectedValue = ''
    } = options;

    let html = '';

    if (placeholder !== null) {
        const selectedAttribute = selectedValue ? '' : ' selected';
        html += `<option value="" disabled${selectedAttribute}>${escapeHtml(placeholder)}</option>`;
    }

    groupLlmSelectionOptions(optionItems).forEach((group) => {
        if (group.label) {
            html += `<optgroup label="${escapeHtml(group.label)}">`;
        }

        group.options.forEach((item) => {
            const selectedAttribute = item.value === selectedValue ? ' selected' : '';
            html += `<option value="${escapeHtml(item.value)}"${selectedAttribute}>${escapeHtml(item.label)}</option>`;
        });

        if (group.label) {
            html += '</optgroup>';
        }
    });

    return html;
}

export function populateLlmSelectionSelect(selectEl, environments = [], options = {}) {
    if (!selectEl) return [];

    const {
        placeholder = 'Select LLM...',
        selectedValue = '',
        includeGroups = true,
        includeDefaultSuffix = true,
        includeShell = false,
        includeBase = true,
        includeHidden = false
    } = options;

    const normalizedSelectedValue = String(selectedValue || '');
    const safeEnvironments = Array.isArray(environments) ? environments : [];
    const optionItems = buildLlmSelectionOptions(safeEnvironments, {
        includeGroups,
        includeDefaultSuffix,
        includeShell,
        includeBase,
        includeHidden
    });

    // If the current selection is a hidden environment, it was filtered out above.
    // Re-inject just that one option so an existing reference (e.g. an Automation using a
    // hidden env) survives an edit instead of being silently cleared.
    if (!includeHidden && normalizedSelectedValue.startsWith('env:')) {
        const selectedEnvId = Number.parseInt(normalizedSelectedValue.split(':')[1], 10);
        const alreadyIncluded = optionItems.some((item) => item.value === normalizedSelectedValue);
        if (!alreadyIncluded && Number.isFinite(selectedEnvId)) {
            const hiddenEnv = safeEnvironments.find((item) =>
                Number.parseInt(item?.id, 10) === selectedEnvId && item?.hidden
            );
            if (hiddenEnv) {
                const cli = normalizeCliValue(hiddenEnv.cli);
                const environmentName = (hiddenEnv.name || '').toString().trim();
                optionItems.push({
                    group: includeGroups ? (String(hiddenEnv.customPrompt ?? '').trim() ? 'Agents' : 'Quick Launches') : null,
                    value: normalizedSelectedValue,
                    label: `${environmentName || `Env ${selectedEnvId}`} (${cli})`,
                    cli,
                    environmentId: selectedEnvId,
                    environmentName: environmentName || null,
                    kind: 'environment'
                });
            }
        }
    }

    return populateLlmSelectionItemsSelect(selectEl, optionItems, {
        ...options,
        selectedValue: normalizedSelectedValue
    });
}

/**
 * Low-level native-select + Tom Select renderer for already-resolved picker
 * items. Persistence/context orchestration belongs to llm-picker-controller;
 * this helper only renders the declared snapshot.
 */
export function populateLlmSelectionItemsSelect(selectEl, optionItems = [], options = {}) {
    if (!selectEl) return [];

    const {
        placeholder = 'Select LLM...',
        selectedValue = '',
        enhance = true,
        searchable = true,
        searchPlaceholder = 'Search LLMs...',
        onCustomize = null,
        customizeLabel = 'Manage quick launches…',
        emptyMessage = 'No matching LLMs.'
    } = options;
    const normalizedSelectedValue = String(selectedValue || '');
    const safeItems = Array.isArray(optionItems) ? optionItems : [];

    if (selectEl.tomselect) {
        selectEl.tomselect.destroy();
    }

    selectEl.innerHTML = '';

    if (placeholder !== null) {
        const placeholderOption = document.createElement('option');
        placeholderOption.value = '';
        placeholderOption.disabled = true;
        placeholderOption.selected = !normalizedSelectedValue;
        placeholderOption.textContent = placeholder;
        selectEl.appendChild(placeholderOption);
    }

    groupLlmSelectionOptions(safeItems).forEach((group) => {
        let parent = selectEl;
        if (group.label) {
            const optgroup = document.createElement('optgroup');
            optgroup.label = group.label;
            selectEl.appendChild(optgroup);
            parent = optgroup;
        }

        group.options.forEach((item) => {
            const option = document.createElement('option');
            option.value = item.value;
            option.textContent = item.label;
            option.dataset.cli = item.cli || '';
            if (item.environmentId != null) {
                option.dataset.envId = String(item.environmentId);
            }
            parent.appendChild(option);
        });
    });

    if (normalizedSelectedValue) {
        selectEl.value = normalizedSelectedValue;
    }

    if (enhance) {
        enhanceLlmSelectWithTomSelect(selectEl, {
            placeholder: placeholder || 'Select LLM...',
            searchable,
            searchPlaceholder,
            onCustomize,
            customizeLabel,
            emptyMessage
        });
    }

    return safeItems;
}

function renderCliRowHtml(cliKey, data, escape) {
    const cli = (data[cliKey] || '').toString();
    const brand = getCliBrand(cli);
    const logoStyle = brand.logoFilter ? ` style="filter: ${escape(brand.logoFilter)};"` : '';
    const logo = brand.logo
        ? `<img class="ts-cli-logo" src="${escape(brand.logo)}" alt="" loading="lazy"${logoStyle}>`
        : `<span class="ts-cli-logo ts-cli-logo-fallback"><i class="fa-solid fa-terminal" aria-hidden="true"></i></span>`;
    const label = escape(data.text || '');
    return `<div class="ts-cli-row">${logo}<span class="ts-cli-label">${label}</span></div>`;
}

export function enhanceLlmSelectWithTomSelect(selectEl, options = {}) {
    const { cliKey = 'cli' } = options;
    return enhanceSelectWithTomSelect(selectEl, {
        placeholder: 'Select LLM...',
        searchPlaceholder: 'Search LLMs...',
        emptyMessage: 'No matching LLMs.',
        ...options,
        render: {
            option: (data, escape) => renderCliRowHtml(cliKey, data, escape),
            item: (data, escape) => renderCliRowHtml(cliKey, data, escape)
        }
    });
}

/** Shared searchable select with a viewport-bounded menu and an optional management footer. */
export function enhanceSelectWithTomSelect(selectEl, options = {}) {
    if (!selectEl || typeof window.TomSelect !== 'function') return null;

    const {
        placeholder = 'Select...',
        searchable = true,
        searchPlaceholder = 'Search...',
        onCustomize = null,
        customizeLabel = 'Manage quick launches…',
        emptyMessage = 'No matching options.',
        render = {}
    } = options;

    if (selectEl.tomselect) {
        selectEl.tomselect.destroy();
    }

    const config = {
        placeholder,
        allowEmptyOption: true,
        maxOptions: null,
        plugins: [...(searchable ? ['dropdown_input'] : []), ...(selectEl.multiple ? ['remove_button'] : [])],
        // Escape clipping cards, but stay in a native dialog's top layer when present.
        // A body-mounted menu would be inert behind that modal.
        dropdownParent: selectEl.closest('dialog') || 'body',
        render: {
            ...render,
            no_results: (_data, escape) =>
                `<div class="no-results llm-picker-empty-state">${escape(emptyMessage)}</div>`
        }
    };

    if (!searchable) {
        config.controlInput = null;
    }

    const ts = new window.TomSelect(selectEl, config);
    // Opening under a stationary pointer must not replace the keyboard's active
    // option. The vendored Tom Select clears this flag on actual pointer movement.
    ts.on('dropdown_open', () => { ts.ignoreHover = true; });

    if (typeof onCustomize === 'function') {
        mountLlmPickerFooter(ts, selectEl, onCustomize, customizeLabel);
    }

    if (searchable) {
        const configureSearchInput = () => {
            ts.control_input.placeholder = searchPlaceholder;
            ts.control_input.setAttribute('aria-label', searchPlaceholder);
        };
        configureSearchInput();
        ts.on('dropdown_open', configureSearchInput);
    }

    // Body-mounted menus must fit the viewport, including their search and footer.
    // Tom Select calls this on open, window resize, and document scrolling.
    const originalPosition = ts.positionDropdown.bind(ts);
    ts.positionDropdown = function () {
        originalPosition();
        positionTomSelectDropdown(ts);
    };
    ts.on('dropdown_close', () => {
        ts.dropdown?.classList.remove('ts-dropdown-flipped');
    });
    const repositionOpenDropdown = () => {
        if (ts.isOpen) ts.positionDropdown();
    };
    const repositionOnNestedScroll = event => {
        // Element scroll events do not bubble. The vendor only watches document
        // scroll, so a picker inside a scrolling panel needs capture. Scrolling
        // the menu's own options must leave its position and scrollTop alone.
        if (event.target === document || event.target === window || ts.dropdown?.contains(event.target)) return;
        repositionOpenDropdown();
    };
    window.addEventListener('scroll', repositionOnNestedScroll, { capture: true, passive: true });
    ts.on('type', repositionOpenDropdown);
    window.visualViewport?.addEventListener('resize', repositionOpenDropdown);
    window.visualViewport?.addEventListener('scroll', repositionOpenDropdown);
    ts.on('destroy', () => {
        window.removeEventListener('scroll', repositionOnNestedScroll, true);
        window.visualViewport?.removeEventListener('resize', repositionOpenDropdown);
        window.visualViewport?.removeEventListener('scroll', repositionOpenDropdown);
    });

    return ts;
}

/**
 * Focuses a Tom Select's visible control with its menu closed. Tom Select opens on focus, and
 * with dropdown_input its public focus() targets the hidden search input, so focus the visible
 * node under Tom Select's guard and then mark the instance focused. Uses the PRIVATE state
 * described in the note below.
 */
export function focusTomSelectClosed(ts) {
    const node = ts?.focus_node || ts?.control;
    if (!node) return;
    ts.ignoreFocus = true;
    ts.close();
    node.focus({ preventScroll: true });
    ts.ignoreFocus = false;
    ts.isFocused = true;
    ts.refreshState?.();
}

// NOTE: the footer's focus hand-off below writes Tom Select PRIVATE state (ts.isFocused;
// llm-picker-controller's focus restore and focusTomSelectClosed above additionally use
// ts.ignoreFocus). Verified against the vendored Tom Select v2.4.3 bundle
// (wwwroot/assets/tom-select/). When bumping that bundle, re-run
// UITests/tests/llm-picker-preferences.spec.js and the lane picker cases in
// UITests/tests/ai-agents.spec.js — the footer Tab hand-off, modal focus-restore and
// lane Add focus tests fail fast if these internals moved.
function mountLlmPickerFooter(ts, selectEl, onCustomize, label) {
    if (!ts?.dropdown) return;

    const footer = document.createElement('div');
    footer.className = 'llm-picker-dropdown-footer';
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'llm-picker-customize-button';
    button.setAttribute('aria-label', label);
    button.innerHTML = `<i class="fa-solid fa-gear" aria-hidden="true"></i><span>${escapeHtml(label)}</span>`;
    footer.appendChild(button);
    ts.dropdown.appendChild(footer);

    // Tom Select normally closes on the mousedown that precedes click. Keeping
    // focus here lets the real button receive the click/keyboard activation.
    footer.addEventListener('mousedown', (event) => {
        event.preventDefault();
        event.stopPropagation();
    });

    const moveFocusWithinDropdown = (target) => {
        // Moving focus out of Tom Select's search input normally triggers its
        // blur handler and hides the dropdown before the footer can receive Tab.
        // Its onBlur closes whenever the instance believes it owns focus, so
        // clear that flag for this synchronous hand-off and then restore the
        // logical focused state while the footer owns focus.
        ts.isFocused = false;
        target?.focus?.({ preventScroll: true });
        ts.isFocused = true;
        requestAnimationFrame(() => {
            if (document.activeElement === button && !ts.isOpen) ts.open();
            ts.refreshState?.();
        });
    };
    const handleForwardTab = (event) => {
        if (event.key !== 'Tab' || event.shiftKey || !ts.isOpen) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        moveFocusWithinDropdown(button);
    };
    new Set([ts.focus_node, ts.control, ts.control_input])
        .forEach((focusNode) => focusNode?.addEventListener('keydown', handleForwardTab, true));
    button.addEventListener('keydown', (event) => {
        if (event.key !== 'Tab' || !event.shiftKey) return;
        event.preventDefault();
        event.stopPropagation();
        moveFocusWithinDropdown(ts.focus_node || ts.control_input);
    });
    button.addEventListener('blur', (event) => {
        const next = event.relatedTarget;
        if (next && (ts.wrapper?.contains(next) || ts.dropdown?.contains(next))) return;
        ts.isFocused = false;
        ts.close();
        ts.refreshState?.();
    });
    button.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        ts.close();
        onCustomize({ selectEl, tomSelect: ts, triggerElement: ts.control });
    });
}

function positionTomSelectDropdown(ts) {
    const wrapper = ts.wrapper;
    const dropdown = ts.dropdown;
    if (!wrapper || !dropdown) return;

    const content = ts.dropdown_content || dropdown.querySelector('.ts-dropdown-content');
    // Measure chrome independently of the option list. Do not remove the list's
    // cap while measuring: doing that clamps scrollTop during captured scroll
    // events, making the last options impossible to reach.
    dropdown.classList.remove('ts-dropdown-flipped');
    dropdown.style.width = '';
    dropdown.style.maxHeight = '';
    dropdown.style.overflowY = '';
    dropdown.style.marginTop = '0';
    dropdown.style.marginBottom = '0';

    const margin = 8;
    const gap = 4;
    const viewport = window.visualViewport;
    const viewportTop = viewport?.offsetTop || 0;
    const viewportLeft = viewport?.offsetLeft || 0;
    const viewportHeight = viewport?.height || window.innerHeight;
    const viewportWidth = viewport?.width || window.innerWidth;
    const availableWidth = Math.max(0, viewportWidth - margin * 2);
    // Retain the shared picker sizing, while allowing even a narrow viewport
    // to contain its minimum width and rightmost option text.
    dropdown.style.minWidth = `${Math.min(320, availableWidth)}px`;
    dropdown.style.maxWidth = `min(560px, 90vw, ${availableWidth}px)`;
    const wrapperRect = wrapper.getBoundingClientRect();
    const currentHeight = dropdown.getBoundingClientRect().height;
    const chromeHeight = currentHeight - (content?.getBoundingClientRect().height || 0);
    const naturalHeight = chromeHeight + (content?.scrollHeight || 0);
    const spaceBelow = Math.max(0, viewportTop + viewportHeight - margin - wrapperRect.bottom - gap);
    const spaceAbove = Math.max(0, wrapperRect.top - viewportTop - margin - gap);
    const flipped = spaceBelow < naturalHeight && spaceAbove > spaceBelow;
    let availableHeight = flipped ? spaceAbove : spaceBelow;
    const viewportLimit = Math.max(0, viewportHeight - margin * 2);
    if (availableHeight < chromeHeight + 48) {
        // With a keyboard or very short window neither side may fit even one
        // option. Let the menu overlap the control and use the visible viewport.
        availableHeight = viewportLimit;
    }
    availableHeight = Math.min(availableHeight, viewportLimit);
    if (content) content.style.setProperty('--ts-dropdown-available-height', `${Math.max(0, availableHeight - chromeHeight)}px`);
    // Last resort for a viewport shorter than the search/footer themselves:
    // make the complete menu scrollable so those controls remain reachable.
    dropdown.style.maxHeight = `${viewportLimit}px`;
    if (chromeHeight >= availableHeight) dropdown.style.overflowY = 'auto';

    const bounds = dropdown.getBoundingClientRect();
    const desiredTop = flipped ? wrapperRect.top - gap - bounds.height : wrapperRect.bottom + gap;
    const top = Math.max(viewportTop + margin, Math.min(desiredTop, viewportTop + viewportHeight - margin - bounds.height));
    const left = Math.max(viewportLeft + margin, Math.min(wrapperRect.left, viewportLeft + viewportWidth - margin - bounds.width));
    const nativeDialog = dropdown.parentElement?.tagName === 'DIALOG';
    dropdown.style.position = nativeDialog ? 'fixed' : 'absolute';
    dropdown.style.top = `${top + (nativeDialog ? 0 : window.scrollY)}px`;
    dropdown.style.left = `${left + (nativeDialog ? 0 : window.scrollX)}px`;
    dropdown.classList.toggle('ts-dropdown-flipped', flipped);
}

export function parseLlmSelection(selection, environments = []) {
    const value = canonicalLlmSelection(selection);
    if (!value) {
        return {
            kind: null,
            value: '',
            cli: null,
            envId: null,
            environmentName: null,
            displayName: null
        };
    }

    if (value.startsWith('base:')) {
        const cli = canonicalLlmCli(value.slice(5));
        const baseCli = [...BASE_LLM_CHOICES, SHELL_LLM_CHOICE].find((item) => item.cli === cli);
        return {
            kind: 'base',
            value,
            cli,
            envId: null,
            environmentName: null,
            displayName: baseCli?.label || formatCliDisplayName(cli)
        };
    }

    if (value.startsWith('preset:')) {
        const [, presetId, cli] = value.split(':');
        return { kind:'preset', value, cli:canonicalLlmCli(cli), presetId, envId:null, environmentName:null, displayName:'Saved launch' };
    }

    if (value.startsWith('env:')) {
        const parts = value.split(':');
        const envId = Number.parseInt(parts[1], 10);
        const cli = canonicalLlmCli(parts.slice(2).join(':'));
        const environment = (Array.isArray(environments) ? environments : []).find((item) =>
            Number.parseInt(item?.id, 10) === envId
        );
        const environmentName = environment?.name || null;
        const fallbackName = Number.isFinite(envId) ? `Env ${envId}` : 'Environment';

        return {
            kind: 'environment',
            value,
            cli,
            envId: Number.isFinite(envId) ? envId : null,
            environmentName,
            displayName: `${environmentName || fallbackName} (${cli})`
        };
    }

    const cli = normalizeCliValue(value);
    return {
        kind: 'raw',
        value,
        cli,
        envId: null,
        environmentName: null,
        displayName: formatCliDisplayName(cli)
    };
}

export function escapeHtml(text) {
    if (text == null) return '';
    return String(text)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

// A colour bound for a style attribute. escapeHtml stops the attribute from being closed, but not
// `;`, so a colour that arrives from elsewhere (a shared board's lane) could add CSS declarations.
// Only a #rrggbb value is ever written; anything else yields '' and the default styling applies.
export function cssHexColor(value) {
    const color = typeof value === 'string' ? value.trim() : '';
    return /^#[0-9a-fA-F]{6}$/.test(color) ? color : '';
}

// Escape HTML, then turn newlines into <br>. The escape runs FIRST so any markup
// in the input is neutralized and only literal newlines become breaks. Shared by
// the global app toast (toast-service.js) and the terminal toast (terminal-toast.js).
export function escapeHtmlWithLineBreaks(text) {
    return escapeHtml(text).replace(/\n/g, '<br>');
}

// Open confirm overlays, newest last. Escape settles only the top-most dialog so
// stacked confirms dismiss in visual order. Capture-phase Escape handlers that
// were registered BEFORE a dialog opened (jobs inline editor, env modal) run
// first regardless of stopImmediatePropagation — they must check
// isConfirmDialogOpen() and stand down while any overlay is up.
const openConfirmOverlays = [];

export function isConfirmDialogOpen() {
    return openConfirmOverlays.length > 0;
}

// In-app replacement for window.confirm, which the sandboxed VS Code webview
// suppresses (it returns false without showing anything — see settings-controller).
// Renders its own fixed overlay above any open Bootstrap modal, so callers inside
// a modal (e.g. the run-history dialog) can confirm without their modal being torn
// down by app.showModal's single shared container. Resolves true only on an
// explicit confirm; Escape, the backdrop, and Cancel all resolve false.
export function confirmDialog({
    title = 'Are you sure?',
    message = '',
    confirmLabel = 'Confirm',
    cancelLabel = 'Cancel',
    danger = false
} = {}) {
    if (typeof document === 'undefined' || !document.body) return Promise.resolve(false);

    return new Promise(resolve => {
        const overlay = document.createElement('div');
        overlay.className = 'vb-confirm-overlay';

        const dialog = document.createElement('div');
        dialog.className = 'vb-confirm';
        dialog.setAttribute('role', 'alertdialog');
        dialog.setAttribute('aria-modal', 'true');

        const heading = document.createElement('h6');
        heading.className = 'vb-confirm-title';
        heading.textContent = title;

        const body = document.createElement('p');
        body.className = 'vb-confirm-message';
        body.textContent = message;

        const actions = document.createElement('div');
        actions.className = 'vb-confirm-actions';

        const cancelButton = document.createElement('button');
        cancelButton.type = 'button';
        cancelButton.className = 'btn btn-sm btn-outline-secondary';
        cancelButton.textContent = cancelLabel;

        const confirmButton = document.createElement('button');
        confirmButton.type = 'button';
        confirmButton.className = `btn btn-sm ${danger ? 'btn-danger' : 'btn-primary'}`;
        confirmButton.textContent = confirmLabel;

        actions.append(cancelButton, confirmButton);
        dialog.append(heading, ...(message ? [body] : []), actions);
        overlay.append(dialog);

        const previousFocus = document.activeElement;
        const openedAt = Date.now();
        openConfirmOverlays.push(overlay);
        let settled = false;
        const settle = result => {
            if (settled) return;
            settled = true;
            const at = openConfirmOverlays.indexOf(overlay);
            if (at !== -1) openConfirmOverlays.splice(at, 1);
            window.removeEventListener('keydown', handleKeydown, true);
            overlay.remove();
            if (previousFocus && typeof previousFocus.focus === 'function') {
                try { previousFocus.focus(); } catch { /* detached */ }
            }
            resolve(result);
        };
        const handleKeydown = event => {
            // With dialogs stacked, only the top-most one may react.
            if (openConfirmOverlays[openConfirmOverlays.length - 1] !== overlay) return;
            if (event.key === 'Escape') {
                event.preventDefault();
                event.stopImmediatePropagation();
                settle(false);
                return;
            }
            // Two focusable controls: Tab and Shift+Tab both toggle between them,
            // so keyboard focus can never wander into the page beneath the overlay.
            if (event.key === 'Tab') {
                event.preventDefault();
                event.stopImmediatePropagation();
                (document.activeElement === confirmButton ? cancelButton : confirmButton).focus();
            }
        };

        confirmButton.addEventListener('click', () => settle(true));
        cancelButton.addEventListener('click', () => settle(false));
        overlay.addEventListener('mousedown', event => {
            // The second press of a double-click on the triggering button lands on
            // the overlay milliseconds after open and would instantly self-cancel —
            // reproducing the very "delete does nothing" bug this dialog fixes.
            // Ignore the backdrop for a beat.
            if (event.target === overlay && Date.now() - openedAt > 300) settle(false);
        });
        window.addEventListener('keydown', handleKeydown, true);

        document.body.appendChild(overlay);
        // Destructive dialogs land focus on the safe action; Enter never deletes.
        cancelButton.focus();
    });
}

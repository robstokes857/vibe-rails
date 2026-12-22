/**
 * terminal-themes.js: the terminal colour themes offered in Terminal settings > Theme.
 *
 * window.CXL_THEMES maps the saved key (localStorage viberails_terminal_theme) to a theme. Never remove
 * or rename a key: whoever chose it would silently fall back to the default. The session replayer
 * (session-replay/app.js) reads this file too, so it stays a classic script with no imports.
 *
 *   name    shown in the picker
 *   family  'vibe', designed for Vibe Rails and listed first, or 'classic', a well-known palette
 *   tone    'dark' or 'light'; a light theme also raises xterm.js's minimum contrast (terminal-appearance.js)
 *   the rest are xterm.js colours, all of them, as #rrggbb. selectionBackground is the highlight as it is
 *   seen; terminal-appearance.js makes it see-through for xterm.js, which would thin out a solid one.
 *   Canvas paints that highlight over the letters too. A saturated channel needs more opaque paint,
 *   so keep the highlight close enough to the background for dim and coloured text to show through.
 *
 * Tests/wwwroot/js/terminal-themes.test.mjs measures every theme: body, dim and muted text, each accent,
 * the selection, the cursor and, for 'vibe' themes, red against green for colour-blind readers.
 * A classic keeps its upstream colours, except where they hide the selection, the cursor or muted text.
 */

window.CXL_THEMES = {
    // --- Vibe Rails: neutrals, then round the colour wheel, then light, so look-alikes sit side by side ---
    // The colours of the app around it: near-black, violet, teal.
    focusDark: {
        name: 'Focus Dark', family: 'vibe', tone: 'dark',
        background: '#0a0a0f', foreground: '#eaedf2', cursor: '#2dd4bf', cursorAccent: '#0a0a0f',
        selectionBackground: '#352d47',
        black: '#25252f', red: '#f6646c', green: '#61df84', yellow: '#f6bd48',
        blue: '#6facf9', magenta: '#b195f7', cyan: '#4fd5d1', white: '#c3c7d1',
        brightBlack: '#778193', brightRed: '#ff8c8d', brightGreen: '#91f3a7',
        brightYellow: '#ffda97', brightBlue: '#96c4ff', brightMagenta: '#c7b3ff',
        brightCyan: '#90e8e4', brightWhite: '#ffffff',
    },
    // High contrast on true black.
    obsidian: {
        name: 'Obsidian', family: 'vibe', tone: 'dark',
        background: '#000000', foreground: '#ffffff', cursor: '#ffd60a', cursorAccent: '#000000',
        selectionBackground: '#1f344c',
        black: '#2e2e2e', red: '#ff7777', green: '#5af169', yellow: '#fede23',
        blue: '#7cbdff', magenta: '#ef96f4', cyan: '#33eff8', white: '#dedede',
        brightBlack: '#a9a9a9', brightRed: '#ff9795', brightGreen: '#89ff90',
        brightYellow: '#fff2af', brightBlue: '#9fceff', brightMagenta: '#fbaeff',
        brightCyan: '#96faff', brightWhite: '#ffffff',
    },
    // True black again, with cooler text and a lime cursor.
    carbon: {
        name: 'Carbon', family: 'vibe', tone: 'dark',
        background: '#000000', foreground: '#f8fafc', cursor: '#d4ff4f', cursorAccent: '#000000',
        selectionBackground: '#2f384d',
        black: '#101010', red: '#ff6874', green: '#acef54', yellow: '#ffda38',
        blue: '#65adff', magenta: '#ea8eff', cyan: '#36e5e0', white: '#dadde3',
        brightBlack: '#999da5', brightRed: '#ff9f9f', brightGreen: '#d4ff88',
        brightYellow: '#fff685', brightBlue: '#a7d6ff', brightMagenta: '#ffc1fa',
        brightCyan: '#9cfff7', brightWhite: '#ffffff',
    },
    // The mascot at night.
    greenLlama: {
        name: 'Green Llama', family: 'vibe', tone: 'dark',
        background: '#09110c', foreground: '#e4efe4', cursor: '#81ef55', cursorAccent: '#09110c',
        selectionBackground: '#1c402b',
        black: '#1e2b22', red: '#f66d62', green: '#77de60', yellow: '#eacc56',
        blue: '#62b6ee', magenta: '#d195e3', cyan: '#62d7c2', white: '#bfcebf',
        brightBlack: '#738a77', brightRed: '#ff9085', brightGreen: '#98f283',
        brightYellow: '#fee484', brightBlue: '#88cbfa', brightMagenta: '#e2b0f2',
        brightCyan: '#90ead8', brightWhite: '#f6fcf6',
    },
    // Northern lights: dark teal and mint.
    aurora: {
        name: 'Aurora', family: 'vibe', tone: 'dark',
        background: '#071d20', foreground: '#d6f5e9', cursor: '#60ffbc', cursorAccent: '#071d20',
        selectionBackground: '#194244',
        black: '#031214', red: '#fb8287', green: '#6de8a8', yellow: '#ebd882',
        blue: '#7bbaff', magenta: '#cda1ff', cyan: '#48dbd4', white: '#b2dbd4',
        brightBlack: '#799e9b', brightRed: '#ffaaa1', brightGreen: '#9dffc9',
        brightYellow: '#fff2a6', brightBlue: '#a2daff', brightMagenta: '#ebc0ff',
        brightCyan: '#87fff0', brightWhite: '#f3fffa',
    },
    // Blue ice, softer accents.
    glacier: {
        name: 'Glacier', family: 'vibe', tone: 'dark',
        background: '#0b1c24', foreground: '#e2edf2', cursor: '#79e7fc', cursorAccent: '#0b1c24',
        selectionBackground: '#214047',
        black: '#20353f', red: '#ec777d', green: '#7ce0a2', yellow: '#e6cc84',
        blue: '#7bb0f1', magenta: '#cda1e9', cyan: '#78dbe9', white: '#bfcfd6',
        brightBlack: '#7491a0', brightRed: '#fc9095', brightGreen: '#9cf3bb',
        brightYellow: '#f8e1a6', brightBlue: '#96c4fe', brightMagenta: '#dfb9f8',
        brightCyan: '#9dedfa', brightWhite: '#f6fbfd',
    },
    // Open water at night: navy and sky blue.
    tide: {
        name: 'Tide', family: 'vibe', tone: 'dark',
        background: '#0b1c39', foreground: '#dbebff', cursor: '#64ddff', cursorAccent: '#0b1c39',
        selectionBackground: '#2e3c55',
        black: '#061023', red: '#ff8484', green: '#77dec3', yellow: '#f9cf75',
        blue: '#6faaff', magenta: '#bb9eff', cyan: '#4dd6ff', white: '#bcd4f3',
        brightBlack: '#839fc5', brightRed: '#ffacb4', brightGreen: '#a2f6db',
        brightYellow: '#ffe9a2', brightBlue: '#a8ceff', brightMagenta: '#dfc4ff',
        brightCyan: '#90edff', brightWhite: '#f5fbff',
    },
    // High plain after sunset: indigo with an amber horizon.
    altiplano: {
        name: 'Altiplano', family: 'vibe', tone: 'dark',
        background: '#11132a', foreground: '#e4e7f7', cursor: '#ffba5c', cursorAccent: '#11132a',
        selectionBackground: '#383a4e',
        black: '#282b47', red: '#f3697c', green: '#71df9c', yellow: '#fcbe62',
        blue: '#89a7fa', magenta: '#dc92e0', cyan: '#72d1e7', white: '#c3c6dc',
        brightBlack: '#8084ac', brightRed: '#ff8a97', brightGreen: '#9bf2b9',
        brightYellow: '#ffdbaa', brightBlue: '#a7bfff', brightMagenta: '#ecafef',
        brightCyan: '#a2e4f4', brightWhite: '#f9faff',
    },
    // Deep purple, pink and lavender.
    orchid: {
        name: 'Orchid', family: 'vibe', tone: 'dark',
        background: '#21152e', foreground: '#f6e6ff', cursor: '#ff94e3', cursorAccent: '#21152e',
        selectionBackground: '#453950',
        black: '#140d1f', red: '#ff759c', green: '#89e9b4', yellow: '#ffca88',
        blue: '#a6afff', magenta: '#f58fe6', cyan: '#80deef', white: '#e0ccea',
        brightBlack: '#a58cb8', brightRed: '#ffa4bc', brightGreen: '#b2fbd3',
        brightYellow: '#ffe5ae', brightBlue: '#cdc8ff', brightMagenta: '#ffbbf4',
        brightCyan: '#aaf6ff', brightWhite: '#fff7ff',
    },
    // The crimson dye of Andean weaving.
    cochineal: {
        name: 'Cochineal', family: 'vibe', tone: 'dark',
        background: '#1d0c13', foreground: '#f5e5e9', cursor: '#ff789d', cursorAccent: '#1d0c13',
        selectionBackground: '#482c3f',
        black: '#3a242c', red: '#f95d67', green: '#8bd98d', yellow: '#f4bf69',
        blue: '#88acef', magenta: '#f084c4', cyan: '#7acfde', white: '#d9c2c8',
        brightBlack: '#9d7b87', brightRed: '#ff8688', brightGreen: '#adecae',
        brightYellow: '#ffd9a0', brightBlue: '#a6c3f7', brightMagenta: '#fea3d7',
        brightCyan: '#a8e1ec', brightWhite: '#fff8fa',
    },
    // Fired clay and ochre.
    terracotta: {
        name: 'Terracotta', family: 'vibe', tone: 'dark',
        background: '#19110b', foreground: '#f2e6d7', cursor: '#ff9256', cursorAccent: '#19110b',
        selectionBackground: '#433722',
        black: '#342921', red: '#ed674f', green: '#abce69', yellow: '#f3c05d',
        blue: '#77ade1', magenta: '#e48bae', cyan: '#81d1c7', white: '#d6c6b1',
        brightBlack: '#97806c', brightRed: '#fc856e', brightGreen: '#c4e38e',
        brightYellow: '#ffda97', brightBlue: '#98c3ec', brightMagenta: '#f3a7c4',
        brightCyan: '#a9e3dc', brightWhite: '#fef9f1',
    },
    // A banked fire: brown-black and amber.
    ember: {
        name: 'Ember', family: 'vibe', tone: 'dark',
        background: '#241913', foreground: '#fae4cb', cursor: '#ffb65b', cursorAccent: '#241913',
        selectionBackground: '#413936',
        black: '#130e0b', red: '#fd7e64', green: '#b6d778', yellow: '#ffbd63',
        blue: '#8abde4', magenta: '#eb9bb4', cyan: '#79d2bc', white: '#e4cab0',
        brightBlack: '#ac927e', brightRed: '#ffa383', brightGreen: '#def39b',
        brightYellow: '#ffda90', brightBlue: '#badcff', brightMagenta: '#ffbede',
        brightCyan: '#acedd5', brightWhite: '#fff7eb',
    },
    // Salt flat: cool white, dark ink.
    salar: {
        name: 'Salar', family: 'vibe', tone: 'light',
        background: '#fafcfd', foreground: '#0f1b25', cursor: '#007f7f', cursorAccent: '#fafcfd',
        selectionBackground: '#bccbd6',
        black: '#17232d', red: '#a1000e', green: '#058452', yellow: '#916100',
        blue: '#1063c2', magenta: '#9334a8', cyan: '#007781', white: '#43505b',
        brightBlack: '#5f6e7a', brightRed: '#820008', brightGreen: '#006e43',
        brightYellow: '#795000', brightBlue: '#0051a6', brightMagenta: '#7f1c93',
        brightCyan: '#00636b', brightWhite: '#232f3a',
    },
    // Pale blue frost, navy ink.
    frost: {
        name: 'Frost', family: 'vibe', tone: 'light',
        background: '#eff5ff', foreground: '#101d34', cursor: '#2651c6', cursorAccent: '#eff5ff',
        selectionBackground: '#b7caed',
        black: '#0e172a', red: '#c62558', green: '#006c35', yellow: '#825600',
        blue: '#254fbc', magenta: '#7c35a1', cyan: '#00677e', white: '#3f4f69',
        brightBlack: '#586b86', brightRed: '#cc183c', brightGreen: '#007058',
        brightYellow: '#9d4608', brightBlue: '#1d40e2', brightMagenta: '#9c218f',
        brightCyan: '#0059a5', brightWhite: '#212f47',
    },
    // Warm paper, brown ink.
    quinoa: {
        name: 'Quinoa', family: 'vibe', tone: 'light',
        background: '#faf5e9', foreground: '#27180e', cursor: '#ba4f1f', cursorAccent: '#faf5e9',
        selectionBackground: '#e1bbaa',
        black: '#322318', red: '#970e0a', green: '#3e7d38', yellow: '#925b0c',
        blue: '#0f68a2', magenta: '#a33371', cyan: '#057374', white: '#5d4a3a',
        brightBlack: '#7b6652', brightRed: '#7d0000', brightGreen: '#2c6b27',
        brightYellow: '#7c4b00', brightBlue: '#00578b', brightMagenta: '#8f1e60',
        brightCyan: '#006161', brightWhite: '#3e2c1f',
    },
    // Cream paper, dark brown ink, a brick cursor.
    parchment: {
        name: 'Parchment', family: 'vibe', tone: 'light',
        background: '#fff5de', foreground: '#271b11', cursor: '#a43919', cursorAccent: '#fff5de',
        selectionBackground: '#e2c3a7',
        black: '#291e19', red: '#931f1a', green: '#4f7c15', yellow: '#895400',
        blue: '#285c9a', magenta: '#863965', cyan: '#006963', white: '#594b40',
        brightBlack: '#746351', brightRed: '#c03919', brightGreen: '#247334',
        brightYellow: '#9c4800', brightBlue: '#054eaf', brightMagenta: '#a62465',
        brightCyan: '#006878', brightWhite: '#392c22',
    },

    // --- Classics ---
    tokyoNight: {
        name: 'Tokyo Night Moon', family: 'classic', tone: 'dark',
        background: '#222436', foreground: '#c8d3f5', cursor: '#c8d3f5', cursorAccent: '#222436',
        selectionBackground: '#2d3f76',
        black: '#1b1d2b', red: '#ff757f', green: '#c3e88d', yellow: '#ffc777',
        blue: '#82aaff', magenta: '#c099ff', cyan: '#86e1fc', white: '#828bb8',
        brightBlack: '#737aa2', brightRed: '#ff8d94', brightGreen: '#c7fb6d',
        brightYellow: '#ffd8ab', brightBlue: '#9ab8ff', brightMagenta: '#caabff',
        brightCyan: '#b2ebff', brightWhite: '#c8d3f5',
    },
    catppuccinMocha: {
        name: 'Catppuccin Mocha', family: 'classic', tone: 'dark',
        background: '#1e1e2e', foreground: '#cdd6f4', cursor: '#f5e0dc', cursorAccent: '#1e1e2e',
        selectionBackground: '#45475a',
        black: '#45475a', red: '#f38ba8', green: '#a6e3a1', yellow: '#f9e2af',
        blue: '#89b4fa', magenta: '#f5c2e7', cyan: '#94e2d5', white: '#bac2de',
        brightBlack: '#7f849c', brightRed: '#f38ba8', brightGreen: '#a6e3a1',
        brightYellow: '#f9e2af', brightBlue: '#89b4fa', brightMagenta: '#f5c2e7',
        brightCyan: '#94e2d5', brightWhite: '#cdd6f4',
    },
    kanagawa: {
        name: 'Kanagawa Wave', family: 'classic', tone: 'dark',
        background: '#1f1f28', foreground: '#dcd7ba', cursor: '#c8c093', cursorAccent: '#1f1f28',
        selectionBackground: '#2d4f67',
        black: '#090618', red: '#c34043', green: '#76946a', yellow: '#c0a36e',
        blue: '#7e9cd8', magenta: '#957fb8', cyan: '#6a9589', white: '#c8c093',
        brightBlack: '#727169', brightRed: '#e82424', brightGreen: '#98bb6c',
        brightYellow: '#e6c384', brightBlue: '#7fb4ca', brightMagenta: '#938aa9',
        brightCyan: '#7aa89f', brightWhite: '#dcd7ba',
    },
    dracula: {
        name: 'Dracula', family: 'classic', tone: 'dark',
        background: '#282a36', foreground: '#f8f8f2', cursor: '#f8f8f2', cursorAccent: '#282a36',
        selectionBackground: '#44475a',
        black: '#21222c', red: '#ff5555', green: '#50fa7b', yellow: '#f1fa8c',
        blue: '#bd93f9', magenta: '#ff79c6', cyan: '#8be9fd', white: '#f8f8f2',
        brightBlack: '#6272a4', brightRed: '#ff6e6e', brightGreen: '#69ff94',
        brightYellow: '#ffffa5', brightBlue: '#d6acff', brightMagenta: '#ff92df',
        brightCyan: '#a4ffff', brightWhite: '#ffffff',
    },
    nord: {
        name: 'Nord', family: 'classic', tone: 'dark',
        background: '#2e3440', foreground: '#d8dee9', cursor: '#d8dee9', cursorAccent: '#2e3440',
        selectionBackground: '#4c566a',
        black: '#3b4252', red: '#bf616a', green: '#a3be8c', yellow: '#ebcb8b',
        blue: '#81a1c1', magenta: '#b48ead', cyan: '#88c0d0', white: '#e5e9f0',
        brightBlack: '#7b88a1', brightRed: '#bf616a', brightGreen: '#a3be8c',
        brightYellow: '#ebcb8b', brightBlue: '#81a1c1', brightMagenta: '#b48ead',
        brightCyan: '#8fbcbb', brightWhite: '#eceff4',
    },
    oneDark: {
        name: 'One Dark', family: 'classic', tone: 'dark',
        background: '#282c34', foreground: '#abb2bf', cursor: '#528bff', cursorAccent: '#21252b',
        selectionBackground: '#3e4451',
        black: '#282c34', red: '#e06c75', green: '#98c379', yellow: '#e5c07b',
        blue: '#61afef', magenta: '#c678dd', cyan: '#56b6c2', white: '#abb2bf',
        brightBlack: '#7f848e', brightRed: '#e06c75', brightGreen: '#98c379',
        brightYellow: '#e5c07b', brightBlue: '#61afef', brightMagenta: '#c678dd',
        brightCyan: '#56b6c2', brightWhite: '#ffffff',
    },
    ayuDark: {
        name: 'Ayu Dark', family: 'classic', tone: 'dark',
        background: '#0a0e14', foreground: '#b3b1ad', cursor: '#f29718', cursorAccent: '#0a0e14',
        selectionBackground: '#273747',
        black: '#01060e', red: '#ea6c73', green: '#91b362', yellow: '#f9af4f',
        blue: '#53bdfa', magenta: '#d2a6ff', cyan: '#90e1c6', white: '#c7c7c7',
        brightBlack: '#686868', brightRed: '#f07178', brightGreen: '#c2d94c',
        brightYellow: '#ffb454', brightBlue: '#59c2ff', brightMagenta: '#dfbfff',
        brightCyan: '#95e6cb', brightWhite: '#ffffff',
    },
    everforest: {
        name: 'Everforest Dark', family: 'classic', tone: 'dark',
        background: '#2d353b', foreground: '#d3c6aa', cursor: '#d3c6aa', cursorAccent: '#2d353b',
        selectionBackground: '#4f585e',
        black: '#475258', red: '#e67e80', green: '#a7c080', yellow: '#dbbc7f',
        blue: '#7fbbb3', magenta: '#d699b6', cyan: '#83c092', white: '#d3c6aa',
        brightBlack: '#859289', brightRed: '#e67e80', brightGreen: '#a7c080',
        brightYellow: '#dbbc7f', brightBlue: '#7fbbb3', brightMagenta: '#d699b6',
        brightCyan: '#83c092', brightWhite: '#d3c6aa',
    },
    gruvbox: {
        name: 'Gruvbox', family: 'classic', tone: 'dark',
        background: '#282828', foreground: '#ebdbb2', cursor: '#ebdbb2', cursorAccent: '#282828',
        selectionBackground: '#504945',
        black: '#282828', red: '#cc241d', green: '#98971a', yellow: '#d79921',
        blue: '#458588', magenta: '#b16286', cyan: '#689d6a', white: '#a89984',
        brightBlack: '#928374', brightRed: '#fb4934', brightGreen: '#b8bb26',
        brightYellow: '#fabd2f', brightBlue: '#83a598', brightMagenta: '#d3869b',
        brightCyan: '#8ec07c', brightWhite: '#ebdbb2',
    },
    rosePine: {
        name: 'Rosé Pine', family: 'classic', tone: 'dark',
        background: '#191724', foreground: '#e0def4', cursor: '#e0def4', cursorAccent: '#191724',
        selectionBackground: '#403d52',
        black: '#26233a', red: '#eb6f92', green: '#31748f', yellow: '#f6c177',
        blue: '#9ccfd8', magenta: '#c4a7e7', cyan: '#ebbcba', white: '#e0def4',
        brightBlack: '#6e6a86', brightRed: '#eb6f92', brightGreen: '#31748f',
        brightYellow: '#f6c177', brightBlue: '#9ccfd8', brightMagenta: '#c4a7e7',
        brightCyan: '#ebbcba', brightWhite: '#e0def4',
    },
    shadesOfPurple: {
        name: 'Shades of Purple', family: 'classic', tone: 'dark',
        background: '#2d2b55', foreground: '#ffffff', cursor: '#fad000', cursorAccent: '#2d2b55',
        selectionBackground: '#915640',
        black: '#000000', red: '#ec3a37', green: '#3ad900', yellow: '#ffc600',
        blue: '#8f80ff', magenta: '#ff2c70', cyan: '#00c5c7', white: '#c7c7c7',
        brightBlack: '#8e89c0', brightRed: '#f05e5c', brightGreen: '#48ff00',
        brightYellow: '#fad000', brightBlue: '#b099ff', brightMagenta: '#ff7e9d',
        brightCyan: '#00e8e8', brightWhite: '#ffffff',
    },
    nightOwl: {
        name: 'Night Owl', family: 'classic', tone: 'dark',
        background: '#011627', foreground: '#d6deeb', cursor: '#80a4c2', cursorAccent: '#011627',
        selectionBackground: '#1d3b53',
        black: '#011627', red: '#ef5350', green: '#22da6e', yellow: '#addb67',
        blue: '#82aaff', magenta: '#c792ea', cyan: '#21c7a8', white: '#ffffff',
        brightBlack: '#637777', brightRed: '#ef5350', brightGreen: '#22da6e',
        brightYellow: '#ffeb95', brightBlue: '#82aaff', brightMagenta: '#c792ea',
        brightCyan: '#7fdbca', brightWhite: '#ffffff',
    },
    snazzy: {
        name: 'Snazzy', family: 'classic', tone: 'dark',
        background: '#282a36', foreground: '#eff0eb', cursor: '#979797', cursorAccent: '#282a36',
        selectionBackground: '#494b53',
        black: '#282a36', red: '#ff5c57', green: '#5af78e', yellow: '#f3f99d',
        blue: '#57c7ff', magenta: '#ff6ac1', cyan: '#9aedfe', white: '#eff0eb',
        brightBlack: '#8a8b95', brightRed: '#ff5c57', brightGreen: '#5af78e',
        brightYellow: '#f3f99d', brightBlue: '#57c7ff', brightMagenta: '#ff6ac1',
        brightCyan: '#9aedfe', brightWhite: '#f1f1f0',
    },
    ayuLight: {
        name: 'Ayu Light', family: 'classic', tone: 'light',
        background: '#fafafa', foreground: '#5c6773', cursor: '#c96a05', cursorAccent: '#fafafa',
        selectionBackground: '#bcd5f2',
        black: '#000000', red: '#f07178', green: '#86b300', yellow: '#f29718',
        blue: '#399ee6', magenta: '#a37acc', cyan: '#4dbdcb', white: '#abb0b6',
        // Keep Ayu Light's dark ANSI 90. A grey lighter than the body disappears under SGR 2.
        brightBlack: '#323232', brightRed: '#f07178', brightGreen: '#86b300',
        brightYellow: '#f29718', brightBlue: '#399ee6', brightMagenta: '#a37acc',
        brightCyan: '#4dbdcb', brightWhite: '#ffffff',
    },
    catppuccinLatte: {
        name: 'Catppuccin Latte', family: 'classic', tone: 'light',
        background: '#eff1f5', foreground: '#4c4f69', cursor: '#e64553', cursorAccent: '#eff1f5',
        selectionBackground: '#bcc0cc',
        black: '#5c5f77', red: '#d20f39', green: '#40a02b', yellow: '#df8e1d',
        blue: '#1e66f5', magenta: '#ea76cb', cyan: '#179299', white: '#acb0be',
        brightBlack: '#6c6f85', brightRed: '#d20f39', brightGreen: '#40a02b',
        brightYellow: '#df8e1d', brightBlue: '#1e66f5', brightMagenta: '#ea76cb',
        brightCyan: '#179299', brightWhite: '#bcc0cc',
    },
    solarizedLight: {
        name: 'Solarized Light', family: 'classic', tone: 'light',
        background: '#fdf6e3', foreground: '#586e75', cursor: '#586e75', cursorAccent: '#fdf6e3',
        selectionBackground: '#d5cdb6',
        black: '#073642', red: '#dc322f', green: '#859900', yellow: '#b58900',
        blue: '#268bd2', magenta: '#d33682', cyan: '#2aa198', white: '#eee8d5',
        // Solarized's base03 keeps ANSI 90 readable at half strength (SGR 2).
        brightBlack: '#002b36', brightRed: '#cb4b16', brightGreen: '#859900',
        brightYellow: '#b58900', brightBlue: '#268bd2', brightMagenta: '#6c71c4',
        brightCyan: '#2aa198', brightWhite: '#fdf6e3',
    },
};

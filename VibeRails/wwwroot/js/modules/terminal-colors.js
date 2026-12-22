// Colour helpers for the terminal: find highlights (terminal-find.js) and themes and the cursor
// (terminal-appearance.js). Colours are [r, g, b] arrays; text forms are parsed and printed here.

function parseHex(text) {
    const match = /^#([0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})$/i.exec(text);
    if (!match) return null;
    const digits = match[1].length === 3
        ? [...match[1]].map(digit => digit + digit).join('')
        : match[1].slice(0, 6);
    return [0, 2, 4].map(start => parseInt(digits.slice(start, start + 2), 16));
}

function parseRgb(text) {
    const match = /^rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})/i.exec(text);
    return match ? match.slice(1, 4).map(value => Math.min(255, Number(value))) : null;
}

/** [r, g, b] from a #rgb, #rrggbb, #rrggbbaa, rgb() or rgba() colour (alpha ignored); else null. */
export function parseTerminalColor(value) {
    if (typeof value !== 'string') return null;
    const text = value.trim();
    return parseHex(text) || parseRgb(text);
}

/** `weight` parts of `color` over `base`: 1 is all colour, 0 is all base. */
export function mixColors(color, base, weight) {
    return color.map((channel, index) => Math.round(channel * weight + base[index] * (1 - weight)));
}

export function toHexColor(rgb) {
    return `#${rgb.map(channel => channel.toString(16).padStart(2, '0')).join('')}`;
}

/**
 * The most see-through color that, painted over `base`, gives `color`, as #rrggbbaa. Whatever else lies
 * under it shows through as much as it can. Never quite solid (254 of 255).
 */
export function overlayColor(color, base) {
    const cover = color.map((channel, index) => {
        const room = channel > base[index] ? 255 - base[index] : base[index];
        return room ? Math.abs(channel - base[index]) / room : 0;
    });
    const alpha = Math.min(254, Math.max(1, Math.ceil(Math.max(...cover) * 255)));
    const paint = color.map((channel, index) =>
        Math.min(255, Math.max(0, Math.round(base[index] + (channel - base[index]) * 255 / alpha))));
    return toHexColor([...paint, alpha]);
}

function luminance(rgb) {
    const [red, green, blue] = rgb.map((channel) => {
        const value = channel / 255;
        return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
    });
    return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
}

/** WCAG contrast of two colours, from 1 (the same) to 21 (black on white). */
export function contrastRatio(first, second) {
    const [darker, lighter] = [luminance(first), luminance(second)].sort((a, b) => a - b);
    return (lighter + 0.05) / (darker + 0.05);
}

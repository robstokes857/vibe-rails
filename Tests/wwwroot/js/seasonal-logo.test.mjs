import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import {
    NEW_YEAR_LOGO_YEARS, applySeasonalLogo, installSeasonalLogo, msUntilNextLocalDay, seasonalLogoName, seasonalLogoSrc
} from '../../../VibeRails/wwwroot/js/modules/seasonal-logo.js';

const wwwroot = new URL('../../../VibeRails/wwwroot/', import.meta.url);
const seasonalDir = new URL('assets/img/seasonal/', wwwroot);
const day = (year, month, date, hour = 12) => new Date(year, month - 1, date, hour);

test('the dates in LOGOS.md pick the logos it lists (VB-GLCQD-486)', () => {
    const cases = [
        [day(2026, 12, 25), 'christmas'],
        [day(2026, 12, 26), 'new-year-2027'],
        [day(2026, 12, 31, 23), 'new-year-2027'],
        [day(2027, 1, 1, 0), 'new-year-2027'],
        [day(2027, 1, 31), 'new-year-2027'],
        [day(2027, 2, 1), 'valentines'],
        [day(2027, 2, 14), 'valentines'],
        [day(2027, 2, 15), null],
        [day(2028, 2, 29), null],
        [day(2027, 3, 17), 'st-patricks'],
        [day(2027, 3, 18), null],
        [day(2027, 5, 31), null],
        [day(2027, 6, 1), 'independence-day'],
        [day(2027, 7, 4, 23), 'independence-day'],
        [day(2027, 7, 5), null],
        [day(2027, 9, 30), null],
        [day(2027, 10, 31, 23), 'halloween'],
        [day(2027, 11, 30), 'thanksgiving'],
        [day(2027, 12, 1), 'christmas'],
    ];
    for (const [date, expected] of cases) {
        assert.equal(seasonalLogoName(date, [2027]), expected, date.toDateString());
    }
});

test('a year without a New Year\'s file keeps Christmas in late December and the normal logo in January', () => {
    assert.equal(seasonalLogoName(day(2027, 12, 26), [2027]), 'christmas');
    assert.equal(seasonalLogoName(day(2027, 12, 31), [2027]), 'christmas');
    assert.equal(seasonalLogoName(day(2028, 1, 15), [2027]), null);
    assert.equal(seasonalLogoName(day(2027, 12, 26), [2027, 2028]), 'new-year-2028');
    assert.equal(seasonalLogoName(day(2028, 1, 15), [2027, 2028]), 'new-year-2028');
    assert.equal(seasonalLogoName(day(2027, 1, 15), []), null);
});

test('every logo the chooser can pick ships as SVG and PNG', () => {
    const files = new Set(readdirSync(seasonalDir));
    const names = new Set();
    for (let date = day(2026, 1, 1); date.getFullYear() < 2029; date = day(date.getFullYear(), date.getMonth() + 1, date.getDate() + 1)) {
        const name = seasonalLogoName(date);
        if (name) names.add(name);
    }
    assert.ok(names.has('christmas') && names.has('new-year-2027'));
    for (const name of names) {
        assert.ok(files.has(`logo-${name}.svg`) && files.has(`logo-${name}.png`), `logo-${name} is missing a file`);
    }
});

test('NEW_YEAR_LOGO_YEARS lists exactly the New Year\'s files', () => {
    const years = readdirSync(seasonalDir)
        .map(file => /^logo-new-year-(\d{4})\.(?:svg|png)$/.exec(file)?.[1])
        .filter(Boolean)
        .map(Number);
    assert.deepEqual([...new Set(years)].sort(), [...NEW_YEAR_LOGO_YEARS].sort());
});

test('a seasonal file stands in for the normal logo of the same type', () => {
    assert.equal(seasonalLogoSrc('assets/img/logo.png', 'christmas'), 'assets/img/seasonal/logo-christmas.png');
    assert.equal(seasonalLogoSrc('/assets/img/logo.svg', 'new-year-2027'), '/assets/img/seasonal/logo-new-year-2027.svg');
    assert.equal(seasonalLogoSrc('assets/img/logo.png', null), 'assets/img/logo.png');
});

test('the next pick waits until just after local midnight', () => {
    assert.equal(msUntilNextLocalDay(new Date(2026, 11, 31, 23, 59, 0)), 61_000);
    assert.equal(msUntilNextLocalDay(new Date(2027, 0, 1, 0, 0, 0)), 24 * 60 * 60 * 1000 + 1000);
});

test('the nav brand button and the Git Guard bar are marked, and both start as the normal logo', () => {
    const html = readFileSync(new URL('index.html', wwwroot), 'utf8');
    const marked = [...html.matchAll(/<img\b[^>]*\bdata-brand-logo\b[^>]*>/g)].map(match => match[0]);
    assert.equal(marked.length, 2);
    for (const img of marked) assert.match(img, /src="assets\/img\/logo\.png"/);
    assert.ok(existsSync(new URL('assets/img/logo.png', wwwroot)));
});

function fakeDocument(...sources) {
    const listeners = new Map();
    const images = sources.map(src => {
        const attributes = { src, alt: 'Vibe Rails logo' };
        const handlers = new Map();
        return {
            dataset: {},
            getAttribute: name => attributes[name],
            setAttribute: (name, value) => { attributes[name] = value; },
            addEventListener: (type, handler) => handlers.set(type, handler),
            fire: type => handlers.get(type)?.(),
        };
    });
    return {
        hidden: false,
        images,
        querySelectorAll: () => images,
        addEventListener: (type, handler) => listeners.set(type, handler),
        removeEventListener: (type, handler) => { if (listeners.get(type) === handler) listeners.delete(type); },
        fire: type => listeners.get(type)?.(),
        listening: type => listeners.has(type),
    };
}

test('installSeasonalLogo swaps the src, picks again when the page is shown and keeps the alt text', () => {
    let now = day(2026, 12, 25);
    const doc = fakeDocument('assets/img/logo.png', 'assets/img/logo.png');
    const stop = installSeasonalLogo(doc, () => now);
    try {
        for (const img of doc.images) {
            assert.equal(img.getAttribute('src'), 'assets/img/seasonal/logo-christmas.png');
            assert.equal(img.getAttribute('alt'), 'Vibe Rails logo');
        }
        now = day(2027, 2, 20);
        doc.fire('visibilitychange');
        for (const img of doc.images) assert.equal(img.getAttribute('src'), 'assets/img/logo.png');
    } finally {
        stop();
    }
    assert.equal(doc.listening('visibilitychange'), false);
});

test('a seasonal file that fails to load leaves the normal logo for the rest of the page', () => {
    const now = day(2027, 10, 31);
    const doc = fakeDocument('assets/img/logo.png');
    const stop = installSeasonalLogo(doc, () => now);
    try {
        const [img] = doc.images;
        assert.equal(img.getAttribute('src'), 'assets/img/seasonal/logo-halloween.png');
        img.fire('error');
        assert.equal(img.getAttribute('src'), 'assets/img/logo.png');
        doc.fire('visibilitychange');
        assert.equal(img.getAttribute('src'), 'assets/img/logo.png');
        img.fire('error');
        assert.equal(img.getAttribute('src'), 'assets/img/logo.png');
    } finally {
        stop();
    }
});

test('applySeasonalLogo dresses a template clone and keeps its normal logo for later days', () => {
    const clone = fakeDocument('assets/img/logo.png');
    const [img] = clone.images;
    applySeasonalLogo(clone, day(2026, 12, 26));
    assert.equal(img.getAttribute('src'), 'assets/img/seasonal/logo-new-year-2027.png');
    applySeasonalLogo(clone, day(2027, 2, 1));
    assert.equal(img.getAttribute('src'), 'assets/img/seasonal/logo-valentines.png');
    assert.equal(img.dataset.normalSrc, 'assets/img/logo.png');
    applySeasonalLogo(clone, day(2027, 4, 1));
    assert.equal(img.getAttribute('src'), 'assets/img/logo.png');
});

test('app.cloneTemplate applies the seasonal logo to every clone', () => {
    const app = readFileSync(new URL('app.js', wwwroot), 'utf8');
    const body = app.slice(app.indexOf('    cloneTemplate(id) {'), app.indexOf('    bindAction('));
    assert.match(body, /applySeasonalLogo\(fragment\);\s*return fragment;/);
    assert.match(app, /installSeasonalLogo\(\);\s*window\.app = new VibeControlApp\(\);/);
});

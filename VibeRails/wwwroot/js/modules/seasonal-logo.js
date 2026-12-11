// The brand mark's holiday version (VB-GLCQD-486). assets/img/LOGOS.md holds the dates and rules;
// the files sit in assets/img/seasonal/ next to the normal logo, same canvas and same alpaca.

/** Years with a New Year's logo in assets/img/seasonal/. Add a year when its files are added. */
export const NEW_YEAR_LOGO_YEARS = Object.freeze([2027]);

// First and last day of each range, both included, as month * 100 + day. New Year's is handled
// separately because it crosses the year end and needs that year's file.
const SEASONS = Object.freeze([
    [201, 214, 'valentines'],
    [301, 317, 'st-patricks'],
    [601, 704, 'independence-day'],
    [1001, 1031, 'halloween'],
    [1101, 1130, 'thanksgiving'],
    [1201, 1225, 'christmas'],
]);

/**
 * The seasonal logo for a local date (`christmas`, `new-year-2027`, …), or null for the normal logo.
 * December 26 to January 31 is New Year's with the coming year's file. Without that file, late
 * December stays Christmas and January gets the normal logo; an earlier year's file is never used.
 */
export function seasonalLogoName(date, newYearYears = NEW_YEAR_LOGO_YEARS) {
    const year = date.getFullYear();
    const monthDay = (date.getMonth() + 1) * 100 + date.getDate();
    if (monthDay <= 131) return newYearYears.includes(year) ? `new-year-${year}` : null;
    if (monthDay >= 1226) return newYearYears.includes(year + 1) ? `new-year-${year + 1}` : 'christmas';
    return SEASONS.find(([from, through]) => from <= monthDay && monthDay <= through)?.[2] ?? null;
}

/** The seasonal file standing in for a normal logo path such as `assets/img/logo.png`. */
export function seasonalLogoSrc(normalSrc, name) {
    return name ? normalSrc.replace(/logo\.(png|svg)$/, `seasonal/logo-${name}.$1`) : normalSrc;
}

/** Milliseconds from `now` to one second after the next local midnight. */
export function msUntilNextLocalDay(now) {
    const tomorrow = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1);
    return tomorrow.getTime() - now.getTime() + 1000;
}

// Remembers the normal logo and, if the seasonal file fails to load, puts it back for good.
function prepare(img) {
    if (img.dataset.normalSrc) return;
    img.dataset.normalSrc = img.getAttribute('src');
    img.addEventListener('error', () => {
        const src = img.getAttribute('src');
        if (src === img.dataset.normalSrc) return;
        img.dataset.failedSrc = src;
        img.setAttribute('src', img.dataset.normalSrc);
    });
}

/**
 * Sets every `img[data-brand-logo]` under `root` (a document, element or template clone) to the
 * logo for `date`. Only the `src` changes; the alt text and size stay.
 */
export function applySeasonalLogo(root, date = new Date()) {
    const name = seasonalLogoName(date);
    for (const img of root.querySelectorAll('img[data-brand-logo]')) {
        prepare(img);
        const seasonal = seasonalLogoSrc(img.dataset.normalSrc, name);
        const src = seasonal === img.dataset.failedSrc ? img.dataset.normalSrc : seasonal;
        if (img.getAttribute('src') !== src) img.setAttribute('src', src);
    }
}

/**
 * Shows today's logo in the page, then picks again after local midnight and whenever the page
 * becomes visible, so a dashboard left open for days still changes. Brand marks that arrive later
 * in a template clone get theirs from `applySeasonalLogo` in `app.cloneTemplate`. Returns a
 * function that stops the updates.
 */
export function installSeasonalLogo(doc = document, clock = () => new Date()) {
    let timer = null;
    const apply = () => {
        const now = clock();
        applySeasonalLogo(doc, now);
        clearTimeout(timer);
        timer = setTimeout(apply, msUntilNextLocalDay(now));
    };
    const onVisibility = () => { if (!doc.hidden) apply(); };

    doc.addEventListener('visibilitychange', onVisibility);
    apply();
    return () => {
        clearTimeout(timer);
        doc.removeEventListener('visibilitychange', onVisibility);
    };
}

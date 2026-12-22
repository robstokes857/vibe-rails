import test from 'node:test';
import assert from 'node:assert/strict';
import { createEnglishSpeller } from '../../../VibeRails/wwwroot/assets/spellcheck/english.js';
import { spellingWords, findMisspellings, normalizeSpellingWord, topSuggestions } from '../../../VibeRails/wwwroot/js/modules/board-spelling-words.js';

const speller = createEnglishSpeller();
test('offline English dictionary checks inflections, contractions and useful suggestions', () => {
    assert.deepEqual(findMisspellings("The descriptions aren't saved. Monday Robert English. This is mispelled.", speller).map(x => x.word), ['mispelled']);
    assert.ok(speller.suggest('mispelled').includes('misspelled'));
    assert.equal(normalizeSpellingWord('Isn’t'), "isn't");
});

test('swapped letters and missing apostrophes are suggested before other near words', () => {
    for (const [typo, fix] of [['od', 'do'], ['ot', 'to'], ['fo', 'of'], ['si', 'is'], ['adn', 'and'], ['teh', 'the'],
        ['taht', 'that'], ['waht', 'what'], ['yuo', 'you'], ['wrod', 'word'], ['dont', "don't"], ['isnt', "isn't"]]) {
        const suggestions = topSuggestions(typo, speller);
        assert.equal(suggestions[0], fix, `${typo}: ${suggestions}`);
        assert.ok(suggestions.length <= 5);
        assert.equal(new Set(suggestions).size, suggestions.length);
    }
    // Every other word keeps the dictionary's own order, and nothing it withholds is added.
    assert.deepEqual(topSuggestions('speling', speller), speller.suggest('speling').slice(0, 5));
    assert.deepEqual(topSuggestions('quuxword', speller), []);
    assert.ok(speller.correct('shit') && !topSuggestions('hsit', speller, 50).includes('shit'));
});

test('Markdown exclusions preserve UTF-16 offsets and leave link labels as prose', () => {
    const source = '🙂 An errror. [mispelled](https://zzzz.invalid/path)\n'
        + '`inlineerrror` ``another ` errror``\n```js\nfencederrror\n```\n'
        + '~~~\nothererrror\n~~~\n    indentederrror\n\tmoreerrror\n'
        + '@src/zzzz.cs @"src/path with errror.cs" !VB-123 #abcdead\n'
        + 'https://zzzz.invalid user@zzzz.invalid www.zzzz.invalid\n'
        + 'snake_case camelCase PascalCase README VB-123 thing.cs\n'
        + '<img src="zzzz" onerror="zzzz"> lasttt';
    const words = findMisspellings(source, speller);
    assert.deepEqual(words.map(x => x.word), ['errror', 'mispelled', 'lasttt']);
    for (const { word, start, end } of words) assert.equal(source.slice(start, end), word);
});

test('unfinished code fences and inline code are not checked', () => {
    assert.deepEqual(spellingWords('valid\n```js\nunfinishederrro'), [{ word: 'valid', start: 0, end: 5 }]);
    assert.deepEqual(spellingWords('valid `unfinishederrro'), [{ word: 'valid', start: 0, end: 5 }]);
});

test('accepted words are case insensitive and repeated checks are bounded by unique words', () => {
    let checks = 0;
    const fake = { correct: () => { checks++; return false; } };
    const source = 'mispelled Mispelled mispelled customword';
    assert.equal(findMisspellings(source, fake, new Set(['customword'])).length, 3);
    assert.equal(checks, 2); // Two case-sensitive forms, regardless of how often each repeats.
});

test('large descriptions and long code markers do not change source positions', () => {
    const source = 'word '.repeat(19000) + '\n' + '`'.repeat(4000) + '\nerrror';
    const errors = findMisspellings(source, speller);
    assert.deepEqual(errors.map(x => x.word), []); // The final fence is intentionally still open.
});

test('embedded backtick runs at the description limit are checked in bounded time', () => {
    // F1: the former inline regex took about five seconds on this 100,000-char
    // input. Keep a generous budget for CI; the scanner normally takes milliseconds.
    const source = 'a' + '`'.repeat(99998) + 'x';
    const started = performance.now();
    assert.deepEqual(spellingWords(source), []);
    assert.ok(performance.now() - started < 2000, 'Inline-code scan stalled the UI');
});

test('unfinished fence lines at the description limit are checked in bounded time', () => {
    for (const marker of ['`', '~']) {
        const source = marker.repeat(99999) + 'x';
        const started = performance.now();
        assert.deepEqual(spellingWords(source), []);
        // The former fence regex took seconds before reaching the inline scanner.
        assert.ok(performance.now() - started < 1000, 'Fence scan stalled the UI');
    }
});

test('fences mask unfinished final lines and close only with matching sufficient runs', () => {
    for (const marker of ['`', '~']) {
        const fence = marker.repeat(4);
        const otherFence = (marker === '`' ? '~' : '`').repeat(4);
        const source = `🙂 before\r\n   ${fence}lang\r\ninside\r\n${marker.repeat(3)}\r\n`
            + `stillinside\r\n${otherFence}\r\nalsocode\r\n  ${fence}${marker}\r\nafter`;
        const words = spellingWords(source);
        assert.deepEqual(words.map(item => item.word), ['before', 'after']);
        for (const { word, start, end } of words) assert.equal(source.slice(start, end), word);
        assert.deepEqual(spellingWords(`valid\n   ${fence}unfinished`), [{ word: 'valid', start: 0, end: 5 }]);
        assert.deepEqual(spellingWords(`valid\n${fence}\nunfinished`), [{ word: 'valid', start: 0, end: 5 }]);
    }
});

test('same-line backtick pairs leave trailing prose available for spelling', () => {
    for (const length of [3, 4]) {
        for (const ending of ['', '\n']) {
            const ticks = '`'.repeat(length);
            const source = `${ticks}code${ticks} mispelled${ending}`;
            const start = source.indexOf('mispelled');
            assert.deepEqual(findMisspellings(source, speller), [{ word: 'mispelled', start, end: start + 9 }]);
        }
    }
});

test('inline delimiters match exact run lengths and preserve prose offsets after code', () => {
    const source = 'before ``code `inside` code`` after\r\nnext `unfinished\r\nlast';
    const words = spellingWords(source);
    assert.deepEqual(words.map(item => item.word), ['before', 'after', 'next', 'last']);
    for (const { word, start, end } of words) assert.equal(source.slice(start, end), word);
    const mismatched = 'before ``code ` still code`` after';
    assert.deepEqual(spellingWords(mismatched).map(item => item.word), ['before', 'after']);
});

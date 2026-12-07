import test from 'node:test';
import assert from 'node:assert/strict';
import { shortCardKey, cardSearchText } from '../../../VibeRails/wwwroot/js/modules/board-card-label.js';
import { CARD_ID, findBoardReferenceToken } from '../../../VibeRails/wwwroot/js/modules/board-references.js';

test('five through ten random characters retain shorthand, search and reference boundaries', () => {
    for (const length of [5, 6, 10]) {
        const key = `VB-${'A'.repeat(length)}-42`;
        assert.equal(shortCardKey(key), 'VB-42');
        assert.equal(shortCardKey(key.toLowerCase()), 'vb-42');
        assert.ok(cardSearchText({ key }).includes('VB-42'));
        assert.equal(CARD_ID.test(key), true);
        const text = `See !${key} next`;
        assert.equal(findBoardReferenceToken(text, text.length), null);
    }
    assert.equal(shortCardKey('VB-42'), 'VB-42');
    assert.equal(CARD_ID.test('VB-42'), true);
});

test('malformed or oversized extensions are not shortened or recognized as complete keys', () => {
    for (const key of ['VB-ABCD-42', `VB-${'A'.repeat(11)}-42`,
        `VB-${'A'.repeat(20)}-123456789`, 'VB-ABCDE_-42']) {
        assert.equal(shortCardKey(key), key);
        assert.equal(CARD_ID.test(key), false);
    }
    assert.equal(CARD_ID.test(`ABCDEFGH-${'A'.repeat(10)}-2147483647`), true);
});

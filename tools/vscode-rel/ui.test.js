'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');

test('図の配置は入力を左、出力を右に置き、重ならず、輪があっても終わる', async () => {
    const { 層に配置 } = await import('./ui/layout.js');
    const 節々 = ['出力', '左', '右', '結合', '孤立'].map(id => ({ id, 幅: 100, 高さ: 40 }));
    const { 置き場, 線, 幅, 高さ } = 層に配置(節々, [
        { from: '左', to: '結合' }, { from: '右', to: '結合' }, { from: '結合', to: '出力' }, { from: '出力', to: '左' }, { from: '無い', to: '左' }, { from: '左', to: '左' }
    ]);
    assert.equal(置き場.size, 5);
    assert.equal(線.length, 4);
    assert.ok(new Set([...置き場.values()].map(({ x, y }) => x + ',' + y)).size === 5);
    assert.ok([...置き場.values()].every(({ x, y }) => x >= 0 && y >= 0 && x + 100 <= 幅 && y + 40 <= 高さ));
    const 直線 = 層に配置(節々, [{ from: '左', to: '結合' }, { from: '結合', to: '出力' }]).置き場;
    assert.ok(直線.get('左').x < 直線.get('結合').x && 直線.get('結合').x < 直線.get('出力').x);
    assert.deepEqual(層に配置([], []).置き場.size, 0);
    const 深い = Array.from({ length: 20000 }, (_, id) => ({ id, 幅: 1, 高さ: 1 }));
    assert.equal(層に配置(深い, 深い.slice(1).map(({ id }) => ({ from: id - 1, to: id }))).置き場.size, 20000);
});

test('時刻までの件数・中央値・時間の文を正しく読む', async () => {
    const { までの件数, 中央値, ミリ秒 } = await import('./ui/layout.js');
    assert.deepEqual([-1, 0, 5, 9].map(t => までの件数([0, 5, 5, 8], t)), [0, 1, 3, 4]);
    assert.deepEqual([中央値([]), 中央値([3]), 中央値([4, 1, 3]), 中央値([4, 1])], [null, 3, 3, 2.5]);
    assert.deepEqual(['00:00:00.1410005', '1.00:00:01', '-00:00:01', '不明', null].map(文 => ミリ秒(文)?.toFixed(4)), ['141.0005', '86401000.0000', '-1000.0000', undefined, undefined]);
});

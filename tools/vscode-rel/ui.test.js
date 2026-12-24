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

/** 画面の部品が使う範囲だけの、とても小さい DOM。 */
class 仮の要素 {
    constructor(種類) {
        this.種類 = 種類;
        this.子 = [];
        this.classList = { add() {} };
        this.style = {};
    }
    addEventListener() {}
    setAttribute() {}
    append(...子) { this.子.push(...子); }
    replaceChildren(...子) { this.子 = 子; }
    get 全部() { return this.子.flatMap(子 => 子 instanceof 仮の要素 ? [子, ...子.全部] : []); }
    get 文() { return [this.textContent, ...this.子.map(子 => 子 instanceof 仮の要素 ? 子.文 : String(子))].filter(Boolean).join(' '); }
}

test('手続きは引数・戻り値・本文を出し、実行ボタンを出さない。関数には実行ボタンを出す', async () => {
    const 前 = [globalThis.document, globalThis.chrome];
    globalThis.document = { createElement: 種類 => new 仮の要素(種類) };
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    try {
        const { 画面 } = await import('./ui/views/data.js');
        const 描く = async (種類, 詳細) => {
            const 場所 = new 仮の要素('div');
            await 画面.対象.描く(場所, { 名: 'dbo.物', id: '物', 種類 }, {
                DB: async () => ({ id: 'db:1', name: 'Shop', version: 1 }),
                要求: async () => ({ columns: [], keyMembers: [], parameters: [{ name: 'minimum', type: 'System.Int32' }], ...詳細 })
            });
            return { 文: 場所.文, ボタン: 場所.全部.filter(({ 種類: 名 }) => 名 === 'button').map(({ 文 }) => 文) };
        };
        const 手続き = await 描く('StoredProcedure', { returnType: 'System.Int64', viewSource: { originalCSharp: 'public long CountRows(int minimum)=>0;' } });
        assert.deepEqual(手続き.ボタン, []);
        assert.match(手続き.文, /実行できません.*引数.*minimum.*System\.Int32.*戻り値.*System\.Int64.*元の C#.*CountRows/s);
        assert.match((await 描く('StoredProcedure', { returnType: undefined, parameters: [] })).文, /引数 ありません。 戻り値 なし/);
        assert.deepEqual((await 描く('ScalarFunction', { returnType: 'System.Int32' })).ボタン, ['実行']);
    } finally {
        [globalThis.document, globalThis.chrome] = 前;
    }
});

// 関係図の計算(置き場所・線・列の対応)を、画面なしで確かめる。
const test = require('node:test');
const assert = require('node:assert/strict');

// 画面の部品は、読み込んだときに IDE からの知らせを待ち始める。
globalThis.addEventListener ??= () => { };

const 列 = (name, type = 'int', primaryKey = false) => ({ name, type, primaryKey });
const 表 = (path, columns, relations = []) => ({ path, columns, relations });
const 重なる = (左, 右) => 左.x < 右.x + 右.幅 && 右.x < 左.x + 左.幅 && 左.y < 右.y + 右.高さ && 右.y < 左.y + 左.高さ;
const 置いた箱 = (箱々, 置き場) => 箱々.map(箱 => ({ ...箱, ...置き場.get(箱.id) }));
function 重ならない(箱々) {
    箱々.forEach((左, 番号) => 箱々.slice(番号 + 1).forEach(右 => assert.ok(!重なる(左, 右), `${左.id} と ${右.id} が重なる`)));
}

test('表は重ならずに並び、高い段は分け、線のない表は折り返す', async () => {
    const { 表を置く } = await import('./ui/layout.js');
    assert.equal(表を置く([], []).size, 0);
    const 木 = Array.from({ length: 120 }, (_, 番号) => ({ id: 'T' + 番号, 幅: 210, 高さ: 296 }));
    const 木の線 = 木.slice(1).map((箱, 番号) => ({ from: 'T' + (番号 >> 2), to: 箱.id }));
    const 並び = 置いた箱(木, 表を置く(木, 木の線));
    重ならない(並び);
    assert.ok(Math.max(...並び.map(箱 => 箱.y + 箱.高さ)) < 4000);
    const 孤立 = Array.from({ length: 40 }, (_, 番号) => ({ id: 'T' + 番号, 幅: 210, 高さ: 208 }));
    const 格子 = 置いた箱(孤立, 表を置く(孤立, []));
    重ならない(格子);
    assert.ok(Math.max(...格子.map(箱 => 箱.y + 箱.高さ)) < 2000);
});

test('決まった位置の表は動かさず、残りはそれを避けて置く', async () => {
    const { 表を置く } = await import('./ui/layout.js');
    const 箱々 = ['親', '子', '別'].map(id => ({ id, 幅: 210, 高さ: 100 }));
    const 決まった = new Map([['親', { x: 0, y: 0 }]]);
    const 場 = 表を置く(箱々, [{ from: '親', to: '子' }], 決まった);
    assert.deepEqual(場.get('親'), { x: 0, y: 0 });
    重ならない(置いた箱(箱々, 場));
    // 線が増えても、前の位置を渡せば動かない。
    const 次 = 表を置く([...箱々, { id: '新', 幅: 210, 高さ: 100 }], [{ from: '親', to: '子' }, { from: '別', to: '子' }], 場);
    箱々.forEach(({ id }) => assert.deepEqual(次.get(id), 場.get(id)));
    重ならない(置いた箱([...箱々, { id: '新', 幅: 210, 高さ: 100 }], 次));
});

test('線はほかの表を横切らず、縦と横だけで両端の列に付く', async () => {
    const { 線を通す, 横切る数え方 } = await import('./ui/layout.js');
    const 箱々 = new Map([['左', { x: 0, y: 0, 幅: 210, 高さ: 200 }], ['間', { x: 300, y: 0, 幅: 210, 高さ: 200 }], ['右', { x: 600, y: 0, 幅: 210, 高さ: 200 }], ['下', { x: 40, y: 260, 幅: 210, 高さ: 200 }]]);
    const 辺々 = [{ 元: '左', 先: '右', 元の縦: 41, 先の縦: 41 }, { 元: '左', 先: '下', 元の縦: 63, 先の縦: 301 }, { 元: '左', 先: '左', 元の縦: 85, 先の縦: 41 }, { 元: '下', 先: '左', 元の縦: 323, 先の縦: 41 }, { 元: '左', 先: '左', 元の縦: 41, 先の縦: 41 }];
    線を通す(箱々, 辺々).forEach((点々, 番号) => {
        const { 元, 先, 元の縦 } = 辺々[番号];
        assert.equal(横切る数え方(箱々)(点々, 元, 先), 0, 番号 + ': ' + JSON.stringify(点々));
        点々.slice(1).forEach(([x, y], 位置) => assert.ok(x === 点々[位置][0] || y === 点々[位置][1]));
        assert.ok(点々.flat().every(値 => 値 >= 0), '図の外へ出る');
        assert.equal(点々[0][1], 元の縦);
        assert.ok([箱々.get(元).x, 箱々.get(元).x + 210].includes(点々[0][0]) && [箱々.get(先).x, 箱々.get(先).x + 210].includes(点々.at(-1)[0]));
    });
});

test('同じ表の間の線は、縦の道が重ならない', async () => {
    const { 線を通す } = await import('./ui/layout.js');
    const 箱々 = new Map([['子', { x: 0, y: 0, 幅: 210, 高さ: 200 }], ['親', { x: 300, y: 100, 幅: 210, 高さ: 200 }]]);
    const 線々 = 線を通す(箱々, [41, 63, 85].map(元の縦 => ({ 元: '子', 先: '親', 元の縦, 先の縦: 141 })));
    assert.equal(new Set(線々.map(点々 => 点々[1][0])).size, 3);
    // 一部だけ引き直すときも、残した線の道を避ける。
    const [引き直した] = 線を通す(箱々, [{ 元: '子', 先: '親', 元の縦: 41, 先の縦: 141 }], 線々.slice(1));
    assert.ok(線々.slice(1).every(点々 => Math.abs(点々[1][0] - 引き直した[1][0]) >= 5));
});

test('角を丸めても、線の両端は動かない', async () => {
    const { 道の文字 } = await import('./ui/layout.js');
    assert.equal(道の文字([[0, 0], [10, 0], [10, 20], [30, 20]], 4), 'M0 0L6 0Q10 0 10 4L10 16Q10 20 14 20L30 20');
    assert.equal(道の文字([[0, 5], [10, 5], [10, 5], [30, 5]]), 'M0 5L30 5');
});

test('列の対応は、分かる物だけを選び、違う列を黙って選ばない', async () => {
    const { 対応を決める } = await import('./ui/views/design.js');
    const 選んだ = (...引数) => 対応を決める(...引数).map(項目 => 項目.先 + '=' + 項目.値);
    const 客 = 表('Sales.Customers', [列('Id', 'int', true), 列('Name', 'string'), 列('ParentId', 'int?')]);
    const 注文 = 表('Sales.Orders', [列('Id', 'int', true), 列('BillTo'), 列('CustomerId')]);
    const 明細 = 表('Sales.Lines', [列('OrderId', 'int', true), 列('No', 'int', true)]);
    const 注記 = 表('Sales.Notes', [列('Id', 'int', true), 列('OrderId'), 列('LineNo'), 列('No')]);
    assert.deepEqual(選んだ(注文, 客, 'BillTo'), ['Id=BillTo']);
    assert.deepEqual(選んだ(注文, 客), ['Id=CustomerId']);
    // 型の合わない列を引いても、Id と Id を勝手に組にしない。
    assert.deepEqual(選んだ(客, 注文, 'Name'), ['Id=']);
    assert.deepEqual(選んだ(注記, 明細, 'OrderId'), ['OrderId=OrderId', 'No=LineNo']);
    assert.deepEqual(選んだ(表('Extra', [列('Id', 'int', true), 列('OrderId'), 列('No')]), 明細), ['OrderId=OrderId', 'No=No']);
    assert.deepEqual(選んだ(注記, 明細, 'LineNo', 'No'), ['OrderId=OrderId', 'No=LineNo']);
    // 自分の表への参照では、主キーの列そのものを候補にしない。
    assert.deepEqual(対応を決める(客, 客, 'ParentId')[0].候補, ['ParentId']);
});

test('落とせない所と足せない理由を、具体的な文で返す', async () => {
    const { 落とせるか, 足せない理由, 対応を決める } = await import('./ui/views/design.js');
    const 客 = 表('Customers', [列('Id', 'int', true), 列('Name', 'global::System.String'), 列('ParentId', 'int?')]);
    const 注文 = 表('Orders', [列('Id', 'int', true), 列('BillTo'), 列('Other')], [{ name: 'FK_Bill', referencedTable: 'Customers', columns: ['BillTo'], referencedColumns: ['Id'] }]);
    const 鍵なし = 表('Logs', [列('Text', 'string')]);
    assert.equal(落とせるか(undefined, 'BillTo', 客).可, false);
    assert.equal(落とせるか(注文, '旧列', 客).可, false);
    assert.equal(落とせるか(注文, 'BillTo', { ...客, usesRelation: true }).可, false);
    assert.equal(落とせるか(注文, 'BillTo', 客, 'Id').可, true);
    assert.equal(落とせるか(客, 'ParentId', 客, undefined), null);
    assert.equal(落とせるか(客, 'ParentId', 客, 'ParentId'), null);
    assert.equal(落とせるか(客, 'ParentId', 客, 'Id').可, true);
    assert.deepEqual(落とせるか(客, 'Name', 注文), { 可: false, 文: 'Orders の主キーに、String 型の列がありません。' });
    assert.equal(落とせるか(注文, 'BillTo', 鍵なし).可, false);
    const 理由 = (子, 親, 最初, 名) => 足せない理由([客, 注文, 鍵なし], 子, 親, 対応を決める(子, 親, 最初), 名);
    assert.equal(理由(注文, 客, 'Other', 'FK_New'), '');
    assert.match(理由(注文, 客, 'Other', ''), /名前を入力/);
    assert.match(理由(注文, 客, 'Other', 'FK_Bill'), /もうあります/);
    assert.match(理由(注文, 客, 'BillTo', 'FK_New'), /もうあります/);
    assert.match(理由(注文, 客, undefined, 'FK_New'), /選んで/);
    assert.match(理由(鍵なし, 客, undefined, 'FK_New'), /同じ型の列が、Logs にありません/);
    assert.match(理由(注文, 鍵なし, 'BillTo', 'FK_New'), /主キーがありません/);
});

test('短い型は名前空間だけを消し、中の型と ? を残す', async () => {
    const { 短い型 } = await import('./ui/views/design.js');
    assert.deepEqual(['int?', 'global::System.String', 'global::System.Collections.Generic.List<global::System.String>', 'global::店.型.金額<int,string>?'].map(短い型), ['int?', 'String', 'List<String>', '金額<int,string>?']);
});

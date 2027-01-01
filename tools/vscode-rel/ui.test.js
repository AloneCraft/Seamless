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
        this.classList = { add() {}, remove() {}, toggle() {} };
        this.style = {};
    }
    addEventListener(名, 処理) { (this.処理 ??= {})[名] = 処理; }
    setAttribute() {}
    append(...子) { this.子.push(...子); }
    replaceChildren(...子) { this.子 = 子; }
    get 全部() { return this.子.flatMap(子 => 子 instanceof 仮の要素 ? [子, ...子.全部] : []); }
    get 文() { return [this.textContent, ...this.子.map(子 => 子 instanceof 仮の要素 ? 子.文 : String(子))].filter(Boolean).join(' '); }
}

test('手続きは引数・戻り値・本文を出し、実行ボタンを出さない。関数には実行ボタンを出す', async () => {
    const 前 = [globalThis.document, globalThis.chrome];
    globalThis.document = { createElement: 種類 => new 仮の要素(種類), createElementNS: (空間, 種類) => new 仮の要素(種類) };
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    try {
        const { 画面 } = await import('./ui/views/data.js');
        const 描く = async (種類, 詳細) => {
            const 場所 = new 仮の要素('div');
            await 画面.対象.描く(場所, { 名: 'dbo.物', id: '物', 種類 }, {
                DB: async () => ({ id: 'db:1', name: 'Shop', version: 1 }),
                要求: async () => ({ columns: [], keyMembers: [], parameters: [{ name: 'minimum', type: 'System.Int32' }], ...詳細 })
            });
            return { 文: 場所.文, ボタン: 場所.全部.filter(({ 種類: 名 }) => 名 === 'button').map(({ 文, title }) => 文 || title) };
        };
        const 手続き = await 描く('StoredProcedure', { returnType: 'System.Int64', viewSource: { originalCSharp: 'public long CountRows(int minimum)=>0;' } });
        assert.deepEqual(手続き.ボタン, ['定義を開く']);
        assert.match(手続き.文, /実行できません.*引数.*minimum.*int.*戻り値.*long.*元の C#.*CountRows/s);
        assert.match((await 描く('StoredProcedure', { returnType: undefined, parameters: [] })).文, /引数 ありません。 戻り値 なし/);
        assert.deepEqual((await 描く('ScalarFunction', { returnType: 'System.Int32' })).ボタン, ['実行', '定義を開く']);
    } finally {
        [globalThis.document, globalThis.chrome] = 前;
    }
});

test('表の末尾の空の行に値を入れると追加分になり、次の空の行が下に出る', async () => {
    const 前 = [globalThis.document, globalThis.chrome];
    globalThis.document = { createElement: 種類 => new 仮の要素(種類), createElementNS: (空間, 種類) => new 仮の要素(種類), createDocumentFragment: () => new 仮の要素('fragment') };
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    try {
        const { 表 } = await import('./ui/grid.js');
        const { 行の変更 } = await import('./ui/rows.js');
        const 列々 = [{ name: 'Id', type: 'System.Int32' }, { name: 'Price', type: 'System.Int32' }];
        const 変更 = new 行の変更([], 列々);
        let 回数 = 0;
        const 場所 = 表(列々, [], { 変更, 変わった: () => 回数++ }).場所;
        const 体 = 場所.全部.find(({ 種類 }) => 種類 === 'tbody');
        const 欄 = () => 場所.全部.filter(子 => 子.種類 === 'input' && 子.処理?.change);
        const 入れる = (位置, 値) => { 欄()[位置].value = 値; 欄()[位置].処理.input(); 欄()[位置].処理.change(); };
        const 行々 = () => 体.全部.filter(({ 種類 }) => 種類 === 'tr');
        assert.equal(行々().length, 1);
        assert.equal(変更.件数, 0);
        入れる(0, '1');
        入れる(1, '1500');
        入れる(2, '2');
        assert.deepEqual(変更.足す, [{ Id: 1, Price: 1500 }, { Id: 2, Price: null }]);
        assert.equal(行々().length, 3);
        assert.equal(回数, 3);
        行々()[0].全部.find(子 => 子.種類 === 'button' && 子.title === '取り消す').処理.click();
        assert.deepEqual(変更.足す, [{ Id: 2, Price: null }]);
        assert.equal(行々().length, 2);
    } finally {
        [globalThis.document, globalThis.chrome] = 前;
    }
});

test('コピーした行は、NULL・空の文字・改行・引用符を保って貼り戻せる', async () => {
    const { 行からTSV, TSVから行 } = await import('./ui/rows.js');
    const 列々 = [{ name: 'id', displayName: 'Id', type: 'System.Int64' }, { name: 'memo', type: 'System.String' }];
    const 行々 = [{ id: 1, memo: 'a\tb\r\n"c"' }, { id: '9007199254740993', memo: '' }, { id: 3, memo: null }, { id: 4, memo: 'NULL' }];
    assert.deepEqual(TSVから行(行からTSV(行々, 列々), 列々), 行々);
    assert.deepEqual(TSVから行(行からTSV(行々, 列々, false) + '\r\n', 列々), 行々);
    assert.deepEqual(TSVから行('5\t\n6', 列々), [{ id: 5, memo: '' }, { id: 6, memo: null }]);
});

test('型に合わない値と NULL を、保存の前に列の名前と一緒に知らせる', async () => {
    const { 行の変更, 入力値, 値の問題 } = await import('./ui/rows.js');
    const 日 = { name: 'd', type: 'System.Nullable`1[System.DateOnly]' };
    assert.equal(入力値('2026/1/2', 日), '2026-01-02');
    assert.equal(値の問題('2026-01-02', 日), null);
    assert.match(値の問題('2026-02-30', 日), /日付/);
    assert.equal(値の問題(入力値('2026-1-2 03:04', { type: 'System.DateTime' }), { type: 'System.DateTime' }), null);
    assert.equal(値の問題('9007199254740993', { type: 'System.Int64' }), null);
    // 数でも真偽でもない列では、打った文字を変えない。
    assert.equal(入力値('1e10', { type: 'System.Byte[]' }), '1e10');
    assert.equal(入力値('true', { type: 'System.Byte[]' }), 'true');
    assert.equal(入力値('1.50', { type: 'System.Decimal' }), '1.50');
    assert.equal(入力値('NaN', { type: 'System.Double' }), 'NaN');
    assert.equal(入力値('2.5', { type: 'Seamless.Database.SqlServer.Types.Money' }), 2.5);
    assert.equal(入力値('1', { type: 'System.Nullable`1[System.Boolean]' }), true);
    assert.deepEqual(入力値('[1,2]', { type: 'System.Int32[]' }), [1, 2]);
    const 変更 = new 行の変更([{ key: 1, stamp: 's', values: { id: 1, price: 5 } }], [{ name: 'id', type: 'System.Int32' }, { name: 'price', displayName: 'Price', type: 'System.Int32', isNullable: false }]);
    変更.直す(0, 'price', 入力値('12a', 変更.列々[1]));
    assert.match(変更.問題(), /Price.*12a.*整数/);
    変更.直す(0, 'price', null);
    assert.match(変更.問題(), /Price.*NULL/);
    変更.直す(0, 'price', 6);
    assert.equal(変更.問題(), undefined);
    assert.deepEqual(変更.要求('T', 7), [{ table: 'T', runtimeSchemaRevision: 7, kind: 1, key: 1, expectedStamp: 's', values: { id: 1, price: 6 } }]);
    assert.ok(!('runtimeSchemaRevision' in 変更.要求('T')[0]));
});

test('読み直しても入力を残し、DB も変わった所だけを食い違いとして選ばせる', async () => {
    const { 行の変更 } = await import('./ui/rows.js');
    const 列々 = ['id', 'a', 'b'].map(name => ({ name }));
    const 行 = (id, a, b, stamp = 's' + a + b) => ({ key: id, stamp, values: { id, a, b } });
    const 前 = new 行の変更([行(1, 1, 1), 行(2, 1, 1), 行(3, 1, 1), 行(4, 1, 1), 行(5, 1, 1), 行(6, 1, 1)], 列々);
    前.直す(0, 'a', 9);
    前.直す(1, 'a', 9);
    前.直す(2, 'a', 9);
    前.消すか切り替える(3);
    前.消すか切り替える(4);
    前.消すか切り替える(5);
    前.足す.push({ id: 7, a: 7, b: 7 }, { id: 8, a: 8, b: 8 });
    const DB = [行(1, 1, 5), 行(2, 4, 1), 行(4, 1, 1), 行(5, 2, 1), 行(7, 7, 7)];
    assert.deepEqual(前.足りないキー(DB), [3, 6]);
    const 後 = 前.引き継ぐ(DB, 列々);
    assert.deepEqual(後.値[0], { id: 1, a: 9, b: 5 });
    assert.deepEqual(後.競合.map(({ 種類, キー }) => [種類, キー]), [['値', 2], ['行が消えた', 3], ['消す行が変わった', 5]]);
    assert.deepEqual([...後.消す], [2]);
    assert.deepEqual(後.足す, [{ id: 8, a: 8, b: 8 }]);
    assert.match(後.問題(), /食い違う/);
    // 選ばないまま読み直しても、食い違いは消えない。
    const もう一度 = 後.引き継ぐ(DB, 列々);
    assert.equal(もう一度.競合.length, 3);
    もう一度.解決(もう一度.競合.find(({ 種類 }) => 種類 === '値'), false);
    もう一度.解決(もう一度.競合.find(({ 種類 }) => 種類 === '行が消えた'), true);
    もう一度.解決(もう一度.競合[0], true);
    assert.equal(もう一度.問題(), undefined);
    assert.deepEqual(もう一度.要求('T').map(({ kind, key, values }) => [kind, key ?? values.id]), [[2, 4], [2, 5], [1, 1], [0, 8], [0, 3]]);
    前.直す(0, 'b', 3);
    assert.throws(() => 前.引き継ぐ(DB, 列々.slice(0, 2)), /新しい定義にありません/);
});

test('型は C# で書く短い形にし、NULL を許す列に ? を付ける', async () => {
    const { 短い型 } = await import('./ui/catalog.js');
    const 型々 = [
        [{ type: 'System.Nullable`1[[System.Int32, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]' }, 'int?'],
        [{ type: 'System.Nullable`1[System.DateTime]' }, 'DateTime?'], [{ type: 'int?' }, 'int?'], [{ type: 'System.Int64' }, 'long'],
        [{ type: 'System.String', isNullable: true }, 'string?'], [{ type: 'System.String', isNullable: false }, 'string'], [{ type: 'System.Byte[]' }, 'byte[]'],
        [{ type: 'global::Seamless.Database.SqlServer.Types.SqlMoney' }, 'SqlMoney']
    ];
    assert.deepEqual(型々.map(([列]) => 短い型(列)), 型々.map(([, 期待]) => 期待));
});

test('100 件を超える一覧も、最後まで読む', async () => {
    const { 全部読む } = await import('./ui/catalog.js');
    const 全体 = Array.from({ length: 250 }, (_, 番号) => 番号);
    const 条件々 = [];
    const 読んだ = await 全部読む(async 条件 => {
        条件々.push(条件);
        const 始め = 条件.cursor ?? 0;
        return { items: 全体.slice(始め, 始め + 100), nextCursor: 始め + 100, hasMore: 始め + 100 < 250, versionToken: 'v' };
    }, { databaseId: 'db' });
    assert.deepEqual(読んだ, 全体);
    assert.deepEqual(条件々.map(({ cursor, versionToken }) => [cursor, versionToken]), [[undefined, undefined], [100, 'v'], [200, 'v']]);
});

test('ビルドの誤りの行から、開くソースの場所を取り出す', async () => {
    const { 誤りの行 } = await import('./ui/dom.js');
    const 行々 = 誤りの行('ソリューションをビルドできませんでした。\r\nC:\\私の DB\\Shop.Schema\\Tables\\Item.cs(3,5): error CS1002: ; が必要です\nC:\\A\\Shop.Server\\Program.cs(1,1): error CS0103: x');
    assert.deepEqual(行々[0], { 文: 'ソリューションをビルドできませんでした。' });
    assert.deepEqual(行々[1], { 文: 'Tables\\Item.cs(3,5): error CS1002: ; が必要です', 場所: { project: 'Schema', file: 'Tables/Item.cs', line: 3, column: 5 } });
    // 開けないプロジェクトの行は、文のまま出す。
    assert.equal(行々[2].場所, undefined);
});

test('クエリの誤りの位置を、行と桁にする', async () => {
    const 前 = globalThis.chrome;
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    try {
        const { 行と桁 } = await import('./ui/views/query.js');
        assert.deepEqual([行と桁('ab\ncd', 0), 行と桁('ab\ncd', 3), 行と桁('ab\ncd', 5)], [{ 行: 1, 桁: 1 }, { 行: 2, 桁: 1 }, { 行: 2, 桁: 3 }]);
    } finally {
        globalThis.chrome = 前;
    }
});

test('ボタンは文に合うアイコンを付け、よく使う操作は絵だけにする。誤りの文には付けない', async () => {
    const { 文のアイコン, アイコンがある } = await import('./ui/icons.js');
    const { 種類々 } = await import('./ui/catalog.js');
    assert.deepEqual(['読み直す', '削除', '変更を保存（2 行）', '元に戻す（2 行）', '実行（Ctrl+Enter）', '運用へ公開する', 'やめる'].map(文 => Object.values(文のアイコン(文))),
        [['更新', true], ['削除', true], ['保存', false], ['戻す', false], ['実行', false], ['公開待ち', false], ['閉じる', false]]);
    assert.equal(文のアイコン('Items.cs(3,9): ; を削除してください').名, undefined);
    assert.deepEqual(Object.values(種類々).filter(({ 印 }) => !アイコンがある(印)), []);
});
test('グリッドはセル単位、貼り付け単位、複数行削除単位で戻し、別の操作でやり直しを破棄する', async () => {
    const { 行の変更, 行の履歴 } = await import('./ui/rows.js');
    const 編集 = new 行の変更([{ values: { id: 1 } }], [{ name: 'id' }]);
    const 履歴 = new 行の履歴(編集);
    const [元] = 編集.値;
    const 単位 = {};
    履歴.セル(元, 'id', 2, 0, 単位);
    履歴.セル(元, 'id', 23, 0, 単位);
    履歴.追加([{ id: 3 }, { id: 4 }]);
    履歴.削除(new Set([元, 編集.足す[0]]));
    assert.equal(編集.件数, 2);
    for (let i = 0; i < 2; i++) {
        履歴.反映(false);
        assert.deepEqual(編集.足す, [{ id: 3 }, { id: 4 }]);
        assert.equal(編集.消す.size, 0);
        履歴.反映(false);
        assert.equal(元.id, 23);
        履歴.反映(false);
        assert.equal(編集.件数, 0);
        assert.equal(元.id, 1);
        if (!i) for (let j = 0; j < 3; j++) assert.ok(履歴.反映(true));
    }
    履歴.新規({}, 'id', 5, {});
    assert.equal(履歴.反映(true), false);
});
test('型の変更は同じ親キーを共有する別の子に届き、複合キーの他の列には届かない', async () => {
    const { 関連列 } = await import('./ui/views/data.js');
    const 子 = path => ({ path, relations: [{ referencedTable: 'P', columns: ['X','Y'], referencedColumns: ['A','B'] }] });
    assert.deepEqual(関連列([子('C'), 子('D')], 'C', 'X'), ['C.X', 'P.A', 'D.X']);
});
test('Table と Relation の間はどちら向きの外部キーも拒否する', async () => {
    const { 足せない理由 } = await import('./ui/views/design.js');
    for (const usesRelation of [true, false]) {
        assert.match(足せない理由([], { usesRelation }, { usesRelation: !usesRelation }, [], 'fk'), /Table と Relation/);
    }
});
test('未保存の宣言が表と関数を更新しても別スキーマと登録済み手続きを混ぜない', async () => {
    const { ソースと合わせる } = await import('./ui/catalog.js');
    const 元 = [{ kind: 'Table', id: 'S.Old' }, { kind: 'ScalarFunction', id: 'S.Total', parameters: [] }, { kind: 'StoredProcedure', id: 'S.Run' }];
    const objects = [{ kind: 'Table', id: 'S.Entry', schema: 'S' }, { kind: 'ScalarFunction', id: 'S.Total', schema: 'S', parameters: [{ name: 'min', type: 'int' }] }, { kind: 'Table', id: 'T.Other', schema: 'T' }];
    const tables = [{ path: 'S.Entry', columns: [{ name: 'Id' }] }];
    const 更新 = ソースと合わせる(元, { objects, tables }, 'S');
    assert.deepEqual(更新.map(物 => 物.id), ['S.Entry', 'S.Total', 'S.Run']);
    assert.equal(更新[0].未反映, true);
    assert.equal(更新[0].ソース表.columns[0].name, 'Id');
    assert.equal(更新[1].parameters[0].name, 'min');
    assert.equal(元[1].parameters.length, 0);
});
test('検査時に段階比較を送らない', async () => {
    const { 問いの条件 } = await import('./ui/views/query.js');
    assert.deepEqual(問いの条件('x', false, true, true, true), { code: 'x', isRelational: false, validateOnly: true, includePlan: false });
    assert.equal(問いの条件('x', true, false, false, true).optimizationStages, undefined);
    assert.deepEqual(問いの条件('x', false, false, true, true).optimizationStages, [0, 1, 2, 3]);
});
test('SQL のエラー行へ移動するとき空行と日本語を数え、範囲外を選択しない', async () => {
    const { SQL行 } = await import('./ui/views/query.js');
    assert.deepEqual(SQL行('商品\n\nSELECT', 3), { start: 4, length: 6 });
    assert.equal(SQL行('SELECT', 0), null);
    assert.equal(SQL行('SELECT', 2), null);
});
test('SQL の候補は SQL 名を使い、入力済みのスキーマと開き括弧を置き換える', async () => {
    const { SQL候補 } = await import('./ui/views/query.js');
    const tables = [{ kind: 'Table', schema: '販売', name: '商品]名', id: 'Sales.Item' }];
    for (const word of ['商', '販売.商', '[販売].[商']) {
        assert.deepEqual(SQL候補('SELECT * FROM ' + word, tables), [{ 表示: '[販売].[商品]]名]', 挿入: '[販売].[商品]]名]', 長さ: word.length }]);
    }
    assert.equal(SQL候補('sel', tables)[0].挿入, 'SELECT');
    assert.deepEqual(SQL候補('Sales.I', tables), []);
});
test('表の操作とクエリの入力は、行った順に1本の履歴で戻す。閉じた側の操作は除く', async () => {
    const { 画面の履歴, 文の履歴 } = await import('./ui/history.js');
    const { 行の変更, 行の履歴 } = await import('./ui/rows.js');
    const 全体 = new 画面の履歴();
    const 出した = [];
    let 文 = '';
    const 入力 = 文の履歴(全体, 'クエリ', { 書く: 値 => { 文 = 値; }, 見せる: () => 出した.push('クエリ') });
    const 打つ = 字 => { const 前 = 文; 文 += 字; 入力.記録(前, 文, [{ rangeOffset: 前.length, rangeLength: 0, text: 字 }]); };
    const 編集 = new 行の変更([{ values: { id: 1 } }], [{ name: 'id' }]);
    const 行 = new 行の履歴(編集, 全体, { 見せる: () => 出した.push('表') });
    打つ('a');
    打つ('b');
    行.セル(編集.値[0], 'id', 2, 0);
    打つ('c');
    全体.反映(false);
    assert.equal(文, 'ab');
    全体.反映(false);
    assert.equal(編集.値[0].id, 1);
    全体.反映(false);
    assert.equal(文, '');
    assert.deepEqual(出した, ['クエリ', '表', 'クエリ']);
    assert.equal(全体.反映(false), false);
    全体.反映(true);
    全体.反映(true);
    assert.deepEqual([文, 編集.値[0].id], ['ab', 2]);
    行.捨てる();
    全体.反映(false);
    assert.deepEqual([文, 編集.値[0].id], ['', 2]);
});
test('クエリの入力は、語・空白・変換の区切りでまとめて戻す', async () => {
    const { 画面の履歴, 文の履歴 } = await import('./ui/history.js');
    const 全体 = new 画面の履歴();
    let 文 = '';
    const 入力 = 文の履歴(全体, 'クエリ', { 書く: 値 => { 文 = 値; } });
    const 変える = (位置, 消す, 字) => { const 前 = 文; 文 = 前.slice(0, 位置) + 字 + 前.slice(位置 + 消す); 入力.記録(前, 文, [{ rangeOffset: 位置, rangeLength: 消す, text: 字 }]); };
    for (const 字 of 'q.ab ') 変える(文.length, 0, 字);
    入力.変換(true);
    変える(5, 0, 'し');
    変える(5, 1, '商品');
    入力.変換(false);
    const 戻り = [];
    while (全体.反映(false)) 戻り.push(文);
    assert.deepEqual(戻り, ['q.ab ', 'q.ab', 'q.', 'q', '']);
});
test('保存している間の表は戻さない', async () => {
    const { 画面の履歴 } = await import('./ui/history.js');
    const 全体 = new 画面の履歴();
    let 値 = 1;
    let 保存中 = true;
    全体.記録({ 可能: () => !保存中, 戻す: () => { 値 = 0; }, 進む: () => { 値 = 1; } });
    assert.equal(全体.反映(false), false);
    assert.equal(値, 1);
    保存中 = false;
    assert.equal(全体.反映(false), true);
    assert.equal(値, 0);
});
test('Ctrl+0 の合図で、表の文字の大きさを100%に戻す', async () => {
    const { 文字倍率 } = await import('./ui/dom.js');
    const 受け = {};
    const 枠 = { style: {}, setAttribute() { }, addEventListener: (名, 処理) => { 受け[名] = 処理; } };
    const old = globalThis.getComputedStyle;
    globalThis.getComputedStyle = () => ({ fontSize: '10px' });
    try {
        文字倍率(枠);
        受け.wheel({ ctrlKey: true, deltaY: -1, preventDefault() { } });
        assert.equal(Math.round(parseFloat(枠.style.fontSize)), 11);
        受け.zoomreset();
        assert.equal(枠.style.fontSize, '');
    } finally {
        globalThis.getComputedStyle = old;
    }
});


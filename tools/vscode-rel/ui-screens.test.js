// 画面全体(app.js)を、とても小さい DOM と、仮の IDE の返事で動かして確かめる。
const test = require('node:test');
const assert = require('node:assert/strict');

class 仮の要素 {
    constructor(種類) {
        this.種類 = 種類;
        this.子 = [];
        this.親 = null;
        this.組 = new Set();
        this.属性 = {};
        this.処理 = {};
        this.style = { setProperty() {} };
        const 組 = this.組;
        this.classList = {
            add: (...名々) => 名々.forEach(名 => 組.add(名)),
            toggle: (名, 付ける) => 付ける ? 組.add(名) : 組.delete(名),
            contains: 名 => 組.has(名)
        };
        this.textContent = undefined;
        this.checked = false;
        this.hidden = false;
        this.disabled = false;
        this.open = false;
        this.入力値 = undefined;
    }
    get value() {
        return this.入力値 ?? (this.種類 === 'select' ? this.子.find(子 => 子.種類 === 'option')?.value : '') ?? '';
    }
    set value(値) { this.入力値 = 値; }
    addEventListener(名, 処理) { this.処理[名] = 処理; }
    setAttribute(名, 値) { this.属性[名] = 値; }
    append(...子) {
        子.forEach(一つ => { if (一つ instanceof 仮の要素) { 一つ.親 = this; } });
        this.子.push(...子);
    }
    replaceChildren(...子) {
        this.子 = [];
        this.append(...子);
    }
    remove() {
        if (this.親) {
            this.親.子 = this.親.子.filter(子 => 子 !== this);
        }
    }
    get firstChild() { return this.子[0]; }
    get 全部() { return this.子.flatMap(子 => 子 instanceof 仮の要素 ? [子, ...子.全部] : []); }
    get 文() { return [this.textContent, ...this.子.map(子 => 子 instanceof 仮の要素 ? 子.文 : String(子))].filter(Boolean).join(' '); }
    querySelectorAll(指定) { return this.全部.filter(子 => 子.組.has(指定.slice(1))); }
    querySelector(指定) { return this.querySelectorAll(指定)[0] ?? null; }
}

const 待つ = () => new Promise(返す => setTimeout(返す, 20));
const 場所々 = { 案内: new 仮の要素('nav'), 見出し: new 仮の要素('header'), 本体: new 仮の要素('main') };
const 全体のキー = [];
const IDE = { running: false, DBの表: '商品', 表の中身: [], generation: 1, 版の失敗: false, 下見: null, 受け口: null, 窓: [] };

function 返事(依頼) {
    if (依頼.type === 'host' && 依頼.action === 'showError') {
        IDE.窓.push(依頼.params.text);
        return { ok: true, result: null };
    }
    if (依頼.type === 'host') {
        return { ok: true, result: [] };
    }
    const 停止 = { ok: false, code: 'Stopped', message: '開発用の Server は停止しています。' };
    switch (依頼.method) {
        case 'workspaceStatus': return { ok: true, result: { database: 'Shop' } };
        case 'applicationStatus': return { ok: true, result: { database: 'Shop', development: { exists: true, running: IDE.running, generation: IDE.generation }, production: null } };
        case 'databases': return IDE.版の失敗 ? 停止 : { ok: true, result: { items: [{ id: '1', name: 'Shop', definitionId: 'd', version: 1, artifactHash: 'h' }] } };
        case 'objectDetails': return 依頼.params.objectId === 'Row.' + IDE.DBの表 ? { ok: true, result: { columns: [], keyMembers: [] } } : { ok: false, code: 'NotFound', message: 'ありません' };
        case 'readRows':
            IDE.表の中身.push(依頼.params.table);
            return 依頼.params.table === 'Row.' + IDE.DBの表 ? { ok: true, result: { columns: [{ name: 'Id', type: 'System.Int32' }], keyMembers: [], rows: [], hasMore: false, version: 1 } } : { ok: false, code: 'NotFound', message: 'ありません' };
        case 'schemaDiagram': return { ok: true, result: { errors: [], tables: [], objects: [{ id: IDE.ソースの表 }] } };
        case 'externalVendors': return { ok: true, result: [{ id: 'SqlServer', name: 'SQL Server' }, { id: 'PostgreSql', name: 'PostgreSQL' }, { id: 'MySql', name: 'MySQL' }, { id: 'Oracle', name: 'Oracle' }] };
        case 'previewExport': return IDE.下見 ? { ok: true, result: IDE.下見 } : 停止;
        case 'generations': return { ok: true, result: [] };
        default: return { ok: false, message: '未対応: ' + 依頼.method };
    }
}
const 知らせる = 内容 => IDE.受け口({ data: 内容 });

async function 画面を開く() {
    globalThis.document = {
        createElement: 種類 => new 仮の要素(種類), createElementNS: (空間, 種類) => new 仮の要素(種類),
        getElementById: 名 => 場所々[名],
        addEventListener: (名, 処理) => { if (名 === 'keydown') 全体のキー.push(処理); },
        querySelectorAll: () => [],
        body: new 仮の要素('body'),
        documentElement: new 仮の要素('html')
    };
    globalThis.addEventListener = (名, 処理) => { if (名 === 'message') { IDE.受け口 = 処理; } };
    globalThis.acquireVsCodeApi = () => ({ postMessage: 依頼 => { if (依頼.id) { setImmediate(() => 知らせる({ type: 'response', id: 依頼.id, ...返事(依頼) })); } } });
    await import('./ui/app.js');
    await 待つ();
}
const 画面の場所 = 題 => 場所々.本体.子.filter(子 => 子.属性['aria-label'] === 題).at(-1);
const 押す = async (場所, 文) => {
    const ボタン = 場所.全部.find(子 => 子.種類 === 'button' && 子.文 === 文);
    assert.ok(ボタン, 文 + ' のボタンがありません: ' + 場所.文);
    await ボタン.処理.click();
    await 待つ();
};

test('書き出し画面: Oracle を出さず、ビューなども示し、起動の後に停止の知らせを残さない', async t => {
    await 画面を開く();
    // 開くときに読めなかった画面は、状態が変わったら描き直す。
    IDE.版の失敗 = true;
    知らせる({ type: 'open', view: '書き出し', target: 'development' });
    await 待つ();
    const 場所 = 画面の場所('書き出し');

    await t.test('開くときに停止で失敗した画面は、起動すると描き直す', async () => {
        assert.match(場所.文, /停止しています/);
        IDE.版の失敗 = false;
        IDE.running = true;
        知らせる({ type: 'refresh' });
        await 待つ();
        assert.doesNotMatch(場所.文, /停止しています/);
        assert.ok(場所.全部.some(子 => 子.文 === '内容を確認'));
    });
    await t.test('製品の一覧に Oracle を出さない', () => {
        assert.match(場所.文, /MySQL 用の SQL ファイルへ/);
        assert.doesNotMatch(場所.文, /Oracle/);
    });
    await t.test('内容の確認の失敗は IDE の窓で出し、画面の中の位置を動かさない。入力は残る', async () => {
        IDE.running = false;
        知らせる({ type: 'refresh' });
        await 待つ();
        const 宛先 = 場所.全部.find(子 => 子.属性['aria-label'] === '新しい DB の名前');
        宛先.value = 'ShopCopy';
        await 押す(場所, '内容を確認');
        assert.deepEqual(IDE.窓, ['開発用の Server は停止しています。']);
        assert.doesNotMatch(場所.文, /停止しています/);
        IDE.running = true;
        知らせる({ type: 'refresh' });
        await 待つ();
        assert.doesNotMatch(場所.文, /停止しています/);
        assert.equal(宛先.value, 'ShopCopy');
    });
    await t.test('書き出すビュー・手続き・関数を出す', async () => {
        IDE.下見 = { token: 't', tables: ['dbo.items'], notices: [], issues: [], canExport: true, objects: [
            { kind: 'View', name: 'dbo.Cheap' }, { kind: 'StoredProcedure', name: 'dbo.Add' },
            { kind: 'ScalarFunction', name: 'dbo.Total' }, { kind: 'TableFunction', name: 'dbo.Over' }] };
        await 押す(場所, '内容を確認');
        assert.match(場所.文, /書き出すビュー 1 件 .*dbo\.Cheap/);
        assert.match(場所.文, /書き出す手続き 1 件 .*dbo\.Add/);
        assert.match(場所.文, /書き出す関数 2 件 .*dbo\.Total .*dbo\.Over/);
    });
    await t.test('公開の画面は、起動や停止で稼働の表示を読み直す', async () => {
        知らせる({ type: 'open', view: '公開' });
        await 待つ();
        const 公開 = 画面の場所('運用へ公開');
        assert.match(公開.文, /開発用 稼働中/);
        IDE.running = false;
        知らせる({ type: 'refresh' });
        await 待つ();
        assert.doesNotMatch(公開.文, /開発用 稼働中/);
        IDE.running = true;
    });
    await t.test('組になった画面と対象の違いは、上の段の1つのタブにまとめ、閉じるとすべて閉じる', async () => {
        const 前の数 = 場所々.見出し.子.length;
        for (const [view, target] of [['状態', 'development'], ['校正', 'development'], ['校正', 'production']]) {
            知らせる({ type: 'open', view, target });
            await 待つ();
        }
        assert.equal(場所々.見出し.子.length, 前の数 + 1);
        const 札 = 場所々.見出し.子.at(-1);
        assert.match(札.文, /運用用 校正の設定/);
        const 見える = 場所々.本体.子.filter(子 => !子.hidden);
        assert.equal(見える.length, 1);
        const 選んだ = 見える[0].全部.filter(子 => 子.属性['aria-selected'] === 'true' || 子['aria-selected'] === 'true');
        assert.deepEqual(選んだ.map(子 => 子.文), ['校正の設定']);

        // 対象の欄で移っても、タブは増えず、元の画面の欄は元の対象のまま。
        const 欄 = 見える[0].全部.find(子 => 子.属性['aria-label'] === '対象');
        欄.value = 'development';
        欄.処理.change();
        await 待つ();
        assert.equal(欄.value, 'production');
        assert.match(札.文, /開発用 校正の設定/);
        assert.equal(場所々.見出し.子.length, 前の数 + 1);

        const 画面の数 = 場所々.本体.子.length;
        札.子.at(-1).処理.click();
        await 待つ();
        assert.equal(場所々.見出し.子.length, 前の数);
        assert.equal(場所々.本体.子.length, 画面の数 - 3);
        assert.equal(場所々.本体.子.filter(子 => !子.hidden).length, 1);
    });
});
test('名前を変えると、開いているタブもその名前になり、起動し直した後は新しい名前で読む', async t => {
    知らせる({ type: 'open', view: '表', args: { 名: 'Row.商品', id: 'Row.商品' }, target: 'development' });
    await 待つ();
    const 札 = 場所々.見出し.子.at(-1);
    const 題 = () => 札.子[0];
    assert.match(札.文, /Row\.商品/);

    await t.test('起動し直す前は、題だけを変え、DB の名前で読む', async () => {
        知らせる({ type: 'renamed', from: 'Row.商品', to: 'Row.品物' });
        知らせる({ type: 'renamed', from: 'Row.品物', to: 'Row.品' });
        assert.match(札.文, /Row\.品 /);
        assert.match(題().title, /まだ「Row\.商品」/);
        IDE.generation++;
        知らせる({ type: 'refresh' });
        await 待つ();
        assert.equal(IDE.表の中身.at(-1), 'Row.商品');
        assert.match(札.文, /Row\.品 /);
    });
    await t.test('起動し直すと、新しい名前で読み、同じタブのまま', async () => {
        const 数 = 場所々.見出し.子.length;
        IDE.DBの表 = '品';
        IDE.generation++;
        知らせる({ type: 'refresh' });
        await 待つ();
        assert.equal(IDE.表の中身.at(-1), 'Row.品');
        assert.equal(題().title, '');
        知らせる({ type: 'open', view: '表', args: { 名: 'Row.品', id: 'Row.品' }, target: 'development' });
        await 待つ();
        assert.equal(場所々.見出し.子.length, 数);
    });
    await t.test('エディターで名前を戻したら、題も戻す', async () => {
        知らせる({ type: 'renamed', from: 'Row.品', to: 'Row.別' });
        assert.match(札.文, /Row\.別/);
        IDE.ソースの表 = 'Row.品';
        知らせる({ type: 'schemaChanged' });
        await 待つ();
        assert.match(札.文, /Row\.品 /);
    });
    await t.test('運用用のタブの名前は変えない', async () => {
        知らせる({ type: 'open', view: '表', args: { 名: 'Row.在庫', id: 'Row.在庫' }, target: 'production' });
        await 待つ();
        知らせる({ type: 'renamed', from: 'Row.在庫', to: 'Row.倉庫' });
        assert.match(場所々.見出し.子.at(-1).文, /Row\.在庫/);
    });
});
test('Ctrl+0 は VS Code 本体へ渡さない。表のセルが先に使ったときも同じ', () => {
    for (const defaultPrevented of [false, true]) {
        const 呼ばれた = [];
        const 事象 = { ctrlKey: true, key: '0', defaultPrevented, stopPropagation: () => 呼ばれた.push('止める'), preventDefault: () => 呼ばれた.push('使う') };
        全体のキー.forEach(処理 => 処理(事象));
        assert.deepEqual(呼ばれた, defaultPrevented ? ['止める'] : ['止める', '使う']);
    }
    全体のキー.forEach(処理 => 処理({ ctrlKey: true, key: '1', stopPropagation: () => assert.fail('ほかのキーは止めない') }));
});
test('クエリ欄の例は、今の DB にある表と数の列で作る', async () => {
    const { クエリの例, 例の書き方 } = await import('./ui/catalog.js');
    const 一覧 = { schemas: [{ name: 'System' }, { name: 'Row' }], objects: [
        { id: 'Row.顧客', schema: 'Row', name: '顧客', kind: 'Table', usesRelation: true }, { id: 'Row.一覧', schema: 'Row', name: '一覧', kind: 'View' },
        { id: 'Row.Goods', schema: 'Row', name: '品]物', kind: 'Table' }] };
    const 読む = columns => (method, { schema }) => method === 'objectDetails' ? { columns, keyMembers: [{ name: 'Id' }] }
        : { items: method === 'objects' && schema !== 'Row' ? assert.fail('System は読まない') : 一覧[method], hasMore: false };
    const Id = { name: 'Id', type: 'System.Int32' };
    assert.deepEqual(await クエリの例(読む([Id, { name: '単価', clrMemberName: 'Price', type: 'System.Decimal' }]), '1'),
        { cs: 'q.Row.Goods.Where(p=>p.Price>100)', sql: 'SELECT * FROM [Row].[品]]物]', rel: 'Row.顧客' });
    assert.equal((await クエリの例(読む([Id, { name: '名前', type: 'System.String' }]), '1')).cs, 'q.Row.Goods');
    一覧.objects = [];
    assert.deepEqual(await クエリの例(読む([]), '1'), 例の書き方);
});
test('SQL の検査は更新文でも実行要求を送らず、誤りの場所を表示する', async () => {
    const { 画面 } = await import('./ui/views/query.js');
    const 場所 = new 仮の要素('main');
    const 履歴 = [];
    const code = 'DELETE FROM 商品';
    // 編集部品は画面の描画が必要なので、値を持つだけの欄に置き換える。
    const 欄 = { 値: '', 編集() { }, 取り消しキー() { }, 戻す() { }, 反映() { }, 選ぶ() { }, 言語() { }, 例() { }, 焦点() { }, 入力() { }, 位置() { }, 変換() { }, 実行キー() { }, 片付ける() { } };
    await 画面.クエリ.描く(場所, { code, sql: true }, {
        編集欄を作る: async () => 欄,
        履歴: { 捨てる() { } },
        要求: async (method, params) => {
            履歴.push([method, params]);
            return 履歴.length === 1 ? [] : [{ start: 7, length: 1, line: 1, column: 8, message: '構文エラー' }];
        }
    });
    await 押す(場所, '検査');
    assert.match(場所.文, /構文に誤りはありません/);
    欄.値 = 'SELECT FROM';
    await 押す(場所, '検査');
    assert.deepEqual(履歴, [['checkSqlSyntax', { text: code }], ['checkSqlSyntax', { text: 'SELECT FROM' }]]);
    assert.match(場所.文, /1 行 8 桁/);
    assert.match(場所.文, /構文エラー/);
});

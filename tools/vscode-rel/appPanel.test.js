'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { AppBridge, renderHtml } = require('./appPanel');

class CancellationTokenSource {
    constructor() { this.token = { isCancellationRequested: false }; }
    cancel() { this.token.isCancellationRequested = true; }
    dispose() { }
}
function create(answer, window = {}, root = 'G:\\Shop') {
    const posted = [];
    const clients = [];
    const vscode = { CancellationTokenSource, window, Uri: { file: fsPath => ({ fsPath }) }, commands: { executeCommand() { } } };
    const bridge = new AppBridge(vscode, root, message => posted.push(message), () => {
        const client = { calls: [], request(...values) { this.calls.push(values); return answer(...values); }, dispose() { } };
        clients.push(client);
        return client;
    }, () => posted.push('変わった'));
    return { bridge, posted, clients };
}

test('画面が準備できるまで、開く指示をためておく', async () => {
    const { bridge, posted } = create();
    bridge.open('表', { 名: 'dbo.Orders' }, 'production');
    assert.equal(posted.length, 0);
    await bridge.receive({ type: 'ready' });
    assert.deepEqual(posted, [{ type: 'open', view: '表', args: { 名: 'dbo.Orders' }, target: 'production' }]);
});

test('長い処理を別の橋渡しで動かし、進み具合・取り消し・失敗を画面へ返す', async () => {
    let finish;
    const { bridge, posted, clients } = create((method, params, target, options) => {
        if (method === 'schemas') {
            return Promise.resolve({ items: [] });
        }
        options.progress('写しています');
        return new Promise((resolve, reject) => { finish = () => reject(Object.assign(new Error('中止しました'), { code: options.token.isCancellationRequested ? 'Cancelled' : 'Error' })); });
    });
    const running = bridge.receive({ type: 'request', id: 1, method: 'applyRelease', params: {}, target: 'production', long: true });
    await bridge.receive({ type: 'request', id: 2, method: 'schemas', target: 'development' });
    await bridge.receive({ type: 'cancel', id: 1 });
    finish();
    await running;
    assert.deepEqual(clients.map(client => client.calls.length), [1, 1]);
    assert.deepEqual(posted, [
        { type: 'progress', id: 1, text: '写しています' },
        { type: 'response', id: 2, ok: true, result: { items: [] } },
        '変わった',
        { type: 'response', id: 1, ok: false, code: 'Cancelled', message: '中止しました' }
    ]);
});

test('復旧用の確認ファイルは、同じ名前のファイルを上書きしない', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-key-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const file = path.join(root, 'check.pub');
    const { bridge, posted } = create(null, { showSaveDialog: async () => ({ fsPath: file }) }, root);
    const save = { type: 'host', action: 'saveBytes', params: { name: 'check.pub', filter: '確認ファイル', extension: 'pub', base64: Buffer.from([0, 1, 255]).toString('base64') } };
    await bridge.receive({ ...save, id: 1 });
    assert.deepEqual(fs.readFileSync(file), Buffer.from([0, 1, 255]));
    fs.writeFileSync(file, 'keep');
    await bridge.receive({ ...save, id: 2 });
    assert.equal(fs.readFileSync(file, 'utf8'), 'keep');
    assert.deepEqual(posted.map(message => message.ok), [true, false]);
});

test('画面の読み込み先と CSP を Webview 用に書き換える', () => {
    const webview = { cspSource: 'https://webview', asWebviewUri: uri => 'https://webview/' + uri };
    const html = renderHtml(webview, 'ui', fs.readFileSync(path.join(__dirname, 'ui', 'index.html'), 'utf8'), (root, name) => root + '/' + name);
    assert.match(html, /default-src 'none'; style-src https:\/\/webview; script-src https:\/\/webview;/);
    assert.match(html, /href="https:\/\/webview\/ui\/app\.css"/);
    assert.match(html, /src="https:\/\/webview\/ui\/app\.js"/);
    assert.doesNotMatch(html, /'self'/);
});

test('計画の絶対パスからソースを開き、Schema プロジェクトの外は開かない', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-source-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const folder = path.join(root, 'Shop.Schema');
    fs.mkdirSync(folder);
    fs.writeFileSync(path.join(folder, 'Shop.Schema.csproj'), '');
    fs.writeFileSync(path.join(folder, 'Views.cs'), 'class Views{}');
    fs.writeFileSync(path.join(root, 'secret.txt'), '');
    const opened = [];
    const { bridge, posted } = create(null, { showTextDocument: async document => { opened.push(document.file); return { document, revealRange() { } }; } }, root);
    Object.assign(bridge.vscode, {
        workspace: { openTextDocument: async uri => ({ file: uri.fsPath, getText: () => 'class Views{}', positionAt: offset => offset }) },
        Range: class { constructor(start, end) { Object.assign(this, { start, end }); } }, Selection: class { }
    });
    for (const [id, file] of [path.join(folder, 'Views.cs'), 'Views.cs', path.join(root, 'secret.txt'), '../secret.txt'].entries()) {
        await bridge.receive({ type: 'host', id, action: 'openSource', params: { file, start: 1, length: 2 } });
    }
    assert.deepEqual(posted.map(message => message.ok), [true, true, false, false]);
    assert.deepEqual(opened, [path.join(folder, 'Views.cs'), path.join(folder, 'Views.cs')]);
    // 調べた後にソースが動いていても、近い所の同じ名前を選ぶ。行と桁の指定もできる。
    const selected = [];
    bridge.vscode.Selection = class { constructor(start, end) { selected.push([start, end]); } };
    bridge.vscode.Range = class { constructor(...values) { [this.start, this.end] = values.length === 4 ? [values.slice(0, 2), values.slice(2)] : values; } };
    await bridge.receive({ type: 'host', id: 7, action: 'openSource', params: { file: 'Views.cs', start: 40, length: 5, find: 'Views' } });
    await bridge.receive({ type: 'host', id: 8, action: 'openSource', params: { file: 'Views.cs', line: 3, column: 5 } });
    assert.deepEqual(selected, [[6, 11], [[2, 4], [2, 4]]]);
    posted.length = 0;
    await bridge.receive({ type: 'host', id: 9, action: 'openSource', params: { file: 'Program.cs', project: 'Server' } });
    assert.deepEqual(posted.map(message => message.ok), [false]);
});

test('エラーは独立したダイアログで出し、選んだ操作の番号を返す。長い文は縮め、全文を写せる', async () => {
    const shown = [];
    const copied = [];
    let choose = () => undefined;
    const { bridge, posted } = create(null, { showErrorMessage: async (message, options, ...items) => { shown.push({ message, options, items }); return choose(items); } });
    bridge.vscode.env = { clipboard: { writeText: async text => { copied.push(text); } } };
    const ask = async (text, actions) => {
        await bridge.receive({ type: 'host', id: 1, action: 'showError', params: { text, actions } });
        return posted.pop();
    };
    assert.deepEqual(await ask('列「Id」: 整数を入力してください。'), { type: 'response', id: 1, ok: true, result: null });
    assert.deepEqual([shown[0].message, shown[0].options, shown[0].items.map(item => item.title)], ['列「Id」: 整数を入力してください。', { modal: true, detail: '' }, ['閉じる']]);
    choose = items => items[1];
    assert.equal((await ask('食い違い', ['やめる', '読み直す'])).result, 1);
    choose = items => items.at(-1);
    assert.equal((await ask('食い違い', ['読み直す'])).result, null);
    const long = Array.from({ length: 30 }, (_, index) => '行' + index).join('\n');
    choose = items => items.find(item => item.title === '全文をコピー');
    assert.equal((await ask(long, ['読み直す'])).result, null);
    assert.match(shown.at(-1).options.detail, /行20\nほか 9 行$/);
    assert.deepEqual(copied, [long]);
});
test('未保存のソースを送り、C# と .rel を一つの履歴で変更し、競合時は書き込まない', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-edit-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const dir = path.join(root, 'Test.Schema');
    fs.mkdirSync(dir);
    const documents = ['Data.cs', 'Data.rel'].map(name => ({
        uri: { scheme: 'file', fsPath: path.join(dir, name) }, isDirty: true, positionAt: n => n, getText: () => 'a Old b'
    }));
    for (const file of ['Test.Schema.csproj', 'Data.cs', 'Data.rel']) fs.writeFileSync(path.join(dir, file), '');
    const calls = [];
    const { bridge } = create(() => {}, {}, root);
    Object.assign(bridge.vscode, {
        Range: class { constructor(start, end) { Object.assign(this, { start, end }); } },
        WorkspaceEdit: class { changes = []; replace(uri, range, value) { this.changes.push([range.start, range.end, value]); } },
        workspace: { textDocuments: documents, openTextDocument: uri => documents.find(doc => doc.uri.fsPath === uri.fsPath), applyEdit: edit => { calls.push(edit.changes); return true; } }
    });
    const send = async (method, params) => {
        assert.equal(method, 'previewSchemaBuffers');
        assert.equal(params.documents['Data.cs'], 'a Old b');
        return { diagram: { revision: '2' }, changes: ['Data.cs', 'Data.rel'].map(path => ({ path, before: 'a Old b', after: 'a New b' })) };
    };
    await bridge.schemaBuffers(send, { revision: '1' });
    assert.deepEqual(calls, [[[2, 5, 'New'], [2, 5, 'New']]]);
    documents[1].getText = () => 'changed';
    await assert.rejects(bridge.schemaBuffers(send, { revision: '1' }), /ソースが変わりました/);
    assert.equal(calls.length, 1);
});
test('クエリを言語に合わせた未保存のエディターへ開き、既存ファイルを変更しない', async () => {
    const shown = [];
    const { bridge } = create(() => {}, { showTextDocument(doc, options) { shown.push([doc, options]); } });
    bridge.vscode.ViewColumn = { Beside: -2 };
    bridge.vscode.workspace = { openTextDocument: options => options };
    for (const [language, id] of [['sql', 'sql'], ['cs', 'csharp'], ['rel', 'seamless-rel']]) {
        await bridge.host('openQueryEditor', { language, code: '商品' });
        assert.deepEqual(shown.at(-1), [{ language: id, content: '商品' }, { preview: false, viewColumn: -2 }]);
    }
    await assert.rejects(bridge.host('openQueryEditor', { language: 'unknown', code: 'x' }));
    assert.equal(shown.length, 3);
});
test('親キーの順序変更で対応が変わった子だけをまとめて提示する', async () => {
    const prompts = [];
    const { bridge } = create(() => {}, { showWarningMessage(message, options, choice) { prompts.push(options.detail); return choice; } });
    bridge.schemaDocuments = () => ({ documents: {} });
    const diagram = (revision, order, mapped) => ({ revision, errors: [], tables: [
        { path: 'P', columns: order.map(name => ({ name, primaryKey: true })), relations: [] },
        { path: 'C', columns: [], relations: [{ name: 'FK', referencedTable: 'P', columns: ['X', 'Y'], referencedColumns: mapped }] }
    ] });
    const first = ['A', 'B'], second = ['B', 'A'];
    const edits = [];
    let current = diagram('1', first, first);
    const send = async (_, { edit }) => {
        if (edit) { edits.push(edit); current = diagram('3', second, first); }
        return { diagram: current, changes: [] };
    };
    await bridge.schemaBuffers(send);
    current = diagram('2', second, second);
    await bridge.schemaBuffers(send);
    assert.deepEqual(prompts, ['C → P  X → A, Y → B']);
    assert.equal(edits[0].revision, '2');
    assert.deepEqual(edits[0].mappings[0].referencedColumns, first);
    current = diagram('4', first, first);
    await bridge.schemaBuffers(send);
    assert.equal(prompts.length, 1);
});

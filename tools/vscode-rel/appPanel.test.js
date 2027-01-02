'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { AppBridge, openApp, renderHtml } = require('./appPanel');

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

test('準備が終わる前に閉じた画面には返事を送らず、選んでいた画面で開き直せる', async () => {
    const panels = [];
    const warnings = [];
    let answer = '開き直す';
    const listen = () => ({ dispose() { } });
    const vscode = {
        Uri: { joinPath: (root, name) => ({ fsPath: path.join(root.fsPath, name) }) }, ViewColumn: {},
        workspace: { onDidOpenTextDocument: listen, onDidChangeTextDocument: listen, onDidCloseTextDocument: listen },
        window: {
            showWarningMessage: async (...values) => { warnings.push(values); return answer; },
            createWebviewPanel: (type, title) => {
                const webview = {
                    asWebviewUri: uri => uri.fsPath, onDidReceiveMessage: run => { panel.receive = run; }, postMessage: message => panel.posted.push(message)
                };
                const panel = {
                    posted: [],
                    // VS Code は、閉じた画面の題や中身に触ると失敗する。
                    get title() { assert.ok(!this.closed, '閉じた画面の題を読みました。'); return title; },
                    get webview() { assert.ok(!this.closed, '閉じた画面に触りました。'); return webview; },
                    onDidDispose: run => { panel.close = () => { panel.closed = true; run(); }; }
                };
                panels.push(panel);
                return panel;
            }
        }
    };
    const createClient = () => {
        let fail;
        return { request: () => new Promise((_, reject) => { fail = reject; }), dispose() { fail?.(new Error('終了しました')); } };
    };
    openApp(vscode, { extensionUri: { fsPath: __dirname } }, 'Server.dll', 'G:\\見本', { view: '作成', args: { 作り方: 'sample' } }, { createClient });
    const waiting = panels[0].receive({ type: 'request', id: 1, method: 'workspaceStatus' });
    panels[0].close();
    await waiting;
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(warnings, [['SeamlessDB - 見本 は、準備が終わる前に閉じられました。', '開き直す']]);
    assert.equal(panels.length, 2);
    await panels[1].receive({ type: 'ready' });
    assert.deepEqual(panels[1].posted, [{ type: 'open', view: '作成', args: { 作り方: 'sample' }, target: undefined }]);
    // 中身が出た後に閉じたときは、利用者が選んだことなので何も出さない。
    panels[1].close();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(warnings.length, 1);
    assert.equal(panels.length, 2);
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
    assert.match(html, /default-src 'none'; style-src https:\/\/webview 'unsafe-inline'; script-src https:\/\/webview;/);
    assert.match(html, /font-src https:\/\/webview/);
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
test('記録ファイルを新しく作り、Server の参照も一つの履歴で直す。ソリューションの外は直さない', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-rename-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    for (const role of ['Schema', 'Server', 'Other']) {
        fs.mkdirSync(path.join(root, 'Test.' + role));
        fs.writeFileSync(path.join(root, 'Test.' + role, 'Test.' + role + '.csproj'), '');
        fs.writeFileSync(path.join(root, 'Test.' + role, 'Program.cs'), 'a Old b');
    }
    const document = (role, dirty) => ({ uri: { scheme: 'file', fsPath: path.join(root, 'Test.' + role, 'Program.cs') }, isDirty: dirty, positionAt: n => n, getText: () => 'a Old b' });
    const documents = [document('Server', true)];
    const applied = [];
    const { bridge } = create(() => {}, {}, root);
    Object.assign(bridge.vscode, {
        Range: class { constructor(start, end) { Object.assign(this, { start, end }); } },
        Position: class { },
        WorkspaceEdit: class {
            changes = [];
            replace(uri, range, value) { this.changes.push(['直す', path.relative(root, uri.fsPath), value]); }
            createFile(uri) { this.changes.push(['作る', path.relative(root, uri.fsPath)]); }
            insert(uri, position, value) { this.changes.push(['書く', path.relative(root, uri.fsPath), value]); }
        },
        workspace: { textDocuments: documents, openTextDocument: uri => documents.find(doc => doc.uri.fsPath === uri.fsPath), applyEdit: edit => { applied.push(...edit.changes); return true; } }
    });
    const record = { path: '名前の変更の記録.cs', before: null, after: 'x' };
    const answer = changes => async (method, params) => {
        assert.equal(params.documents['../Test.Server/Program.cs'], 'a Old b');
        return { diagram: { revision: '2' }, changes };
    };
    await bridge.schemaBuffers(answer([record, { path: '../Test.Server/Program.cs', before: 'a Old b', after: 'a New b' }]), { revision: '1' });
    assert.deepEqual(applied, [['作る', path.join('Test.Schema', record.path)], ['書く', path.join('Test.Schema', record.path), 'x'], ['直す', path.join('Test.Server', 'Program.cs'), 'New']]);
    await assert.rejects(bridge.schemaBuffers(answer([{ path: '../Test.Other/Program.cs', before: 'a Old b', after: 'a New b' }]), { revision: '1' }), /外は編集できません/);
});
test('クエリを言語に合わせた未保存のエディターへ開き、既存ファイルを変更しない', async () => {
    const shown = [];
    const { bridge } = create(() => {}, { showTextDocument(doc, options) { shown.push([doc, options]); } });
    bridge.vscode.ViewColumn = { Beside: -2 };
    bridge.vscode.workspace = { openTextDocument: options => ({ options, version: 1, isUntitled: true, getText: () => options.content }) };
    for (const [language, id] of [['sql', 'sql'], ['cs', 'csharp'], ['rel', 'seamless-rel']]) {
        await bridge.host('openQueryEditor', { language, code: '商品' });
        assert.deepEqual(shown.at(-1)[0].options, { language: id, content: '商品' });
        assert.deepEqual(shown.at(-1)[1], { preview: false, viewColumn: -2 });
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
test('直接入力した宣言の改名は確認後に残りの参照だけを一括変更する', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-rename-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const dir = path.join(root, 'Test.Schema');
    fs.mkdirSync(dir);
    const before = '// 商品名\nstring 商品名{get;}';
    const after = '// 商品名\nstring 商品名称{get;}';
    const docs = ['Rows.cs', 'Queries.rel'].map((name, i) => ({
        uri: { scheme: 'file', fsPath: path.join(dir, name) }, text: i ? '商品名' : before,
        isDirty: true, positionAt: n => n, getText() { return this.text; }
    }));
    for (const name of ['Test.Schema.csproj', 'Rows.cs', 'Queries.rel']) fs.writeFileSync(path.join(dir, name), '');
    const prompts = [], applied = [];
    let accept = false, conflict = false;
    const { bridge } = create(() => {}, { showInformationMessage(message, options, yes) {
        prompts.push(options.detail);
        if (conflict) docs[0].text += ' ';
        if (accept) return yes;
    } }, root);
    Object.assign(bridge.vscode, {
        Range: class { constructor(start, end) { Object.assign(this, { start, end }); } },
        WorkspaceEdit: class { changes = []; replace(uri, range, value) { this.changes.push([uri.fsPath, range.start, range.end, value]); } },
        workspace: { textDocuments: docs, openTextDocument: uri => docs.find(doc => doc.uri.fsPath === uri.fsPath), applyEdit: edit => { applied.push(edit.changes); return true; } }
    });
    const send = async (method, params) => {
        const diagram = { revision: '1', errors: [], tables: [{ path: '商品', columns: [{ name: '商品名' }], relations: [] }] };
        if (method === 'sourceLocation') {
            assert.equal(params.documents['Rows.cs'], before);
            return { file: 'Rows.cs', line: 2, column: 8 };
        }
        if (!params.edit) return { diagram, changes: [] };
        assert.deepEqual(params.edit, { revision: '1', table: '商品', member: { column: '商品名', value: '商品名称' } });
        return { diagram, changes: [{ path: 'Rows.cs', before, after }, { path: 'Queries.rel', before: '商品名', after: '商品名称' }] };
    };
    async function change(text) {
        docs[0].text = before;
        await bridge.schemaBuffers(send);
        docs[0].text = text;
        bridge.changedSchema = docs[0];
        return bridge.schemaBuffers(send);
    }
    await change(before.replace('商品名', '商品名称'));
    await change(after + ' ');
    assert.equal(prompts.length, 0);
    await change(after);
    assert.deepEqual(prompts, ['Queries.rel']);
    assert.equal(applied.length, 0);
    accept = true;
    conflict = true;
    await assert.rejects(change(after), /確認中にソースが変わりました/);
    assert.equal(applied.length, 0);
    conflict = false;
    docs[0].text = before;
    await bridge.schemaBuffers(async (method, params) => {
        docs[0].text = after;
        bridge.changedSchema = docs[0];
        return send(method, params);
    });
    await bridge.schemaBuffers(send);
    assert.deepEqual(applied, [[[docs[1].uri.fsPath, 3, 3, '称']]]);
});
test('クエリの同期は未保存文書だけを履歴に記録し、古い版と切断後の書き込みを拒否する', async () => {
    const { bridge, posted } = create(() => {}, { showTextDocument() {} });
    let value = 'あ\r\nい';
    const doc = { uri: {}, version: 1, isUntitled: true, getText: () => value, eol: 2, positionAt: i => i };
    const edits = [];
    Object.assign(bridge.vscode, {
        ViewColumn: { Beside: -2 }, EndOfLine: { CRLF: 2 },
        Range: class { constructor(start, end) { Object.assign(this, { start, end }); } },
        WorkspaceEdit: class { replace(uri, range, text) { assert.equal(uri, doc.uri); this.change = [range.start, range.end, text]; } },
        workspace: { openTextDocument: () => doc, applyEdit(edit) {
            edits.push(edit.change);
            const [a, b, text] = edit.change;
            value = value.slice(0, a) + text + value.slice(b);
            doc.version++;
            bridge.queryChanged(doc);
            return true;
        } }
    });
    const opened = await bridge.host('openQueryEditor', { language: 'sql', code: 'あ\nい' });
    assert.equal(opened.code, 'あ\nい');
    const change = { ...opened, code: 'あ\n商品\nい' };
    assert.equal((await bridge.host('syncQueryEditor', change)).version, 2);
    assert.deepEqual(edits, [[3, 3, '商品\r\n']]);
    assert.equal(posted[0].code, change.code);
    await assert.rejects(bridge.host('syncQueryEditor', change), /変更/);
    bridge.queryChanged({ ...doc });
    assert.equal(posted.length, 1);
    bridge.queryChanged(doc, true);
    assert.equal(posted[1].closed, true);
    await assert.rejects(bridge.host('syncQueryEditor', { ...change, version: 2 }), /閉じ/);
    assert.equal(edits.length, 1);
});
test('クエリの入力を順番に同期し、取り消しを反映し、同時入力時はどちらも上書きしない', async () => {
    const old = globalThis.chrome;
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    const { クエリ同期 } = await import('./ui/views/query.js').finally(() => { globalThis.chrome = old; });
    const calls = [], messages = [];
    let text = 'A', release;
    const sync = クエリ同期(async (action, params) => {
        if (action === 'openQueryEditor') return { link: 1, code: text, version: 1 };
        if (action === 'syncQueryEditor') {
            calls.push(params);
            if (calls.length === 1) await new Promise(resolve => { release = resolve; });
            sync.受信({ link: 1, version: params.version + 1, code: params.code });
            return { version: params.version + 1 };
        }
    }, () => text, value => { text = value; }, message => messages.push(message));
    await sync.開く('sql');
    text = 'AB';
    const first = sync.入力();
    text = 'ABC';
    await sync.入力();
    assert.equal(sync.閉じてよいか(), false);
    release();
    await first;
    assert.deepEqual(calls.map(c => [c.version, c.code]), [[1, 'AB'], [2, 'ABC']]);
    assert.equal(sync.閉じてよいか(), true);
    sync.受信({ link: 1, version: 4, code: 'AB' });
    sync.受信({ link: 1, version: 3, code: 'ABC' });
    assert.equal(text, 'AB');
    sync.変換(true);
    text = '入力中';
    await sync.入力();
    sync.受信({ link: 1, version: 5, code: '別の変更' });
    await sync.変換(false);
    assert.equal(text, '入力中');
    assert.match(messages.at(-1), /同期を停止/);
    assert.equal(calls.length, 2);
});
test('エディターを開く途中でクエリを切り替えた場合と閉じた後は遅れた通知を破棄する', async () => {
    const old = globalThis.chrome;
    globalThis.chrome = { webview: { addEventListener() {}, postMessage() {} } };
    const { クエリ同期 } = await import('./ui/views/query.js').finally(() => { globalThis.chrome = old; });
    const detached = [];
    let text = '元', finish;
    const sync = クエリ同期(async (action, params) => {
        if (action === 'openQueryEditor') return new Promise(resolve => { finish = resolve; });
        if (action === 'detachQueryEditor') detached.push(params.link);
        else assert.fail('切断後に書き込みました');
    }, () => text, code => { text = code; }, () => {});
    const first = sync.開く('cs');
    sync.解除();
    text = '次';
    finish({ link: 1, version: 1, code: '元' });
    await first;
    const next = sync.開く('sql');
    finish({ link: 2, version: 1, code: '次' });
    await next;
    sync.受信({ link: 1, version: 2, code: '遅延' });
    assert.equal(text, '次');
    sync.受信({ link: 2, closed: true });
    sync.受信({ link: 2, version: 2, code: '閉じた後' });
    assert.equal(text, '次');
    text = '単独で続行';
    await sync.入力();
    assert.deepEqual(detached, [1, 2]);
});
test('同一 .rel 内の改名では入力済みの宣言に触れず、参照だけを変更する', async () => {
    const { bridge } = create(() => {}, { showInformationMessage: (_, _options, accept) => accept });
    const before = '販売.商品\n    在庫\n一覧\n    販売.商品';
    const after = before.replace('販売.商品', '販売.製品');
    const doc = { getText: () => after };
    const original = { revision: 'base', tables: [], objects: [{ id: '販売.商品', name: '商品', kind: 'View' }] };
    bridge.lastDiagram = original;
    bridge.schemaTexts.set(doc, before);
    const send = async (method, params) => {
        if (method === 'sourceLocation') return { file: 'List.rel', line: 1, column: 1 };
        assert.equal(params.documents['List.rel'], before);
        assert.equal(params.edit.table, '販売.商品');
        return { changes: [{ path: 'List.rel', before, after: before.replaceAll('商品', '製品') }] };
    };
    const proposal = await bridge.proposeRename(send, original, doc, 'List.rel', { 'List.rel': after });
    assert.deepEqual(proposal.preview.changes, [{ path: 'List.rel', before: after, after: after.replace('商品', '製品') }]);
});
test('画面の切り替えは利用者の保存領域に残し、次に開いた画面へ返す', async () => {
    const { 画面の設定 } = require('./appPanel');
    const stored = {};
    const state = { get: key => stored[key], update: async (key, value) => { stored[key] = value; } };
    await 画面の設定(state).remember({ name: '関係のある表だけ', value: true });
    await 画面の設定(state).remember({ name: '自動整列の対象', value: 2 });
    assert.deepEqual(画面の設定(state).recall(), { 関係のある表だけ: true, 自動整列の対象: 2 });
});

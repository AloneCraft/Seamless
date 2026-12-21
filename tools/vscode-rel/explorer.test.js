'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { SeamlessDbExplorerProvider, isSeamlessSolutionFolder } = require('./explorer');

test('確認ファイルは上書きせず、問い合わせは先頭のシステムDBを除いて実行する', async t => {
    const fs = require('node:fs');
    const path = require('node:path');
    const root = fs.mkdtempSync(path.join(require('node:os').tmpdir(), 'seamless-key-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const file = path.join(root, 'check.pub');
    const handlers = new Map(), errors = [], queries = [];
    const vscode = createFakeVscode([{ uri: { scheme: 'file', fsPath: root } }]);
    vscode.commands = { registerCommand: (id, run) => handlers.set(id, run) };
    vscode.window = {
        createTreeView() {}, createOutputChannel: () => ({ appendLine() {}, show() {} }),
        showSaveDialog: async () => ({ scheme: 'file', fsPath: file }),
        showErrorMessage: text => errors.push(text), showInformationMessage() {},
        activeTextEditor: { document: { getText: () => 'query' } }
    };
    const provider = require('./explorer').register(vscode, { subscriptions: [] }, 'Server.dll');
    provider.existsSync = name => name.endsWith('Schema.csproj');
    provider.createClient = () => ({
        async request(method, data) {
            if (method === 'backupRecoveryKey') return Buffer.from([0, 1, 255]).toString('base64');
            if (method === 'databases') return { items: [{ name: 'system', isSystem: true }, { name: 'Shop', version: 3, definitionId: 'shop' }] };
            if (method === 'executeAdHocQuery') queries.push(data);
        },
        dispose() {}
    });
    await handlers.get('seamless.saveRecoveryKey')();
    assert.deepEqual(fs.readFileSync(file), Buffer.from([0, 1, 255]));
    fs.writeFileSync(file, 'keep');
    await handlers.get('seamless.saveRecoveryKey')();
    assert.equal(fs.readFileSync(file, 'utf8'), 'keep');
    assert.equal(errors.length, 1);
    await handlers.get('seamless.runSelectionQuery')();
    assert.equal(queries[0].database, 'Shop');
    assert.equal(queries[0].expectedVersion, 3);
    provider.dispose();
});

test('生成名とフォルダー名が違っても同名の4プロジェクトがそろったソリューションを認識する', t => {
    const fs = require('node:fs');
    const path = require('node:path');
    const root = fs.mkdtempSync(path.join(require('node:os').tmpdir(), 'seamless-grid-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    fs.writeFileSync(path.join(root, 'Blue_Shop.slnx'), '<Solution/>');
    for (const role of ['Schema', 'Client', 'Server', 'Migration']) {
        assert.equal(isSeamlessSolutionFolder(root), false);
        const name = 'Blue_Shop.' + role;
        fs.mkdirSync(path.join(root, name));
        fs.writeFileSync(path.join(root, name, name + '.csproj'), '<Project/>');
    }
    assert.equal(isSeamlessSolutionFolder(root), true);
});

function createFakeVscode(folders) {
    return {
        EventEmitter: class {
            constructor() { this.event = () => {}; }
            fire() {}
            dispose() {}
        },
        TreeItem: class {
            constructor(label, collapsibleState) {
                this.label = label;
                this.collapsibleState = collapsibleState;
            }
        },
        TreeItemCollapsibleState: { None: 0, Collapsed: 1, Expanded: 2 },
        workspace: { workspaceFolders: folders }
    };
}

test('対象ソリューション未選択時は操作を出さず案内のみ返す（D4）', async () => {
    const vscode = createFakeVscode([{ name: 'Other', uri: { scheme: 'file', fsPath: 'G:\\Other' } }]);
    const provider = new SeamlessDbExplorerProvider(vscode, 'Server.dll', { existsSync: () => false });
    const roots = await provider.getChildren();
    assert.equal(roots.length, 1);
    assert.match(roots[0].label, /開かれていません/);
    provider.dispose();
});

test('Server 停止中で管理領域もないときは未起動を表示し databases を呼ばない', async () => {
    const calls = [];
    const vscode = createFakeVscode([{ name: 'App', uri: { scheme: 'file', fsPath: 'G:\\App' } }]);
    const provider = new SeamlessDbExplorerProvider(vscode, 'Server.dll', {
        existsSync: file => file.endsWith('Schema.csproj'),
        createClient: () => ({
            async request(method) {
                calls.push(method);
                return { running: false, hasStore: false };
            },
            dispose() {}
        })
    });
    const roots = await provider.getChildren();
    assert.equal(roots[0].kind, 'solution');
    const children = await provider.getChildren(roots[0]);
    assert.equal(children[0].label, 'Server 未起動');
    assert.deepEqual(calls, ['status']);
    provider.dispose();
});

test('システム DB は definitionId を空にし contextValue を区別する', async () => {
    const vscode = createFakeVscode([{ name: 'App', uri: { scheme: 'file', fsPath: 'G:\\App' } }]);
    const provider = new SeamlessDbExplorerProvider(vscode, 'Server.dll', {
        existsSync: file => file.endsWith('Schema.csproj'),
        createClient: () => ({
            async request(method) {
                if (method === 'status') {
                    return { running: false, hasStore: true };
                }
                if (method === 'databases') {
                    return { items: [{ id: 'system', name: 'system', definitionId: '', isSystem: true }] };
                }
                throw new Error('unexpected ' + method);
            },
            dispose() {}
        })
    });
    const [solution] = await provider.getChildren();
    const children = await provider.getChildren(solution);
    assert.equal(children[1].contextValue, 'seamlessSystemDatabase');
    assert.equal(children[1].definitionId, '');
    assert.equal(children[1].isSystem, true);
    provider.dispose();
});

test('Server 停止中でも管理領域があれば一時読取で DB を展開できる（D8）', async () => {
    const vscode = createFakeVscode([{ name: 'App', uri: { scheme: 'file', fsPath: 'G:\\App' } }]);
    const provider = new SeamlessDbExplorerProvider(vscode, 'Server.dll', {
        existsSync: file => file.endsWith('Schema.csproj'),
        createClient: () => ({
            async request(method) {
                if (method === 'status') {
                    return { running: false, hasStore: true };
                }
                if (method === 'databases') {
                    return { items: [{ id: 'db-1', name: '販売DB' }] };
                }
                throw new Error('unexpected ' + method);
            },
            dispose() {}
        })
    });
    const [solution] = await provider.getChildren();
    const children = await provider.getChildren(solution);
    assert.equal(children[0].label, 'Server 停止中（一時読取）');
    assert.equal(children[1].label, '販売DB');
    provider.dispose();
});

test('Server 稼働中は PID・DB・スキーマ・オブジェクト・関数を展開する', async () => {
    const vscode = createFakeVscode([{ name: 'App', uri: { scheme: 'file', fsPath: 'G:\\App' } }]);
    const provider = new SeamlessDbExplorerProvider(vscode, 'Server.dll', {
        existsSync: file => file.endsWith('Schema.csproj'),
        createClient: () => ({
            async request(method, params) {
                if (method === 'status') {
                    return { running: true, hasStore: true, processId: 4321 };
                }
                if (method === 'databases') {
                    return [{ id: 'db-1', name: '販売DB' }];
                }
                if (method === 'schemas') {
                    assert.deepEqual(params, { databaseId: 'db-1' });
                    return { items: [{ name: 'dbo' }, { name: '' }] };
                }
                if (method === 'objects') {
                    assert.equal(params.databaseId, 'db-1');
                    if (params.schema === '') return { items: [{ id: 't-2', name: 'DefaultTable', kind: 'Table' }] };
                    assert.equal(params.schema, 'dbo');
                    return { items: [{ id: 't-1', name: 'Items', kind: 'Table' }] };
                }
                if (method === 'functions') {
                    if (params.schema === '') return { items: [] };
                    assert.deepEqual(params, { databaseId: 'db-1', schema: 'dbo' });
                    return { items: [{ id: 'f-1', name: 'FindByPrice' }] };
                }
                throw new Error('unexpected ' + method);
            },
            dispose() {}
        })
    });
    const [solution] = await provider.getChildren();
    const children = await provider.getChildren(solution);
    assert.equal(children[0].label, 'Server 稼働中 (PID 4321)');
    assert.equal(children[1].label, '販売DB');
    const schemas = await provider.getChildren(children[1]);
    assert.equal(schemas[0].label, 'dbo');
    assert.equal(schemas[0].kind, 'schema');
    assert.equal(schemas[1].label, '(default)');
    assert.equal((await provider.getChildren(schemas[1]))[0].label, 'DefaultTable');
    const items = await provider.getChildren(schemas[0]);
    assert.equal(items[0].label, 'Items');
    assert.equal(items[0].databaseId, 'db-1');
    assert.equal(items[0].databaseName, '販売DB');
    assert.equal(items[0].description, 'Table');
    assert.equal(items[1].label, 'FindByPrice');
    assert.equal(items[1].description, 'Function');
    provider.dispose();
});

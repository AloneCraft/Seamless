'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { SeamlessDbExplorerProvider, isSeamlessSolutionFolder, register } = require('./explorer');

const folder = { name: 'Shop', uri: { scheme: 'file', fsPath: 'G:\\Shop' } };
function fakeVscode(folders) {
    return {
        EventEmitter: class { event() { } fire() { this.fired = true; } dispose() { } },
        TreeItem: class { constructor(label, collapsibleState) { Object.assign(this, { label, collapsibleState }); } },
        ThemeIcon: class { constructor(id) { this.id = id; } },
        TreeItemCollapsibleState: { None: 0, Collapsed: 1, Expanded: 2 },
        workspace: {
            workspaceFolders: folders, getWorkspaceFolder: () => folders[0],
            createFileSystemWatcher(pattern) {
                const watcher = { pattern, dispose() { } };
                for (const name of ['onDidCreate', 'onDidChange', 'onDidDelete']) {
                    watcher[name] = run => { watcher.changed = run; };
                }
                this.watcher = watcher;
                return watcher;
            }
        }
    };
}
function create(folders, answers, calls = []) {
    return new SeamlessDbExplorerProvider(fakeVscode(folders), 'Server.dll', {
        isSolution: root => root === folder.uri.fsPath,
        createClient: () => ({
            async request(method, params, target) {
                calls.push([method, target]);
                const answer = answers[method];
                return typeof answer === 'function' ? answer(params, target) : answer;
            },
            dispose() { }
        })
    });
}

test('同じ名前の4プロジェクトがそろったソリューションだけを認識する', t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-explorer-'));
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

test('対象のソリューションがないときは、操作を出さず案内だけを出す', async () => {
    const [notice] = await create([{ name: 'Other', uri: { scheme: 'file', fsPath: 'G:\\Other' } }], {}).getChildren();
    assert.match(notice.label, /開かれていません/);
    assert.equal(notice.children, undefined);
});

test('止まっている運用用は開かず、開発用だけを読む', async () => {
    const calls = [];
    const provider = create([folder], {
        applicationStatus: { production: { exists: true, running: false, generation: 3 }, development: { exists: true, running: false } },
        databases: { items: [{ id: 'system', isSystem: true, definitionId: '' }, { id: 'db:1', name: 'Shop', definitionId: 'db-1' }] },
        schemas: { items: [{ name: 'dbo' }] },
        objects: { items: [{ id: 'dbo.Orders', name: 'Orders', schema: 'dbo', kind: 'Table' }, { id: 'dbo.Big', name: 'Big', schema: 'dbo', kind: 'View' }] },
        functions: { items: [{ name: 'Total', target: { databaseId: 'db:1', token: 7 } }] }
    }, calls);
    const [solution] = await provider.getChildren();
    const [production, development] = await provider.getChildren(solution);
    assert.equal(production.description, '版 3・停止中');
    assert.equal(production.children, undefined);
    const [schema] = await provider.getChildren(development);
    const [table, view, method] = await provider.getChildren(schema);
    assert.deepEqual(table.args, { 名: 'dbo.Orders', id: 'dbo.Orders', 種類: 'Table' });
    assert.deepEqual([table.view, view.view, method.view], ['表', '対象', '関数']);
    assert.deepEqual(method.args.target, { databaseId: 'db:1', token: 7 });
    assert.ok(calls.slice(1).every(([, target]) => target === 'development'));
    assert.equal(provider.getTreeItem(table).command.arguments[0], table);
});

test('読めないときは理由を出す', async () => {
    const provider = create([folder], { applicationStatus: () => { throw new Error('接続できません'); } });
    const [solution] = await provider.getChildren();
    const [problem] = await provider.getChildren(solution);
    assert.equal(problem.description, '接続できません');
});

test('エディターからのクエリは、選択範囲を開発用で実行する', async () => {
    const handlers = new Map();
    const opened = [];
    const vscode = fakeVscode([folder]);
    vscode.commands = { registerCommand: (id, run) => handlers.set(id, run) };
    vscode.window = {
        createTreeView() { },
        activeTextEditor: { selection: { isEmpty: false }, document: { languageId: 'csharp', uri: folder.uri, getText: range => range ? 'q.Orders' : '全文' } }
    };
    const provider = register(vscode, { subscriptions: [] }, 'Server.dll', (...values) => opened.push(values.slice(3, 5)));
    provider.isSolution = () => true;
    await handlers.get('seamless.runSelectionQuery')();
    await handlers.get('seamless.showBackups')({ solutionRoot: 'G:\\Shop', target: 'production' });
    assert.deepEqual(opened[0], ['G:\\Shop', { view: 'クエリ', target: 'development', args: { code: 'q.Orders', relational: false, run: true } }]);
    assert.deepEqual(opened[1], ['G:\\Shop', { view: 'バックアップ', target: 'production' }]);
});

test('Server が起動または停止したら、続けて起きた分をまとめて一覧を1回だけ読み直す', async () => {
    const vscode = fakeVscode([folder]);
    vscode.commands = { registerCommand() { } };
    vscode.window = { createTreeView() { } };
    const context = { subscriptions: [] };
    const provider = register(vscode, context, 'Server.dll', () => { });
    let refreshed = 0;
    provider.refresh = () => refreshed++;
    assert.match(vscode.workspace.watcher.pattern, /manager-connection\.json$/);
    vscode.workspace.watcher.changed();
    vscode.workspace.watcher.changed();
    assert.equal(refreshed, 0);
    await new Promise(resolve => setTimeout(resolve, 500));
    assert.equal(refreshed, 1);
});

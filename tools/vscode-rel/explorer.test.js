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
        debug: { onDidTerminateDebugSession(run) { this.terminated = run; return { dispose() { } }; } },
        Uri: { from: parts => parts },
        workspace: {
            onDidSaveTextDocument(run) { this.saved = run; return { dispose() { } }; },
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
function fakeContext(stored = {}) {
    return { subscriptions: [], globalState: { get: key => stored[key], update: async (key, value) => { stored[key] = value; } } };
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

test('対象のソリューションがないときは、一覧を空にして作る・開くの案内を出す', async () => {
    assert.deepEqual(await create([{ name: 'Other', uri: { scheme: 'file', fsPath: 'G:\\Other' } }], {}).getChildren(), []);
    const [welcome] = require('./package.json').contributes.viewsWelcome;
    assert.equal(welcome.when, 'seamless.hasNoDatabaseProject', '調べ終わる前には案内を出さない');
    assert.match(welcome.contents, /command:seamless\.newSolution[\s\S]*command:seamless\.browseSolution/);
});

test('親のフォルダーを開いたときは、下のソリューションを開く項目を出す', async t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-explorer-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const solution = path.join(root, 'Shop');
    for (const role of ['Schema', 'Server', 'Client', 'Migration']) {
        fs.mkdirSync(path.join(solution, 'Shop.' + role), { recursive: true });
        fs.writeFileSync(path.join(solution, 'Shop.' + role, 'Shop.' + role + '.csproj'), '<Project/>');
    }
    fs.writeFileSync(path.join(solution, 'Shop.slnx'), '<Solution/>');
    fs.mkdirSync(path.join(root, 'feed'));
    const vscode = fakeVscode([{ name: 'parent', uri: { scheme: 'file', fsPath: root } }]);
    const items = await new SeamlessDbExplorerProvider(vscode, 'Server.dll').getChildren();
    assert.deepEqual(items.map(item => item.command.command), ['seamless.openSolutionFolder', 'seamless.newSolution', 'seamless.browseSolution']);
    assert.deepEqual(items[0].command.arguments, [solution]);
});

test('止まっている運用用は開かず、開発用だけを読む', async () => {
    const calls = [];
    const provider = create([folder], {
        applicationStatus: { production: { exists: true, running: false, generation: 3 }, development: { exists: true, running: false } },
        databases: { items: [{ id: 'system', isSystem: true, definitionId: '' }, { id: 'db:1', name: 'Shop', definitionId: 'db-1' }] },
        schemas: { items: [{ name: 'dbo' }] },
        objects: { items: [{ id: 'dbo.Orders', name: 'Orders', schema: 'dbo', kind: 'Table' }, { id: 'dbo.Big', name: 'Big', schema: 'dbo', kind: 'View' }] },
        call: { parameters: [{ name: 'price', type: 'System.Decimal' }] },
        functions: { items: [{ name: 'Doubled', target: { origin: 0, databaseId: 'db:1' } }, { name: 'Total', target: { origin: 1, databaseId: 'db:1', token: 7 } }] }
    }, calls);
    const [solution] = await provider.getChildren();
    const [home, development, production, diagram, publish, more] = await provider.getChildren(solution);
    assert.deepEqual([home.view, diagram.view, publish.view, more.label], ['ホーム', '関係', '公開', 'くわしい機能']);
    assert.equal(production.description, '版 3・停止中');
    assert.equal(production.children, undefined);
    const [query, schema] = await provider.getChildren(development);
    assert.equal(query.view, 'クエリ');
    // DB の中の関数は物の一覧にも出るので、2つ並べない。
    const headings = await provider.getChildren(schema);
    assert.deepEqual(headings.map(({ label, description, open }) => [label, description, open]), [['テーブル', '1', true], ['ビュー', '1', true], ['関数', '1', true]]);
    const [table, view, method, ...rest] = (await Promise.all(headings.map(heading => provider.getChildren(heading)))).flat();
    assert.deepEqual([table.icon, view.icon, method.icon], ['table', 'eye', 'plug']);
    assert.equal(view.tooltip, 'ビュー dbo.Big');
    assert.deepEqual(rest, []);
    assert.deepEqual(table.args, { 名: 'dbo.Orders', id: 'dbo.Orders', 種類: 'Table' });
    assert.deepEqual([table.view, view.view, method.view], ['表', '対象', '関数']);
    assert.equal(method.label, 'Total(decimal price)');
    assert.deepEqual(method.args.target, { origin: 1, databaseId: 'db:1', token: 7 });
    assert.ok(calls.slice(1).every(([, target]) => target === 'development'));
    assert.equal(provider.getTreeItem(table).command.arguments[0], table);
});

test('読めないときは理由を出す', async () => {
    const provider = create([folder], { applicationStatus: () => { throw new Error('接続できません'); } });
    const [solution] = await provider.getChildren();
    const [, problem] = await provider.getChildren(solution);
    assert.equal(problem.description, '接続できません');
});

test('見出しは決まった順に並び、.rel の物を分け、知らない種類も落とさない', async () => {
    const { 分類する, 物の種類, 値だけ } = await import('./ui/catalog.js');
    const 物 = (name, kind, usesRelation) => ({ name, kind, usesRelation });
    const 組々 = 分類する([
        物('合計', 'View', true), 物('税込', 'ScalarFunction', true), 物('顧客', 'Table', true), 物('件数', 'Property'), 物('一覧', 'View'),
        物('値', 'ScalarFunction'), 物('絞る', 'TableFunction'), 物('記録', 'Set'), 物('品物', 'Table'), 物('新種', 'Unknown'), 物('追加', 'StoredProcedure'),
        物('登録', 'Function'), 物('sys', 'SystemView'), 物('版', 'SystemProperty')
    ]);
    assert.deepEqual(組々.map(({ 名, 物々 }) => [名, 物々.map(({ name }) => name).join()]), [
        ['テーブル', '品物'], ['取引を通さない表', '記録'], ['ビュー', '一覧'], ['関数', '値,絞る,登録'], ['プロパティ', '件数'], ['手続き', '追加'],
        ['リレーション', '顧客'], ['クエリ', '合計,税込'], ['システムビュー', 'sys,版'], ['Unknown', '新種']]);
    assert.deepEqual([物の種類(物('合計', 'View', true)).名, 物の種類(物('一覧', 'View')).名], ['.rel のビュー', 'ビュー']);
    assert.notEqual(物の種類(物('合計', 'View', true)).icon, 物の種類(物('一覧', 'View')).icon);
    assert.deepEqual(分類する([]), []);
    assert.deepEqual([['Property', 'System.Decimal'], ['Property', 'Shop.Total'], ['ScalarFunction', 'System.Int32'], ['View', 'System.Int32']].map(([kind, recordType]) => 値だけ({ kind, recordType })), [true, false, true, false]);
    assert.deepEqual([30, 31].map(数 => 分類する(Array.from({ length: 数 }, () => 物('表', 'Table')))[0].開く), [true, false]);
});

test('入れ直した後で未起動の開発用は、失敗ではなく起動の案内を出す', async () => {
    const provider = create([folder], {});
    const read = (target, message) => provider.getChildren({ target, children: async () => { throw new Error(message); } });
    const mismatch = '現在のホストの共有依存DLLが成果物のビルド時と一致しません: Client';
    const [guide] = await read('development', mismatch);
    assert.match(guide.label, /^開発用を起動すると一覧が出ます/);
    assert.equal(guide.icon, 'info');
    for (const [target, message] of [['production', mismatch], ['development', '読めません']]) {
        const [item] = await read(target, message);
        assert.equal(item.icon, 'error', '別の失敗は隠さない');
        assert.equal(item.description, message);
    }
});

test('以前の17画面は、新しいメニューから全部開ける', async () => {
    const provider = create([folder], { applicationStatus: { development: { exists: false }, production: null } });
    const [solution] = await provider.getChildren();
    const items = await provider.getChildren(solution);
    const groups = await provider.getChildren(items.at(-1));
    const screens = (await Promise.all(groups.slice(0, -1).map(group => provider.getChildren(group)))).flat();
    const views = [...items, ...screens].map(item => item.view).filter(Boolean).concat('クエリ').sort();
    assert.deepEqual(views, ['ホーム', 'クエリ', '公開', '取り込み', '書き出し', '関係', '校正', '計画', '計測', '履歴', '物理構成', 'バックアップ', '復元', '状態', '利用者', 'ロール', '監査', '手順'].sort());
});

test('ホームの次にすることは、状態ごとに1つに決まる', async () => {
    const { 次の一手 } = await import('./ui/menu.js');
    assert.equal(次の一手({ emptySchema: true, production: null, development: { exists: false } }), '取り込みか記述');
    assert.equal(次の一手({ emptySchema: false, production: null, development: { exists: false } }), '起動');
    assert.equal(次の一手({ emptySchema: false, production: null, development: { exists: true, running: false } }), '起動');
    assert.equal(次の一手({ emptySchema: false, production: null, development: { exists: true, running: true } }), '試す');
});

test('エディターからのクエリは、選択範囲を開発用で実行する', async () => {
    const handlers = new Map();
    const opened = [];
    const vscode = fakeVscode([folder]);
    vscode.commands = { registerCommand: (id, run) => handlers.set(id, run) };
    vscode.window = {
        createTreeView() { }, registerFileDecorationProvider: () => ({ dispose() { } }),
        activeTextEditor: { selection: { isEmpty: false }, document: { languageId: 'csharp', uri: folder.uri, getText: range => range ? 'q.Orders' : '全文' } }
    };
    const provider = register(vscode, fakeContext(), 'Server.dll', (...values) => opened.push(values.slice(3, 5)));
    provider.isSolution = () => true;
    // 開いた直後に、SeamlessDB のソリューションの画面が出る。
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(opened.splice(0), [['G:\\Shop', undefined]]);
    await handlers.get('seamless.runSelectionQuery')();
    await handlers.get('seamless.showBackups')({ solutionRoot: 'G:\\Shop', target: 'production' });
    assert.deepEqual(opened[0], ['G:\\Shop', { view: 'クエリ', target: 'development', args: { code: 'q.Orders', relational: false, run: true } }]);
    assert.deepEqual(opened[1], ['G:\\Shop', { view: 'バックアップ', target: 'production' }]);
});

test('Server が起動または停止したら、続けて起きた分をまとめて一覧を1回だけ読み直す', async () => {
    const vscode = fakeVscode([folder]);
    vscode.commands = { registerCommand() { } };
    vscode.window = { createTreeView() { }, registerFileDecorationProvider: () => ({ dispose() { } }) };
    const context = fakeContext();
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

test('デバッグが終わったら、接続用のファイルが残っていても一覧を読み直す', async () => {
    const vscode = fakeVscode([folder]);
    vscode.commands = { registerCommand() { } };
    vscode.window = { createTreeView() { }, registerFileDecorationProvider: () => ({ dispose() { } }) };
    const provider = register(vscode, fakeContext(), 'Server.dll', () => { });
    let refreshed = 0;
    provider.refresh = () => refreshed++;
    vscode.debug.terminated();
    await new Promise(resolve => setTimeout(resolve, 500));
    assert.equal(refreshed, 1);
});

function temporary(context) {
    const base = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-new-'));
    context.after(() => fs.rmSync(base, { recursive: true, force: true }));
    return base;
}
function write(root, file, text = '') {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    fs.writeFileSync(path.join(root, file), text);
}
function projects(root, name) {
    for (const role of ['Schema', 'Server', 'Client', 'Migration']) {
        write(root, path.join(name + '.' + role, name + '.' + role + '.csproj'));
    }
}

test('ソリューション名が DB の名前と違っても、4プロジェクトを含んでいれば認識する', context => {
    const root = temporary(context);
    projects(root, 'AdventureWorks2016');
    write(root, 'Import2.slnx', '<Solution/>');
    assert.equal(isSeamlessSolutionFolder(root), false);
    write(root, 'Import2.slnx', '<Solution><Project Path="AdventureWorks2016.Schema/AdventureWorks2016.Schema.csproj"/></Solution>');
    assert.equal(isSeamlessSolutionFolder(root), true);
});

test('作れる空の場所は、空のフォルダーか、プロジェクトの無いソリューションだけ', context => {
    const { isEmptyPlace } = require('./newSolution');
    const base = temporary(context);
    const place = (name, files) => {
        const root = path.join(base, name);
        fs.mkdirSync(root);
        for (const [file, text] of Object.entries(files)) {
            write(root, file, text);
        }
        return isEmptyPlace(root);
    };
    assert.equal(place('empty', {}), true);
    assert.equal(place('git', { '.git/config': '' }), true);
    assert.equal(place('solution', { 'A.slnx': '<Solution/>', 'README.md': '' }), true);
    assert.equal(place('used', { 'A.slnx': '<Solution><Project Path="x/x.csproj"/></Solution>' }), false);
    assert.equal(place('code', { 'src/app/app.csproj': '' }), false);
    assert.equal(place('other', { 'index.html': '' }), false);
});

test('名前を変えて作るときは、フォルダーを閉じた後でフォルダーと .slnx を変え、開き直して続きを出す', async context => {
    const { createHere, resume } = require('./newSolution');
    const base = temporary(context);
    const from = path.join(base, 'Import2');
    write(from, 'Import2.slnx', '<Solution/>');
    write(from, 'Import2.slnLaunch', '[]');
    const executed = [];
    const requests = [];
    const stored = {};
    const state = fakeContext(stored).globalState;
    const vscode = {
        Uri: { file: fsPath => ({ fsPath }) }, ProgressLocation: {}, workspace: { workspaceFolders: [{ uri: { fsPath: from } }] },
        commands: { executeCommand: async (...values) => executed.push(values) },
        window: { withProgress: (_, run) => run(), showErrorMessage: message => assert.fail(message) }
    };
    const connect = async (root, use) => use({ request: async (method, params) => requests.push([root, method, params]) });
    const then = { view: '取り込み', args: { 元: { server: 'localhost', database: 'AdventureWorks2016', password: '秘密' } } };
    assert.equal(await createHere(vscode, state, connect, from, { name: 'AdventureWorks2016', sample: false, rename: true, then }), 'reopening');
    assert.deepEqual(executed, [['workbench.action.closeFolder']]);
    assert.ok(!JSON.stringify(stored).includes('秘密'), 'パスワードを保存しました。');

    // 閉じる前の窓では実行しない。
    assert.equal(await resume(vscode, state, connect, () => assert.fail()), false);
    vscode.workspace.workspaceFolders = undefined;
    assert.equal(await resume(vscode, state, connect, () => assert.fail()), true);
    const to = path.join(base, 'AdventureWorks2016');
    assert.deepEqual(fs.readdirSync(to).sort(), ['AdventureWorks2016.slnLaunch', 'AdventureWorks2016.slnx']);
    assert.ok(!fs.existsSync(from));
    assert.deepEqual(requests, [[to, 'createSolution', { name: 'AdventureWorks2016', sample: false }]]);
    assert.equal(executed.at(-1)[0], 'vscode.openFolder');

    vscode.workspace.workspaceFolders = [{ uri: { fsPath: to } }];
    const shown = [];
    assert.equal(await resume(vscode, state, connect, (root, next) => shown.push([root, next.view, next.args.元.database])), true);
    assert.deepEqual(shown, [[to, '取り込み', 'AdventureWorks2016']]);
    assert.equal(await resume(vscode, state, connect, () => assert.fail()), false);
});

test('名前を変えないときは、その場で作る', async () => {
    const { createHere } = require('./newSolution');
    const requests = [];
    const connect = async (root, use) => use({ request: async (method, params) => requests.push([root, method, params]) });
    assert.equal(await createHere({}, {}, connect, 'G:\\Shop', { name: 'Shop', sample: true, rename: false }), 'created');
    assert.deepEqual(requests, [['G:\\Shop', 'createSolution', { name: 'Shop', sample: true }]]);
});

test('開いた直後に、空の場所なら画面を1回出し、関係のない場所では出さない', async context => {
    const base = temporary(context);
    fs.mkdirSync(path.join(base, 'empty'));
    write(path.join(base, 'web'), 'index.html');
    const activate = async name => {
        const root = path.join(base, name);
        const vscode = fakeVscode([{ name, uri: { scheme: 'file', fsPath: root } }]);
        vscode.commands = { registerCommand() { } };
        vscode.window = { createTreeView() { }, registerFileDecorationProvider: () => ({ dispose() { } }) };
        const opened = [];
        register(vscode, fakeContext(), 'Server.dll', (...values) => opened.push(values[3]));
        await new Promise(resolve => setImmediate(resolve));
        return opened;
    };
    assert.deepEqual(await activate('empty'), [path.join(base, 'empty')]);
    assert.deepEqual(await activate('web'), []);
});

test('DB の名前は、使えない文字だけを変えてプロジェクト名にする', async () => {
    const { ソリューション名 } = await import('./ui/connection.js');
    const names = ['AdventureWorks2016', '販売 管理', '2024Sales', 'a.b-c.2'].map(ソリューション名);
    assert.deepEqual(names, ['AdventureWorks2016', '販売_管理', '_2024Sales', 'a.b_c._2']);
});

test('接続の文は製品ごとに作り、パスワードを入れない', async () => {
    const { 接続の形, 接続の要求 } = await import('./ui/connection.js');
    const make = (provider, server, more) => 接続の要求({ provider, server, windows: false, user: 'sa', password: 'x', encryption: 'verify', ...more });
    assert.deepEqual(make('SqlServer', 'a"b'), { provider: 'SqlServer', connectionString: 'Data Source="a""b";Encrypt=True;TrustServerCertificate=False;User ID="sa"', password: 'x' });
    assert.deepEqual(make('SqlServer', 'a', { windows: true, encryption: 'trust' }), { provider: 'SqlServer', connectionString: 'Data Source="a";Encrypt=True;TrustServerCertificate=True;Integrated Security=True' });
    assert.deepEqual(make('PostgreSql', 'db'), { provider: 'PostgreSql', connectionString: 'Host="db";Username="sa";SSL Mode=VerifyFull', password: 'x' });
    // Windows 認証の無い製品では、前の画面から引き継いだ指定を使わない。
    assert.equal(make('PostgreSql', ' 10.0.0.1:5433 ', { windows: true, encryption: 'none' }).connectionString, 'Host="10.0.0.1";Port=5433;Username="sa";SSL Mode=Disable');
    assert.equal(make('PostgreSql', '[::1]:5433', { encryption: 'trust' }).connectionString, 'Host="::1";Port=5433;Username="sa";SSL Mode=Require');
    assert.equal(make('PostgreSql', '::1').connectionString, 'Host="::1";Username="sa";SSL Mode=VerifyFull');
    assert.deepEqual(make('MySql', 'db'), { provider: 'MySql', connectionString: 'Server="db";User ID="sa";SSL Mode=VerifyFull', password: 'x' });
    assert.equal(make('MySql', '10.0.0.1:3307', { windows: true, encryption: 'none' }).connectionString, 'Server="10.0.0.1";Port=3307;User ID="sa";SSL Mode=None');
    assert.equal(make('MySql', '[::1]:3307', { encryption: 'trust' }).connectionString, 'Server="::1";Port=3307;User ID="sa";SSL Mode=Required');
    assert.deepEqual(make('Oracle', 'db', { service: 'FREEPDB1', encryption: 'trust' }), { provider: 'Oracle', connectionString: 'Data Source="db/FREEPDB1";User Id="sa"', password: 'x' });
    assert.equal(make('Oracle', ' [::1]:1522 ', { service: ' orcl ', encryption: 'none' }).connectionString, 'Data Source="[::1]:1522/orcl";User Id="sa";Encrypt=False');
    // 画面の初期値は、証明書まで確かめる。Oracle は、サーバー側の準備が要るので、暗号化だけを必ずする。
    assert.deepEqual(Object.entries(接続の形).map(([製品, 形]) => [製品, 形.暗号化[0][0]]), [['SqlServer', 'verify'], ['PostgreSql', 'verify'], ['MySql', 'verify'], ['Oracle', 'trust']]);
});

test('一覧を読み終えてから、時間のかかる C# の違いを調べる', async () => {
    for (const schema of ['', 'dbo']) {
        const calls = [];
        const provider = create([folder], {
            applicationStatus: { production: { exists: true, running: true }, development: { exists: true, running: false } },
            sourceChanges: { files: [], problems: [], objects: [] },
            databases: { items: [{ id: 'db:1', name: 'Shop', definitionId: 'db-1' }] },
            schemas: { items: [{ name: schema }] },
            objects: { items: [{ id: 'Items', name: 'Items', schema, kind: 'Table' }] },
            functions: { items: [] }
        }, calls);
        const [, development] = await provider.getChildren((await provider.getChildren())[0]);
        await provider.getChildren(development);
        await new Promise(resolve => setTimeout(resolve, 20));
        const names = calls.map(([method]) => method);
        assert.ok(names.includes('objects'));
        assert.ok(names.indexOf('sourceChanges') > Math.max(names.lastIndexOf('objects'), names.lastIndexOf('functions')), names.join());
        assert.deepEqual(calls.filter(([method]) => method === 'sourceChanges').map(([, target]) => target).sort(), ['development', 'production']);
        assert.equal(names.filter(name => name === 'databases').length, 1, '同じ一覧を二度読まない');
    }
});

test('C# の変更は印で示し、誤りがある間は場所を出す。保存すると調べ直す', async () => {
    let changes = { files: ['Items.cs'], problems: [], objects: [{ id: 'dbo.Orders', name: 'Orders', kind: 'Table', state: 'Changed' }, { id: 'dbo.Stock', name: 'Stock', kind: 'Table', state: 'Added', usesRelation: true }, { id: 'procedure:P.Add/1', name: 'Add', kind: 'StoredProcedure', state: 'Removed' }] };
    const provider = create([folder], {
        applicationStatus: { production: null, development: { exists: true, running: true } },
        sourceChanges: () => changes,
        databases: { items: [{ id: 'db:1', name: 'Shop', definitionId: 'db-1' }] },
        schemas: { items: [{ name: 'dbo' }] },
        objects: { items: [{ id: 'dbo.Add', name: 'Add', schema: 'dbo', kind: 'StoredProcedure' }, { id: 'dbo.Orders', name: 'Orders', schema: 'dbo', kind: 'Table' }, { id: 'dbo.Same', name: 'Same', schema: 'dbo', kind: 'View' }] },
        functions: { items: [] },
        objectDetails: { columns: [{ name: 'Id', type: 'System.Int32' }, { name: 'ShopId', type: 'System.Int32', isNullable: true }], keyMembers: [{ name: 'Id' }], foreignKeys: [{ name: 'FK', referencedTable: 'dbo.Shops', columns: ['ShopId'], referencedColumns: ['Id'] }], constraints: [{ name: 'PK_Orders', kind: 'PRIMARY KEY' }, { name: 'FK', kind: 'FOREIGN KEY' }, { name: 'CK_Count', kind: 'CHECK' }, { name: 'UQ_Code', kind: 'UNIQUE', isDisabled: true }] },
        sourceLocation: ({ objectId }) => ({ file: 'Tables/' + objectId + '.cs', line: 3, column: 5 })
    });
    const settle = () => new Promise(resolve => setTimeout(resolve, 20));
    const development = async () => (await provider.getChildren((await provider.getChildren())[0]))[1];
    await development();
    await settle();
    const node = await development();
    assert.equal(node.description, '稼働中・C# に変更あり（追加 1・変更 1・削除 1）');
    const [, added, schema] = await provider.getChildren(node);
    assert.deepEqual((await provider.getChildren(added)).map(({ label, change }) => [label, change]), [['Stock', 'Added']]);
    assert.match((await provider.getChildren(added))[0].tooltip, /^リレーション dbo\.Stock/);
    const [orders, same, procedure] = (await Promise.all((await provider.getChildren(schema)).map(heading => provider.getChildren(heading)))).flat();
    assert.deepEqual([procedure.change, orders.change, same.change], ['Removed', 'Changed', undefined]);
    assert.match(orders.tooltip, /^表 dbo\.Orders\nC# で変更されました.*\n.*F5/s);
    assert.equal(provider.getTreeItem(orders).resourceUri.query, 'Changed');
    assert.deepEqual((await provider.getChildren(orders)).map(({ label, description, icon }) => [label, description, icon]), [['Id', 'int', 'key'], ['ShopId', 'int?', 'references'], ['CK_Count', '値の検査', 'shield'], ['UQ_Code', '重複なし・無効', 'shield']]);
    const [idColumn] = await provider.getChildren(orders);
    assert.deepEqual([idColumn.objectId, idColumn.column, idColumn.contextValue], [orders.objectId, 'Id', 'seamlessColumn']);
    const opened = [];
    await provider.openDefinition(orders, (...given) => opened.push(given));
    assert.deepEqual(opened, [[orders.solutionRoot, { file: 'Tables/dbo.Orders.cs', line: 3, column: 5 }]]);
    provider.emitter.fired = false;
    changes = { files: ['Items.cs'], problems: [{ file: 'Items.cs', line: 3, column: 9, message: '; が必要です' }], objects: [] };
    await provider.sourceSaved('G:\\Shop' + path.sep + 'Items.cs');
    assert.equal(provider.emitter.fired, true);
    const [, problems] = await provider.getChildren(await development());
    const [problem] = await provider.getChildren(problems);
    assert.deepEqual([problem.label, problem.description, problem.command.arguments], ['; が必要です', 'Items.cs 3 行', ['G:\\Shop', { file: 'Items.cs', line: 3, column: 9 }]]);
    // 変わっていなければ、描き直しを繰り返さない。
    await settle();
    provider.emitter.fired = false;
    await development();
    await settle();
    assert.equal(provider.emitter.fired, false);
});
test('ツリーに関数の引数と型を宣言順に表示する', async () => {
    const { ツリー名 } = await import('./ui/catalog.js');
    const parameters = [{ name: 'id', type: 'System.Int32' }, { name: 'max', type: 'System.Decimal', isNullable: true }];
    assert.equal(ツリー名({ kind: 'TableFunction', name: '注文', parameters }), '注文(int id, decimal? max)');
    assert.equal(ツリー名({ kind: 'ScalarFunction', name: '合計', parameters: [] }), '合計()');
    assert.equal(ツリー名({ kind: 'View', name: '一覧' }), '一覧');
});

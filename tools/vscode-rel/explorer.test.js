'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { SeamlessDbExplorerView, isSeamlessSolutionFolder, register } = require('./explorer');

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

function sidebar(folders, options = {}) {
    const vscode = fakeVscode(folders);
    vscode.Uri.joinPath = (base, name) => ({ fsPath: path.join(base.fsPath, name) });
    vscode.workspace.textDocuments = [];
    for (const name of ['onDidOpenTextDocument', 'onDidChangeTextDocument', 'onDidCloseTextDocument']) {
        vscode.workspace[name] = () => ({ dispose() { } });
    }
    const executed = [];
    vscode.commands = { executeCommand: async (...values) => executed.push(values) };
    const posted = [];
    let receive;
    const webview = {
        cspSource: 'vscode-resource:', asWebviewUri: uri => uri.fsPath,
        onDidReceiveMessage: run => { receive = run; }, postMessage: message => posted.push(message)
    };
    const explorer = new SeamlessDbExplorerView(vscode, { extensionUri: { fsPath: __dirname } }, 'Server.dll', {
        createClient: () => ({ request: async () => null, dispose() { } }), ...options
    });
    explorer.resolveWebviewView({ webview, onDidDispose() { } });
    return { explorer, webview, posted, executed, send: message => receive(message) };
}

test('一覧には Visual Studio と同じ画面を載せ、画面は大きな画面に焦点を残して開く', async t => {
    const shown = [];
    const { explorer, webview, posted, send } = sidebar([folder], { isSolution: () => true, show: (...values) => shown.push(values) });
    t.after(() => explorer.dispose());
    assert.match(webview.html, /<body class="一覧だけ">/);
    assert.match(webview.html, /app\.js/);
    await send({ type: 'host', id: 1, action: 'openView', params: { view: '表', args: { 名: 'dbo.Orders' }, target: 'development' } });
    assert.deepEqual(shown, [['G:\\Shop', { view: '表', args: { 名: 'dbo.Orders' }, target: 'development' }, { preserveFocus: true }]]);
    await send({ type: 'host', id: 2, action: 'solutions', params: {} });
    assert.deepEqual(posted.at(-1).result, { folders: [{ name: 'Shop', root: 'G:\\Shop' }], current: 'G:\\Shop' });
    explorer.refresh();
    explorer.sourceSaved(path.join('G:\\Shop', 'Shop.Schema', 'Schema.cs'));
    explorer.sourceSaved(path.join('G:\\Other', 'a.cs'));
    assert.deepEqual(posted.slice(-2), [{ type: 'refresh' }, { type: 'sourceChanged' }]);
});

test('ソリューションがないときは、作る・開くの案内を出し、押した操作だけを実行する', async () => {
    const { webview, executed, send } = sidebar([{ name: 'Other', uri: { scheme: 'file', fsPath: 'G:\\Other' } }], { isSolution: () => false, findBelow: () => ['G:\\Other\\<Shop>'] });
    assert.match(webview.html, /data-command="newSolution"[\s\S]*data-command="browseSolution"/);
    assert.match(webview.html, /&lt;Shop&gt; を開く/);
    await send({ type: 'start', command: 'newSolution', root: '' });
    await send({ type: 'start', command: 'runSelectionQuery', root: '' });
    assert.deepEqual(executed, [['seamless.newSolution']]);
});

test('案内を出している場所に DB を作ったら、読み直しで一覧に替わる', t => {
    let created = false;
    const { explorer, webview } = sidebar([folder], { isSolution: () => created, findBelow: () => [] });
    t.after(() => explorer.dispose());
    assert.match(webview.html, /data-command="newSolution"/);
    created = true;
    explorer.refresh();
    assert.match(webview.html, /<body class="一覧だけ">/);
    assert.match(webview.html, /app\.js/);
});

test('左の一覧は Webview で宣言し、古い一覧の設定を残さない', () => {
    const { contributes } = require('./package.json');
    assert.equal(contributes.views.seamlessDb[0].type, 'webview');
    assert.equal(contributes.keybindings, undefined);
    assert.equal(contributes.menus['view/item/context'], undefined);
});

test('以前の17画面は、メニューから全部開ける', async () => {
    const { 主な画面, 組々 } = await import('./ui/menu.js');
    const views = [...Object.keys(主な画面), ...組々.flatMap(組 => Object.keys(組.画面))].sort();
    assert.deepEqual(views, ['ホーム', 'クエリ', '公開', '取り込み', '書き出し', '関係', '校正', '計画', '計測', '履歴', '物理構成', 'バックアップ', '復元', '状態', '利用者', 'ロール', '監査', '手順'].sort());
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
    assert.equal(await createHere(vscode, state, connect, from, { name: 'AdventureWorks2016', sample: 'none', rename: true, then }), 'reopening');
    assert.deepEqual(executed, [['workbench.action.closeFolder']]);
    assert.ok(!JSON.stringify(stored).includes('秘密'), 'パスワードを保存しました。');

    // 閉じる前の窓では実行しない。
    assert.equal(await resume(vscode, state, connect, () => assert.fail()), false);
    vscode.workspace.workspaceFolders = undefined;
    assert.equal(await resume(vscode, state, connect, () => assert.fail()), true);
    const to = path.join(base, 'AdventureWorks2016');
    assert.deepEqual(fs.readdirSync(to).sort(), ['AdventureWorks2016.slnLaunch', 'AdventureWorks2016.slnx']);
    assert.ok(!fs.existsSync(from));
    assert.deepEqual(requests, [[to, 'createSolution', { name: 'AdventureWorks2016', sample: 'none' }]]);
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
    assert.equal(await createHere({}, {}, connect, 'G:\\Shop', { name: 'Shop', sample: 'enterprise', rename: false }), 'created');
    assert.deepEqual(requests, [['G:\\Shop', 'createSolution', { name: 'Shop', sample: 'enterprise' }]]);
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

test('ツリーに関数の引数と型を宣言順に表示する', async () => {
    const { ツリー名 } = await import('./ui/catalog.js');
    const parameters = [{ name: 'id', type: 'System.Int32' }, { name: 'max', type: 'System.Decimal', isNullable: true }];
    assert.equal(ツリー名({ kind: 'TableFunction', name: '注文', parameters }), '注文(int id, decimal? max)');
    assert.equal(ツリー名({ kind: 'ScalarFunction', name: '合計', parameters: [] }), '合計()');
    assert.equal(ツリー名({ kind: 'View', name: '一覧' }), '一覧');
    assert.equal(ツリー名({ kind: 'ScalarFunction', name: '合計', parameters: [], returnType: 'System.Decimal?' }), '合計(): decimal?');
    assert.equal(ツリー名({ kind: 'TableFunction', name: '注文', parameters: [], returnType: 'global::System.Collections.Generic.IEnumerable<global::Model.Row>' }), '注文(): IEnumerable<Row>');
    assert.equal(ツリー名({ kind: 'Function', name: '登録', parameters: [], returnType: 'System.Int32' }), '登録(): int');
});
test('一覧の手続きは、引数と戻り値の型を表示する', async () => {
    const { ツリー名 } = await import('./ui/catalog.js');
    const parameters = [{ name: 'name', type: 'System.String', isNullable: true }, { name: 'total', type: 'ref System.Int32', isNullable: false }];
    const returnType = 'Seamless.Collections.IUnorderedEnumerable<Model.Row<System.Int32?, System.Byte[]>>';
    assert.equal(ツリー名({ kind: 'StoredProcedure', name: 'Take', parameters, returnType }), 'Take(string? name, ref int total): IUnorderedEnumerable<Row<int?, byte[]>>');
    assert.equal(ツリー名({ kind: 'StoredProcedure', name: 'Run', parameters: [] }), 'Run(): void');
    assert.equal(ツリー名({ kind: 'StoredProcedure', name: '追加' }), '追加(…)');
});

test('取り込みは、空の構成と途中で止まった取り込みにだけ出す', async () => {
    const { 組々, 組の画面 } = await import('./ui/menu.js');
    const 出し入れ = 組々[0];
    const 名 = 状態 => 組の画面(出し入れ, 状態).map(([画面]) => 画面);
    assert.deepEqual(名(null), ['取り込み', '書き出し']);
    assert.deepEqual(名({ emptySchema: true }), ['取り込み', '書き出し']);
    assert.deepEqual(名({ emptySchema: false }), ['書き出し']);
    assert.deepEqual(名({ emptySchema: false, interruptedImport: ['x'] }), ['取り込み', '書き出し']);
});

test('「＋」で選んだ作り方は、10分を過ぎたら使わない', async context => {
    const { chooseFolder, resume } = require('./newSolution');
    const chosen = temporary(context);
    const state = fakeContext({}).globalState;
    const vscode = { workspace: {}, window: { showOpenDialog: async () => [{ fsPath: chosen }] }, commands: { executeCommand: async () => { } } };
    context.mock.timers.enable({ apis: ['Date'], now: 0 });
    await chooseFolder(vscode, state, 'sample');
    vscode.workspace.workspaceFolders = [{ uri: { fsPath: chosen } }];
    context.mock.timers.tick(10 * 60 * 1000 + 1);
    assert.equal(await resume(vscode, state, null, () => assert.fail()), false);
    context.mock.timers.setTime(10 * 60 * 1000);
    let shown = 0;
    assert.equal(await resume(vscode, state, null, () => shown++), true);
    assert.equal(shown, 1);
});

test('「＋」で選んだ作り方は、フォルダーを開き直した後の作成画面へ渡す', async context => {
    const { chooseFolder, resume } = require('./newSolution');
    const chosen = temporary(context);
    let stored;
    const state = { get: () => stored, update: async (key, value) => { stored = value; } };
    const vscode = {
        workspace: {},
        window: { showOpenDialog: async () => [{ fsPath: chosen }] },
        commands: { executeCommand: async () => { } }
    };
    await chooseFolder(vscode, state, 'sample');
    vscode.workspace.workspaceFolders = [{ uri: { fsPath: chosen } }];
    const shown = [];
    assert.equal(await resume(vscode, state, null, (root, next) => shown.push([root, next])), true);
    assert.deepEqual(shown, [[chosen, { view: '作成', args: { 作り方: 'sample' } }]]);
    assert.equal(await resume(vscode, state, null, () => assert.fail()), false);
});

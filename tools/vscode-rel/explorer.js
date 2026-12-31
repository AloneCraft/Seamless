'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { ManagementBridgeClient } = require('./managementBridge');
const { openApp, openSource, refreshApps } = require('./appPanel');
const { chooseFolder, createHere, isEmptyPlace, resume } = require('./newSolution');

const targets = [{ target: 'development', label: '開発用', icon: 'beaker' }, { target: 'production', label: '運用用', icon: 'server-environment' }];
const catalog = () => import('./ui/catalog.js');
const failed = error => ({ label: '読み込めませんでした（押すと読み直します）', description: error.message, tooltip: error.message, icon: 'error', command: { command: 'seamless.refreshExplorer', title: '読み直す' } });

/** ソリューション名.Schema / .Server / .Client / .Migration の4つがそろったフォルダーかを調べる。 */
function isSeamlessSolutionFolder(folderPath) {
    if (!fs.existsSync(folderPath)) {
        return false;
    }
    // DB の名前は4つのプロジェクトの名前で決まる。ソリューション名とは違ってよい。
    const files = fs.readdirSync(folderPath);
    const solutions = files.filter(file => file.endsWith('.slnx'));
    return solutions.length > 0 && files.filter(file => file.endsWith('.Schema')).some(schema => {
        const name = schema.slice(0, -'.Schema'.length);
        return name !== '' && ['Schema', 'Server', 'Client', 'Migration'].every(role => {
            const project = name + '.' + role;
            return fs.existsSync(path.join(folderPath, project, project + '.csproj'));
        }) && solutions.some(file => file.slice(0, -5) === name || fs.readFileSync(path.join(folderPath, file), 'utf8').includes(name + '.Schema.csproj'));
    });
}

/** 開いたフォルダーの1つ下にあるソリューションを返す。親のフォルダーを開いた人が、ここから開き直せる。 */
function findSolutionsBelow(folderPath, isSolution = isSeamlessSolutionFolder) {
    if (!fs.existsSync(folderPath)) {
        return [];
    }
    return fs.readdirSync(folderPath, { withFileTypes: true }).filter(entry => entry.isDirectory())
        .map(entry => path.join(folderPath, entry.name)).filter(child => isSolution(child));
}

/** SeamlessDB エクスプローラー。1つのソリューションの下に、同じ DB の運用用と開発用を分けて出す。 */
class SeamlessDbExplorerProvider {
    constructor(vscode, serverDll, options = {}) {
        this.vscode = vscode;
        this.createClient = options.createClient ?? (root => new ManagementBridgeClient(serverDll, root));
        this.isSolution = options.isSolution ?? isSeamlessSolutionFolder;
        this.findBelow = options.findBelow ?? (root => findSolutionsBelow(root, this.isSolution));
        this.emitter = new vscode.EventEmitter();
        this.onDidChangeTreeData = this.emitter.event;
        this.clients = new Map();
        // DB と C# の違い。場所と対象ごとに、最後に調べた結果を持つ。
        this.changes = new Map();
    }
    getSolutionFolders() {
        return (this.vscode.workspace.workspaceFolders ?? []).filter(folder => folder.uri.scheme === 'file' && this.isSolution(folder.uri.fsPath));
    }
    getClient(solutionRoot) {
        let client = this.clients.get(solutionRoot);
        if (!client) {
            client = this.createClient(solutionRoot);
            this.clients.set(solutionRoot, client);
        }
        return client;
    }
    refresh() {
        this.emitter.fire(undefined);
    }
    getChanges(solutionRoot, target) {
        return this.changes.get(solutionRoot + '|' + target);
    }
    /** 動いている DB と今の C# の違いを調べる。前と変わったときだけ、一覧を描き直す。 */
    async readChanges(solutionRoot, target) {
        const key = solutionRoot + '|' + target;
        let found;
        try {
            found = await this.getClient(solutionRoot).request('sourceChanges', undefined, target);
        } catch (error) {
            // 起動や停止の途中では読めない。前の印を残すと誤解させるので消し、理由は一覧の行に出す。
            found = { files: [], problems: [], objects: [], failure: error.message };
        }
        if (JSON.stringify(found) !== JSON.stringify(this.changes.get(key))) {
            this.changes.set(key, found);
            this.refresh();
        }
    }
    /** 保存したソースのある場所だけ、違いを調べ直す。 */
    async sourceSaved(file) {
        const folder = this.getSolutionFolders().find(({ uri }) => file.startsWith(uri.fsPath + path.sep));
        if (folder) {
            for (const { target } of targets.filter(({ target }) => this.changes.has(folder.uri.fsPath + '|' + target))) {
                await this.readChanges(folder.uri.fsPath, target);
            }
        }
    }
    getTreeItem(element) {
        const states = this.vscode.TreeItemCollapsibleState;
        const item = new this.vscode.TreeItem(element.label, element.children ? (element.open ? states.Expanded : states.Collapsed) : states.None);
        item.description = element.description;
        item.tooltip = element.tooltip;
        item.contextValue = element.contextValue;
        if (element.icon) {
            item.iconPath = new this.vscode.ThemeIcon(element.icon);
        }
        if (element.command) {
            item.command = element.command;
        }
        if (element.change) {
            // 印(A・M・D)と色は、この目印を見て付ける。
            item.resourceUri = this.vscode.Uri.from({ scheme: 'seamlessdb', path: '/' + element.label, query: element.change });
        }
        if (element.view) {
            item.command = { command: 'seamless.open', title: '開く', arguments: [element] };
        }
        return item;
    }
    async getChildren(element) {
        try {
            return await (element ? element.children() : this.getSolutions());
        } catch (error) {
            const guide = (await catalog()).起動し直す案内(element?.target, error.message);
            return [guide ? { label: guide, tooltip: guide + '\n' + error.message, icon: 'info' } : failed(error)];
        }
    }
    getSolutions() {
        const solutions = this.getSolutionFolders();
        if (solutions.length === 0) {
            return this.getStartItems();
        }
        return solutions.map(folder => ({
            solutionRoot: folder.uri.fsPath, label: folder.name || path.basename(folder.uri.fsPath), icon: 'database',
            contextValue: 'seamlessSolution', open: true, children: () => this.getSolutionItems(folder.uri.fsPath)
        }));
    }
    /** ソリューションが開かれていないとき。何もなければ空を返し、package.json の案内とボタンを出す。 */
    getStartItems() {
        const below = (this.vscode.workspace.workspaceFolders ?? []).filter(folder => folder.uri.scheme === 'file')
            .flatMap(folder => this.findBelow(folder.uri.fsPath));
        if (below.length === 0) {
            return [];
        }
        const action = (label, icon, command, ...args) => ({ label, icon, command: { command, title: label, arguments: args } });
        return [
            ...below.map(root => ({ ...action(path.basename(root) + ' を開く', 'folder-opened', 'seamless.openSolutionFolder', root), tooltip: root })),
            action('新しく作る', 'add', 'seamless.newSolution'),
            action('別の場所を開く', 'folder', 'seamless.browseSolution')
        ];
    }
    /** ソリューションの下の一覧。画面の中のメニュー(ui/menu.js)と同じ並びにする。 */
    async getSolutionItems(solutionRoot) {
        const { 主な画面, 組々 } = await import('./ui/menu.js');
        const screen = (view, label, icon) => ({ solutionRoot, label, icon, view });
        let databases;
        try {
            databases = await this.getTargets(solutionRoot);
        } catch (error) {
            databases = [failed(error)];
        }
        return [
            screen('ホーム', 主な画面.ホーム, 'home'),
            ...databases,
            screen('関係', 主な画面.関係, 'references'),
            screen('公開', 主な画面.公開, 'rocket'),
            {
                label: 'くわしい機能', icon: 'tools', children: () => [
                    ...組々.map(組 => ({
                        label: 組.題, icon: 'folder', children: () => Object.entries(組.画面).map(([view, label]) => screen(view, label, 'window'))
                    })),
                    { label: 'System の表 (開発用)', icon: 'gear', children: () => this.getSchemas(solutionRoot, 'development', true) }
                ]
            }
        ];
    }
    async getTargets(solutionRoot) {
        const { 変更の文, 反映の仕方 } = await catalog();
        const { 主な画面 } = await import('./ui/menu.js');
        const status = await this.getClient(solutionRoot).request('applicationStatus');
        // 要求は届いた順に1件ずつ処理される。時間のかかる C# の違い調べは、一覧を読んだ後に頼む。
        const list = status.development?.exists ? this.getSchemas(solutionRoot, 'development') : Promise.resolve();
        const listed = list.catch(() => { });
        return targets.map(({ target, label, icon }) => {
            const info = status[target];
            const node = { solutionRoot, target, label, icon, contextValue: 'seamlessTarget-' + target };
            if (!info?.exists) {
                return { ...node, description: 'まだありません', contextValue: undefined };
            }
            const state = info.running ? '稼働中' : '停止中';
            node.description = info.generation ? `版 ${info.generation}・${state}` : state;
            // 運用用は、止まっている間は開かない。読むだけでもファイルを書き換えることがあるため。
            if (target === 'production' && !info.running) {
                node.tooltip = '運用用は止まっています。読むだけでもファイルが変わることがあるため、止まっている間は中を開きません。「運用へ公開」の画面で起動できます。';
                return node;
            }
            const query = { solutionRoot, target, label: 主な画面.クエリ, icon: 'play', view: 'クエリ', tooltip: label + 'の DB で C# か .rel のクエリを実行します' };
            const change = 変更の文(this.getChanges(solutionRoot, target));
            if (change) {
                node.description += '・' + change;
                node.tooltip = change + '\n' + 反映の仕方[target];
            }
            listed.then(() => this.readChanges(solutionRoot, target));
            const open = target === 'development';
            return { ...node, open, children: async () => [query, ...await this.getSourceItems(solutionRoot, target), ...await (open ? list : this.getSchemas(solutionRoot, target))] };
        });
    }
    /** C# の誤りと、まだ DB にない物。どちらも、押すとソースを開く。 */
    async getSourceItems(solutionRoot, target) {
        const { 物の種類, 追加された物, 変更の印, 反映の仕方 } = await catalog();
        const changes = this.getChanges(solutionRoot, target);
        const open = params => ({ command: 'seamless.openSource', title: 'ソースを開く', arguments: [solutionRoot, params] });
        const items = [];
        if (changes?.failure) {
            items.push({ label: 'C# との違いを調べられませんでした', description: changes.failure, tooltip: changes.failure, icon: 'info' });
        }
        if (changes?.problems.length > 0) {
            items.push({ label: 'C# に誤りがあります', description: String(changes.problems.length), icon: 'error', open: true, tooltip: '直すまで、DB の違いは表示できません。',
                children: () => changes.problems.map(({ file, line, column, message }) => ({ label: message, description: `${file} ${line} 行`, tooltip: `${file}(${line},${column}): ${message}`, icon: 'error', command: open({ file, line, column }) })) });
        }
        const added = changes ? 追加された物(changes) : [];
        if (added.length > 0) {
            items.push({ label: 'まだ DB にない物', description: String(added.length), icon: 'diff-added', open: true, tooltip: 変更の印.Added.文 + '\n' + 反映の仕方[target],
                children: () => added.map(item => ({ label: item.name, icon: 物の種類(item).icon, change: 'Added', tooltip: `${物の種類(item).名} ${item.id}\n${変更の印.Added.文}`, command: { command: 'seamless.openDefinition', title: 'C# の定義を開く', arguments: [{ solutionRoot, target, objectId: item.id }] } })) });
        }
        return items;
    }
    async getSchemas(solutionRoot, target, system = false) {
        const { 全部読む } = await catalog();
        const client = this.getClient(solutionRoot);
        const databases = (await client.request('databases', undefined, target)).items.filter(item => !item.isSystem && item.definitionId);
        if (databases.length !== 1) {
            throw new Error('対象の DB を1つに決められません。');
        }
        const databaseId = databases[0].id;
        const items = (await 全部読む(condition => client.request('schemas', condition, target), { databaseId })).filter(schema => (schema.name === 'System') === system);
        // スキーマが1つだけなら、開いた状態で出すので中身も読んでおく。名前がなければ、段も作らない。
        const only = items.length === 1 ? await this.getObjects(solutionRoot, target, { databaseId, schema: items[0].name }) : null;
        if (only && !items[0].name) {
            return only;
        }
        return items.map(schema => ({
            solutionRoot, target, label: schema.name || '（スキーマなし）', icon: 'symbol-namespace', open: only !== null,
            children: () => only ?? this.getObjects(solutionRoot, target, { databaseId, schema: schema.name })
        }));
    }
    async getObjects(solutionRoot, target, condition) {
        const client = this.getClient(solutionRoot);
        const { 中身を読む, ツリー名, 物の種類, 値だけ, 開く先, 完全名, 変更を引く, 変更の印, 反映の仕方 } = await catalog();
        const 見出し々 = await 中身を読む((method, params) => client.request(method, params, target), condition);
        const stateOf = 変更を引く(this.getChanges(solutionRoot, target));
        const node = { solutionRoot, target };
        const toItem = item => {
            const { 画面, 引数 } = 開く先(item);
            const label = 物の種類(item);
            if (item.kind === 'Function') {
                return { ...node, label: ツリー名(item), icon: label.icon, tooltip: item.引数エラー ?? label.名 + ' ' + ツリー名(item), contextValue: 'seamlessFunction', view: 画面, args: 引数 };
            }
            const change = stateOf(item);
            return {
                ...node, label: ツリー名(item), icon: label.icon, change,
                tooltip: `${label.名} ${完全名(item)}` + (change ? `\n${変更の印[change].文}\n${反映の仕方[target]}` : ''),
                contextValue: item.kind === 'Table' ? 'seamlessTable' : item.schema === 'System' ? 'seamlessSystem' : 'seamlessObject', view: 画面, args: 引数, objectId: item.id, databaseId: condition.databaseId,
                children: 値だけ(item) ? undefined : () => this.getColumns(solutionRoot, target, condition.databaseId, item.id, item.kind, item.schema)
            };
        };
        return 見出し々.map(({ 名, 文, icon, 物々, 開く }) => ({
            label: 名, description: String(物々.length), icon, tooltip: 文, open: 開く, children: () => 物々.map(toItem)
        }));
    }
    /** 表やビューの列。主キーと、ほかの表を指す列には印を付ける。 */
    async getColumns(solutionRoot, target, databaseId, objectId, kind, schema) {
        const { 短い型, 制約々 } = await catalog();
        const details = await this.getClient(solutionRoot).request('objectDetails', { databaseId, objectId }, target);
        const keys = new Set(details.keyMembers.map(({ name }) => name));
        return [...details.columns.map(column => {
            const type = 短い型(column);
            const references = (details.foreignKeys ?? []).filter(({ columns }) => columns.includes(column.clrMemberName ?? column.name));
            return {
                ...kind === 'Table' && schema !== 'System' ? { solutionRoot, target, objectId, column: column.clrMemberName ?? column.name, contextValue: 'seamlessColumn' } : {},
                label: column.displayName ?? column.name, description: type, icon: keys.has(column.name) ? 'key' : references.length > 0 ? 'references' : 'symbol-field',
                tooltip: [`${column.displayName ?? column.name}: ${type}`, keys.has(column.name) && '主キー', ...references.map(({ name, referencedTable }) => `${referencedTable} を参照（${name}）`)].filter(Boolean).join('\n')
            };
        }), ...制約々(details).map(({ 名, 文 }) => ({ label: 名, description: 文, icon: 'shield', tooltip: `${名}: ${文}` }))];
    }
    /** 物の定義(C# か .rel)を開く。 */
    async openDefinition({ solutionRoot, target, objectId, column }, open) {
        await open(solutionRoot, await this.getClient(solutionRoot).request('sourceLocation', { objectId, ...column ? { column } : {} }, target));
    }
    dispose() {
        for (const client of this.clients.values()) {
            client.dispose();
        }
        this.clients.clear();
        this.emitter.dispose();
    }
}

function register(vscode, context, serverDll, open = openApp) {
    const provider = new SeamlessDbExplorerProvider(vscode, serverDll);
    const show = (solutionRoot, request) => open(vscode, context, serverDll, solutionRoot, request, { onChanged: () => provider.refresh() });
    /** 選んだ項目、または開いている唯一のソリューションを返す。 */
    const chooseSolution = async element => {
        if (element?.solutionRoot) {
            return element.solutionRoot;
        }
        const folders = provider.getSolutionFolders();
        const editing = vscode.window.activeTextEditor && vscode.workspace.getWorkspaceFolder(vscode.window.activeTextEditor.document.uri);
        if (folders.length === 1 || folders.includes(editing)) {
            return (folders.length === 1 ? folders[0] : editing).uri.fsPath;
        }
        if (folders.length === 0) {
            vscode.window.showErrorMessage('SeamlessDB のソリューションがあるフォルダーを開いてください。');
            return undefined;
        }
        return (await vscode.window.showQuickPick(folders.map(folder => ({ label: folder.name, description: folder.uri.fsPath })), { placeHolder: '対象のソリューション' }))?.description;
    };
    const command = (id, run) => context.subscriptions.push(vscode.commands.registerCommand(id, run));
    const viewCommand = (id, view, target) => command(id, async element => {
        const root = await chooseSolution(element);
        if (root) {
            show(root, { view, target: element?.target ?? target });
        }
    });
    command('seamless.refreshExplorer', () => {
        provider.refresh();
        refreshApps();
    });
    const showSource = (root, params) => openSource(vscode, root, params);
    const report = run => async (...given) => {
        try {
            await run(...given);
        } catch (error) {
            vscode.window.showErrorMessage(error.message);
        }
    };
    command('seamless.openSource', report(showSource));
    command('seamless.openDefinition', report(element => provider.openDefinition(element, showSource)));
    context.subscriptions.push(vscode.window.registerFileDecorationProvider({
        async provideFileDecoration(uri) {
            if (uri.scheme !== 'seamlessdb') {
                return undefined;
            }
            const { badge, 文, 色 } = (await catalog()).変更の印[uri.query];
            return { badge, tooltip: 文, color: new vscode.ThemeColor(色) };
        }
    }), vscode.workspace.onDidSaveTextDocument(({ fileName }) => {
        if (/\.(cs|rel)$/i.test(fileName)) {
            provider.sourceSaved(fileName);
        }
    }));
    const connect = async (root, use) => {
        const client = new ManagementBridgeClient(serverDll, root);
        try {
            return await use(client);
        } finally {
            client.dispose();
        }
    };
    command('seamless.newSolution', () => {
        const opened = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
        return opened && isEmptyPlace(opened) ? show(opened) : chooseFolder(vscode);
    });
    command('seamless.createHere', async (root, request) => {
        const result = await createHere(vscode, context.globalState, connect, root, request);
        if (result === 'created') {
            await vscode.commands.executeCommand('setContext', 'seamless.hasDatabaseProject', true);
            await vscode.commands.executeCommand('setContext', 'seamless.hasNoDatabaseProject', false);
        }
        return result;
    });
    // 開いた直後に、SeamlessDB のソリューションか空の場所なら画面を出す。閉じた後は出し直さない。
    resume(vscode, context.globalState, connect, show).then(resumed => {
        const root = provider.getSolutionFolders()[0]?.uri.fsPath
            ?? (vscode.workspace.workspaceFolders ?? []).map(folder => folder.uri).find(uri => uri.scheme === 'file' && isEmptyPlace(uri.fsPath))?.fsPath;
        if (!resumed && root) {
            show(root);
        }
    }).catch(error => vscode.window.showErrorMessage(error.message));
    command('seamless.openSolutionFolder', root => vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(root)));
    command('seamless.browseSolution', () => vscode.commands.executeCommand('workbench.action.files.openFolder'));
    command('seamless.open', element => show(element.solutionRoot, element));
    viewCommand('seamless.openApp', '公開');
    viewCommand('seamless.importSchema', '取り込み');
    viewCommand('seamless.exportDatabase', '書き出し');
    viewCommand('seamless.showBackups', 'バックアップ');
    viewCommand('seamless.restoreBackup', '復元');
    viewCommand('seamless.newQuery', 'クエリ');
    command('seamless.runSelectionQuery', async () => {
        const editor = vscode.window.activeTextEditor;
        const code = editor && editor.document.getText(editor.selection.isEmpty ? undefined : editor.selection);
        if (!code?.trim()) {
            vscode.window.showWarningMessage('実行するクエリを選んでください。');
            return;
        }
        const root = await chooseSolution();
        if (root) {
            // エディターからの実行は、必ず開発用を対象にする。
            show(root, { view: 'クエリ', target: 'development', args: { code, relational: editor.document.languageId === 'seamless-rel', ...editor.document.languageId === 'sql' ? { sql: true } : {}, run: true } });
        }
    });
    // Server は、使える間だけ接続用のファイルを置く。その出入りで、起動と停止を一覧へ映す。
    const watcher = vscode.workspace.createFileSystemWatcher('**/{.seamless/test,generations/*/Store}/manager-connection.json');
    let waiting;
    const changed = () => {
        clearTimeout(waiting);
        waiting = setTimeout(() => {
            provider.refresh();
            refreshApps();
        }, 300);
    };
    watcher.onDidCreate(changed);
    watcher.onDidChange(changed);
    watcher.onDidDelete(changed);
    // デバッグを止めた Server は強制終了になり、接続用のファイルが残る。終了そのものでも読み直す。
    context.subscriptions.push(watcher, vscode.debug.onDidTerminateDebugSession(changed), { dispose: () => clearTimeout(waiting) });
    const tree = vscode.window.createTreeView('seamlessDbExplorer', { treeDataProvider: provider });
    context.subscriptions.push(provider, tree);
    const editable = node => ['seamlessTable', 'seamlessObject', 'seamlessColumn'].includes(node?.contextValue);
    if (tree) {
        context.subscriptions.push(tree.onDidChangeSelection(({ selection }) => vscode.commands.executeCommand('setContext', 'seamless.schemaSelected', editable(selection[0]))));
    }
    command('seamless.openSelectedDefinition', report(async () => {
        const node = tree?.selection[0];
        if (editable(node)) await provider.openDefinition(node, showSource);
    }));
    command('seamless.renameSelectedDefinition', report(async element => {
        const node = element?.objectId ? element : tree?.selection[0];
        if (!editable(node)) return;
        await provider.openDefinition(node, showSource);
        await vscode.commands.executeCommand('editor.action.rename');
    }));
    return provider;
}

module.exports = { SeamlessDbExplorerProvider, findSolutionsBelow, isSeamlessSolutionFolder, register };

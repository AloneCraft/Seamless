'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { ManagementBridgeClient } = require('./managementBridge');
const { openApp, refreshApps } = require('./appPanel');
const { chooseFolder, createHere, isEmptyPlace, resume } = require('./newSolution');

const targets = [{ target: 'development', label: '開発用', icon: 'beaker' }, { target: 'production', label: '運用用', icon: 'server-environment' }];
const objectIcons = { Table: 'table', View: 'eye' };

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
        if (element.view) {
            item.command = { command: 'seamless.open', title: '開く', arguments: [element] };
        }
        return item;
    }
    async getChildren(element) {
        try {
            return await (element ? element.children() : this.getSolutions());
        } catch (error) {
            return [{ label: '読み込めませんでした', description: error.message, tooltip: error.message, icon: 'error' }];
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
            databases = [{ label: '読み込めませんでした', description: error.message, tooltip: error.message, icon: 'error' }];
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
        const status = await this.getClient(solutionRoot).request('applicationStatus');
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
                return node;
            }
            const query = { solutionRoot, target, label: 'クエリ', icon: 'play', view: 'クエリ' };
            return { ...node, open: target === 'development', children: async () => [query, ...await this.getSchemas(solutionRoot, target)] };
        });
    }
    async getSchemas(solutionRoot, target, system = false) {
        const client = this.getClient(solutionRoot);
        const databases = (await client.request('databases', undefined, target)).items.filter(item => !item.isSystem && item.definitionId);
        if (databases.length !== 1) {
            throw new Error('対象の DB を1つに決められません。');
        }
        const databaseId = databases[0].id;
        const items = (await client.request('schemas', { databaseId }, target)).items.filter(schema => (schema.name === 'System') === system);
        // 名前のないスキーマ1つだけなら、段を作らずに中身を出す。
        if (items.length === 1 && !items[0].name) {
            return this.getObjects(solutionRoot, target, { databaseId, schema: items[0].name });
        }
        return items.map(schema => ({
            solutionRoot, target, label: schema.name || '（スキーマなし）', icon: 'symbol-namespace', open: items.length === 1,
            children: () => this.getObjects(solutionRoot, target, { databaseId, schema: schema.name })
        }));
    }
    async getObjects(solutionRoot, target, condition) {
        const client = this.getClient(solutionRoot);
        const objects = await client.request('objects', condition, target);
        const functions = await client.request('functions', condition, target);
        const node = { solutionRoot, target };
        return [
            ...objects.items.map(item => {
                const name = item.schema ? item.schema + '.' + item.name : item.name;
                return {
                    ...node, label: item.name, tooltip: name, icon: objectIcons[item.kind] ?? 'symbol-method',
                    contextValue: item.kind === 'Table' ? 'seamlessTable' : 'seamlessObject',
                    view: item.kind === 'Table' ? '表' : '対象', args: { 名: name, id: item.id, 種類: item.kind }
                };
            }),
            // DB の中の関数(origin が 0)は、上の物の一覧にもう出ている。別に登録した関数だけを足す。
            ...functions.items.filter(item => item.target.origin !== 0).map(item => ({
                ...node, label: item.name + '()', icon: 'symbol-method', contextValue: 'seamlessFunction', view: '関数', args: { 名: item.name, target: item.target }
            }))
        ];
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
    command('seamless.refreshExplorer', () => provider.refresh());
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
            show(root, { view: 'クエリ', target: 'development', args: { code, relational: editor.document.languageId === 'seamless-rel', run: true } });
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
    context.subscriptions.push(provider, vscode.window.createTreeView('seamlessDbExplorer', { treeDataProvider: provider }));
    return provider;
}

module.exports = { SeamlessDbExplorerProvider, findSolutionsBelow, isSeamlessSolutionFolder, register };

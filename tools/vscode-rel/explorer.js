'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { ManagementBridgeClient } = require('./managementBridge');
const { AppBridge, listing, openApp, refreshApps, renderHtml, watchSchema } = require('./appPanel');
const { chooseFolder, createHere, isEmptyPlace, resume } = require('./newSolution');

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

const 作り方々 = [
    { label: 'ほかの DB から取り込んで作る', 作り方: 'import' },
    { label: '空で作る', 作り方: 'empty' },
    { label: '見本を作る', 作り方: 'sample' }
];

/** SeamlessDB エクスプローラー。Visual Studio と同じ画面(ui/)の一覧を、左端に出す。 */
class SeamlessDbExplorerView {
    constructor(vscode, context, serverDll, options = {}) {
        this.vscode = vscode;
        this.context = context;
        this.createClient = options.createClient ?? (root => new ManagementBridgeClient(serverDll, root));
        this.isSolution = options.isSolution ?? isSeamlessSolutionFolder;
        this.findBelow = options.findBelow ?? (root => findSolutionsBelow(root, this.isSolution));
        this.show = options.show ?? (() => { });
        this.view = null;
        this.bridge = null;
        this.root = null;
        this.stop = null;
    }
    getSolutionFolders() {
        return (this.vscode.workspace.workspaceFolders ?? []).filter(folder => folder.uri.scheme === 'file' && this.isSolution(folder.uri.fsPath));
    }
    resolveWebviewView(view) {
        const uiUri = this.vscode.Uri.joinPath(this.context.extensionUri, 'ui');
        this.view = view;
        view.webview.options = { enableScripts: true, localResourceRoots: [uiUri] };
        view.webview.onDidReceiveMessage(message => this.receive(message));
        view.onDidDispose(() => {
            this.close();
            this.view = null;
        });
        this.render();
    }
    /** 開いているフォルダーに合わせて、一覧か、作る・開くの案内を出す。 */
    render() {
        if (!this.view) {
            return;
        }
        this.close();
        const uiUri = this.vscode.Uri.joinPath(this.context.extensionUri, 'ui');
        const folders = this.getSolutionFolders().map(folder => folder.uri.fsPath);
        const { webview } = this.view;
        if (folders.length === 0) {
            webview.html = this.startHtml(webview, uiUri);
            return;
        }
        this.root = folders.includes(this.root) ? this.root : folders[0];
        const root = this.root;
        const post = message => webview.postMessage(message);
        this.bridge = new AppBridge(this.vscode, root, post, () => this.createClient(root), () => refreshApps(), undefined, {
            openView: ({ view, args, target }) => this.show(root, { view, args, target }, { preserveFocus: true }),
            solutions: () => ({ folders: this.getSolutionFolders().map(folder => ({ name: folder.name || path.basename(folder.uri.fsPath), root: folder.uri.fsPath })), current: root }),
            selectSolution: ({ root: next }) => {
                this.root = next;
                this.render();
            }
        });
        listing.add(root);
        this.stop = watchSchema(this.vscode, root, this.bridge, post, () => true);
        const html = fs.readFileSync(path.join(uiUri.fsPath, 'index.html'), 'utf8').replace('<body>', '<body class="一覧だけ">');
        // 同じ内容を入れても読み直されないので、毎回変える。
        webview.html = renderHtml(webview, uiUri, html, this.vscode.Uri.joinPath) + `<!-- ${Date.now()} ${Math.random()} -->`;
    }
    /** ソリューションが開かれていないとき。押した操作だけを受け取る。 */
    startHtml(webview, uiUri) {
        const escape = text => String(text).replace(/[&<>"]/g, mark => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[mark]);
        const button = (label, command, root = '') => `<p><button type="button" data-command="${command}" data-root="${escape(root)}" title="${escape(root)}">${escape(label)}</button></p>`;
        const below = (this.vscode.workspace.workspaceFolders ?? []).filter(folder => folder.uri.scheme === 'file')
            .flatMap(folder => this.findBelow(folder.uri.fsPath));
        const link = name => webview.asWebviewUri(this.vscode.Uri.joinPath(uiUri, name));
        return `<!DOCTYPE html><html lang="ja"><head><meta charset="UTF-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource}; script-src ${webview.cspSource};"><link rel="stylesheet" href="${link('app.css')}"></head>`
            + '<body class="一覧だけ"><nav><p>SeamlessDB のソリューションが開かれていません。</p>'
            + below.map(root => button(path.basename(root) + ' を開く', 'openSolutionFolder', root)).join('')
            + button('新しく作る', 'newSolution') + button(below.length ? '別の場所を開く' : 'フォルダーを開く', 'browseSolution')
            + '<p>ソリューション (.slnx) のあるフォルダーを開くと、ここに DB が出ます。</p></nav>'
            + `<script src="${link('start.js')}"></script></body></html>`;
    }
    async receive(message) {
        if (message.type === 'start') {
            if (['newSolution', 'browseSolution', 'openSolutionFolder'].includes(message.command)) {
                await this.vscode.commands.executeCommand('seamless.' + message.command, ...message.root ? [message.root] : []);
            }
            return;
        }
        await this.bridge?.receive(message);
    }
    /** 状態が変わったので、一覧を読み直させる。案内を出している間は、この場所に作られたかもしれないので出し直す。 */
    refresh() {
        if (this.bridge) {
            this.view.webview.postMessage({ type: 'refresh' });
        } else {
            this.render();
        }
    }
    /** 保存したソースが出している場所のものなら、DB との違いを調べ直させる。 */
    sourceSaved(file) {
        if (this.bridge && file.startsWith(this.root + path.sep)) {
            this.view.webview.postMessage({ type: 'sourceChanged' });
        }
    }
    close() {
        this.stop?.();
        this.stop = null;
        if (this.bridge) {
            listing.delete(this.bridge.solutionRoot);
            this.bridge.dispose();
            this.bridge = null;
        }
    }
    dispose() {
        this.close();
    }
}

function register(vscode, context, serverDll, open = openApp) {
    const show = (solutionRoot, request, options) => open(vscode, context, serverDll, solutionRoot, request, { ...options, onChanged: () => provider.refresh() });
    const provider = new SeamlessDbExplorerView(vscode, context, serverDll, { show });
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
    context.subscriptions.push(vscode.workspace.onDidSaveTextDocument(({ fileName }) => {
        if (/\.(cs|rel)$/i.test(fileName)) {
            provider.sourceSaved(fileName);
        }
    }), vscode.workspace.onDidChangeWorkspaceFolders?.(() => provider.render()) ?? { dispose() { } });
    const connect = async (root, use) => {
        const client = new ManagementBridgeClient(serverDll, root);
        try {
            return await use(client);
        } finally {
            client.dispose();
        }
    };
    // 作り方を先に選び、その後で場所を決める。
    command('seamless.newSolution', async () => {
        const 作り方 = (await vscode.window.showQuickPick(作り方々, { title: 'SeamlessDB を作る', placeHolder: '作り方を選んでください' }))?.作り方;
        if (!作り方) {
            return undefined;
        }
        const opened = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
        return opened && isEmptyPlace(opened) ? show(opened, { view: '作成', args: { 作り方 } }) : chooseFolder(vscode, context.globalState, 作り方);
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
    viewCommand('seamless.openApp', '公開');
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
    context.subscriptions.push(provider);
    if (vscode.window.registerWebviewViewProvider) {
        context.subscriptions.push(vscode.window.registerWebviewViewProvider('seamlessDbExplorer', provider, { webviewOptions: { retainContextWhenHidden: true } }));
    }
    return provider;
}

module.exports = { SeamlessDbExplorerView, findSolutionsBelow, isSeamlessSolutionFolder, register };

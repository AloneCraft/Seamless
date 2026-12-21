'use strict';
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { ManagementBridgeClient } = require('./managementBridge');
const { openDataGridPanel } = require('./dataGridPanel');

function isSeamlessSolutionFolder(folderPath, existsSync = fs.existsSync) {
    return existsSync(path.join(folderPath, 'Schema', 'Schema.csproj'))
        || existsSync(path.join(folderPath, 'SeamlessDbApp.Schema', 'SeamlessDbApp.Schema.csproj'))
        || existsSync(path.join(folderPath, 'Server', 'Seamless.Database.targets'))
        || (existsSync(folderPath) && fs.readdirSync(folderPath).some(file => {
            if (!file.endsWith('.slnx') || file === '.slnx') return false;
            const name = file.slice(0, -5);
            return ['Schema', 'Server', 'Client', 'Migration'].every(role => {
                const project = name + '.' + role;
                return existsSync(path.join(folderPath, project, project + '.csproj'));
            });
        }));
}

/**
 * SeamlessDB エクスプローラー（Tree View）。
 * ソリューション必須（D4）・1 ソリューション = 1 DB（D5）・停止時は未起動を明示する。
 */
class SeamlessDbExplorerProvider {
    constructor(vscode, serverDll, options = {}) {
        this.vscode = vscode;
        this.serverDll = serverDll;
        this.existsSync = options.existsSync || fs.existsSync;
        this.createClient = options.createClient || ((dll, root) => new ManagementBridgeClient(dll, root));
        this.emitter = new vscode.EventEmitter();
        this.onDidChangeTreeData = this.emitter.event;
        this.clients = new Map();
    }
    getSolutionFolders() {
        const folders = this.vscode.workspace.workspaceFolders || [];
        return folders
            .filter(folder => folder && folder.uri && folder.uri.scheme === 'file')
            .filter(folder => isSeamlessSolutionFolder(folder.uri.fsPath, this.existsSync));
    }
    getClient(solutionRoot) {
        let client = this.clients.get(solutionRoot);
        if (!client) {
            client = this.createClient(this.serverDll, solutionRoot);
            this.clients.set(solutionRoot, client);
        }
        return client;
    }
    refresh() {
        this.emitter.fire(undefined);
    }
    getTreeItem(element) {
        const item = new this.vscode.TreeItem(element.label, element.collapsibleState);
        if (element.description) {
            item.description = element.description;
        }
        if (element.tooltip) {
            item.tooltip = element.tooltip;
        }
        if (element.contextValue) {
            item.contextValue = element.contextValue;
        }
        return item;
    }
    async getChildren(element) {
        const none = this.vscode.TreeItemCollapsibleState.None;
        const expanded = this.vscode.TreeItemCollapsibleState.Expanded;
        if (!element) {
            const solutions = this.getSolutionFolders();
            if (solutions.length === 0) {
                return [{
                    kind: 'notice',
                    label: 'SeamlessDB ソリューションが開かれていません',
                    description: 'SeamlessDB のソリューションがあるフォルダーを開いてください',
                    collapsibleState: none
                }];
            }
            return solutions.map(folder => ({
                kind: 'solution',
                solutionRoot: folder.uri.fsPath,
                label: folder.name || path.basename(folder.uri.fsPath),
                description: 'ソリューション',
                contextValue: 'seamlessSolution',
                collapsibleState: expanded
            }));
        }
        if (element.kind === 'solution') {
            const client = this.getClient(element.solutionRoot);
            try {
                const status = await client.request('status');
                if (!status || (!status.running && !status.hasStore)) {
                    return [{
                        kind: 'status',
                        label: 'Server 未起動',
                        description: 'F5 で起動するか更新してください',
                        contextValue: 'seamlessServerStopped',
                        collapsibleState: none
                    }];
                }
                const nodes = [{
                    kind: 'status',
                    label: status.running
                        ? `Server 稼働中 (PID ${status.processId})`
                        : 'Server 停止中（一時読取）',
                    contextValue: status.running ? 'seamlessServerRunning' : 'seamlessServerStoppedWithStore',
                    collapsibleState: none
                }];
                const databases = await client.request('databases');
                const items = Array.isArray(databases) ? databases : (databases && Array.isArray(databases.items) ? databases.items : []);
                for (const db of items) {
                    nodes.push({
                        kind: 'database',
                        solutionRoot: element.solutionRoot,
                        databaseId: db.id || db.name,
                        definitionId: db.definitionId || '',
                        isSystem: !!db.isSystem,
                        label: db.name || db.database || db.id || 'Database',
                        description: db.isSystem ? 'system' : '',
                        contextValue: db.isSystem ? 'seamlessSystemDatabase' : 'seamlessDatabase',
                        collapsibleState: this.vscode.TreeItemCollapsibleState.Collapsed
                    });
                }
                return nodes;
            } catch (error) {
                return [{
                    kind: 'error',
                    label: '接続エラー',
                    description: error && error.message ? error.message : String(error),
                    collapsibleState: none
                }];
            }
        }
        if (element.kind === 'database') {
            const client = this.getClient(element.solutionRoot);
            try {
                const page = await client.request('schemas', { databaseId: element.databaseId });
                const items = Array.isArray(page) ? page : (page && Array.isArray(page.items) ? page.items : []);
                if (items.length === 0) {
                    return [{
                        kind: 'notice',
                        label: 'スキーマはありません',
                        collapsibleState: none
                    }];
                }
                return items.map(schema => {
                    const name = schema.name ?? schema.schema ?? String(schema);
                    return {
                        kind: 'schema',
                        solutionRoot: element.solutionRoot,
                        databaseId: element.databaseId,
                        databaseName: element.label,
                        schemaName: name,
                        label: name || '(default)',
                        contextValue: 'seamlessSchema',
                        collapsibleState: this.vscode.TreeItemCollapsibleState.Collapsed
                    };
                });
            } catch (error) {
                return [{
                    kind: 'error',
                    label: 'スキーマ取得エラー',
                    description: error && error.message ? error.message : String(error),
                    collapsibleState: none
                }];
            }
        }
        if (element.kind === 'schema') {
            const client = this.getClient(element.solutionRoot);
            try {
                const request = { databaseId: element.databaseId, schema: element.schemaName };
                const [objectPage, functionPage] = await Promise.all([
                    client.request('objects', request),
                    client.request('functions', request)
                ]);
                const objects = Array.isArray(objectPage) ? objectPage : (objectPage && Array.isArray(objectPage.items) ? objectPage.items : []);
                const functions = Array.isArray(functionPage) ? functionPage : (functionPage && Array.isArray(functionPage.items) ? functionPage.items : []);
                const nodes = [];
                for (const obj of objects) {
                    nodes.push({
                        kind: 'object',
                        solutionRoot: element.solutionRoot,
                        databaseId: element.databaseId,
                        databaseName: element.databaseName,
                        schemaName: element.schemaName,
                        objectId: obj.id || obj.name,
                        label: obj.name || obj.id || 'Object',
                        description: obj.kind || '',
                        contextValue: 'seamlessObject',
                        collapsibleState: none
                    });
                }
                for (const fn of functions) {
                    nodes.push({
                        kind: 'function',
                        solutionRoot: element.solutionRoot,
                        databaseId: element.databaseId,
                        schemaName: element.schemaName,
                        functionId: fn.id || fn.name,
                        label: fn.name || fn.id || 'Function',
                        description: 'Function',
                        contextValue: 'seamlessFunction',
                        collapsibleState: none
                    });
                }
                if (nodes.length === 0) {
                    return [{
                        kind: 'notice',
                        label: 'オブジェクトはありません',
                        collapsibleState: none
                    }];
                }
                return nodes;
            } catch (error) {
                return [{
                    kind: 'error',
                    label: 'オブジェクト取得エラー',
                    description: error && error.message ? error.message : String(error),
                    collapsibleState: none
                }];
            }
        }
        return [];
    }
    dispose() {
        for (const client of this.clients.values()) {
            client.dispose();
        }
        this.clients.clear();
        this.emitter.dispose();
    }
}

function register(vscode, context, serverDll) {
    const provider = new SeamlessDbExplorerProvider(vscode, serverDll);
    const view = vscode.window.createTreeView('seamlessDbExplorer', { treeDataProvider: provider });
    const output = vscode.window.createOutputChannel('SeamlessDB');
    const refresh = vscode.commands.registerCommand('seamless.refreshExplorer', () => provider.refresh());
    const importSchema = vscode.commands.registerCommand('seamless.importSchema', async element => {
        const folders = provider.getSolutionFolders();
        const root = element?.solutionRoot || (folders.length === 1 && folders[0].uri.fsPath);
        if (!folders.some(folder => folder.uri.fsPath === root)) {
            return vscode.window.showErrorMessage('対象のソリューションを開き、エクスプローラーから選んでください。');
        }
        const connectionString = await vscode.window.showInputBox({
            prompt: 'SQL Server 接続文字列（パスワードを含めないでください）', password: true
        });
        if (!connectionString) return;
        const connection = { provider: 'SqlServer', connectionString };
        const password = await vscode.window.showInputBox({ prompt: 'SQL 認証のパスワード（Windows 認証は空欄）', password: true });
        if (password === undefined) return;
        if (password) connection.password = password;
        const client = new ManagementBridgeClient(serverDll, root);
        try {
            const info = await client.request('externalConnect', connection);
            const sourceDatabase = await vscode.window.showQuickPick(info.databases, { placeHolder: '取込元の DB' });
            if (!sourceDatabase) return;
            const params = { connection, sourceDatabase };
            const preview = await vscode.window.withProgress({
                location: vscode.ProgressLocation.Notification, title: 'テーブルとビューを確認中', cancellable: true
            }, (_, token) => {
                const cancel = token.onCancellationRequested(() => client.dispose());
                return client.request('previewSchema', params).finally(() => cancel.dispose());
            });
            output.clear();
            output.appendLine(JSON.stringify({ tables: preview.tables, views: preview.views, routines: preview.routines, issues: preview.issues }, null, 2));
            output.show(true);
            const action = await vscode.window.showWarningMessage(
                sourceDatabase + ' → ' + preview.targetDatabase + '（表 ' + preview.tables.length + ' 件、互換性の注意 ' + preview.issues.length + ' 件）。出力の下見を確認してください。',
                '定義と行データ', '定義のみ', '中止');
            if (action !== '定義のみ' && action !== '定義と行データ') return;
            const includeRows = action === '定義と行データ';
            await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: action + 'を取込中' },
                () => client.request('importSchema', { ...params, previewToken: preview.token, includeRows }));
            vscode.window.showInformationMessage(action + 'を取り込みました。ソリューションを再ビルドしてください。');
            provider.refresh();
        } catch (error) {
            if (!client.disposed) vscode.window.showErrorMessage('定義取込に失敗しました。空の構成と接続先を確認してください。');
        } finally { client.dispose(); }
    });
    context.subscriptions.push(importSchema);
    context.subscriptions.push(vscode.commands.registerCommand('seamless.restoreBackup', async element => {
        const folders = provider.getSolutionFolders();
        const root = element?.solutionRoot || (folders.length === 1 && folders[0].uri.fsPath);
        if (!folders.some(folder => folder.uri.fsPath === root)) {
            return vscode.window.showErrorMessage('対象のソリューションを選択してください。');
        }
        const client = provider.getClient(root);
        try {
            const pending = await client.request('pendingRestores');
            let info;
            if (pending.length) {
                const item = await vscode.window.showQuickPick([{ label: '別のバックアップから復元' },
                    ...pending.map(entry => ({ label: entry.database + ' ' + entry.savedAt, description: entry.id, entry }))]);
                if (!item) return;
                info = item.entry;
            }
            if (!info) {
                const folder = await vscode.window.showOpenDialog({ title: '署名付きバックアップのフォルダー', canSelectFolders: true, canSelectFiles: false });
                if (!folder?.length) return;
                const key = await vscode.window.showOpenDialog({ title: '信頼できる復旧用の確認ファイルを選択' });
                if (!key?.length) return;
                info = await vscode.window.withProgress({ title: '署名検証・復元準備中', location: vscode.ProgressLocation.Notification },
                    () => client.request('prepareRestore', { backup: folder[0].fsPath, trustedKey: key[0].fsPath }));
            }
            const choice = await vscode.window.showWarningMessage(
                info.database + ' を ' + info.savedAt + ' の状態に切り替えますか？',
                { modal: true, detail: '切替には Server の停止が必要です。保存時点より後の変更は旧世代に残ります。閉じると切替待ちになります。' },
                '切り替える', '確認用に保存');
            if (!choice) return;
            const result = choice === '切り替える'
                ? await client.request('switchRestore', { id: info.id, confirmed: true })
                : await client.request('reviewRestore', { id: info.id });
            vscode.window.showInformationMessage('復元先 ' + result.folder);
            provider.refresh();
        } catch (error) {
            vscode.window.showErrorMessage('復元処理を確認してください。' + error.message);
        }
    }));
    const openGrid = vscode.commands.registerCommand('seamless.openTableGrid', element => {
        if (!element || !element.solutionRoot || !element.databaseName || !element.label) {
            return;
        }
        const table = element.schemaName ? `${element.schemaName}.${element.label}` : element.label;
        openDataGridPanel(vscode, serverDll, {
            solutionRoot: element.solutionRoot,
            database: element.databaseName,
            table
        });
    });
    const showBackups = vscode.commands.registerCommand('seamless.showBackups', async element => {
        if (!element || !element.solutionRoot) {
            return;
        }
        if (element.isSystem || !element.definitionId) {
            vscode.window.showWarningMessage('システム DB はバックアップ対象外です。');
            return;
        }
        try {
            const result = await provider.getClient(element.solutionRoot).request('backups', { id: element.definitionId });
            output.appendLine(`[バックアップ一覧] ${element.label}`);
            output.appendLine(JSON.stringify(result, null, 2));
            output.show(true);
        } catch (error) {
            vscode.window.showErrorMessage(`バックアップ一覧の取得に失敗しました: ${error && error.message ? error.message : String(error)}`);
        }
    });
    context.subscriptions.push(vscode.commands.registerCommand('seamless.saveRecoveryKey', async element => {
        const folders = provider.getSolutionFolders();
        const root = element?.solutionRoot || (folders.length === 1 && folders[0].uri.fsPath);
        if (!folders.some(folder => folder.uri.fsPath === root)) {
            return vscode.window.showErrorMessage('対象のソリューションを開き、DB を選択してください。');
        }
        const destination = await vscode.window.showSaveDialog({
            title: 'バックアップとは別の信頼できる場所に保存（新規ファイルのみ）',
            filters: { '復旧用の確認ファイル': ['pub'] }
        });
        if (!destination) return;
        if (destination.scheme !== 'file') return vscode.window.showErrorMessage('ローカルファイルを選択してください。');
        try {
            const key = await provider.getClient(root).request('backupRecoveryKey');
            await fs.promises.writeFile(destination.fsPath, Buffer.from(key, 'base64'), { flag: 'wx' });
            vscode.window.showInformationMessage('復旧用の確認ファイルを保存しました。');
        } catch (error) {
            vscode.window.showErrorMessage('確認ファイルを保存できませんでした。' + error.message);
        }
    }));
    const createBackup = vscode.commands.registerCommand('seamless.createBackup', async element => {
        if (!element || !element.solutionRoot) {
            return;
        }
        if (element.isSystem || !element.definitionId) {
            vscode.window.showWarningMessage('システム DB はバックアップ対象外です。');
            return;
        }
        try {
            const result = await provider.getClient(element.solutionRoot).request('createBackup', {
                definitionId: element.definitionId,
                operationId: crypto.randomUUID()
            });
            vscode.window.showInformationMessage(`バックアップ要求を受け付けました: ${element.label}`);
            output.appendLine(`[バックアップ作成] ${element.label}`);
            output.appendLine(JSON.stringify(result, null, 2));
            output.show(true);
        } catch (error) {
            vscode.window.showErrorMessage(`バックアップ作成に失敗しました: ${error && error.message ? error.message : String(error)}`);
        }
    });
    const runSelectionQuery = vscode.commands.registerCommand('seamless.runSelectionQuery', async () => {
        const editor = vscode.window.activeTextEditor;
        if (!editor) {
            vscode.window.showWarningMessage('実行するクエリを含むエディターを開いてください。');
            return;
        }
        const solutions = provider.getSolutionFolders();
        if (solutions.length === 0) {
            vscode.window.showErrorMessage('DB操作には対象の開発ソリューションを開く必要があります。');
            return;
        }
        const solution = solutions.length === 1 ? solutions[0] : vscode.workspace.getWorkspaceFolder(editor.document.uri);
        if (!solutions.includes(solution)) return vscode.window.showErrorMessage('対象のソリューション内のファイルを開いてください。');
        const solutionRoot = solution.uri.fsPath;
        const code = editor.selection && !editor.selection.isEmpty
            ? editor.document.getText(editor.selection)
            : editor.document.getText();
        if (!code || !code.trim()) {
            vscode.window.showWarningMessage('実行するクエリが空です。');
            return;
        }
        const client = provider.getClient(solutionRoot);
        try {
            const databases = await client.request('databases');
            const items = Array.isArray(databases) ? databases : (databases && Array.isArray(databases.items) ? databases.items : []);
            const targets = items.filter(item => !item.isSystem && item.definitionId);
            if (targets.length !== 1) {
                vscode.window.showErrorMessage('対象のデータベースを一つに特定できません。');
                return;
            }
            const db = targets[0];
            const result = await client.request('executeAdHocQuery', {
                database: db.name || db.id,
                expectedVersion: db.version || 0,
                code,
                isRelational: editor.document.languageId === 'seamless-rel'
            });
            output.appendLine(`[クエリ実行] ${db.name || db.id} (${editor.document.languageId})`);
            output.appendLine(JSON.stringify(result, null, 2));
            output.show(true);
        } catch (error) {
            vscode.window.showErrorMessage(`クエリ実行に失敗しました: ${error && error.message ? error.message : String(error)}`);
        }
    });
    const previewExport = vscode.commands.registerCommand('seamless.previewExport', async element => {
        if (!element || !element.solutionRoot || !element.databaseId) {
            return;
        }
        if (element.isSystem || !element.definitionId) {
            vscode.window.showWarningMessage('システム DB はエクスポート対象外です。');
            return;
        }
        try {
            const definition = await provider.getClient(element.solutionRoot).request('definition', { id: element.definitionId });
            const preview = await provider.getClient(element.solutionRoot).request('previewExport', {
                database: element.label,
                definitionId: element.definitionId,
                version: definition.version,
                artifactHash: definition.artifactHash,
                includeRows: true
            });
            output.appendLine(`[エクスポート下見] ${element.label}`);
            output.appendLine(JSON.stringify(preview, null, 2));
            output.show(true);
        } catch (error) {
            vscode.window.showErrorMessage(`エクスポート下見に失敗しました: ${error && error.message ? error.message : String(error)}`);
        }
    });
    context.subscriptions.push(view, output, refresh, openGrid, showBackups, createBackup, previewExport, runSelectionQuery, provider);
    return provider;
}

module.exports = { SeamlessDbExplorerProvider, isSeamlessSolutionFolder, register };

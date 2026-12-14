'use strict';
const fs = require('node:fs');
const path = require('node:path');
const command = 'seamless.selectBuildProfile';
const marker = 'Server/Seamless.Database.targets';
function register(vscode, context) {
    const { workspace, window, commands } = vscode;
    const properties = context.extension.packageJSON.contributes.configuration.properties;
    const status = window.createStatusBarItem(command, vscode.StatusBarAlignment.Left, 30);
    status.name = 'Seamless ビルド構成';
    status.command = command;
    function selectedFolder() {
        const folders = (workspace.workspaceFolders || []).filter(folder =>
            folder.uri.scheme === 'file' && fs.existsSync(path.join(folder.uri.fsPath, marker)));
        if (folders.length === 1) { return folders[0]; }
        const editor = window.activeTextEditor;
        const current = editor && workspace.getWorkspaceFolder(editor.document.uri);
        return folders.find(folder => folder.uri.fsPath === current?.uri.fsPath);
    }
    function refresh() {
        const folder = selectedFolder();
        void commands.executeCommand('setContext', 'seamless.hasDatabaseProject', Boolean(folder));
        if (!folder) { status.hide(); return; }
        const settings = workspace.getConfiguration('seamless', folder.uri);
        status.text = '$(tools) ' + settings.get('buildConfiguration') + '  C# ' + settings.get('compilerOptimization');
        status.tooltip = folder.name + ' の Server と Client の共通ビルド設定を変更';
        status.show();
    }
    async function choose(key, title, settings) {
        const values = properties['seamless.' + key];
        const items = values.enum.map((label, index) => ({
            label,
            description: label === settings.get(key) ? '選択中' : undefined,
            detail: values.enumDescriptions?.[index]
        }));
        return (await window.showQuickPick(items, { title, ignoreFocusOut: true }))?.label;
    }
    let selecting = false;
    async function select() {
        const folder = selectedFolder();
        if (!folder || selecting) { return; }
        selecting = true;
        try {
            const settings = workspace.getConfiguration('seamless', folder.uri);
            const build = await choose('buildConfiguration', 'DB のビルド構成 (1/2)', settings);
            if (!build) { return; }
            const compiler = await choose('compilerOptimization', 'C# コンパイラの最適化 (2/2)', settings);
            if (!compiler || !fs.existsSync(path.join(folder.uri.fsPath, marker))) { return; }
            const target = workspace.workspaceFolders.length > 1 ? vscode.ConfigurationTarget.WorkspaceFolder : vscode.ConfigurationTarget.Workspace;
            await settings.update('buildConfiguration', build, target);
            await settings.update('compilerOptimization', compiler, target);
        } finally {
            selecting = false;
            refresh();
        }
    }
    const watcher = workspace.createFileSystemWatcher('**/' + marker);
    context.subscriptions.push(status, watcher, watcher.onDidCreate(refresh), watcher.onDidDelete(refresh),
        commands.registerCommand(command, select), window.onDidChangeActiveTextEditor(refresh),
        workspace.onDidChangeWorkspaceFolders(refresh), workspace.onDidChangeConfiguration(event => {
            if (event.affectsConfiguration('seamless') && !selecting) { refresh(); }
        }));
    refresh();
}
module.exports = { register };

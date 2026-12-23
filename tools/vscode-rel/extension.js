'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vscode = require('vscode');
const { LanguageClient } = require('vscode-languageclient/node');
const { checkLocalWorkspace } = require('./localGuard');
let client;
async function activate(context) {
    const local = checkLocalWorkspace(vscode);
    if (!local.allowed) {
        await vscode.commands.executeCommand('setContext', 'seamless.isRemoteWorkspace', true);
        vscode.window.showWarningMessage(local.reason);
        return;
    }
    await vscode.commands.executeCommand('setContext', 'seamless.isRemoteWorkspace', false);
    const dll = fs.readFileSync(context.asAbsolutePath('server-path.txt'), 'utf8').trim();
    if (!path.isAbsolute(dll) || !fs.existsSync(dll)) {
        throw new Error('Seamless の言語サーバーが見つかりません。拡張機能を再インストールしてください。');
    }
    require('./attach').register(vscode, context, dll);
    const explorer = require('./explorer').register(vscode, context, dll);
    const showQueryMenu = () => vscode.commands.executeCommand('setContext', 'seamless.hasDatabaseProject', explorer.getSolutionFolders().length > 0);
    context.subscriptions.push(vscode.workspace.onDidChangeWorkspaceFolders(showQueryMenu));
    await showQueryMenu();
    const watcher = vscode.workspace.createFileSystemWatcher('**/*.cs');
    context.subscriptions.push(watcher);
    client = new LanguageClient('seamless-rel', 'Seamless REL', {
        command: 'dotnet',
        args: [dll, 'rel-language-server'],
        // 既定の標準入出力を使う。transport を指定すると起動引数に --stdio も追加される。
        options: { cwd: path.dirname(dll) }
    }, {
        documentSelector: [{ language: 'seamless-rel', scheme: 'file' }],
        synchronize: { fileEvents: watcher }
    });
    await client.start();
}
async function deactivate() {
    if (client) {
        await client.stop();
    }
}
module.exports = { activate, deactivate };

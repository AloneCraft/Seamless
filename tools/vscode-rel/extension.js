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
    const installed = path.isAbsolute(dll) && fs.existsSync(dll);
    if (!installed) {
        // 作る・開くのボタンは使えるように、画面の登録は続ける。
        vscode.window.showErrorMessage('Seamless の言語サーバーが見つかりません。Install-SeamlessDB.ps1 で拡張を入れ直してください。');
    } else {
        require('./attach').register(vscode, context, dll);
    }
    const explorer = require('./explorer').register(vscode, context, dll);
    // 「開かれていません」の案内は、無いと分かってから出す。調べ終わる前に出すと、開いていても一瞬見えてしまう。
    const showQueryMenu = async () => {
        const found = explorer.getSolutionFolders().length > 0;
        await vscode.commands.executeCommand('setContext', 'seamless.hasDatabaseProject', found);
        await vscode.commands.executeCommand('setContext', 'seamless.hasNoDatabaseProject', !found);
    };
    context.subscriptions.push(vscode.workspace.onDidChangeWorkspaceFolders(showQueryMenu));
    await showQueryMenu();
    if (!installed) {
        return;
    }
    const watcher = vscode.workspace.createFileSystemWatcher('**/*.{cs,rel}');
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

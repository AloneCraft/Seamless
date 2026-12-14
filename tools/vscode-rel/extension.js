'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vscode = require('vscode');
const { LanguageClient, TransportKind } = require('vscode-languageclient/node');
let client;
async function activate(context) {
    require('./profile').register(vscode, context);
    const dll = fs.readFileSync(context.asAbsolutePath('server-path.txt'), 'utf8').trim();
    if (!path.isAbsolute(dll) || !fs.existsSync(dll)) {
        throw new Error('Seamless の言語サーバーが見つかりません。拡張機能を再インストールしてください。');
    }
    const watcher = vscode.workspace.createFileSystemWatcher('**/*.cs');
    context.subscriptions.push(watcher);
    client = new LanguageClient('seamless-rel', 'Seamless REL', {
        command: 'dotnet',
        args: [dll, 'rel-language-server'],
        options: { cwd: path.dirname(dll) },
        transport: TransportKind.stdio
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

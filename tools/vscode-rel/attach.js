'use strict';
const path = require('node:path');
const execFile = require('node:util').promisify(require('node:child_process').execFile);
const { isSeamlessSolutionFolder } = require('./explorer');

async function inspect(dll, root) {
    const result = await execFile('dotnet', [dll, 'development-attach', '--solution', root], { cwd: path.dirname(dll), windowsHide: true, timeout: 20000 });
    return JSON.parse(result.stdout);
}

function describe(target) {
    if (target.development) {
        return '開発用 ' + target.database;
    }
    return '運用用 ' + target.database + ' 版 ' + target.version;
}

function register(vscode, context, dll, resolve = inspect) {
    const { commands, workspace, window } = vscode;
    const command = commands.registerCommand('seamless.attachServer', async () => {
        const folders = (workspace.workspaceFolders || []).filter(folder => folder.uri.scheme === 'file' && isSeamlessSolutionFolder(folder.uri.fsPath));
        let folder = folders[0];
        if (folders.length !== 1) {
            folder = await window.showWorkspaceFolderPick({ placeHolder: 'Server のソリューションを選択' });
        }
        if (!folder) {
            return;
        }
        const read = () => resolve(dll, folder.uri.fsPath);
        try {
            const targets = await read();
            if (targets.some(target => !Number.isSafeInteger(target.processId) || target.processId <= 0 || !target.instanceId || !target.bundleHash)) {
                throw new Error('Server の識別情報が不足しています。');
            }
            let target = targets[0];
            if (targets.length > 1) {
                const picked = await window.showQuickPick(targets.map(item => ({ label: describe(item), description: 'PID ' + item.processId, item })),
                    { placeHolder: 'デバッガーを接続する Server を選択' });
                target = picked?.item;
            }
            if (!target) {
                return;
            }
            const confirm = 'アタッチ';
            const answer = await window.showWarningMessage(describe(target) + ' (PID ' + target.processId + ') にアタッチしますか？',
                { modal: true, detail: 'ブレークポイントで停止すると、この Server を使う他の処理も停止します。\nBundleHash ' + target.bundleHash }, confirm);
            if (answer !== confirm) {
                return;
            }
            if (!(await read()).some(item => JSON.stringify(item) === JSON.stringify(target))) {
                throw new Error('確認中に Server または DB の版が変わりました。もう一度確認してください。');
            }
            return String(target.processId);
        } catch (error) {
            await window.showErrorMessage(error.stderr?.trim() || error.message);
            return undefined;
        }
    });
    context.subscriptions.push(command);
}
module.exports = { register };

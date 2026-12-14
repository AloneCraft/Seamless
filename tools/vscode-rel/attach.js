'use strict';
const fs = require('node:fs');
const path = require('node:path');
const execFile = require('node:util').promisify(require('node:child_process').execFile);

async function inspect(dll, root, storage) {
    const args = [dll, 'development-attach', '--solution', root];
    if (storage) { args.push('--root', storage); }
    const result = await execFile('dotnet', args, { cwd: path.dirname(dll), windowsHide: true, timeout: 20000 });
    return JSON.parse(result.stdout);
}

function register(vscode, context, dll, resolve = inspect) {
    const { commands, workspace, window } = vscode;
    const command = commands.registerCommand('seamless.attachServer', async () => {
        const folders = (workspace.workspaceFolders || []).filter(folder => folder.uri.scheme === 'file'
            && fs.existsSync(path.join(folder.uri.fsPath, 'Server', 'Seamless.Database.targets')));
        const folder = folders.length === 1 ? folders[0] : await window.showWorkspaceFolderPick({ placeHolder: 'Server のソリューションを選択' });
        if (!folder) { return; }
        const storage = workspace.getConfiguration('seamless', folder.uri).get('attachServerRoot', '').trim();
        const read = () => resolve(dll, folder.uri.fsPath, storage);
        try {
            const target = await read();
            if (!Number.isSafeInteger(target.processId) || target.processId <= 0 || !target.instanceId || !target.bundleHash) {
                throw new Error('Server の識別情報が不足しています。');
            }
            const detail = [
                (target.isTest ? 'テスト' : '共有 Server') + ' · ' + target.database + ' v' + target.version,
                target.configuration, target.moduleVersionId && 'MVID ' + target.moduleVersionId,
                'BundleHash ' + target.bundleHash,
                (target.matchesFiles === false || target.matchesOutput === false) && '保存済みのファイルや出力と実行中の版に差があります。',
                'ブレークポイントで停止すると、この Server を共有する他の処理も停止します。'
            ].filter(Boolean).join('\n');
            const confirm = 'アタッチ';
            const answer = await window.showWarningMessage('Server (PID ' + target.processId + ') にアタッチしますか？',
                { modal: true, detail }, confirm);
            if (answer !== confirm) { return; }
            if (JSON.stringify(await read()) !== JSON.stringify(target)) {
                throw new Error('確認中に Server または DB の世代が変わりました。もう一度確認してください。');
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

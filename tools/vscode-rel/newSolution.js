'use strict';
// SeamlessDB の新しいソリューションを作って開く。中身はテンプレート(dotnet new seamlessdb)が作る。
const { execFile } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const kinds = [
    { label: '見本つき', description: '商品の表と操作の例が入っています。まず試すときはこちら', args: [] },
    { label: '空 (SQL Server から取り込む)', description: '表を入れずに作ります。今ある DB を取り込むときはこちら', args: ['--empty'] }
];

function runDotnet(args) {
    return new Promise((resolve, reject) => execFile('dotnet', args, { windowsHide: true, encoding: 'utf8' }, (error, stdout, stderr) =>
        error ? reject(new Error((stderr || stdout || error.message).trim())) : resolve(stdout)));
}

/** ソリューション名に使えない理由を返す。使えるときは undefined。 */
function checkName(name) {
    return /^[\p{L}_][\p{L}\p{N}_.\-]*$/u.test(name) && !name.endsWith('.') ? undefined : '文字か _ で始め、文字・数字・_ . - だけを使ってください。';
}

async function createSolution(vscode, run = runDotnet) {
    const kind = await vscode.window.showQuickPick(kinds, { title: 'SeamlessDB: 新しいソリューション', placeHolder: '中身を選んでください' });
    if (!kind) {
        return;
    }
    const name = await vscode.window.showInputBox({ title: 'ソリューション名', value: kind.args.length ? 'Import' : 'Shop', validateInput: checkName });
    if (!name) {
        return;
    }
    const chosen = await vscode.window.showOpenDialog({ title: '作る場所', openLabel: 'この中に作る', canSelectFolders: true, canSelectFiles: false, canSelectMany: false });
    if (!chosen?.length) {
        return;
    }
    const target = path.join(chosen[0].fsPath, name);
    if (fs.existsSync(target) && fs.readdirSync(target).length) {
        vscode.window.showErrorMessage(`同じ名前のフォルダーに中身があります。別の名前か場所を選んでください: ${target}`);
        return;
    }
    try {
        await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `${name} を作っています` },
            () => run(['new', 'seamlessdb', '-n', name, '-o', target, ...kind.args]));
    } catch (error) {
        vscode.window.showErrorMessage(`作れませんでした。SeamlessDB のテンプレートが入っているか確認してください。${error.message}`);
        return;
    }
    // 開いているフォルダーがあるときは、作業を閉じないように別の窓で開く。
    await vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(target), { forceNewWindow: !!vscode.workspace.workspaceFolders?.length });
}

module.exports = { createSolution, checkName };

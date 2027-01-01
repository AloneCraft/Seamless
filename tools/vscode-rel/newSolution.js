'use strict';
// 開いている場所に SeamlessDB を作る。中身は Server がテンプレート(dotnet new seamlessdb)から作る。ここは場所の選択と、名前の変更を受け持つ。
const fs = require('node:fs');
const path = require('node:path');

const pendingKey = 'seamless.pending';
const samePath = (left, right) => path.relative(left, right) === '';

function hasProject(folder, depth = 2) {
    return fs.readdirSync(folder, { withFileTypes: true }).some(entry => entry.isDirectory()
        ? depth > 0 && !entry.name.startsWith('.') && entry.name !== 'node_modules' && hasProject(path.join(folder, entry.name), depth - 1)
        : /\.\w*proj$/i.test(entry.name));
}

/** SeamlessDB を作れる空の場所か。プロジェクトの無いソリューションか、空のフォルダー。 */
function isEmptyPlace(folder) {
    if (!fs.existsSync(folder)) {
        return false;
    }
    const names = fs.readdirSync(folder);
    const solutions = names.filter(name => name.endsWith('.slnx'));
    if (solutions.length > 1 || names.some(name => name.endsWith('.sln')) || hasProject(folder)) {
        return false;
    }
    return solutions.length === 1
        ? !/<Project\s/.test(fs.readFileSync(path.join(folder, solutions[0]), 'utf8'))
        : names.every(name => name.startsWith('.'));
}

/** フォルダーと .slnx を同じ名前に変え、新しい場所を返す。 */
function renameSolution(from, to) {
    const name = path.basename(to);
    if (!samePath(from, to) && fs.existsSync(to)) {
        throw new Error('同じ名前のフォルダーがあります: ' + to);
    }
    if (from !== to) {
        fs.renameSync(from, to);
    }
    const solutions = fs.readdirSync(to).filter(file => file.endsWith('.slnx'));
    if (solutions.length === 1 && solutions[0] !== name + '.slnx') {
        const old = solutions[0].slice(0, -5);
        for (const extension of ['.slnx', '.slnLaunch']) {
            const file = path.join(to, old + extension);
            if (fs.existsSync(file)) {
                fs.renameSync(file, path.join(to, name + extension));
            }
        }
    }
    return to;
}

/** 別の場所に作るとき。場所を選んで開くと、開いた窓で、選んだ作り方の画面が出る。 */
async function chooseFolder(vscode, state, 作り方) {
    const chosen = await vscode.window.showOpenDialog({
        title: '空のフォルダーを選びます。この中に直接ファイルができます（プロジェクトの無いソリューションも選べます）', openLabel: 'このフォルダーの中に作る',
        canSelectFolders: true, canSelectFiles: false, canSelectMany: false
    });
    if (chosen?.length) {
        await state.update(pendingKey, { step: 'choose', root: chosen[0].fsPath, 作り方, at: Date.now() });
        // 開いているフォルダーがあるときは、作業を閉じないように別の窓で開く。
        await vscode.commands.executeCommand('vscode.openFolder', chosen[0], { forceNewWindow: !!vscode.workspace.workspaceFolders?.length });
    }
}

/**
 * 画面の「作る」。名前を変えないときは、その場で作って 'created' を返す。
 * 変えるときは、フォルダーを閉じてから resume が続きをする。
 */
async function createHere(vscode, state, connect, root, { name, sample, rename, then }) {
    if (!rename) {
        await connect(root, client => client.request('createSolution', { name, sample }));
        return 'created';
    }
    const to = path.join(path.dirname(root), name);
    if (!samePath(root, to) && fs.existsSync(to)) {
        throw new Error('同じ名前のフォルダーがあるので、名前を変えられません: ' + to);
    }
    // パスワードは保存しない。
    const args = then.args.元 ? { 元: { ...then.args.元, password: undefined } } : then.args;
    await state.update(pendingKey, { step: 'create', from: root, to, name, sample, then: { view: then.view, args }, at: Date.now() });
    await vscode.commands.executeCommand('workbench.action.closeFolder');
    return 'reopening';
}

/** 開き直した窓で続きをする。show(root, then) は画面を出す。続きがあったときは true。 */
async function resume(vscode, state, connect, show) {
    const pending = state.get(pendingKey);
    const folders = vscode.workspace.workspaceFolders ?? [];
    if (pending?.step === 'show' && folders.some(folder => samePath(folder.uri.fsPath, pending.root))) {
        await state.update(pendingKey, undefined);
        show(pending.root, pending.then);
        return true;
    }
    if (pending?.step === 'choose' && Date.now() - pending.at <= 10 * 60 * 1000 && folders.some(folder => samePath(folder.uri.fsPath, pending.root))) {
        await state.update(pendingKey, undefined);
        show(pending.root, { view: '作成', args: { 作り方: pending.作り方 } });
        return true;
    }
    // 名前を変えるのは、フォルダーを閉じた窓だけ。古い予定は実行しない。
    if (pending?.step !== 'create' || folders.length > 0 || Date.now() - pending.at > 10 * 60 * 1000) {
        return false;
    }
    await state.update(pendingKey, undefined);
    let root = pending.from;
    try {
        root = renameSolution(pending.from, pending.to);
    } catch (error) {
        const answer = await vscode.window.showWarningMessage('名前を変えられませんでした。今の名前のまま作りますか？ ' + error.message, { modal: true }, '今の名前で作る');
        if (!answer) {
            await vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(pending.from), { forceNewWindow: false });
            return true;
        }
        root = fs.existsSync(pending.from) ? pending.from : pending.to;
    }
    try {
        await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: pending.name + ' を作っています' },
            () => connect(root, client => client.request('createSolution', { name: pending.name, sample: pending.sample })));
        await state.update(pendingKey, { step: 'show', root, then: pending.then });
    } catch (error) {
        await vscode.window.showErrorMessage('作れませんでした。' + error.message);
    }
    await vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(root), { forceNewWindow: false });
    return true;
}

module.exports = { chooseFolder, createHere, isEmptyPlace, renameSolution, resume };

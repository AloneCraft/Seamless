'use strict';
// 共通の画面(ui/)を VS Code の Webview に載せ、画面からの要求を .NET の橋渡しと VS Code の機能へつなぐ。
const fs = require('node:fs');
const path = require('node:path');
const { ManagementBridgeClient } = require('./managementBridge');

const panels = new Map();

/** index.html の読み込み先と CSP を、この Webview 用に書き換える。 */
function renderHtml(webview, uiUri, html, joinPath) {
    const source = webview.cspSource;
    return html
        .replace("style-src 'self'; script-src 'self'; img-src 'self' data:", `style-src ${source}; script-src ${source}; img-src ${source} data:`)
        .replace('href="app.css"', `href="${webview.asWebviewUri(joinPath(uiUri, 'app.css'))}"`)
        .replace('src="app.js"', `src="${webview.asWebviewUri(joinPath(uiUri, 'app.js'))}"`);
}

function findProjectFile(solutionRoot, role, file) {
    const folder = fs.readdirSync(solutionRoot).find(name => name.endsWith('.' + role) && fs.existsSync(path.join(solutionRoot, name, name + '.csproj')));
    if (!folder) {
        throw new Error(role + ' プロジェクトが見つかりません。');
    }
    return path.join(solutionRoot, folder, file);
}
/** 前に調べた位置に、その名前がまだあるか。ソースが変わって動いていたら、近い所の同じ名前を探す。 */
function locate(text, start, length, find) {
    if (!find || text.slice(start, start + length) === find) {
        return { start, length };
    }
    const places = [...text.matchAll(new RegExp(`(?<![\\p{L}\\p{N}_])${find.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![\\p{L}\\p{N}_])`, 'gu'))].map(match => match.index);
    return places.length === 0 ? { start: 0, length: 0 } : { start: places.reduce((near, place) => Math.abs(place - start) < Math.abs(near - start) ? place : near), length: find.length };
}
/** 定義のソースを開いて選ぶ。位置は start と length、または1から数えた line と column で指定する。 */
async function openSource(vscode, solutionRoot, { file, start = 0, length = 0, project = 'Schema', line, column = 1, find }) {
    if (project !== 'Schema' && project !== 'Migration') {
        throw new Error('開けないプロジェクトです: ' + project);
    }
    const root = findProjectFile(solutionRoot, project, '.');
    const full = path.resolve(root, file);
    if (path.relative(root, full).startsWith('..') || !fs.existsSync(full)) {
        throw new Error('ソースが見つかりません: ' + file);
    }
    const editor = await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(vscode.Uri.file(full)));
    const document = editor.document;
    const place = locate(document.getText(), start, length, find);
    const range = line
        ? new vscode.Range(line - 1, column - 1, line - 1, column - 1)
        : new vscode.Range(document.positionAt(place.start), document.positionAt(place.start + place.length));
    editor.selection = new vscode.Selection(range.start, range.end);
    editor.revealRange(range, vscode.TextEditorRevealType?.InCenterIfOutsideViewport);
}

const errorLines = 20;
/** エラーを、VS Code の独立したダイアログで出す。選んだ操作の番号を返し、閉じただけなら null。 */
async function showError(vscode, { text, actions = [] }) {
    const [message, ...rest] = String(text).split(/\r?\n/);
    const long = rest.length > errorLines;
    const copy = { title: '全文をコピー' };
    const items = [...actions.map(title => ({ title })), ...long ? [copy] : []];
    const chosen = await vscode.window.showErrorMessage(message, {
        modal: true, detail: [...rest.slice(0, errorLines), ...long ? [`ほか ${rest.length - errorLines} 行`] : []].join('\n')
    }, ...items, { title: '閉じる', isCloseAffordance: true });
    if (chosen === copy) {
        await vscode.env.clipboard.writeText(String(text));
    }
    const index = items.indexOf(chosen);
    return index >= 0 && index < actions.length ? index : null;
}

/** 画面1枚の受け渡し。長い処理は別の橋渡しで動かし、ほかの操作を待たせない。 */
class AppBridge {
    constructor(vscode, solutionRoot, post, createClient, onChanged = () => { }, onUnsaved = () => { }) {
        this.vscode = vscode;
        this.solutionRoot = solutionRoot;
        this.post = post;
        this.onChanged = onChanged;
        this.onUnsaved = onUnsaved;
        this.short = createClient();
        this.long = createClient();
        this.cancels = new Map();
        this.queued = [];
        this.ready = false;
    }
    open(view, args, target) {
        const message = { type: 'open', view, args, target };
        if (this.ready) {
            this.post(message);
        } else {
            this.queued.push(message);
        }
    }
    async receive(message) {
        switch (message.type) {
            case 'ready':
                this.ready = true;
                for (const waiting of this.queued.splice(0)) {
                    this.post(waiting);
                }
                break;
            case 'cancel':
                this.cancels.get(message.id)?.cancel();
                break;
            case 'request':
                await this.answer(message.id, () => this.request(message));
                break;
            case 'host':
                await this.answer(message.id, () => this.host(message.action, message.params ?? {}));
                break;
        }
    }
    async answer(id, run) {
        try {
            this.post({ type: 'response', id, ok: true, result: await run() ?? null });
        } catch (error) {
            this.post({ type: 'response', id, ok: false, code: error.code ?? 'Error', message: error.message });
        }
    }
    async request({ id, method, params, target, long }) {
        const source = new this.vscode.CancellationTokenSource();
        this.cancels.set(id, source);
        try {
            return await (long ? this.long : this.short).request(method, params, target, {
                token: source.token, progress: text => this.post({ type: 'progress', id, text })
            });
        } finally {
            this.cancels.delete(id);
            source.dispose();
            if (['applyRelease', 'restoreGeneration', 'cloneDevelopment', 'resetDevelopment', 'startProduction', 'stopProduction', 'importSchema', 'switchRestore', 'editSchemaDiagram'].includes(method)) {
                this.onChanged();
            }
        }
    }
    async host(action, params) {
        const { window, env, Uri, workspace, commands } = this.vscode;
        const pick = async options => {
            const chosen = await window.showOpenDialog({ title: params.title, canSelectMany: false, ...options });
            return chosen?.[0]?.fsPath ?? null;
        };
        const save = () => window.showSaveDialog({
            defaultUri: Uri.file(path.join(path.dirname(this.solutionRoot), params.name)), filters: { [params.filter]: [params.extension] }
        });
        const edit = async file => window.showTextDocument(await workspace.openTextDocument(Uri.file(file)));
        switch (action) {
            case 'copy':
                await env.clipboard.writeText(params.text);
                return true;
            case 'showError':
                return showError(this.vscode, params);
            case 'connections':
                return [];
            case 'selectFolder':
                return pick({ canSelectFolders: true, canSelectFiles: false });
            case 'selectFile':
                return pick({ canSelectFolders: false, canSelectFiles: true });
            case 'saveFile':
                return (await save())?.fsPath ?? null;
            case 'saveBytes': {
                const file = await save();
                if (!file) {
                    return null;
                }
                // 前に保存した確認ファイルを、別の DB のもので失わせない。
                await fs.promises.writeFile(file.fsPath, Buffer.from(params.base64, 'base64'), { flag: 'wx' }).catch(error => {
                    throw error.code === 'EEXIST' ? new Error('同じ名前のファイルがあります。上書きはしません。別の名前で保存してください。') : error;
                });
                return file.fsPath;
            }
            case 'openFolder':
                await commands.executeCommand('revealFileInOS', Uri.file(params.path));
                return true;
            case 'startDevelopment':
                await commands.executeCommand('workbench.action.debug.start');
                return true;
            case 'newSolution':
                await commands.executeCommand('seamless.newSolution');
                return true;
            case 'createHere': {
                const result = await commands.executeCommand('seamless.createHere', this.solutionRoot, params);
                if (result === 'created') {
                    this.onChanged();
                }
                return result;
            }
            case 'openGeneration':
                await commands.executeCommand('revealFileInOS', Uri.file(path.join(this.solutionRoot, 'generations', String(Number(params.generation)))));
                return true;
            case 'openServerSettings':
                await edit(findProjectFile(this.solutionRoot, 'Server', 'Program.cs'));
                return true;
            case 'openSource':
                await openSource(this.vscode, this.solutionRoot, params);
                return true;
            case 'unsaved':
                this.onUnsaved(Number(params.count));
                return true;
            default:
                throw new Error('この IDE で使えない操作です: ' + action);
        }
    }
    dispose() {
        this.short.dispose();
        this.long.dispose();
    }
}

/** ソリューションごとに画面を1枚だけ開き、指定した所を表示する。 */
function openApp(vscode, context, serverDll, solutionRoot, { view, args, target } = {}, options = {}) {
    let entry = panels.get(solutionRoot);
    if (!entry) {
        const uiUri = vscode.Uri.joinPath(context.extensionUri, 'ui');
        const panel = vscode.window.createWebviewPanel('seamlessDb', 'SeamlessDB - ' + path.basename(solutionRoot), vscode.ViewColumn.Active, {
            enableScripts: true, retainContextWhenHidden: true, localResourceRoots: [uiUri]
        });
        const bridge = new AppBridge(vscode, solutionRoot, message => panel.webview.postMessage(message),
            options.createClient ?? (() => new ManagementBridgeClient(serverDll, solutionRoot)), options.onChanged,
            count => { panel.title = (count > 0 ? '● ' : '') + 'SeamlessDB - ' + path.basename(solutionRoot); });
        entry = { panel, bridge };
        panels.set(solutionRoot, entry);
        panel.webview.onDidReceiveMessage(message => bridge.receive(message));
        panel.onDidDispose(() => {
            panels.delete(solutionRoot);
            bridge.dispose();
        });
        const html = fs.readFileSync(path.join(uiUri.fsPath, 'index.html'), 'utf8');
        panel.webview.html = renderHtml(panel.webview, uiUri, html, vscode.Uri.joinPath);
    } else {
        entry.panel.reveal();
    }
    if (view) {
        entry.bridge.open(view, args, target);
    }
    return entry;
}

/** 開いている画面に、運用用と開発用の状態を読み直させる。 */
function refreshApps() {
    for (const { panel } of panels.values()) {
        panel.webview.postMessage({ type: 'refresh' });
    }
}

module.exports = { AppBridge, openApp, openSource, refreshApps, renderHtml };

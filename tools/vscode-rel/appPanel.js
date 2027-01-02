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
        .replace("style-src 'self' 'unsafe-inline'; script-src 'self'; img-src 'self' data:; font-src 'self'", `style-src ${source} 'unsafe-inline'; script-src ${source}; img-src ${source} data:; font-src ${source}`)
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

// 宣言の前後に別の変更があれば、利用者の入力を推測で書き換えない。
function renamedIdentifier(before, after) {
    let start = 0;
    while (start < before.length && before[start] === after[start]) start++;
    if (start === before.length && start === after.length) return;
    const head = before.slice(0, start).match(/[\p{ID_Continue}]*$/u)[0];
    start -= head.length;
    const token = /^(?:_|\p{ID_Start})\p{ID_Continue}*/u;
    const oldName = before.slice(start).match(token)?.[0];
    const value = after.slice(start).match(token)?.[0];
    if (!oldName || !value || oldName === value || before.slice(start + oldName.length) !== after.slice(start + value.length)) return;
    const lines = before.slice(0, start).split(/\r\n|\n|\r/);
    return { oldName, value, line: lines.length, column: lines.at(-1).length + 1 };
}
function changedMappings(previous, diagram) {
    if (!previous?.tables || !diagram.tables || previous.revision === diagram.revision) return [];
    const old = new Map(previous.tables.map(t => [t.path, t]));
    const keys = t => t?.columns.filter(c => c.primaryKey).map(c => c.name) ?? [];
    const same = (a, b) => a.length === b.length && a.every(c => b.includes(c));
    const reordered = new Set(diagram.tables.filter(t => {
        const a = keys(old.get(t.path)), b = keys(t);
        return a.length > 1 && same(a, b) && a.some((c, i) => b[i] !== c);
    }).map(t => t.path));
    const result = [];
    for (const table of diagram.tables) {
        for (const key of table.relations) {
            const parent = key.referencedTable;
            if (!reordered.has(parent)) continue;
            const matches = old.get(table.path)?.relations.filter(r => r.referencedTable === parent && same(r.columns, key.columns));
            if (matches?.length !== 1) continue;
            const { columns, referencedColumns } = matches[0];
            if (columns.some((c, i) => key.referencedColumns[key.columns.indexOf(c)] !== referencedColumns[i])) {
                result.push({ child: table.path, name: key.name, parent, columns, referencedColumns });
            }
        }
    }
    return result;
}
class AppBridge {
    constructor(vscode, solutionRoot, post, createClient, onChanged = () => { }, onUnsaved = () => { }, extra = {}) {
        this.extra = extra;
        this.vscode = vscode;
        this.solutionRoot = solutionRoot;
        this.post = post;
        this.onChanged = onChanged;
        this.onUnsaved = onUnsaved;
        this.short = createClient();
        this.long = createClient();
        this.cancels = new Map();
        this.schemaTexts = new WeakMap();
        this.queryDocuments = new Map();
        this.queryNumber = 0;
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
    schemaDocuments() {
        const { workspace } = this.vscode;
        const root = findProjectFile(this.solutionRoot, 'Schema', '.');
        // 名前の変更は Server・Client・Migration の参照も直す。パスはどれも Schema から見た形にする。
        const siblings = ['Server', 'Client', 'Migration'].map(role => path.basename(root).replace(/\.Schema$/, '.' + role));
        function relative(file) {
            const name = path.relative(root, file);
            if (path.isAbsolute(name)) return null;
            const parts = name.split(path.sep);
            if (parts[0] !== '..') return !name.startsWith('..') && /\.(cs|rel)$/i.test(name) ? parts.join('/') : null;
            return siblings.includes(parts[1]) && /\.cs$/i.test(name) && !parts.some(part => part === 'bin' || part === 'obj') ? parts.join('/') : null;
        }
        const documents = Object.create(null);
        for (const doc of workspace.textDocuments) {
            if (!doc.isDirty || doc.uri.scheme !== 'file') continue;
            const key = relative(doc.uri.fsPath);
            if (key) documents[key] = doc.getText();
        }
        return { root, relative, documents };
    }
    rememberSchemaDocument(doc) {
        if (doc.uri.scheme === 'file' && /\.(cs|rel)$/i.test(doc.uri.fsPath)) this.schemaTexts.set(doc, doc.getText());
    }
    async proposeRename(send, previous, doc, file, documents) {
        const before = this.schemaTexts.get(doc);
        const after = doc.getText();
        if (before === undefined || !previous?.tables) return;
        const change = renamedIdentifier(before, after);
        if (!change) return;
        const { oldName, value, line, column } = change;
        const candidates = [];
        // 同じ名前の列が多数あるときは、編集位置の直前の表から確認する。
        const local = previous.tables.filter(t => !t.source || (t.source.file === file && t.source.line <= line));
        local.sort((a, b) => (b.source?.line ?? 0) - (a.source?.line ?? 0));
        for (const table of local) {
            if (table.path.split('.').at(-1) === oldName) candidates.push({ objectId: table.path });
            if (table.columns.some(c => c.name === oldName)) candidates.push({ objectId: table.path, column: oldName });
        }
        for (const item of previous.objects ?? []) {
            if (['View', 'ScalarFunction', 'TableFunction'].includes(item.kind) && item.name === oldName) candidates.push({ objectId: item.id });
        }
        const original = { ...documents, [file]: before };
        for (const candidate of candidates) {
            const location = await send('sourceLocation', { ...candidate, documents: original });
            if (location.file !== file || location.line !== line) continue;
            if (location.column !== column) {
                // .rel の宣言位置は rec やスキーマ修飾を含む宣言の先頭を示す。
                if (!file.endsWith('.rel') || location.column > column) continue;
                const prefix = before.split(/\r\n|\n|\r/)[line - 1].slice(location.column - 1, column - 1);
                const qualifier = prefix.replace(/^rec(?:\(\d+\))?\s+/, '');
                if (qualifier && qualifier + oldName !== candidate.objectId) continue;
            }
            const edit = { revision: previous.revision, table: candidate.objectId, member: { column: candidate.column, value } };
            const preview = await send('previewSchemaBuffers', { documents: original, edit });
            const declaration = preview.changes.find(c => c.path === file);
            if (!declaration || declaration.before !== before) return;
            declaration.before = after;
            preview.changes = preview.changes.filter(c => c.before !== c.after);
            if (!preview.changes.length || doc.isClosed || doc.getText() !== after || previous !== this.lastDiagram) return;
            const choice = await this.vscode.window.showInformationMessage('「' + oldName + '」を参照している箇所も「' + value + '」に変更しますか？',
                { modal: true, detail: preview.changes.map(c => c.path).join('\n') }, '参照も変更');
            if (choice !== '参照も変更') return;
            if (doc.isClosed || doc.getText() !== after || previous !== this.lastDiagram) throw new Error('確認中にソースが変わりました。読み直してください。');
            return { preview, doc, after, edit };
        }
    }
    async schemaBuffers(send, edit) {
        const { workspace, WorkspaceEdit, Range, Uri } = this.vscode;
        const { root, relative, documents } = this.schemaDocuments();
        const snapshot = (workspace?.textDocuments ?? []).filter(doc => doc.uri.scheme === 'file' && relative(doc.uri.fsPath))
            .map(doc => [doc, documents[relative(doc.uri.fsPath)] ?? doc.getText()]);
        const current = this.changedSchema;
        this.changedSchema = undefined;
        const file = current && !current.isClosed && relative(current.uri.fsPath);
        const proposal = !edit && file ? await this.proposeRename(send, this.lastDiagram, current, file, documents) : undefined;
        const { diagram, changes, objects } = proposal?.preview ?? await send('previewSchemaBuffers', { documents, edit });
        diagram.objects = objects;
        if (!changes.length) {
            if (!diagram.errors?.length) {
                const mappings = edit ? [] : changedMappings(this.lastDiagram, diagram);
                this.lastDiagram = diagram;
                for (const [doc, text] of snapshot) this.schemaTexts.set(doc, text);
                if (mappings.length) {
                    const detail = mappings.map(m => m.child + ' → ' + m.parent + '  ' + m.columns.map((c, i) => c + ' → ' + m.referencedColumns[i]).join(', ')).join('\n');
                    const choice = await this.vscode.window.showWarningMessage('主キーの順番が変わりました。以前の列対応を nameof で保持しますか？',
                        { modal: true, detail }, '以前の対応を保持');
                    if (choice === '以前の対応を保持') return this.schemaBuffers(send, { revision: diagram.revision, table: '', mappings });
                }
            }
            return diagram;
        }
        if (!edit && !proposal) throw new Error('読み取り要求で変更が返されました。');
        const updates = new WorkspaceEdit();
        const loaded = await Promise.all(changes.map(change => {
            const file = path.resolve(root, change.path);
            // これから作るファイルは、まだたどれない。
            if (relative(file) !== change.path || change.before !== null && !relative(fs.realpathSync(file))) throw new Error('このソリューションの外は編集できません。');
            // before がないのは、名前の変更の記録を新しく作るとき。
            return change.before === null ? null : workspace.openTextDocument(Uri.file(file));
        }));
        if (proposal && (proposal.doc.isClosed || proposal.doc.getText() !== proposal.after)) throw new Error('確認中にソースが変わりました。読み直してください。');
        loaded.forEach((doc, i) => {
            const { before, after } = changes[i];
            if (!doc) {
                const uri = Uri.file(path.resolve(root, changes[i].path));
                updates.createFile(uri);
                updates.insert(uri, new this.vscode.Position(0, 0), after);
                return;
            }
            if (doc.isClosed || doc.getText() !== before) throw new Error('編集中にソースが変わりました。読み直してください。');
            let start = 0, end = 0;
            while (start < before.length && before[start] === after[start]) start++;
            while (end < Math.min(before.length, after.length) - start && before[before.length - 1 - end] === after[after.length - 1 - end]) end++;
            updates.replace(doc.uri, new Range(doc.positionAt(start), doc.positionAt(before.length - end)), after.slice(start, after.length - end));
        });
        if (!await workspace.applyEdit(updates)) throw new Error('エディターに変更を適用できませんでした。');
        this.lastDiagram = diagram;
        loaded.forEach((doc, i) => { if (doc) this.schemaTexts.set(doc, changes[i].after); });
        if (proposal) this.schemaTexts.set(proposal.doc, proposal.after);
        const { table, member } = edit ?? proposal.edit;
        if (member && !member.column && !member.changeType) {
            // 一覧とエディターのどちらで変えても、右側の画面のタブの名前を合わせる。
            panels.get(this.solutionRoot)?.bridge.post({ type: 'renamed', from: table, to: table.slice(0, table.lastIndexOf('.') + 1) + member.value });
        }
        return diagram;
    }
    async request({ id, method, params, target, long }) {
        const source = new this.vscode.CancellationTokenSource();
        this.cancels.set(id, source);
        try {
            const send = (name, body) => (long ? this.long : this.short).request(name, body, target, {
                token: source.token, progress: text => this.post({ type: 'progress', id, text })
            });
            // 直る場所を先に見せるため、書き換えずに変更内容だけを返す。
            if (method === 'previewSchemaEdit') {
                const { changes, unresolved } = await send('previewSchemaBuffers', { documents: this.schemaDocuments().documents, edit: params });
                return { changes, unresolved };
            }
            if (method === 'schemaDiagram' || method === 'editSchemaDiagram') {
                return await this.schemaBuffers(send, method === 'editSchemaDiagram' ? params : undefined);
            }
            if (method === 'sourceLocation' && target !== 'production') params = { ...params, documents: this.schemaDocuments().documents };
            return await send(method, params);
        } finally {
            this.cancels.delete(id);
            source.dispose();
            if (['applyRelease', 'restoreGeneration', 'cloneDevelopment', 'resetDevelopment', 'startProduction', 'stopProduction', 'importSchema', 'switchRestore', 'editSchemaDiagram'].includes(method)) {
                this.onChanged();
            }
        }
    }
    queryChanged(doc, closed = false) {
        for (const [link, current] of this.queryDocuments) {
            if (doc !== current) continue;
            if (closed) this.queryDocuments.delete(link);
            this.post({ type: 'queryDocument', link, closed, version: doc.version, code: closed ? null : doc.getText().replace(/\r\n?/g, '\n') });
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
        // 左の一覧だけが使う操作。
        if (Object.hasOwn(this.extra, action)) return this.extra[action](params);
        switch (action) {
            case 'openQueryEditor': {
                const language = new Map([['cs', 'csharp'], ['rel', 'seamless-rel'], ['sql', 'sql']]).get(params.language);
                if (!language || typeof params.code !== 'string') throw new Error('クエリの言語と内容を確認してください。');
                const doc = await workspace.openTextDocument({ language, content: params.code });
                await window.showTextDocument(doc, { preview: false, viewColumn: this.vscode.ViewColumn.Beside });
                if (doc.isClosed || !doc.isUntitled) throw new Error('未保存のクエリが閉じられました。');
                const link = ++this.queryNumber;
                this.queryDocuments.set(link, doc);
                return { link, version: doc.version, code: doc.getText().replace(/\r\n?/g, '\n') };
            }
            case 'detachQueryEditor':
                return this.queryDocuments.delete(params.link);
            case 'syncQueryEditor': {
                const doc = this.queryDocuments.get(params.link);
                if (!doc || doc.isClosed || !doc.isUntitled) throw new Error('未保存のクエリが閉じられました。');
                if (params.version !== doc.version || typeof params.code !== 'string') throw new Error('VS Code 側でも変更されました。');
                const before = doc.getText();
                const after = doc.eol === this.vscode.EndOfLine.CRLF ? params.code.replace(/\n/g, '\r\n') : params.code;
                if (before !== after) {
                    let start = 0, end = 0;
                    while (start < before.length && before[start] === after[start]) start++;
                    while (end < Math.min(before.length, after.length) - start && before[before.length - 1 - end] === after[after.length - 1 - end]) end++;
                    const edit = new this.vscode.WorkspaceEdit();
                    edit.replace(doc.uri, new this.vscode.Range(doc.positionAt(start), doc.positionAt(before.length - end)), after.slice(start, after.length - end));
                    if (!await workspace.applyEdit(edit) || doc.isClosed || doc.getText() !== after) throw new Error('クエリの変更が競合しました。');
                }
                return { version: doc.version };
            }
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
        // 待っていた要求は、この後で失敗として終わる。閉じた画面には返せない。
        this.post = () => { };
        this.queryDocuments.clear();
        this.short.dispose();
        this.long.dispose();
    }
}

/** Schema の文書の開閉と編集を画面へ伝える。返す関数で止める。 */
function watchSchema(vscode, solutionRoot, bridge, post, ownsRename) {
    let pending;
    function isSchemaFile(doc) {
        if (doc.uri.scheme !== 'file' || !/\.(cs|rel)$/i.test(doc.uri.fsPath)) return false;
        const file = path.relative(solutionRoot, doc.uri.fsPath);
        return !path.isAbsolute(file) && !file.startsWith('..') && file.split(path.sep)[0].endsWith('.Schema');
    }
    function refreshDocument(doc, reason) {
        if (!isSchemaFile(doc)) return;
        bridge.changedSchema = reason || doc.isClosed || !ownsRename() ? undefined : doc;
        clearTimeout(pending);
        pending = setTimeout(() => post({ type: 'schemaChanged' }), 350);
    }
    const watchers = [
        vscode.workspace.onDidOpenTextDocument(doc => { if (isSchemaFile(doc)) bridge.rememberSchemaDocument(doc); }),
        vscode.workspace.onDidChangeTextDocument(event => {
            if (!event.contentChanges.length) return;
            bridge.queryChanged(event.document);
            refreshDocument(event.document, event.reason);
        }),
        vscode.workspace.onDidCloseTextDocument(doc => {
            bridge.queryChanged(doc, true);
            refreshDocument(doc);
        })
    ];
    return () => {
        clearTimeout(pending);
        watchers.forEach(listener => listener.dispose());
    };
}
// 左の一覧を出しているソリューション。
const listing = new Set();

/** 次に開いたときも同じにする画面の切り替え。ソリューションに関係なく、利用者ごとに保存する。 */
function 画面の設定(state) {
    const key = 'seamless.screenSettings';
    return {
        recall: () => state.get(key) ?? {},
        remember: async ({ name, value }) => {
            await state.update(key, { ...state.get(key), [name]: value });
            return true;
        }
    };
}

/** ソリューションごとに画面を1枚だけ開き、指定した所を表示する。 */
function openApp(vscode, context, serverDll, solutionRoot, { view, args, target } = {}, options = {}) {
    let entry = panels.get(solutionRoot);
    if (!entry) {
        const uiUri = vscode.Uri.joinPath(context.extensionUri, 'ui');
        // 一覧から開くときは、焦点を一覧に残す。名前の編集を打ち切らないため。
        const column = options.preserveFocus ? { viewColumn: vscode.ViewColumn.Active, preserveFocus: true } : vscode.ViewColumn.Active;
        const title = 'SeamlessDB - ' + path.basename(solutionRoot);
        const panel = vscode.window.createWebviewPanel('seamlessDb', title, column, {
            enableScripts: true, retainContextWhenHidden: true, localResourceRoots: [uiUri]
        });
        const bridge = new AppBridge(vscode, solutionRoot, message => panel.webview.postMessage(message),
            options.createClient ?? (() => new ManagementBridgeClient(serverDll, solutionRoot)), options.onChanged,
            count => { panel.title = (count > 0 ? '● ' : '') + title; }, 画面の設定(context.globalState));
        entry = { panel, bridge };
        panels.set(solutionRoot, entry);
        panel.webview.onDidReceiveMessage(message => bridge.receive(message));
        // 左の一覧が出ている間は、名前の変更の確認は一覧の側だけで出す。
        const stop = watchSchema(vscode, solutionRoot, bridge, message => panel.webview.postMessage(message), () => !listing.has(solutionRoot));
        panel.onDidDispose(() => {
            stop();
            panels.delete(solutionRoot);
            bridge.dispose();
            if (!bridge.ready) {
                offerReopen();
            }
        });
        // 中身が出る前に閉じられると、開いたことに気付けない。選んでいた画面へ戻れるようにする。
        async function offerReopen() {
            const answer = await vscode.window.showWarningMessage(title + ' は、準備が終わる前に閉じられました。', '開き直す');
            if (answer) {
                openApp(vscode, context, serverDll, solutionRoot, bridge.queued.at(-1), options);
            }
        }
        const html = fs.readFileSync(path.join(uiUri.fsPath, 'index.html'), 'utf8');
        panel.webview.html = renderHtml(panel.webview, uiUri, html, vscode.Uri.joinPath);
    } else {
        entry.panel.reveal(undefined, options.preserveFocus);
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

module.exports = { AppBridge, listing, openApp, openSource, refreshApps, renderHtml, 画面の設定, watchSchema };

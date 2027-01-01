// クエリ欄の編集部品。VS Code の編集部品(Monaco)を、VS Code でも Visual Studio でも同じように使う。
let 読み込み;
function 読む(要素) {
    return new Promise((resolve, reject) => {
        要素.onload = resolve;
        要素.onerror = () => reject(new Error('編集部品を読み込めません。'));
        document.head.append(要素);
    });
}
function Monacoを読む() {
    読み込み ??= (async () => {
        const 場所 = new URL('./vendor/vs', import.meta.url).href;
        const link = document.createElement('link');
        link.rel = 'stylesheet';
        link.href = 場所 + '/editor/editor.main.css';
        const loader = document.createElement('script');
        loader.src = 場所 + '/loader.js';
        await Promise.all([読む(link), 読む(loader)]);
        // VS Code の画面では、別のスレッドで動かす部品が読み込めない。Monaco が画面の中で処理する方へ切り替える。
        globalThis.MonacoEnvironment = { getWorker() { throw new Error('この画面では別のスレッドを使いません。'); } };
        const require = globalThis.require;
        require.config({ paths: { vs: 場所 }, 'vs/nls': { availableLanguages: { '*': 'ja' } } });
        await new Promise((resolve, reject) => require(['vs/editor/editor.main'], resolve, reject));
        const monaco = globalThis.monaco;
        monaco.languages.register({ id: 'seamless-rel' });
        monaco.languages.setMonarchTokensProvider('seamless-rel', { tokenizer: { root: [
            [/\/\/.*$/, 'comment'], [/"(?:[^"\\]|\\.)*"/, 'string'], [/\b\d+(\.\d+)?\b/, 'number'],
            [/\|>|@[\p{L}_][\p{L}\p{N}_]*/u, 'keyword'],
            [/\b(where|project|extend|rename|join|group|union|except|intersect|divide|order|by|true|false|null)\b/, 'keyword']
        ] } });
        return monaco;
    })();
    return 読み込み;
}
const 言語名 = { cs: 'csharp', sql: 'sql', rel: 'seamless-rel' };
const 種類名 = { Property: 'Property', Method: 'Method', Field: 'Field', Local: 'Variable', Parameter: 'Variable', RangeVariable: 'Variable',
    NamedType: 'Class', Namespace: 'Module', Keyword: 'Keyword', NamedArgument: 'Variable', Function: 'Function', Column: 'Field', Relation: 'Struct' };
/** VS Code と Visual Studio の配色に合わせる。背景が暗ければ暗い配色を元にする。 */
function 配色(monaco) {
    const 値 = getComputedStyle(document.body);
    const 数 = 色 => (色.match(/[\d.]+/g) ?? []).map(Number);
    const 十六 = 色 => '#' + 数(色).slice(0, 3).map(n => Math.round(n).toString(16).padStart(2, '0')).join('');
    let 背景 = 数(値.backgroundColor);
    if (背景.length > 3 && 背景[3] === 0) 背景 = 数(getComputedStyle(document.documentElement).backgroundColor);
    const 文字 = 数(値.color);
    const 暗い = 文字[0] + 文字[1] + 文字[2] > 384;
    const 不透明 = 背景.length === 3 || 背景[3] === 1;
    monaco.editor.defineTheme('seamless', { base: 暗い ? 'vs-dark' : 'vs', inherit: true, rules: [],
        colors: 不透明 ? { 'editor.background': 十六('rgb(' + 背景.slice(0, 3).join(',') + ')') } : {} });
}
/**
 * 補完(code, position) は { start, length, items }、引数(code, position) は { signatures, activeSignature, activeParameter } を返す。
 */
export async function 編集欄を作る(枠, { 例, 補完, 引数, 失敗 }) {
    const monaco = await Monacoを読む();
    配色(monaco);
    const 値 = getComputedStyle(document.body);
    const editor = monaco.editor.create(枠, {
        value: '', language: 'csharp', theme: 'seamless', automaticLayout: true, minimap: { enabled: false }, scrollBeyondLastLine: false,
        fontFamily: 値.getPropertyValue('--vscode-editor-font-family') || 'Consolas, monospace',
        fontSize: parseFloat(値.getPropertyValue('--vscode-editor-font-size') || '13') + 1,
        mouseWheelZoom: true, tabSize: 4, ariaLabel: 'クエリ', placeholder: 例, wordBasedSuggestions: 'off', links: false,
        fixedOverflowWidgets: true, renderLineHighlight: 'line', quickSuggestions: false,
        occurrencesHighlight: 'off', unicodeHighlight: { ambiguousCharacters: false, invisibleCharacters: false }
    });
    枠.setAttribute('data-zoom', '');
    枠.addEventListener('zoomreset', () => editor.trigger('seamless', 'editor.action.fontZoomReset', null));
    const model = editor.getModel();
    model.setEOL(monaco.editor.EndOfLineSequence.LF);
    const 位置へ = 番号 => model.getPositionAt(番号);
    const 範囲 = (始, 終) => monaco.Range.fromPositions(位置へ(始), 位置へ(終));
    const 片付け = [];
    for (const 言語 of Object.values(言語名)) {
        片付け.push(monaco.languages.registerCompletionItemProvider(言語, { triggerCharacters: ['.'], async provideCompletionItems(対象, position) {
            if (対象 !== model) return { suggestions: [] };
            const 版 = model.getVersionId();
            try {
                const { start, length, items } = await 補完(model.getValue(), model.getOffsetAt(position));
                if (版 !== model.getVersionId()) return { suggestions: [] };
                const 置換 = 範囲(start, start + length);
                const 入力済み = model.getValueInRange(monaco.Range.fromPositions(置換.getStartPosition(), position));
                return { incomplete: true, suggestions: items.map((項目, 順) => ({
                    label: 項目.insertText, detail: 項目.displayText, insertText: 項目.insertText, range: 置換,
                    kind: monaco.languages.CompletionItemKind[種類名[項目.kind] ?? 'Text'],
                    // 候補の絞り込みと順はサーバーが決める。
                    filterText: 入力済み, sortText: String(順).padStart(4, '0')
                })) };
            } catch (誤り) {
                失敗(誤り.message);
                return { suggestions: [] };
            }
        } }));
        片付け.push(monaco.languages.registerSignatureHelpProvider(言語, { signatureHelpTriggerCharacters: ['(', ','], async provideSignatureHelp(対象, position) {
            if (対象 !== model) return null;
            try {
                const 結果 = await 引数(model.getValue(), model.getOffsetAt(position));
                if (!結果?.signatures?.length) return null;
                return { dispose() { }, value: { activeSignature: 結果.activeSignature, activeParameter: 結果.activeParameter,
                    signatures: 結果.signatures.map(({ label, parameters }) => ({ label, parameters: parameters.map(名 => ({ label: 名 })) })) } };
            } catch (誤り) {
                失敗(誤り.message);
                return null;
            }
        } }));
    }
    // 利用者の入力だけを取り消しの履歴に積む。画面が書き込んだ分は除く。
    let 直前 = '';
    let 書き込み中 = false;
    let 記録する = null;
    model.onDidChangeContent(({ changes }) => {
        const 前 = 直前;
        直前 = model.getValue();
        if (!書き込み中) 記録する?.(前, 直前, changes);
    });
    const 書き込む = 処理 => {
        書き込み中 = true;
        try { 処理(); }
        finally { 書き込み中 = false; }
    };
    const 欄 = {
        get 値() { return model.getValue(); },
        set 値(文) { 書き込む(() => model.setValue(文)); },
        /** 変わった所だけを置き換え、カーソルと取り消しの履歴を残す。 */
        反映(文) {
            const 前 = model.getValue();
            let 始 = 0, 末 = 0;
            while (始 < 前.length && 前[始] === 文[始]) 始++;
            while (末 < Math.min(前.length, 文.length) - 始 && 前[前.length - 1 - 末] === 文[文.length - 1 - 末]) 末++;
            書き込む(() => editor.executeEdits('seamless', [{ range: 範囲(始, 前.length - 末), text: 文.slice(始, 文.length - 末) }]));
        },
        /** 履歴から戻すときは、文を置き換えてカーソルを直した所へ移す。 */
        戻す(文, 位置) {
            欄.反映(文);
            editor.setPosition(位置へ(位置));
            editor.revealPositionInCenterIfOutsideViewport(位置へ(位置));
            editor.focus();
        },
        編集(処理) { 記録する = 処理; },
        取り消しキー(処理) {
            const { CtrlCmd, Shift } = monaco.KeyMod;
            editor.addAction({ id: 'seamless.undo', label: '元に戻す', keybindings: [CtrlCmd | monaco.KeyCode.KeyZ], run: () => 処理(false) });
            editor.addAction({ id: 'seamless.redo', label: 'やり直し', keybindings: [CtrlCmd | monaco.KeyCode.KeyY, CtrlCmd | Shift | monaco.KeyCode.KeyZ], run: () => 処理(true) });
        },
        選ぶ(始, 長さ) {
            editor.setSelection(範囲(始, 始 + 長さ));
            editor.revealRangeInCenterIfOutsideViewport(範囲(始, 始 + 長さ));
            editor.focus();
        },
        言語(名) { monaco.editor.setModelLanguage(model, 言語名[名]); },
        例(文) { editor.updateOptions({ placeholder: 文 }); },
        焦点() { editor.focus(); },
        入力(処理) { model.onDidChangeContent(() => 処理()); },
        位置(処理) { editor.onDidChangeCursorPosition(({ position }) => 処理(position.lineNumber, position.column)); },
        変換(処理) {
            editor.onDidCompositionStart(() => 処理(true));
            editor.onDidCompositionEnd(() => 処理(false));
        },
        実行キー(処理) {
            const { CtrlCmd, Shift } = monaco.KeyMod;
            editor.addAction({ id: 'seamless.run', label: '実行', keybindings: [CtrlCmd | monaco.KeyCode.Enter], run: () => 処理(false) });
            editor.addAction({ id: 'seamless.check', label: '検査', keybindings: [CtrlCmd | Shift | monaco.KeyCode.Enter], run: () => 処理(true) });
        },
        片付ける() {
            for (const 物 of 片付け) 物.dispose();
            editor.dispose();
            model.dispose();
        }
    };
    return 欄;
}

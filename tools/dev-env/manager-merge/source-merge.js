import {コードの高さを確保, コードをコピー, 全選択キー, コード位置をスクロール, コード欄を表示, コードのホイール操作, コードシンボルを強調} from '../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/code-operations.js';
import {診断を結ぶ, 診断位置} from '../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/code-diagnostics.js';
import {Compartment, EditorState, RangeSetBuilder, StateEffect, StateField, Transaction} from "@codemirror/state";
import {Decoration, EditorView, WidgetType, hoverTooltip, keymap, lineNumbers} from "@codemirror/view";
import {defaultKeymap, history, historyKeymap, isolateHistory} from "@codemirror/commands";
import {acceptCompletion, autocompletion, closeCompletion, completionStatus, moveCompletionSelection, selectedCompletion, startCompletion} from "@codemirror/autocomplete";
import {色範囲} from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/csharp-highlight.js";
import {getChunks, MergeView, uncollapseUnchanged} from "@codemirror/merge";
import {候補の編集,対の入力,削除の入力,改行の入力,編集キー,行全体の選択,行ドラッグを捕捉} from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/editor-input.js";

const editable = new Compartment();
const leftLines = new Compartment(), rightLines = new Compartment();
const gutterSelection=new WeakMap();
const endGutterSelectionOnEdit=EditorView.updateListener.of(update=>{
    if(update.docChanged)gutterSelection.get(update.view)?.end();
});
const selectGutterRange=(view,line,origin)=>{
    const doc=view.state.doc;
    const target=doc.lineAt(line.from).number;
    const {開始,終了,逆順}=行全体の選択(origin,target,number=>number<=doc.lines?doc.line(number).from:undefined,doc.length);
    view.dispatch({selection:{anchor:逆順?終了:開始,head:逆順?開始:終了}});
};
const numbered = lines => lineNumbers({
    formatNumber: number => lines ? String(lines[number - 1] ?? "") : String(number),
    domEventHandlers:{
        pointerdown(view,line,event){
            if(event.button!==0||gutterSelection.has(view))return false;
            const gutter=event.target.closest(".cm-gutter");
            if(!gutter)return false;
            event.preventDefault();
            const origin=view.state.doc.lineAt(line.from).number;
            const end=行ドラッグを捕捉(gutter,event.pointerId,()=>gutterSelection.delete(view));
            gutterSelection.set(view,{end,origin,pointer:event.pointerId});
            view.focus();
            selectGutterRange(view,line,origin);
            return true;
        },
        pointermove(view,line,event){
            const selection=gutterSelection.get(view);
            if(selection?.pointer!==event.pointerId)return false;
            selectGutterRange(view,line,selection.origin);
            return true;
        }
    }
});
const setClosing = StateEffect.define();
const closing = StateField.define({
    create: () => null,
    update(value, transaction) {
        for (const effect of transaction.effects) if (effect.is(setClosing)) return effect.value;
        return transaction.docChanged || transaction.selection ? null : value;
    },
    provide: field => EditorView.decorations.from(field, value => {
        if (!value) return Decoration.none;
        const widget = new ClosingPreview(value.text);
        return Decoration.set([value.existing
            ? Decoration.replace({widget}).range(value.position, value.position + value.existing)
            : Decoration.widget({widget, side: 1}).range(value.position)]);
    })
});
class ClosingPreview extends WidgetType {
    constructor(text) { super(); this.text = text; }
    eq(other) { return this.text === other.text; }
    toDOM() {
        const span = document.createElement("span");
        span.className = "比較閉じ記号プレビュー";
        span.textContent = this.text;
        span.setAttribute("aria-hidden", "true");
        return span;
    }
}
const locked = Decoration.line({class: "比較固定行"});
const setRanges = StateEffect.define();
const editableRanges = StateField.define({
    create: () => [],
    update(ranges, transaction) {
        for (const effect of transaction.effects) if (effect.is(setRanges)) return effect.value;
        if (!transaction.docChanged) return ranges;
        return ranges.map(([from, to]) => [transaction.changes.mapPos(from, -1), transaction.changes.mapPos(to, 1)]);
    }
});
const rangeAt = (state, from, to = from) => state.field(editableRanges).find(range => from >= range[0] && to <= range[1]);
const lockedText = Decoration.mark({class: "比較固定行"});
const writable = Decoration.line({class: "比較編集行"});
const writableText = Decoration.mark({class: "比較編集本文"});
const editorTheme = EditorView.theme({
    "&": { minWidth: "0", minHeight: "5rem" },
    ".cm-scroller": { overflowX: "auto", fontFamily: "var(--mono, Consolas, monospace)" },
    ".cm-content, .cm-gutter": { minHeight: "4rem", lineHeight: "22px", fontSize: "12px" },
    ".cm-content": { paddingBlock: "8px", color: "#334039", caretColor: "#263e32", fontVariantLigatures: "none" },
    ".cm-line": { paddingInline: "12px" },
    ".cm-gutters": { background: "#fafbf7", color: "#78856e" },
    ".cm-lineNumbers .cm-gutterElement": { paddingInline: "10px", minWidth: "28px" },
    ".比較固定行": { background: "#fff0d2" },
    ".比較閉じ記号プレビュー": { color: "#768477" },
    ".cm-tooltip.cm-tooltip-autocomplete": { background: "#fff", border: "1px solid #cdd8ca", borderRadius: "5px", boxShadow: "0 6px 18px #293c2026", zIndex: "12" },
    ".cm-tooltip-autocomplete > ul": { maxHeight: "240px", maxWidth: "min(440px, 85vw)" },
    ".cm-tooltip-autocomplete li.補完区切り": { borderTop: "1px solid #cdd8ca" },
    ".cm-completionIcon": { color: "#306958" },
    "&.比較側なし .比較固定行": { background: "transparent" }
});
const 色の印 = new Map();
function 色の範囲(doc, language) {
    const builder = new RangeSetBuilder();
    色範囲(doc.toString(), language, (from, to, category) => {
        let mark = 色の印.get(category);
        if (!mark) {
            mark = Decoration.mark({class:category});
            色の印.set(category,mark);
        }
        builder.add(from,to,mark);
    });
    return builder.finish();
}
function 色表示(language) {
    return StateField.define({
        create: state => 色の範囲(state.doc, language),
        update: (value, transaction) => transaction.docChanged ? 色の範囲(transaction.newDoc, language) : value,
        provide: field => EditorView.decorations.from(field)
    });
}
const CSharp色 = 色表示("cs"), REL色 = 色表示("rel"), SQL色 = 色表示("sql");
const シンボル表示を設定 = StateEffect.define();
const シンボル表示 = StateField.define({
    create: () => Decoration.none,
    update(前, 変更) {
        return 変更.effects.find(効果 => 効果.is(シンボル表示を設定))?.value ??
            (変更.docChanged ? Decoration.none : 前);
    },
    provide: 項目 => EditorView.decorations.from(項目)
});
const 共通設定 = [editorTheme, シンボル表示, endGutterSelectionOnEdit];
const iconTypes = {NamedType: "type", TypeParameter: "type", Field: "property", Local: "variable", Parameter: "variable"};
const blocked = EditorView.decorations.compute(["doc"], state => {
    const decorations = new RangeSetBuilder();
    for (let line = 1; line <= state.doc.lines; line++) decorations.add(state.doc.line(line).from, state.doc.line(line).from, locked);
    return decorations.finish();
});

function 折りたたみ範囲(view, position) {
    const 行 = view.lineBlockAt(position);
    const 範囲一覧 = Array.isArray(行.type) ? 行.type : [行];
    return 範囲一覧.find(範囲 => 範囲.widget?.type === 'collapsed-unchanged-code' &&
        範囲.from <= position && position < 範囲.to);
}

function 比較スクロールを設定(比較,ホスト){
    const 縦=比較.dom;
    const 下段=document.createElement("div");
    下段.className="比較横スクロール";
    ホスト.append(下段);
    const 操作=new AbortController();
    const 設定={signal:操作.signal};
    const ペイン=[比較.a,比較.b].map((ビュー,位置)=>{
        const バー=document.createElement("div");
        バー.setAttribute("role","region");
        バー.setAttribute("aria-label",位置===0?"現在のC#の横スクロール":"下書きのC#の横スクロール");
        const 幅=document.createElement("span");
        バー.append(幅);
        下段.append(バー);
        let 反映済み=バー.scrollLeft;
        const 本文位置を反映=()=>{
            バー.scrollLeft=ビュー.scrollDOM.scrollLeft;
            反映済み=バー.scrollLeft;
        };
        バー.addEventListener("scroll",()=>{
            if(バー.scrollLeft!==反映済み)ビュー.scrollDOM.scrollLeft=バー.scrollLeft;
        },設定);
        ビュー.scrollDOM.addEventListener("scroll",本文位置を反映,設定);
        return {ビュー,バー,幅,本文位置を反映};
    });
    let 測定=0;
    const 更新する=()=>{
        if(測定)return;
        測定=requestAnimationFrame(()=>{
            測定=0;
            for(const {ビュー,バー,幅,本文位置を反映} of ペイン){
                const 横=ビュー.scrollDOM;
                const 超過=横.scrollWidth-横.clientWidth;
                バー.dataset.超過=String(超過>0);
                バー.tabIndex=超過>0?0:-1;
                幅.style.width=(バー.clientWidth+超過)+"px";
                本文位置を反映();
            }
        });
    };
    const 寸法=new ResizeObserver(更新する);
    const 内容=new MutationObserver(更新する);
    for(const {ビュー} of ペイン){
        寸法.observe(ビュー.scrollDOM);
        寸法.observe(ビュー.contentDOM);
        内容.observe(ビュー.contentDOM,{childList:true,subtree:true});
    }
    縦.addEventListener("scroll",更新する,設定);
    const ホイールを解除=コードのホイール操作(ホスト,イベント=>{
        const 側=ペイン.find(({ビュー,バー})=>ビュー.dom.contains(イベント.target)||バー.contains(イベント.target));
        return [側?.ビュー.scrollDOM,縦];
    });
    更新する();

    let ドラッグ;
    const 終了する=()=>{
        if(!ドラッグ)return;
        const ID=ドラッグ.ID;
        ドラッグ=undefined;
        delete 縦.dataset.比較ドラッグ;
        if(縦.hasPointerCapture(ID))縦.releasePointerCapture(ID);
    };
    const 制御キー=イベント=>{
        縦.dataset.比較つかむ=String(イベント.ctrlKey);
        if(!イベント.ctrlKey)終了する();
    };
    document.addEventListener("keydown",制御キー,設定);
    document.addEventListener("keyup",制御キー,設定);
    window.addEventListener("blur",()=>{終了する();delete 縦.dataset.比較つかむ;},設定);
    縦.addEventListener("pointerdown",イベント=>{
        if(!イベント.ctrlKey||イベント.button!==0||イベント.target.closest("button,a,.cm-tooltip"))return;
        const ビュー=ペイン.find(({ビュー})=>ビュー.contentDOM.contains(イベント.target))?.ビュー;
        if(!ビュー)return;
        const 横=ビュー.scrollDOM;
        ドラッグ={ID:イベント.pointerId,横,X:イベント.clientX,Y:イベント.clientY,左:横.scrollLeft,上:縦.scrollTop};
        縦.dataset.比較ドラッグ="true";
        縦.setPointerCapture(イベント.pointerId);
        イベント.preventDefault();
        イベント.stopImmediatePropagation();
    },{...設定,capture:true});
    縦.addEventListener("pointermove",イベント=>{
        制御キー(イベント);
        if(ドラッグ?.ID!==イベント.pointerId)return;
        ドラッグ.横.scrollLeft=ドラッグ.左+ドラッグ.X-イベント.clientX;
        縦.scrollTop=ドラッグ.上+ドラッグ.Y-イベント.clientY;
    },設定);
    for(const 種類 of ["pointerup","pointercancel","lostpointercapture"]){
        縦.addEventListener(種類,イベント=>{if(ドラッグ?.ID===イベント.pointerId)終了する();},設定);
    }
    return ()=>{
        for(const {ビュー} of ペイン)gutterSelection.get(ビュー)?.end();
        ホイールを解除();
        終了する();
        操作.abort();
        寸法.disconnect();
        内容.disconnect();
        cancelAnimationFrame(測定);
        下段.remove();
    };
}

export function mount(root, host, dotnet) {
    let merge, path, closingRequest, destroyed = false, active;
    const コピー本文 = {a: null, b: null};
    let ビルド用コピー = false;
    let leftLine, rightLine, 比較スクロールを解除, 比較元なし, 未変更を折りたたむ;
    const 折りたたみ設定 = fold => fold ? {margin: 3, minSize: 4} : undefined;
    let 参照強調 = [], 解析範囲版 = 0;
    function シンボルを初期化(view, draft) {
        const file = path;
        if (!file.toLowerCase().endsWith('.cs')) return null;
        return コードシンボルを強調(() => {
            const 選択 = view.state.selection.main;
            return !destroyed && view.hasFocus && !view.composing && 選択.empty
                ? {文書: view.state.doc, 位置: 選択.head, 版: 解析範囲版} : null;
        }, async 値 => {
            if (path !== file || view.state.doc !== 値.文書 || !view.hasFocus || view.state.selection.main.head !== 値.位置) return null;
            return 解析を依頼('SymbolsV', file, 値.位置, draft);
        }, 値 => {
            const 範囲 = 値?.ranges.filter(({from,to}) => from >= 0 && from < to && to <= view.state.doc.length) ?? [];
            view.dispatch({effects: シンボル表示を設定.of(Decoration.set(範囲.map(({from,to}) =>
                Decoration.mark({class: 'コードシンボル ' + (from === 値.active.from ? 'キャレットのシンボル' : '参照先のシンボル')}).range(from,to)),true))});
        });
    }
    function シンボルを更新(update) {
        if (!update.docChanged && !update.selectionSet && !update.focusChanged) return;
        queueMicrotask(() => {
            if (update.view === merge?.a) 参照強調[0]?.更新();
            if (update.view === merge?.b) 参照強調[1]?.更新();
        });
    }
    // 編集は全文ではなく変更だけを、入力が止まったとき(続けて打つときも1秒以内)・入力欄を離れたとき・問い合わせの直前にまとめて送る。
    // 補完などの問い合わせは、本文の代わりに、サーバーが update で渡した版番号と位置だけを送る。サーバーの版と合わないときは答えない。
    let bundle = null, bundleTimer = 0, bundleFirst = 0;
    const 編集の待ち = 250, 編集の上限 = 1000;
    function 版を得る() {
        編集をまとめて送る();
        return active.version + active.pending;
    }
    async function 解析を依頼(method, file, ...args) {
        const session = active, scope = 解析範囲版, doc = merge.b.state.doc;
        const version = 版を得る();
        if (session.pending) await session.sent;
        if (destroyed || active !== session || session.rejected || session.version !== version ||
            scope !== 解析範囲版 || merge.b.state.doc !== doc || file !== path) return null;
        const result = await dotnet.invokeMethodAsync(method, file, version, ...args);
        return !destroyed && active === session && scope === 解析範囲版 && merge.b.state.doc === doc ? result : null;
    }
    function 編集を予約() {
        if (!bundle) return;
        const now = performance.now();
        if (!bundleFirst) bundleFirst = now;
        clearTimeout(bundleTimer);
        bundleTimer = setTimeout(() => {
            if (merge?.b?.composing) { 編集を予約(); return; }
            編集をまとめて送る();
        }, Math.max(composingRetry, Math.min(編集の待ち, bundleFirst + 編集の上限 - now)));
    }
    const composingRetry = 50;
    function 編集をまとめて送る() {
        clearTimeout(bundleTimer);
        bundleTimer = 0; bundleFirst = 0;
        if (!bundle) return;
        const {changes, session, file} = bundle;
        bundle = null;
        if (destroyed || session.rejected || !merge) {
            if (!session.pending) 編集の完了(session);
            return;
        }
        const list = [];
        changes.iterChanges((from, to, _fromAfter, _toAfter, text) => list.push({from, to, insert: text.toString()}));
        if (!list.length) {
            if (!session.pending) 編集の完了(session);
            return;
        }
        const next = merge.b.state.doc;
        const nextRanges = merge.b.state.field(editableRanges);
        const baseVersion = session.version + session.pending;
        session.pending++;
        const send = async () => {
            try {
                // 先の差分が拒否されたとき、同じ番号の別の本文に後続差分を適用しない。
                if (session.rejected || session.version !== baseVersion || destroyed ||
                    !await dotnet.invokeMethodAsync("EditV", file, baseVersion, list)) {
                    session.rejected = true;
                    return;
                }
                session.version = baseVersion + 1;
                // CodeMirror の不変文書を保持し、照合・復元が必要な場合だけ全文に展開する。
                session.doc = next;
                session.ranges = nextRanges;
            } catch (error) {
                session.rejected = true;
                if (!destroyed) console.error("比較エディターの変更を送信できませんでした。",error);
            }
            finally {
                session.pending--;
                if (!session.pending && !bundle) 編集の完了(session);
            }
        };
        session.sent = session.pending === 1 ? send() : session.sent.then(send);
    }
    function 下書きを反映(version, after, ranges, currentText) {
        const versionChanged = version !== active.version;
        active.version = version;
        active.ranges = ranges;
        replace(merge.b, after, ranges, versionChanged, currentText);
        active.doc = merge.b.state.doc;
    }
    function 編集の完了(session) {
        if (active !== session || destroyed || !merge) return;
        const latest = session.latest;
        session.latest = null;
        const rejected = session.rejected;
        session.要確認 = rejected;
        session.rejected = false;
        // 本文の版が同じでも、編集中に編集可能範囲だけが変わることがある。
        if (latest && latest.version > session.version) {
            下書きを反映(latest.version, latest.after, latest.ranges);
            return;
        }
        const sameVersion = latest?.version === session.version;
        if (!sameVersion && !rejected) return;
        const accepted = session.doc.toString();
        const matched = sameVersion && latest.after === accepted;
        if (!matched && !rejected) return;
        // 受理された文書を表示中なら、照合した全文をもう一度組み立てない。
        const currentText = merge.b.state.doc === session.doc ? accepted : undefined;
        下書きを反映(session.version, accepted, matched ? latest.ranges : session.ranges, currentText);
    }
    async function 入力を確定() {
        if (destroyed || !merge || merge.b.composing) return false;
        const session = active;
        const doc = merge.b.state.doc, scope = 解析範囲版;
        // 同時に始まった別の確認が拒否の印を消しても、この操作は進めない。
        const 要確認 = session.要確認;
        編集をまとめて送る();
        const sent = session.sent;
        await sent;
        if (destroyed || active !== session || sent !== session.sent || bundle || merge.b.composing) return false;
        const confirmed = !要確認 && !session.要確認 && 解析範囲版 === scope && merge.b.state.doc === doc;
        session.要確認 = false;
        return confirmed;
    }
    let frame = 0;
    let signatureRequest, repair;
    let scrollToDiagnostic = true;
    const signatures = document.createElement("div");
    signatures.className = "比較署名";
    signatures.hidden = true;
    signatures.setAttribute("role", "status");
    root.append(signatures);

    const fixes = document.createElement("section");
    fixes.className = "比較修正候補";
    fixes.setAttribute("aria-label", "コードの修正候補");
    fixes.hidden = true;
    root.append(fixes);
    // ポインター操作中もエディターにフォーカスを残す。
    fixes.addEventListener("mousedown", event => event.preventDefault());
    function closeFixes() {
        if (!repair) return false;
        repair = undefined;
        fixes.hidden = true;
        fixes.replaceChildren();
        return true;
    }
    function closeOutside(event) {
        if (repair && !fixes.contains(event.target)) closeFixes();
    }
    document.addEventListener("pointerdown", closeOutside, true);
    function applyFix() {
        const current = repair;
        const fix = current?.items?.[current.index];
        if (!fix || current.view.state.doc !== current.doc || !rangeAt(current.view.state, fix.start, fix.start + fix.length)) return false;
        closeFixes();
        current.view.dispatch({changes: {from: fix.start, to: fix.start + fix.length, insert: fix.insert},
            selection: {anchor: fix.start + fix.insert.length}, scrollIntoView: true,
            userEvent: "input.complete", annotations: isolateHistory.of("full")});
        return true;
    }
    function renderFixes() {
        if (!repair) return;
        const current = repair;
        fixes.replaceChildren();
        if (current.notice || !current.items?.length) {
            const status = document.createElement("div");
            status.setAttribute("role", "status");
            status.textContent = current.notice ?? (current.items === undefined ? "修正候補を確認中…" : "適用できる修正候補がありません。");
            fixes.append(status);
        } else {
            const choices = current.choices = document.createElement("div");
            choices.setAttribute("role", "listbox");
            choices.setAttribute("aria-label", "修正候補");
            current.items.forEach((item, index) => {
                const option = document.createElement("div");
                option.setAttribute("role", "option");
                option.textContent = item.title;
                option.addEventListener("click", () => selectFix(index));
                choices.append(option);
            });
            const preview = document.createElement("div");
            preview.className = "比較修正差分";
            const section = label => {
                const group = document.createElement("div");
                const caption = document.createElement("small");
                caption.textContent = label;
                const code = document.createElement("pre");
                group.append(caption, code);
                preview.append(group);
                return code;
            };
            current.before = section("変更前");
            current.after = section("変更後");
            const apply = document.createElement("button");
            apply.type = "button";
            apply.className = "控えめボタン";
            apply.textContent = "修正を適用";
            apply.addEventListener("click", applyFix);
            fixes.append(choices, preview, apply);
            selectFix(0);
            return;
        }
        positionFixes();
    }
    function selectFix(index) {
        const current = repair;
        if (!current?.choices || current.index === index) return;
        const options = current.choices.children;
        options[current.index]?.setAttribute("aria-selected", "false");
        current.index = index;
        options[index].setAttribute("aria-selected", "true");
        const item = current.items[index];
        current.before.textContent = item.before;
        current.after.textContent = item.after;
        positionFixes();
        options[index].scrollIntoView({block: "nearest", container: "nearest"});
    }
    function positionFixes() {
        if (!repair) return;
        const at = repair.view.coordsAtPos(repair.position);
        const box = root.getBoundingClientRect();
        const pane = repair.view.scrollDOM.getBoundingClientRect();
        fixes.hidden = !at || at.bottom < pane.top || at.top > pane.bottom || at.left < pane.left || at.left > pane.right;
        if (fixes.hidden) return;
        fixes.style.left = Math.max(0, Math.min(at.left - box.left, box.width - fixes.offsetWidth)) + "px";
        const top = at.bottom + fixes.offsetHeight + 6 <= window.innerHeight || at.top < fixes.offsetHeight + 6
            ? at.bottom + 6 : at.top - fixes.offsetHeight - 6;
        fixes.style.top = (top - box.top) + "px";
    }
    function moveFix(step) {
        if (!repair?.items?.length || fixes.hidden) return false;
        selectFix((repair.index + step + repair.items.length) % repair.items.length);
        return true;
    }
    function requestFixes(view) {
        const {doc, selection} = view.state;
        const position = selection.main.head;
        if (view.composing || !rangeAt(view.state, position)) return false;
        closeCompletion(view);
        hideSignature();
        const file = path;
        const current = repair = {view, doc, position, index: -1};
        renderFixes();
        void (async () => {
            try {
                const items = await 解析を依頼("QuickFixesV", file, position);
                if (repair !== current || view.state.doc !== doc) return;
                if (items) current.items = items.filter(fix => rangeAt(view.state, fix.start, fix.start + fix.length));
                else current.notice = "修正候補を取得できませんでした。本文を確認して Ctrl+. で再取得してください。";
            } catch (error) {
                if (repair !== current) return;
                console.error("修正候補の取得に失敗しました。", error);
                current.notice = "修正候補を取得できませんでした。接続を確認して Ctrl+. で再取得してください。";
            }
            renderFixes();
        })();
        return true;
    }
    const identifier = /[\p{ID_Continue}@]/u;
    const hover = draft => hoverTooltip(async (view, position, side) => {
        const doc = view.state.doc;
        const at = side < 0 ? position - 1 : position;
        if (at < 0 || !identifier.test(doc.sliceString(at, at + 1))) return null;
        const file = path;
        try {
            const hint = await 解析を依頼("HoverV", file, at, draft);
            if (!hint || destroyed || file !== path || view.state.doc !== doc) return null;
            return {pos: hint.start, end: hint.start + hint.length, above: true, create() {
                const dom = document.createElement("div");
                dom.className = "比較識別子ヒント";
                if (hint.declaration) {
                    const line = document.createElement("div");
                    if (hint.kind) {
                        const icon = document.createElement("span");
                        icon.className = `cm-completionIcon cm-completionIcon-${iconTypes[hint.kind] ?? hint.kind.toLowerCase()}`;
                        icon.setAttribute("aria-hidden", "true");
                        line.append(icon);
                    }
                    const code = document.createElement("code");
                    code.textContent = hint.declaration;
                    line.append(code);
                    dom.append(line);
                }
                if (hint.explanation) {
                    const explanation = document.createElement("div");
                    explanation.textContent = hint.explanation;
                    dom.append(explanation);
                }
                return {dom};
            }};
        } catch { return null; }
    }, {hideOnChange: true});

    function replace(editor, text, ranges, versionChanged, old = editor.state.doc.toString()) {
        const effects = [];
        if (ranges !== undefined) {
            const current = editor.state.field(editableRanges);
            if (old !== text || current.length !== ranges.length ||
                current.some(([from, to], i) => from !== ranges[i][0] || to !== ranges[i][1])) {
                effects.push(setRanges.of(ranges));
            }
            // 左側の公開版や編集可能範囲だけが変わっても、旧条件で解析した候補は使えない。
            if (versionChanged || effects.length) {
                解析範囲版++;
                定義メニューを閉じる();
                移動待機?.abort();
                closeFixes();
                hideSignature();
                cancelClosing();
                closeCompletion(editor);
                if (editor.state.field(closing)) effects.push(setClosing.of(null));
            }
            const readOnly = !ranges.length;
            if (editor.state.readOnly !== readOnly) effects.push(editable.reconfigure(EditorState.readOnly.of(readOnly)));
        }
        if (old === text) {
            if (effects.length) editor.dispatch({effects});
            return;
        }
        let start = 0;
        while (start < Math.min(old.length, text.length) && old[start] === text[start]) start++;
        let tail = 0;
        while (tail < Math.min(old.length, text.length) - start && old[old.length - tail - 1] === text[text.length - tail - 1]) tail++;
        editor.dispatch({changes: {from: start, to: old.length - tail, insert: text.slice(start, text.length - tail)}, effects, filter: false,
            annotations: [Transaction.addToHistory.of(false), Transaction.remote.of(true)]});
    }
    const filter = EditorState.changeFilter.of(transaction => {
        if (!transaction.docChanged || transaction.annotation(Transaction.remote)) return true;
        let allowed = true;
        transaction.changes.iterChanges((from, to) => { if (!rangeAt(transaction.startState, from, to)) allowed = false; });
        return allowed;
    });
    const lockOutside = EditorView.decorations.of(view => {
        const decorations = [];
        const ranges = view.state.field(editableRanges);
        let lastFrom = -1;
        for (const visible of view.visibleRanges) {
            const first = view.state.doc.lineAt(visible.from).number;
            const last = view.state.doc.lineAt(visible.to).number;
            for (let no = first; no <= last; no++) {
                const line = view.state.doc.line(no);
                if (line.from <= lastFrom) continue;
                lastFrom = line.from;
                const bodies = ranges.filter(([from, to]) => line.to >= from && line.from <= to);
                if (!bodies.length) {
                    decorations.push(locked.range(line.from));
                    continue;
                }
                if (bodies.some(([from, to]) => from <= line.from && to >= line.to)) {
                    decorations.push(writable.range(line.from));
                    continue;
                }
                let position = line.from;
                for (const [from, to] of bodies) {
                    if (position < from) decorations.push(lockedText.range(position, from));
                    if (Math.max(position, from) < Math.min(to, line.to)) {
                        decorations.push(writableText.range(Math.max(position, from), Math.min(to, line.to)));
                    }
                    position = Math.max(position, to);
                }
                if (position < line.to) decorations.push(lockedText.range(position, line.to));
            }
        }
        return Decoration.set(decorations, true);
    });

    // 変換中の読みを問い合わせると、確定後もその候補待ちになり、確定語の候補が出ない。
    const 変換時の補完 = EditorView.domEventObservers({
        compositionstart(_event, view) {
            closeCompletion(view);
        },
        compositionend(event, view) {
            if (!event.data) return;
            queueMicrotask(() => {
                if (destroyed || merge?.b !== view || !view.hasFocus || view.compositionStarted) return;
                const {head, empty} = view.state.selection.main;
                if (empty && rangeAt(view.state, head) && /[\p{L}\p{N}_]$/u.test(view.state.sliceDoc(Math.max(0, head - 2), head))) {
                    startCompletion(view);
                }
            });
        }
    });
    async function complete(context) {
        if (merge?.b.compositionStarted || !rangeAt(context.state, context.pos)) return null;
        const word = context.matchBefore(/[@\p{L}\p{N}_]+/u);
        if (!context.explicit && !word && !context.matchBefore(/(?:\.|::)$/)) return null;
        const file = path;
        try {
            const result = await 解析を依頼("CompleteV", file, context.pos);
            if (destroyed || context.aborted || path !== file || !result ||
                !rangeAt(context.state, result.start, result.start + result.length)) return null;
            if (!result.items.length) {
                const view = merge?.b;
                if (!repair && result.unavailableReason && (context.explicit || context.matchBefore(/(?:\.|::)$/)) &&
                    view?.hasFocus && view.state.doc === context.state.doc && view.state.selection.main.head === context.pos) {
                    repair = {view, doc: view.state.doc, position: context.pos, notice: result.unavailableReason};
                    renderFixes();
                }
                return null;
            }
            return {from: result.start, to: result.start + result.length, filter: false,
                options: result.items.map((item, index) => ({
                    label: item.insertText, kind: item.kind, type: iconTypes[item.kind] ?? item.kind.toLowerCase(), detail: item.displayText,
                    doc: context.state.doc, position: context.pos, end: result.start + result.length, start: result.start,
                    startsOtherGroup: !item.declaredProperty && index > 0 && result.items[index - 1].declaredProperty
                }))};
        } catch (error) { return null; }
    }
    function acceptClosing(view, character) {
        const preview = view.state.field(closing);
        if (!preview || view.composing || !view.hasFocus || (character && (preview.tabOnly || preview.text[0] !== character))) return false;
        view.dispatch({changes: {from: preview.position, to: preview.position + preview.existing, insert: preview.insert ?? preview.text},
            selection: {anchor: preview.position + (preview.advance ?? preview.text.length)}, userEvent: "input.complete", annotations: isolateHistory.of("full")});
        return true;
    }
    let 明示選択=null, 生成した対=null;
    function 入力操作を適用(view,変更) {
        if (!変更||!rangeAt(view.state,変更.開始,変更.終了)) return false;
        const ヘッド=変更.ヘッド??変更.アンカー;
        const 終端=変更.終了+変更.挿入.length-(変更.終了-変更.開始);
        if (Math.max(変更.アンカー,ヘッド)>終端&&
            !rangeAt(view.state,変更.終了,変更.終了+Math.max(変更.アンカー,ヘッド)-終端)) return false;
        const changes=変更.開始===変更.終了&&!変更.挿入?undefined:{from:変更.開始,to:変更.終了,insert:変更.挿入};
        view.dispatch({changes,selection:{anchor:変更.アンカー,head:ヘッド},userEvent:"input.complete",
            annotations:isolateHistory.of("full")});
        生成した対=変更.対?{対:変更.対,文書:view.state.doc}:null;
        return true;
    }
    function 候補選択を移動(view,下か) {
        if (!moveCompletionSelection(下か)(view)) return false;
        明示選択=selectedCompletion(view.state);
        return true;
    }
    const commit = EditorView.inputHandler.of((view, from, to, text) => {
        if (view.composing||view.compositionStarted||!rangeAt(view.state,from,to)||text.length!==1) return false;
        const 本文=view.state.doc;
        if (from!==to) return 入力操作を適用(view,対の入力(本文,from,to,text));
        const completion = completionStatus(view.state) === "active" ? selectedCompletion(view.state) : null;
        const member = completion?.doc === view.state.doc && completion.position === from &&
            ["Property", "Field"].includes(completion.kind) &&
            view.state.sliceDoc(Math.max(0, completion.start - 1), completion.start) === "." &&
            rangeAt(view.state, completion.start, completion.end);
        const memberClose = text === ")" && member;
        if (!memberClose && acceptClosing(view, text)) return true;
        if (completion?.doc===view.state.doc&&completion.position===from&&(text!==')'||memberClose)) {
            const 変更=候補の編集(本文,{開始:completion.start,終了:completion.end,位置:from,
                名前:completion.label,種類:completion.kind},text,completion===明示選択);
            if (入力操作を適用(view,変更)) {
                if (text==='.'||text===':') startCompletion(view);
                return true;
            }
        }
        return 入力操作を適用(view,対の入力(本文,from,to,text));
    });

    function cancelClosing() {
        clearTimeout(closingRequest?.timer);
        closingRequest = undefined;
    }
    function requestClosing(view, apply) {
        cancelClosing();
        const {doc, selection} = view.state;
        const position = selection.main.head;
        const file = path;
        if (!view.hasFocus || !selection.main.empty || !rangeAt(view.state, position) || view.composing) return;
        // 自動プレビューと明示的な確定は同じ位置に対する要求。新しい操作だけが結果を使う。
        const current = closingRequest = {apply};
        const run = async () => {
            try {
                const result = await 解析を依頼("ClosingV", file, position);
                if (closingRequest !== current || !result || destroyed || path !== file || !view.hasFocus || view.composing ||
                    view.state.doc !== doc || view.state.selection !== selection || !rangeAt(view.state, position, position + result.existing)) return;
                apply(view, position, result);
            } catch (error) {
                if (closingRequest === current) console.error("比較欄の閉じ記号を取得できませんでした。", error);
            } finally {
                if (closingRequest === current) closingRequest = undefined;
            }
        };
        if (apply === previewClosing) current.timer = setTimeout(run, 110);
        else void run();
    }
    function previewClosing(view, position, result) {
        view.dispatch({effects: setClosing.of({...result, position})});
    }
    function insertClosing(view, position, result) {
        入力操作を適用(view,{開始:position,終了:position+result.existing,挿入:result.insert??result.text,
            アンカー:position+(result.advance??result.text.length)});
    }

    function drawDiagnostics() {
        frame = 0;
        positionSignature();
        positionFixes();
        if (!merge) return;
        const clip = merge.b.scrollDOM.getBoundingClientRect();
        const clipParent = root.querySelector(".比較スクロール").getBoundingClientRect();
        const vertical = host.querySelector(".cm-mergeView").getBoundingClientRect();
        const clipBounds = { top: Math.max(clip.top, vertical.top), bottom: Math.min(clip.bottom, vertical.bottom),
            left: Math.max(clip.left, clipParent.left), right: Math.min(clip.right, clipParent.right) };
        診断を結ぶ(root, clipBounds, bubble => {
            const span = 診断位置(bubble, merge.b.state.doc.length);
            if (!span) return [];
            const [start, end] = span;
            if (折りたたみ範囲(merge.b, start)) return [];
            const a = merge.b.coordsAtPos(start, 1);
            if (!a) return [];
            const sameLine = merge.b.state.doc.lineAt(start).number === merge.b.state.doc.lineAt(end).number;
            const b = sameLine ? merge.b.coordsAtPos(end, -1) : null;
            return [{ left: a.left, right: b?.right ?? a.right, top: a.top, bottom: a.bottom }];
        });
    }
    function scheduleDraw() {
        if (!frame && !destroyed) frame = requestAnimationFrame(drawDiagnostics);
    }
    const resize = new ResizeObserver(scheduleDraw);
    resize.observe(root);
    root.addEventListener("scroll", scheduleDraw, true);

    function positionSignature() {
        if (!merge || !signatureRequest?.ready || !merge.b.hasFocus) {
            signatures.hidden = true;
            return;
        }
        const caret = merge.b.coordsAtPos(signatureRequest.position);
        const pane = merge.b.scrollDOM.getBoundingClientRect();
        const scroll = host.closest(".比較スクロール").getBoundingClientRect();
        if (!caret || caret.left < pane.left || caret.left > Math.min(pane.right, scroll.right) ||
            caret.bottom < scroll.top || caret.top > scroll.bottom) {
            signatures.hidden = true;
            return;
        }
        const box = root.getBoundingClientRect();
        signatures.hidden = false;
        signatures.style.left = Math.max(0, Math.min(caret.left - box.left, box.width - signatures.offsetWidth)) + "px";
        const list = merge.b.dom.querySelector(".cm-tooltip-autocomplete")?.getBoundingClientRect()
            ?? document.getElementById(merge.b.contentDOM.getAttribute("aria-controls"))?.getBoundingClientRect();
        const below = list && list.bottom <= caret.top + 2;
        signatures.style.transform = below ? "none" : "translateY(-100%)";
        signatures.style.top = (below ? caret.bottom - box.top + 6 : caret.top - box.top - 6) + "px";
    }

    function hideSignature() {
        clearTimeout(signatureRequest?.timer);
        signatureRequest = undefined;
        signatures.hidden = true;
    }

    function refreshSignature(view) {
        hideSignature();
        if (!view.hasFocus || repair || view.compositionStarted) return;
        const position = view.state.selection.main.head;
        const range = rangeAt(view.state, position);
        const doc = view.state.doc;
        if (!range || !doc.sliceString(range[0], position).includes("(")) return;
        const file = path;
        const current = signatureRequest = {position};
        current.timer = setTimeout(async () => {
            try {
                const hints = await 解析を依頼("SignatureV", file, position);
                if (signatureRequest !== current) return;
                if (destroyed || repair || path !== file || !view.hasFocus || view.state.selection.main.head !== position || view.state.doc !== doc || !hints?.length) {
                    hideSignature();
                    return;
                }
                signatures.replaceChildren();
                for (const hint of hints) {
                    const line = document.createElement("div");
                    line.append(hint.type + "(");
                    hint.parameters.forEach((parameter, index) => {
                        if (index > 0) line.append(", ");
                        const label = document.createElement(index === hint.activeParameter ? "strong" : "span");
                        label.textContent = parameter;
                        line.append(label);
                    });
                    line.append(")");
                    signatures.append(line);
                }
                if (hints.some(hint => hint.fromReturnType)) {
                    const note = document.createElement("div");
                    note.textContent = "ビューの戻り型からの候補";
                    signatures.append(note);
                }
                current.ready = true;
                positionSignature();
            } catch (error) {
                if (signatureRequest !== current) return;
                hideSignature();
                console.error("比較欄の引数案内を取得できませんでした。", error);
            }
        }, 180);
    }

    function changed(update) {
        if (update.docChanged || update.selectionSet || update.focusChanged) {
            if (repair && (update.docChanged || update.state.selection.main.head !== repair.position ||
                update.focusChanged && !update.view.hasFocus)) closeFixes();
            refreshSignature(update.view);
            requestClosing(update.view, previewClosing);
            if (update.focusChanged && !update.view.hasFocus && update.state.field(closing)) {
                const editor = update.view;
                requestAnimationFrame(() => {
                    if (!destroyed && merge?.b === editor && !editor.hasFocus) editor.dispatch({effects: setClosing.of(null)});
                });
            }
        }
        scheduleDraw();
        if (update.focusChanged && !update.view.hasFocus) 編集をまとめて送る();
        if (!update.transactions.some(item => item.docChanged && !item.annotation(Transaction.remote))) return;
        // 変更だけをためて、まとめて送る。ためた変更は、最初の本文からの1つの変更に合成する。
        if (bundle && bundle.session === active) bundle.changes = bundle.changes.compose(update.changes);
        else {
            編集をまとめて送る();
            bundle = {changes: update.changes, session: active, file: path};
        }
        編集を予約();
    }

    const 外枠 = host.closest('.比較ソース');
    const 操作終了 = new AbortController();
    const 定義メニュー = document.createElement('div');
    定義メニュー.className = '比較定義メニュー';
    const 定義ボタン = document.createElement('button');
    定義ボタン.type = 'button';
    定義メニュー.append(定義ボタン);
    let 定義要求, 定義連番 = 0;
    function isDefinitionCurrent(number) {
        return !destroyed && 定義要求 != null && 定義要求.番号 === number && 定義要求.ファイル === path &&
            定義要求.文書 === 定義要求.view.state.doc && !active.pending && 定義要求.版 === active.version;
    }
    function 定義メニューを閉じる() {
        定義要求 = undefined;
        定義メニュー.remove();
    }
    host.addEventListener('contextmenu', イベント => {
        if (!merge || !path.toLowerCase().endsWith('.cs')) return;
        const view = [merge.a, merge.b].find(側 => 側.contentDOM.contains(イベント.target));
        if (!view || view.composing) return;
        const キー操作 = イベント.clientX === 0 && イベント.clientY === 0;
        const 座標 = キー操作 ? null : view.posAndSideAtCoords({x: イベント.clientX, y: イベント.clientY});
        const 位置 = キー操作 ? view.state.selection.main.head : 座標?.pos + (座標?.assoc < 0 ? -1 : 0);
        if (!Number.isInteger(位置) || 位置 < 0 || !identifier.test(view.state.doc.sliceString(位置, 位置 + 1))) return;
        イベント.preventDefault();
        const 表示枠 = host.closest('[data-definition-label]');
        定義要求 = {番号: ++定義連番, view, 位置, 文書: view.state.doc, ファイル: path, 下書き: view === merge.b};
        定義ボタン.textContent = 表示枠.dataset.definitionLabel;
        定義ボタン.disabled = false;
        document.body.append(定義メニュー);
        const キャレット = キー操作 && view.coordsAtPos(位置);
        const x = キャレット ? キャレット.left : イベント.clientX;
        const y = キャレット ? キャレット.bottom : イベント.clientY;
        定義メニュー.style.left = `${Math.max(0, Math.min(x, innerWidth - 定義メニュー.offsetWidth))}px`;
        定義メニュー.style.top = `${Math.max(0, Math.min(y, innerHeight - 定義メニュー.offsetHeight))}px`;
        定義ボタン.focus({preventScroll: true});
    }, {signal: 操作終了.signal});
    定義ボタン.addEventListener('click', async () => {
        const 要求 = 定義要求;
        if (!要求) return;
        定義ボタン.disabled = true;
        const {view, 位置, ファイル, 下書き, 番号} = 要求;
        要求.版 = 版を得る();
        await active.sent;
        if (定義要求 !== 要求) return;
        if (!isDefinitionCurrent(番号) || active.rejected || active.要確認) { 定義メニューを閉じる(); return; }
        let 移動先;
        try { 移動先 = await dotnet.invokeMethodAsync('DefinitionV', ファイル, 要求.版, 位置, 下書き, 番号); }
        catch (error) {
            if (!isDefinitionCurrent(番号)) return;
            console.error("定義の取得に失敗しました。", error);
            定義ボタン.textContent = host.closest('[data-definition-label]').dataset.definitionRetry;
            定義ボタン.disabled = false;
            return;
        }
        if (定義要求 !== 要求) return;
        if (!isDefinitionCurrent(番号)) { 定義メニューを閉じる(); return; }
        if (移動先 == null) {
            定義ボタン.textContent = host.closest('[data-definition-label]').dataset.definitionUnavailable;
            return;
        }
        定義メニューを閉じる();
        if (移動先 >= 0 && 移動先 <= view.state.doc.length) コードへ移動(view, 移動先);
    }, {signal: 操作終了.signal});
    document.addEventListener('pointerdown', イベント => {
        if (定義要求 && !定義メニュー.contains(イベント.target)) 定義メニューを閉じる();
    }, {capture: true, signal: 操作終了.signal});
    document.addEventListener('keydown', イベント => {
        if (イベント.key !== 'Escape' || !定義要求) return;
        const {view} = 定義要求;
        定義メニューを閉じる();
        view.focus();
        イベント.preventDefault();
    }, {capture: true, signal: 操作終了.signal});
    let 移動待機;
    function コードへ移動(view, position, end = position, focus = true) {
        移動待機?.abort();
        const 待機 = new AbortController();
        移動待機 = 待機;
        const 縦 = merge.dom;
        const 横 = view.scrollDOM;
        const block = 折りたたみ範囲(view, position);
        if (block) {
            let offset = 0;
            const draft = view === merge.b;
            for (const chunk of getChunks(view.state)?.chunks ?? []) {
                if ((draft ? chunk.fromB : chunk.fromA) > block.from) break;
                offset = draft ? chunk.toA - chunk.toB : chunk.toB - chunk.toA;
            }
            const 相手 = draft ? merge.a : merge.b;
            const 相手位置 = Math.max(0, Math.min(block.from + offset, 相手.state.doc.length));
            const 相手行 = 折りたたみ範囲(相手, 相手位置);
            if (相手行) 相手.dispatch({effects: uncollapseUnchanged.of(相手行.from)});
            view.dispatch({effects: uncollapseUnchanged.of(block.from)});
        }
        if (focus) {
            view.dispatch({selection: {anchor: position, head: end}});
            view.focus();
            コード欄を表示(host);
        }
        const 横位置を読む = () => {
            // CodeMirror は表示領域に近い行だけ DOM に描画する。
            const 座標 = view.coordsAtPos(position);
            return 座標 && 横.scrollLeft + 座標.left - 横.getBoundingClientRect().left - 横.clientWidth / 2;
        };
        const 横に移動 = () => view.requestMeasure({
            key: 待機,
            read: 横位置を読む,
            write(left) {
                if (left == null || 待機.signal.aborted) return;
                コード位置をスクロール(横, {left});
                待機.abort();
            }
        });
        view.requestMeasure({
            read() {
                const 行 = view.lineBlockAt(position);
                const top = 縦.scrollTop + view.documentTop + 行.top - 縦.getBoundingClientRect().top - (縦.clientHeight - 行.height) / 2;
                return {top, left: 横位置を読む()};
            },
            write({top, left}) {
                if (待機.signal.aborted) return;
                if (left == null) {
                    縦.addEventListener('scroll', 横に移動, {signal: 待機.signal});
                    縦.addEventListener('scrollend', 横に移動, {once: true, signal: 待機.signal});
                } else {
                    コード位置をスクロール(横, {left});
                    待機.abort();
                }
                コード位置をスクロール(縦, {top});
            }
        });
        scheduleDraw();
    }
    const revealDiagnostic = (position, end, focus) => コードへ移動(merge.b, position, end, focus);
    外枠.addEventListener('click', イベント => {
        const ボタン = イベント.target.closest('[data-比較コードコピー]');
        if (ボタン && merge) {
            const 側 = ボタン.dataset.比較コードコピー;
            const 文書 = merge[側].state.doc;
            if (!ビルド用コピー) {
                void コードをコピー(ボタン, コピー本文[側] ?? 文書.toString());
                return;
            }
            // ClipboardItem が本文を要求する時点で、同じパスに別の版が表示されている場合がある。
            const 対象 = active, 範囲版 = 解析範囲版;
            const 下書き = 側 === 'b';
            const 照合 = () => {
                if (destroyed || active !== 対象 || 解析範囲版 !== 範囲版 || !ビルド用コピー || merge[側].state.doc !== 文書) {
                    throw new Error('比較中のコードが変わりました。');
                }
            };
            void コードをコピー(ボタン, async () => {
                照合();
                if (下書き) {
                    if (!await 入力を確定()) throw new Error('下書きを確認できませんでした。');
                } else {
                    編集をまとめて送る();
                    if (対象.pending) await 対象.sent;
                }
                照合();
                if (対象.pending || 対象.rejected) throw new Error('比較中の版を確認できませんでした。');
                const 本文 = await dotnet.invokeMethodAsync('BuildCopyV', path, 対象.version, 下書き);
                照合();
                return 本文;
            });
        }
        const 吹き出し = イベント.target.closest('[data-diagnostic-jump]')?.closest('[data-diagnostic-start]');
        const 位置 = merge && 吹き出し && 診断位置(吹き出し, merge.b.state.doc.length);
        if (位置) revealDiagnostic(...位置);
    }, {signal: 操作終了.signal});
    host.addEventListener('keydown', イベント => {
        if (!merge || !全選択キー(イベント)) return;
        const エディター = [merge.a, merge.b].find(側 => 側.contentDOM.contains(イベント.target));
        if (!エディター) return;
        イベント.preventDefault();
        イベント.stopPropagation();
        エディター.dispatch({selection: {anchor: 0, head: エディター.state.doc.length}});
    }, {capture: true, signal: 操作終了.signal});
    const 高さ更新 = () => {
        if (!host.getClientRects().length) return;
        const 二段 = host.closest('.DB定義コード二段');
        if (二段) 二段.style.setProperty('--DB定義コード高さ', `${コードの高さを確保(二段, 340)}px`);
        host.style.setProperty('--比較コード高さ', `${コードの高さを確保(host, 120)}px`);
    };
    const 寸法監視 = new ResizeObserver(高さ更新);
    寸法監視.observe(host);
    window.addEventListener('resize', 高さ更新, {signal: 操作終了.signal});

    return {
        flush: 入力を確定,
        isDefinitionCurrent,
        goTo(position, showFixes = false) {
            if (!merge || position < 0 || position > merge.b.state.doc.length) return;
            revealDiagnostic(position);
            if (showFixes) requestFixes(merge.b);
        },
        goToDefinition(position, draft) {
            const view = draft ? merge?.b : merge?.a;
            if (view && position >= 0 && position <= view.state.doc.length) コードへ移動(view, position);
        },
        update(file, before, after, ranges, noBefore, noAfter, firstLeft = null, firstRight = null, focusDiagnostic = true, version, leftCopy = null, rightCopy = null, buildCopy = false, fold = true) {
            if (destroyed) return;
            if (merge && path === file && version < Math.max(active.version, active.latest?.version ?? 0)) return;
            if (path !== file) 定義メニューを閉じる();
            コピー本文.a = leftCopy;
            コピー本文.b = rightCopy;
            ビルド用コピー = buildCopy;
            const leftNumbers = firstLeft?.join(",");
            const rightNumbers = firstRight?.join(",");
            if (!merge || path !== file) {
                // 別のファイルへ移る前に、ためていた編集を元のファイルの分として送る。
                編集をまとめて送る();
                closeFixes();
                hideSignature();
                cancelClosing();
                for (const 強調 of 参照強調) 強調?.破棄();
                移動待機?.abort();
                比較スクロールを解除?.();
                merge?.destroy();
                leftLine = leftNumbers;
                rightLine = rightNumbers;
                path = file;
                比較元なし = noBefore;
                未変更を折りたたむ = fold;
                active = {pending: 0, rejected: false, 要確認: false, ranges, version, latest: null};
                scrollToDiagnostic = true;
                const 言語 = /\.rel$/iu.test(file) ? " rel" : /\.sql$/iu.test(file) ? " SQL" : "C#";
                const shared = [...共通設定, /\.rel$/iu.test(file) ? REL色 : /\.sql$/iu.test(file) ? SQL色 : CSharp色];
                merge = new MergeView({parent: host, a: {doc: before, extensions: [...shared, hover(false), leftLines.of(numbered(firstLeft)), blocked, EditorState.readOnly.of(true), keymap.of(defaultKeymap), EditorView.updateListener.of(シンボルを更新), EditorView.contentAttributes.of({"aria-label": "現在の公開版の"+言語,tabindex:"0"})]},
                    b: {doc: after, extensions: [...shared, hover(true), rightLines.of(numbered(firstRight)), editableRanges.init(() => ranges), filter, lockOutside, closing,
                        editable.of(EditorState.readOnly.of(!ranges.length)),
                        history(), 変換時の補完, keymap.of([
                            {key: "Tab", run: view => view.state.field(closing)?.tabOnly
                                ? acceptClosing(view) : acceptCompletion(view) || acceptClosing(view)},
                            {key: "Ctrl-.", run: requestFixes},
                            {key: "Ctrl-Shift-Enter",run:view=>{
                                if (view.composing||view.compositionStarted||!view.state.selection.main.empty) return false;
                                if (!acceptClosing(view)) requestClosing(view, insertClosing);
                                return true;
                            }},
                            ...["Ctrl-]","Ctrl-[","Ctrl-/","Ctrl-Shift-f","Ctrl-Alt-j"].map(key=>({key,run:view=>{
                                if (view.composing||view.compositionStarted||view.state.selection.ranges.length!==1) return false;
                                const {from,to}=view.state.selection.main;
                                return 入力操作を適用(view,編集キー(view.state.doc.toString(),from,to,key.replaceAll('-', '+').replace(/[a-z]$/u,文字=>文字.toUpperCase())));
                            }})),
                            {key: "ArrowUp", run: view => moveFix(-1)||候補選択を移動(view,false)},
                            {key: "ArrowDown", run: view => moveFix(1)||候補選択を移動(view,true)},
                            {key: "Enter", run: view => {
                                if (!fixes.hidden&&!repair?.notice) {applyFix();return true;}
                                if (acceptCompletion(view)) return true;
                                if (view.composing||view.compositionStarted||view.state.selection.ranges.length!==1) return false;
                                const {from,to}=view.state.selection.main;
                                return 入力操作を適用(view,改行の入力(view.state.doc.toString(),from,to));
                            }},
                            {key: "Backspace", run: view => {
                                const {empty,head}=view.state.selection.main;
                                if (!empty||view.composing||view.compositionStarted||view.state.selection.ranges.length!==1) return false;
                                const 対=生成した対?.文書===view.state.doc&&生成した対.対.位置===head-1?生成した対.対:null;
                                return 入力操作を適用(view,削除の入力(view.state.doc.toString(),head,対,true));
                            }},
                            {key: "Escape", run: view => {
                                const inserting = closingRequest?.apply === insertClosing;
                                cancelClosing();
                                if (closeFixes() || closeCompletion(view)) return true;
                                // 未表示の閉じ記号だけなら、画面側の Escape 操作も妨げない。
                                if (!inserting && !view.state.field(closing) && !signatureRequest) return false;
                                hideSignature();
                                view.dispatch({effects: setClosing.of(null)});
                                return true;
                            }},
                            ...defaultKeymap, ...historyKeymap]), autocompletion({override: [complete],
                                optionClass: option => option.startsOtherGroup ? "補完候補行 補完区切り" : "補完候補行",
                                addToOptions: [{position: 70, render(option) {
                                    const label = document.createElement("small");
                                    label.textContent = option.kind;
                                    return label;
                                }}]}), commit,
                        EditorView.updateListener.of(changed), EditorView.updateListener.of(シンボルを更新), EditorView.contentAttributes.of({"aria-label": "下書きの"+言語,tabindex:"0"})]},
                    highlightChanges: !noBefore, gutter: true, collapseUnchanged: 折りたたみ設定(fold)});
                active.doc = merge.b.state.doc;
                比較スクロールを解除=比較スクロールを設定(merge,host);
                参照強調 = [シンボルを初期化(merge.a,false), シンボルを初期化(merge.b,true)];
            } else {
                replace(merge.a, before);
                if (active.pending || bundle) {
                    // 送信中・未送信の編集があるときは、本文を置き換えない。返り終えたあとに、サーバーの本文へ合わせる。
                    active.latest = {version, after, ranges};
                } else {
                    下書きを反映(version, after, ranges);
                }
            }
            if (leftLine !== leftNumbers) {
                leftLine = leftNumbers;
                merge.a.dispatch({effects: leftLines.reconfigure(numbered(firstLeft))});
            }
            if (rightLine !== rightNumbers) {
                rightLine = rightNumbers;
                merge.b.dispatch({effects: rightLines.reconfigure(numbered(firstRight))});
            }
            merge.a.dom.classList.toggle("比較側なし", noBefore);
            merge.b.dom.classList.toggle("比較側なし", noAfter);
            if (比較元なし !== noBefore) {
                比較元なし = noBefore;
                merge.reconfigure({highlightChanges: !noBefore});
            }
            if (未変更を折りたたむ !== fold) {
                未変更を折りたたむ = fold;
                merge.reconfigure({collapseUnchanged: 折りたたみ設定(fold)});
            }
            const first = root.querySelector("[data-diagnostic-start]");
            if (first && focusDiagnostic && scrollToDiagnostic && !merge.b.hasFocus) {
                scrollToDiagnostic = false;
                const start = Math.min(Number(first.dataset.diagnosticStart), merge.b.state.doc.length);
                revealDiagnostic(start, start, false);
            }
            for (const 強調 of 参照強調) 強調?.更新();
            scheduleDraw();
        },
        dispose() {
            定義メニューを閉じる();
            操作終了.abort();
            寸法監視.disconnect();
            destroyed = true;
            for (const 強調 of 参照強調) 強調?.破棄();
            移動待機?.abort();
            比較スクロールを解除?.();
            closeFixes();
            fixes.remove();
            document.removeEventListener("pointerdown", closeOutside, true);
            resize.disconnect();
            root.removeEventListener("scroll", scheduleDraw, true);
            cancelAnimationFrame(frame);
            hideSignature();
            cancelClosing();
            signatures.remove();
            merge?.destroy();
        }
    };
}

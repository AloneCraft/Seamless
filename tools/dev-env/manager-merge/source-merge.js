import {Compartment, EditorState, RangeSetBuilder, StateEffect, StateField, Transaction} from "@codemirror/state";
import {Decoration, EditorView, WidgetType, hoverTooltip, keymap, lineNumbers} from "@codemirror/view";
import {defaultKeymap, history, historyKeymap, isolateHistory} from "@codemirror/commands";
import {acceptCompletion, autocompletion, closeCompletion, completionStatus, moveCompletionSelection, selectedCompletion, startCompletion} from "@codemirror/autocomplete";
import {HighlightStyle, StreamLanguage, syntaxHighlighting} from "@codemirror/language";
import {tags} from "@lezer/highlight";
import {csharp} from "@codemirror/legacy-modes/mode/clike";
import {MergeView} from "@codemirror/merge";
import {データフロー表示, 接続行余白} from "./data-flow.js";
import {候補の編集,対の入力,削除の入力,改行の入力,編集キー,行全体の選択} from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/editor-input.js";

const editable = new Compartment();
const leftLines = new Compartment(), rightLines = new Compartment();
const gutterSelection=new WeakMap();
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
            gutter.setPointerCapture(event.pointerId);
            gutterSelection.set(view,{origin,pointer:event.pointerId});
            view.focus();
            selectGutterRange(view,line,origin);
            return true;
        },
        pointermove(view,line,event){
            const selection=gutterSelection.get(view);
            if(selection?.pointer!==event.pointerId)return false;
            selectGutterRange(view,line,selection.origin);
            return true;
        },
        lostpointercapture(view,_line,event){
            if(gutterSelection.get(view)?.pointer===event.pointerId)gutterSelection.delete(view);
            return false;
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
const colors = HighlightStyle.define([
    {tag: [tags.keyword, tags.typeName, tags.bool, tags.null], color: "#2356a7"},
    {tag: tags.comment, color: "#52814a"},
    {tag: tags.string, color: "#9b472c"},
    {tag: tags.number, color: "#784f99"},
    {tag: tags.meta, color: "#865399"}
]);
const shared = [StreamLanguage.define(csharp), syntaxHighlighting(colors), editorTheme, 接続行余白];
const iconTypes = {NamedType: "type", TypeParameter: "type", Field: "property", Local: "variable", Parameter: "variable"};
const blocked = EditorView.decorations.compute(["doc"], state => {
    const decorations = new RangeSetBuilder();
    for (let line = 1; line <= state.doc.lines; line++) decorations.add(state.doc.line(line).from, state.doc.line(line).from, locked);
    return decorations.finish();
});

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
        バー.addEventListener("scroll",()=>{ビュー.scrollDOM.scrollLeft=バー.scrollLeft;},設定);
        ビュー.scrollDOM.addEventListener("scroll",()=>{バー.scrollLeft=ビュー.scrollDOM.scrollLeft;},設定);
        return {ビュー,バー,幅};
    });
    let 測定=0;
    const 更新する=()=>{
        if(測定)return;
        測定=requestAnimationFrame(()=>{
            測定=0;
            for(const {ビュー,バー,幅} of ペイン){
                const 横=ビュー.scrollDOM;
                const 超過=横.scrollWidth-横.clientWidth;
                バー.dataset.超過=String(超過>0);
                バー.tabIndex=超過>0?0:-1;
                幅.style.width=(バー.clientWidth+超過)+"px";
                バー.scrollLeft=横.scrollLeft;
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
        終了する();
        操作.abort();
        寸法.disconnect();
        内容.disconnect();
        cancelAnimationFrame(測定);
        下段.remove();
    };
}

export function mount(root, host, dotnet) {
    const データフロー=データフロー表示(root,host,dotnet,()=>版を得る());
    let merge, path, signatureTimer, closingTimer, destroyed = false, active;
    let leftLine, rightLine, 比較スクロールを解除;
    let editQueue = Promise.resolve();
    // 編集は全文ではなく変更だけを、入力が止まったとき(続けて打つときも1秒以内)・入力欄を離れたとき・問い合わせの直前にまとめて送る。
    // 補完などの問い合わせは、本文の代わりに、サーバーが update で渡した版番号と位置だけを送る。サーバーの版と合わないときは答えない。
    let bundle = null, bundleTimer = 0, bundleFirst = 0;
    const 編集の待ち = 250, 編集の上限 = 1000;
    function 版を得る() {
        編集をまとめて送る();
        return active.expected;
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
        if (!list.length) return;
        const next = merge.b.state.doc.toString();
        const nextRanges = merge.b.state.field(editableRanges);
        const baseVersion = session.expected++;
        session.pending++;
        const sent = (async () => {
            try {
                if (await dotnet.invokeMethodAsync("EditV", file, baseVersion, list)) {
                    if (baseVersion + 1 > session.version) {
                        session.version = baseVersion + 1;
                        session.text = next;
                        session.ranges = nextRanges;
                    }
                } else session.rejected = true;
            } catch (error) { session.rejected = true; }
            finally {
                session.pending--;
                if (!session.pending && !bundle) 編集の完了(session);
            }
        })();
        editQueue = Promise.all([editQueue, sent]).then(() => {});
    }
    // 送った編集がすべて返ったとき。拒否されたときは、最後に受け付けられた本文へ戻す。
    // 返る間にサーバーが別の理由で本文を変えていたとき(update が届いていたとき)は、サーバーの本文に合わせる。
    function 編集の完了(session) {
        if (active !== session || destroyed || !merge) return;
        if (session.rejected) {
            session.rejected = false;
            session.expected = session.version;
            replace(merge.b, session.text, session.ranges);
        }
        const latest = session.latest;
        session.latest = null;
        if (latest && latest.version !== session.expected) {
            session.version = session.expected = latest.version;
            session.text = latest.after;
            session.ranges = latest.ranges;
            replace(merge.b, latest.after, latest.ranges);
        }
    }
    let frame = 0;
    let signaturePosition, repair;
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
        const wasOpen = Boolean(repair);
        repair = undefined;
        fixes.hidden = true;
        return wasOpen;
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
            const button = (label, callback) => {
                const element = document.createElement("button");
                element.type = "button";
                element.className = "控えめボタン";
                element.textContent = label;
                element.addEventListener("click", callback);
                return element;
            };
            current.items.forEach((item, index) => {
                const option = button(item.title, () => { current.index = index; renderFixes(); });
                option.setAttribute("aria-pressed", String(index === current.index));
                fixes.append(option);
            });
            const preview = document.createElement("div");
            preview.className = "比較修正差分";
            const selected = current.items[current.index];
            for (const [label, text] of [["変更前", selected.before], ["変更後", selected.after]]) {
                const group = document.createElement("div");
                const caption = document.createElement("small");
                caption.textContent = label;
                const code = document.createElement("pre");
                code.textContent = text;
                group.append(caption, code);
                preview.append(group);
            }
            fixes.append(preview, button("修正を適用", applyFix));
        }
        positionFixes();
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
        repair.index = (repair.index + step + repair.items.length) % repair.items.length;
        renderFixes();
        return true;
    }
    function requestFixes(view) {
        const {doc, selection} = view.state;
        const position = selection.main.head;
        if (view.composing || !rangeAt(view.state, position)) return false;
        closeCompletion(view);
        signatures.hidden = true;
        clearTimeout(signatureTimer);
        const file = path;
        const current = repair = {view, doc, position, index: 0};
        renderFixes();
        void (async () => {
            try {
                const items = await dotnet.invokeMethodAsync("QuickFixesV", file, 版を得る(), position);
                if (repair !== current || view.state.doc !== doc) return;
                current.items = items?.filter(fix => rangeAt(view.state, fix.start, fix.start + fix.length)) ?? [];
            } catch {
                if (repair !== current) return;
                current.items = [];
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
            const 版 = 版を得る();
            if (destroyed || file !== path || view.state.doc !== doc) return null;
            const hint = await dotnet.invokeMethodAsync("HoverV", file, 版, at, draft);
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

    function replace(editor, text, ranges) {
        const old = editor.state.doc.toString();
        const effects = ranges === undefined ? [] : [setRanges.of(ranges)];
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

    async function complete(context) {
        if (!rangeAt(context.state, context.pos)) return null;
        const word = context.matchBefore(/[@\p{L}\p{N}_]+/u);
        if (!context.explicit && !word && !context.matchBefore(/(?:\.|::)$/)) return null;
        const file = path;
        try {
            const result = await dotnet.invokeMethodAsync("CompleteV", file, 版を得る(), context.pos);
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
        const 本文=view.state.doc.toString();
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

    function refreshClosing(view) {
        clearTimeout(closingTimer);
        const {doc, selection} = view.state;
        const position = selection.main.head;
        const file = path;
        if (!view.hasFocus || !selection.main.empty || !rangeAt(view.state, position) || view.composing) return;
        closingTimer = setTimeout(async () => {
            try {
                const result = await dotnet.invokeMethodAsync("ClosingV", file, 版を得る(), position);
                if (!result || destroyed || path !== file || !view.hasFocus || view.composing ||
                    view.state.doc !== doc || view.state.selection !== selection || !rangeAt(view.state, position, position + result.existing)) return;
                view.dispatch({effects: setClosing.of({...result, position})});
            } catch (error) { /* A disconnected editor has no active preview. */ }
        }, 110);
    }
    async function 文を完成する(view) {
        if (acceptClosing(view)) return;
        const 文書=view.state.doc,位置=view.state.selection.main.head,対象=path;
        try {
            const 結果=await dotnet.invokeMethodAsync("ClosingV",対象,版を得る(),位置);
            if (!結果||destroyed||path!==対象||!view.hasFocus||view.composing||view.state.doc!==文書||view.state.selection.main.head!==位置) return;
            入力操作を適用(view,{開始:位置,終了:位置+結果.existing,挿入:結果.insert??結果.text,
                アンカー:位置+(結果.advance??結果.text.length)});
        } catch (error) { console.error("Closing statement interop failed",error); }
    }

    function drawDiagnostics() {
        frame = 0;
        positionSignature();
        positionFixes();
        const layer = root.querySelector(".コード診断接続");
        if (!merge || !layer) return;
        layer.replaceChildren();
        const base = layer.getBoundingClientRect();
        const clip = merge.b.scrollDOM.getBoundingClientRect();
        const clipParent = root.querySelector(".比較スクロール").getBoundingClientRect();
        const vertical = host.querySelector(".cm-mergeView").getBoundingClientRect();
        for (const bubble of root.querySelectorAll("[data-diagnostic-start]")) {
            const start = Number(bubble.dataset.diagnosticStart);
            const end = Number(bubble.dataset.diagnosticEnd);
            if (start > merge.b.state.doc.length) continue;
            const a = merge.b.coordsAtPos(start, 1);
            const b = merge.b.coordsAtPos(Math.min(end, merge.b.state.doc.length), -1) ?? a;
            if (!a || !b || a.bottom < Math.max(clip.top, vertical.top) || a.top > Math.min(clip.bottom, vertical.bottom) ||
                a.left < Math.max(clip.left, clipParent.left) || a.left > Math.min(clip.right, clipParent.right)) continue;
            const x = a.left - base.left;
            const edge = Math.min(clip.right, clipParent.right) - base.left;
            const sameLine = merge.b.state.doc.lineAt(start).number === merge.b.state.doc.lineAt(Math.min(end, merge.b.state.doc.length)).number;
            const width = Math.min(edge - x, Math.max(5, sameLine ? b.right - a.left : 5));
            if (width <= 0) continue;
            const box = bubble.getBoundingClientRect();
            const underline = Math.min(a.bottom + 2, a.top + merge.b.defaultLineHeight - 1);
            const anchor = Math.min(Math.max(a.left, box.left + 9), box.right - 9) - base.left;
            const below = box.top >= a.bottom;
            const origin = (below ? box.top : box.bottom) - base.top;
            const y = (below ? Math.min(underline + 1, clip.bottom, vertical.bottom) : Math.max(a.top - 2, clip.top, vertical.top)) - base.top;
            const middle = (origin + y) / 2;
            const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
            path.setAttribute("d", "M " + anchor + " " + origin + " C " + anchor + " " + middle + " " + (x + width / 2) + " " + middle + " " + (x + width / 2) + " " + y);
            layer.append(path);
            if (underline < Math.min(clip.bottom, vertical.bottom)) {
                const line = document.createElementNS("http://www.w3.org/2000/svg", "line");
                for (const [key, value] of Object.entries({x1: x, x2: x + width, y1: underline - base.top, y2: underline - base.top})) line.setAttribute(key, value);
                layer.append(line);
            }
        }
    }
    function scheduleDraw() {
        if (!frame && !destroyed) frame = requestAnimationFrame(drawDiagnostics);
    }
    const resize = new ResizeObserver(scheduleDraw);
    resize.observe(root);
    root.addEventListener("scroll", scheduleDraw, true);

    function positionSignature() {
        if (!merge || signaturePosition === undefined || !merge.b.hasFocus) {
            signatures.hidden = true;
            return;
        }
        const caret = merge.b.coordsAtPos(signaturePosition);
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

    function refreshSignature(view) {
        clearTimeout(signatureTimer);
        signaturePosition = undefined;
        signatures.hidden = true;
        if (!view.hasFocus || repair) return;
        const position = view.state.selection.main.head;
        const range = rangeAt(view.state, position);
        const doc = view.state.doc;
        const text = doc.toString();
        const file = path;
        if (!range || !text.slice(range[0], position).includes("(")) return;
        signatureTimer = setTimeout(async () => {
            try {
                const hints = await dotnet.invokeMethodAsync("SignatureV", file, 版を得る(), position);
                if (destroyed || repair || path !== file || !view.hasFocus || view.state.selection.main.head !== position || view.state.doc !== doc || !hints?.length) return;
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
                signaturePosition = position;
                positionSignature();
            } catch (error) { signatures.hidden = true; }
        }, 180);
    }

    function changed(update) {
        if (update.docChanged || update.selectionSet || update.focusChanged) {
            if (repair && (update.docChanged || update.state.selection.main.head !== repair.position ||
                update.focusChanged && !update.view.hasFocus)) closeFixes();
            refreshSignature(update.view);
            refreshClosing(update.view);
            if (update.focusChanged && !update.view.hasFocus && update.state.field(closing)) {
                const editor = update.view;
                requestAnimationFrame(() => {
                    if (!destroyed && merge?.b === editor && !editor.hasFocus) editor.dispatch({effects: setClosing.of(null)});
                });
            }
        }
        scheduleDraw();
        if (update.focusChanged && !update.view.hasFocus) 編集をまとめて送る();
        if (!update.docChanged || update.transactions.every(item => item.annotation(Transaction.remote))) return;
        // 変更だけをためて、まとめて送る。ためた変更は、最初の本文からの1つの変更に合成する。
        if (bundle && bundle.session === active) bundle.changes = bundle.changes.compose(update.changes);
        else {
            編集をまとめて送る();
            bundle = {changes: update.changes, session: active, file: path};
        }
        編集を予約();
    }

    return {
        async flush() { 編集をまとめて送る(); await editQueue; },
        goToFlow(position,draft){
            const view=draft?merge?.b:merge?.a;
            if(!view||position<0||position>view.state.doc.length)return;
            view.dispatch({selection:{anchor:position},effects:EditorView.scrollIntoView(position,{y:"center"})});
            view.focus();
        },
        goTo(position, showFixes = false) {
            if (!merge || position < 0 || position > merge.b.state.doc.length) return;
            const view = merge.b;
            view.dispatch({selection: {anchor: position}, effects: EditorView.scrollIntoView(position, {y: "center"})});
            view.focus();
            if (showFixes) requestFixes(view);
        },
        update(file, before, after, ranges, noBefore, noAfter, firstLeft = null, firstRight = null, focusDiagnostic = true, version) {
            if (destroyed) return;
            const leftNumbers = firstLeft?.join(",");
            const rightNumbers = firstRight?.join(",");
            if (!merge || path !== file) {
                // 別のファイルへ移る前に、ためていた編集を元のファイルの分として送る。
                編集をまとめて送る();
                closeFixes();
                signaturePosition = undefined;
                signatures.hidden = true;
                clearTimeout(closingTimer);
                データフロー.切断();
                比較スクロールを解除?.();
                merge?.destroy();
                leftLine = leftNumbers;
                rightLine = rightNumbers;
                path = file;
                active = {pending: 0, rejected: false, text: after, ranges, version, expected: version, latest: null};
                scrollToDiagnostic = true;
                merge = new MergeView({parent: host, a: {doc: before, extensions: [...shared, hover(false), leftLines.of(numbered(firstLeft)), blocked, EditorState.readOnly.of(true), EditorView.editable.of(false), EditorView.contentAttributes.of({"aria-label": "現在の公開版のC#",tabindex:"0"})]},
                    b: {doc: after, extensions: [...shared, hover(true), rightLines.of(numbered(firstRight)), editableRanges.init(() => ranges), filter, lockOutside, closing,
                        editable.of([EditorState.readOnly.of(!ranges.length), EditorView.editable.of(Boolean(ranges.length))]),
                        history(), keymap.of([
                            {key: "Tab", run: view => view.state.field(closing)?.tabOnly
                                ? acceptClosing(view) : acceptCompletion(view) || acceptClosing(view)},
                            {key: "Ctrl-.", run: requestFixes},
                            {key: "Ctrl-Shift-Enter",run:view=>{
                                if (view.composing||view.compositionStarted||!view.state.selection.main.empty) return false;
                                void 文を完成する(view);return true;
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
                                if (closeFixes()) return true;
                                if (closeCompletion(view)) return true;
                                if (!view.state.field(closing) && signatures.hidden) return false;
                                clearTimeout(closingTimer);
                                clearTimeout(signatureTimer);
                                signaturePosition = undefined;
                                signatures.hidden = true;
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
                        EditorView.updateListener.of(changed), EditorView.contentAttributes.of({"aria-label": "下書きのC#"})]},
                    highlightChanges: true, gutter: true});
                比較スクロールを解除=比較スクロールを設定(merge,host);
            } else {
                replace(merge.a, before);
                if (active.pending || bundle) {
                    // 送信中・未送信の編集があるときは、本文を置き換えない。返り終えたあとに、サーバーの本文へ合わせる。
                    active.latest = {version, after, ranges};
                } else {
                    const editabilityChanged = Boolean(active.ranges.length) !== Boolean(ranges.length);
                    active.text = after;
                    active.ranges = ranges;
                    active.version = active.expected = version;
                    replace(merge.b, after, ranges);
                    if (editabilityChanged) {
                        merge.b.dispatch({effects: editable.reconfigure([EditorState.readOnly.of(!ranges.length), EditorView.editable.of(Boolean(ranges.length))])});
                    }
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
            const first = root.querySelector("[data-diagnostic-start]");
            if (first && focusDiagnostic && scrollToDiagnostic && !merge.b.hasFocus) {
                scrollToDiagnostic = false;
                const start = Math.min(Number(first.dataset.diagnosticStart), merge.b.state.doc.length);
                merge.b.dispatch({effects: EditorView.scrollIntoView(start, {y: "center"})});
            }
            データフロー.更新(merge,file);
            scheduleDraw();
        },
        dispose() {
            destroyed = true;
            データフロー.破棄();
            比較スクロールを解除?.();
            closeFixes();
            fixes.remove();
            document.removeEventListener("pointerdown", closeOutside, true);
            resize.disconnect();
            root.removeEventListener("scroll", scheduleDraw, true);
            cancelAnimationFrame(frame);
            clearTimeout(signatureTimer);
            clearTimeout(closingTimer);
            signatures.remove();
            merge?.destroy();
        }
    };
}

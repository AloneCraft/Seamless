import {Compartment, EditorState, RangeSetBuilder, StateEffect, StateField, Transaction} from "@codemirror/state";
import {Decoration, EditorView, WidgetType, hoverTooltip, keymap, lineNumbers} from "@codemirror/view";
import {defaultKeymap, history, historyKeymap, isolateHistory} from "@codemirror/commands";
import {acceptCompletion, autocompletion, closeCompletion, completionStatus, selectedCompletion, startCompletion} from "@codemirror/autocomplete";
import {HighlightStyle, StreamLanguage, syntaxHighlighting} from "@codemirror/language";
import {tags} from "@lezer/highlight";
import {csharp} from "@codemirror/legacy-modes/mode/clike";
import {MergeView} from "@codemirror/merge";

const editable = new Compartment();
const leftLines = new Compartment(), rightLines = new Compartment();
const numbered = lines => lineNumbers({formatNumber: number => lines ? String(lines[number - 1] ?? "") : String(number)});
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
    ".cm-tooltip-autocomplete > ul > li": { padding: "5px 9px", font: "14px/1.5 system-ui, sans-serif" },
    ".cm-tooltip-autocomplete > ul > li[aria-selected]": { background: "#e7eee8", color: "#263e32", outline: "1px solid #719879", outlineOffset: "-1px" },
    ".cm-tooltip-autocomplete li.補完区切り": { borderTop: "1px solid #cdd8ca" },
    ".cm-completionIcon": { color: "#306958" },
    ".cm-completionDetail, .比較候補種別": { color: "#586557", fontSize: "11px", fontStyle: "normal", marginLeft: "8px" },
    "&.比較側なし .比較固定行": { background: "transparent" }
});
const colors = HighlightStyle.define([
    {tag: [tags.keyword, tags.typeName, tags.bool, tags.null], color: "#2356a7"},
    {tag: tags.comment, color: "#52814a"},
    {tag: tags.string, color: "#9b472c"},
    {tag: tags.number, color: "#784f99"},
    {tag: tags.meta, color: "#865399"}
]);
const shared = [StreamLanguage.define(csharp), syntaxHighlighting(colors), editorTheme];
const iconTypes = {NamedType: "type", TypeParameter: "type", Field: "property", Local: "variable", Parameter: "variable"};
const blocked = EditorView.decorations.compute(["doc"], state => {
    const decorations = new RangeSetBuilder();
    for (let line = 1; line <= state.doc.lines; line++) decorations.add(state.doc.line(line).from, state.doc.line(line).from, locked);
    return decorations.finish();
});

export function mount(root, host, dotnet) {
    let merge, path, signatureTimer, closingTimer, destroyed = false, active;
    let leftLine, rightLine;
    let editQueue = Promise.resolve();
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
                await editQueue;
                if (repair !== current) return;
                const items = await dotnet.invokeMethodAsync("QuickFixes", file, doc.toString(), position);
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
            if (draft) await editQueue;
            if (destroyed || file !== path || view.state.doc !== doc) return null;
            const hint = await dotnet.invokeMethodAsync("Hover", file, doc.toString(), at, draft);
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
            const result = await dotnet.invokeMethodAsync("Complete", file, context.state.doc.toString(), context.pos);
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
    const commit = EditorView.inputHandler.of((view, from, to, text) => {
        if (view.composing || view.compositionStarted || from !== to) return false;
        const completion = completionStatus(view.state) === "active" ? selectedCompletion(view.state) : null;
        const member = completion?.doc === view.state.doc && completion.position === from &&
            ["Property", "Field"].includes(completion.kind) &&
            view.state.sliceDoc(Math.max(0, completion.start - 1), completion.start) === "." &&
            rangeAt(view.state, completion.start, completion.end);
        const memberClose = text === ")" && member;
        if (!memberClose && acceptClosing(view, text)) return true;
        // = は代入・名前付きメンバー・ラムダの入力に使う。選択中の候補を確定しない。
        if (text === ">" && view.state.sliceDoc(Math.max(0, from - 1), from) === "=") return false;
        if (!completion || !/^[+\-*/%&|^<>.,;():\[\]]$/.test(text)) return false;
        const range = rangeAt(view.state, from, to);
        if (!range || !completion || completion.doc !== view.state.doc || completion.position !== from ||
            !rangeAt(view.state, completion.start, completion.end) || completion.start === from && !memberClose) return false;
        if (/^[+\-*/%&|^<>]$/.test(text) && !member) return false;
        if (text === "(" && !["Method", "NamedType"].includes(completion.kind)) return false;
        if (text === "." && ["Method", "Event"].includes(completion.kind)) return false;
        const start = completion.start;
        const existing = view.state.sliceDoc(completion.end, completion.end + 2);
        const reuse = (text === "(" || memberClose) && existing.startsWith(text) && rangeAt(view.state, start, completion.end + 1);
        const insert = completion.label + (text === "(" && !reuse ? "()" : reuse ? "" : text);
        const anchor = start + completion.label.length + 1;
        view.dispatch({changes: {from: start, to: completion.end, insert}, selection: {anchor}, userEvent: "input.complete",
            annotations: isolateHistory.of("full")});
        if (text === "." || text === ":") startCompletion(view);
        return true;
    });

    function refreshClosing(view) {
        clearTimeout(closingTimer);
        const {doc, selection} = view.state;
        const position = selection.main.head;
        const file = path;
        if (!view.hasFocus || !selection.main.empty || !rangeAt(view.state, position) || view.composing) return;
        closingTimer = setTimeout(async () => {
            try {
                const result = await dotnet.invokeMethodAsync("Closing", file, doc.toString(), position);
                if (!result || destroyed || path !== file || !view.hasFocus || view.composing ||
                    view.state.doc !== doc || view.state.selection !== selection || !rangeAt(view.state, position, position + result.existing)) return;
                view.dispatch({effects: setClosing.of({...result, position})});
            } catch (error) { /* A disconnected editor has no active preview. */ }
        }, 110);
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
                const hints = await dotnet.invokeMethodAsync("Signature", file, text, position);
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
        if (!update.docChanged || update.transactions.every(item => item.annotation(Transaction.remote))) return;
        const initial = update.startState.doc.toString();
        const changes = [];
        update.changes.iterChanges((from, to, _fromAfter, _toAfter, text) => {
            changes.push({from, to, insert: text.toString()});
        });
        const session = active;
        const file = path;
        const next = update.state.doc.toString();
        const nextRanges = update.state.field(editableRanges);
        session.pending++;
        editQueue = editQueue.then(async () => {
            try {
                if (!destroyed && !session.rejected) {
                    if (await dotnet.invokeMethodAsync("Edit", file, initial, changes)) {
                        session.text = next;
                        session.ranges = nextRanges;
                    } else session.rejected = true;
                }
            } catch (error) { session.rejected = true; }
            finally {
                session.pending--;
                if (!session.pending && session.rejected && active === session && !destroyed) {
                    replace(merge.b, session.text, session.ranges);
                    session.rejected = false;
                }
            }
        });
    }

    return {
        async flush() { await editQueue; },
        goTo(position, showFixes = false) {
            if (!merge || position < 0 || position > merge.b.state.doc.length) return;
            const view = merge.b;
            view.dispatch({selection: {anchor: position}, effects: EditorView.scrollIntoView(position, {y: "center"})});
            view.focus();
            if (showFixes) requestFixes(view);
        },
        update(file, before, after, ranges, noBefore, noAfter, firstLeft = null, firstRight = null, focusDiagnostic = true) {
            if (destroyed) return;
            const leftNumbers = firstLeft?.join(",");
            const rightNumbers = firstRight?.join(",");
            if (!merge || path !== file) {
                closeFixes();
                signaturePosition = undefined;
                signatures.hidden = true;
                clearTimeout(closingTimer);
                merge?.destroy();
                leftLine = leftNumbers;
                rightLine = rightNumbers;
                path = file;
                active = {pending: 0, rejected: false, text: after, ranges};
                scrollToDiagnostic = true;
                merge = new MergeView({parent: host, a: {doc: before, extensions: [...shared, hover(false), leftLines.of(numbered(firstLeft)), blocked, EditorState.readOnly.of(true), EditorView.editable.of(false), EditorView.contentAttributes.of({"aria-label": "現在の公開版のC#"})]},
                    b: {doc: after, extensions: [...shared, hover(true), rightLines.of(numbered(firstRight)), editableRanges.init(() => ranges), filter, lockOutside, closing,
                        editable.of([EditorState.readOnly.of(!ranges.length), EditorView.editable.of(Boolean(ranges.length))]),
                        history(), keymap.of([
                            {key: "Tab", run: view => view.state.field(closing)?.tabOnly
                                ? acceptClosing(view) : acceptCompletion(view) || acceptClosing(view)},
                            {key: "Ctrl-.", run: requestFixes},
                            {key: "ArrowUp", run: () => moveFix(-1)},
                            {key: "ArrowDown", run: () => moveFix(1)},
                            {key: "Enter", run: () => {
                                if (fixes.hidden || repair?.notice) return false;
                                applyFix();
                                return true;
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
                                optionClass: option => option.startsOtherGroup ? "補完区切り" : "",
                                addToOptions: [{position: 70, render(option) {
                                    const label = document.createElement("small");
                                    label.className = "比較候補種別";
                                    label.textContent = option.kind;
                                    return label;
                                }}]}), commit,
                        EditorView.updateListener.of(changed), EditorView.contentAttributes.of({"aria-label": "下書きのC#"})]},
                    highlightChanges: true, gutter: true});
            } else {
                replace(merge.a, before);
                if (!active.pending) {
                    const editabilityChanged = Boolean(active.ranges.length) !== Boolean(ranges.length);
                    active.text = after;
                    active.ranges = ranges;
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
            scheduleDraw();
        },
        dispose() {
            destroyed = true;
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

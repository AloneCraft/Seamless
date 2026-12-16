import {改行数,行選択を開始} from './editor-input.js';
import {コードをコピー,全選択キー} from './code-operations.js';

const svgNamespace = 'http://www.w3.org/2000/svg';
let markerNumber = 0;

function textRange(code, start, length) {
    if (!Number.isSafeInteger(start) || !Number.isSafeInteger(length) || start < 0 || length < 0) return null;
    const walker = document.createTreeWalker(code, NodeFilter.SHOW_TEXT);
    const range = document.createRange();
    let remaining = start;
    let text = walker.nextNode();
    while (text && remaining >= text.length) {
        remaining -= text.length;
        text = walker.nextNode();
    }
    if (!text) return null;
    range.setStart(text, remaining);
    remaining += length;
    while (text && remaining > text.length) {
        remaining -= text.length;
        text = walker.nextNode();
    }
    if (!text) return null;
    range.setEnd(text, remaining);
    return range;
}

function intersection(a, b) {
    const left = Math.max(a.left, b.left), right = Math.min(a.right, b.right);
    const top = Math.max(a.top, b.top), bottom = Math.min(a.bottom, b.bottom);
    if (left >= right || top >= bottom) return null;
    return { left, right, top, bottom };
}

export function attach(root, callback) {
    const overlay = document.createElementNS(svgNamespace, 'svg');
    overlay.classList.add('計画コード対応線');
    overlay.setAttribute('aria-hidden', 'true');
    root.append(overlay);
    const markerId = 'plan-code-arrow-' + ++markerNumber;
    const definitions = document.createElementNS(svgNamespace, 'defs');
    const marker = document.createElementNS(svgNamespace, 'marker');
    marker.setAttribute('id', markerId);
    marker.setAttribute('viewBox', '0 0 8 8');
    marker.setAttribute('refX', '8');
    marker.setAttribute('refY', '4');
    marker.setAttribute('markerWidth', '6');
    marker.setAttribute('markerHeight', '6');
    marker.setAttribute('orient', 'auto');
    const arrow = document.createElementNS(svgNamespace, 'path');
    arrow.setAttribute('d', 'M 0 0 L 8 4 L 0 8 Z');
    arrow.classList.add('計画コード矢印');
    marker.append(arrow);
    definitions.append(marker);
    const links = document.createElementNS(svgNamespace, 'g');
    overlay.append(definitions, links);
    const lastReveal = new WeakMap();
    const lineAnchors = new WeakMap();
    // スクロールと拡大縮小では同じ文字範囲の座標だけを取り直す。本文の更新時は破棄する。
    const spans = new WeakMap();
    let frame = 0;
    let lineSelection = null;
    function draw() {
        frame = 0;
        const rootBox = root.getBoundingClientRect();
        if (!rootBox.width || !rootBox.height) return;
        links.replaceChildren();
        for (const pane of root.querySelectorAll('.計画コードスクロール[data-plan-span-node]')) {
            const code = pane.querySelector('[data-plan-code]');
            if (!code) continue;
            const start = Number(pane.dataset.planSpanStart), length = Number(pane.dataset.planSpanLength);
            if (!(length > 0)) continue;
            let span = spans.get(code);
            if (!span || span.start !== start || span.length !== length) {
                const range = textRange(code, start, length);
                if (!range) continue;
                span = {start, length, range};
                spans.set(code, span);
            }
            const {range} = span;
            const viewport = pane.getBoundingClientRect();
            const gutter = pane.querySelector('.計画コード行番号')?.getBoundingClientRect();
            const codeWindow = { left: Math.max(viewport.left, gutter?.right ?? viewport.left),
                right: viewport.left + pane.clientWidth, top: viewport.top, bottom: viewport.top + pane.clientHeight };
            if (lastReveal.get(pane) !== pane.dataset.planReveal) {
                lastReveal.set(pane, pane.dataset.planReveal);
                const start = range.getClientRects()[0];
                if (start && (start.top < codeWindow.top || start.bottom > codeWindow.bottom)) pane.scrollTop += start.top - codeWindow.top - 12;
                if (start && (start.left < codeWindow.left || start.left > codeWindow.right)) pane.scrollLeft += start.left - codeWindow.left - 12;
            }
            const phase = pane.closest('[data-plan-phase]');
            const node = phase?.querySelector('[data-ノード-id="' + CSS.escape(pane.dataset.planSpanNode) + '"]');
            const canvas = node?.closest('.計画グラフ画面');
            let from;
            for (const bounds of range.getClientRects()) {
                const rect = intersection(bounds, codeWindow);
                if (!rect) continue;
                from = rect;
                const mark = document.createElementNS(svgNamespace, 'rect');
                mark.setAttribute('x', rect.left - rootBox.left);
                mark.setAttribute('y', rect.top - rootBox.top);
                mark.setAttribute('width', rect.right - rect.left);
                mark.setAttribute('height', rect.bottom - rect.top);
                mark.classList.add('計画コード強調');
                links.append(mark);
            }
            if (!from || !canvas) continue;
            const nodeBox = node.getBoundingClientRect();
            const x2 = (nodeBox.left + nodeBox.right) / 2;
            const y2 = nodeBox.top;
            const bounds = canvas.getBoundingClientRect();
            if (x2 <= bounds.left || x2 >= bounds.right || y2 < bounds.top || y2 >= bounds.bottom) continue;
            const x1 = (from.left + from.right) / 2 - rootBox.left;
            const y1 = from.bottom + 2 - rootBox.top;
            const x = x2 - rootBox.left, y = y2 - rootBox.top - 1;
            const mid = (y1 + y) / 2;
            const path = document.createElementNS(svgNamespace, 'path');
            path.setAttribute('d', `M ${x1} ${y1} C ${x1} ${mid} ${x} ${mid} ${x} ${y}`);
            path.setAttribute('marker-end', `url(#${markerId})`);
            links.append(path);
        }
    }
    function schedule() {
        if (!frame) frame = requestAnimationFrame(draw);
    }
    function choose(event) {
        const copy = event.target.closest('[data-コードコピー]');
        if (copy) {
            const source = copy.closest('[data-plan-code-side]')?.querySelector('[data-plan-code]');
            if (source) void コードをコピー(copy, source.textContent);
            return;
        }
        if (event.button !== 0 || !window.getSelection()?.isCollapsed) return;
        const code = event.target.closest('[data-plan-code]');
        if (!code) return;
        const caret = document.caretPositionFromPoint?.(event.clientX, event.clientY);
        const legacy = caret ? null : document.caretRangeFromPoint?.(event.clientX, event.clientY);
        const node = caret?.offsetNode ?? legacy?.startContainer;
        if (!node || node.nodeType !== Node.TEXT_NODE || !code.contains(node)) return;
        const prefix = document.createRange();
        prefix.selectNodeContents(code);
        prefix.setEnd(node, caret?.offset ?? legacy.startOffset);
        callback.invokeMethodAsync('コード位置選択Async', code.closest('[data-plan-code-side]').dataset.planCodeSide, prefix.toString().length).catch(() => {});
    }
    function lineAt(gutter, y) {
        const typography = getComputedStyle(gutter);
        const top = gutter.getBoundingClientRect().top + parseFloat(typography.paddingTop);
        return Math.floor((y - top) / parseFloat(typography.lineHeight));
    }
    function selectLines(last) {
        const { code, rangeAt } = lineSelection;
        const {開始:start, 終了:end, 逆順:backward} = rangeAt(last);
        const selection = window.getSelection();
        const range = textRange(code, start, end - start);
        if (!range) { selection?.removeAllRanges(); return; }
        const {startContainer, startOffset, endContainer, endOffset} = range;
        if (backward) selection?.setBaseAndExtent(endContainer, endOffset, startContainer, startOffset);
        else selection?.setBaseAndExtent(startContainer, startOffset, endContainer, endOffset);
    }
    function startLineSelection(event) {
        if (event.button !== 0 || lineSelection) return;
        const gutter = event.target.closest('.計画コード行番号');
        const pane = gutter?.closest('.計画コードスクロール');
        const code = pane?.querySelector('[data-plan-code]');
        if (!code) return;
        const text = code.textContent;
        const lines = 改行数(text) + 1;
        const count = Math.min(lines, 改行数(gutter.textContent) + 1);
        const clicked = lineAt(gutter, event.clientY);
        if (clicked < 0 || clicked >= count) return;
        const anchor = lineAnchors.get(code);
        const first = event.shiftKey && anchor !== undefined && anchor < count ? anchor : clicked;
        lineAnchors.set(code, first);
        event.preventDefault();
        pane.focus({ preventScroll: true });
        gutter.setPointerCapture(event.pointerId);
        lineSelection = { gutter, code, rangeAt: 行選択を開始(text, lines, first), count, pointer: event.pointerId };
        selectLines(clicked);
    }
    function moveLineSelection(event) {
        if (lineSelection?.pointer !== event.pointerId) return;
        const line = lineAt(lineSelection.gutter, event.clientY);
        selectLines(Math.max(0, Math.min(lineSelection.count - 1, line)));
    }
    function endLineSelection(event) {
        if (lineSelection?.pointer === event.pointerId) lineSelection = null;
    }
    function selectCodeByKey(event) {
        const pane = event.target.closest('.計画コードスクロール');
        if (!pane || event.defaultPrevented || event.isComposing || event.altKey) return;
        const code = pane.querySelector('[data-plan-code]');
        const selection = window.getSelection();
        if (全選択キー(event)) {
            event.preventDefault();
            if (code) selection.selectAllChildren(code);
            return;
        }
        // 読み取り専用の本文を編集可能にせず、ブラウザーの文字・単語・行の境界で選択する。
        if (!event.shiftKey || !code) return;
        const byWord = event.ctrlKey || event.metaKey;
        let unit;
        switch (event.key) {
            case 'ArrowLeft': case 'ArrowRight': unit = byWord ? 'word' : 'character'; break;
            case 'ArrowUp': case 'ArrowDown': unit = byWord ? 'paragraph' : 'line'; break;
            case 'Home': case 'End': unit = 'lineboundary'; break;
            default: return;
        }
        event.preventDefault();
        const forward = event.key === 'ArrowRight' || event.key === 'ArrowDown' || event.key === 'End';
        if (!code.contains(selection.anchorNode)) selection.collapse(code, 0);
        if (byWord && unit === 'lineboundary') {
            selection.extend(code, forward ? code.childNodes.length : 0);
            return;
        }
        selection.modify('extend', forward ? 'forward' : 'backward', unit);
        if (!code.contains(selection.focusNode)) selection.extend(code, forward ? code.childNodes.length : 0);
    }
    const resize = new ResizeObserver(schedule);
    resize.observe(root);
    const mutation = new MutationObserver(records => {
        if (lineSelection && (!root.contains(lineSelection.code) || !root.contains(lineSelection.gutter))) lineSelection = null;
        for (const {target,type} of records) {
            if (overlay.contains(target)) continue;
            schedule();
            if (type === 'attributes') continue;
            const element = target.nodeType === Node.TEXT_NODE ? target.parentElement : target;
            const code = element?.closest('.計画コードスクロール')?.querySelector('[data-plan-code]');
            if (!code) continue;
            spans.delete(code);
            lineAnchors.delete(code);
            if (lineSelection?.code === code) lineSelection = null;
        }
    });
    mutation.observe(root, { childList: true, characterData: true, subtree: true, attributes: true,
        attributeFilter: ['data-plan-reveal', 'data-plan-span-node', 'data-plan-span-start', 'data-plan-span-length', 'style', 'viewBox'] });
    root.addEventListener('click', choose);
    root.addEventListener('keydown', selectCodeByKey);
    root.addEventListener('pointerdown', startLineSelection);
    root.addEventListener('pointermove', moveLineSelection);
    root.addEventListener('pointerup', endLineSelection);
    root.addEventListener('pointercancel', endLineSelection);
    root.addEventListener('lostpointercapture', endLineSelection);
    root.addEventListener('scroll', schedule, true);
    window.addEventListener('resize', schedule);
    schedule();
    return {
        dispose() {
            resize.disconnect();
            mutation.disconnect();
            root.removeEventListener('click', choose);
            root.removeEventListener('keydown', selectCodeByKey);
            root.removeEventListener('pointerdown', startLineSelection);
            root.removeEventListener('pointermove', moveLineSelection);
            root.removeEventListener('pointerup', endLineSelection);
            root.removeEventListener('pointercancel', endLineSelection);
            root.removeEventListener('lostpointercapture', endLineSelection);
            root.removeEventListener('scroll', schedule, true);
            window.removeEventListener('resize', schedule);
            if (frame) cancelAnimationFrame(frame);
            overlay.remove();
        }
    };
}

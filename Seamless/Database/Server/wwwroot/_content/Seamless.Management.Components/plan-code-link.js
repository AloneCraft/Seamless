import {コードをコピー} from './code-operations.js';

const svgNamespace = 'http://www.w3.org/2000/svg';
let markerNumber = 0;

function textRange(code, start, length) {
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
    let frame = 0;
    let lineSelection = null;
    function draw() {
        frame = 0;
        links.replaceChildren();
        const rootBox = root.getBoundingClientRect();
        for (const pane of root.querySelectorAll('.計画コードスクロール[data-plan-span-node]')) {
            const code = pane.querySelector('[data-plan-code]');
            if (!code) continue;
            const range = textRange(code, Number(pane.dataset.planSpanStart), Number(pane.dataset.planSpanLength));
            if (!range) continue;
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
            const visible = [...range.getClientRects()].map(rect => intersection(rect, codeWindow)).filter(Boolean);
            for (const rect of visible) {
                const mark = document.createElementNS(svgNamespace, 'rect');
                mark.setAttribute('x', rect.left - rootBox.left);
                mark.setAttribute('y', rect.top - rootBox.top);
                mark.setAttribute('width', rect.right - rect.left);
                mark.setAttribute('height', rect.bottom - rect.top);
                mark.classList.add('計画コード強調');
                links.append(mark);
            }
            if (!visible.length || !canvas) continue;
            const nodeBox = node.getBoundingClientRect();
            const x2 = (nodeBox.left + nodeBox.right) / 2;
            const y2 = nodeBox.top;
            const bounds = canvas.getBoundingClientRect();
            if (x2 <= bounds.left || x2 >= bounds.right || y2 < bounds.top || y2 >= bounds.bottom) continue;
            const from = visible.at(-1);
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
        const { code, offsets, textLength, first } = lineSelection;
        const start = offsets[Math.min(first, last)];
        const end = offsets[Math.max(first, last) + 1] ?? textLength;
        const selection = window.getSelection();
        const range = textRange(code, start, end - start);
        selection?.removeAllRanges();
        if (range) selection?.addRange(range);
    }
    function startLineSelection(event) {
        if (event.button !== 0 || lineSelection) return;
        const gutter = event.target.closest('.計画コード行番号');
        const pane = gutter?.closest('.計画コードスクロール');
        const code = pane?.querySelector('[data-plan-code]');
        if (!code) return;
        const text = code.textContent;
        const offsets = [0, ...Array.from(text.matchAll(/\n/g), match => match.index + 1)];
        const count = Math.min(offsets.length, gutter.textContent.split('\n').length);
        const clicked = lineAt(gutter, event.clientY);
        if (clicked < 0 || clicked >= count) return;
        const anchor = lineAnchors.get(code);
        const first = event.shiftKey && anchor?.text === text ? anchor.line : clicked;
        lineAnchors.set(code, { text, line: first });
        event.preventDefault();
        pane.focus({ preventScroll: true });
        gutter.setPointerCapture(event.pointerId);
        lineSelection = { gutter, code, offsets, textLength: text.length, first, count, pointer: event.pointerId };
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
    function blockCodeEdit(event) {
        if (event.target.closest('[data-plan-code]')) event.preventDefault();
    }
    const resize = new ResizeObserver(schedule);
    resize.observe(root);
    const mutation = new MutationObserver(records => {
        if (records.some(record => !overlay.contains(record.target))) schedule();
    });
    mutation.observe(root, { childList: true, subtree: true, attributes: true,
        attributeFilter: ['data-plan-reveal', 'data-plan-span-node', 'data-plan-span-start', 'data-plan-span-length', 'style', 'viewBox'] });
    root.addEventListener('click', choose);
    root.addEventListener('beforeinput', blockCodeEdit);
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
            root.removeEventListener('beforeinput', blockCodeEdit);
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

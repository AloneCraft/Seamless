// Current-screen display order only. A group includes its DB, membership and render generation.
export function initialize(root, bridge) {
    let active = null, marker = null, suppressed = null;
    const controller = new AbortController();
    const options = { capture: true, signal: controller.signal };
    const mime = 'application/x-seamless-object-display-order';
    const enabled = row => row && root.contains(row) && !row.closest('[hidden],[inert]') && row.dataset.objectOrderEnabled === 'true' && root.dataset.interactiveReady === 'true';
    const rowOf = target => target instanceof Element ? target.closest('[data-object-order-group]') : null;
    const clear = () => {
        marker?.removeAttribute('data-object-drop-position'); marker = null;
        active?.row.classList.remove('オブジェクト表示順ドラッグ中'); active = null;
    };
    const start = event => {
        const handle = event.target instanceof Element ? event.target.closest('[data-object-order-handle]') : null;
        if (!handle || !root.contains(handle)) return;
        const row = rowOf(handle);
        if (!enabled(row) || row.getAttribute('data-対象-id') !== handle.dataset.objectOrderHandle || !event.dataTransfer) { event.preventDefault(); clear(); return; }
        clear();
        active = { row, group: row.dataset.objectOrderGroup, id: handle.dataset.objectOrderHandle };
        event.dataTransfer.effectAllowed = 'move';
        event.dataTransfer.setData(mime, active.id);
        row.classList.add('オブジェクト表示順ドラッグ中');
    };
    const destination = event => {
        const row = rowOf(event.target);
        if (!active || !enabled(active.row) || active.row.getAttribute('data-対象-id') !== active.id || !enabled(row) || row === active.row || row.dataset.objectOrderGroup !== active.group || active.row.dataset.objectOrderGroup !== active.group) return null;
        return row;
    };
    const over = event => {
        const row = destination(event);
        marker?.removeAttribute('data-object-drop-position'); marker = null;
        if (!row) return;
        event.preventDefault(); event.dataTransfer.dropEffect = 'move';
        const bounds = row.getBoundingClientRect();
        row.dataset.objectDropPosition = event.clientY < bounds.top + bounds.height / 2 ? 'before' : 'after'; marker = row;
    };
    const drop = event => {
        const row = destination(event);
        if (!row) { clear(); return; }
        event.preventDefault(); event.stopPropagation();
        const bounds = row.getBoundingClientRect(), before = event.clientY < bounds.top + bounds.height / 2;
        const source = active, target = row.getAttribute('data-対象-id');
        suppressed = source.id;
        clear();
        bridge.invokeMethodAsync('オブジェクト表示順ドロップAsync', source.group, source.id, target, before)
            .then(moved => {
                if (moved && !controller.signal.aborted) root.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'confirm' }));
            }, () => {
                if (!controller.signal.aborted) return bridge.invokeMethodAsync('オブジェクト表示順失敗Async').catch(() => {});
            });
    };
    const end = () => {
        if (active) suppressed = active.id;
        clear();
    };
    const key = event => { if (active && event.key === 'Escape') clear(); };
    const click = event => {
        if (!suppressed) return;
        if (event.detail > 0 && rowOf(event.target)?.getAttribute('data-対象-id') === suppressed) { event.preventDefault(); event.stopImmediatePropagation(); }
        suppressed = null;
    };
    const pointer = () => { suppressed = null; };
    root.addEventListener('dragstart', start, options);
    root.addEventListener('dragover', over, options);
    root.addEventListener('drop', drop, options);
    root.addEventListener('dragend', end, options);
    root.addEventListener('keydown', key, options);
    root.addEventListener('click', click, options);
    root.addEventListener('pointerdown', pointer, options);
    window.addEventListener('blur', clear, { signal: controller.signal });
    return { dispose() {
        controller.abort();
        clear(); suppressed = null;
    } };
}

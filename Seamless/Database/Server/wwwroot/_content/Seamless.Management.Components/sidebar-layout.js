export function initialize(root) {
    const sidebar = root.querySelector('.ナビゲーション');
    const separator = root.querySelector('[data-sidebar-resize]');
    const toggles = [...root.querySelectorAll('[data-sidebar-toggle]')];
    const outerToggle = toggles.find(button => !sidebar?.contains(button));
    if (!sidebar || !separator || !outerToggle) throw new Error('Sidebar layout controls are unavailable.');
    const nameHint = document.createElement('div');
    nameHint.className = 'ツリー全文ヒント';
    const hideNameHint = () => { nameHint.hidden = true; };
    hideNameHint();
    nameHint.setAttribute('aria-hidden', 'true');
    root.append(nameHint);
    const updateNameHint = () => {
        const row = document.activeElement;
        if (!row?.matches('.対象行:focus-visible,.ツリー列行:focus-visible') || !row.closest('.DB一覧') || !sidebar.contains(row)) {
            nameHint.hidden = true;
            return;
        }
        const labels = row.querySelectorAll(':scope > .対象内容 > .対象名,:scope > .対象内容 > .下書き二段 > .対象名,:scope .ツリー列表示 > span:first-child');
        const clipped = [...labels].filter(label => label.clientWidth > 0 && label.scrollWidth > label.clientWidth);
        const rect = clipped[0]?.getBoundingClientRect();
        const pane = sidebar.getBoundingClientRect();
        if (!rect || rect.top < pane.top || rect.bottom > pane.bottom) {
            nameHint.hidden = true;
            return;
        }
        nameHint.textContent = clipped.map(label => label.textContent.trim()).join('\n');
        nameHint.hidden = false;
        const size = nameHint.getBoundingClientRect();
        const top = rect.bottom + size.height + 8 > innerHeight ? rect.top - size.height - 4 : rect.bottom + 4;
        nameHint.style.left = `${Math.max(8, Math.min(rect.left, innerWidth - size.width - 8))}px`;
        nameHint.style.top = `${Math.max(4, top)}px`;
    };
    let width = 320, collapsed = false, drag = null, changed = false;
    const maximum = () => Math.max(200, Math.min(600, window.innerWidth - 160));
    const notify = () => root.dispatchEvent(new CustomEvent('seamless-sidebar-change', { detail: { width, collapsed } }));
    const apply = () => {
        root.style.setProperty('--sidebar-width', `${width}px`);
        root.dataset.sidebarWidth = String(width); root.dataset.sidebarCollapsed = String(collapsed);
        const moveFocus = collapsed && (sidebar.contains(document.activeElement) || document.activeElement === separator);
        sidebar.inert = collapsed; sidebar.hidden = collapsed; separator.hidden = collapsed;
        for (const button of toggles) button.setAttribute('aria-expanded', String(!collapsed));
        separator.setAttribute('aria-valuemin', '200'); separator.setAttribute('aria-valuemax', String(maximum())); separator.setAttribute('aria-valuenow', String(Math.min(width, maximum())));
        if (moveFocus) outerToggle.focus({ preventScroll: true });
        updateNameHint();
    };
    const commit = () => { changed = true; apply(); notify(); };
    const click = event => {
        const button = event.target.closest('[data-sidebar-toggle]');
        if (!button || !root.contains(button)) return;
        collapsed = !collapsed; commit();
    };
    const finishDrag = cancel => {
        if (!drag) return;
        const pointerId = drag.pointerId;
        if (cancel) width = drag.width;
        drag = null; delete root.dataset.sidebarResizing;
        if (separator.hasPointerCapture(pointerId)) separator.releasePointerCapture(pointerId);
        commit();
    };
    const down = event => {
        if (event.button !== 0 || drag || collapsed) return;
        event.preventDefault(); separator.focus({ preventScroll: true });
        drag = { pointerId: event.pointerId, x: event.clientX, width, displayedWidth: Math.min(width, maximum()) };
        separator.setPointerCapture(event.pointerId); root.dataset.sidebarResizing = 'true';
    };
    const move = event => {
        if (!drag || drag.pointerId !== event.pointerId) return;
        event.preventDefault(); width = Math.round(Math.max(200, Math.min(maximum(), drag.displayedWidth + event.clientX - drag.x))); apply();
    };
    const up = event => { if (drag?.pointerId === event.pointerId) finishDrag(false); };
    const cancel = event => { if (drag?.pointerId === event.pointerId) finishDrag(true); };
    const key = event => {
        if (drag && event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); finishDrag(true); return; }
        if (event.target !== separator || event.ctrlKey || event.metaKey || event.altKey || event.isComposing || event.keyCode === 229) return;
        if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault(); const step = event.shiftKey ? 32 : 8;
        if (event.key === 'Home') width = 200;
        else if (event.key === 'End') width = maximum();
        else if (event.key === 'ArrowLeft') width = Math.max(200, Math.min(width, maximum()) - step);
        else width = Math.min(maximum(), width + step);
        commit();
    };
    const restore = event => {
        const value = event.detail;
        if (changed || !value || !Number.isFinite(value.width) || value.width < 200 || value.width > 600 || typeof value.collapsed !== 'boolean') return;
        width = value.width; collapsed = value.collapsed; apply();
    };
    const revealSelectedRelationship = database => {
        if (sidebar.hidden) return;
        const row = sidebar.querySelector(`[data-db-tree="${CSS.escape(database)}"] [data-対象-id^="relationship:"][data-選択中="true"]`);
        if (!row?.getClientRects().length) return;
        const rect = row.getBoundingClientRect();
        const top = sidebar.getBoundingClientRect().top + sidebar.clientTop;
        const bottom = top + sidebar.clientHeight;
        if (rect.top < top) sidebar.scrollTop += rect.top - top;
        else if (rect.bottom > bottom) sidebar.scrollTop += rect.bottom - bottom;
    };
    root.addEventListener('click', click); root.addEventListener('seamless-sidebar-restore', restore);
    root.addEventListener('focusin', updateNameHint);
    root.addEventListener('focusout', hideNameHint);
    sidebar.addEventListener('scroll', updateNameHint);
    separator.addEventListener('pointerdown', down); separator.addEventListener('pointermove', move); separator.addEventListener('pointerup', up); separator.addEventListener('pointercancel', cancel); separator.addEventListener('lostpointercapture', cancel);
    document.addEventListener('keydown', key, true); window.addEventListener('resize', apply); apply();
    return { revealSelectedRelationship, dispose() { if (drag) finishDrag(true); root.removeEventListener('click', click); root.removeEventListener('seamless-sidebar-restore', restore); root.removeEventListener('focusin', updateNameHint); root.removeEventListener('focusout', hideNameHint); sidebar.removeEventListener('scroll', updateNameHint); nameHint.remove(); separator.removeEventListener('pointerdown', down); separator.removeEventListener('pointermove', move); separator.removeEventListener('pointerup', up); separator.removeEventListener('pointercancel', cancel); separator.removeEventListener('lostpointercapture', cancel); document.removeEventListener('keydown', key, true); window.removeEventListener('resize', apply); } };
}

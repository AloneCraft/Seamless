const views = new WeakMap();

export function initTopologyViewport(section) {
    const root = section.closest('[data-physical-comparison]');
    if (!root || views.has(section)) return;
    const panes = [...root.querySelectorAll('.物理図枠')].map(frame => ({
        frame,
        viewport: frame.querySelector('[data-cache-scroll]'),
        slider: frame.querySelector('[data-graph-zoom-range]'),
        output: frame.querySelector('[data-graph-zoom-value]'),
        maximize: frame.querySelector('[data-グラフ表示="maximize"]'),
        restore: frame.querySelector('[data-グラフ表示="restore"]'),
        fullscreen: frame.querySelector('[data-graph-fullscreen]')
    }));
    if (panes.length !== 2) return;

    const controller = new AbortController();
    const options = { signal: controller.signal };
    const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
    const together = root.querySelector('[data-physical-expand]');
    const restore = root.querySelector('[data-physical-restore]');
    let scale = 1, x = 0, y = 0, animation = 0, fitted = true;
    let focusBeforeExpand;
    const graph = pane => pane.viewport.querySelector('svg');
    const visible = () => panes.filter(pane => pane.viewport.clientWidth > 0);
    const dimensions = pane => graph(pane).viewBox.baseVal;

    function render() {
        for (const pane of panes) {
            const { clientWidth: width, clientHeight: height } = pane.viewport;
            graph(pane).style.transform = `translate(${width / 2 - x * scale}px,${height / 2 - y * scale}px) scale(${scale})`;
            const label = `${Math.round(scale * 100)}%`;
            pane.slider.value = Math.round(scale * 100);
            pane.slider.setAttribute('aria-valuetext', label);
            pane.output.value = label;
        }
    }
    function fit() {
        const available = visible();
        if (available.length === 0) return;
        fitted = true;
        const bounds = dimensions(available[0]);
        x = bounds.width / 2;
        y = bounds.height / 2;
        scale = Math.min(1, ...available.map(pane => Math.min(
            (pane.viewport.clientWidth - 24) / bounds.width, (pane.viewport.clientHeight - 24) / bounds.height)));
        scale = Math.max(.01, scale);
        render();
    }
    function limit() {
        const bounds = dimensions(panes[0]);
        x = Math.max(0, Math.min(bounds.width, x));
        y = Math.max(0, Math.min(bounds.height, y));
    }
    function zoom(pane, next, offsetX = 0, offsetY = 0) {
        fitted = false;
        next = Math.max(.01, Math.min(2, next));
        x += offsetX * (1 / scale - 1 / next);
        y += offsetY * (1 / scale - 1 / next);
        scale = next;
        limit();
        render();
    }
    function expand(mode, trigger) {
        cancelAnimationFrame(animation);
        if (mode) {
            focusBeforeExpand ??= trigger;
            root.dataset.expanded = mode;
        } else {
            delete root.dataset.expanded;
        }
        together.setAttribute('aria-expanded', String(mode === 'both'));
        restore.hidden = !mode;
        for (const [index, pane] of panes.entries()) {
            const expanded = mode === (index === 0 ? 'left' : 'right');
            pane.maximize.hidden = expanded;
            pane.restore.hidden = !expanded;
            pane.maximize.setAttribute('aria-expanded', String(expanded));
        }
        render();
        if (mode) restore.focus({ preventScroll: true });
        else {
            focusBeforeExpand?.focus({ preventScroll: true });
            focusBeforeExpand = undefined;
        }
    }
    together.addEventListener('click', () => expand('both', together), options);
    restore.addEventListener('click', () => expand(), options);
    document.addEventListener('keydown', event => {
        if (event.key === 'Escape' && root.dataset.expanded && !document.fullscreenElement) {
            event.preventDefault();
            expand();
        }
    }, options);
    const observer = new ResizeObserver(() => fitted && !root.dataset.expanded ? fit() : render());
    for (const [index, pane] of panes.entries()) {
        const viewport = pane.viewport;
        observer.observe(viewport);
        pane.slider.addEventListener('input', () => zoom(pane, Number(pane.slider.value) / 100), options);
        pane.frame.querySelector('[data-graph-zoom-fit]').addEventListener('click', fit, options);
        pane.maximize.addEventListener('click', () => expand(index === 0 ? 'left' : 'right', pane.maximize), options);
        pane.restore.addEventListener('click', () => expand(), options);
        if (document.fullscreenEnabled && pane.fullscreen) {
            const status = pane.frame.querySelector('[data-graph-fullscreen-status]');
            pane.fullscreen.hidden = false;
            pane.fullscreen.addEventListener('click', async () => {
                status.hidden = true;
                try {
                    if (document.fullscreenElement) await document.exitFullscreen();
                    else await pane.frame.requestFullscreen();
                } catch {
                    status.hidden = false;
                }
            }, options);
            document.addEventListener('fullscreenchange', () => {
                pane.fullscreen.setAttribute('aria-pressed', String(document.fullscreenElement === pane.frame));
                render();
            }, options);
        }
        viewport.addEventListener('wheel', event => {
            event.preventDefault();
            cancelAnimationFrame(animation);
            const rect = viewport.getBoundingClientRect();
            zoom(pane, scale * Math.exp(-event.deltaY * .002),
                event.clientX - rect.left - viewport.clientWidth / 2, event.clientY - rect.top - viewport.clientHeight / 2);
        }, { ...options, passive: false });
        viewport.addEventListener('focusin', event => {
            if (event.target === viewport || !graph(pane).contains(event.target)) return;
            const area = viewport.getBoundingClientRect();
            const node = event.target.getBoundingClientRect();
            if (node.left >= area.left && node.right <= area.right &&
                node.top >= area.top && node.bottom <= area.bottom) return;
            cancelAnimationFrame(animation);
            fitted = false;
            const padding = 16;
            const dx = node.left < area.left ? node.left - area.left - padding :
                Math.max(0, node.right - area.right + padding);
            const dy = node.top < area.top ? node.top - area.top - padding :
                Math.max(0, node.bottom - area.bottom + padding);
            x += dx / scale;
            y += dy / scale;
            limit();
            render();
        }, options);
        viewport.addEventListener('keydown', event => {
            if (event.target !== viewport) return;
            if (event.key === '+' || event.key === '-') {
                zoom(pane, scale * (event.key === '+' ? 1.2 : 1 / 1.2));
                event.preventDefault();
            }
            const delta = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
            if (delta) {
                fitted = false;
                x += delta[0] * 45 / scale;
                y += delta[1] * 45 / scale;
                limit();
                render();
                event.preventDefault();
            }
        }, options);
        const pointers = new Map();
        let moved = false, vx = 0, vy = 0, lastMove = 0, ignoreClick = 0;
        viewport.addEventListener('pointerdown', event => {
            if (event.button !== 0) return;
            cancelAnimationFrame(animation);
            if (!pointers.size) { moved = false; vx = 0; vy = 0; lastMove = 0; }
            pointers.set(event.pointerId, { x: event.clientX, y: event.clientY, at: performance.now() });
        }, options);
        viewport.addEventListener('click', event => {
            if (performance.now() < ignoreClick && event.detail !== 0) {
                event.preventDefault();
                event.stopPropagation();
            }
        }, { ...options, capture: true });
        document.addEventListener('pointermove', event => {
            const old = pointers.get(event.pointerId);
            if (!old) return;
            const dx = event.clientX - old.x, dy = event.clientY - old.y;
            if (!moved && pointers.size < 2 && Math.hypot(dx, dy) < 5) return;
            moved = true;
            fitted = false;
            if (!viewport.hasPointerCapture(event.pointerId)) viewport.setPointerCapture(event.pointerId);
            const now = performance.now();
            const other = [...pointers.entries()].find(([id]) => id !== event.pointerId)?.[1];
            pointers.set(event.pointerId, { x: event.clientX, y: event.clientY, at: now });
            if (other) {
                const rect = viewport.getBoundingClientRect();
                const previous = Math.hypot(old.x - other.x, old.y - other.y);
                const distance = Math.hypot(event.clientX - other.x, event.clientY - other.y);
                x -= dx / (2 * scale);
                y -= dy / (2 * scale);
                zoom(pane, scale * distance / Math.max(previous, 1),
                    (event.clientX + other.x) / 2 - rect.left - viewport.clientWidth / 2,
                    (event.clientY + other.y) / 2 - rect.top - viewport.clientHeight / 2);
                vx = 0;
                vy = 0;
            } else {
                x -= dx / scale;
                y -= dy / scale;
                vx = dx / Math.max(8, now - old.at) * 16;
                vy = dy / Math.max(8, now - old.at) * 16;
                limit();
                render();
            }
            lastMove = now;
        }, options);
        function finish(event) {
            if (!pointers.delete(event.pointerId) || pointers.size || !moved) return;
            ignoreClick = performance.now() + 160;
            if (event.type !== 'pointerup' || reducedMotion.matches || performance.now() - lastMove > 100) return;
            const drift = () => {
                vx *= .87;
                vy *= .87;
                x -= vx / scale;
                y -= vy / scale;
                limit();
                render();
                if (Math.hypot(vx, vy) > .4) animation = requestAnimationFrame(drift);
            };
            animation = requestAnimationFrame(drift);
        }
        document.addEventListener('pointerup', finish, options);
        document.addEventListener('pointercancel', finish, options);
    }
    views.set(section, () => {
        controller.abort();
        observer.disconnect();
        cancelAnimationFrame(animation);
    });
    fit();
    if (scale < .8) {
        const pane = visible()[0];
        if (pane) {
            scale = .8;
            fitted = false;
            x = pane.viewport.clientWidth / (2 * scale) - 12;
            y = pane.viewport.clientHeight / (2 * scale) - 12;
            limit();
            render();
        }
    }
}

export function disposeTopologyViewport(section) {
    views.get(section)?.();
    views.delete(section);
}

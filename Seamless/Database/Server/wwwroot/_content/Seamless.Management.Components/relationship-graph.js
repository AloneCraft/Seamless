export function 関係図を初期化(画面, 参照) {
    const 停止 = new AbortController();
    const 設定 = { signal: 停止.signal };
    const 面 = 画面.querySelector('[data-relation-stage]');
    const 描画 = 画面.querySelector('canvas');
    const 線 = 描画.getContext('2d');
    const 操作欄 = 画面.parentElement.querySelector('.関係図操作');
    const スライダー = 操作欄.querySelector('.関係図倍率');
    let 倍率 = 1, 左 = 24, 上 = 24, 幅 = 0, 高さ = 0, 描き直し = 0, 惰性 = 0;
    let 操作 = null, 接続中 = null, クリック抑止 = false, 初期配置 = true;
    const 線の一覧 = [];
    const カード一覧 = () => [...面.querySelectorAll('[data-relation-table]')];
    const 接続一覧 = () => [...面.querySelectorAll('[data-relation-edge]')];
    const 座標 = (引数, 枠 = 画面.getBoundingClientRect()) => ({ x: 引数.clientX - 枠.left, y: 引数.clientY - 枠.top });
    const 倍率変更 = (値, x, y) => {
        const 次 = Math.max(0.1, Math.min(2, 値));
        左 = x - (x - 左) * 次 / 倍率;
        上 = y - (y - 上) * 次 / 倍率;
        倍率 = 次;
        更新する();
    };
    const 全体表示 = () => {
        倍率 = Math.min(1, Math.max(0.1, Math.min((画面.clientWidth - 48) / Math.max(幅, 1), (画面.clientHeight - 48) / Math.max(高さ, 1))));
        左 = Math.max(24, (画面.clientWidth - 幅 * 倍率) / 2);
        上 = 24;
        更新する();
    };
    const 配置 = () => {
        const カード = カード一覧(), 接続 = 接続一覧().filter(辺 => !辺.hasAttribute('data-relation-preview'));
        const 親 = new Map(カード.map(表 => [表.dataset.relationTable, []]));
        const 関係表 = new Set();
        for (const { dataset: 辺 } of 接続) {
            親.get(辺.fromTable)?.push(辺.toTable);
            関係表.add(辺.fromTable);
            関係表.add(辺.toTable);
        }
        const 段 = new Map();
        function 深さ(表, 経路 = new Set()) {
            if (段.has(表)) return 段.get(表);
            if (経路.has(表)) return 0;
            経路.add(表);
            const 値 = Math.max(0, ...(親.get(表) ?? []).filter(先 => 先 !== 表 && !経路.has(先)).map(先 => 深さ(先, 経路) + 1));
            経路.delete(表);
            段.set(表, 値);
            return 値;
        }
        const 列幅 = 310;
        const 下端 = [];
        for (const 表 of カード.filter(表 => 関係表.has(表.dataset.relationTable))) {
            const 列 = 深さ(表.dataset.relationTable);
            表.style.left = 列 * 列幅 + 'px';
            表.style.top = (下端[列] ?? 0) + 'px';
            下端[列] = (下端[列] ?? 0) + 表.offsetHeight + 42;
        }
        const 未接続の開始 = Math.max(0, ...下端.filter(Number.isFinite));
        const 独立列 = Math.max(1, Math.min(4, Math.floor(画面.clientWidth / 276)));
        const 独立下端 = Array(独立列).fill(未接続の開始);
        for (const 表 of カード.filter(表 => !関係表.has(表.dataset.relationTable))) {
            const 列 = 独立下端.indexOf(Math.min(...独立下端));
            表.style.left = 列 * 列幅 + 'px';
            表.style.top = 独立下端[列] + 'px';
            独立下端[列] += 表.offsetHeight + 42;
        }
        幅 = Math.max(0, ...カード.map(表 => 表.offsetLeft + 表.offsetWidth));
        高さ = Math.max(0, ...カード.map(表 => 表.offsetTop + 表.offsetHeight));
        if (初期配置) { 初期配置 = false; 全体表示(); }
        else 更新する();
    };
    function 更新する() {
        const 百分率 = Math.round(倍率 * 100);
        スライダー.value = String(百分率);
        スライダー.setAttribute('aria-valuetext', 百分率 + '%');
        if (描き直し) return;
        描き直し = requestAnimationFrame(() => { 描き直し = 0; 表示する(); });
    }
    function 表示する() {
        const 枠 = 画面.getBoundingClientRect();
        const 比 = window.devicePixelRatio || 1;
        const 横 = Math.round(画面.clientWidth * 比), 縦 = Math.round(画面.clientHeight * 比);
        if (描画.width !== 横 || 描画.height !== 縦) { 描画.width = 横; 描画.height = 縦; }
        面.style.transform = 'translate(' + 左 + 'px,' + 上 + 'px) scale(' + 倍率 + ')';
        線.setTransform(比, 0, 0, 比, 0, 0);
        線.clearRect(0, 0, 画面.clientWidth, 画面.clientHeight);
        const 表の列 = new Map(カード一覧().map(表 => [表.dataset.relationTable,
            new Map([...表.querySelectorAll('[data-relation-column]')].map(列 => [列.dataset.relationColumn, 列.getBoundingClientRect()]))]));
        const 対応 = new Map();
        for (const { dataset: 組 } of 面.querySelectorAll('[data-relation-pair]')) {
            if (!対応.has(組.relationPair)) 対応.set(組.relationPair, []);
            対応.get(組.relationPair).push(組);
        }
        線の一覧.length = 0;
        for (const 辺 of 接続一覧()) {
            const { fromTable, toTable, relationEdge, relationId } = 辺.dataset;
            let 表示位置 = null;
            for (const { fromColumn, toColumn } of 対応.get(relationId ?? relationEdge) ?? []) {
                const 元 = 表の列.get(fromTable)?.get(fromColumn), 先 = 表の列.get(toTable)?.get(toColumn);
                if (!元 || !先) continue;
                const 自己 = fromTable === toTable;
                const 方向 = 自己 || 先.left > 元.left ? 1 : -1;
                const x1 = (方向 > 0 ? 元.right : 元.left) - 枠.left;
                const x2 = (方向 > 0 && !自己 ? 先.left : 先.right) - 枠.left;
                const y1 = (元.top + 元.bottom) / 2 - 枠.top, y2 = (先.top + 先.bottom) / 2 - 枠.top;
                const 曲 = Math.max(自己 ? 42 : 24, Math.abs(x2 - x1) * .45);
                const c1 = x1 + 方向 * 曲, c2 = x2 + (自己 ? 1 : -方向) * 曲;
                const 同列 = 自己 && Math.abs(y2 - y1) < 1;
                const cz1 = y1 + (同列 ? -18 : 0), cz2 = y2 + (同列 ? 18 : 0);
                const 色 = 辺.getAttribute('aria-pressed') === 'true' ? '#115948' : '#527c71';
                線.strokeStyle = 線.fillStyle = 色;
                線.lineWidth = 辺.getAttribute('aria-pressed') === 'true' ? 2.8 : 1.6;
                if (辺.hasAttribute('data-relation-preview')) 線.setLineDash([5, 4]);
                const 経路 = new Path2D();
                経路.moveTo(x1, y1);
                経路.bezierCurveTo(c1, cz1, c2, cz2, x2, y2);
                線.stroke(経路);
                if (!辺.hasAttribute('data-relation-preview')) 線の一覧.push({ 辺, 経路 });
                線.setLineDash([]);
                const 先端 = 自己 ? -1 : 方向;
                線.beginPath(); 線.moveTo(x2, y2); 線.lineTo(x2 - 先端 * 7, y2 - 4); 線.lineTo(x2 - 先端 * 7, y2 + 4); 線.fill();
                表示位置 ??= { x: (x1 + 3 * c1 + 3 * c2 + x2) / 8, y: (y1 + y2) / 2 };
            }
            辺.hidden = !表示位置;
            if (表示位置) {
                辺.style.left = (表示位置.x - 左) / 倍率 + 'px';
                辺.style.top = ((表示位置.y - 上) / 倍率 - 17) + 'px';
            }
        }
        if (接続中) {
            const { 始点, x, y } = 接続中;
            const 元 = 始点.getBoundingClientRect();
            線.strokeStyle = '#247c64'; 線.lineWidth = 2;
            線.setLineDash([5, 4]);
            線.beginPath(); 線.moveTo((x > 元.right - 枠.left ? 元.right : 元.left) - 枠.left, (元.top + 元.bottom) / 2 - 枠.top);
            線.lineTo(x, y); 線.stroke(); 線.setLineDash([]);
        }
    }
    function 辺を選ぶ(引数) {
        if (引数.target !== 画面) return;
        const { x, y } = 座標(引数);
        線.save();
        try {
            線.setTransform(1, 0, 0, 1, 0, 0);
            線.lineWidth = 10;
            return 線の一覧.findLast(({ 経路 }) => 線.isPointInStroke(経路, x, y))?.辺;
        } finally { 線.restore(); }
    }
    function ポインター開始(引数) {
        if (引数.button !== 0 || 操作) return;
        if (引数.pointerType === 'mouse' && 辺を選ぶ(引数)) return;
        const 端子 = 引数.target.closest('[data-relation-column]:enabled');
        if (!端子 && 引数.target.closest('[data-relation-stage] article,button')) return;
        cancelAnimationFrame(惰性);
        const { x, y } = 座標(引数);
        操作 = { id: 引数.pointerId, 端子, x, y, 前X: x, 前Y: y, 速X: 0, 速Y: 0, 時刻: performance.now(), 移動か: false };
    }
    function ポインター移動(引数) {
        if (操作?.id !== 引数.pointerId) return;
        const { x, y } = 座標(引数);
        if (!操作.移動か) {
            if (Math.hypot(x - 操作.x, y - 操作.y) < 5) return;
            操作.移動か = true;
            画面.setPointerCapture(引数.pointerId);
            画面.classList.add('関係図移動中');
        }
        if (操作.端子) 接続中 = { 始点: 操作.端子, x, y };
        else {
            const 時刻 = performance.now(), 差 = Math.max(8, 時刻 - 操作.時刻);
            const dx = x - 操作.前X, dy = y - 操作.前Y;
            左 += dx; 上 += dy;
            操作.速X = Math.max(-35, Math.min(35, dx * 16 / 差));
            操作.速Y = Math.max(-35, Math.min(35, dy * 16 / 差));
            操作.時刻 = 時刻;
        }
        操作.前X = x; 操作.前Y = y;
        更新する();
    }
    function ポインター終了(引数) {
        if (操作?.id !== 引数.pointerId) return;
        const 前 = 操作;
        操作 = 接続中 = null;
        画面.classList.remove('関係図移動中');
        if (前.移動か) {
            クリック抑止 = true;
            setTimeout(() => { クリック抑止 = false; }, 0);
            if (引数.type === 'pointerup' && 前.端子) {
                const 先 = document.elementFromPoint(引数.clientX, 引数.clientY)?.closest('[data-relation-column]:enabled');
                if (先 && 先 !== 前.端子 && 画面.contains(先)) {
                    const 表 = 端子 => 端子.closest('[data-relation-table]').dataset.relationTable;
                    void 参照.invokeMethodAsync('ConnectRelationshipColumns', 表(前.端子), 前.端子.dataset.relationColumn, 表(先), 先.dataset.relationColumn).catch(console.error);
                }
            } else if (引数.type === 'pointerup' && performance.now() - 前.時刻 < 90 && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
                const 移動 = () => {
                    前.速X *= .86; 前.速Y *= .86;
                    左 += 前.速X; 上 += 前.速Y; 更新する();
                    if (Math.hypot(前.速X, 前.速Y) > .5) 惰性 = requestAnimationFrame(移動);
                };
                惰性 = requestAnimationFrame(移動);
            }
        }
        更新する();
    }
    画面.addEventListener('pointerdown', ポインター開始, 設定);
    画面.addEventListener('pointermove', 引数 => {
        if (操作) ポインター移動(引数);
        else 画面.toggleAttribute('data-relation-line-hover', !!辺を選ぶ(引数));
    }, 設定);
    画面.addEventListener('pointerup', ポインター終了, 設定);
    画面.addEventListener('pointercancel', ポインター終了, 設定);
    画面.addEventListener('lostpointercapture', ポインター終了, 設定);
    画面.addEventListener('pointerleave', 引数 => {
        画面.removeAttribute('data-relation-line-hover');
        if (!操作?.移動か) ポインター終了(引数);
    }, 設定);
    画面.addEventListener('click', 引数 => {
        if (クリック抑止) { 引数.preventDefault(); 引数.stopPropagation(); return; }
        辺を選ぶ(引数)?.click();
    }, { ...設定, capture: true });
    画面.addEventListener('wheel', 引数 => {
        引数.preventDefault();
        const { x, y } = 座標(引数);
        倍率変更(倍率 * Math.exp(-引数.deltaY * .0015), x, y);
    }, { ...設定, passive: false });
    スライダー.addEventListener('input', () => 倍率変更(スライダー.valueAsNumber / 100, 画面.clientWidth / 2, 画面.clientHeight / 2), 設定);
    操作欄.querySelector('[data-relation-zoom="fit"]').addEventListener('click', 全体表示, 設定);
    画面.addEventListener('keydown', 引数 => {
        if (引数.target !== 画面) return;
        const 移動 = { ArrowLeft: [32, 0], ArrowRight: [-32, 0], ArrowUp: [0, 32], ArrowDown: [0, -32] }[引数.key];
        if (!移動) return;
        引数.preventDefault();
        左 += 移動[0]; 上 += 移動[1]; 更新する();
    }, 設定);
    const サイズ = new ResizeObserver(配置);
    サイズ.observe(画面);
    const 内容 = new MutationObserver(変更 => {
        if (変更.some(項目 => 項目.type === 'childList')) 配置();
        else 更新する();
    });
    内容.observe(面, { childList: true, subtree: true, attributes: true, attributeFilter: ['aria-pressed', 'data-from-column', 'data-to-column', 'data-from-table', 'data-to-table'] });
    配置();
    return { dispose() { 停止.abort(); サイズ.disconnect(); 内容.disconnect(); cancelAnimationFrame(描き直し); cancelAnimationFrame(惰性); } };
}

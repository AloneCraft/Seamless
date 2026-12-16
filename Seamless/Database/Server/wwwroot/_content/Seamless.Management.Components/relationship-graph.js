import { グラフ表示を初期化, グラフ移動の中断を監視 } from "./execution-plan.js";
import { 配置を計算, 配線を計算 } from "./relationship-layout.js";

export function 関係図を初期化(画面, 参照) {
    const 停止 = new AbortController();
    const 設定 = { signal: 停止.signal };
    const 面 = 画面.querySelector('[data-relation-stage]');
    const 描画 = 画面.querySelector('canvas');
    const 線 = 描画.getContext('2d');
    const 文書 = 画面.closest('.関係文書');
    const 操作欄 = 文書.querySelector('[data-graph-zoom]');
    const スライダー = 操作欄.querySelector('[data-graph-zoom-range]');
    const 倍率表示 = 操作欄.querySelector('[data-graph-zoom-value]');
    const 全文ヒント = 画面.querySelector('[data-relation-hint]');
    const 作業領域 = 画面.closest('.管理ワークスペース');
    const 編集対象か = (DB, 元) => 画面.dataset.relationDb === DB && 画面.dataset.relationDrop === 'true' &&
        作業領域.contains(元) && !元.closest('[hidden],[inert]') && !画面.closest('[hidden],[inert]');
    let ドラッグ元 = null;
    const 種類 = 'application/x-seamless-relationship-table';
    作業領域.addEventListener('dragstart', event => {
        ドラッグ元 = null;
        const 元 = event.target;
        if (!元.matches?.('[data-relation-source]') || !event.dataTransfer) return;
        const DB = 元.closest('[data-db-tree]')?.dataset.dbTree;
        if (!DB || !編集対象か(DB, 元)) return;
        const 表 = 元.dataset.relationSource;
        編集監視.takeRecords();
        ドラッグ元 = { 元, DB, 表 };
        event.dataTransfer.effectAllowed = 'copy';
        event.dataTransfer.setData(種類, 表);
    }, 設定);
    作業領域.addEventListener('dragend', () => { ドラッグ元 = null; }, 設定);
    const 受け取れるか = event => {
        if (編集監視.takeRecords().length) 編集を中断();
        if (!ドラッグ元 || !event.dataTransfer?.types.includes(種類)) return false;
        const { 元, DB, 表 } = ドラッグ元;
        if (編集対象か(DB, 元) && 元.closest('[data-db-tree]')?.dataset.dbTree === DB && 元.dataset.relationSource === 表) return true;
        ドラッグ元 = null;
        return false;
    };
    画面.addEventListener('dragover', event => {
        if (!受け取れるか(event)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = 'copy';
    }, 設定);
    画面.addEventListener('drop', event => {
        if (!受け取れるか(event)) return;
        event.preventDefault();
        const { DB, 表 } = ドラッグ元;
        ドラッグ元 = null;
        if (event.dataTransfer.getData(種類) === 表) {
            void 参照.invokeMethodAsync('AddRelationshipTable', DB, 表).catch(console.error);
        }
    }, 設定);
    let 倍率 = 1, 左 = 24, 上 = 24, 幅 = 0, 高さ = 0, 描き直し = 0, 惰性 = 0;
    let 操作 = null, 接続中 = null, クリック抑止 = false, 全体表示中 = true;
    let 評価した表 = null;
    let 視点移動 = 0, 目標視点 = null, ホバー辺 = null, ホバー対象 = null;
    const 動きを減らす = matchMedia('(prefers-reduced-motion: reduce)');
    const 効果音 = 種類 => 画面.dispatchEvent(new CustomEvent('seamless-ui-sound',{ bubbles:true, detail:種類 }));
    const カード一覧 = () => [...面.querySelectorAll('[data-relation-table]')];
    const 接続一覧 = () => [...面.querySelectorAll('[data-relation-edge]')];
    const 座標 = (引数, 枠 = 描画.getBoundingClientRect()) => ({ x: 引数.clientX - 枠.left, y: 引数.clientY - 枠.top });
    const 倍率変更 = (値, x, y) => {
        全体表示中 = false;
        const 次 = Math.max(Number(スライダー.min) / 100, Math.min(Number(スライダー.max) / 100, 値));
        const 基準 = 目標視点 ?? { 倍率, 左, 上 };
        if (次 === 基準.倍率) return;
        効果音('move');
        視点を変更(次, x - (x - 基準.左) * 次 / 基準.倍率, y - (y - 基準.上) * 次 / 基準.倍率, true);
    };
    const 全体表示 = (アニメーション = false) => {
        全体表示中 = true;
        const 次 = Math.min(1, Math.max(Number(スライダー.min) / 100, Math.min((画面.clientWidth - 32) / Math.max(幅, 1), (画面.clientHeight - 32) / Math.max(高さ, 1))));
        視点を変更(次, (画面.clientWidth - 幅 * 次) / 2, (画面.clientHeight - 高さ * 次) / 2, アニメーション);
    };
    function 視点を止める() {
        cancelAnimationFrame(視点移動);
        目標視点 = null;
    }
    function 視点を変更(次の倍率, 次の左, 次の上, アニメーション) {
        視点を止める();
        cancelAnimationFrame(惰性);
        if (!アニメーション || 動きを減らす.matches) {
            倍率 = 次の倍率; 左 = 次の左; 上 = 次の上;
            更新する();
            return;
        }
        const 開始倍率 = 倍率, 開始左 = 左, 開始上 = 上, 開始 = performance.now();
        目標視点 = { 倍率: 次の倍率, 左: 次の左, 上: 次の上 };
        const 描く = 時刻 => {
            const 割合 = Math.min(1, (時刻 - 開始) / 150), 進み = 1 - (1 - 割合) ** 3;
            倍率 = 開始倍率 + (次の倍率 - 開始倍率) * 進み;
            左 = 開始左 + (次の左 - 開始左) * 進み;
            上 = 開始上 + (次の上 - 開始上) * 進み;
            更新する();
            if (割合 < 1) 視点移動 = requestAnimationFrame(描く);
            else 目標視点 = null;
        };
        視点移動 = requestAnimationFrame(描く);
    }
    let 現在の配置, 配線更新か = true;
    const 経路一覧 = [];
    let 強調ID = null, 強調開始 = 0;
    let 表示する選択辺 = null;
    let 移動位置 = null, 位置反映中 = false;
    const 監視中のカード = new Set();
    const 配置 = () => {
        const カード = カード一覧();
        const 今のカード = new Set(カード);
        for (const 表 of 監視中のカード) {
            if (今のカード.has(表)) continue;
            サイズ.unobserve(表);
            監視中のカード.delete(表);
        }
        for (const 表 of カード) {
            if (監視中のカード.has(表)) continue;
            サイズ.observe(表, { box: 'border-box' });
            監視中のカード.add(表);
        }
        const 接続 = 接続一覧().filter(辺 => !辺.hasAttribute('data-relation-preview'))
            .map(({ dataset }) => ({ from: dataset.fromTable, to: dataset.toTable }));
        現在の配置 = 配置を計算(カード.map(表 => ({
            id: 表.dataset.relationTable, width: 表.offsetWidth, height: 表.offsetHeight
        })), 接続, 画面.clientWidth / Math.max(1, 画面.clientHeight));
        for (const 要素 of カード) {
            const 表 = 現在の配置.tables.get(要素.dataset.relationTable);
            const 下書き位置 = 移動位置?.id === 要素.dataset.relationTable ? 移動位置 : null;
            if (下書き位置 || 要素.hasAttribute('data-relation-x') && 要素.hasAttribute('data-relation-y')) {
                表.x = 下書き位置?.x ?? Number(要素.dataset.relationX);
                表.y = 下書き位置?.y ?? Number(要素.dataset.relationY);
                表.manual = true;
                現在の配置.width = Math.max(現在の配置.width, 表.x + 表.width + 24);
                現在の配置.height = Math.max(現在の配置.height, 表.y + 表.height + 24);
            }
            要素.style.left = 表.x + 'px';
            要素.style.top = 表.y + 'px';
        }
        ({ width: 幅, height: 高さ } = 現在の配置);
        配線更新か = true;
        if (全体表示中) 全体表示();
        else 更新する();
    };
    function 更新する() {
        const 百分率 = Math.round(倍率 * 100);
        スライダー.value = String(百分率);
        スライダー.setAttribute('aria-valuetext', 百分率 + '%');
        倍率表示.value = 百分率 + '%';
        if (描き直し) return;
        描き直し = requestAnimationFrame(() => { 描き直し = 0; 表示する(); });
    }
    // 経路とラベルは図の座標に保持し、視点だけの変更では列の計測を繰り返さない。
    function 配線を更新() {
        const 表の列 = new Map(カード一覧().map(表 => {
            const 表上端 = 表.getBoundingClientRect().top;
            const 列一覧 = new Map([...表.querySelectorAll('[data-relation-column]')].map(列 => {
                const 位置 = 列.getBoundingClientRect();
                return [列.dataset.relationColumn, ((位置.top + 位置.bottom) / 2 - 表上端) / 倍率];
            }));
            return [表.dataset.relationTable, 列一覧];
        }));
        const 対応 = new Map();
        for (const { dataset: 組 } of 面.querySelectorAll('[data-relation-pair]')) {
            if (!対応.has(組.relationPair)) 対応.set(組.relationPair, []);
            対応.get(組.relationPair).push(組);
        }
        経路一覧.length = 0;
        for (const [番号, 辺] of 接続一覧().entries()) {
            const { fromTable, toTable, relationEdge, relationId } = 辺.dataset;
            let 表示位置 = null;
            for (const [対, { fromColumn, toColumn }] of (対応.get(relationId ?? relationEdge) ?? []).entries()) {
                const 元 = 表の列.get(fromTable)?.get(fromColumn), 先 = 表の列.get(toTable)?.get(toColumn);
                if (元 === undefined || 先 === undefined) continue;
                const 経路 = 配線を計算(現在の配置, fromTable, toTable, 元, 先, 番号 + 対);
                経路一覧.push({ 辺, 経路 });
                if (表示位置 === null) {
                    const 区間 = 経路.slice(1).reduce((最長, 点, i) => {
                        const 前 = 経路[i], 長さ = Math.abs(点[0] - 前[0]) + Math.abs(点[1] - 前[1]);
                        return 長さ > 最長.長さ ? { 長さ, x: (点[0] + 前[0]) / 2, y: (点[1] + 前[1]) / 2 } : 最長;
                    }, { 長さ: 0, x: 経路[0][0], y: 経路[0][1] });
                    表示位置 = 区間;
                }
            }
            if (表示位置 === null && 辺.dataset.relationError === 'true') {
                const 元表 = 現在の配置.tables.get(fromTable), 先表 = 現在の配置.tables.get(toTable);
                if (元表) {
                    const 経路 = 先表
                        ? 配線を計算(現在の配置, fromTable, toTable, 22, 22, 番号)
                        : [[元表.x + 元表.width, 元表.y + 22], [元表.x + 元表.width + 80, 元表.y + 22]];
                    経路一覧.push({ 辺, 経路 });
                    表示位置 = { x: 経路[1][0], y: 経路[1][1] };
                }
            }
            辺.hidden = 表示位置 === null;
            if (表示位置) {
                辺.style.left = 表示位置.x + 'px';
                辺.style.top = 表示位置.y + 'px';
                const 編集 = 辺.nextElementSibling;
                if (編集?.hasAttribute('data-relation-name-editor')) {
                    編集.style.left = 辺.style.left;
                    編集.style.top = 辺.style.top;
                }
            }
        }
    }
    function 表示する() {
        const 比 = window.devicePixelRatio || 1;
        const 横 = Math.round(画面.clientWidth * 比), 縦 = Math.round(画面.clientHeight * 比);
        if (描画.width !== 横 || 描画.height !== 縦) { 描画.width = 横; 描画.height = 縦; }
        面.style.transform = 'translate(' + 左 + 'px,' + 上 + 'px) scale(' + 倍率 + ')';
        面.style.setProperty('--関係名倍率補正', String(Math.max(1, 1 / 倍率)));
        全文ヒントを更新();
        線.setTransform(比, 0, 0, 比, 0, 0);
        線.clearRect(0, 0, 画面.clientWidth, 画面.clientHeight);
        画面.dataset.relationOverview = String(倍率 < .65);
        if (配線更新か) {
            配線を更新();
            配線更新か = false;
        }
        if (表示する選択辺 && !表示する選択辺.hidden && 面.contains(表示する選択辺)) {
            const 枠 = 描画.getBoundingClientRect();
            const 辺の枠 = 表示する選択辺.getBoundingClientRect();
            表示する選択辺 = null;
            if (辺の枠.left < 枠.left || 辺の枠.right > 枠.right || 辺の枠.top < 枠.top || 辺の枠.bottom > 枠.bottom) {
                全体表示中 = false;
                視点を変更(倍率, 左 + (枠.left + 枠.right - 辺の枠.left - 辺の枠.right) / 2,
                    上 + (枠.top + 枠.bottom - 辺の枠.top - 辺の枠.bottom) / 2, true);
            }
        }
        const 強調時間 = performance.now() - 強調開始;
        const 強調中 = 強調ID !== null && 強調時間 < 1450;
        const 選択順 = ({ 辺 }) => 強調中 && 辺.dataset.relationId === 強調ID ? 3 : 辺.getAttribute('aria-pressed') === 'true' ? 2 : Number(辺 === ホバー辺);
        for (const { 辺, 経路 } of [...経路一覧].sort((a, b) => 選択順(a) - 選択順(b))) {
            const 選択中 = 辺.getAttribute('aria-pressed') === 'true';
            const エラー = 辺.dataset.relationError === 'true';
            const 強調 = 強調中 && 辺.dataset.relationId === 強調ID;
            if (選択中) {
                線.setLineDash([]);
                線.strokeStyle = '#fbfcf8';
                線.lineWidth = 5;
                経路を描く(経路);
            }
            線.strokeStyle = エラー ? '#ad3d2f' : 選択中 || 辺 === ホバー辺 ? '#115948' : '#578072';
            線.lineWidth = 強調 ? 4 + 2 * Math.sin(強調時間 / 85) : 選択中 || 辺 === ホバー辺 ? 2.6 : 1.25;
            線.setLineDash(エラー || 辺.hasAttribute('data-relation-preview') ? [5, 4] : []);
            経路を描く(経路);
            線.setLineDash([]);
            端点を描く(経路[0], 経路[1], 辺.dataset.relationOptional === 'true');
            端点を描く(経路.at(-1), 経路.at(-2), false);
        }
        if (強調中) 更新する();
        if (接続中) {
            const 枠 = 描画.getBoundingClientRect();
            const { 始点, x, y, 判定 } = 接続中;
            線.strokeStyle = 判定 === 'NG' ? '#ad3d2f' : '#247c64'; 線.lineWidth = 2;
            線.setLineDash([5, 4]);
            for (const 端子 of 始点) {
                const 元 = 端子.getBoundingClientRect();
                const x1 = (x > 元.right - 枠.left ? 元.right : 元.left) - 枠.left, y1 = (元.top + 元.bottom) / 2 - 枠.top;
                const 中 = (x1 + x) / 2;
                線.beginPath();
                線.moveTo(x1, y1); 線.lineTo(中, y1); 線.lineTo(中, y); 線.lineTo(x, y);
                線.stroke();
            }
            線.setLineDash([]);
        }
    }
    function ホバーを更新(引数) {
        const 辺 = 引数?.target.closest('[data-relation-id]') ?? (引数?.target === 画面 ? 辺を選ぶ(引数) : null);
        画面.toggleAttribute('data-relation-line-hover', !!辺 && 引数.target === 画面);
        const 対象 = 辺 ?? 引数?.target.closest('[data-relation-caption],[data-relation-column],[data-relation-panel] button');
        if (対象 !== ホバー対象) {
            ホバー対象 = 対象;
            全文ヒントを更新();
            if (対象 && 引数?.isTrusted) 効果音('tick');
        }
        if (辺 !== ホバー辺) {
            ホバー辺?.removeAttribute('data-relation-hover');
            ホバー辺 = 辺;
            ホバー辺?.setAttribute('data-relation-hover', 'true');
            更新する();
        }
    }
    function 全文ヒントを更新() {
        if (!全文ヒント) return;
        const 候補 = '[data-relation-caption],[data-relation-column]';
        const フォーカス = document.activeElement;
        const 対象 = ホバー対象?.matches(候補) ? ホバー対象 :
            フォーカス?.matches(候補) && フォーカス.matches(':focus-visible') ? フォーカス : null;
        if (操作?.移動か || !対象 || !面.contains(対象)) { 全文ヒント.hidden = true; return; }
        const ラベル = [...対象.querySelectorAll(':scope > [data-relation-label]')];
        const 枠 = 描画.getBoundingClientRect();
        const 位置 = 対象.getBoundingClientRect();
        if (!ラベル.some(項目 => 項目.scrollWidth > 項目.clientWidth ||
            項目.dataset.relationLabel && 項目.dataset.relationLabel !== 項目.textContent.trim()) ||
            位置.right <= 枠.left || 位置.left >= 枠.right || 位置.bottom <= 枠.top || 位置.top >= 枠.bottom) {
            全文ヒント.hidden = true;
            return;
        }
        const 表示内容 = ラベル.map(項目 => 項目.dataset.relationLabel || 項目.textContent.trim()).join('\n');
        if (全文ヒント.textContent !== 表示内容) 全文ヒント.textContent = 表示内容;
        全文ヒント.hidden = false;
        const 横 = Math.max(8, Math.min(位置.left - 枠.left, 画面.clientWidth - 全文ヒント.offsetWidth - 8));
        const 下 = 位置.bottom - 枠.top + 5;
        const 縦 = 下 + 全文ヒント.offsetHeight <= 画面.clientHeight ? 下 : 位置.top - 枠.top - 全文ヒント.offsetHeight - 5;
        全文ヒント.style.left = `${横}px`;
        全文ヒント.style.top = `${Math.max(4, 縦)}px`;
    }
    function 参照先を評価(引数, 端子一覧) {
        const 表 = document.elementFromPoint(引数.clientX, 引数.clientY)?.closest('[data-relation-table]');
        if (!表 || !面.contains(表)) return { 表: null, 判定: null };
        const キー = [...表.querySelectorAll('[data-relation-key-order]')]
            .sort((左, 右) => Number(左.dataset.relationKeyOrder) - Number(右.dataset.relationKeyOrder));
        const 一致 = キー.length === 端子一覧.length &&
            キー.every((列, i) => 列.dataset.relationColumnType === 端子一覧[i].dataset.relationColumnType);
        return { 表, 判定: 一致 ? 'OK' : 'NG' };
    }
    function 参照先を強調(表, 判定) {
        if (評価した表 === 表 && 評価した表?.dataset.relationDropMatch === 判定) return;
        if (評価した表) delete 評価した表.dataset.relationDropMatch;
        評価した表 = 表;
        if (表) {
            表.dataset.relationDropMatch = 判定;
        }
    }
    function 経路を描く(経路) {
        線.beginPath();
        線.moveTo(左 + 経路[0][0] * 倍率, 上 + 経路[0][1] * 倍率);
        for (let i = 1; i < 経路.length; i++) 線.lineTo(左 + 経路[i][0] * 倍率, 上 + 経路[i][1] * 倍率);
        線.stroke();
    }
    function 端点を描く([x, y], [外側], NULL可) {
        const 向き = Math.sign(外側 - x);
        x = 左 + x * 倍率; y = 上 + y * 倍率;
        const 大きさ = Math.max(2.4, Math.min(5, 倍率 * 5));
        const 中心 = x + 向き * (大きさ + 1);
        線.save();
        線.lineWidth = 1.2;
        線.fillStyle = '#fbfcf8';
        線.beginPath();
        線.arc(中心, y, NULL可 ? 大きさ : 大きさ * .6, 0, 2 * Math.PI);
        線.fill();
        線.stroke();
        if (!NULL可) {
            const 歯 = 中心 + 向き * 大きさ * 1.35;
            線.beginPath();
            線.moveTo(中心 + 向き * 大きさ * .6, y);
            線.lineTo(歯, y); 線.lineTo(歯, y + 大きさ * .56);
            線.stroke();
        }
        線.restore();
    }
    function ポインター開始(引数) {
        if (引数.button !== 0 || 操作) return;
        クリック抑止 = false;
        if (引数.target.closest('[data-relation-panel]')) return;
        if (引数.pointerType === 'mouse' && 引数.target === 画面 && 辺を選ぶ(引数)) return;
        const 端子 = 引数.target.closest('[data-relation-column]:enabled');
        const カード = !位置反映中 && 画面.dataset.relationDrop === 'true' && 引数.target.closest('[data-relation-caption]')
            ? 引数.target.closest('[data-relation-table]') : null;
        if (!端子 && !カード && 引数.target.closest('[data-relation-stage] article,button')) return;
        cancelAnimationFrame(惰性);
        視点を止める();
        const { x, y } = 座標(引数);
        const 元表 = カード ?? 端子?.closest('[data-relation-table]');
        const 表ID = 元表?.dataset.relationTable;
        const 表位置 = カード ? 現在の配置.tables.get(表ID) : null;
        const 開始位置 = 表位置 && { x: 表位置.x, y: 表位置.y };
        const 端子一覧 = !端子 ? [] : 端子.hasAttribute('data-relation-order')
            ? [...端子.closest('[data-relation-table]').querySelectorAll('[data-relation-order]')]
                .sort((左, 右) => Number(左.dataset.relationOrder) - Number(右.dataset.relationOrder))
            : [端子];
        if (元表) 編集監視.takeRecords();
        操作 = { id: 引数.pointerId, DB: 画面.dataset.relationDb, 端子一覧, カード, 元表, 表ID, 開始位置, x, y, 前X: x, 前Y: y, 速X: 0, 速Y: 0, 時刻: performance.now(), 移動か: false };
    }
    function ポインター移動(引数) {
        if (操作?.id !== 引数.pointerId) return;
        const { x, y } = 座標(引数);
        if (!操作.移動か) {
            if (Math.hypot(x - 操作.x, y - 操作.y) < 5) return;
            操作.移動か = true;
            画面.setPointerCapture(引数.pointerId);
            画面.classList.add('関係図移動中');
            操作.カード?.classList.add('関係表移動中');
            ホバーを更新(null);
        }
        if (操作.開始位置) {
            全体表示中 = false;
            const 位置 = 値 => Math.round(Math.min(2147483647, Math.max(0, 値)));
            移動位置 = { id: 操作.表ID, x: 位置(操作.開始位置.x + (x - 操作.x) / 倍率),
                y: 位置(操作.開始位置.y + (y - 操作.y) / 倍率) };
            // ドラッグ中の差分はこの表の座標だけ。全表の再計測は確定・中断時に行う。
            const 表 = 現在の配置.tables.get(操作.表ID);
            if (!表 || !面.contains(操作.カード)) { 中断(); return; }
            表.x = 移動位置.x;
            表.y = 移動位置.y;
            表.manual = true;
            操作.カード.style.left = 表.x + 'px';
            操作.カード.style.top = 表.y + 'px';
            配線更新か = true;
        }
        else if (操作.端子一覧.length) {
            const { 表, 判定 } = 参照先を評価(引数, 操作.端子一覧);
            参照先を強調(表, 判定);
            接続中 = { 始点: 操作.端子一覧, x, y, 判定 };
        }
        else {
            全体表示中 = false;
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
        const 確定か = 引数.type === 'pointerup' && (!前.元表 ||
            (!編集監視.takeRecords().length && 編集対象か(前.DB, 前.元表) && 面.contains(前.元表) && 前.元表.dataset.relationTable === 前.表ID &&
             前.端子一覧.every(端子 => 前.元表.contains(端子) && !端子.disabled)));
        操作 = 接続中 = null;
        if (画面.hasPointerCapture(前.id)) 画面.releasePointerCapture(前.id);
        参照先を強調(null, null);
        画面.classList.remove('関係図移動中');
        if (前.カード) {
            前.カード.classList.remove('関係表移動中');
            if (!面.contains(前.カード)) 面.querySelector('.関係表移動中')?.classList.remove('関係表移動中');
        }
        if (前.移動か) {
            クリック抑止 = true;
            if (前.開始位置) {
                const 位置 = 移動位置;
                if (確定か && 位置 && (位置.x !== 前.開始位置.x || 位置.y !== 前.開始位置.y)) {
                    位置反映中 = true;
                    void 参照.invokeMethodAsync('MoveRelationshipTable', 前.DB, 位置.id, 位置.x, 位置.y)
                            .then(成功 => { if (!停止.signal.aborted) 効果音(成功 ? 'confirm' : 'error'); })
                        .catch(console.error).finally(() => {
                            位置反映中 = false;
                            移動位置 = null;
                            if (!停止.signal.aborted) 配置();
                        });
                } else {
                    移動位置 = null;
                    配置();
                }
            } else if (確定か && 前.端子一覧.length) {
                const { 表, 判定 } = 参照先を評価(引数, 前.端子一覧);
                if (判定 === 'OK') {
                    void 参照.invokeMethodAsync('ConnectRelationshipTables', 前.DB, 前.表ID,
                        前.端子一覧.map(端子 => 端子.dataset.relationColumn), 表.dataset.relationTable)
                        .then(成功 => { if (!停止.signal.aborted && 成功) 効果音('success'); }).catch(console.error);
                } else if (判定 === 'NG') {
                    効果音('cancel');
                }
            } else if (確定か && performance.now() - 前.時刻 < 90 && !動きを減らす.matches) {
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
    画面.addEventListener('pointermove', 引数 => { if (!操作) ホバーを更新(引数); }, 設定);
    画面.addEventListener('pointerleave', () => ホバーを更新(null), 設定);
    画面.addEventListener('focusin', 全文ヒントを更新, 設定);
    画面.addEventListener('focusout', 更新する, 設定);
    document.addEventListener('pointermove', ポインター移動, 設定);
    document.addEventListener('pointerup', ポインター終了, 設定);
    document.addEventListener('pointercancel', ポインター終了, 設定);
    function 中断(pointerId = 操作?.id) {
        if (操作) ポインター終了({ pointerId, type: 'pointercancel' });
    }
    function 編集を中断() {
        ドラッグ元 = null;
        if (操作?.元表) 中断();
    }
    const 編集監視 = new MutationObserver(編集を中断);
    編集監視.observe(画面, { attributes: true, attributeFilter: ['data-relation-db', 'data-relation-drop'] });
    グラフ移動の中断を監視(画面, 中断, 設定);
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape' || event.isComposing || event.keyCode === 229) return;
        ドラッグ元 = null;
        if (!操作?.移動か) return;
        event.preventDefault();
        event.stopPropagation();
        中断();
    }, { ...設定, capture: true });
    画面.addEventListener('dblclick', 引数 => {
        if (引数.target.closest('[data-relation-caption]') && 画面.dataset.relationDrop === 'true') 効果音('edit');
    }, 設定);
    文書.addEventListener('click', 引数 => {
        const 警告 = 引数.target.closest('[data-relation-focus]');
        if (警告) {
            const ID = 警告.dataset.relationFocus;
            const 経路 = 経路一覧.filter(項目 => 項目.辺.dataset.relationId === ID).flatMap(項目 => 項目.経路);
            if (経路.length) {
                const x = 経路.map(点 => 点[0]), y = 経路.map(点 => 点[1]);
                全体表示中 = false;
                視点を変更(倍率, 画面.clientWidth / 2 - (Math.min(...x) + Math.max(...x)) * 倍率 / 2,
                    画面.clientHeight / 2 - (Math.min(...y) + Math.max(...y)) * 倍率 / 2, true);
                if (!動きを減らす.matches) { 強調ID = ID; 強調開始 = performance.now(); }
                更新する();
            }
        }
    }, 設定);
    画面.addEventListener('click', 引数 => {
        if (クリック抑止 && 引数.detail !== 0) { クリック抑止 = false; 引数.preventDefault(); 引数.stopPropagation(); return; }
        if (引数.target === 画面) {
            const 辺 = 辺を選ぶ(引数);
            if (!辺) return;
            if (引数.isTrusted) 効果音('select');
            辺.click();
        }
    }, { ...設定, capture: true });
    function 辺を選ぶ(引数) {
        const 点 = 座標(引数);
        const x = (点.x - 左) / 倍率, y = (点.y - 上) / 倍率;
        let 最近 = 5 / 倍率, 選択;
        for (const { 辺, 経路 } of 経路一覧) {
            if (辺.hasAttribute('data-relation-preview')) continue;
            for (let i = 1; i < 経路.length; i++) {
                const [ax, ay] = 経路[i - 1], [bx, by] = 経路[i];
                const dx = Math.max(Math.min(ax, bx) - x, 0, x - Math.max(ax, bx));
                const dy = Math.max(Math.min(ay, by) - y, 0, y - Math.max(ay, by));
                const 距離 = Math.hypot(dx, dy);
                if (距離 < 最近) { 最近 = 距離; 選択 = 辺; }
            }
        }
        return 選択;
    }
    画面.addEventListener('wheel', 引数 => {
        if (引数.target.closest('[data-relation-panel]')) return;
        引数.preventDefault();
        const { x, y } = 座標(引数);
        倍率変更((目標視点?.倍率 ?? 倍率) * Math.exp(-引数.deltaY * .0015), x, y);
    }, { ...設定, passive: false });
    スライダー.addEventListener('input', () => {
        倍率変更(スライダー.valueAsNumber / 100, 画面.clientWidth / 2, 画面.clientHeight / 2);
    }, 設定);
    操作欄.querySelector('[data-graph-zoom-fit]').addEventListener('click', () => 全体表示(true), 設定);
    画面.addEventListener('keydown', 引数 => {
        if (引数.target !== 画面) return;
        const 移動 = { ArrowLeft: [32, 0], ArrowRight: [-32, 0], ArrowUp: [0, 32], ArrowDown: [0, -32] }[引数.key];
        if (!移動) return;
        引数.preventDefault();
        全体表示中 = false;
        効果音('move');
        視点を変更(目標視点?.倍率 ?? 倍率, (目標視点?.左 ?? 左) + 移動[0], (目標視点?.上 ?? 上) + 移動[1], true);
    }, 設定);
    const サイズ = new ResizeObserver(配置);
    サイズ.observe(画面);
    const 内容 = new MutationObserver(変更 => {
        for (const 項目 of 変更) {
            if (項目.attributeName === 'aria-pressed') {
                if (項目.target.matches('[data-relation-edge][aria-pressed="true"]')) 表示する選択辺 = 項目.target;
                else if (表示する選択辺 === 項目.target) 表示する選択辺 = null;
            } else 配線更新か = true;
        }
        if (表示する選択辺 && !面.contains(表示する選択辺)) 表示する選択辺 = null;
        if (変更.some(項目 => 項目.type === 'childList' || 配置属性.includes(項目.attributeName))) 配置();
        else 更新する();
    });
    const 配置属性 = ['data-relation-table', 'data-from-table', 'data-to-table', 'data-relation-preview', 'data-relation-x', 'data-relation-y'];
    内容.observe(面, { childList: true, subtree: true, characterData: true, attributes: true,
        attributeFilter: [...配置属性, 'aria-pressed', 'data-relation-edge', 'data-relation-id', 'data-relation-column',
            'data-relation-pair', 'data-from-column', 'data-to-column', 'data-relation-optional', 'data-relation-error'] });
    const 表示操作 = グラフ表示を初期化(文書, 配置);
    配置();
    return {
        // 型候補の非同期処理が完了する前に確定しても、確定時の入力を使う。
        列型を読む() { return 画面.querySelector('.関係列入力 [role="combobox"]')?.value ?? null; },
        dispose() { 編集監視.disconnect(); 停止.abort(); 表示操作.dispose(); サイズ.disconnect(); 内容.disconnect(); 視点を止める(); cancelAnimationFrame(描き直し); cancelAnimationFrame(惰性); }
    };
}

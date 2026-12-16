export function 全選択キー(イベント) {
    return !イベント.isComposing && !イベント.altKey && !イベント.shiftKey &&
        (イベント.ctrlKey || イベント.metaKey) && イベント.key.toLowerCase() === 'a';
}

export function コード位置をスクロール(要素, {top, left}) {
    ホイール移動.get(要素)?.取消す();
    const behavior = コードのスクロール動作(要素);
    要素.scrollTo({top, left, behavior});
}

export function コード欄を表示(要素) {
    要素.scrollIntoView({block: 'nearest', inline: 'nearest', behavior: コードのスクロール動作(要素)});
}

function コードのスクロール動作(要素) {
    return 要素.ownerDocument.defaultView.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth';
}

const ホイール移動 = new WeakMap();

export function コードのホイール操作(根, スクロール先) {
    const 終了 = new AbortController();
    const 操作中 = new Set();
    const 窓 = 根.ownerDocument.defaultView;
    const 動きを減らす = 窓.matchMedia('(prefers-reduced-motion: reduce)');
    const 取消す = () => { for (const 移動 of 操作中) 移動.取消す(); };
    const 設定 = {signal: 終了.signal};

    function 目標を加える(要素, 軸, 量) {
        if (!要素 || !量) return false;
        const 横 = 軸 === 'scrollLeft';
        const 上限 = () => 横 ? 要素.scrollWidth - 要素.clientWidth : 要素.scrollHeight - 要素.clientHeight;
        const 現在 = 要素[軸];
        let 移動 = ホイール移動.get(要素);
        const 旧 = 移動?.目標[軸];
        const 基準 = 旧 != null && Math.sign(旧 - 現在) === Math.sign(量) ? 旧 : 現在;
        const 次 = Math.max(0, Math.min(上限(), 基準 + 量));
        if (Math.abs(次 - 現在) < 0.5 && 旧 == null) return false;
        if (動きを減らす.matches) {
            移動?.取消す();
            要素[軸] = 次;
            return true;
        }
        if (!移動) {
            let 予約 = 0;
            let 前の時刻 = 窓.performance.now();
            移動 = {目標: {}, 取消す() {
                窓.cancelAnimationFrame(予約);
                ホイール移動.delete(要素);
                操作中.delete(移動);
            }};
            const 進める = 時刻 => {
                const 割合 = 1 - Math.exp(-Math.min(48, Math.max(1, 時刻 - 前の時刻)) / 65);
                前の時刻 = 時刻;
                for (const 軸 of Object.keys(移動.目標)) {
                    const 横 = 軸 === 'scrollLeft';
                    const 最終 = Math.min(移動.目標[軸], 横 ? 要素.scrollWidth - 要素.clientWidth : 要素.scrollHeight - 要素.clientHeight);
                    const 差 = 最終 - 要素[軸];
                    if (Math.abs(差) <= 1 || 動きを減らす.matches) {
                        要素[軸] = 最終;
                        delete 移動.目標[軸];
                    } else {
                        const 距離 = Math.sign(差) * Math.max(1, Math.abs(差) * 割合);
                        要素[軸] += 距離;
                    }
                }
                if (要素.isConnected && Object.keys(移動.目標).length) 予約 = 窓.requestAnimationFrame(進める);
                else 移動.取消す();
            };
            // 診断などから開始したネイティブの移動をここで止め、ホイール入力を優先する。
            要素.scrollTo({top: 要素.scrollTop, left: 要素.scrollLeft, behavior: 'instant'});
            ホイール移動.set(要素, 移動);
            操作中.add(移動);
            予約 = 窓.requestAnimationFrame(進める);
        }
        移動.目標[軸] = 次;
        return true;
    }

    function 親を動かす(要素, 軸, 量) {
        for (let 親 = 根.parentElement; 親; 親 = 親.parentElement) {
            const 様式 = 窓.getComputedStyle(親);
            const overflow = 軸 === 'scrollLeft' ? 様式.overflowX : 様式.overflowY;
            if (親 === 根.ownerDocument.scrollingElement || /^(auto|scroll)$/.test(overflow)) {
                if (親 !== 要素 && 目標を加える(親, 軸, 量)) return;
            }
        }
    }

    根.addEventListener('wheel', イベント => {
        if (!イベント.cancelable || イベント.defaultPrevented || イベント.ctrlKey || イベント.metaKey) return;
        const [横, 縦] = スクロール先(イベント);
        const 単位 = イベント.deltaMode;
        const 行高 = 単位 === 1 ? parseFloat(窓.getComputedStyle(イベント.target).lineHeight) || 16 : 1;
        const 横量 = (イベント.deltaX || (イベント.shiftKey ? イベント.deltaY : 0)) * (単位 === 2 ? 横?.clientWidth ?? 根.clientWidth : 行高);
        const 縦量 = (イベント.shiftKey && !イベント.deltaX ? 0 : イベント.deltaY) * (単位 === 2 ? 縦?.clientHeight ?? 根.clientHeight : 行高);
        const 横を移動 = 目標を加える(横, 'scrollLeft', 横量);
        const 縦を移動 = 目標を加える(縦, 'scrollTop', 縦量);
        if (!横を移動 && !縦を移動) return;
        イベント.preventDefault();
        if (横量 && !横を移動) 親を動かす(横, 'scrollLeft', 横量);
        if (縦量 && !縦を移動) 親を動かす(縦, 'scrollTop', 縦量);
    }, {...設定, passive: false});
    for (const 種類 of ['pointerdown', 'touchstart', 'keydown']) {
        根.addEventListener(種類, 取消す, {...設定, capture: true, passive: true});
    }
    return () => { 終了.abort(); 取消す(); };
}

export function コードシンボルを強調(現在を読む, 調べる, 描画する) {
    let 前, 結果, 予約 = 0, 世代 = 0, 破棄済み = false;
    const 同じ版 = (現在, 旧) => 現在?.文書 === 旧?.文書 && 現在?.版 === 旧?.版;
    const 合う = (現在, 旧) => 同じ版(現在, 旧) && 現在?.位置 === 旧?.位置;
    function 更新() {
        if (破棄済み) return;
        const 現在 = 現在を読む();
        if (合う(現在, 前)) return;
        if (現在 && 同じ版(現在, 前) && 結果 &&
            結果.active.from <= 現在.位置 && 現在.位置 < 結果.active.to) {
            前 = 現在;
            return;
        }
        前 = 現在;
        clearTimeout(予約);
        const 回 = ++世代;
        if (結果) { 結果 = undefined; 描画する(null); }
        if (!現在) return;
        予約 = setTimeout(async () => {
            try {
                const 次 = await 調べる(現在);
                if (回 !== 世代 || !合う(現在を読む(), 現在)) return;
                if (次?.active && Array.isArray(次.ranges)) { 結果 = 次; 描画する(次); }
            } catch (error) {
                if (回 === 世代) console.error('コードの参照を解析できませんでした。', error);
            }
        }, 140);
    }
    return {更新, 破棄() {
        clearTimeout(予約);
        世代++;
        破棄済み = true;
    }};
}

// 比較欄は別にバンドルされるため、同じ文書のコピー順を両モジュールで共有する。
const 保留コピー = Symbol.for('Seamless.Management.pendingCopy');

export async function コードをコピー(ボタン, 本文) {
    const 文書 = ボタン.ownerDocument;
    const 枠 = ボタン.parentElement;
    let 通知 = 枠.querySelector(':scope > [data-コードコピー結果]');
    if (!通知) {
        通知 = 文書.createElement('small');
        通知.dataset.コードコピー結果 = '';
        通知.setAttribute('role', 'status');
        ボタン.after(通知);
    }
    通知.textContent = '';
    文書[保留コピー]?.();
    const 監視 = new AbortController();
    const 取り消す = () => {
        監視.abort();
        delete 文書[保留コピー];
    };
    文書[保留コピー] = 取り消す;
    const 設定 = {capture: true, signal: 監視.signal};
    文書.addEventListener('copy', 取り消す, 設定);
    文書.addEventListener('cut', 取り消す, 設定);
    // Blazor からの書き込みは copy イベントを発生させない。サーバーの応答を待つ前に順序を確定する。
    文書.addEventListener('click', イベント => {
        if (イベント.target.closest?.('[data-テキストコピー]:not(:disabled)')) 取り消す();
    }, 設定);
    const 最新 = () => 文書[保留コピー] === 取り消す;
    let 結果;
    try {
        const {navigator: {clipboard}, ClipboardItem, Blob} = 文書.defaultView;
        if (typeof 本文 !== 'function') {
            await clipboard.writeText(本文);
        } else if (ClipboardItem && clipboard.write) {
            const データ = Promise.resolve().then(本文).then(値 => {
                if (!最新()) throw new DOMException('別のコピーが開始されました。', 'AbortError');
                return new Blob([値], {type: 'text/plain'});
            });
            // 書き込みが先に拒否されたときも、遅れて失敗する本文取得を未処理にしない。
            const 書き込む = async () => clipboard.write([new ClipboardItem({'text/plain': データ})]);
            await Promise.all([データ, 書き込む()]);
        } else {
            const 値 = await 本文();
            if (最新()) await clipboard.writeText(値);
        }
        結果 = ボタン.dataset.コピー成功;
    } catch {
        結果 = ボタン.dataset.コピー失敗;
    } finally {
        if (最新()) {
            取り消す();
            通知.textContent = 結果;
        }
    }
}

export function コード入力操作を初期化(根) {
    const 終了 = new AbortController();
    const 全文 = (枠, 入力) => {
        const 宣言 = Array.from(枠.querySelectorAll('.固定コード行'));
        return 宣言.length ? [宣言[0].textContent, 入力.value, 宣言[1]?.textContent].filter(行 => 行 != null).join('\n') : 入力.value;
    };
    根.addEventListener('keydown', イベント => {
        const 入力 = イベント.target;
        if (入力.matches('textarea') && 入力.closest('[data-コード操作]') && 全選択キー(イベント)) {
            イベント.preventDefault();
            入力.select();
        }
    }, {capture: true, signal: 終了.signal});
    根.addEventListener('copy', イベント => {
        const 入力 = イベント.target;
        if (!入力.matches('textarea') || 入力.selectionStart !== 0 || 入力.selectionEnd !== 入力.value.length) return;
        const 枠 = 入力.closest('[data-コード操作]');
        if (!枠?.querySelector('.固定コード行') || !イベント.clipboardData) return;
        イベント.clipboardData.setData('text/plain', 全文(枠, 入力));
        イベント.preventDefault();
    }, {signal: 終了.signal});
    根.addEventListener('click', イベント => {
        const ボタン = イベント.target.closest('[data-コードコピー]');
        if (!ボタン) return;
        const 枠 = ボタン.closest('[data-コード操作]');
        const 入力 = 枠?.querySelector('textarea');
        if (!入力) return;
        void コードをコピー(ボタン, 全文(枠, 入力));
    }, {signal: 終了.signal});
    return 終了;
}

export function コードの高さを確保(要素, 最小) {
    const 作業領域 = 要素.closest('.作業領域');
    const 文書 = 要素.closest('.文書領域');
    const 下余白 = 文書 ? parseFloat(getComputedStyle(文書).paddingBottom) || 0 : 0;
    const 下端 = Math.min(window.innerHeight, 作業領域?.getBoundingClientRect().bottom ?? window.innerHeight);
    const 高さ = 下端 - Math.max(0, 要素.getBoundingClientRect().top) - 下余白;
    return Math.max(最小, Math.floor(高さ));
}

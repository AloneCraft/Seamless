import {入力欄の対,入力欄に適用,行全体の選択,描画値の判定} from './editor-input.js';
import {色付け} from './csharp-highlight.js';

const 操作メニュー所有者 = new WeakMap();

export function 段階図をスクロール(図, 方向) {
    const 動きを減らす = matchMedia("(prefers-reduced-motion: reduce)").matches;
    図.scrollBy({ left: 方向 * Math.max(128, 図.clientWidth - 64), behavior: 動きを減らす ? "instant" : "smooth" });
}

export function 段階図の対応コードを表示(強調, フォーカス) {
    const 欄 = 強調?.closest("pre");
    const 範囲 = 強調?.getClientRects()[0];
    if (!欄 || !範囲) return;
    const 枠 = 欄.getBoundingClientRect();
    if (範囲.left < 枠.left || 範囲.right > 枠.right) {
        欄.scrollLeft += 範囲.left - 枠.left - 16;
    }
    if (フォーカス) {
        強調.scrollIntoView({ block: "center", inline: "nearest" });
        強調.focus({ preventScroll: true });
    }
}

export function 作業スクロールを確保(根) {
    const 作業 = 根.querySelector('.作業領域');
    if (!作業) return;
    const 本文 = 作業.querySelector('.DB作業内容') ?? 作業;
    let スクロール = 作業;
    while (スクロール && !/^(auto|scroll)$/.test(getComputedStyle(スクロール).overflowY)) {
        スクロール = スクロール.parentElement;
    }
    スクロール ??= document.scrollingElement;
    if (!スクロール) return;
    const 上端 = スクロール === document.scrollingElement ? 0 : スクロール.getBoundingClientRect().top + スクロール.clientTop;
    // 読み込み中や短い文書でも、ブラウザーが元のスクロール位置を切り詰めない高さを確保する。
    const 必要高さ = 上端 + スクロール.clientHeight - 本文.getBoundingClientRect().top;
    本文.style.minBlockSize = スクロール.scrollTop > 0 ? Math.max(0, Math.ceil(必要高さ)) + 'px' : '';
}

export function IME入力を保護(根) {
    let 変換対象 = null;
    const 変換開始 = 引数 => { 変換対象 = 引数.target; };
    const 変換終了 = 引数 => { if (変換対象 === 引数.target) 変換対象 = null; };
    const 変換中か = 引数 => 引数.isComposing || 引数.keyCode === 229 || 変換対象 === 引数.target;
    const キー = 引数 => {
        // IMEの確定・取消自体はブラウザーへ渡し、アプリの確定・取消だけを止める。
        if ((引数.key === 'Enter' || 引数.key === 'Escape') && 変換中か(引数)) 引数.stopPropagation();
    };
    根.addEventListener('compositionstart', 変換開始, true);
    根.addEventListener('compositionend', 変換終了, true);
    根.addEventListener('keydown', キー, true);
    return {
        変換中か,
        dispose() { 変換対象 = null; 根.removeEventListener('compositionstart', 変換開始, true); 根.removeEventListener('compositionend', 変換終了, true); 根.removeEventListener('keydown', キー, true); }
    };
}

export function メニューを開く(要素, 起点, X, Y, 中央か, 参照, 戻り先 = 起点) {
    let 破棄済みか = false;
    // 変形した図面の内側では fixed も図面基準になるため、型候補だけを表示領域の座標へ戻す。
    const 図の型候補か = 要素.classList.contains('型候補一覧') && 起点?.closest('[data-relation-stage]');
    if (図の型候補か) { 要素.setAttribute('popover', 'manual'); 要素.showPopover(); }
    const 元の行 = 起点?.closest?.('[data-対象-id]');
    if (元の行) 操作メニュー所有者.set(要素, 元の行);
    const 元のフォーカス = document.activeElement;
    if (戻り先 === 起点 && (中央か || 元の行?.contains(元のフォーカス))) 戻り先 = 元のフォーカス;
    const 親の行 = 元の行?.closest('[data-tree-children]')?.previousElementSibling;
    let 閉鎖時に戻すか = true, メニュー内フォーカスか = false;
    const フォーカス変更 = 引数 => { メニュー内フォーカスか = 要素.contains(引数.target); };
    const フォーカスを戻す = () => {
        for (const 候補 of [戻り先, 起点, 親の行]) {
            if (候補?.isConnected && !候補.disabled && !候補.closest('[hidden],[inert]')) { 候補.focus(); break; }
        }
    };
    const IME = IME入力を保護(要素);
    const 配置 = () => {
        if (破棄済みか) return;
        const 幅 = window.innerWidth, 高さ = window.innerHeight;
        要素.style.maxHeight = `${Math.max(100, 高さ - 24)}px`;
        const 枠 = 要素.getBoundingClientRect();
        let 左 = X, 上 = Y;
        if (中央か) { 左 = (幅 - 枠.width) / 2; 上 = Math.min(120, 高さ / 6); }
        else if (!X && !Y && 起点?.getBoundingClientRect) { const 対象 = 起点.getBoundingClientRect(); 左 = 対象.left; 上 = 対象.bottom + 6; }
        if (上 + 枠.height > 高さ - 12) 上 = Math.max(12, 上 - 枠.height - 10);
        要素.style.left = `${Math.max(12, Math.min(左, 幅 - 枠.width - 12))}px`;
        要素.style.top = `${Math.max(12, 上)}px`;
        要素.style.visibility = 'visible';
    };
    const 閉じる = (戻すか) => { if (破棄済みか) return; 閉鎖時に戻すか = 戻すか; if (戻すか) フォーカスを戻す(); 参照.invokeMethodAsync('閉じるAsync'); };
    const 閉鎖音 = () => 要素.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'close' }));
    const 外側 = (引数) => { if (!要素.contains(引数.target) && (中央か || !起点?.contains?.(引数.target))) { 閉鎖音(); 閉じる(false); } };
    const キー = (引数) => {
        if (IME.変換中か(引数)) return;
        if (引数.key === 'Escape') { 引数.preventDefault(); 引数.stopPropagation(); 閉鎖音(); 閉じる(true); return; }
        if (!要素.contains(引数.target)) return;
        const 項目 = [...要素.querySelectorAll('[role="menuitem"]:not(:disabled)')];
        const 現在 = 項目.indexOf(document.activeElement);
        if (引数.key === 'ArrowDown' || 引数.key === 'ArrowUp') {
            引数.preventDefault(); let 次 = 現在 + 1;
            if (引数.key === 'ArrowUp') 次 = 現在 - 1;
            if (次 < 0) 次 = 項目.length - 1;
            項目[次 % 項目.length]?.focus();
        } else if (引数.key === 'Enter' && 引数.target.matches('input')) {
            引数.preventDefault();
            項目[0]?.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'menu-action' }));
            項目[0]?.click();
        }
        else if (引数.key === 'ArrowRight' && 引数.target.hasAttribute('data-サブメニュー')) { 引数.preventDefault(); 引数.target.click(); }
        else if (引数.key === 'ArrowLeft' && !引数.target.matches('input')) { 引数.preventDefault(); 参照.invokeMethodAsync('戻るAsync'); }
    };
    document.addEventListener('pointerdown', 外側, true);
    document.addEventListener('keydown', キー, true);
    document.addEventListener('focusin', フォーカス変更, true);
    window.addEventListener('resize', 配置);
    document.addEventListener('scroll', 配置, true);
    const 監視 = new ResizeObserver(配置); 監視.observe(要素);
    配置(); 要素.querySelector('input')?.focus();
    return { dispose() { if (破棄済みか) return; 破棄済みか = true; if (閉鎖時に戻すか && (要素.contains(document.activeElement) || メニュー内フォーカスか && document.activeElement === document.body)) フォーカスを戻す(); if (図の型候補か && 要素.matches(':popover-open')) 要素.hidePopover(); IME.dispose(); 監視.disconnect(); document.removeEventListener('pointerdown', 外側, true); document.removeEventListener('keydown', キー, true); document.removeEventListener('focusin', フォーカス変更, true); window.removeEventListener('resize', 配置); document.removeEventListener('scroll', 配置, true); } };
}

export function メニュー内へフォーカス(要素) {
    if (!要素.contains(document.activeElement)) 要素.querySelector('[role="menuitem"]:not(:disabled)')?.focus();
}

export function 型入力を初期化(根, 参照) {
    const 入力 = 根.querySelector('input');
    const IME = IME入力を保護(根);
    const 明示候補 = () => { 根.dataset.候補操作 = 'true'; };
    const 候補ボタン = 引数 => {
        if (引数.target.closest('.型候補ボタン')) 根.dataset.候補操作 = String(根.dataset.候補表示 !== 'true');
    };
    const 自動候補 = () => { delete 根.dataset.候補操作; };
    const 確定文字 = 引数 => {
        if (IME.変換中か(引数) || !引数.cancelable || 引数.inputType !== 'insertText' || 引数.data !== '.') return;
        const 一覧 = 根.querySelector('.型候補一覧');
        const 位置 = 入力.selectionStart;
        if (!一覧 || 一覧.dataset.completionValue !== 入力.value || Number(一覧.dataset.completionCaret) !== 位置
            || 入力.selectionEnd !== 位置) return;
        const 候補 = 一覧.querySelector('[aria-selected="true"][data-completion-dot]');
        if (!候補) return;
        const 開始 = Number(候補.dataset.completionStart);
        const 接頭辞 = 入力.value.slice(開始, 位置);
        if (!接頭辞 || !候補.dataset.completionDot.replace(/^global::/, '').toLowerCase().startsWith(接頭辞.toLowerCase())) return;
        const 挿入=候補.dataset.completionDot;
        if (対入力.適用({開始,終了:開始+Number(候補.dataset.completionLength),挿入,アンカー:開始+挿入.length},引数.data))
            引数.preventDefault();
    };
    const 表示監視 = new MutationObserver(() => { if (根.dataset.候補表示 !== 'true') delete 根.dataset.候補操作; });
    表示監視.observe(根, { attributes: true, attributeFilter: ['data-候補表示'] });
    const キー = 引数 => {
        if (IME.変換中か(引数)) return;
        const 補完要求か = 引数.key === ' ' && (引数.ctrlKey || 引数.metaKey);
        const 確定か = (引数.key === 'Enter' || 引数.key === 'Tab') && 根.dataset.候補表示 === 'true';
        if (引数.key === 'ArrowDown' || 引数.key === 'ArrowUp' || 確定か || 補完要求か) {
            if (引数.altKey || 補完要求か) 明示候補();
            引数.preventDefault(); 引数.stopPropagation();
            let キー = 引数.key; if (確定か) キー = 'Enter';
            参照.invokeMethodAsync('キー入力Async', キー, 引数.altKey || 補完要求か, 入力.selectionStart ?? 入力.value.length);
        }
    };
    const フォーカス変更 = () => queueMicrotask(() => { if (!根.contains(document.activeElement)) { delete 根.dataset.候補操作; 参照.invokeMethodAsync('閉じるAsync'); } });
    根.addEventListener('keydown', キー); 根.addEventListener('focusout', フォーカス変更);
    根.addEventListener('click', 候補ボタン, true); 入力.addEventListener('input', 自動候補);
    入力.addEventListener('beforeinput', 確定文字);
    const 対入力=入力欄の対(入力,'型');
    return {
        caret() { return 入力.selectionStart ?? 入力.value.length; },
        inputState() { return { caret: 入力.selectionStart ?? 入力.value.length, focused: document.activeElement === 入力 }; },
        replace(元,開始,終了,挿入,アンカー,ヘッド) {
            if (入力.value!==元) return false;
            入力.focus();
            return 対入力.適用({開始,終了,挿入,アンカー,ヘッド},null,false);
        },
        select(開始, 長さ) { 入力.focus(); 入力.setSelectionRange(開始, 開始 + 長さ); },
        dispose() { 対入力.dispose(); IME.dispose(); 表示監視.disconnect(); delete 根.dataset.候補操作; 根.removeEventListener('keydown', キー); 根.removeEventListener('focusout', フォーカス変更); 根.removeEventListener('click', 候補ボタン, true); 入力.removeEventListener('input', 自動候補); 入力.removeEventListener('beforeinput', 確定文字); }
    };
}

export function 型候補を表示(一覧) {
    一覧.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' });
}

function 貼付行を読む(本文) {
    const 行一覧 = [];
    let 行 = [], 値 = '', 引用中 = false;
    for (let 位置 = 0; 位置 < 本文.length; 位置++) {
        const 文字 = 本文[位置];
        if (引用中) {
            if (文字 !== '"') 値 += 文字;
            else if (本文[位置 + 1] === '"') { 値 += '"'; 位置++; }
            else 引用中 = false;
        } else if (文字 === '"' && !値 && (位置 === 0 || /[\t\r\n]/.test(本文[位置 - 1]))) 引用中 = true;
        else if (文字 === '\t') { 行.push(値); 値 = ''; }
        else if (文字 === '\r' || 文字 === '\n') {
            行.push(値); 行一覧.push(行); 行 = []; 値 = '';
            if (文字 === '\r' && 本文[位置 + 1] === '\n') 位置++;
            if (位置 === 本文.length - 1) return 行一覧;
        } else 値 += 文字;
    }
    行.push(値); 行一覧.push(行);
    return 行一覧;
}

function 行クリップボードを初期化(根, 行貼付先, セル編集, 編集セルか) {
    const 終了 = new AbortController();
    const 設定 = { signal: 終了.signal };
    const 選択子 = '[data-grid-row-select]';
    const ボタン一覧 = () => [...根.querySelectorAll(選択子)];
    let 基準 = null;
    let 押下 = null, スクロール予約 = 0;
    const 操作対象 = 'button:not([data-grid-row-select]),a,.セル競合';
    const 行ボタン = 要素 => {
        const 行 = 要素?.closest('tr');
        return 行?.closest('table') === 根 ? 行.querySelector(選択子) : null;
    };
    const 選択を設定 = (ボタン, 選択か) => {
        ボタン.setAttribute('aria-pressed', String(選択か));
        ボタン.closest('tr').setAttribute('aria-selected', String(選択か));
    };
    const 行を選ぶ = (ボタン, 範囲か, 追加か) => {
        const 一覧 = ボタン一覧();
        const 位置 = 一覧.indexOf(ボタン);
        const 基準位置 = 一覧.indexOf(基準);
        if (範囲か && 基準位置 >= 0) {
            const 開始 = Math.min(位置, 基準位置), 終了 = Math.max(位置, 基準位置);
            一覧.forEach((項目, 番号) => {
                if (番号 >= 開始 && 番号 <= 終了) 選択を設定(項目, true);
                else if (!追加か) 選択を設定(項目, false);
            });
        } else {
            if (!追加か) 一覧.forEach(項目 => 選択を設定(項目, 項目 === ボタン));
            else 選択を設定(ボタン, ボタン.getAttribute('aria-pressed') !== 'true');
            基準 = ボタン;
        }
    };
    const スクロール先 = (() => {
        for (let 要素 = 根.parentElement; 要素; 要素 = 要素.parentElement) {
            if (/auto|scroll/.test(getComputedStyle(要素).overflowY) && 要素.scrollHeight > 要素.clientHeight) return 要素;
        }
        return document.scrollingElement;
    });
    const 範囲を表示 = () => {
        if (!押下?.ドラッグか) return;
        const 一覧 = ボタン一覧();
        const 開始 = 一覧.indexOf(押下.ボタン);
        if (開始 < 0) return;
        const 表 = 根.getBoundingClientRect();
        const x = Math.max(0, Math.min(innerWidth - 1, Math.max(表.left + 1, Math.min(表.right - 1, 押下.現在X))));
        const y = Math.max(0, Math.min(innerHeight - 1, 押下.現在Y));
        let 末尾 = 一覧.indexOf(行ボタン(document.elementFromPoint(x, y)));
        if (末尾 < 0 && 一覧.length) {
            if (y <= 一覧[0].closest('tr').getBoundingClientRect().top) 末尾 = 0;
            else if (y >= 一覧.at(-1).closest('tr').getBoundingClientRect().bottom) 末尾 = 一覧.length - 1;
        }
        if (末尾 < 0 || 押下.末尾 === 一覧[末尾]) return;
        押下.末尾 = 一覧[末尾];
        一覧.forEach((ボタン, 番号) => 選択を設定(ボタン, 押下.元の選択.has(ボタン) ||
            番号 >= Math.min(開始, 末尾) && 番号 <= Math.max(開始, 末尾)));
    };
    const 自動スクロール = () => {
        スクロール予約 = 0;
        if (!押下?.ドラッグか) return;
        const 要素 = スクロール先();
        if (要素) {
            const 枠 = 要素 === document.scrollingElement ? { top: 0, bottom: innerHeight } : 要素.getBoundingClientRect();
            const 上 = Math.max(0, 枠.top), 下 = Math.min(innerHeight, 枠.bottom);
            const 距離 = 押下.現在Y < 上 + 24 ? 押下.現在Y - 上 - 24
                : 押下.現在Y > 下 - 24 ? 押下.現在Y - 下 + 24 : 0;
            if (距離) {
                要素.scrollTop += Math.max(-20, Math.min(20, 距離));
                範囲を表示();
                スクロール予約 = requestAnimationFrame(自動スクロール);
            }
        }
    };
    根.addEventListener('pointerdown', 引数 => {
        if (!引数.isPrimary || 引数.button !== 0 || 引数.target.closest(操作対象)) return;
        const ボタン = 行ボタン(引数.target);
        if (!ボタン) return;
        const セル = 引数.target.closest('td:not(.行操作列)');
        const Ctrl = 引数.ctrlKey || 引数.metaKey;
        if (!Ctrl && !引数.shiftKey && 編集セルか(セル, 引数.target)) return;
        引数.preventDefault();
        押下 = { ID: 引数.pointerId, ボタン, セル, X: 引数.clientX, Y: 引数.clientY, Ctrl, Shift: 引数.shiftKey,
            選択済みか: ボタン.getAttribute('aria-pressed') === 'true',
            元の選択: new Set(Ctrl ? ボタン一覧().filter(項目 => 項目.getAttribute('aria-pressed') === 'true') : []) };
    }, 設定);
    document.addEventListener('pointermove', 引数 => {
        if (押下?.ID !== 引数.pointerId) return;
        if (!押下.ドラッグか && Math.hypot(引数.clientX - 押下.X, 引数.clientY - 押下.Y) < 4) return;
        if (引数.pointerType === 'touch') { 押下 = null; return; }
        if (!押下.ドラッグか) {
            押下.ドラッグか = true;
            根.setPointerCapture(引数.pointerId);
            押下.ボタン.focus({ preventScroll: true });
        }
        押下.現在X = 引数.clientX;
        押下.現在Y = 引数.clientY;
        範囲を表示();
        if (!スクロール予約) スクロール予約 = requestAnimationFrame(自動スクロール);
    }, 設定);
    document.addEventListener('pointerup', 引数 => {
        if (押下?.ID !== 引数.pointerId) return;
        const { ボタン, セル, Ctrl, Shift, 選択済みか, ドラッグか } = 押下;
        押下 = null;
        if (!ボタン.isConnected) return;
        if (ドラッグか) { 基準 = ボタン; return; }
        if (行ボタン(引数.target) !== ボタン) return;
        行を選ぶ(ボタン, Shift, Ctrl);
        if (!Shift && !Ctrl && 選択済みか && セル?.contains(引数.target) && セル編集(セル)) return;
        ボタン.focus({ preventScroll: true });
    }, 設定);
    document.addEventListener('pointercancel', 引数 => {
        if (押下?.ID === 引数.pointerId) 押下 = null;
    }, 設定);
    根.addEventListener('lostpointercapture', 引数 => {
        if (押下?.ID === 引数.pointerId) 押下 = null;
    }, 設定);
    window.addEventListener('blur', () => { 押下 = null; }, 設定);
    終了.signal.addEventListener('abort', () => cancelAnimationFrame(スクロール予約), { once: true });
    根.addEventListener('click', 引数 => {
        const ボタン = 引数.target.closest(選択子);
        if (ボタン && 引数.detail === 0) 行を選ぶ(ボタン, 引数.shiftKey, 引数.ctrlKey || 引数.metaKey);
    }, 設定);
    根.addEventListener('keydown', 引数 => {
        const ボタン = 引数.target;
        if (!ボタン.matches(選択子)) return;
        const 追加か = 引数.ctrlKey || 引数.metaKey;
        if ((引数.key === ' ' || 引数.key === 'Enter') && (引数.shiftKey || 追加か)) {
            引数.preventDefault();
            行を選ぶ(ボタン, 引数.shiftKey, 追加か);
        } else if (引数.key === 'ArrowUp' || 引数.key === 'ArrowDown') {
            const 一覧 = ボタン一覧();
            const 次 = 一覧[一覧.indexOf(ボタン) + (引数.key === 'ArrowUp' ? -1 : 1)];
            if (!次) return;
            引数.preventDefault();
            if (引数.shiftKey) {
                if (!一覧.includes(基準)) 基準 = ボタン;
                行を選ぶ(次, true, 追加か);
            } else if (!追加か) 行を選ぶ(次, false, false);
            次.focus();
        }
    }, 設定);
    根.addEventListener('copy', 引数 => {
        if (!引数.clipboardData || !引数.target.matches(選択子)) return;
        const 行一覧 = ボタン一覧().filter(ボタン => ボタン.getAttribute('aria-pressed') === 'true').map(ボタン => ボタン.closest('tr'));
        if (!行一覧.length) return;
        const TSV = 行一覧.map(行 => [...行.cells].slice(1)
            .map(セル => セル.querySelector('.セル入力')?.value ?? セル.querySelector('.削除セル')?.textContent ?? '')
            .map(値 => /[\t\r\n"]/.test(値) || 値 === '' ? '"' + 値.replaceAll('"', '""') + '"' : 値)
            .join('\t')).join('\r\n');
        引数.clipboardData.setData('text/plain', TSV);
        引数.preventDefault();
    }, 設定);
    根.addEventListener('paste', 引数 => {
        const 本文 = 引数.clipboardData?.getData('text/plain');
        if (!本文 || !根.querySelector('[data-grid-placeholder] input:not([readonly])')) return;
        const 行見出しか = 引数.target.matches('[data-grid-row-select]');
        const 新規セルか = 引数.target.matches('[data-grid-placeholder] input');
        if (!行見出しか && (!新規セルか || !/[\t\r\n]/.test(本文))) return;
        引数.preventDefault();
        void 行貼付先.invokeMethodAsync('PasteGridRows', 貼付行を読む(本文)).catch(console.error);
    }, 設定);
    return 終了;
}

export function 編集グリッドを初期化(根, データ入力か = false, 行貼付先 = null) {
    let 選択セル = null, 編集セル = null, 開始値 = [], 行位置 = 0, 列位置 = 0;
    const 領域 = データ入力か ? 根.closest('.結果グリッド領域') : null;
    let 追加前の最終行;
    const 行追加 = () => { 追加前の最終行 = 根.querySelector('[data-grid-placeholder]')?.previousElementSibling ?? null; };
    const 移動選択入力 = new WeakSet(), 変換中入力 = new WeakSet();
    const 文字編集入力 = new WeakSet();
    let 次行待ち = null;
    const 行一覧 = () => [...根.tBodies].flatMap(本体 => [...本体.rows]);
    const セル一覧 = 行 => [...行.cells].filter(セル => !セル.classList.contains('行操作列'));
    const 入力一覧 = セル => [...セル.querySelectorAll('input:not([type="hidden"]):not([data-grid-accessory]):not(:disabled),select:not(:disabled),textarea:not(:disabled)')];
    const 文字入力か = 入力 => 入力?.matches('input,textarea') && typeof 入力.selectionStart === 'number';
    const 全文選択か = 入力 => {
        if (!文字入力か(入力)) return false;
        if (入力.value.length === 0) return 移動選択入力.has(入力);
        return 入力.selectionStart === 0 && 入力.selectionEnd === 入力.value.length;
    };
    const 対象セル = 要素 => {
        const セル = 要素.closest('td[role="gridcell"]');
        if (セル?.closest('table') === 根) return セル;
        return null;
    };
    const 編集終了 = () => {
        編集セル?.removeAttribute('data-編集中');
        編集セル = null; 開始値 = [];
    };
    const 選択 = セル => {
        if (選択セル !== セル) {
            編集終了();
            選択セル?.setAttribute('aria-selected', 'false');
            if (選択セル) 選択セル.tabIndex = -1;
        }
        選択セル = セル;
        セル.tabIndex = 0; セル.setAttribute('aria-selected', 'true');
        行位置 = 行一覧().indexOf(セル.parentElement);
        列位置 = セル一覧(セル.parentElement).indexOf(セル);
    };
    const 移動 = セル => {
        if (!セル) return;
        選択(セル); 編集終了();
        const 入力 = 入力一覧(セル)[0];
        if (文字入力か(入力)) {
            文字編集入力.delete(入力);
            入力.focus(); 編集開始(セル, false); 入力.select(); 移動選択入力.add(入力);
        } else セル.focus();
        セル.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    };
    const 編集開始 = (セル, フォーカスか, 全選択か = true) => {
        const 入力 = 入力一覧(セル);
        if (!入力.length) return;
        選択(セル);
        if (編集セル !== セル) {
            const 対象 = new Set(入力);
            for (const 項目 of 入力.filter(項目 => 項目.type === 'radio' && 項目.name)) {
                for (const 同組 of 根.querySelectorAll('input[type="radio"]')) {
                    if (同組.name === 項目.name && 同組.form === 項目.form) 対象.add(同組);
                }
            }
            開始値 = [...対象].map(項目 => ({ 要素: 項目, 値: 項目.value, 選択中か: 項目.checked }));
            編集セル = セル; セル.setAttribute('data-編集中', 'true');
        }
        if (フォーカスか) {
            入力[0].focus();
            移動選択入力.delete(入力[0]);
            if (文字入力か(入力[0])) {
                if (全選択か) { 入力[0].select(); 移動選択入力.add(入力[0]); }
                else 入力[0].setSelectionRange(入力[0].value.length, 入力[0].value.length);
            }
        }
    };
    const フォーカス = 引数 => {
        if (引数.target.closest('[role="listbox"],[role="menu"]')) return;
        const セル = 対象セル(引数.target);
        if (!セル) return;
        選択(セル);
        if (引数.target.matches('input,select,textarea')) 編集開始(セル, false);
        else if (引数.target === セル) {
            編集終了();
            if (データ入力か && セル.querySelector('input:not([readonly])')) 編集開始(セル, true);
        }
    };
    const ポインター = 引数 => {
        if (引数.defaultPrevented) return;
        if (文字入力か(引数.target)) 移動選択入力.delete(引数.target);
        const セル = 対象セル(引数.target);
        if (!セル) return;
        if (データ入力か && 引数.button === 0 && 引数.target !== document.activeElement && 文字入力か(引数.target)) {
            引数.preventDefault(); 移動(セル);
        } else if (データ入力か && 引数.button === 0 && 引数.target === document.activeElement && 文字入力か(引数.target)) {
            文字編集入力.add(引数.target);
        } else if (!引数.target.closest('input,select,textarea,button,label')) 移動(セル);
    };
    const 離脱 = 引数 => {
        移動選択入力.delete(引数.target);
        文字編集入力.delete(引数.target);
        queueMicrotask(() => {
            if (編集セル && !編集セル.contains(document.activeElement)) 編集終了();
            if (選択セル?.isConnected && !根.contains(document.activeElement)) 選択セル.tabIndex = 0;
        });
    };
    // 最初の入力がサーバーで行に反映される前に移動キーを押したときは、追加の描画を待つ。
    const 次の新規行へ = (セル, 列) => {
        const 行 = セル.parentElement;
        if (!データ入力か || !行.hasAttribute('data-grid-placeholder') || ![...行.querySelectorAll('input')].some(入力 => 入力.value.length)) return false;
        次行待ち = { セル, 行, 列 };
        return true;
    };
    const キー = (引数, 型移動か = false) => {
        if (引数.isComposing || 変換中入力.has(引数.target) || 引数.keyCode === 229 || 引数.defaultPrevented
            || 引数.target.closest('[data-grid-accessory],[role="listbox"],[role="menu"]') || (!型移動か && 引数.target.matches('[role="combobox"][aria-expanded="true"]'))) return;
        const セル = 対象セル(引数.target);
        if (データ入力か && !引数.target.closest('button')) {
            let 操作ボタン = null;
            if ((引数.ctrlKey || 引数.metaKey) && !引数.altKey && 引数.key.toLowerCase() === 's') {
                引数.preventDefault();
                操作ボタン = 領域?.querySelector('[data-grid-save]:enabled') ?? 領域?.closest('main')?.querySelector('[data-grid-batch-save]:enabled');
            } else if (!引数.altKey && 引数.key === 'Enter' && (引数.ctrlKey || 引数.metaKey || 引数.target === 根 && !行一覧().length)) {
                操作ボタン = 領域?.querySelector('[data-grid-add]:enabled');
            } else if (引数.altKey && !引数.ctrlKey && 引数.key === 'Delete') {
                操作ボタン = セル?.parentElement.querySelector('.行操作列 button:enabled:not(.セル競合 button,[data-grid-row-select])');
            }
            if (操作ボタン) {
                引数.preventDefault(); 引数.stopPropagation();
                操作ボタン.click(); return;
            }
            if (引数.ctrlKey || 引数.metaKey || 引数.altKey) return;
        }
        if (データ入力か && 引数.target.closest('button')) return;
        if (!セル) return;
        if ((引数.key === 'F10' && 引数.shiftKey) || 引数.key === 'ContextMenu') {
            const ハンドル = セル.parentElement.querySelector('[data-メニュー起点]');
            if (ハンドル) { 引数.preventDefault(); 引数.stopPropagation(); ハンドル.click(); }
            return;
        }
        if (引数.key === 'Escape' && 編集セル) {
            次行待ち = null;
            引数.preventDefault(); 引数.stopPropagation();
            for (const 記録 of 開始値) {
                if (記録.要素.value === 記録.値 && (!('checked' in 記録.要素) || 記録.要素.checked === 記録.選択中か)) continue;
                記録.要素.value = 記録.値;
                if ('checked' in 記録.要素) 記録.要素.checked = 記録.選択中か;
                記録.要素.dispatchEvent(new Event('input', { bubbles: true }));
                記録.要素.dispatchEvent(new Event('change', { bubbles: true }));
            }
            移動(セル); return;
        }
        if (引数.key === 'Enter' || 引数.key === 'F2') {
            引数.preventDefault(); 引数.stopPropagation();
            if (データ入力か && 引数.key === 'Enter') {
                const 行 = 行一覧();
                const 次行 = 行[行.indexOf(セル.parentElement) + (引数.shiftKey ? -1 : 1)];
                const 列 = セル一覧(セル.parentElement).indexOf(セル);
                if (!引数.shiftKey && !次行 && 次の新規行へ(セル, 列)) return;
                移動(次行 && セル一覧(次行)[列] || セル);
            } else if (編集セル && 引数.key === 'Enter') 移動(セル);
            else {
                編集開始(セル, true, false);
                const 入力 = document.activeElement;
                if (文字入力か(入力)) {
                    if (引数.key === 'F2') 入力.setSelectionRange(0, 0);
                    if (データ入力か) 文字編集入力.add(入力);
                }
            }
            return;
        }
        if (引数.key === 'Tab') {
            const 補助入力 = データ入力か && !引数.shiftKey && セル.querySelector('[data-grid-accessory]:enabled');
            if (補助入力) {
                引数.preventDefault(); 補助入力.focus(); return;
            }
            const 競合ボタン = データ入力か && !引数.shiftKey && (セル.querySelector('.セル競合 button:enabled') || セル.parentElement.querySelector('.行操作列 .セル競合 button:enabled'));
            if (競合ボタン) {
                引数.preventDefault(); 競合ボタン.focus(); return;
            }
            const 全セル = 行一覧().flatMap(セル一覧);
            let 差 = 1; if (引数.shiftKey) 差 = -1;
            const 次 = 全セル[全セル.indexOf(セル) + 差];
            if (次) { 引数.preventDefault(); 引数.stopPropagation(); 移動(次); }
            else if (!引数.shiftKey && 次の新規行へ(セル, 0)) { 引数.preventDefault(); 引数.stopPropagation(); }
            else { 編集終了(); セル.tabIndex = -1; }
            return;
        }
        if (編集セル && 引数.target.type !== 'checkbox' && (データ入力か ? 文字編集入力.has(引数.target) : !全文選択か(引数.target))) return;
        if (引数.ctrlKey || 引数.metaKey || 引数.altKey) return;
        if (引数.shiftKey && 引数.key.startsWith('Arrow')) return;
        if (引数.key === ' ' && 引数.target === セル) {
            const 選択入力 = セル.querySelector('input[type="checkbox"]:not(:disabled),input[type="radio"]:not(:disabled)');
            if (選択入力) { 引数.preventDefault(); 選択入力.click(); }
            return;
        }
        const 行 = 行一覧(), 列 = セル一覧(セル.parentElement), 番号 = 列.indexOf(セル);
        let 次 = null;
        if (引数.key === 'ArrowLeft') 次 = 列[番号 - 1];
        else if (引数.key === 'ArrowRight') 次 = 列[番号 + 1];
        else if (引数.key === 'ArrowUp' || 引数.key === 'ArrowDown') {
            let 差 = 1; if (引数.key === 'ArrowUp') 差 = -1;
            const 次行 = 行[行.indexOf(セル.parentElement) + 差];
            if (次行) 次 = セル一覧(次行)[番号];
            else if (差 > 0) 次の新規行へ(セル, 番号);
        } else return;
        引数.preventDefault(); 引数.stopPropagation(); 移動(次);
    };
    // 型補完のbubble処理より先に、全文選択中の通常矢印だけをグリッドへ渡す。
    const 型セル移動 = 引数 => {
        if (!引数.key.startsWith('Arrow') || 引数.ctrlKey || 引数.metaKey || 引数.altKey || 引数.shiftKey) return;
        const 型 = 引数.target.closest('.型入力');
        if (!型 || 型.dataset.候補操作 === 'true' || !全文選択か(引数.target)) return;
        キー(引数, true);
    };
    const 更新 = () => {
        const 行 = 行一覧();
        for (const 見出し of 根.querySelectorAll('thead th')) 見出し.setAttribute('role', 'columnheader');
        for (const 対象行 of 根.rows) 対象行.setAttribute('role', 'row');
        for (const 対象行 of 行) {
            for (const セル of 対象行.cells) {
                let 役割 = 'gridcell'; if (セル.classList.contains('行操作列')) 役割 = 'rowheader';
                セル.setAttribute('role', 役割); セル.tabIndex = -1;
                for (const 入力 of セル.querySelectorAll('input,select,textarea,button,[tabindex]')) {
                    if (!データ入力か || !入力.closest('.セル競合,[data-grid-row-select]')) 入力.tabIndex = -1;
                }
            }
        }
        根.setAttribute('aria-rowcount', String(行.length + 根.tHead.rows.length));
        根.setAttribute('aria-colcount', String(根.tHead.rows[0]?.cells.length || 0));
        if (選択セル?.isConnected) 選択(選択セル);
        else {
            const 前の選択か = 選択セル !== null;
            const 次行 = 行[Math.min(行位置, 行.length - 1)];
            const 次列 = 次行 && セル一覧(次行);
            const 次 = 次列?.[Math.min(列位置, 次列.length - 1)];
            選択セル = null; 編集終了();
            if (次) { 選択(次); if (前の選択か && document.activeElement === document.body) 移動(次); }
        }
        根.tabIndex = -1; if (!行.length) 根.tabIndex = 0;
        if (次行待ち) {
            const { セル, 行: 入力行, 列 } = 次行待ち;
            if (!セル.contains(document.activeElement)) 次行待ち = null;
            else if (入力行.nextElementSibling?.hasAttribute('data-grid-placeholder')) {
                次行待ち = null; 移動(セル一覧(入力行.nextElementSibling)[列]);
            }
        }
        if (追加前の最終行 !== undefined) {
            const 末尾 = 行.at(-1)?.hasAttribute('data-grid-placeholder') ? 行.at(-2) : 行.at(-1);
            if (末尾?.hasAttribute('data-grid-new') && 末尾 !== 追加前の最終行) {
                追加前の最終行 = undefined;
                if (領域?.contains(document.activeElement) || document.activeElement === document.body) 移動(セル一覧(末尾)[0]);
            }
        }
    };
    const 監視 = new MutationObserver(変更 => {
        if (変更.some(項目 => 項目.target.matches('tbody,tr,td'))) 更新();
    });
    監視.observe(根, { childList: true, subtree: true });
    const 入力変更 = 引数 => 移動選択入力.delete(引数.target);
    const 変換開始 = 引数 => 変換中入力.add(引数.target);
    const 変換終了 = 引数 => 変換中入力.delete(引数.target);
    const 行操作 = 行貼付先 ? 行クリップボードを初期化(根, 行貼付先, セル => {
        if (!セル.querySelector('input:not([readonly]):not(:disabled)')) return false;
        編集開始(セル, true);
        return true;
    }, (セル, 要素) => 編集セル === セル && 要素 === document.activeElement) : null;
    根.addEventListener('focusin', フォーカス); 根.addEventListener('focusout', 離脱); 根.addEventListener('pointerdown', ポインター); 根.addEventListener('keydown', キー);
    根.addEventListener('keydown', 型セル移動, true);
    根.addEventListener('input', 入力変更); 根.addEventListener('compositionstart', 変換開始); 根.addEventListener('compositionend', 変換終了);
    const 追加クリック = 引数 => { if (引数.target.closest('[data-grid-add]:enabled')) 行追加(); };
    領域?.addEventListener('click', 追加クリック);
    更新();
    return { dispose() { 行操作?.abort(); 監視.disconnect(); 領域?.removeEventListener('click', 追加クリック); 根.removeEventListener('focusin', フォーカス); 根.removeEventListener('focusout', 離脱); 根.removeEventListener('pointerdown', ポインター); 根.removeEventListener('keydown', キー); 根.removeEventListener('keydown', 型セル移動, true); 根.removeEventListener('input', 入力変更); 根.removeEventListener('compositionstart', 変換開始); 根.removeEventListener('compositionend', 変換終了); } };
}

export function ツリーを初期化(根, IME) {
    const 追加行選択子 = '.ツリー新規行,.ツリー追加行 input.ツリー追加入力';
    const 行選択子 = '.対象行,.ツリー列行,' + 追加行選択子;
    const 編集入力選択子 = 'input.ツリー追加入力,input.ツリー名前入力,input.DB名前入力,input[data-column-name-input]';
    const 所属選択子 = '.ツリー列一覧,.オブジェクト子一覧,.DB一覧';
    const 行か = 要素 => 要素 && (要素.closest('.DB一覧') || 要素.matches('.対象行[data-対象-id="databases"]'));
    const 可視行か = 要素 => 行か(要素) && !要素.disabled && !要素.closest('[hidden],[inert]') && 要素.getClientRects().length > 0;
    const 可視行 = () => [...根.querySelectorAll(行選択子)].filter(可視行か);
    const 親行 = 行 => {
        const 子一覧 = 行.closest('[data-tree-children]');
        if (子一覧) return 子一覧.previousElementSibling;
        if (行.closest('.DB一覧')) return 根.querySelector('[data-対象-id="databases"]');
        return null;
    };
    const フォーカス = 行 => { if (行) { 行.focus({ preventScroll: true }); 行.scrollIntoView({ block: 'nearest' }); } };
    let 確定待ち = null;
    const 確定先 = (所属, 名前) => [...所属.querySelectorAll('.対象行[tabindex],.ツリー列行[tabindex]')].find(行 =>
        行.closest(所属選択子) === 所属 && 可視行か(行) &&
        (行.matches('.ツリー列行') ? 行.getAttribute('aria-label') : 行.querySelector(':scope > .対象内容 .対象名')?.textContent.trim()) === 名前);
    const 確定後に移動 = () => {
        if (!確定待ち || 確定待ち.入力.isConnected) return;
        const { 所属, 名前, 起点 } = 確定待ち;
        確定待ち = null;
        if (document.activeElement !== document.body) return;
        const 行 = 確定先(所属, 名前);
        if (行 && (行 !== 起点 || !行.querySelector(編集入力選択子))) フォーカス(行);
    };
    const 編集監視 = new MutationObserver(確定後に移動);
    編集監視.observe(根, { childList: true, subtree: true });
    const 移動時 = 引数 => { if (引数.target !== 確定待ち?.入力) 確定待ち = null; };
    const キー = 引数 => {
        const 入力 = 引数.target;
        if (確定待ち?.入力 !== 入力 || 引数.key === 'Escape') 確定待ち = null;
        if (入力.matches(編集入力選択子) && 入力.closest('.DB一覧') && 引数.key === 'Enter' &&
            !引数.defaultPrevented && !IME.変換中か(引数)) {
            const 所属 = 入力.closest(所属選択子), 名前 = 入力.value.trim();
            const 起点 = 入力.closest('.対象行');
            // 重複名の確定を拒否したあとも、同名の別行へ移動しない。
            const 既存 = 確定先(所属, 名前);
            if (名前 && (!既存 || 既存 === 起点)) 確定待ち = { 入力, 所属, 名前, 起点 };
        }
        const 行 = 引数.target.closest(行選択子);
        if (!行か(行) || 引数.defaultPrevented) return;
        if (IME.変換中か(引数)) { 引数.stopPropagation(); return; }
        if (引数.ctrlKey || 引数.metaKey || 引数.altKey) return;
        if (行.matches(追加行選択子)) {
            if (引数.key !== 'ArrowDown' && 引数.key !== 'ArrowUp') return;
        } else if (引数.target.closest('input,textarea,select,[contenteditable="true"],.型入力,.ツリー列入力')) return;
        if (引数.key === 'Enter' && 引数.target === 行 && !引数.shiftKey) {
            const 編集 = 行.querySelector('[data-tree-start-edit]');
            if (編集) { 引数.preventDefault(); 引数.stopPropagation(); 編集.click(); return; }
            if (行.matches('.ツリー列行[aria-keyshortcuts]')) return;
        }
        const メニューか = 引数.key === 'ContextMenu' || 引数.key === 'F10' && 引数.shiftKey;
        const 矢印か = ['ArrowDown', 'ArrowUp', 'ArrowRight', 'ArrowLeft'].includes(引数.key) && !引数.shiftKey;
        const 選択か = (引数.key === 'Enter' || 引数.key === ' ') && 引数.target === 行 && !引数.shiftKey;
        if (!メニューか && !矢印か && !選択か) return;
        if (メニューか && !行.querySelector('[data-メニュー起点]')) return;
        引数.preventDefault(); 引数.stopPropagation();
        if (メニューか) { 行.querySelector('[data-メニュー起点]')?.click(); return; }
        if (選択か) { 行.click(); return; }
        const 一覧 = 可視行(), 位置 = 一覧.indexOf(行);
        if (引数.key === 'ArrowDown') { フォーカス(一覧[位置 + 1]); return; }
        if (引数.key === 'ArrowUp') { フォーカス(一覧[位置 - 1]); return; }
        const 開閉 = 行.querySelector(':scope > .対象内容 > .枝の開閉');
        if (引数.key === 'ArrowRight') {
            if (開閉?.getAttribute('aria-expanded') === 'false') 開閉.click();
            else { const 子 = 一覧[位置 + 1]; if (子 && 親行(子) === 行) フォーカス(子); }
        } else if (開閉?.getAttribute('aria-expanded') === 'true') 開閉.click();
        else フォーカス(親行(行));
    };
    根.addEventListener('keydown', キー, true);
    document.addEventListener('focusin', 移動時, true);
    document.addEventListener('pointerdown', 移動時, true);
    return { dispose() {
        編集監視.disconnect();
        根.removeEventListener('keydown', キー, true);
        document.removeEventListener('focusin', 移動時, true);
        document.removeEventListener('pointerdown', 移動時, true);
    } };
}

export function 列編集フォーカスを初期化(根, IME) {
    const 木 = 根.querySelector('.DB一覧');
    if (!木) return { dispose() {} };
    const 編集一覧 = new Map();
    const 初回選択済み = new WeakSet();
    let 最後のフォーカス = document.activeElement;
    const 追加先 = 要素 => 要素?.closest('.ツリー新規行')?.closest('.ツリー列一覧');
    let 最後の追加先 = 追加先(最後のフォーカス);
    const フォーカス変更 = 引数 => {
        const 入力 = 引数.target;
        最後のフォーカス = 入力;
        最後の追加先 = 追加先(最後のフォーカス);
        if (木.contains(入力) && 入力.matches('input.ツリー名前入力,input.DB名前入力,input[data-column-name-input]') &&
            !初回選択済み.has(入力)) {
            初回選択済み.add(入力);
            入力.select();
        }
    };
    const 編集元か = (要素, 列一覧, 行) => {
        if (!要素) return false;
        if (列一覧.contains(要素) || 行?.contains(要素)) return true;
        for (let 祖先 = 要素; 祖先; 祖先 = 祖先.parentElement) { if (操作メニュー所有者.get(祖先) === 行 && 行) return true; }
        return false;
    };
    const 更新 = () => {
        for (const [フォーム, 状態] of 編集一覧) {
            if (木.contains(フォーム)) continue;
            if (フォーム.contains(document.activeElement) || document.activeElement === document.body && フォーム.contains(最後のフォーカス)) {
                for (const 起点 of [状態.起点, 状態.行]) {
                    if (起点?.isConnected && !起点.disabled && !起点.closest('[hidden],[inert]')) { 起点.focus({ preventScroll: true }); break; }
                }
            }
            編集一覧.delete(フォーム);
        }
        for (const フォーム of 木.querySelectorAll('.ツリー列一覧 [data-column-editor]')) {
            if (編集一覧.has(フォーム)) continue;
            const 列一覧 = フォーム.closest('.ツリー列一覧');
            const 行 = 列一覧.closest('[data-tree-children]')?.previousElementSibling;
            let 元の要素 = document.activeElement;
            if (元の要素 === document.body) 元の要素 = 最後のフォーカス;
            let 起点 = 行;
            if (列一覧.contains(元の要素) && 元の要素.matches('.ツリー列行')) 起点 = 元の要素;
            編集一覧.set(フォーム, { 起点, 行 });
            const 入力 = フォーム.querySelector(フォーム.dataset.editorInitialFocus === 'type' ? '[role=combobox]' : '[data-column-name-input]');
            // 追加ボタンが入力行に置き換わると、DOMから外れたボタンからは所属を取得できない。
            const 追加から開始か = document.activeElement === document.body && 最後の追加先 === 列一覧;
            if (入力 && document.activeElement !== 入力 && !入力.matches(':disabled') && !フォーム.closest('[hidden],[inert]') &&
                (追加から開始か || 編集元か(元の要素, 列一覧, 行))) {
                入力.focus({ preventScroll: true });
            }
        }
    };
    const フォーム選択子 = '[data-tree-inline-editor],[data-column-editor],[data-relation-column-editor],[data-edit-focus-lock]';
    const 有効なフォームか = フォーム => フォーム?.isConnected && !フォーム.closest('[hidden],[inert]');
    const 入力要素 = 'input:not([type="hidden"]),textarea,select,[contenteditable="true"],button';
    let 保持フォーム = null, 保持要素 = null;
    const フォーム内か = 要素 => 保持フォーム?.contains(要素) ||
        (要素?.closest?.('dialog[open]') && 根.contains(要素.closest('dialog[open]')));
    const 保持を確認 = () => {
        if (有効なフォームか(保持フォーム)) return true;
        保持フォーム = 保持要素 = null;
        return false;
    };
    const 戻す = () => {
        if (!保持を確認() || フォーム内か(document.activeElement)) return;
        const 戻り先 = 保持要素?.isConnected && !保持要素.matches(':disabled') ? 保持要素 :
            [...保持フォーム.querySelectorAll(入力要素)].find(要素 => !要素.matches(':disabled') && !要素.closest('[hidden],[inert]'));
        戻り先?.focus({ preventScroll: true });
    };
    const 保持先を更新 = 引数 => {
        const 要素 = 引数.target;
        if (保持を確認() && !フォーム内か(要素)) {
            引数.stopImmediatePropagation();
            戻す();
            return;
        }
        const フォーム = 要素.closest?.(フォーム選択子);
        if (根.contains(フォーム) && 有効なフォームか(フォーム)) {
            保持フォーム = フォーム;
            保持要素 = 要素;
        }
    };
    const フォーカス離脱 = () => queueMicrotask(戻す);
    const 編集外の操作 = 引数 => {
        if (!保持を確認() || フォーム内か(引数.target)) return;
        引数.preventDefault();
        引数.stopImmediatePropagation();
        戻す();
    };
    const 編集中のキー = 引数 => {
        if (!['Enter', 'Escape', 'Tab'].includes(引数.key) || 引数.isComposing || 引数.keyCode === 229 || IME?.変換中か(引数) ||
            !保持を確認() || !保持フォーム.contains(引数.target)) return;
        if (引数.key === 'Tab') {
            if (引数.target.matches('[role=combobox][aria-expanded=true]')) return;
            const 移動先 = [...保持フォーム.querySelectorAll(入力要素)].filter(要素 =>
                要素.tabIndex >= 0 && !要素.matches(':disabled') && !要素.closest('[hidden],[inert]') && 要素.getClientRects().length > 0);
            if (!移動先.length) return;
            const 現在位置 = 移動先.indexOf(引数.target);
            const 次の位置 = 現在位置 < 0 ? (引数.shiftKey ? 移動先.length - 1 : 0) :
                (現在位置 + (引数.shiftKey ? -1 : 1) + 移動先.length) % 移動先.length;
            引数.preventDefault();
            移動先[次の位置].focus({ preventScroll: true });
            return;
        }
        const 取消か = 引数.key === 'Escape';
        if (!取消か && (!保持フォーム.matches('[data-edit-focus-lock]') ||
            !引数.target.matches('input:not([type=checkbox]):not([aria-expanded=true]),select'))) return;
        const 操作 = 保持フォーム.querySelector(取消か ? '[data-tree-edit-discard], [data-edit-cancel]' : '[data-edit-apply]');
        if (!操作 || 操作.disabled) return;
        引数.preventDefault();
        引数.stopImmediatePropagation();
        操作.click();
    };
    document.addEventListener('focusin', 保持先を更新, true);
    document.addEventListener('focusout', フォーカス離脱, true);
    document.addEventListener('focusin', フォーカス変更, true);
    document.addEventListener('pointerdown', 編集外の操作, true);
    document.addEventListener('click', 編集外の操作, true);
    document.addEventListener('contextmenu', 編集外の操作, true);
    document.addEventListener('keydown', 編集中のキー, true);
    const 監視 = new MutationObserver(更新); 監視.observe(木, { childList: true, subtree: true });
    更新();
    return { dispose() {
        監視.disconnect();
        document.removeEventListener('focusin', 保持先を更新, true);
        document.removeEventListener('focusout', フォーカス離脱, true);
        document.removeEventListener('focusin', フォーカス変更, true);
        document.removeEventListener('pointerdown', 編集外の操作, true);
        document.removeEventListener('click', 編集外の操作, true);
        document.removeEventListener('contextmenu', 編集外の操作, true);
        document.removeEventListener('keydown', 編集中のキー, true);
        編集一覧.clear();
    } };
}

export function ダイアログを開く(要素) {
    if (要素?.isConnected && !要素.open) 要素.showModal();
}

function ツリー確認を開く(根, テンプレート, 準備) {
    const 見本 = 根.querySelector(`template[data-${テンプレート}]`);
    const 確認 = (見本?.content.firstElementChild ?? 見本?.firstElementChild)?.cloneNode(true);
    if (!確認) return Promise.resolve('cancel');
    準備?.(確認);
    return new Promise(resolve => {
        確認.addEventListener('close', () => { 確認.remove(); resolve(確認.returnValue || 'cancel'); }, { once: true });
        根.append(確認);
        確認.showModal();
    });
}

export function バックアップ適用確認(根, 対象, DB削除か = false) {
    return ツリー確認を開く(根, 'apply-backup-dialog', 確認 => {
        確認.querySelector('[data-backup-target]').textContent = 対象;
        if (!DB削除か) return;
        確認.querySelector('[data-backup-required]').hidden = true;
        確認.querySelector('[data-backup-optional]').hidden = false;
        const バックアップなし = 確認.querySelector('[data-skip-database-backup]');
        バックアップなし.hidden = バックアップなし.disabled = false;
        const 適用 = 確認.querySelector('[data-backup-delete-label]');
        適用.textContent = 適用.dataset.backupDeleteLabel;
    });
}

export function 名前参照確認(根, 短い案, 完全修飾案) {
    return ツリー確認を開く(根, 'tree-reference-dialog', 確認 => {
        for (const [種類, コード] of [['short', 短い案], ['full', 完全修飾案]]) {
            const 項目 = 確認.querySelector(`[data-reference-option="${種類}"]`);
            項目.hidden = !コード;
            項目.querySelector('button').disabled = !コード;
            項目.querySelector('pre').textContent = コード ?? '';
        }
    });
}

export function DB表示順ドラッグを初期化(根, 参照, IME) {
    let 移動 = null, 幽霊 = null, 指示 = null, クリック抑止か = false;
    const 掃除 = () => {
        移動?.行.classList.remove('DB表示移動元');
        幽霊?.remove(); 指示?.remove(); 幽霊 = 指示 = null; 移動 = null;
        根.classList.remove('DB表示移動中', 'DB表示移動禁止');
    };
    const 取消 = () => { if (移動?.開始済みか) クリック抑止か = true; 掃除(); };
    const 押下 = 引数 => {
        クリック抑止か = false;
        const ハンドル = 引数.target.closest('[data-db-order-handle]');
        const 行 = ハンドル?.closest('[data-db-order-row]');
        if (!行 || 引数.button !== 0 || 引数.pointerType === 'touch' || 根.closest('[inert]') || IME.変換中か(引数) || 行.dataset.dbOrderEnabled !== 'true') return;
        移動 = { ID: 行.dataset.dbOrderRow, 行, ハンドル, X: 引数.clientX, Y: 引数.clientY, ポインター: 引数.pointerId, 開始済みか: false, 対象: null };
    };
    const 位置変更 = 引数 => {
        if (!移動 || 引数.pointerId !== 移動.ポインター) return;
        if (!移動.行.isConnected || 移動.行.dataset.dbOrderEnabled !== 'true' || 移動.行.closest('[inert]')) { 取消(); return; }
        if (!移動.開始済みか && Math.hypot(引数.clientX - 移動.X, 引数.clientY - 移動.Y) < 5) return;
        if (!移動.開始済みか) {
            移動.開始済みか = true; 根.classList.add('DB表示移動中'); 移動.行.classList.add('DB表示移動元');
            幽霊 = document.createElement('div'); 幽霊.className = '移動プレビュー'; 幽霊.textContent = 移動.行.getAttribute('aria-label'); document.body.append(幽霊);
            指示 = document.createElement('div'); 指示.className = '挿入位置'; document.body.append(指示);
        }
        引数.preventDefault(); 幽霊.style.left = `${引数.clientX + 14}px`; 幽霊.style.top = `${引数.clientY + 14}px`;
        const 行 = document.elementFromPoint(引数.clientX, 引数.clientY)?.closest('[data-db-order-row]');
        移動.対象 = null; 指示.style.display = 'none'; 根.classList.add('DB表示移動禁止');
        if (!行 || !根.contains(行) || 行 === 移動.行 || 行.dataset.dbOrderEnabled !== 'true') return;
        const 枠 = 行.getBoundingClientRect(); 移動.前か = 引数.clientY < 枠.top + 枠.height / 2; 移動.対象 = 行.dataset.dbOrderRow;
        指示.style.cssText = `display:block;left:${枠.left}px;top:${移動.前か ? 枠.top : 枠.bottom}px;width:${枠.width}px;height:3px`;
        根.classList.remove('DB表示移動禁止');
    };
    const 解放 = async 引数 => {
        if (!移動 || 引数.pointerId !== 移動.ポインター) return;
        位置変更(引数);
        const 現在 = 移動;
        if (!現在) return;
        if (現在.開始済みか) クリック抑止か = true;
        掃除();
        if (現在.開始済みか && 現在.対象) {
            await 参照.invokeMethodAsync('DB表示順ドロップAsync', 現在.ID, 現在.対象, 現在.前か);
            根.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'confirm' }));
        }
    };
    const クリック = 引数 => { if (クリック抑止か) { 引数.preventDefault(); 引数.stopPropagation(); クリック抑止か = false; } };
    const キー = 引数 => { if (引数.key === 'Escape' && 移動 && !IME.変換中か(引数)) { 引数.preventDefault(); 引数.stopPropagation(); 取消(); } };
    根.addEventListener('pointerdown', 押下); 根.addEventListener('click', クリック, true); 根.addEventListener('keydown', キー, true);
    document.addEventListener('pointermove', 位置変更, { passive: false }); document.addEventListener('pointerup', 解放); document.addEventListener('pointercancel', 取消); window.addEventListener('blur', 取消);
    return { dispose() { 掃除(); 根.removeEventListener('pointerdown', 押下); 根.removeEventListener('click', クリック, true); 根.removeEventListener('keydown', キー, true); document.removeEventListener('pointermove', 位置変更); document.removeEventListener('pointerup', 解放); document.removeEventListener('pointercancel', 取消); window.removeEventListener('blur', 取消); } };
}

function 移動先を案内(根) {
    const 終了 = new AbortController();
    const 設定 = {signal: 終了.signal};
    const 矢印 = document.createElement('div');
    矢印.className = '移動先矢印';
    矢印.hidden = true;
    矢印.setAttribute('aria-hidden', 'true');
    const SVG名前空間 = 'http://www.w3.org/2000/svg';
    const 図 = document.createElementNS(SVG名前空間, 'svg');
    const 線 = document.createElementNS(SVG名前空間, 'path');
    const ストライプ = document.createElementNS(SVG名前空間, 'path');
    ストライプ.classList.add('移動先ストライプ');
    const 矢じり = document.createElementNS(SVG名前空間, 'polygon');
    矢じり.setAttribute('points', '0,0 -8,-4 -8,4');
    図.append(線, ストライプ, 矢じり);
    矢印.append(図);
    根.append(矢印);
    let 描画 = 0, 強調;
    const 移動先 = 起点 => 起点.dataset.navigationSource === 'database'
        ? 根.querySelector('.DB一覧 > [data-対象-id="' + CSS.escape(起点.dataset.navigationDb) + '"]')
        : 起点.closest('.対象文書')?.querySelector('[data-navigation-csharp]');
    function 消す() {
        矢印.hidden = true;
        強調?.classList.remove('移動先強調');
        強調 = undefined;
    }
    function 更新する() {
        描画 = 0;
        消す();
        const 起点 = 根.querySelector('[data-navigation-source]:hover') ?? 根.querySelector('[data-navigation-source]:focus-visible');
        if (!起点 || 起点.disabled || !起点.getClientRects().length) return;
        const DBへ = 起点.dataset.navigationSource === 'database';
        const 対象 = 移動先(起点);
        const 終点 = DBへ ? 対象?.querySelector('.対象名') : 対象;
        if (!終点?.getClientRects().length) return;
        const 元 = 起点.getBoundingClientRect(), 先 = 対象.getBoundingClientRect();
        const 枠 = (DBへ ? 対象.closest('.ナビゲーション') : 根).getBoundingClientRect();
        if (先.right <= 枠.left || 先.bottom <= Math.max(0, 枠.top) || 先.top >= Math.min(innerHeight, 枠.bottom)) return;
        const 元X = 元.left + 元.width / 2;
        const 元Y = DBへ ? 元.bottom + 2 : 元.top - 3;
        const 先X = DBへ ? 先.right + 3 : 先.left + 先.width / 2;
        const 先Y = DBへ ? 先.top + 先.height / 2 : 先.bottom + 4;
        const 曲がり幅 = Math.max(16, Math.min(72, Math.abs(元X - 先X) * 0.35));
        const 曲がり高さ = Math.max(10, Math.min(48, Math.abs(元Y - 先Y) * 0.4));
        const 制御点 = DBへ
            ? [元X, 元Y + 曲がり高さ, 先X + 曲がり幅, 先Y]
            : [Math.abs(元X - 先X) < 12 ? 元X + 16 : 元X, 元Y - 曲がり高さ, 先X, 先Y + 曲がり高さ];
        const 経路 = `M ${元X} ${元Y} C ${制御点.join(' ')} ${先X} ${先Y}`;
        線.setAttribute('d', 経路);
        ストライプ.setAttribute('d', 経路);
        矢じり.setAttribute('transform', `translate(${先X} ${先Y}) rotate(${DBへ ? 180 : -90})`);
        矢印.hidden = false;
        強調 = 対象;
        強調.classList.add('移動先強調');
    }
    const 予約 = () => { if (!描画) 描画 = requestAnimationFrame(更新する); };
    for (const 種類 of ['pointerover', 'pointerout', 'focusin', 'focusout']) 根.addEventListener(種類, 予約, 設定);
    let 選択待ち;
    const 選択監視 = new MutationObserver(() => {
        if (!選択待ち?.isConnected || 選択待ち.getAttribute('aria-selected') === 'true' || 選択待ち.dataset.選択中 === 'true') {
            const 対象 = 選択待ち;
            選択監視.disconnect();
            選択待ち = undefined;
            if (対象?.getClientRects().length) 対象.focus();
        }
    });
    根.addEventListener('click', 引数 => {
        選択監視.disconnect();
        const 起点 = 引数.target.closest('[data-navigation-source]');
        if (!起点 || 起点.disabled) return;
        消す();
        選択待ち = 移動先(起点);
        if (選択待ち) 選択監視.observe(選択待ち, {attributes: true, attributeFilter: ['aria-selected', 'data-選択中']});
    }, 設定);
    window.addEventListener('scroll', 予約, {...設定, capture: true});
    window.addEventListener('resize', 予約, 設定);
    const 幅監視 = new ResizeObserver(予約);
    幅監視.observe(根.querySelector('.ナビゲーション') ?? 根);
    return {dispose() { 終了.abort(); 幅監視.disconnect(); 選択監視.disconnect(); cancelAnimationFrame(描画); 消す(); 矢印.remove(); }};
}

export function 操作待機表示を初期化(根) {
    const 表示 = 根.querySelector('[data-manager-wait-client]');
    const 文言 = 表示?.querySelector('[data-manager-wait-text]');
    if (!文言) return { dispose() {} };
    const 消す = () => { 表示.hidden = true; 文言.textContent = ''; };
    const 押下 = 引数 => {
        const ボタン = 引数.target.closest('button[data-manager-wait]:enabled');
        if (引数.defaultPrevented || !ボタン || !根.contains(ボタン)) return;
        文言.textContent = ボタン.dataset.managerWait;
        表示.hidden = false;
    };
    const 応答監視 = new MutationObserver(消す);
    応答監視.observe(根,{ attributes:true, attributeFilter:['data-manager-operation-revision'] });
    根.addEventListener('click',押下);
    return { dispose() { 応答監視.disconnect(); 根.removeEventListener('click',押下); 消す(); } };
}

export function 初期化(根, 参照) {
    const IME = IME入力を保護(根);
    const ツリー = ツリーを初期化(根, IME);
    const 列フォーカス = 列編集フォーカスを初期化(根, IME);
    const DBドラッグ = DB表示順ドラッグを初期化(根, 参照, IME);
    const 移動案内 = 移動先を案内(根);
    const 操作待機 = 操作待機表示を初期化(根);
    const キー = (引数) => {
        if (IME.変換中か(引数) || 引数.target.closest('dialog.FLinq履歴ダイアログ[open]')) return;
        if ((引数.ctrlKey || 引数.metaKey) && 引数.key.toLowerCase() === 'k') { 引数.preventDefault(); 参照.invokeMethodAsync('パレットを開くAsync'); }
        else if (引数.key === 'F10' && 引数.shiftKey && !引数.target.closest('input,textarea,select,[contenteditable="true"]')) { const 行 = 引数.target.closest('[data-対象-id]'); if (行) { 引数.preventDefault(); 引数.stopPropagation(); 行.querySelector('[data-メニュー起点]')?.click(); } }
        else if ((引数.key === 'Enter' || 引数.key === ' ') && 引数.target.hasAttribute('data-対象-id')) { 引数.preventDefault(); 引数.target.click(); }
    };
    const 離脱 = (引数) => { if (根.dataset.未保管 === 'true') { 引数.preventDefault(); 引数.returnValue = ''; } };
    window.addEventListener('beforeunload', 離脱);
    根.addEventListener('keydown', キー);
    return { dispose() { 操作待機.dispose(); 移動案内.dispose(); DBドラッグ.dispose(); 列フォーカス.dispose(); ツリー.dispose(); IME.dispose(); window.removeEventListener('beforeunload', 離脱); 根.removeEventListener('keydown', キー); } };
}
// 運用と開発のサーバーを並べて開いたとき、ブラウザーのタブだけでも見分けられるようにする。
export function 題名に環境名を出す(名前) {
    const 基本 = 'Seamless Manager';
    document.title = 名前 ? `[${名前}] ${基本}` : 基本;
}
export function コード位置へ移動(入力,開始,長さ){
    if(!入力?.isConnected){return;}
    入力.focus({preventScroll:true});
    入力.setSelectionRange(開始,開始+長さ);
    const 行数=入力.value.slice(0,開始).split('\n').length-1;
    const 行高=parseFloat(getComputedStyle(入力).lineHeight)||20;
    入力.scrollTop=Math.max(0,行数*行高-行高*2);
    入力.scrollIntoView({block:'nearest'});
}

export function コード診断を初期化(根) {
    let 描画予約 = 0;
    let 前の入力 = null;
    let 前の吹き出し = null;
    const 監視 = new ResizeObserver(更新を予約);
    監視.observe(根);

    function 更新を予約() {
        if (!描画予約) 描画予約 = requestAnimationFrame(描画);
    }
    function 本文の表示範囲(入力) {
        // clientWidth / clientHeight exclude only the scrollbars actually occupying space.
        const 外枠 = 入力.getBoundingClientRect();
        const left = 外枠.left + 入力.clientLeft;
        const top = 外枠.top + 入力.clientTop;
        return { left, top, right: left + 入力.clientWidth, bottom: top + 入力.clientHeight };
    }
    function 原因範囲(コード, 吹き出し) {
        const 本文 = コード.textContent;
        let 先頭 = Number(吹き出し.dataset.diagnosticStart);
        if (!Number.isInteger(先頭) || 先頭 < 0 || 先頭 >= 本文.length) return null;
        let 末尾 = 先頭 + Number(吹き出し.dataset.diagnosticLength);
        if (末尾 <= 先頭) {
            // SDKが行と列だけを返す場合は、その位置から識別子の末尾まで囲む。
            末尾 = 先頭 + (本文.slice(先頭).match(/^[\p{L}\p{N}_@]+/u)?.[0].length ?? 1);
        }
        const 範囲 = document.createRange();
        const 文字 = document.createTreeWalker(コード, NodeFilter.SHOW_TEXT);
        let 累計 = 0;
        let 開始済み = false;
        while (文字.nextNode()) {
            const 節 = 文字.currentNode;
            const 次 = 累計 + 節.length;
            if (!開始済み && 先頭 < 次) {
                範囲.setStart(節, 先頭 - 累計);
                開始済み = true;
            }
            if (開始済み && 末尾 <= 次) {
                範囲.setEnd(節, 末尾 - 累計);
                return 範囲;
            }
            累計 = 次;
        }
        return null;
    }
    function 原因へ移動(吹き出し) {
        const 入力 = 根.querySelector('textarea');
        const コード = 根.querySelector('.コード色表示 code');
        const 位置 = コード && 原因範囲(コード, 吹き出し)?.getClientRects()[0];
        if (!入力 || !位置) return;
        const 枠 = 本文の表示範囲(入力);
        const 行高 = parseFloat(getComputedStyle(入力).lineHeight) || 22;
        if (位置.top < 枠.top || 位置.bottom > 枠.bottom) {
            入力.scrollTop += 位置.top - 枠.top - 2 * 行高;
        }
        if (位置.left < 枠.left || 位置.right > 枠.right) {
            入力.scrollLeft += 位置.left - 枠.left - 24;
        }
        更新を予約();
    }
    function 描画() {
        描画予約 = 0;
        const 接続 = 根.querySelector('.コード診断接続');
        const コード = 根.querySelector('.コード色表示 code');
        if (!接続 || !コード || !前の入力) return;
        const 原点 = 接続.getBoundingClientRect();
        const 枠 = 本文の表示範囲(前の入力);
        const 要素 = [];
        function 追加(種類, 属性) {
            const 図形 = document.createElementNS('http://www.w3.org/2000/svg', 種類);
            for (const [名前, 値] of Object.entries(属性)) 図形.setAttribute(名前, 値);
            要素.push(図形);
        }
        for (const 吹き出し of 根.querySelectorAll('[data-diagnostic-start]')) {
            const 範囲 = 原因範囲(コード, 吹き出し);
            if (!範囲) continue;
            let 接続済み = false;
            for (const 文字 of 範囲.getClientRects()) {
                const 左 = Math.max(文字.left, 枠.left) - 原点.left;
                const 右 = Math.min(Math.max(文字.right, 文字.left + 5), 枠.right) - 原点.left;
                if (右 <= 左 || 文字.bottom < 枠.top || 文字.top > 枠.bottom) continue;
                const 上 = Math.max(文字.top - 2, 枠.top) - 原点.top;
                if (!接続済み) {
                    const 吹 = 吹き出し.getBoundingClientRect();
                    const 始点 = 吹.left + Math.min(吹.width - 16, Math.max(16, 文字.left - 吹.left)) - 原点.left;
                    const 始点縦 = 吹.bottom - 原点.top;
                    const 終点 = (左 + 右) / 2;
                    const 中間 = (始点縦 + 上) / 2;
                    追加('path', { d: `M${始点} ${始点縦} C${始点} ${中間} ${終点} ${中間} ${終点} ${上}` });
                    接続済み = true;
                }
                if (文字.bottom + 2 < 枠.bottom) {
                    const 下 = 文字.bottom + 2 - 原点.top;
                    追加('line', { x1: 左, x2: 右, y1: 下, y2: 下 });
                }
            }
        }
        接続.replaceChildren(...要素);
    }
    const クリック = 引数 => {
        const 吹き出し = 引数.target.closest('[data-diagnostic-start]');
        if (吹き出し) 原因へ移動(吹き出し);
    };
    根.addEventListener('click', クリック);
    根.addEventListener('scroll', 更新を予約, true);
    return {
        update() {
            const 入力 = 根.querySelector('textarea');
            if (入力 !== 前の入力) {
                if (前の入力) 監視.unobserve(前の入力);
                前の入力 = 入力;
                if (入力) 監視.observe(入力);
            }
            const 最初 = 根.querySelector('[data-diagnostic-start]');
            if (最初 && 最初 !== 前の吹き出し) 原因へ移動(最初);
            前の吹き出し = 最初;
            更新を予約();
        },
        dispose() {
            cancelAnimationFrame(描画予約);
            監視.disconnect();
            根.removeEventListener('click', クリック);
            根.removeEventListener('scroll', 更新を予約, true);
        }
    };
}

// 参照: 本文の同期(入力を同期Async)を受け取る .NET 側の参照。色付けと行番号はこの場で行い、本文は入力が止まったときにまとめて送る。
export function コード表示を初期化(根, 入力, 色, 番号, 参照) {
    if (!根?.isConnected || ![入力, 色, 番号].every(要素 => 要素?.isConnected && 根.contains(要素))) return null;
    let 破棄済みか = false;
    let 更新予約 = 0;
    const 行番号の始め = Number(根.dataset.行番号開始 ?? 1);
    let 色付け済み = null;
    const 色本文 = 色.querySelector('code');
    let 保持値 = 入力.value;
    const 保留入力 = [];
    let 選択範囲 = [0, 0];
    const 行番号欄 = 番号.parentElement;
    let 行選択 = null;
    const 行位置 = (座標, 開始位置) => {
        const 様式 = getComputedStyle(番号);
        const 行 = Math.floor((座標 - 番号.getBoundingClientRect().top - parseFloat(様式.paddingTop)) / parseFloat(様式.lineHeight));
        return Math.max(0, Math.min(行, 開始位置.length - 1));
    };
    const 行範囲を選ぶ = 座標 => {
        const {開始位置,起点} = 行選択;
        const 行 = 行位置(座標, 開始位置);
        const {開始,終了,逆順}=行全体の選択(起点,行,番号=>開始位置[番号],入力.value.length);
        入力.setSelectionRange(開始,終了,逆順?'backward':'forward');
    };
    const 行を押す = イベント => {
        if (イベント.button !== 0 || 行選択) return;
        const 開始位置 = [0, ...Array.from(入力.value.matchAll(/\n/g), 改行 => 改行.index + 1)];
        const 上端 = 番号.getBoundingClientRect().top + parseFloat(getComputedStyle(番号).paddingTop);
        const 下端 = 上端 + 開始位置.length * parseFloat(getComputedStyle(番号).lineHeight);
        if (イベント.clientY < 上端 || イベント.clientY >= 下端) return;
        イベント.preventDefault();
        入力.focus({preventScroll:true});
        行番号欄.setPointerCapture(イベント.pointerId);
        行選択 = {開始位置,起点:行位置(イベント.clientY, 開始位置),pointerId:イベント.pointerId};
        行範囲を選ぶ(イベント.clientY);
    };
    const 行を移動 = イベント => {
        if (行選択?.pointerId === イベント.pointerId) 行範囲を選ぶ(イベント.clientY);
    };
    const 行選択を終了 = イベント => {
        if (行選択?.pointerId === イベント.pointerId) 行選択 = null;
    };
    const 編集範囲 = () => 根.hasAttribute('data-code-edit-start')
        ? [Number(根.dataset.codeEditStart), 保持値.length - Number(根.dataset.codeEditSuffix)] : null;
    const 入力前 = イベント => {
        選択範囲 = [入力.selectionStart, 入力.selectionEnd];
        const 範囲 = 編集範囲();
        if (!範囲 || !イベント.cancelable || イベント.inputType?.startsWith('history')) return;
        let [先頭, 末尾] = 選択範囲;
        if (先頭 === 末尾 && イベント.inputType === 'deleteContentBackward') 先頭--;
        if (先頭 === 末尾 && イベント.inputType === 'deleteContentForward') 末尾++;
        if (先頭 < 範囲[0] || 末尾 > 範囲[1]) イベント.preventDefault();
    };
    const 入力を検査 = イベント => {
        const 範囲 = 編集範囲();
        if (!範囲) return;
        const 前 = 保持値.slice(0, 範囲[0]);
        const 後 = 保持値.slice(範囲[1]);
        if (入力.value.length >= 前.length + 後.length && 入力.value.startsWith(前) && 入力.value.endsWith(後)) {
            保持値 = 入力.value;
            return;
        }
        入力.value = 保持値;
        入力.setSelectionRange(...選択範囲);
        イベント.stopImmediatePropagation();
    };
    const スクロール = () => {
        色本文.style.transform = `translate(${-入力.scrollLeft}px,${-入力.scrollTop}px)`;
        番号.style.transform = `translateY(${-入力.scrollTop}px)`;
        const 範囲 = 編集範囲();
        if (範囲) {
            const 様式 = getComputedStyle(入力);
            const 行高 = parseFloat(様式.lineHeight);
            const 上端 = parseFloat(様式.paddingTop) - 入力.scrollTop;
            const 開始行 = 保持値.slice(0, 範囲[0]).split('\n').length - 1;
            const 終了行 = 保持値.slice(0, 範囲[1]).split('\n').length;
            根.style.setProperty('--編集上端', `${Math.max(0, 上端 + 開始行 * 行高)}px`);
            根.style.setProperty('--編集下端', `${Math.max(0, 上端 + 終了行 * 行高)}px`);
        }
    };
    const 寸法を合わせる = () => {
        更新予約 = 0;
        if (破棄済みか) return;
        if (根.classList.contains('DBコード枠') && 入力.getClientRects().length > 0) {
            const 文書 = 根.closest('.文書領域');
            const フッター = 根.closest('.作業領域')?.querySelector('.作業フッター');
            let 下余白 = 0;
            let フッター高 = 0;
            if (文書) 下余白 = parseFloat(getComputedStyle(文書).paddingBottom) || 0;
            if (フッター) フッター高 = フッター.getBoundingClientRect().height;
            const 入力様式 = getComputedStyle(入力);
            const 行高 = parseFloat(入力様式.lineHeight);
            const 入力余白 = parseFloat(入力様式.paddingTop) + parseFloat(入力様式.paddingBottom);
            // サーバーの行数(1往復遅れる)ではなく、いま入力欄にある行数を使う。
            const 行数 = 入力.value.split('\n').length;
            const 本文高 = 行数 * 行高 + 入力余白;
            const 横バー高 = 入力.offsetHeight - 入力.clientHeight;
            const 固定行高 = Array.from(根.querySelectorAll('.固定コード行'))
                .reduce((高さ, 行) => 高さ + 行.getBoundingClientRect().height, 0);
            const 上端 = 根.getBoundingClientRect().top + window.scrollY;
            // When headers exceed a short viewport, allow the page to scroll to a usable editor.
            const 表示可能高 = Math.max(行高 * 3 + 入力余白, Math.floor(window.innerHeight - 上端 - 固定行高 - フッター高 - 下余白 - 2));
            const 内容に合わせるか = 根.dataset.宣言表示 === 'true' || 固定行高 > 0;
            const 高さ = 内容に合わせるか ? Math.min(本文高 + 横バー高, 表示可能高) : Math.max(120, 表示可能高);
            根.style.setProperty('--DBコード高さ', `${高さ}px`);
        }
        根.style.setProperty('--コード番号桁', String(番号.textContent.trim().split('\n').at(-1).length));
        色.style.width = `${入力.clientWidth}px`;
        色.style.height = `${入力.clientHeight}px`;
        番号.parentElement.style.height = `${入力.clientHeight}px`;
        スクロール();
    };
    const 寸法更新を予約 = () => {
        if (!破棄済みか && !更新予約) 更新予約 = requestAnimationFrame(寸法を合わせる);
    };
    // 色付けと行番号をこの場で行う。サーバーの返事を待たないので、色が消える間がない。
    const 色と行番号を更新 = () => {
        const 本文 = 入力.value;
        if (本文 === 色付け済み) return;
        色付け済み = 本文;
        const 文書 = 色.ownerDocument;
        const 断片 = 文書.createDocumentFragment();
        for (const { text, style } of 色付け(本文)) {
            if (style) {
                const 印 = 文書.createElement('span');
                印.className = style;
                印.textContent = text;
                断片.append(印);
            } else 断片.append(text);
        }
        断片.append('\n');
        色本文.replaceChildren(断片);
        番号.textContent = Array.from({ length: 本文.split('\n').length }, (_, 番) => 行番号の始め + 番).join('\n');
        根.dataset.待機中 = 'false';
    };
    // 本文はキーごとではなく、入力が止まって 250 ミリ秒後(続けて打つときも 1 秒以内)、
    // 入力欄を離れたとき、補完などの問い合わせと一緒に、サーバーへ送る。
    const 同期の待ち = 250, 同期の上限 = 1000;
    let 同期の時計 = 0, 同期の最初 = 0, 変換中 = false, 送信済み = 入力.value;
    const 同期を送る = () => {
        clearTimeout(同期の時計);
        同期の時計 = 0; 同期の最初 = 0;
        if (破棄済みか || !参照 || 入力.readOnly) return;
        const 値 = 入力.value;
        if (値 === 送信済み) return;
        送信済み = 値;
        参照.invokeMethodAsync('入力を同期Async', 値).catch(誤り => {
            if (!破棄済みか) console.error('エディターの本文をサーバーへ同期できませんでした。', 誤り);
        });
    };
    const 同期を予約 = () => {
        if (!参照 || 入力.readOnly || 変換中) return;
        const 今 = performance.now();
        if (!同期の最初) 同期の最初 = 今;
        clearTimeout(同期の時計);
        同期の時計 = setTimeout(同期を送る, Math.max(0, Math.min(同期の待ち, 同期の最初 + 同期の上限 - 今)));
    };
    const 変換を始めた = () => { 変換中 = true; };
    const 変換を終えた = () => { 変換中 = false; 同期を予約(); };
    const 更新 = () => {
        保持値 = 入力.value;
        色と行番号を更新();
        寸法更新を予約();
        スクロール();
    };
    const ブラウザー入力 = () => {
        保留入力.push(入力.value);
        更新();
        同期を予約();
    };
    const 描画値を同期 = (本文, 確認値) => {
        // 親がまだ本文を受け取り中のとき(本文が null)は、古い本文で書き戻さず、色と行番号だけ更新する。
        if (本文 == null) { 更新(); return; }
        const { 残り, 上書き } = 描画値の判定(保留入力, 本文, 確認値, 入力.value);
        保留入力.splice(0, 保留入力.length, ...残り);
        if (上書き !== null) {
            const { selectionStart, selectionEnd, selectionDirection, scrollTop, scrollLeft } = 入力;
            入力.value = 上書き;
            入力.setSelectionRange(selectionStart, selectionEnd, selectionDirection);
            入力.scrollTop = scrollTop;
            入力.scrollLeft = scrollLeft;
            // サーバーから来た本文を、そのままサーバーへ送り返さない。
            送信済み = 上書き;
        }
        更新();
    };
    const 寸法監視 = new ResizeObserver(寸法更新を予約);
    寸法監視.observe(根);
    寸法監視.observe(入力);
    const 文書見出し = 根.closest('.文書領域')?.querySelector('.文書見出し');
    if (文書見出し) 寸法監視.observe(文書見出し);
    window.addEventListener('resize', 寸法更新を予約);
    入力.addEventListener('scroll', スクロール, { passive: true });
    入力.addEventListener('beforeinput', 入力前, true);
    入力.addEventListener('input', 入力を検査, true);
    入力.addEventListener('input', ブラウザー入力);
    入力.addEventListener('blur', 同期を送る);
    入力.addEventListener('compositionstart', 変換を始めた);
    入力.addEventListener('compositionend', 変換を終えた);
    行番号欄.addEventListener('pointerdown', 行を押す);
    行番号欄.addEventListener('pointermove', 行を移動);
    行番号欄.addEventListener('lostpointercapture', 行選択を終了);
    更新();
    return { update: 描画値を同期, flush: 同期を送る, replace(元, 開始, 長さ, 挿入) {
        if (入力.value !== 元.replace(/\r\n?/g, '\n')) return false;
        const 先頭 = 元.slice(0, 開始).replace(/\r\n?/g, '\n').length;
        const 終了 = 元.slice(0, 開始 + 長さ).replace(/\r\n?/g, '\n').length;
        const 次 = 挿入.replace(/\r\n?/g, '\n');
        入力.focus({preventScroll:true});
        return 入力欄に適用(入力,{開始:先頭,終了,挿入:次,アンカー:先頭+次.length});
    }, dispose() {
        破棄済みか = true;
        clearTimeout(同期の時計);
        if (更新予約) cancelAnimationFrame(更新予約);
        寸法監視.disconnect();
        window.removeEventListener('resize', 寸法更新を予約);
        入力.removeEventListener('scroll', スクロール);
        入力.removeEventListener('beforeinput', 入力前, true);
        入力.removeEventListener('input', 入力を検査, true);
        入力.removeEventListener('input', ブラウザー入力);
        入力.removeEventListener('blur', 同期を送る);
        入力.removeEventListener('compositionstart', 変換を始めた);
        入力.removeEventListener('compositionend', 変換を終えた);
        行番号欄.removeEventListener('pointerdown', 行を押す);
        行番号欄.removeEventListener('pointermove', 行を移動);
        行番号欄.removeEventListener('lostpointercapture', 行選択を終了);
    } };
}

// ブラウザーで計時する。サーバーの再描画は工程と受付結果だけを伝える。
if (typeof customElements !== 'undefined' && !customElements.get('manager-stopwatch')) {
    // 表示中の時計と、その作業を始めたボタンを、コードエラーの吹き出しと同じ曲線でつなぐ。
    const 時計の接続線 = (() => {
        const 名前空間 = 'http://www.w3.org/2000/svg';
        let 図;
        let 予約 = 0;
        const 監視 = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(() => 予約を入れる());
        const 監視中 = new Set();
        function 予約を入れる() {
            if (!予約) 予約 = requestAnimationFrame(描画);
        }
        function 見えるか(要素) {
            const 枠 = 要素.getBoundingClientRect();
            return 枠.width > 0 && 枠.height > 0 && 枠.bottom > 0 && 枠.top < innerHeight && 枠.right > 0 && 枠.left < innerWidth;
        }
        function 追加(要素, 種類, 属性) {
            const 図形 = document.createElementNS(名前空間, 種類);
            for (const [名前, 値] of Object.entries(属性)) 図形.setAttribute(名前, 値);
            要素.push(図形);
        }
        function 描画() {
            予約 = 0;
            const 図形 = [];
            const 今回 = new Set();
            for (const 時計 of document.querySelectorAll('manager-stopwatch:not([hidden])')) {
                const 接続先 = 時計.dataset.clockAnchor;
                if (!接続先) continue;
                const 範囲 = 時計.closest('[data-manager-clock-scope]') ?? document;
                const ボタン = [...範囲.querySelectorAll('button[data-manager-clock-action]')]
                    .find(候補 => 候補.dataset.managerClockAction === 接続先 && 見えるか(候補));
                if (!ボタン) continue;
                今回.add(時計); 今回.add(ボタン);
                const 時 = 時計.getBoundingClientRect();
                const 押 = ボタン.getBoundingClientRect();
                let 経路;
                if (押.top >= 時.bottom) {
                    const 始点 = 時.left + 時.width / 2, 終点 = 押.left + 押.width / 2, 中間 = (時.bottom + 押.top) / 2;
                    経路 = `M${始点} ${時.bottom} C${始点} ${中間} ${終点} ${中間} ${終点} ${押.top}`;
                } else if (押.bottom <= 時.top) {
                    const 始点 = 時.left + 時.width / 2, 終点 = 押.left + 押.width / 2, 中間 = (時.top + 押.bottom) / 2;
                    経路 = `M${始点} ${時.top} C${始点} ${中間} ${終点} ${中間} ${終点} ${押.bottom}`;
                } else if (押.right <= 時.left || 押.left >= 時.right) {
                    const 左か = 押.right <= 時.left;
                    const 始点 = 左か ? 時.left : 時.right, 終点 = 左か ? 押.right : 押.left, 中間 = (始点 + 終点) / 2;
                    const 始縦 = 時.top + 時.height / 2, 終縦 = 押.top + 押.height / 2;
                    経路 = `M${始点} ${始縦} C${中間} ${始縦} ${中間} ${終縦} ${終点} ${終縦}`;
                } else {
                    continue;
                }
                追加(図形, 'path', { d: 経路 });
                追加(図形, 'rect', { x: 押.left - 3, y: 押.top - 3, width: 押.width + 6, height: 押.height + 6, rx: 8 });
            }
            for (const 要素 of 今回) if (!監視中.has(要素)) { 監視?.observe(要素); 監視中.add(要素); }
            for (const 要素 of 監視中) if (!今回.has(要素)) { 監視?.unobserve(要素); 監視中.delete(要素); }
            if (!図形.length && !図) return;
            if (!図) {
                図 = document.createElementNS(名前空間, 'svg');
                図.classList.add('管理経過時計の接続');
                図.setAttribute('aria-hidden', 'true');
                document.body.append(図);
            }
            図.replaceChildren(...図形);
        }
        addEventListener('resize', 予約を入れる);
        document.addEventListener('scroll', 予約を入れる, true);
        return { 予約: 予約を入れる };
    })();

    class 管理経過時計 extends HTMLElement {
        static observedAttributes = ['data-clock-key','data-clock-anchor','data-clock-sequence','data-clock-state','data-clock-label','data-clock-target','data-clock-offset'];
        #受付;
        #操作;
        #開始;
        #累計 = 0;
        #フレーム;
        #更新待ち = false;
        #動きを減らす = matchMedia('(prefers-reduced-motion: reduce)');

        connectedCallback() { this.#更新する(); }

        disconnectedCallback() {
            if (this.#フレーム !== undefined) cancelAnimationFrame(this.#フレーム);
            this.#フレーム = undefined;
            時計の接続線.予約();
        }

        attributeChangedCallback() { this.#更新する(); }

        受付を待つ(ボタン) {
            if (this.hasAttribute('data-clock-lock')) return false;
            this.#受付 = {
                キー: ボタン.dataset.managerClockAction,
                番号: this.dataset.clockSequence,
                開始: performance.now(),
                案内: ボタン.dataset.managerClockLabel,
                対象: ボタン.dataset.managerClockTarget
            };
            this.setAttribute('data-clock-lock','');
            this.#更新する();
            return true;
        }

        #更新する() {
            if (this.#更新待ち) return;
            this.#更新待ち = true;
            queueMicrotask(() => {
                this.#更新待ち = false;
                if (this.isConnected) this.#描画する();
                時計の接続線.予約();
            });
        }

        #描画する() {
            const { clockKey: キー, clockSequence: 番号, clockState: 状態, clockLabel: 案内, clockTarget: 対象 } = this.dataset;
            const 現在 = performance.now();
            const 同じ受付 = this.#受付 !== undefined && this.#受付.キー === キー;
            const 応答済み = 同じ受付 && this.#受付.番号 !== 番号;
            if (this.#受付 && !応答済み && (状態 === 'idle' || 状態 === 'background')) {
                this.#操作 = undefined;
                this.#開始 = this.#受付.開始;
                this.#累計 = 0;
                this.#表示する(this.#受付.案内,this.#受付.対象);
                return;
            }
            const 受付 = 応答済み ? this.#受付 : undefined;
            this.#受付 = undefined;
            this.toggleAttribute('data-clock-lock',状態 === 'running' || 状態 === 'paused' || 状態 === 'unknown');
            if (状態 === 'idle') {
                this.hidden = true;
                this.#操作 = undefined;
                this.#開始 = undefined;
                this.#累計 = 0;
                this.#針を止める();
                return;
            }
            const 操作 = キー + ':' + 番号;
            if (操作 !== this.#操作) {
                this.#操作 = 操作;
                this.#累計 = 受付 ? 0 : Number(this.dataset.clockOffset) || 0;
                this.#開始 = 受付?.開始 ?? 現在;
            }
            if (状態 === 'running' || 状態 === 'background') {
                this.#開始 ??= 現在;
            } else if (this.#開始 !== undefined) {
                this.#累計 += 現在 - this.#開始;
                this.#開始 = undefined;
            }
            this.#表示する(案内,対象);
        }

        #表示する(案内,対象) {
            const 案内欄 = this.querySelector('[data-clock-label-text]');
            const 対象欄 = this.querySelector('[data-clock-target-text]');
            if (案内欄.textContent !== (案内 ?? '')) 案内欄.textContent = 案内 ?? '';
            if (対象欄.textContent !== (対象 ?? '')) 対象欄.textContent = 対象 ?? '';
            this.hidden = false;
            this.#針を止める();
            this.#文字盤を更新する(performance.now());
        }

        #針を止める() {
            if (this.#フレーム !== undefined) cancelAnimationFrame(this.#フレーム);
            this.#フレーム = undefined;
        }

        #文字盤を更新する(現在) {
            const 経過 = Math.max(0,(this.#累計 + (this.#開始 === undefined ? 0 : 現在 - this.#開始)) / 1000);
            const 秒 = Math.floor(経過);
            const 分 = Math.floor(秒 / 60);
            const 時 = Math.floor(分 / 60);
            const 二桁 = 値 => String(値).padStart(2,'0');
            const 時刻 = (時 ? 時 + ':' : '') + 二桁(分 % 60) + ':' + 二桁(秒 % 60);
            const 時刻欄 = this.querySelector('[data-clock-time]');
            if (時刻欄.textContent !== 時刻) {
                時刻欄.textContent = 時刻;
                時刻欄.dateTime = 'PT' + 秒 + 'S';
            }
            const 針秒 = this.#動きを減らす.matches ? 秒 : 経過;
            this.querySelector('[data-clock-second]').setAttribute('transform','rotate(' + (針秒 % 60 * 6) + ' 32 32)');
            this.querySelector('[data-clock-minute]').setAttribute('transform','rotate(' + (針秒 % 3600 / 10) + ' 32 32)');
            if (this.#開始 !== undefined && this.isConnected) {
                this.#フレーム = requestAnimationFrame(時点 => this.#文字盤を更新する(時点));
            }
        }
    }

    customElements.define('manager-stopwatch',管理経過時計);
    document.addEventListener('click',引数 => {
        const ボタン = 引数.target.closest?.('button[data-manager-clock-action]:enabled');
        const 時計 = ボタン?.closest('[data-manager-clock-scope]')?.querySelector('manager-stopwatch');
        if (時計 && !時計.受付を待つ(ボタン)) {
            引数.preventDefault();
            引数.stopImmediatePropagation();
        }
    },true);
}

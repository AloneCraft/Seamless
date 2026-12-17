import {文字列容量,本文容量上限,入力上限超過か,入力の変換を監視,入力欄の対,入力欄に適用,改行数,行選択を開始,行ドラッグを捕捉} from './editor-input.js';
import {色付け} from './csharp-highlight.js';
import {コードの高さを確保, コード入力操作を初期化, コード位置をスクロール, コード欄を表示, コードのホイール操作, コードシンボルを強調} from './code-operations.js';
import {診断を結ぶ, 診断位置} from './code-diagnostics.js';
import {通知の回避位置} from './progress-notice-position.js';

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

export function 作成名を入力する(入力) {
    if (!入力?.isConnected || !入力.getClientRects().length) return;
    入力.scrollIntoView({ block: 'center', inline: 'nearest' });
    入力.focus({ preventScroll: true });
    入力.select();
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
    根.addEventListener('focusout', 変換終了, true);
    根.addEventListener('keydown', キー, true);
    return {
        変換中か,
        get 変換中() { return 変換対象 !== null; },
        dispose() { 変換対象 = null; 根.removeEventListener('compositionstart', 変換開始, true); 根.removeEventListener('compositionend', 変換終了, true); 根.removeEventListener('focusout', 変換終了, true); 根.removeEventListener('keydown', キー, true); }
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

function 現在の型候補一覧(入力) {
    const 一覧 = 入力.closest('.型入力')?.querySelector('.型候補一覧');
    return 一覧 && 一覧.dataset.completionValue === 入力.value &&
        Number(一覧.dataset.completionCaret) === 入力.selectionStart ? 一覧 : null;
}
function 確定する型候補一覧(引数) {
    if (引数.shiftKey || 引数.ctrlKey || 引数.metaKey || 引数.altKey) return null;
    const 一覧 = 現在の型候補一覧(引数.target);
    return 一覧?.querySelector('[role="option"][aria-selected="true"]') ? 一覧 : null;
}

function 編集を反映できる(入力, IME) {
    return 入力.isConnected && !入力.disabled && !入力.readOnly && !IME.変換中;
}

export function 型入力を初期化(根, 参照) {
    let 破棄済みか = false;
    const 入力 = 根.querySelector('input');
    const IME = IME入力を保護(根);
    const 明示候補 = () => { 根.dataset.候補操作 = 'true'; };
    const 候補ボタン = 引数 => {
        if (引数.target.closest('.型候補ボタン')) 根.dataset.候補操作 = String(根.dataset.候補表示 !== 'true');
    };
    const 自動候補 = () => { delete 根.dataset.候補操作; };
    const 確定文字 = 引数 => {
        if (IME.変換中か(引数) || !引数.cancelable || 引数.inputType !== 'insertText' || 引数.data !== '.') return;
        const 一覧 = 現在の型候補一覧(入力);
        const 位置 = 入力.selectionStart;
        if (!一覧 || 入力.selectionEnd !== 位置) return;
        const 候補 = 一覧.querySelector('[aria-selected="true"][data-completion-dot]');
        if (!候補) return;
        const 開始 = Number(候補.dataset.completionStart);
        const 接頭辞 = 入力.value.slice(開始, 位置);
        if (!接頭辞 || !候補.dataset.completionDot.replace(/^global::/, '').toLowerCase().startsWith(接頭辞.toLowerCase())) return;
        const 挿入=候補.dataset.completionDot;
        if (対入力.適用({開始,終了:開始+Number(候補.dataset.completionLength),挿入,アンカー:開始+挿入.length},引数))
            引数.preventDefault();
    };
    const 表示監視 = new MutationObserver(() => { if (根.dataset.候補表示 !== 'true') delete 根.dataset.候補操作; });
    表示監視.observe(根, { attributes: true, attributeFilter: ['data-候補表示'] });
    const キー = 引数 => {
        if (IME.変換中か(引数)) return;
        const 補完要求か = 引数.key === ' ' && (引数.ctrlKey || 引数.metaKey);
        const 確定一覧 = (引数.key === 'Enter' || 引数.key === 'Tab') && 引数.target === 入力 ? 確定する型候補一覧(引数) : null;
        if (引数.key === 'ArrowDown' || 引数.key === 'ArrowUp' || 確定一覧 || 補完要求か) {
            if (引数.altKey || 補完要求か) 明示候補();
            引数.preventDefault(); 引数.stopPropagation();
            参照.invokeMethodAsync('キー入力Async', 確定一覧 ? 'Enter' : 引数.key, 引数.altKey || 補完要求か,
                入力.selectionStart ?? 入力.value.length, 確定一覧 ? Number(確定一覧.dataset.completionVersion) : 0);
        }
    };
    const 候補を閉じる = () => {
        if (破棄済みか || !根.isConnected || 根.contains(document.activeElement)) return;
        delete 根.dataset.候補操作;
        参照.invokeMethodAsync('閉じるAsync');
    };
    const フォーカス変更 = () => queueMicrotask(候補を閉じる);
    const 確定できる = (元, 一覧版) => {
        if (破棄済みか || !編集を反映できる(入力, IME) || 入力.value !== 元) return false;
        const 一覧 = 現在の型候補一覧(入力);
        return 一覧 !== null && Number(一覧.dataset.completionVersion) === 一覧版;
    };
    根.addEventListener('keydown', キー); 根.addEventListener('focusout', フォーカス変更);
    根.addEventListener('click', 候補ボタン, true); 入力.addEventListener('input', 自動候補);
    入力.addEventListener('beforeinput', 確定文字);
    const 対入力=入力欄の対(入力,IME,'型');
    return {
        caret() { return 入力.selectionStart ?? 入力.value.length; },
        inputState() { return { caret: 入力.selectionStart ?? 入力.value.length, focused: document.activeElement === 入力 }; },
        replace(元,開始,終了,挿入,アンカー,ヘッド,一覧版) {
            // キー操作からサーバーの応答までに別の欄や別の型引数へ移動していることがある。
            if (!根.contains(document.activeElement) || !確定できる(元, 一覧版)) return false;
            if (document.activeElement !== 入力) {
                入力.focus();
                if (!確定できる(元, 一覧版)) return false;
            }
            return 対入力.適用({開始,終了,挿入,アンカー,ヘッド},null,false);
        },
        dispose() {
            破棄済みか = true;
            対入力.dispose(); IME.dispose(); 表示監視.disconnect();
            delete 根.dataset.候補操作;
            根.removeEventListener('keydown', キー);
            根.removeEventListener('focusout', フォーカス変更);
            根.removeEventListener('click', 候補ボタン, true);
            入力.removeEventListener('input', 自動候補);
            入力.removeEventListener('beforeinput', 確定文字);
        }
    };
}

export function 型候補を表示(一覧) {
    一覧.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' });
}

const 元の改行 = { R: '\r', L: '\n', B: '\r\n' };

function 行容量超過か(行一覧, 残り) {
    残り--; // 外側の括弧と末尾の余分なカンマの差
    for (const 行 of 行一覧) {
        残り -= 2;
        for (const 値 of 行) {
            残り -= 文字列容量(値, 残り) + 1;
            if (残り < 0) return true;
        }
    }
    return false;
}

const 行数超過 = Symbol();

function 貼付行を読む(本文, 行情報, 上限) {
    const 行一覧 = [];
    let 行 = [], 位置 = 0, 情報位置 = 0;
    for (;;) {
        if (本文[位置] === '"') {
            let 開始 = ++位置, 値 = '';
            for (;;) {
                if (位置 === 本文.length) return null;
                const 文字 = 本文[位置++];
                if (文字 === '"') {
                    値 += 本文.slice(開始, 位置 - 1);
                    if (本文[位置] !== '"') break;
                    // 重ねた引用符の後半だけを次の区間に残す。
                    開始 = 位置++;
                } else if (行情報 && (文字 === '\r' || 文字 === '\n')) {
                    const 改行位置 = 位置 - 1;
                    if (文字 === '\r' && 本文[位置] === '\n') 位置++;
                    const 元 = 元の改行[行情報[情報位置++]];
                    if (元 && (元[0] !== 文字 || 元.length !== 位置 - 改行位置)) {
                        値 += 本文.slice(開始, 改行位置) + 元;
                        開始 = 位置;
                    }
                }
            }
            行.push(値 === '' && 行情報[情報位置++] === 'N' ? null : 値);
        } else {
            const 開始 = 位置;
            while (位置 < 本文.length && 本文[位置] !== '\t' && 本文[位置] !== '\r' && 本文[位置] !== '\n') 位置++;
            行.push(本文.slice(開始, 位置));
        }
        if (本文[位置] === '\t') { 位置++; continue; }
        行一覧.push(行);
        if (位置 === 本文.length) return 行一覧;
        if (本文[位置] !== '\r' && 本文[位置] !== '\n') return null;
        if (本文[位置++] === '\r' && 本文[位置] === '\n') 位置++;
        if (位置 === 本文.length) return 行一覧;
        if (行一覧.length >= 上限) return 行数超過;
        行 = [];
    }
}

function セル文字列(入力) {
    // textarea の value は CR と CRLF を LF に統一する。編集の応答待ちには現在の入力を優先する。
    const 元 = 入力.dataset.gridCr;
    const 値 = 入力.value;
    return 元 && 元.replace(/\r\n?/g, '\n') === 値 ? 元 : 値;
}

function セルの元表現を同期(入力, 復元値) {
    // 通常入力は必ず文字列で、textarea の改行は LF。取消時だけ元の NULL や CR が必要になる。
    入力.toggleAttribute('data-grid-null', 復元値 === null);
    if (復元値?.includes('\r')) 入力.dataset.gridCr = 復元値;
    else 入力.removeAttribute('data-grid-cr');
}

function 行クリップボードを初期化(根, 行貼付先, セル編集, 編集セルか) {
    const 終了 = new AbortController();
    const 設定 = { signal: 終了.signal };
    const 選択子 = '[data-grid-row-select]';
    const 行形式 = 'application/x-seamless-grid-rows';
    const 選択済み = () => 根.querySelectorAll('[data-grid-row-select][aria-pressed="true"]');
    let 基準 = null;
    let 押下 = null, スクロール予約 = 0;
    const 操作対象 = 'button:not([data-grid-row-select]),a,.セル競合,[data-grid-accessory]';
    const 行ボタン = 要素 => {
        const 行 = 要素?.closest('tr');
        return 行?.closest('table') === 根 ? 行.querySelector(選択子) : null;
    };
    const 選択を設定 = (ボタン, 選択か) => {
        if (ボタン.getAttribute('aria-pressed') === String(選択か)) return;
        ボタン.setAttribute('aria-pressed', String(選択か));
        ボタン.closest('tr').setAttribute('aria-selected', String(選択か));
    };
    const 行番号 = ボタン => ボタン.closest('tr').rowIndex;
    const 行範囲を設定 = (開始, 末尾, 前 = 開始, 維持) => {
        // 始点を越えて折り返したときも前回の終点との間だけを更新する。
        const 上端 = Math.min(開始, 末尾), 下端 = Math.max(開始, 末尾);
        for (let 番号 = Math.min(前, 末尾); 番号 <= Math.max(前, 末尾); 番号++) {
            const ボタン = 根.rows[番号].querySelector(選択子);
            if (ボタン && !維持?.has(ボタン)) 選択を設定(ボタン, 番号 >= 上端 && 番号 <= 下端);
        }
    };
    const 行を選ぶ = (ボタン, 範囲か, 追加か) => {
        if (!追加か) for (const 項目 of 選択済み()) 選択を設定(項目, false);
        if (範囲か && 根.contains(基準)) {
            行範囲を設定(行番号(基準), 行番号(ボタン));
        } else {
            選択を設定(ボタン, !追加か || ボタン.getAttribute('aria-pressed') !== 'true');
            基準 = ボタン;
        }
    };
    const スクロール先 = () => {
        for (let 要素 = 根.parentElement; 要素; 要素 = 要素.parentElement) {
            if (/auto|scroll/.test(getComputedStyle(要素).overflowY) && 要素.scrollHeight > 要素.clientHeight) return 要素;
        }
        return document.scrollingElement;
    };
    const 表示端 = 要素 => {
        if (要素 === document.scrollingElement) return {上:0, 下:innerHeight};
        const 枠 = 要素.getBoundingClientRect();
        const 上端 = 枠.top + 要素.clientTop;
        return {上:Math.max(0, 上端), 下:Math.min(innerHeight, 上端 + 要素.clientHeight)};
    };
    const 範囲を表示 = () => {
        if (!根.contains(押下.ボタン)) { 押下 = null; return; }
        const {上, 下} = 表示端(押下.スクロール先);
        const 見出し下 = 根.tHead?.rows[0]?.cells[0]?.getBoundingClientRect().bottom ?? 上;
        const y = Math.min(下 - 1, Math.max(上, 見出し下, 押下.現在Y));
        // 表の外や行間でも、表示中の行の位置でドラッグの終点を決める。
        let 左 = 根.tHead?.rows.length ?? 0, 右 = 根.rows.length - 1;
        while (左 < 右) {
            const 中 = (左 + 右) >>> 1;
            if (根.rows[中].getBoundingClientRect().bottom <= y) 左 = 中 + 1;
            else 右 = 中;
        }
        if (押下.末尾 === 左) return;
        if (押下.末尾 === undefined) {
            for (const 項目 of 選択済み()) if (!押下.元の選択?.has(項目)) 選択を設定(項目, false);
        }
        行範囲を設定(行番号(押下.ボタン), 左, 押下.末尾, 押下.元の選択);
        押下.末尾 = 左;
    };
    const 自動スクロール = () => {
        スクロール予約 = 0;
        if (!押下?.ドラッグか) return;
        const 要素 = 押下.スクロール先;
        const {上, 下} = 表示端(要素);
        const 距離 = 押下.現在Y < 上 + 24 ? 押下.現在Y - 上 - 24
            : 押下.現在Y > 下 - 24 ? 押下.現在Y - 下 + 24 : 0;
        if (!距離) return;
        const 前 = 要素.scrollTop;
        要素.scrollTop += Math.max(-20, Math.min(20, 距離));
        if (要素.scrollTop === 前) return;
        範囲を表示();
        if (押下) スクロール予約 = requestAnimationFrame(自動スクロール);
    };
    根.addEventListener('pointerdown', 引数 => {
        if (!引数.isPrimary || 引数.button !== 0 || 引数.target.closest(操作対象)) return;
        const ボタン = 行ボタン(引数.target);
        if (!ボタン) return;
        const セル = 引数.target.closest('td:not(.行操作列)');
        const Ctrl = 引数.ctrlKey || 引数.metaKey;
        if (セル && !Ctrl && !引数.shiftKey && 編集セルか(セル, 引数.target)) return;
        引数.preventDefault();
        押下 = { ID: 引数.pointerId, ボタン, セル, X: 引数.clientX, Y: 引数.clientY, Ctrl, Shift: 引数.shiftKey,
            選択済みか: ボタン.getAttribute('aria-pressed') === 'true' };
    }, 設定);
    document.addEventListener('pointermove', 引数 => {
        if (押下?.ID !== 引数.pointerId) return;
        if (!押下.ドラッグか && Math.hypot(引数.clientX - 押下.X, 引数.clientY - 押下.Y) < 4) return;
        if (引数.pointerType === 'touch') { 押下 = null; return; }
        if (!押下.ドラッグか) {
            押下.ドラッグか = true;
            押下.スクロール先 = スクロール先();
            if (押下.Ctrl) 押下.元の選択 = new Set(選択済み());
            根.setPointerCapture(引数.pointerId);
            押下.ボタン.focus({ preventScroll: true });
        }
        押下.現在Y = 引数.clientY;
        範囲を表示();
        if (押下 && !スクロール予約) スクロール予約 = requestAnimationFrame(自動スクロール);
    }, 設定);
    document.addEventListener('pointerup', 引数 => {
        if (押下?.ID !== 引数.pointerId) return;
        const { ボタン, セル, Ctrl, Shift, 選択済みか, ドラッグか } = 押下;
        押下 = null;
        if (!根.contains(ボタン)) return;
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
            const 差 = 引数.key === 'ArrowUp' ? -1 : 1;
            let 次;
            for (let 番号 = 行番号(ボタン) + 差; 根.rows[番号] && !次; 番号 += 差) 次 = 根.rows[番号].querySelector(選択子);
            if (!次) return;
            引数.preventDefault();
            if (引数.shiftKey) {
                if (!根.contains(基準)) 基準 = ボタン;
                行を選ぶ(次, true, 追加か);
            } else if (!追加か) 行を選ぶ(次, false, false);
            次.focus();
        }
    }, 設定);
    根.addEventListener('copy', 引数 => {
        if (!引数.clipboardData || !引数.target.matches(選択子)) return;
        const 行一覧 = [];
        // TSV で区別できない空欄と受け渡し時に変換されるセル内改行だけを、出現順に記録する。
        let 行情報 = '';
        for (const ボタン of 選択済み()) {
            const セル一覧 = ボタン.closest('tr').cells;
            const 行 = [];
            for (let 番号 = 1; 番号 < セル一覧.length; 番号++) {
                const セル = セル一覧[番号];
                const 入力 = セル.querySelector('.セル入力');
                const 要素 = 入力 ?? セル.querySelector('.削除セル');
                const 値 = 入力 ? セル文字列(入力) : 要素.textContent;
                if (値 !== '' && !/[\t\r\n"]/.test(値)) { 行.push(値); continue; }
                if (値 === '') 行情報 += 要素.hasAttribute('data-grid-null') ? 'N' : 'S';
                for (let i = 0; i < 値.length; i++) {
                    if (値[i] === '\n') 行情報 += 'L';
                    else if (値[i] === '\r') {
                        if (値[i + 1] === '\n') { 行情報 += 'B'; i++; }
                        else 行情報 += 'R';
                    }
                }
                行.push('"' + 値.replaceAll('"', '""') + '"');
            }
            行一覧.push(行.join('\t'));
        }
        if (!行一覧.length) return;
        // 一列一行には区切りがなく、末尾の入力欄で普通の文字貼り付けと区別できない。
        引数.clipboardData.setData(行形式, 行情報 || '1');
        引数.clipboardData.setData('text/plain', 行一覧.join('\r\n'));
        引数.preventDefault();
    }, 設定);
    根.addEventListener('paste', 引数 => {
        const 本文 = 引数.clipboardData?.getData('text/plain');
        if (!本文 || !根.querySelector('[data-grid-placeholder] .セル入力:not([readonly])')) return;
        const 行見出しか = 引数.target.matches('[data-grid-row-select]');
        const 新規セルか = 引数.target.matches('[data-grid-placeholder] .セル入力');
        const 行貼付か = 行見出しか || (新規セルか && (引数.clipboardData.types.includes(行形式) || /[\t\r\n]/.test(本文)));
        const 対象 = 引数.target;
        const 上限 = 本文容量上限(根.dataset.gridMaxBytes);
        let 行 = null, 超過 = null;
        if (行貼付か) {
            行 = 貼付行を読む(本文, 引数.clipboardData.getData(行形式), Number(根.dataset.gridMaxRows));
            if (行 === 行数超過) 超過 = 'rows';
            // 通常の入力は区切りと引用符を含めても上限に届かない。
            else if (行 && 本文.length * 8 + 8 > 上限 && 行容量超過か(行, 上限)) 超過 = 'bytes';
        } else {
            if (!対象.matches('textarea.セル入力:not([readonly])')) return;
            if (!入力上限超過か(対象, 本文, 上限)) return;
            超過 = 'bytes';
        }
        引数.preventDefault();
        void 行貼付先.invokeMethodAsync('PasteGridRows', 超過 ? null : 行, 超過).catch(console.error);
    }, 設定);
    return {
        abort() { 終了.abort(); },
        行更新() {
            if (!根.contains(基準)) 基準 = null;
            if (!押下?.ドラッグか) return;
            押下.末尾 = undefined;
            範囲を表示();
        }
    };
}

// ブラウザーの通常の input では NULL と空文字、CRLF と LF の区別が失われる。
globalThis.Blazor?.registerCustomEventType('gridrestore', {createEventArgs: 引数 => ({value: 引数.detail})});

export function 編集グリッドを初期化(根, データ入力か = false, 行貼付先 = null) {
    let 選択セル = null, 編集セル = null, 行位置 = 0, 列位置 = 0;
    const 開始値 = [];
    const 領域 = データ入力か ? 根.closest('.結果グリッド領域') : null;
    const 移動選択入力 = new WeakSet(), IME = IME入力を保護(根);
    const 文字編集入力 = new WeakSet();
    // 行の追加自体は継続する。応答を待つ間に次の操作が始まったら移動だけを取り消す。
    let 行移動待ち = null;
    const 行移動を取り消す = () => { 行移動待ち = null; };
    const 追加クリック = 引数 => {
        if (!引数.target.closest('[data-grid-add]:enabled') || !根.contains(document.activeElement)) return;
        const 追加前 = 根.querySelector('[data-grid-placeholder]')?.previousElementSibling ?? null;
        行移動待ち = { 起点: document.activeElement, 追加前, 列: 0 };
    };
    let 操作中の要素 = null;
    const 本体行 = 番号 => {
        const 行 = 根.rows[番号];
        return 行?.parentElement.tagName === 'TBODY' ? 行 : null;
    };
    const 列番号 = セル => {
        let 番号 = 0;
        for (const 列 of セル.parentElement.cells) {
            if (列 === セル) break;
            if (!列.classList.contains('行操作列')) 番号++;
        }
        return 番号;
    };
    const データセル = (行, 番号) => {
        if (!行) return null;
        for (const セル of 行.cells) {
            if (!セル.classList.contains('行操作列') && 番号-- === 0) return セル;
        }
        return null;
    };
    const 横のセル = (セル, 差, 折返し) => {
        let 行 = セル.parentElement, 番号 = セル.cellIndex + 差;
        while (行) {
            for (; 番号 >= 0 && 番号 < 行.cells.length; 番号 += 差) {
                const 次 = 行.cells[番号];
                if (!次.classList.contains('行操作列')) return 次;
            }
            行 = 折返し && 本体行(行.rowIndex + 差);
            if (行) 番号 = 差 > 0 ? 0 : 行.cells.length - 1;
        }
        return null;
    };
    const 入力対象 = 'input:not([type="hidden"]):not([data-grid-accessory]):not(:disabled),select:not(:disabled),textarea:not(:disabled)';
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
        編集セル = null; 開始値.length = 0;
    };
    const 選択 = セル => {
        if (選択セル !== セル) {
            編集終了();
            選択セル?.setAttribute('aria-selected', 'false');
            if (選択セル) 選択セル.tabIndex = -1;
        }
        選択セル = セル;
        セル.tabIndex = 0; セル.setAttribute('aria-selected', 'true');
        行位置 = セル.parentElement.rowIndex - (根.tHead?.rows.length ?? 0);
        列位置 = 列番号(セル);
    };
    const 移動 = セル => {
        if (!セル) return;
        if (選択セル === セル) 編集終了();
        else 選択(セル);
        const 入力 = セル.querySelector(入力対象);
        if (文字入力か(入力)) {
            文字編集入力.delete(入力);
            入力.focus();
            if (編集セル !== セル) 編集開始(セル, false);
            入力.select(); 移動選択入力.add(入力);
        } else セル.focus();
        セル.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    };
    const 編集開始 = (セル, フォーカスか, 全選択か = true) => {
        const 入力 = セル.querySelectorAll(入力対象);
        if (!入力.length) return;
        if (選択セル !== セル) 選択(セル);
        if (編集セル !== セル) {
            let 対象 = 入力;
            for (const 項目 of 入力) {
                if (項目.type !== 'radio' || !項目.name) continue;
                if (対象 === 入力) 対象 = new Set(入力);
                for (const 同組 of 根.querySelectorAll('input[type="radio"]')) {
                    if (同組.name === 項目.name && 同組.form === 項目.form) 対象.add(同組);
                }
            }
            for (const 項目 of 対象) {
                開始値.push({ 要素: 項目, 値: 項目.value, 選択中か: 項目.checked, 変更か: false,
                    元の値: 項目.matches('textarea.セル入力') ? (項目.hasAttribute('data-grid-null') ? null : セル文字列(項目)) : undefined });
            }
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
        if (選択セル !== セル) 選択(セル);
        操作中の要素 = 引数.target;
        if (引数.target.matches('input,select,textarea')) 編集開始(セル, false);
        else if (引数.target === セル) {
            編集終了();
            if (データ入力か && セル.querySelector('.セル入力:not([readonly])')) 編集開始(セル, true);
        }
    };
    const ポインター = 引数 => {
        行移動を取り消す();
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
        行移動を取り消す();
        移動選択入力.delete(引数.target);
        文字編集入力.delete(引数.target);
        queueMicrotask(() => {
            if (操作中の要素 === 引数.target && 根.contains(引数.target) && document.activeElement !== 引数.target) 操作中の要素 = null;
            if (編集セル && !編集セル.contains(document.activeElement)) 編集終了();
            if (選択セル?.isConnected && !根.contains(document.activeElement)) 選択セル.tabIndex = 0;
        });
    };
    // 最初の入力がサーバーで行に反映される前に移動キーを押したときは、追加の描画を待つ。
    const 次の新規行へ = (セル, 列) => {
        const 行 = セル.parentElement;
        if (!データ入力か || !行.hasAttribute('data-grid-placeholder')) return false;
        const 起点 = document.activeElement;
        if (!セル.contains(起点)) return false;
        if (!起点.matches('.セル入力') || !起点.value.length) {
            if (![...行.querySelectorAll('.セル入力')].some(入力 => 入力.value.length)) return false;
        }
        行移動待ち = { 起点, 入力行: 行, 列 };
        return true;
    };
    const キー = (引数, 型移動か = false) => {
        if (行移動待ち && !引数.repeat && !['Control','Shift','Alt','Meta'].includes(引数.key)) 行移動を取り消す();
        if (IME.変換中か(引数) || 引数.defaultPrevented
            || 引数.target.closest('[data-grid-accessory],[role="listbox"],[role="menu"]') || (!型移動か && 引数.target.matches('[role="combobox"][aria-expanded="true"]') &&
                (引数.key !== 'Tab' || !引数.target.closest('.型入力') || 確定する型候補一覧(引数)))) return;
        const セル = 対象セル(引数.target);
        if (データ入力か && !引数.target.closest('button')) {
            let 操作ボタン = null;
            if ((引数.ctrlKey || 引数.metaKey) && !引数.altKey && 引数.key.toLowerCase() === 's') {
                引数.preventDefault();
                操作ボタン = 領域?.querySelector('[data-grid-save]:enabled') ?? 領域?.closest('main')?.querySelector('[data-grid-batch-save]:enabled');
            } else if (!引数.altKey && 引数.key === 'Enter' && (引数.ctrlKey || 引数.metaKey || 引数.target === 根 && !本体行(根.tHead?.rows.length ?? 0))) {
                if (引数.repeat) { 引数.preventDefault(); return; }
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
            引数.preventDefault(); 引数.stopPropagation();
            for (const 記録 of 開始値) {
                if (記録.元の値 !== undefined) {
                    if (記録.要素.value !== 記録.値 || 記録.変更か) {
                        記録.要素.value = 記録.値;
                        セルの元表現を同期(記録.要素, 記録.元の値);
                        記録.変更か = false;
                        記録.要素.dispatchEvent(new CustomEvent('gridrestore', {bubbles:true, detail:記録.元の値}));
                    }
                    continue;
                }
                if (記録.要素.value === 記録.値 && (!('checked' in 記録.要素) || 記録.要素.checked === 記録.選択中か)) continue;
                記録.要素.value = 記録.値;
                if ('checked' in 記録.要素) 記録.要素.checked = 記録.選択中か;
                記録.要素.dispatchEvent(new Event('input', { bubbles: true }));
                記録.要素.dispatchEvent(new Event('change', { bubbles: true }));
            }
            // 取消直後の再編集でも、サーバーの描画待ちの属性から開始値を取り直さない。
            編集開始(セル, true); return;
        }
        if (引数.key === 'Enter' || 引数.key === 'F2') {
            引数.preventDefault(); 引数.stopPropagation();
            if (データ入力か && 引数.key === 'Enter') {
                const 次行 = 本体行(セル.parentElement.rowIndex + (引数.shiftKey ? -1 : 1));
                const 列 = 列番号(セル);
                if (!引数.shiftKey && !次行 && 次の新規行へ(セル, 列)) return;
                移動(データセル(次行, 列) ?? セル);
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
            const 次 = 横のセル(セル, 引数.shiftKey ? -1 : 1, true);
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
        let 次;
        if (引数.key === 'ArrowLeft' || 引数.key === 'ArrowRight') {
            次 = 横のセル(セル, 引数.key === 'ArrowLeft' ? -1 : 1, false);
        } else if (引数.key === 'ArrowUp' || 引数.key === 'ArrowDown') {
            const 差 = 引数.key === 'ArrowUp' ? -1 : 1;
            const 次行 = 本体行(セル.parentElement.rowIndex + 差);
            const 列 = 列番号(セル);
            次 = データセル(次行, 列);
            if (!次行 && 差 > 0) 次の新規行へ(セル, 列);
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
    const 行を設定 = 行 => {
        行.setAttribute('role', 'row');
        for (const セル of 行.cells) {
            if (行.parentElement === 根.tHead) {
                セル.setAttribute('role', 'columnheader');
                continue;
            }
            セル.setAttribute('role', セル.classList.contains('行操作列') ? 'rowheader' : 'gridcell');
            セル.tabIndex = -1;
            for (const 入力 of セル.querySelectorAll('input,select,textarea,button,[tabindex]')) {
                if (!データ入力か || !入力.closest('.セル競合,[data-grid-row-select]')) 入力.tabIndex = -1;
            }
        }
    };
    const 更新 = 対象行 => {
        for (const 行 of 対象行) 行を設定(行);
        const 見出し数 = 根.tHead?.rows.length ?? 0;
        const 最終行 = 根.rows.length - (根.tFoot?.rows.length ?? 0) - 1;
        根.setAttribute('aria-rowcount', String(最終行 + 1));
        根.setAttribute('aria-colcount', String(根.tHead?.rows[0]?.cells.length ?? 0));
        // 初期の Tab 停止位置は、利用者が実際に操作したセルとは限らない。
        const 復帰 = 操作中の要素 && !根.contains(操作中の要素);
        if (復帰) 操作中の要素 = null;
        if (根.contains(選択セル)) 選択(選択セル);
        else {
            const 行 = 本体行(Math.min(見出し数 + 行位置, 最終行));
            const 列 = 行 && [...行.cells].filter(セル => !セル.classList.contains('行操作列'));
            const 次 = 列?.[Math.min(列位置, 列.length - 1)];
            選択セル = null; 編集終了();
            if (次) 選択(次);
        }
        根.tabIndex = 選択セル ? -1 : 0;
        if (復帰 && document.activeElement === document.body && 選択セル) 移動(選択セル);
        if (!行移動待ち) return;
        const { 起点, 入力行, 追加前, 列 } = 行移動待ち;
        if (document.activeElement !== 起点 || !根.contains(起点)) {
            行移動を取り消す();
            return;
        }
        let 移動先;
        if (入力行) {
            移動先 = 入力行.nextElementSibling;
            if (!移動先?.hasAttribute('data-grid-placeholder')) return;
        } else {
            const 最後 = 本体行(最終行);
            移動先 = 最後?.hasAttribute('data-grid-placeholder') ? 本体行(最終行 - 1) : 最後;
            if (!移動先?.hasAttribute('data-grid-new') || 移動先 === 追加前) return;
        }
        行移動を取り消す();
        移動(データセル(移動先, 列));
    };
    const 監視 = new MutationObserver(変更 => {
        const 対象行 = new Set();
        let 行数変更か = false;
        for (const {target, addedNodes} of 変更) {
            if (target === 根) { 更新(根.rows); 行操作?.行更新(); return; }
            if (target.closest('table') !== 根) continue;
            if (target.matches('tbody,thead')) {
                行数変更か = true;
                for (const 行 of addedNodes) if (行.parentElement === target && 行.tagName === 'TR') 対象行.add(行);
            } else {
                const 行 = target.closest('tr');
                if (行) 対象行.add(行);
            }
        }
        if (行数変更か || 対象行.size) 更新(対象行);
        if (行数変更か) 行操作?.行更新();
    });
    監視.observe(根, { childList: true, subtree: true });
    const 入力変更 = 引数 => {
        行移動を取り消す();
        const 入力 = 引数.target;
        移動選択入力.delete(入力);
        if (入力.matches('textarea.セル入力')) {
            セルの元表現を同期(入力);
            for (const 記録 of 開始値) if (記録.要素 === 入力) 記録.変更か = true;
        }
    };
    const 行操作 = 行貼付先 ? 行クリップボードを初期化(根, 行貼付先, セル => {
        if (!セル.querySelector('.セル入力:not([readonly]):not(:disabled)')) return false;
        編集開始(セル, true);
        return true;
    }, (セル, 要素) => 編集セル === セル && 要素 === document.activeElement) : null;
    根.addEventListener('focusin', フォーカス); 根.addEventListener('focusout', 離脱); 根.addEventListener('pointerdown', ポインター); 根.addEventListener('keydown', キー);
    根.addEventListener('keydown', 型セル移動, true);
    根.addEventListener('input', 入力変更);
    根.addEventListener('compositionstart', 行移動を取り消す);
    領域?.addEventListener('click', 追加クリック);
    更新(根.rows);
    return { dispose() {
        行移動を取り消す();
        行操作?.abort(); 監視.disconnect(); IME.dispose();
        領域?.removeEventListener('click', 追加クリック);
        根.removeEventListener('focusin', フォーカス);
        根.removeEventListener('focusout', 離脱);
        根.removeEventListener('pointerdown', ポインター);
        根.removeEventListener('keydown', キー);
        根.removeEventListener('keydown', 型セル移動, true);
        根.removeEventListener('input', 入力変更);
        根.removeEventListener('compositionstart', 行移動を取り消す);
    } };
}

function ツリーを初期化(根, IME) {
    const 追加行選択子 = '.ツリー新規行,.ツリー追加行 input.ツリー追加入力';
    const 行選択子 = '.対象行,.ツリー列行,' + 追加行選択子;
    const 編集入力選択子 = 'input.ツリー追加入力,input.ツリー名前入力,input.DB名前入力,input[data-column-name-input]';
    const 所属選択子 = '.ツリー列一覧,.オブジェクト子一覧,.DB一覧';
    const 行か = 要素 => 要素 && (要素.closest('.DB一覧') || 要素.matches('.対象行[data-対象-id="databases"]'));
    const 可視行か = 要素 => 行か(要素) && 要素.tabIndex >= 0 && !要素.matches(':disabled') &&
        !要素.closest('[hidden],[inert]') && 要素.checkVisibility({ visibilityProperty: true });
    const 隣の行 = (行, 方向) => {
        const 範囲 = 行.closest('.ナビゲーション') ?? 根;
        const 探索 = document.createTreeWalker(範囲, NodeFilter.SHOW_ELEMENT, 要素 => {
            if (要素.hidden || 要素.inert) return NodeFilter.FILTER_REJECT;
            return 要素.matches(行選択子) && 可視行か(要素) ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP;
        });
        探索.currentNode = 行;
        return 方向 === 'ArrowUp' ? 探索.previousNode() : 探索.nextNode();
    };
    const 親行 = 行 => {
        const 子一覧 = 行.closest('[data-tree-children]');
        if (子一覧) return 子一覧.previousElementSibling;
        if (行.closest('.DB一覧')) return 根.querySelector('[data-対象-id="databases"]');
        return null;
    };
    const フォーカス = 行 => { if (行) { 行.focus({ preventScroll: true }); 行.scrollIntoView({ block: 'nearest' }); } };
    let 確定待ち = null;
    const 確定先 = (所属, 名前) => {
        for (const 行 of 所属.querySelectorAll('.対象行[tabindex],.ツリー列行[tabindex]')) {
            if (行.closest(所属選択子) !== 所属) continue;
            const 行名 = 行.matches('.ツリー列行') ? 行.getAttribute('aria-label') : 行.querySelector(':scope > .対象内容 .対象名')?.textContent.trim();
            if (行名 === 名前 && 可視行か(行)) return 行;
        }
    };
    const 確定後に移動 = () => {
        if (!確定待ち || 確定待ち.入力.isConnected) return;
        const { 所属, 名前, 起点 } = 確定待ち;
        確定待ち = null;
        if (document.activeElement !== document.body) return;
        const 行 = 確定先(所属, 名前);
        if (行 && (行 !== 起点 || !行.querySelector(編集入力選択子))) フォーカス(行);
    };
    const 列フォーカス = 列編集フォーカスを初期化(根, IME, 確定後に移動);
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
        if (引数.key === 'ArrowDown' || 引数.key === 'ArrowUp') { フォーカス(隣の行(行, 引数.key)); return; }
        const 開閉 = 行.querySelector(':scope > .対象内容 > .枝の開閉');
        if (引数.key === 'ArrowRight') {
            if (開閉?.getAttribute('aria-expanded') === 'false') 開閉.click();
            else { const 子 = 隣の行(行, 引数.key); if (子 && 親行(子) === 行) フォーカス(子); }
        } else if (開閉?.getAttribute('aria-expanded') === 'true') 開閉.click();
        else フォーカス(親行(行));
    };
    根.addEventListener('keydown', キー, true);
    document.addEventListener('focusin', 移動時, true);
    document.addEventListener('pointerdown', 移動時, true);
    return { dispose() {
        列フォーカス.dispose();
        確定待ち = null;
        根.removeEventListener('keydown', キー, true);
        document.removeEventListener('focusin', 移動時, true);
        document.removeEventListener('pointerdown', 移動時, true);
    } };
}

function 列編集フォーカスを初期化(根, IME, 確定後に移動) {
    const 木 = 根.querySelector('.DB一覧');
    if (!木) return { dispose() {} };
    const 編集一覧 = new Map();
    const 初回選択済み = new WeakSet();
    let 最後のフォーカス = document.activeElement;
    const 編集前の一覧 = 要素 => 要素?.closest('.ツリー新規行,.ツリー列行')?.closest('.ツリー列一覧');
    let 最後の列一覧 = 編集前の一覧(最後のフォーカス);
    const フォーカス変更 = 引数 => {
        const 入力 = 引数.target;
        最後のフォーカス = 入力;
        最後の列一覧 = 編集前の一覧(最後のフォーカス);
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
    const 編集を登録 = フォーム => {
        if (編集一覧.has(フォーム)) return;
        const 列一覧 = フォーム.closest('.ツリー列一覧');
        if (!列一覧) return;
        const 行 = 列一覧.closest('[data-tree-children]')?.previousElementSibling;
        let 元の要素 = document.activeElement;
        if (元の要素 === document.body) 元の要素 = 最後のフォーカス;
        let 起点 = 行;
        if (列一覧.contains(元の要素) && 元の要素.matches('.ツリー列行')) 起点 = 元の要素;
        編集一覧.set(フォーム, { 起点, 行, 列一覧 });
        const 入力 = フォーム.querySelector(フォーム.dataset.editorInitialFocus === 'type' ? '[role=combobox]' : '[data-column-name-input]');
        // 既存列も新規行も編集欄に置き換わると、元の要素から所属を取得できない。
        const 行を置換したか = document.activeElement === document.body && 最後の列一覧 === 列一覧;
        if (入力 && document.activeElement !== 入力 && !入力.matches(':disabled') && !フォーム.closest('[hidden],[inert]') &&
            (行を置換したか || 編集元か(元の要素, 列一覧, 行))) {
            入力.focus({ preventScroll: true });
        }
    };
    const 追加を確認 = 範囲 => {
        if (範囲.matches('[data-column-editor]')) 編集を登録(範囲);
        if (範囲.childElementCount) 範囲.querySelectorAll('[data-column-editor]').forEach(編集を登録);
    };
    const 更新 = 変更一覧 => {
        // 名前の確定で新しい行が選べた場合は、取消時の復帰先へ戻さない。
        確定後に移動();
        for (const [フォーム, 状態] of 編集一覧) {
            if (木.contains(フォーム)) continue;
            if (フォーム.contains(document.activeElement) || document.activeElement === document.body && フォーム.contains(最後のフォーカス)) {
                // Blazor は編集を終えた列を作り直す。入力途中の名前で別の行へ移動しない。
                const 名前 = フォーム.dataset.columnEditor;
                const 元の列 = 名前 && 状態.列一覧.querySelector(`.ツリー列行[aria-label="${CSS.escape(名前)}"]`);
                for (const 起点 of [元の列, 状態.起点, 状態.行]) {
                    if (起点?.isConnected && !起点.disabled && !起点.closest('[hidden],[inert]')) { 起点.focus({ preventScroll: true }); break; }
                }
            }
            編集一覧.delete(フォーム);
        }
        for (const 変更 of 変更一覧) {
            for (const 要素 of 変更.addedNodes) {
                if (要素.nodeType === Node.ELEMENT_NODE && 木.contains(要素)) 追加を確認(要素);
            }
        }
    };
    const フォーム選択子 = '[data-tree-inline-editor],[data-column-editor],[data-relation-column-editor],[data-edit-focus-lock]';
    const 有効なフォームか = フォーム => フォーム?.isConnected && 根.contains(フォーム) && !フォーム.closest('[hidden],[inert]');
    const 入力要素 = 'input,textarea,select,[contenteditable="true"],button,details>summary';
    const 移動できるか = 要素 => 要素.tabIndex >= 0 && !要素.matches(':disabled') &&
        !要素.closest('[hidden],[inert]') && 要素.checkVisibility({ visibilityProperty: true });
    let 保持フォーム = null, 保持要素 = null;
    const フォーム内か = 要素 => 保持フォーム?.contains(要素) ||
        (要素?.closest?.('dialog[open]') && 根.contains(要素.closest('dialog[open]')));
    const 保持を確認 = () => {
        if (有効なフォームか(保持フォーム)) return true;
        保持フォーム = 保持要素 = null;
        return false;
    };
    const 移動先を探す = (起点, 逆順) => {
        const 候補 = 保持フォーム.querySelectorAll(入力要素);
        const 方向 = 逆順 ? -1 : 1;
        let 位置 = 起点 ? Array.prototype.indexOf.call(候補, 起点) : -1;
        if (位置 < 0 && 逆順) 位置 = 0;
        for (let 残り = 候補.length; 残り > 0; 残り--) {
            位置 = (位置 + 方向 + 候補.length) % 候補.length;
            if (移動できるか(候補[位置])) return 候補[位置];
        }
    };
    const 戻す = () => {
        if (!保持を確認() || フォーム内か(document.activeElement)) return;
        const 戻り先 = 保持フォーム.contains(保持要素) && 移動できるか(保持要素) ? 保持要素 :
            移動先を探す(null, false);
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
        if (有効なフォームか(フォーム)) {
            保持フォーム = フォーム;
            保持要素 = 要素;
        }
    };
    const フォーカス離脱 = () => { if (保持フォーム) queueMicrotask(戻す); };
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
            if (引数.target.matches('[role=combobox][aria-expanded=true]') && 確定する型候補一覧(引数)) return;
            const 移動先 = 移動先を探す(引数.target, 引数.shiftKey);
            if (!移動先) return;
            引数.preventDefault();
            移動先.focus({ preventScroll: true });
            return;
        }
        const 取消か = 引数.key === 'Escape';
        // 型候補の Escape は同じ document 上のメニューが受け取る。編集行には渡さない。
        if (取消か && 引数.target.closest('.型入力[data-候補表示="true"]')) {
            引数.stopPropagation();
            return;
        }
        if (!取消か && (!保持フォーム.matches('[data-edit-focus-lock]') ||
            !引数.target.matches('input:not([type=checkbox]):not([aria-expanded=true]),select'))) return;
        const 操作 = 保持フォーム.querySelector(取消か ? '[data-edit-cancel]' : '[data-edit-apply]');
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
    追加を確認(木);
    return { dispose() {
        監視.disconnect();
        document.removeEventListener('focusin', 保持先を更新, true);
        document.removeEventListener('focusout', フォーカス離脱, true);
        document.removeEventListener('focusin', フォーカス変更, true);
        document.removeEventListener('pointerdown', 編集外の操作, true);
        document.removeEventListener('click', 編集外の操作, true);
        document.removeEventListener('contextmenu', 編集外の操作, true);
        document.removeEventListener('keydown', 編集中のキー, true);
        保持フォーム = 保持要素 = 最後のフォーカス = 最後の列一覧 = null;
        編集一覧.clear();
    } };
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
    const 寿命 = new AbortController();
    const { signal } = 寿命;
    let 移動 = null, 幽霊 = null, 指示 = null, クリック抑止か = false;
    const 掃除 = () => {
        移動?.行.classList.remove('DB表示移動元');
        幽霊?.remove(); 指示?.remove(); 幽霊 = 指示 = null; 移動 = null;
        根.classList.remove('DB表示移動中', 'DB表示移動禁止');
    };
    const 取消 = () => { if (移動?.開始済みか) クリック抑止か = true; 掃除(); };
    const 押下 = 引数 => {
        if (移動) return;
        クリック抑止か = false;
        const ハンドル = 引数.target.closest('[data-db-order-handle]');
        const 行 = ハンドル?.closest('[data-db-order-row]');
        if (!行 || 引数.button !== 0 || 引数.pointerType === 'touch' || 根.closest('[inert]') || IME.変換中か(引数) || 行.dataset.dbOrderEnabled !== 'true') return;
        移動 = { ID: 行.dataset.dbOrderRow, 行, X: 引数.clientX, Y: 引数.clientY, ポインター: 引数.pointerId, 開始済みか: false, 対象: null };
    };
    const 位置変更 = 引数 => {
        if (!移動 || 引数.pointerId !== 移動.ポインター) return;
        if (!根.contains(移動.行) || 移動.行.dataset.dbOrderRow !== 移動.ID || 移動.行.dataset.dbOrderEnabled !== 'true' || 移動.行.closest('[inert]')) { 取消(); return; }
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
            const 変更済み = await 参照.invokeMethodAsync('DB表示順ドロップAsync', 現在.ID, 現在.対象, 現在.前か);
            if (変更済み && !signal.aborted) 根.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'confirm' }));
        }
    };
    const クリック = 引数 => { if (クリック抑止か && 引数.detail !== 0) { 引数.preventDefault(); 引数.stopPropagation(); クリック抑止か = false; } };
    const 中断 = 引数 => { if (移動?.ポインター === 引数.pointerId) 取消(); };
    const キー = 引数 => { if (引数.key === 'Escape' && 移動 && !IME.変換中か(引数)) { 引数.preventDefault(); 引数.stopPropagation(); 取消(); } };
    根.addEventListener('pointerdown', 押下, { signal });
    根.addEventListener('click', クリック, { capture: true, signal });
    根.addEventListener('keydown', キー, { capture: true, signal });
    document.addEventListener('pointermove', 位置変更, { passive: false, signal });
    document.addEventListener('pointerup', 解放, { signal });
    document.addEventListener('pointercancel', 中断, { signal });
    window.addEventListener('blur', 取消, { signal });
    return { dispose() { 寿命.abort(); 掃除(); } };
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

export function 処理通知を初期化(根) {
    const 通知 = 根.querySelector('.作業領域 > .処理通知');
    if (!通知) return { dispose() {} };
    const ペイン = 通知.parentElement;
    return 処理通知を浮かせる(通知, ペイン, ペイン.querySelector(':scope > .上部バー'));
}

function 処理通知を浮かせる(通知, ペイン, 上部) {
    const 文書 = 通知.ownerDocument;
    const 窓 = 文書.defaultView;
    const 終了 = new AbortController();
    const 設定 = { capture: true, passive: true, signal: 終了.signal };
    const 余白 = 12;
    const 動きを減らす = 窓.matchMedia('(prefers-reduced-motion: reduce)');
    let 位置, 接触, 前回時刻, 予約 = 0;
    const マウス = { x: 0, y: 0 };
    let ポインター;
    const 閉じられる通知あり = () => 通知.querySelector(':scope > [data-clock-dismissible]:not([hidden])') !== null;
    let 固定 = 閉じられる通知あり(), 配置領域あり = false;
    const 寸法 = (名前, 値) => {
        const px = `${値}px`;
        if (通知.style.getPropertyValue(名前) === px) return false;
        通知.style.setProperty(名前, px);
        return true;
    };
    const 表示 = (表示位置, 見える) => {
        const 可視変更 = 通知.hasAttribute('data-通知配置済み') !== 見える;
        const 左変更 = 表示位置 && 寸法('--通知左', 表示位置.x);
        const 上変更 = 表示位置 && 寸法('--通知上', 表示位置.y);
        通知.toggleAttribute('data-通知配置済み', 見える);
        if (可視変更 || 左変更 || 上変更) 通知.dispatchEvent(new Event('manager-notice-position', { bubbles: true }));
    };
    const 配置 = 時刻 => {
        const ペイン枠 = ペイン.getBoundingClientRect();
        const 左 = Math.ceil(Math.max(0, ペイン枠.left) + 余白);
        const 右 = Math.floor(Math.min(文書.documentElement.clientWidth, ペイン枠.left + ペイン.clientWidth) - 余白);
        const 上 = Math.ceil(Math.max(0, ペイン枠.top, 上部?.getBoundingClientRect().bottom ?? 0) + 余白);
        const 下 = Math.floor(Math.min(文書.documentElement.clientHeight, ペイン枠.bottom) - 余白);
        寸法('--通知最大幅', Math.max(0, 右 - 左));
        寸法('--通知最大高', Math.max(0, 下 - 上));
        const { width: 幅, height: 高さ } = 通知.getBoundingClientRect();
        const 枠 = { left: 左, right: 右 - 幅, top: 上, bottom: 下 - 高さ };
        配置領域あり = 幅 > 0 && 高さ > 0 && 枠.left <= 枠.right && 枠.top <= 枠.bottom;
        if (!配置領域あり) {
            位置 = 接触 = 前回時刻 = undefined;
            表示(null, false);
            return;
        }
        const { 次, 接触: 次の接触, 急避難, 経由 } = 通知の回避位置(位置, 接触, 固定 ? null : ポインター, 枠, 幅, 高さ, 動きを減らす.matches);
        接触 = 次の接触;
        if (!次) {
            前回時刻 = undefined;
            表示(null, false);
            return;
        }
        const 枠から出た = 位置 && (位置.x < 枠.left || 位置.x > 枠.right || 位置.y < 枠.top || 位置.y > 枠.bottom);
        if (!位置 || 動きを減らす.matches || 急避難 || 枠から出た) {
            位置 = 次;
            前回時刻 = undefined;
            const 隠して退避 = !動きを減らす.matches && (急避難 || 枠から出た);
            表示(位置, !隠して退避);
            if (隠して退避) 更新();
            return;
        }
        const 差x = 次.x - 位置.x, 差y = 次.y - 位置.y;
        if (Math.hypot(差x, 差y) <= 0.2) {
            位置 = 次;
            前回時刻 = undefined;
            表示(位置, true);
            if (経由) 更新();
            return;
        }
        if (時刻 !== undefined) {
            const 経過 = Math.min(32, 時刻 - (前回時刻 ?? 時刻 - 16));
            const 進み = 1 - Math.exp(-経過 / 27);
            位置 = { x: 位置.x + 差x * 進み, y: 位置.y + 差y * 進み };
            前回時刻 = 時刻;
        }
        表示(位置, true);
        更新();
    };
    const 更新 = () => {
        if (予約) return;
        予約 = 窓.requestAnimationFrame(時刻 => { 予約 = 0; 配置(時刻); });
    };
    const 追跡 = イベント => {
        if (イベント.pointerType !== 'mouse') return;
        マウス.x = イベント.clientX;
        マウス.y = イベント.clientY;
        ポインター = マウス;
        if (!固定 && 配置領域あり) 配置();
    };
    const 離脱 = () => { ポインター = 接触 = undefined; 更新(); };
    文書.addEventListener('pointermove', 追跡, 設定);
    文書.addEventListener('pointerdown', 追跡, 設定);
    文書.addEventListener('pointerout', イベント => {
        if (イベント.pointerType === 'mouse' && !イベント.relatedTarget) 離脱();
    }, 設定);
    文書.addEventListener('scroll', 更新, 設定);
    窓.addEventListener('resize', 更新, 設定);
    動きを減らす.addEventListener('change', 更新, 設定);
    const 箱監視 = new ResizeObserver(更新);
    箱監視.observe(通知);
    箱監視.observe(ペイン);
    if (上部) 箱監視.observe(上部);
    const 表示監視 = new MutationObserver(() => {
        固定 = 閉じられる通知あり();
        更新();
    });
    表示監視.observe(通知, { subtree: true, childList: true, attributes: true, attributeFilter: ['hidden', 'data-clock-dismissible'] });
    配置();
    return { dispose() {
        終了.abort();
        箱監視.disconnect();
        表示監視.disconnect();
        窓.cancelAnimationFrame(予約);
        通知.removeAttribute('data-通知配置済み');
    } };
}

const コード本文の同期 = new WeakMap();
// 初回描画を待つ間に入力または移動が始まった欄だけ、変換状態と操作を追跡する。
const 初期化前の入力 = new WeakMap();
function 初期化を待つ(入力, 元の本文) {
    const 既存 = 初期化前の入力.get(入力);
    if (既存) return 既存;
    if (!入力.closest('.色付きコード[data-待機中="true"]')) return;
    const 待ち = {元の本文};
    待ち.監視 = 入力の変換を監視(入力, () => 待ち.開始?.(), () => 待ち.終了?.());
    初期化前の入力.set(入力, 待ち);
    return 待ち;
}
function 入力を先に受け取る({target: 入力, type}) {
    if (入力.tagName !== 'TEXTAREA' || コード本文の同期.has(入力)) return;
    初期化を待つ(入力, type === 'compositionstart' ? 入力.value : undefined);
}
export function 初期化(根, 参照) {
    const IME = IME入力を保護(根);
    const ツリー = ツリーを初期化(根, IME);
    const DBドラッグ = DB表示順ドラッグを初期化(根, 参照, IME);
    const 移動案内 = 移動先を案内(根);
    const 操作待機 = 操作待機表示を初期化(根);
    const 通知配置 = 処理通知を初期化(根);
    const コード操作 = コード入力操作を初期化(根);
    for (const 種類 of ['compositionstart','input']) {
        根.addEventListener(種類, 入力を先に受け取る, {capture:true,signal:コード操作.signal});
    }
    const タブキー = 引数 => {
        if (引数.defaultPrevented || 引数.altKey || 引数.ctrlKey || 引数.metaKey || 引数.shiftKey || IME.変換中か(引数)) return;
        if (引数.key !== 'ArrowLeft' && 引数.key !== 'ArrowRight' && 引数.key !== 'Home' && 引数.key !== 'End') return;
        const タブ = 引数.target.closest('[role="tab"]');
        const 列 = タブ?.closest('[role="tablist"]');
        if (!列) return;
        const 候補 = Array.from(列.querySelectorAll('button[role="tab"]:not(:disabled)'));
        const 現在 = 候補.indexOf(タブ);
        if (現在 < 0 || !候補.length) return;
        let 次;
        switch (引数.key) {
            case 'Home': 次 = 0; break;
            case 'End': 次 = 候補.length - 1; break;
            case 'ArrowLeft': 次 = (現在 + 候補.length - 1) % 候補.length; break;
            default: 次 = (現在 + 1) % 候補.length;
        }
        引数.preventDefault();
        候補[次].focus();
        候補[次].click();
    };
    根.addEventListener('keydown', タブキー, {signal: コード操作.signal});
    const 同期中 = new WeakMap();
    let 同期後のボタン;
    const 実行操作 = async イベント => {
        const キーか = イベント.type === 'keydown';
        if (キーか && (イベント.key !== 'Enter' || !イベント.ctrlKey || イベント.altKey || イベント.shiftKey || イベント.metaKey)) return;
        const 対象 = イベント.target;
        const 押下 = キーか ? null : 対象.closest('[data-query-run],[data-query-sync],[data-source-sync]');
        if (!キーか && (!押下 || 押下 === 同期後のボタン)) return;
        const ソース操作 = 押下?.hasAttribute('data-source-sync');
        const 範囲 = 対象.closest(ソース操作 ? '.ソース領域' : '[data-query-run-scope]');
        if (!範囲) return;
        const 実行 = 押下 ?? 範囲.querySelector('[data-query-run]');
        if (!実行 || キーか && IME.変換中か(イベント)) return;
        if (!ソース操作 && 範囲.dataset.queryRunScope !== 'editor') {
            if (!キーか || 対象 !== 範囲 && 対象 !== 実行 && !対象.closest('.引数入力')) return;
            イベント.preventDefault();
            イベント.stopPropagation();
            if (!イベント.repeat && 実行.getClientRects().length) 実行.click();
            return;
        }
        const 入力欄 = ソース操作 ? '.プロジェクトコード枠 textarea' : ':scope > .コード操作枠 textarea';
        const 本文 = 範囲.querySelector(入力欄);
        // 初めて開くときや参照専用のソリューションには送信する本文がない。
        if (ソース操作 && (!本文 || 本文.readOnly)) return;
        if (キーか && 対象 !== 本文 && 対象 !== 実行) return;
        イベント.preventDefault();
        イベント.stopPropagation();
        if (!本文 || イベント.repeat || 本文.readOnly || !実行.getClientRects().length) return;
        let 同期 = コード本文の同期.get(本文);
        const 待ち = 同期 ? null : 初期化を待つ(本文, 本文.value);
        if (!同期 && (!待ち || 待ち.監視.変換中)) return;
        const 起点 = document.activeElement;
        const 前回 = 同期中.get(範囲);
        if (前回 && !前回.signal.aborted) return;
        const 要求 = new AbortController();
        同期中.set(範囲, 要求);
        const 値 = 本文.value;
        // 同じ欄や本文に戻っても、移動・再編集より前の要求は復活させない。
        const 取消 = () => 要求.abort();
        const 監視 = new MutationObserver(取消);
        const 追跡 = {signal:要求.signal};
        要求.signal.addEventListener('abort', () => 監視.disconnect(), {once:true});
        コード操作.signal.addEventListener('abort', 取消, 追跡);
        起点.addEventListener('blur', 取消, 追跡);
        本文.addEventListener('input', 取消, 追跡);
        本文.addEventListener('compositionstart', 取消, 追跡);
        監視.observe(範囲, {attributeFilter:['data-query-context','data-source-document','data-source-file','hidden']});
        if (ソース操作) 監視.observe(実行, {attributeFilter:['title','disabled']});
        for (let 親 = 範囲.parentElement; 親; 親 = 親.parentElement) {
            監視.observe(親, {attributeFilter:['hidden']});
            if (親 === 根) break;
        }
        try {
            if (!同期) {
                同期 = await new Promise(resolve => {
                    待ち.準備完了 = resolve;
                    要求.signal.addEventListener('abort', () => resolve(null), {once:true});
                });
                if (!同期 || 要求.signal.aborted || !根.contains(本文) || 本文.value !== 値) return;
            }
            if (await 同期() === false) return;
            if (要求.signal.aborted || 監視.takeRecords().length || !根.contains(範囲) ||
                範囲.querySelector(入力欄) !== 本文 || コード本文の同期.get(本文) !== 同期 ||
                本文.value !== 値 || 本文.readOnly ||
                !範囲.contains(実行) || !実行.getClientRects().length || 実行.disabled) return;
            同期後のボタン = 実行;
            実行.click();
        } catch (error) {
            console.error('操作前にコード本文を同期できませんでした。', error);
        } finally {
            同期後のボタン = null;
            要求.abort();
            if (同期中.get(範囲) === 要求) 同期中.delete(範囲);
        }
    };
    根.addEventListener('keydown', 実行操作, {capture:true,signal:コード操作.signal});
    根.addEventListener('click', 実行操作, {capture:true,signal:コード操作.signal});
    const キー = (引数) => {
        if (IME.変換中か(引数) || 引数.target.closest('dialog.FLinq履歴ダイアログ[open]')) return;
        if ((引数.ctrlKey || 引数.metaKey) && 引数.key.toLowerCase() === 'k') { 引数.preventDefault(); 参照.invokeMethodAsync('パレットを開くAsync'); }
        else if (引数.key === 'F10' && 引数.shiftKey && !引数.target.closest('input,textarea,select,[contenteditable="true"]')) { const 行 = 引数.target.closest('[data-対象-id]'); if (行) { 引数.preventDefault(); 引数.stopPropagation(); 行.querySelector('[data-メニュー起点]')?.click(); } }
        else if ((引数.key === 'Enter' || 引数.key === ' ') && 引数.target.hasAttribute('data-対象-id')) { 引数.preventDefault(); 引数.target.click(); }
    };
    const 離脱 = (引数) => { if (根.dataset.未保管 === 'true') { 引数.preventDefault(); 引数.returnValue = ''; } };
    window.addEventListener('beforeunload', 離脱);
    根.addEventListener('keydown', キー);
    return { dispose() { コード操作.abort(); 通知配置.dispose(); 操作待機.dispose(); 移動案内.dispose(); DBドラッグ.dispose(); ツリー.dispose(); IME.dispose(); window.removeEventListener('beforeunload', 離脱); 根.removeEventListener('keydown', キー); } };
}
// 運用と開発のサーバーを並べて開いたとき、ブラウザーのタブだけでも見分けられるようにする。
export function 題名に環境名を出す(名前) {
    const 基本 = 'Seamless Manager';
    document.title = 名前 ? `[${名前}] ${基本}` : 基本;
}
export function コード位置へ移動(入力,開始,長さ,フォーカス = true){
    if(!入力?.isConnected){return;}
    if(フォーカス) 入力.focus({preventScroll:true});
    入力.setSelectionRange(開始,開始+長さ);
    const 行数=改行数(入力.value,0,開始);
    const 行高=parseFloat(getComputedStyle(入力).lineHeight)||20;
    コード欄を表示(入力);
    const コード=入力.closest('[data-コード操作]')?.querySelector('.コード色表示 code');
    const 位置=コード&&コード上の範囲(コード,開始,開始+長さ)?.getClientRects()[0];
    const 枠=入力.getBoundingClientRect();
    const left=位置 && (位置.left<枠.left||位置.right>枠.left+入力.clientWidth)
        ?入力.scrollLeft+位置.left-枠.left-24:入力.scrollLeft;
    コード位置をスクロール(入力,{top:Math.max(0,行数*行高-行高*2),left});
}

function コード上の範囲(コード, 先頭, 末尾) {
    const 範囲 = コード.ownerDocument.createRange();
    const 文字 = コード.ownerDocument.createTreeWalker(コード, NodeFilter.SHOW_TEXT);
    const 長さ = コード.textContent.length;
    let 累計 = 0;
    let 開始済み = false;
    while (文字.nextNode()) {
        const 節 = 文字.currentNode;
        const 次 = 累計 + 節.length;
        if (!開始済み && (先頭 < 次 || 先頭 === 次 && 次 === 長さ)) {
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
        const 位置 = 診断位置(吹き出し, 本文.length);
        if (!位置) return null;
        let [先頭, 末尾] = 位置;
        if (末尾 <= 先頭) {
            // SDKが行と列だけを返す場合は、その位置から識別子の末尾まで囲む。
            末尾 = Math.min(本文.length, 先頭 + (本文.slice(先頭).match(/^[\p{L}\p{N}_@]+/u)?.[0].length ?? 1));
        }
        return コード上の範囲(コード, 先頭, 末尾);
    }
    function 原因へ移動(吹き出し) {
        const 入力 = 根.querySelector('textarea');
        const コード = 根.querySelector('.コード色表示 code');
        const 位置 = コード && 原因範囲(コード, 吹き出し)?.getClientRects()[0];
        if (!入力 || !位置) return;
        const 枠 = 本文の表示範囲(入力);
        const 行高 = parseFloat(getComputedStyle(入力).lineHeight) || 22;
        const top = 位置.top < 枠.top || 位置.bottom > 枠.bottom ? 入力.scrollTop + 位置.top - 枠.top - 2 * 行高 : 入力.scrollTop;
        const left = 位置.left < 枠.left || 位置.right > 枠.right ? 入力.scrollLeft + 位置.left - 枠.left - 24 : 入力.scrollLeft;
        コード欄を表示(入力);
        コード位置をスクロール(入力,{top,left});
        更新を予約();
    }
    function 描画() {
        描画予約 = 0;
        const コード = 根.querySelector('.コード色表示 code');
        if (!コード || !前の入力) return;
        診断を結ぶ(根, 本文の表示範囲(前の入力), 吹き出し => 原因範囲(コード, 吹き出し)?.getClientRects() ?? []);
    }
    const クリック = 引数 => {
        const 吹き出し = 引数.target.closest('[data-diagnostic-jump]')?.closest('[data-diagnostic-start]');
        if (吹き出し) 原因へ移動(吹き出し);
    };
    根.addEventListener('click', クリック);
    根.addEventListener('scroll', 更新を予約, true);
    return {
        update(初回移動 = false) {
            const 入力 = 根.querySelector('textarea');
            if (入力 !== 前の入力) {
                if (前の入力) 監視.unobserve(前の入力);
                前の入力 = 入力;
                if (入力) 監視.observe(入力);
            }
            const 最初 = 根.querySelector('[data-diagnostic-start]');
            if (初回移動 && 最初 && 最初 !== 前の吹き出し) 原因へ移動(最初);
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

function 強調を重ねる(断片, シンボル) {
    if (!シンボル?.ranges.length) return 断片;
    const 結果 = [];
    let 先頭 = 0, 番号 = 0;
    for (const 語 of 断片) {
        const 末尾 = 先頭 + 語.text.length;
        let 位置 = 先頭;
        while (番号 < シンボル.ranges.length && シンボル.ranges[番号].from < 末尾) {
            const 範囲 = シンボル.ranges[番号];
            const 開始 = Math.max(位置, 範囲.from);
            const 終了 = Math.min(末尾, 範囲.to);
            if (位置 < 開始) 結果.push({text:語.text.slice(位置 - 先頭, 開始 - 先頭), style:語.style});
            if (開始 < 終了) {
                const 種類 = 範囲.from === シンボル.active.from ? 'キャレットのシンボル' : '参照先のシンボル';
                結果.push({text:語.text.slice(開始 - 先頭, 終了 - 先頭), style: (語.style ? 語.style + ' ' : '') + 'コードシンボル ' + 種類});
            }
            位置 = Math.max(位置, 終了);
            if (範囲.to > 末尾) break;
            番号++;
        }
        if (位置 === 先頭) 結果.push(語);
        else if (位置 < 末尾) 結果.push({text:語.text.slice(位置 - 先頭), style:語.style});
        先頭 = 末尾;
    }
    return 結果;
}

function 同じ表示(a,b) {
    return a === b || (a.style === b.style && a.text === b.text);
}

// 各断片が子ノード1個に対応し、最後に表示用の改行がある。複数行の字句や参照強調も含めて比較する。
function 色の差分を反映(欄, 前, 次) {
    let 開始 = 0, 前末 = 前?.length ?? 0, 次末 = 次.length;
    while (開始 < 前末 && 開始 < 次末 && 同じ表示(前[開始],次[開始])) 開始++;
    while (開始 < 前末 && 開始 < 次末 && 同じ表示(前[前末-1],次[次末-1])) { 前末--; 次末--; }
    if (前 && 開始 === 前末 && 開始 === 次末) return;
    const 文書 = 欄.ownerDocument;
    const 追加 = 文書.createDocumentFragment();
    for (let i = 開始; i < 次末; i++) {
        const {text,style} = 次[i];
        if (!style) { 追加.append(text); continue; }
        const 印 = 文書.createElement('span');
        印.className = style;
        印.textContent = text;
        追加.append(印);
    }
    if (!前 || (開始 === 0 && 前末 === 前.length)) {
        追加.append('\n');
        欄.replaceChildren(追加);
        return;
    }
    let 位置 = 欄.childNodes[開始];
    for (let i = 開始; i < 前末; i++) {
        const 後続 = 位置.nextSibling;
        位置.remove();
        位置 = 後続;
    }
    欄.insertBefore(追加, 位置);
}

// 参照: 本文の同期(入力を同期Async)を受け取る .NET 側の参照。色付けと行番号はこの場で行い、本文は入力が止まったときにまとめて送る。
export function コード表示を初期化(根, 入力, 色, 番号, 参照, SQL = false, シンボル参照 = null) {
    if (!根?.isConnected || ![入力, 色, 番号].every(要素 => 要素?.isConnected && 根.contains(要素))) return null;
    let 破棄済みか = false;
    let 更新予約 = 0;
    let 行番号の始め, 表示行数 = 0;
    const 言語 = SQL ? "sql" : 根.closest("[data-code-language]")?.dataset.codeLanguage ?? "cs";
    let 色付け済み = null;
    let 色の断片 = [], 描画済み = null, シンボル = null;
    let シンボル表示本文 = null, シンボル表示版 = -1;
    let シンボル入力本文 = null, シンボル入力版 = 0;
    const 色本文 = 色.querySelector('code');
    const 閲覧キャレット = 色.ownerDocument.createElement('span');
    閲覧キャレット.className = 'コード閲覧キャレット';
    閲覧キャレット.hidden = true;
    色.append(閲覧キャレット);
    let キャレット予約 = 0;
    const キャレットを更新 = () => {
        if (キャレット予約) return;
        キャレット予約 = requestAnimationFrame(() => {
            キャレット予約 = 0;
            const 位置 = 入力.selectionStart;
            if (!入力.readOnly || 入力.ownerDocument.activeElement !== 入力 || 位置 !== 入力.selectionEnd) {
                閲覧キャレット.hidden = true;
                return;
            }
            const 様式 = getComputedStyle(入力);
            const 行高 = parseFloat(様式.lineHeight);
            const 本文 = 入力.value;
            const 行頭 = 位置 === 0 || 本文[位置 - 1] === '\n';
            const 色枠 = 色.getBoundingClientRect();
            const 範囲 = !行頭 && コード上の範囲(色本文, 位置, 位置)?.getClientRects()[0];
            const x = 範囲 ? 範囲.left - 色枠.left : parseFloat(様式.paddingLeft) - 入力.scrollLeft;
            const y = parseFloat(様式.paddingTop) + 改行数(本文, 0, 位置) * 行高 - 入力.scrollTop;
            閲覧キャレット.style.transform = `translate(${x}px,${y}px)`;
            閲覧キャレット.style.height = `${行高}px`;
            閲覧キャレット.hidden = false;
        });
    };
    let 保持値 = 入力.value;
    let 送信番号 = 0;
    const 選択範囲 = [0, 0, 'none'];
    const 行番号欄 = 番号.parentElement;
    let 行選択 = null;
    const 行位置 = 座標 => {
        const 様式 = getComputedStyle(番号);
        return Math.floor((座標 - 番号.getBoundingClientRect().top - parseFloat(様式.paddingTop)) / parseFloat(様式.lineHeight));
    };
    const 行範囲を選ぶ = 行 => {
        const {開始,終了,逆順} = 行選択.範囲(行);
        入力.setSelectionRange(開始,終了,逆順?'backward':'forward');
    };
    const 行を押す = イベント => {
        if (イベント.button !== 0 || 行選択) return;
        const 起点 = 行位置(イベント.clientY);
        if (起点 < 0 || 起点 >= 表示行数) return;
        イベント.preventDefault();
        入力.focus({preventScroll:true});
        const 終了 = 行ドラッグを捕捉(行番号欄, イベント.pointerId, () => { 行選択 = null; });
        行選択 = {終了,範囲:行選択を開始(色付け済み, 表示行数, 起点),pointerId:イベント.pointerId};
        行範囲を選ぶ(起点);
    };
    const 行を移動 = イベント => {
        if (行選択?.pointerId !== イベント.pointerId) return;
        行範囲を選ぶ(Math.max(0, Math.min(行位置(イベント.clientY), 表示行数 - 1)));
    };
    const 編集範囲 = () => 根.hasAttribute('data-code-edit-start')
        ? [Number(根.dataset.codeEditStart), 保持値.length - Number(根.dataset.codeEditSuffix)] : null;
    const 入力前 = イベント => {
        const 範囲 = 編集範囲();
        if (!範囲) return;
        選択範囲[0] = 入力.selectionStart;
        選択範囲[1] = 入力.selectionEnd;
        選択範囲[2] = 入力.selectionDirection;
        if (!イベント.cancelable || イベント.inputType?.startsWith('history')) return;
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
    // 背景の境界を色付けした各要素に継承させると、移動のたびに全行のスタイルが再計算される。
    const 編集背景 = [入力.parentElement, 行番号欄];
    const スクロール = () => {
        const 上 = 入力.scrollTop, 左 = 入力.scrollLeft;
        const 範囲 = 編集範囲();
        if (範囲) {
            const 様式 = getComputedStyle(入力);
            const 行高 = parseFloat(様式.lineHeight);
            const 上端 = parseFloat(様式.paddingTop) - 上;
            const 開始行 = 改行数(保持値, 0, 範囲[0]);
            const 終了行 = 表示行数 - 改行数(保持値, 範囲[1]);
            const 開始 = `${Math.max(0, 上端 + 開始行 * 行高)}px`;
            const 終了 = `${Math.max(0, 上端 + 終了行 * 行高)}px`;
            for (const 欄 of 編集背景) {
                欄.style.setProperty('--編集上端', 開始);
                欄.style.setProperty('--編集下端', 終了);
            }
        }
        色本文.style.transform = `translate(${-左}px,${-上}px)`;
        番号.style.transform = `translateY(${-上}px)`;
        キャレットを更新();
    };
    const 寸法を合わせる = () => {
        更新予約 = 0;
        if (破棄済みか) return;
        const 二段 = 根.closest('.DB定義コード二段');
        if (二段 && 二段.getClientRects().length) {
            二段.style.setProperty('--DB定義コード高さ', `${コードの高さを確保(二段, 340)}px`);
        }
        if (根.classList.contains('DBコード枠') && 入力.getClientRects().length > 0) {
            const 固定行高 = Array.from(根.querySelectorAll('.固定コード行'))
                .reduce((高さ, 行) => 高さ + 行.getBoundingClientRect().height, 0);
            const 高さ = Math.max(84, コードの高さを確保(根, 84) - 固定行高 - 2);
            根.style.setProperty('--DBコード高さ', `${高さ}px`);
        }
        根.style.setProperty('--コード番号桁', String(行番号の始め + 表示行数 - 1).length);
        色.style.width = `${入力.clientWidth}px`;
        色.style.height = `${入力.clientHeight}px`;
        番号.parentElement.style.height = `${入力.clientHeight}px`;
        スクロール();
    };
    const 寸法更新を予約 = () => {
        if (!破棄済みか && !更新予約) 更新予約 = requestAnimationFrame(寸法を合わせる);
    };
    // 色付けと行番号をこの場で行う。サーバーの返事を待たないので、色が消える間がない。
    const 色と行番号を更新 = (強調が変わった = false) => {
        const 本文 = 入力.value;
        const 開始行 = Number(根.dataset.行番号開始 ?? 1);
        if (本文 !== 色付け済み || 開始行 !== 行番号の始め) {
            行選択?.終了();
            const 行数 = 改行数(本文) + 1;
            if (行数 !== 表示行数 || 開始行 !== 行番号の始め) {
                表示行数 = 行数;
                行番号の始め = 開始行;
                番号.textContent = Array.from({ length: 行数 }, (_, 番) => 開始行 + 番).join('\n');
            }
        }
        if (本文 !== 色付け済み) {
            色付け済み = 本文;
            シンボル = null;
            色の断片 = 色付け(本文, 言語);
        } else if (!強調が変わった) return;
        const 次 = 強調を重ねる(色の断片, シンボル);
        色の差分を反映(色本文, 描画済み, 次);
        描画済み = 次;
        根.dataset.待機中 = 'false';
    };
    // 本文はキーごとではなく、入力が止まって 250 ミリ秒後(続けて打つときも 1 秒以内)、
    // 入力欄を離れたとき、補完などの問い合わせと一緒に、サーバーへ送る。
    const 同期の待ち = 250, 同期の上限 = 1000;
    const 先行入力 = 初期化前の入力.get(入力);
    let 同期の時計 = 0, 同期の最初 = 0, 送信済み = 先行入力 ? 先行入力.元の本文 : 入力.value, 送信中;
    const 予約を解除 = () => {
        clearTimeout(同期の時計);
        同期の時計 = 0; 同期の最初 = 0;
    };
    // 補完や再読込で確認した本文には、前の本文の送信結果を引き継がない。
    const 同期状態を設定 = (値, 送信) => {
        送信済み = 値;
        送信中 = 送信;
    };
    const 同期を送る = () => {
        予約を解除();
        if (IME.変換中) return false;
        if (破棄済みか || !参照 || 入力.readOnly) return;
        const 値 = 入力.value;
        if (値 === 送信済み) return 送信中;
        const 送信 = 参照.invokeMethodAsync('入力を同期Async', 値, ++送信番号);
        同期状態を設定(値, 送信);
        void 送信.then(受領 => {
            if (受領 === false && 送信中 === 送信) 同期状態を設定(undefined);
        }, 誤り => {
            if (送信中 === 送信) 同期状態を設定(undefined);
            if (!破棄済みか) console.error('エディターの本文をサーバーへ同期できませんでした。', 誤り);
        });
        return 送信;
    };
    const 同期を予約 = () => {
        if (!参照 || 入力.readOnly || IME.変換中) return;
        const 今 = performance.now();
        if (!同期の最初) 同期の最初 = 今;
        clearTimeout(同期の時計);
        同期の時計 = setTimeout(同期を送る, Math.max(0, Math.min(同期の待ち, 同期の最初 + 同期の上限 - 今)));
    };
    const 変換開始 = () => { 予約を解除(); 参照強調?.更新(); };
    const 変換終了 = () => { 同期を予約(); 参照強調?.更新(); };
    const IME = 先行入力?.監視 ?? 入力の変換を監視(入力, 変換開始, 変換終了);
    if (先行入力) {
        初期化前の入力.delete(入力);
        先行入力.開始 = 変換開始;
        先行入力.終了 = 変換終了;
        if (入力.value !== 送信済み) 同期を予約();
    }
    const 参照強調 = !SQL && シンボル参照 ? コードシンボルを強調(
        () => !IME.変換中 && 入力.ownerDocument.activeElement === 入力 && 入力.selectionStart === 入力.selectionEnd
            ? {文書: 入力.value, 位置: 入力.selectionEnd, 版: 根.dataset.completionScope} : null,
        async 値 => {
            if (値.文書 === シンボル表示本文) {
                return シンボル参照.invokeMethodAsync('CodeSymbols', 値.位置, 0, シンボル表示版, null);
            }
            const 初回 = 値.文書 !== シンボル入力本文;
            if (初回) {
                シンボル入力本文 = 値.文書;
                シンボル入力版++;
            }
            try {
                return await シンボル参照.invokeMethodAsync('CodeSymbols', 値.位置, シンボル入力版, -1, 初回 ? 値.文書 : null);
            } catch (error) {
                if (シンボル入力本文 === 値.文書) シンボル入力本文 = null;
                throw error;
            }
        },
        値 => { シンボル = 値; 色と行番号を更新(true); }
    ) : null;
    const 選択変更 = () => {
        キャレットを更新();
        参照強調?.更新();
    };
    const 閲覧範囲を移動 = イベント => {
        if (!入力.readOnly || イベント.isComposing || !(イベント.ctrlKey || イベント.metaKey) ||
            イベント.altKey || !['Home', 'End'].includes(イベント.key)) return;
        イベント.preventDefault();
        const 先頭へ = イベント.key === 'Home';
        const 終点 = 先頭へ ? 0 : 入力.value.length;
        const 起点 = イベント.shiftKey
            ? (入力.selectionDirection === 'backward' ? 入力.selectionEnd : 入力.selectionStart) : 終点;
        入力.setSelectionRange(Math.min(起点, 終点), Math.max(起点, 終点), 終点 < 起点 ? 'backward' : 'forward');
        const 位置 = コード上の範囲(色本文, 終点, 終点)?.getClientRects()[0];
        const 枠 = 入力.getBoundingClientRect();
        const 左 = !先頭へ && 位置 ? Math.max(0, 入力.scrollLeft + 位置.right - 枠.left - 入力.clientWidth + 24) : 0;
        コード位置をスクロール(入力, {top: 先頭へ ? 0 : 入力.scrollHeight, left: 左});
        選択変更();
    };
    const 更新 = () => {
        保持値 = 入力.value;
        色と行番号を更新();
        寸法更新を予約();
        スクロール();
        選択変更();
    };
    let 上限案内 = null;
    // 自動編集が処理したキー（既存の閉じ括弧を通過する場合など）は二重に判定しない。
    const 挿入前 = イベント => {
        if (イベント.target !== 入力 || イベント.defaultPrevented || !イベント.cancelable || 入力.readOnly || 入力.disabled) return;
        let 本文;
        if (イベント.type === 'paste') 本文 = イベント.clipboardData?.getData('text/plain');
        else if (イベント.isComposing || IME.変換中) return;
        else if (イベント.inputType === 'insertText' || イベント.inputType === 'insertReplacementText') 本文 = イベント.data;
        else if (イベント.inputType === 'insertLineBreak' || イベント.inputType === 'insertParagraph') 本文 = '\n';
        else return;
        if (!本文 || !入力上限超過か(入力, 本文)) return;
        イベント.preventDefault();
        上限を知らせる();
    };
    const 上限を知らせる = () => {
        const 案内 = 根.previousElementSibling;
        if (案内?.matches('[data-code-input-limit]')) { 上限案内 = 案内; 案内.hidden = false; }
    };
    const 上限案内を消す = () => {
        if (上限案内) { 上限案内.hidden = true; 上限案内 = null; }
    };
    const ブラウザー入力 = () => {
        上限案内を消す();
        更新();
        同期を予約();
    };
    const 描画値を同期 = (本文, 確認値, 版 = -1, 確認番号 = 0) => {
        // A → B → A のように同じ文字列が再登場しても、古い応答では現在の入力を確定しない。
        if (確認番号 < 送信番号) { 更新(); return; }
        // 親がまだ本文を受け取り中のとき(本文が null)は、古い本文で書き戻さず、色と行番号だけ更新する。
        if (本文 == null) { 更新(); return; }
        シンボル表示本文 = 本文.replace(/\r\n?/g, '\n');
        シンボル表示版 = 版;
        const 現在値 = 入力.value;
        // 即時同期の保存候補は入力欄が原本。採用元や競合の交代時は別の入力欄になる。
        if (!参照 || IME.変換中) { 更新(); return; }
        const 上書き = シンボル表示本文;
        if (現在値 !== 送信済み) {
            // 補完の問い合わせで先に親へ届いた本文は再送しない。
            if (確認値 === 現在値 && 上書き === 現在値) 同期状態を設定(現在値);
        } else if (上書き !== 現在値) {
            const { selectionStart, selectionEnd, selectionDirection, scrollTop, scrollLeft } = 入力;
            上限案内を消す();
            入力.value = 上書き;
            入力.setSelectionRange(selectionStart, selectionEnd, selectionDirection);
            入力.scrollTop = scrollTop;
            入力.scrollLeft = scrollLeft;
            // サーバーから来た本文を、そのままサーバーへ送り返さない。
            同期状態を設定(上書き);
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
    入力.addEventListener('keydown', 閲覧範囲を移動);
    入力.addEventListener('beforeinput', 入力前, true);
    入力.addEventListener('input', 入力を検査, true);
    入力.addEventListener('paste', 挿入前);
    根.addEventListener('beforeinput', 挿入前);
    入力.addEventListener('seamless-input-limit', 上限を知らせる);
    入力.addEventListener('input', ブラウザー入力);
    コード本文の同期.set(入力, 同期を送る);
    先行入力?.準備完了?.(同期を送る);
    入力.addEventListener('blur', 同期を送る);
    for (const 種類 of ['focus', 'blur', 'select', 'selectionchange', 'pointerup', 'keyup']) 入力.addEventListener(種類, 選択変更);
    const ホイールを解除 = コードのホイール操作(根, () => [入力, 入力]);
    行番号欄.addEventListener('pointerdown', 行を押す);
    行番号欄.addEventListener('pointermove', 行を移動);
    更新();
    // 移動要求が届くまでに元の欄へ追加された編集も、元のファイルで受領してから欄を閉じる。
    const 移動前に確定 = async () => {
        if (破棄済みか || !入力.isConnected || IME.変換中) return false;
        if (入力.readOnly) return true;
        const 送信 = 同期を送る();
        const 番号 = 送信番号;
        if (await 送信 === false || 破棄済みか || !入力.isConnected || IME.変換中 ||
            番号 !== 送信番号 || 入力.value !== 送信済み) return false;
        入力.readOnly = true;
        return true;
    };
    return { update: 描画値を同期, flush: 同期を送る, finish: 移動前に確定, replace(元, 開始, 長さ, 挿入) {
        if (破棄済みか || !編集を反映できる(入力, IME)) return false;
        const 本文 = 入力.value;
        let 先頭 = 開始, 終了 = 開始 + 長さ;
        if (本文 !== 元) {
            if (本文 !== 元.replace(/\r\n?/g, '\n')) return false;
            // textarea で CRLF が一文字になる分だけ、両端の位置を同じ走査で直す。
            for (let i = 元.indexOf('\r\n'); i >= 0 && i + 1 < 開始 + 長さ; i = 元.indexOf('\r\n', i + 2)) {
                if (i + 1 < 開始) 先頭--;
                終了--;
            }
        }
        const 次 = 挿入.replace(/\r\n?/g, '\n');
        入力.focus({preventScroll:true});
        // focus / blur の処理で別の本文が読み込まれた場合、古い範囲には書き込まない。
        if (破棄済みか || !編集を反映できる(入力, IME) || 入力.value !== 本文) return false;
        return 入力欄に適用(入力,{開始:先頭,終了,挿入:次,アンカー:先頭+次.length});
    }, dispose() {
        破棄済みか = true;
        参照強調?.破棄();
        ホイールを解除();
        for (const 種類 of ['focus', 'blur', 'select', 'selectionchange', 'pointerup', 'keyup']) 入力.removeEventListener(種類, 選択変更);
        clearTimeout(同期の時計);
        if (更新予約) cancelAnimationFrame(更新予約);
        if (キャレット予約) cancelAnimationFrame(キャレット予約);
        閲覧キャレット.remove();
        寸法監視.disconnect();
        window.removeEventListener('resize', 寸法更新を予約);
        入力.removeEventListener('scroll', スクロール);
        入力.removeEventListener('keydown', 閲覧範囲を移動);
        入力.removeEventListener('beforeinput', 入力前, true);
        入力.removeEventListener('input', 入力を検査, true);
        入力.removeEventListener('paste', 挿入前);
        根.removeEventListener('beforeinput', 挿入前);
        入力.removeEventListener('seamless-input-limit', 上限を知らせる);
        上限案内を消す();
        入力.removeEventListener('input', ブラウザー入力);
        コード本文の同期.delete(入力);
        入力.removeEventListener('blur', 同期を送る);
        IME.dispose();
        行番号欄.removeEventListener('pointerdown', 行を押す);
        行番号欄.removeEventListener('pointermove', 行を移動);
        行選択?.終了();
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
                if (時計.closest('.処理通知:not([data-通知配置済み])')) continue;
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
        document.addEventListener('manager-notice-position', 予約を入れる);
        return { 予約: 予約を入れる };
    })();

    class 管理経過時計 extends HTMLElement {
        static observedAttributes = ['data-clock-key','data-clock-anchor','data-clock-sequence','data-clock-state','data-clock-label','data-clock-target','data-clock-offset','data-clock-plan'];
        #受付;
        #操作;
        #開始;
        #累計 = 0;
        #タイマー;
        #通知;
        #通知タイマー;
        #浮動通知;
        #更新待ち = false;

        connectedCallback() {
            this.addEventListener('click',this.#通知のクリック);
            const 通知 = this.parentElement;
            if (通知?.classList.contains('取り込み処理通知')) {
                const ダイアログ = 通知.parentElement;
                this.#浮動通知 = 処理通知を浮かせる(通知, ダイアログ, ダイアログ.querySelector(':scope > header'));
            }
            this.#更新する();
        }

        disconnectedCallback() {
            this.#更新を止める();
            this.#通知タイマーを止める();
            this.removeEventListener('click',this.#通知のクリック);
            this.#浮動通知?.dispose();
            this.#浮動通知 = undefined;
            時計の接続線.予約();
        }

        attributeChangedCallback() { this.#更新する(); }

        受付を待つ(ボタン) {
            if (this.hasAttribute('data-clock-lock')) return false;
            this.#通知をリセットする();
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
            if (this.#受付 && !応答済み && !['running','paused','unknown'].includes(状態)) {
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
                this.#通知をリセットする();
                this.hidden = true;
                this.#操作 = undefined;
                this.#開始 = undefined;
                this.#累計 = 0;
                this.#更新を止める();
                return;
            }
            const 操作 = キー + ':' + 番号;
            if (!this.#通知を更新する(操作,状態)) return;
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

        #通知を更新する(操作,状態) {
            const 通知欄 = this.parentElement?.classList;
            const 自動表示 = 通知欄?.contains('処理通知') && !通知欄.contains('取り込み処理通知') && ['succeeded','cancelled','failed'].includes(状態);
            const 成功した画面内表示 = this.dataset.clockDismissOnSuccess === 'true' && 状態 === 'succeeded';
            if (!自動表示 && !成功した画面内表示) {
                this.#通知をリセットする();
                return true;
            }
            if (this.#通知?.操作 !== 操作 || this.#通知.状態 !== 状態) {
                this.#通知をリセットする();
                this.#通知 = { 操作, 状態, 閉じた: false };
                this.setAttribute('data-clock-dismissible','');
            }
            if (this.#通知.閉じた) return false;
            this.#通知タイマーを始める();
            return true;
        }

        #通知のクリック = 引数 => {
            if (引数.target.closest?.('[data-clock-dismiss]')) this.#通知を閉じる();
        };

        #通知タイマーを始める() {
            const 通知 = this.#通知;
            if (!通知 || 通知.閉じた || 通知.状態 === 'failed' || this.#通知タイマー !== undefined) return;
            this.#通知タイマー = setTimeout(() => {
                this.#通知タイマー = undefined;
                if (this.#通知 === 通知) this.#通知を閉じる();
            },5000);
        }

        #通知タイマーを止める() {
            if (this.#通知タイマー !== undefined) clearTimeout(this.#通知タイマー);
            this.#通知タイマー = undefined;
        }

        #通知を閉じる() {
            if (!this.#通知) return;
            this.#通知タイマーを止める();
            this.#通知.閉じた = true;
            this.hidden = true;
            時計の接続線.予約();
        }

        #通知をリセットする() {
            if (!this.#通知) return;
            this.#通知タイマーを止める();
            this.#通知 = undefined;
            this.removeAttribute('data-clock-dismissible');
        }

        #表示する(案内,対象) {
            const 案内欄 = this.querySelector('[data-clock-label-text]');
            const 対象欄 = this.querySelector('[data-clock-target-text]');
            if (案内欄.textContent !== (案内 ?? '')) {
                案内欄.textContent = 案内 ?? '';
                案内欄.title = 案内欄.textContent;
            }
            if (対象欄.textContent !== (対象 ?? '')) {
                対象欄.textContent = 対象 ?? '';
                対象欄.title = 対象欄.textContent;
            }
            this.hidden = false;
            this.#更新を止める();
            this.#時刻欄を更新する(performance.now());
        }

        #更新を止める() {
            if (this.#タイマー !== undefined) clearTimeout(this.#タイマー);
            this.#タイマー = undefined;
        }

        static #時刻(秒) {
            const 時 = Math.floor(秒 / 3600);
            const 二桁 = 値 => String(値).padStart(2,'0');
            return (時 ? 時 + ':' : '') + 二桁(Math.floor(秒 / 60) % 60) + ':' + 二桁(秒 % 60);
        }

        #時刻欄を更新する(現在) {
            const 経過 = Math.max(0,(this.#累計 + (this.#開始 === undefined ? 0 : 現在 - this.#開始)) / 1000);
            const 秒 = Math.floor(経過);
            const 時刻 = 管理経過時計.#時刻(秒);
            const 時刻欄 = this.querySelector('[data-clock-time]');
            if (時刻欄.textContent !== 時刻) {
                時刻欄.textContent = 時刻;
                時刻欄.dateTime = 'PT' + 秒 + 'S';
            }
            const 合計欄 = this.querySelector('[data-clock-total="actual"]');
            if (合計欄 && 合計欄.textContent !== 時刻) 合計欄.textContent = 時刻;
            // 通知がない間も、同じ操作の実測時間と直近の完了割合から全体の見込みを更新する。
            const 割合 = Number(this.dataset.clockPlan);
            if (!this.#受付 && this.#開始 !== undefined && 経過 > 0 && 割合 > 0 && 割合 < 1) {
                const 総秒 = 経過 / 割合;
                const 残り = 総秒 - 経過;
                const 総時間欄 = this.querySelector('[data-clock-total="estimate"]');
                const 残り欄 = this.querySelector('.進捗残り時間値');
                const 軌道 = this.querySelector('.進捗残り時間軌道[role="meter"]');
                if (総時間欄 && 残り欄 && 軌道) {
                    const 表記 = 管理経過時計.#時刻(Math.ceil(残り));
                    const 総時間 = 管理経過時計.#時刻(Math.ceil(総秒));
                    if (残り欄.textContent !== 表記) 残り欄.textContent = 表記;
                    if (総時間欄.textContent !== 総時間) 総時間欄.textContent = 総時間;
                    軌道.setAttribute('aria-valuemax',String(Math.max(1,総秒)));
                    軌道.setAttribute('aria-valuenow',String(残り));
                    軌道.setAttribute('aria-valuetext',表記);
                }
            }
            if (this.#開始 !== undefined && this.isConnected) {
                const 次の秒まで = Math.max(16, (秒 + 1 - 経過) * 1000);
                this.#タイマー = setTimeout(() => this.#時刻欄を更新する(performance.now()), 次の秒まで);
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

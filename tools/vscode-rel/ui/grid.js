import { 文字倍率 } from './dom.js';
import { 行の履歴 } from './rows.js';
import { 要素, ボタン, 入れ替え, 数 } from './dom.js';
import { アイコン } from './icons.js';
import { 短い型 } from './catalog.js';
import { 表示値, 入力値, 値の問題, 絞り込み, 行からTSV, TSVから行, 同じ値か, 型名, 数値か, 数の列か, 日付か, 文字列か } from './rows.js';
import { IDE } from './host.js';

const 一度に描く行数 = 1000;
const 最小の列幅 = 40;
// 見出しの右端をドラッグして列の幅を変える。幅は覚えておき、描き直した後に 当て直す() で戻す。
function 列幅(表の要素) {
    const 幅々 = new Map();
    const 当てる = (番号, 幅) => {
        for (const 行 of 表の要素.rows) {
            const 欄 = 行.cells[番号];
            if (欄) {
                欄.style.width = 欄.style.minWidth = 欄.style.maxWidth = 幅 + 'px';
            }
        }
    };
    const つまみ = 番号 => 要素('span.幅つまみ', {
        title: 'ドラッグで列の幅を変える',
        // 見出しの並べ替えが動かないようにする。
        onclick: 出来事 => 出来事.stopPropagation(),
        onpointerdown: 出来事 => {
            const 持ち手 = 出来事.currentTarget;
            const 始め = 出来事.clientX;
            const 元 = 持ち手.parentElement.offsetWidth;
            出来事.preventDefault();
            持ち手.setPointerCapture(出来事.pointerId);
            持ち手.onpointermove = 移動 => {
                幅々.set(番号, Math.max(最小の列幅, Math.round(元 + 移動.clientX - 始め)));
                当てる(番号, 幅々.get(番号));
            };
            持ち手.onlostpointercapture = () => { 持ち手.onpointermove = null; };
        }
    });
    return { つまみ, 当て直す: () => 幅々.forEach((幅, 番号) => 当てる(番号, 幅)) };
}
/**
 * セルの移動と行の選択。選んだだけのセルでは矢印が隣へ動き、F2 か、もう一度のクリックで文字の編集に入る。
 * 取り消す(欄) は Esc、行を消す(tr々) は Alt+Delete と Delete、保存() は Ctrl+S、選ぶ(tr, 範囲, 追加) は行を選ぶ操作、解く() は選択を外すときに呼ぶ。
 * セルでは Shift+↑↓ と Shift+Space で行を選び、選んだ行は Delete で消す。値を打っている途中のキーは、文字の操作に使う。
 */
function セル移動(体, { 取り消す, 行を消す, 保存, 選ぶ, 解く, 選んだ行, 履歴操作 }) {
    let 文字編集 = null;
    let 引いている = false;
    const 欄を探す = td => td?.querySelector('.入力');
    const この表の = (物, 組) => {
        const td = 物?.closest?.('td');
        return td?.parentElement.parentElement === 体 && td.classList.contains(組) ? td : null;
    };
    const 行のセル = tr => tr ? [...tr.cells].filter(td => td.classList.contains('セル')) : [];
    const 隣の行 = (td, 差) => 差 > 0 ? td.parentElement.nextElementSibling : td.parentElement.previousElementSibling;
    const 移る = td => {
        const 欄 = 欄を探す(td);
        文字編集 = null;
        (欄 ?? td)?.focus({ preventScroll: true });
        欄?.select();
        td?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    };
    const 横 = (td, 差, 折り返す) => {
        const 行 = 行のセル(td.parentElement);
        return 行[行.indexOf(td) + 差] ?? (折り返す ? 行のセル(隣の行(td, 差)).at(差 > 0 ? 0 : -1) : undefined);
    };
    const 縦 = (td, 差) => 行のセル(隣の行(td, 差))[行のセル(td.parentElement).indexOf(td)];
    const 今のセル = () => {
        const td = この表の(document.activeElement, 'セル');
        return td && { 行: td.parentElement.sectionRowIndex, 列: 行のセル(td.parentElement).indexOf(td) };
    };
    const セルへ = 位置 => 位置 && 移る(行のセル(体.rows[Math.min(位置.行, 体.rows.length - 1)])[位置.列]);
    const 番号へ = tr => tr?.querySelector('.行番号')?.focus();

    体.addEventListener('pointerdown', 出来事 => {
        const 欄 = 出来事.target;
        if (出来事.button !== 0) {
            return;
        }
        if (欄 === document.activeElement && この表の(欄, 'セル')) {
            文字編集 = 欄;
        }
        const 番号 = この表の(欄, '行番号');
        if (番号) {
            出来事.preventDefault();
            引いている = true;
            選ぶ(番号.parentElement, 出来事.shiftKey, 出来事.ctrlKey || 出来事.metaKey);
            番号へ(番号.parentElement);
        }
    });
    体.addEventListener('pointerover', 出来事 => {
        引いている &&= (出来事.buttons & 1) === 1;
        const 番号 = 引いている && この表の(出来事.target, '行番号');
        if (番号) {
            選ぶ(番号.parentElement, true, false);
        }
    });
    体.addEventListener('mousedown', 出来事 => {
        const td = この表の(出来事.target, 'セル');
        const 欄 = 欄を探す(td);
        if (出来事.button === 0 && 欄 && 欄 !== document.activeElement && !出来事.target.classList.contains('補助')) {
            出来事.preventDefault();
            移る(td);
        }
    });
    体.addEventListener('focusout', () => { 文字編集 = null; });
    体.addEventListener('keydown', 出来事 => {
        const td = この表の(出来事.target, 'セル');
        const 番号 = この表の(出来事.target, '行番号');
        // 日本語の変換中のキーは、変換の操作に使う。
        if (!td && !番号 || 出来事.isComposing || 出来事.keyCode === 229 || 出来事.defaultPrevented || 出来事.target.classList.contains('補助')) {
            return;
        }
        const { key, shiftKey, altKey } = 出来事;
        const Ctrl = 出来事.ctrlKey || 出来事.metaKey;
        const tr = (td ?? 番号).parentElement;
        const 止める = () => {
            出来事.preventDefault();
            出来事.stopPropagation();
        };
        const 消す = 行々 => {
            const 行 = tr.sectionRowIndex;
            const 位置 = 今のセル();
            止める();
            行を消す(行々);
            解く();
            if (位置) {
                セルへ(位置);
            } else {
                番号へ(体.rows[Math.min(行, 体.rows.length - 1)]);
            }
        };
        const 欄 = td && 欄を探す(td);
        if (履歴操作 && Ctrl && !altKey && /^[zy]$/i.test(key) && (!欄 || (文字編集 !== 欄 && 欄.selectionStart === 0 && 欄.selectionEnd === 欄.value.length))) {
            止める();
            履歴操作(shiftKey || key.toLowerCase() === 'y');
            return;
        }
        if (Ctrl && !altKey && key.toLowerCase() === 's' && 保存) {
            止める();
            保存();
            return;
        }
        if (Ctrl && !altKey && key === 'Enter' && 行を消す) {
            止める();
            移る(行のセル(体.lastElementChild)[0]);
            return;
        }
        // 選んだ行の上では、選んだ行を全部消す。選んでいない行の上では、その行だけを消す。
        const 消す対象 = () => 選んだ行().includes(tr) ? 選んだ行() : [tr];
        if (altKey && !Ctrl && key === 'Delete' && 行を消す) {
            消す(消す対象());
            return;
        }
        if (番号) {
            if (Ctrl && key.toLowerCase() === 'a') {
                止める();
                選ぶ(体.firstElementChild, false, false);
                選ぶ(体.lastElementChild, true, false);
            } else if (Ctrl || altKey) {
                return;
            } else if (key === 'ArrowUp' || key === 'ArrowDown') {
                止める();
                const 次 = 隣の行(番号, key === 'ArrowUp' ? -1 : 1);
                if (次) {
                    選ぶ(次, shiftKey, false);
                    番号へ(次);
                }
            } else if (key === 'ArrowRight' || key === 'Enter' || key === 'F2') {
                止める();
                移る(行のセル(tr)[0]);
            } else if (key === ' ') {
                止める();
                選ぶ(tr, shiftKey, true);
            } else if (key === 'Delete' && 行を消す) {
                消す(選んだ行().length > 0 ? 選んだ行() : [tr]);
            }
            return;
        }
        const 動く = 次 => {
            止める();
            解く();
            移る(次 ?? td);
        };
        // 移った直後のように、値を丸ごと選んでいる間は、キーを行の操作に使える。
        const 行の操作 = !欄 || (文字編集 !== 欄 && 欄.selectionStart === 0 && 欄.selectionEnd === 欄.value.length);
        if (行の操作 && shiftKey && !Ctrl && !altKey) {
            if (key === 'ArrowUp' || key === 'ArrowDown') {
                止める();
                const 次 = 縦(td, key === 'ArrowUp' ? -1 : 1);
                if (次) {
                    if (!選んだ行().includes(tr)) {
                        選ぶ(tr, false, false);
                    }
                    選ぶ(次.parentElement, true, false);
                    移る(次);
                }
                return;
            } else if (key === ' ') {
                止める();
                選ぶ(tr, false, false);
                return;
            }
        }
        if (行の操作 && !shiftKey && !Ctrl && !altKey && key === 'Delete' && 行を消す && 選んだ行().includes(tr)) {
            消す(選んだ行());
            return;
        }
        if (altKey && !Ctrl && key === 'Enter' && 欄?.tagName === 'TEXTAREA') {
            止める();
            欄.setRangeText('\n', 欄.selectionStart, 欄.selectionEnd, 'end');
            欄.dispatchEvent(new Event('input', { bubbles: true }));
            文字編集 = 欄;
        } else if (Ctrl || altKey) {
            return;
        } else if (key === 'Escape' && 欄) {
            const 位置 = 今のセル();
            止める();
            取り消す(欄);
            セルへ(位置);
        } else if (key === 'F2' && 欄) {
            動く(td);
            欄.setSelectionRange(0, 0);
            文字編集 = 欄;
        } else if (key === 'Enter') {
            動く(縦(td, shiftKey ? -1 : 1));
        } else if (key === 'Tab') {
            const 次 = 横(td, shiftKey ? -1 : 1, true);
            if (次) {
                動く(次);
            }
        } else if (!shiftKey && key.startsWith('Arrow') && 文字編集 !== (欄 ?? td)) {
            const 横の差 = key === 'ArrowLeft' ? -1 : key === 'ArrowRight' ? 1 : 0;
            if (横の差 < 0 && !横(td, -1)) {
                止める();
                選ぶ(tr, false, false);
                番号へ(tr);
                文字編集 = null;
            } else {
                動く(横の差 ? 横(td, 横の差) : 縦(td, key === 'ArrowUp' ? -1 : 1));
            }
        }
    });
    return { 今のセル, セルへ };
}
const 列名 = 列 => 列.displayName ?? 列.name;
/**
 * 結果の表。変更(rows.js の 行の変更)を渡すと編集できる。主キー は列の名前の組。
 * 返り値の 描く() は、変更をためた後の描き直しに使う。
 */
export function 表(列々, 行々, { 変更, 変わった, 保存, 主キー = new Set(), 補足 = '', 全体, 見せる, 可能 } = {}) {
    let 言葉 = '';
    let 並び = null;
    let 上限 = 一度に描く行数;
    let 続きの印 = 補足;
    // 選んだ行。描き直しても残るように、行の値そのもので覚える。
    const 選択 = new Set();
    let 起点 = null;
    const 頭 = 要素('thead');
    const 体 = 要素('tbody');
    const 枠の表 = 要素('table', {}, 頭, 体);
    const 幅 = 列幅(枠の表);
    const 取り消し方 = new WeakMap();
    const 消し方 = new WeakMap();
    const trの行 = new WeakMap();
    // 戻した後は描き直し、元のセル(別のタブから来たときは先頭の行)へ移る。
    const 履歴 = 変更 && new 行の履歴(変更, 全体, { 見せる, 可能, 後で: () => {
        const 中 = 体.contains(document.activeElement);
        const 番 = 中 ? document.activeElement.closest('tr').sectionRowIndex : 0;
        const 位置 = 中 ? 移動.今のセル() : null;
        変わった?.();
        描く();
        if (位置) 移動.セルへ(位置);
        else 体.rows[Math.min(番, 体.rows.length - 1)]?.querySelector('.行番号')?.focus();
    } });
    const 移動 = セル移動(体, {
        取り消す: 欄 => 取り消し方.get(欄)?.(),
        行を消す: 変更 && (tr々 => {
            const 行 = trの行.get(tr々[0]);
            履歴.削除(選択.has(行) ? 選択 : new Set([行]));
            変わった?.();
            描く();
        }),
        履歴操作: 履歴 && (再実行 => 履歴.反映(再実行)),
        保存, 選ぶ, 解く: () => { if (選択.size > 0) { 選択.clear(); 選択を見せる(); } }, 選んだ行: () => [...体.rows].filter(tr => 選択.has(trの行.get(tr)))
    });
    const 件数 = 要素('span.薄い');
    const 続き = ボタン('さらに表示', () => { 上限 += 一度に描く行数; 描く(); }, '控えめ');
    const 今の行々 = () => [...絞り込み(変更 ? 変更.値 : 行々, 列々, 言葉, 並び).map(({ 行 }) => 行), ...変更?.足す ?? []];
    const コピーする行々 = () => 選択.size > 0 ? 今の行々().filter(行 => 選択.has(行)) : 今の行々();
    const 道具 = 要素('div.道具', {},
        要素('input', { type: 'search', placeholder: '表示中の行を絞り込む', 'aria-label': '表示中の行を絞り込む', oninput: 出来事 => { 言葉 = 出来事.target.value; 描く(); } }),
        ボタン('コピー（TSV）', () => IDE('copy', { text: 行からTSV(コピーする行々(), 列々) }), '控えめ'), 件数);

    function 数を出す() {
        const 全部 = 変更 ? 変更.値.length : 行々.length;
        const 出す = 絞り込み(変更 ? 変更.値 : 行々, 列々, 言葉, 並び).length;
        件数.textContent = `${数(出す)} 行` + (出す !== 全部 ? ` / ${数(全部)} 行` : '') + 続きの印 + (選択.size > 0 ? `・${数(選択.size)} 行を選択中` : '');
    }
    function 選択を見せる() {
        for (const tr of 体.rows) {
            const 選んだか = 選択.has(trの行.get(tr));
            tr.classList.toggle('選択行', 選んだか);
            tr.querySelector('.行番号')?.setAttribute('aria-selected', String(選んだか));
        }
        数を出す();
    }
    function 選ぶ(tr, 範囲, 追加) {
        const 行 = trの行.get(tr);
        const 並んだ = [...体.rows].map(項目 => trの行.get(項目)).filter(Boolean);
        if (!行 && !範囲) {
            return;
        }
        if (!追加) {
            選択.clear();
        }
        if (範囲 && 並んだ.includes(起点)) {
            const [始め, 終わり] = [並んだ.indexOf(起点), 行 ? 並んだ.indexOf(行) : 並んだ.length - 1].sort((左, 右) => 左 - 右);
            並んだ.slice(始め, 終わり + 1).forEach(項目 => 選択.add(項目));
        } else {
            起点 = 行;
            if (!追加 || !選択.delete(行)) {
                選択.add(行);
            }
        }
        選択を見せる();
    }
    体.addEventListener('copy', 出来事 => {
        if (出来事.target.closest?.('.行番号') && 選択.size > 0) {
            出来事.preventDefault();
            出来事.clipboardData.setData('text/plain', 行からTSV(コピーする行々(), 列々, false));
        }
    });
    体.addEventListener('paste', 出来事 => {
        const 元の文 = 出来事.clipboardData?.getData('text/plain');
        const tr = 出来事.target.closest?.('tr');
        if (!変更 || !元の文 || !tr) {
            return;
        }
        // 表計算ソフトは、セル1つでも最後に改行を付ける。
        const 文 = 元の文.replace(/\r?\n$/, '');
        if (出来事.target.closest('.行番号') || (tr.classList.contains('新規') && /[\t\r\n]/.test(文))) {
            出来事.preventDefault();
            履歴.追加(TSVから行(元の文, 列々));
            変わった?.();
            描く();
            移動.セルへ({ 行: 体.rows.length - 1, 列: 0 });
        } else if (文 !== 元の文 && 出来事.target.tagName === 'TEXTAREA') {
            出来事.preventDefault();
            出来事.target.setRangeText(文, 出来事.target.selectionStart, 出来事.target.selectionEnd, 'end');
            出来事.target.dispatchEvent(new Event('input', { bubbles: true }));
        }
    });

    function 入力欄(行, 列, 直した, { 空 = false, 印 = () => [], 追加か = false } = {}) {
        // 文字の列は改行を持てるので、複数行の欄にする。
        const 欄 = 要素((文字列か(列) || 表示値(行[列.name]).includes('\n') ? 'textarea' : 'input') + '.入力', { 'aria-label': 列名(列), spellcheck: false });
        const td = 要素('td.編集.セル', {}, 欄);
        const 見せる = () => {
            const 値 = 行[列.name];
            欄.value = 表示値(値);
            欄.placeholder = 空 || (値 !== null && 値 !== undefined) ? '' : 追加か && 列.isNullable === false ? '必須' : 'NULL';
            if (欄.rows !== undefined) {
                欄.rows = Math.min(4, 表示値(値).split('\n').length);
            }
        };
        const 印を付ける = () => {
            const 付ける = 印();
            for (const 組 of ['変更', '競合']) {
                欄.classList[付ける.includes(組) ? 'add' : 'remove'](組);
            }
        };
        const 調べる = () => {
            const 問題 = 値の問題(行[列.name], 列);
            欄.setAttribute('aria-invalid', String(Boolean(問題)));
            欄.title = 問題 ?? '';
        };
        const 受ける = 値 => {
            if (!同じ値か(行[列.name], 値)) {
                空 = false;
                直した(値, 始め);
                印を付ける();
                変わった?.();
            }
        };
        const 決める = 値 => {
            受ける(値);
            見せる();
            調べる();
        };
        const 書いた値 = () => {
            // 入力欄は改行を LF にそろえる。直していない値と、元が CRLF の値は、元の改行を保つ。
            const 今 = 表示値(行[列.name]);
            const 文 = 欄.value;
            return 今.replace(/\r\n?/g, '\n') === 文 ? 行[列.name] ?? 入力値(文, 列) : 入力値(今.includes('\r\n') ? 文.replace(/\n/g, '\r\n') : 文, 列);
        };
        let 触った = false;
        欄.addEventListener('input', () => { 触った = true; 受ける(書いた値()); });
        欄.addEventListener('change', () => { if (触った) { 触った = false; 決める(書いた値()); } });
        欄.addEventListener('keydown', 出来事 => {
            if (出来事.ctrlKey && 出来事.key === '0') {
                出来事.preventDefault();
                決める(null);
            }
        });
        let 始め = null;
        欄.addEventListener('focus', () => { 始め = { 値: 行[列.name] }; });
        取り消し方.set(欄, () => {
            触った = false;
            決める(始め ? 始め.値 : 行[列.name]);
            // 何も入っていない追加行は残さない。
            const tr = 欄.closest('tr');
            if (追加か && !空 && 変更.足す.includes(行) && 列々.every(({ name }) => 行[name] === null || 行[name] === undefined)) {
                消し方.get(tr)?.();
                変わった?.();
                描く();
            }
        });
        const 補助 = [];
        if (日付か(列)) {
            const 選ぶ欄 = 要素('input.補助', { type: 'date', tabIndex: -1, 'aria-label': 列名(列) + ' の日付を選ぶ', title: '日付を選ぶ' });
            選ぶ欄.addEventListener('focus', () => { 選ぶ欄.value = 表示値(行[列.name]).slice(0, 10); });
            選ぶ欄.addEventListener('change', () => {
                if (選ぶ欄.value) {
                    const 時刻 = 型名(列) === 'DateOnly' ? '' : 表示値(行[列.name]).slice(10) || (型名(列) === 'DateTimeOffset' ? 'T00:00:00+00:00' : 'T00:00:00');
                    決める(選ぶ欄.value + 時刻);
                    欄.focus();
                }
            });
            補助.push(選ぶ欄);
        }
        if (列.isNullable !== false && !主キー.has(列.name)) {
            const NULLにする = 要素('button.補助', { type: 'button', tabIndex: -1, title: 'NULL にする（Ctrl+0）' }, 'NULL');
            NULLにする.addEventListener('mousedown', 出来事 => 出来事.preventDefault());
            NULLにする.addEventListener('click', () => { 決める(null); 欄.focus(); });
            補助.push(NULLにする);
        }
        if (補助.length > 0) {
            td.classList.add('補助つき');
            td.append(要素('span.補助枠', {}, 補助));
        }
        見せる();
        if (!空) {
            印を付ける();
            if (追加か || 印().length > 0) {
                調べる();
            }
        }
        return td;
    }
    const 行番号 = (文, 題 = 'クリックで行を選ぶ。Shift で範囲、Ctrl で追加、Ctrl+C でコピー' + (変更 ? '、Delete で削除' : '')) => 要素('td.行番号', { tabIndex: -1, title: 題 }, 文);
    // 追加する行。末尾の空の行は、値が入った時点で追加分になり、その下に次の空の行を足す。
    function 追加行(行, 空 = false) {
        const 操作 = 要素('td');
        const 頭の欄 = 空 ? 行番号('＊', 'この行に値を入れると、行が追加されます（Ctrl+Enter でここへ移る）') : 行番号('＋');
        const tr = 要素(空 ? 'tr.新規' : 'tr.追加');
        const 追加分にする = () => {
            const 消す = () => 履歴.削除(new Set([行]));
            消し方.set(tr, 消す);
            trの行.set(tr, 行);
            操作.replaceChildren(ボタン('取り消す', () => { 消す(); 変わった?.(); 描く(); }, '控えめ'));
        };
        const 直す = (名, 値, 単位) => {
            if (!空) return 履歴.セル(行, 名, 値, undefined, 単位);
            if (空) {
                空 = false;
                履歴.新規(行, 名, 値, 単位);
                tr.classList.remove('新規');
                tr.classList.add('追加');
                頭の欄.textContent = '＋';
                頭の欄.title = '保存すると追加される行';
                追加分にする();
                体.append(追加行(空の値(), true));
            }
        };
        if (!空) {
            追加分にする();
        }
        tr.append(頭の欄, ...列々.map(列 => 入力欄(行, 列, (値, 単位) => 直す(列.name, 値, 単位), { 空, 追加か: true })), 操作);
        return tr;
    }
    const 空の値 = () => Object.fromEntries(列々.map(列 => [列.name, null]));
    function 値の欄(値, 列) {
        const 無い = 値 === null || 値 === undefined;
        const 文 = 無い ? 'NULL' : 表示値(値);
        return 要素('td.セル' + (無い ? '.無' : !変更 && (数値か(値) || 数の列か(列)) ? '.数' : ''), { title: 文, tabIndex: -1 }, 文);
    }
    function 見出し(列, 番号) {
        const 型 = 短い型(列);
        const 主 = 主キー.has(列.name);
        const 説明 = [列名(列), 型 && '型: ' + 型, 主 && '主キー', 列.isNullable === false ? 'NULL 不可' : 列.isNullable && 'NULL 可', 'クリックで並べ替え'].filter(Boolean).join('\n');
        return 要素('th.並べ替え', {
            title: 説明, tabIndex: 0,
            'aria-sort': 並び?.列 === 列.name ? (並び.降順 ? 'descending' : 'ascending') : 'none',
            onclick: () => { 並び = 並び?.列 === 列.name ? (並び.降順 ? null : { 列: 列.name, 降順: true }) : { 列: 列.name, 降順: false }; 描く(); }
        }, 主 && 要素('span', { role: 'img', 'aria-label': '主キー' }, アイコン('主キー')), 列名(列), 並び?.列 === 列.name ? (並び.降順 ? ' ▼' : ' ▲') : '', 型 && 要素('small.薄い', {}, 型), 幅.つまみ(番号 + 1));
    }
    function 描く() {
        入れ替え(頭, 要素('tr', {}, 要素('th.行番号', { title: '全行選択', onclick: () => {
            選択.clear();
            今の行々().forEach(行 => 選択.add(行));
            起点 = 選択.values().next().value ?? null;
            選択を見せる();
            if (起点) 体.rows[0]?.querySelector('.行番号')?.focus();
        } }, 要素('button.控えめ', { type: 'button', 'aria-label': '全行選択' }, '◢')), 列々.map(見出し), 変更 && 要素('th', { 'aria-label': '行の操作' })));
        const 出す = 絞り込み(変更 ? 変更.値 : 行々, 列々, 言葉, 並び);
        const 部品 = document.createDocumentFragment();
        for (const [順, { 行, 位置 }] of 出す.slice(0, 上限).entries()) {
            const 消す = 変更?.消す.has(位置);
            const 切り替える = () => 履歴.削除(new Set([行]));
            const 印 = 列 => [変更.違うか(位置, 列.name) && '変更', 変更.競合.some(項目 => 項目.種類 === '値' && 項目.位置 === 位置 && 項目.列 === 列.name) && '競合'].filter(Boolean);
            const tr = 要素('tr' + (消す ? '.削除' : ''), {}, 行番号(String(順 + 1)),
                列々.map(列 => !変更 || 消す ? 値の欄(行[列.name], 列) : 入力欄(行, 列, (値, 単位) => 履歴.セル(行, 列.name, 値, 位置, 単位), { 印: () => 印(列) })),
                変更 && 要素('td', {}, ボタン(消す ? '戻す' : '削除', () => { 切り替える(); 変わった?.(); 描く(); }, '控えめ')));
            trの行.set(tr, 行);
            消し方.set(tr, 切り替える);
            部品.append(tr);
        }
        if (変更) {
            部品.append(...変更.足す.map(行 => 追加行(行)), 追加行(空の値(), true));
        }
        入れ替え(体, 部品);
        幅.当て直す();
        const ある = new Set([...変更 ? [...変更.値, ...変更.足す] : 行々]);
        [...選択].filter(行 => !ある.has(行)).forEach(行 => 選択.delete(行));
        if (選択.size > 0) {
            選択を見せる();
        } else {
            数を出す();
        }
        続き.hidden = 出す.length <= 上限;
    }
    描く();
    const 外枠 = 要素('div.表枠', {}, 枠の表);
    文字倍率(外枠, 枠の表);
    return { 場所: 要素('div', {}, 道具, 外枠, 続き), 道具, 描く, 捨てる: () => 履歴?.捨てる(), 誤りへ: () => { const 欄 = 体.querySelector('[aria-invalid="true"]'); 欄?.focus(); 欄?.scrollIntoView({ block: 'nearest', inline: 'nearest' }); return Boolean(欄); }, 補足を変える: 文 => { 続きの印 = 文; 上限 = Math.max(上限, 変更?.値.length ?? 0); }, ...移動 };
}
/** 編集しない一覧。列は { 名, 値(行), 組 } で指定する。 */
export function 一覧(列々, 行々, { 選ぶ, 空 = 'ありません。' } = {}) {
    if (行々.length === 0) {
        return 要素('p.薄い', {}, 空);
    }
    const 枠の表 = 要素('table');
    const 幅 = 列幅(枠の表);
    // 選んだ行に印を付ける。右に出す中身では、名前を見出しとして繰り返さない。
    const 開く = ({ currentTarget }, 行) => {
        枠の表.querySelector('.選択行')?.classList.remove('選択行');
        currentTarget.classList.add('選択行');
        選ぶ(行);
    };
    枠の表.append(
        要素('thead', {}, 要素('tr', {}, 列々.map((列, 番号) => 要素('th', {}, 列.名, 幅.つまみ(番号))))),
        要素('tbody', {}, 行々.map(行 => 要素('tr' + (選ぶ ? '.選べる' : ''), 選ぶ ? { tabIndex: 0, onclick: 出来事 => 開く(出来事, 行), onkeydown: 出来事 => { if (出来事.key === 'Enter') { 開く(出来事, 行); } } } : {},
            列々.map(列 => {
                const 値 = 列.値(行);
                return 要素('td' + (列.組 ? '.' + 列.組 : typeof 値 === 'number' ? '.数' : ''), typeof 値 === 'string' ? { title: 値 } : {}, typeof 値 === 'number' ? 数(値) : 値 ?? '');
            })))));
    return 要素('div.表枠', {}, 枠の表);
}
export { 文字列か };

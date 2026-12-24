import { 要素, ボタン, 入れ替え, 数 } from './dom.js';
import { 表示値, 入力値, 絞り込み, 行からTSV, 数値か, 文字列か } from './rows.js';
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
 * 結果の表。変更(rows.js の 行の変更)を渡すと編集できる。
 * 返り値の 描く() は、変更をためた後の描き直しに使う。
 */
export function 表(列々, 行々, { 変更, 変わった, 補足 = '' } = {}) {
    let 言葉 = '';
    let 並び = null;
    let 上限 = 一度に描く行数;
    const 頭 = 要素('thead');
    const 体 = 要素('tbody');
    const 枠の表 = 要素('table', {}, 頭, 体);
    const 幅 = 列幅(枠の表);
    const 件数 = 要素('span.薄い');
    const 続き = ボタン('さらに表示', () => { 上限 += 一度に描く行数; 描く(); }, '控えめ');
    const 道具 = 要素('div.道具', {},
        要素('input', { type: 'search', placeholder: '表示中の行を絞り込む', 'aria-label': '表示中の行を絞り込む', oninput: 出来事 => { 言葉 = 出来事.target.value; 描く(); } }),
        ボタン('コピー（TSV）', () => IDE('copy', { text: 行からTSV(絞り込み(行々, 列々, 言葉, 並び).map(({ 行 }) => 行), 列々) }), '控えめ'), 件数);

    function 入力欄(行, 列, 直した) {
        const 欄 = 要素('input', { value: 表示値(行[列.name]), placeholder: 行[列.name] === null || 行[列.name] === undefined ? 'NULL' : '', 'aria-label': 列.name });
        const 決める = 値 => {
            直した(値);
            欄.value = 表示値(値);
            欄.placeholder = 値 === null ? 'NULL' : '';
            欄.classList.add('変更');
            変わった?.();
        };
        欄.addEventListener('change', () => 決める(入力値(欄.value, 列)));
        欄.addEventListener('keydown', 出来事 => {
            if (出来事.ctrlKey && 出来事.key === '0') {
                出来事.preventDefault();
                決める(null);
            }
        });
        return 要素('td.編集', {}, 欄);
    }
    function 値の欄(値) {
        const 無い = 値 === null || 値 === undefined;
        const 文 = 無い ? 'NULL' : 表示値(値);
        return 要素('td' + (無い ? '.無' : 数値か(値) ? '.数' : ''), { title: 文 }, 文);
    }
    function 描く() {
        入れ替え(頭, 要素('tr', {}, 列々.map((列, 番号) => 要素('th.並べ替え', {
            title: (列.type ?? '') + (列.isNullable === false ? '（必須）' : ''), tabIndex: 0,
            'aria-sort': 並び?.列 === 列.name ? (並び.降順 ? 'descending' : 'ascending') : 'none',
            onclick: () => { 並び = 並び?.列 === 列.name ? (並び.降順 ? null : { 列: 列.name, 降順: true }) : { 列: 列.name, 降順: false }; 描く(); }
        }, 列.displayName ?? 列.name, 並び?.列 === 列.name ? (並び.降順 ? ' ▼' : ' ▲') : '', 幅.つまみ(番号))), 変更 && 要素('th', {}, '操作')));
        const 出す = 絞り込み(変更 ? 変更.値 : 行々, 列々, 言葉, 並び);
        const 部品 = document.createDocumentFragment();
        for (const [順, 行] of (変更?.足す ?? []).entries()) {
            部品.append(要素('tr.追加', {}, 列々.map(列 => 入力欄(行, 列, 値 => { 行[列.name] = 値; })),
                要素('td', {}, ボタン('取り消す', () => { 変更.足す.splice(順, 1); 変わった?.(); 描く(); }, '控えめ'))));
        }
        for (const { 行, 位置 } of 出す.slice(0, 上限)) {
            const 消す = 変更?.消す.has(位置);
            部品.append(要素('tr' + (消す ? '.削除' : ''), {},
                列々.map(列 => 変更 && !消す ? 入力欄(行, 列, 値 => 変更.直す(位置, 列.name, 値)) : 値の欄(行[列.name])),
                変更 && 要素('td', {}, ボタン(消す ? '戻す' : '削除', () => { 変更.消すか切り替える(位置); 変わった?.(); 描く(); }, '控えめ'))));
        }
        入れ替え(体, 部品);
        幅.当て直す();
        件数.textContent = `${数(出す.length)} 行` + (出す.length !== 行々.length ? ` / ${数(行々.length)} 行` : '') + 補足;
        続き.hidden = 出す.length <= 上限;
    }
    描く();
    return { 場所: 要素('div', {}, 道具, 要素('div.表枠', {}, 枠の表), 続き), 描く };
}
/** 編集しない一覧。列は { 名, 値(行), 組 } で指定する。 */
export function 一覧(列々, 行々, { 選ぶ, 空 = 'ありません。' } = {}) {
    if (行々.length === 0) {
        return 要素('p.薄い', {}, 空);
    }
    const 枠の表 = 要素('table');
    const 幅 = 列幅(枠の表);
    枠の表.append(
        要素('thead', {}, 要素('tr', {}, 列々.map((列, 番号) => 要素('th', {}, 列.名, 幅.つまみ(番号))))),
        要素('tbody', {}, 行々.map(行 => 要素('tr' + (選ぶ ? '.選べる' : ''), 選ぶ ? { tabIndex: 0, onclick: () => 選ぶ(行), onkeydown: 出来事 => { if (出来事.key === 'Enter') { 選ぶ(行); } } } : {},
            列々.map(列 => {
                const 値 = 列.値(行);
                return 要素('td' + (列.組 ? '.' + 列.組 : typeof 値 === 'number' ? '.数' : ''), typeof 値 === 'string' ? { title: 値 } : {}, typeof 値 === 'number' ? 数(値) : 値 ?? '');
            })))));
    return 要素('div.表枠', {}, 枠の表);
}
export { 文字列か };

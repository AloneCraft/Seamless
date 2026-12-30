import { 文字倍率, 要素, ボタン, 入れ替え, 作業欄, 確認, 数 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 実行結果 } from './data.js';
import { 計画を表示, 段階比較を表示, 判断を表示 } from './plan.js';

/** 文の中の位置を、1から数えた行と桁にする。 */
export function 行と桁(文, 位置) {
    const 前 = 文.slice(0, 位置).split('\n');
    return { 行: 前.length, 桁: 前.at(-1).length + 1 };
}

export function 一致位置(本文, 語, 始, 終, 逆) {
    if (!語) return -1;
    const 位置 = 逆 ? (始 < 語.length ? -1 : 本文.lastIndexOf(語, 始 - 語.length)) : 本文.indexOf(語, 終);
    return 位置 >= 0 ? 位置 : 逆 ? 本文.lastIndexOf(語) : 本文.indexOf(語);
}
async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 結果 = 要素('div');
    const 文 = 要素('textarea.コード', { spellcheck: false, 'aria-label': 'クエリ', placeholder: 'q.商品.Where(p=>p.価格>100)' });
    文字倍率(文);
    文.wrap = 'off';
    const 行番号 = 要素('pre.クエリ行', { 'aria-hidden': 'true' });
    const 位置 = 要素('span.薄い');
    const 更新 = () => {
        const { 行, 桁 } = 行と桁(文.value, 文.selectionStart);
        位置.textContent = 行 + ' 行 ' + 桁 + ' 桁';
        const 行数 = 文.value.split('\n').length;
        if (行番号.childElementCount !== 行数) {
            行番号.replaceChildren(...Array.from({ length: 行数 }, (_, i) => 要素('div', {}, String(i + 1))));
        }
        行番号.scrollTop = 文.scrollTop;
    };
    for (const 種 of ['input', 'selectionchange', 'scroll']) 文.addEventListener(種, 更新);
    文.addEventListener('wheel', () => { 行番号.style.fontSize = 文.style.fontSize; });
    更新();
    const 言語 = 要素('select', { 'aria-label': '書き方' }, 要素('option', { value: 'cs' }, 'C#'), 要素('option', { value: 'rel' }, '関係代数（.rel）'));
    const 計画も = 要素('input', { type: 'checkbox' });
    const 段階も = 要素('input', { type: 'checkbox' });
    const 実行ボタン = ボタン('実行', 実行);
    実行ボタン.title = '実行（Ctrl+Enter）';
    const 語 = 要素('input', { placeholder: '検索', 'aria-label': '検索する文字列' });
    const 置換 = 要素('input', { placeholder: '置換後', 'aria-label': '置換後の文字列' });
    const 状態 = 要素('span', { role: 'status' });
    const 閉じる = () => { 検索欄.hidden = true; 文.focus(); };
    function 探す(逆 = false) {
        const 始 = 一致位置(文.value, 語.value, 文.selectionStart, 文.selectionEnd, 逆);
        状態.textContent = 始 < 0 ? '一致なし' : '';
        if (始 < 0) return;
        文.focus();
        文.setSelectionRange(始, 始 + 語.value.length);
        文.scrollTop = Math.max(0, (行と桁(文.value, 始).行 - 1) * parseFloat(getComputedStyle(文).lineHeight) - 文.clientHeight / 2);
        更新();
    }
    function 置き換える(全て) {
        if (!語.value || !文.value.includes(語.value) || (!全て && 文.value.slice(文.selectionStart, 文.selectionEnd) !== 語.value)) return 探す();
        const 値 = 全て ? 文.value.replaceAll(語.value, () => 置換.value) : 置換.value;
        文.focus();
        if (全て) 文.select();
        if (!document.execCommand(値 ? 'insertText' : 'delete', false, 値)) {
            状態.textContent = 'この環境では置換できません。';
            return;
        }
        更新();
        if (!全て) 探す();
    }
    const 検索欄 = 要素('div.道具', { hidden: true }, 語, ボタン('前へ', () => 探す(true)), ボタン('次へ', () => 探す()), 置換, ボタン('置換', () => 置き換える(false)), ボタン('すべて置換', () => 置き換える(true)), 状態, ボタン('閉じる', 閉じる));
    語.addEventListener('input', () => { 状態.textContent = ''; });
    function 検索キー(出来事) {
        if (出来事.isComposing || 出来事.keyCode === 229) return;
        const キー = 出来事.key.toLowerCase();
        if ((出来事.ctrlKey || 出来事.metaKey) && ['f', 'h'].includes(キー)) {
            const 選択 = 文.value.slice(文.selectionStart, 文.selectionEnd);
            if (選択 && !選択.includes('\n')) 語.value = 選択;
            検索欄.hidden = false;
            状態.textContent = '';
            const 入力 = キー === 'h' && 語.value ? 置換 : 語;
            入力.focus();
            入力.select();
        } else if (検索欄.hidden) return;
        else if (キー === 'escape') 閉じる();
        else if (キー === 'f3' || (キー === 'enter' && 出来事.target === 語)) 探す(出来事.shiftKey);
        else if (キー === 'enter' && 出来事.target === 置換) 置き換える(false);
        else return;
        出来事.preventDefault();
        出来事.stopPropagation();
    }
    検索欄.addEventListener('keydown', 検索キー);
    文.addEventListener('keydown', 出来事 => {
        検索キー(出来事);
        if (出来事.defaultPrevented) return;
        if (出来事.isComposing || 出来事.keyCode === 229) return;
        if (出来事.ctrlKey && 出来事.key === 'Enter') {
            出来事.preventDefault();
            実行();
            return;
        }
        if (出来事.ctrlKey || 出来事.metaKey || 出来事.altKey) return;
        const 編集 = 字下げ(文.value, 文.selectionStart, 文.selectionEnd, 出来事.key, 出来事.shiftKey);
        if (!編集) return;
        出来事.preventDefault();
        文.setSelectionRange(編集.始, 編集.終);
        if (!document.execCommand(編集.挿入 ? 'insertText' : 'delete', false, 編集.挿入)) {
            作業.場所.textContent = 'この環境では字下げを適用できません。';
            return;
        }
        文.setSelectionRange(編集.選択始, 編集.選択終);
        更新();
    });
    入れ替え(場所, 要素('div.道具', {}, 実行ボタン, 言語, 要素('label', {}, 計画も, ' 計画を出す'), 要素('label', {}, 段階も, ' 最適化の段階を比べる'), 要素('span.薄い', {}, 'q は DB を表します'), 位置), 検索欄, 要素('div.クエリ入力', {}, 行番号, 文), 作業.場所, 結果);
    async function 実行() {
        if (実行ボタン.disabled || !文.value.trim()) {
            return;
        }
        const 送った文 = 文.value;
        const 条件 = { code: 送った文, isRelational: 言語.value === 'rel', includePlan: 計画も.checked, ...段階も.checked ? { optimizationStages: [0, 1, 2, 3] } : {} };
        実行ボタン.disabled = true;
        const 開始 = performance.now();
        const 受けた = await 作業.実行('実行しています。', async 残り => {
            const DB = await 文脈.DB();
            return 文脈.要求('executeAdHocQuery', { database: DB.name, expectedVersion: DB.version, ...条件 }, { ...残り, 長い: true });
        }, { 中止できる: true });
        実行ボタン.disabled = false;
        if (!受けた) {
            入れ替え(結果);
            return;
        }
        // 同じ誤りが、生成したコードの位置でも報告される。入力した文の分だけを出す。
        const 自分の = 受けた.diagnostics.filter(項目 => !項目.path || /^Query\.(cs|rel)$/.test(項目.path));
        const 問題 = 自分の.length > 0 ? 自分の : 受けた.diagnostics;
        入れ替え(結果, 問題.length > 0 && 一覧([{ 名: '場所', 値: 項目 => 場所の釦(項目, 送った文) }, { 名: '種類', 値: 項目 => ({ Error: '誤り', Warning: '警告' }[項目.severity] ?? 項目.severity) }, { 名: '番号', 値: 項目 => 項目.code }, { 名: '内容', 値: 項目 => 項目.message }], 問題),
            受けた.result && [要素('p.薄い', {}, `${数(Math.round(performance.now() - 開始))} ミリ秒`), 実行結果(受けた.result)], 受けた.plan && [要素('h2', {}, '実行計画'), 計画を表示(受けた.plan)], 判断を表示(受けた.optimizationDecisions), 段階比較を表示(受けた.optimizationComparison));
    }
    /** 押すと、クエリの中の誤りの所を選ぶ。 */
    function 場所の釦({ path, start, length }, 送った文) {
        if (!/^Query\.(cs|rel)$/.test(path ?? '')) {
            return '';
        }
        const { 行, 桁 } = 行と桁(送った文, start);
        return 要素('button.リンク', { type: 'button', title: '誤りの所を選ぶ', onclick: () => {
            文.focus();
            // 直した後は位置が違うので、同じ文のときだけ選ぶ。
            if (文.value === 送った文) {
                文.setSelectionRange(start, start + Math.max(length, 1));
            }
        } }, `${行} 行 ${桁} 桁`);
    }
    async function 受け取る({ code, relational, run }) {
        if (code === undefined) {
            return;
        }
        文.value = code;
        更新();
        言語.value = relational ? 'rel' : 'cs';
        if (run && (文脈.対象 !== 'production' || await 確認('運用用で実行します', 要素('p', {}, 'エディターの選択範囲を、運用中の DB で実行します。'), [{ 文: '運用用で実行', 値: true, 組: '危険' }], 文脈.対象名))) {
            await 実行();
        }
    }
    await 受け取る(引数);
    return { 受け取る };
}
export const 画面 = { クエリ: { 題: () => 'クエリ', 一つだけ: true, 描く } };
export function 字下げ(文, 始, 終, キー, 戻す) {
    const 頭 = 文.slice(0, 始).lastIndexOf('\n') + 1;
    const 前 = 文.slice(頭, 始);
    if (キー === 'Enter') {
        const 挿入 = '\n' + 前.match(/^[ \t]*/)[0] + (/[{[(]\s*$/.test(前) ? '    ' : '');
        return { 始, 終, 挿入, 選択始: 始 + 挿入.length, 選択終: 始 + 挿入.length };
    }
    if (キー !== 'Tab') return null;
    if (始 === 終 && !戻す) {
        const 挿入 = ' '.repeat(4 - 前.length % 4);
        return { 始, 終, 挿入, 選択始: 始 + 挿入.length, 選択終: 始 + 挿入.length };
    }
    const 末尾 = 文.indexOf('\n', 終 > 始 ? 終 - 1 : 終);
    const 端 = 末尾 < 0 ? 文.length : 末尾;
    const 元 = 文.slice(頭, 端);
    const 挿入 = 戻す ? 元.replace(/^(?: {1,4}|\t)/gm, '') : 元.replace(/^/gm, '    ');
    if (元 === 挿入) return null;
    const 位置 = Math.max(頭, 始 + 挿入.length - 元.length);
    return { 始: 頭, 終: 端, 挿入, 選択始: 始 === 終 ? 位置 : 頭, 選択終: 始 === 終 ? 位置 : 頭 + 挿入.length };
}

import { 要素, ボタン, 入れ替え, 作業欄, 確認, 数 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 実行結果 } from './data.js';
import { 計画を表示, 段階比較を表示, 判断を表示 } from './plan.js';

/** 文の中の位置を、1から数えた行と桁にする。 */
export function 行と桁(文, 位置) {
    const 前 = 文.slice(0, 位置).split('\n');
    return { 行: 前.length, 桁: 前.at(-1).length + 1 };
}

async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 結果 = 要素('div');
    const 文 = 要素('textarea.コード', { spellcheck: false, 'aria-label': 'クエリ', placeholder: 'q.商品.Where(p=>p.価格>100)' });
    const 言語 = 要素('select', { 'aria-label': '書き方' }, 要素('option', { value: 'cs' }, 'C#'), 要素('option', { value: 'rel' }, '関係代数（.rel）'));
    const 計画も = 要素('input', { type: 'checkbox' });
    const 段階も = 要素('input', { type: 'checkbox' });
    const 実行ボタン = ボタン('実行', 実行);
    実行ボタン.title = '実行（Ctrl+Enter）';
    文.addEventListener('keydown', 出来事 => {
        if (出来事.ctrlKey && 出来事.key === 'Enter') {
            出来事.preventDefault();
            実行();
        }
    });
    入れ替え(場所, 要素('div.道具', {}, 実行ボタン, 言語, 要素('label', {}, 計画も, ' 計画を出す'), 要素('label', {}, 段階も, ' 最適化の段階を比べる'), 要素('span.薄い', {}, 'q は DB を表します')), 文, 作業.場所, 結果);
    async function 実行() {
        if (実行ボタン.disabled || !文.value.trim()) {
            return;
        }
        実行ボタン.disabled = true;
        const 開始 = performance.now();
        const 受けた = await 作業.実行('実行しています。', async 残り => {
            const DB = await 文脈.DB();
            return 文脈.要求('executeAdHocQuery', { database: DB.name, expectedVersion: DB.version, code: 文.value, isRelational: 言語.value === 'rel', includePlan: 計画も.checked, ...段階も.checked ? { optimizationStages: [0, 1, 2, 3] } : {} }, { ...残り, 長い: true });
        }, { 中止できる: true });
        実行ボタン.disabled = false;
        if (!受けた) {
            入れ替え(結果);
            return;
        }
        const 送った文 = 文.value;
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
        言語.value = relational ? 'rel' : 'cs';
        if (run && (文脈.対象 !== 'production' || await 確認('運用用で実行します', 要素('p', {}, 'エディターの選択範囲を、運用中の DB で実行します。'), [{ 文: '運用用で実行', 値: true, 組: '危険' }], 文脈.対象名))) {
            await 実行();
        }
    }
    await 受け取る(引数);
    return { 受け取る };
}
export const 画面 = { クエリ: { 題: () => 'クエリ', 一つだけ: true, 描く } };

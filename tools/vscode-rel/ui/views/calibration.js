import { 要素, ボタン, 入れ替え, 作業欄, 数 } from '../dom.js';
import { 説明 } from './plan.js';

/** DB の校正の設定。自動校正の入り切りと、メモリを節約する方式で許す遅れを別々に保存する。 */
async function 校正を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const DB = await 文脈.DB();
    let 直した = () => false;
    入れ替え(場所, 作業.場所, 下, 説明('使い方', '校正は、結合などの方式を実際に測り、次の実行で速い方式を選ぶための機能です。', '自動校正は、公開したクエリの結合を、ほかの処理がない時間に測ります。',
        '許す遅れは、保存した後の次の実行から使います。条件に合う校正があるときに、最も速い方式からの遅れがこの範囲に収まれば、メモリを節約する方式を選びます。', '個別の校正は「計測と段階比較」、結合方式の比較は「実行計画」で結合を選んで行います。'));
    async function 読む() {
        const 今 = await 作業.実行('設定を読んでいます。', 残り => 文脈.管理('readDatabaseCalibrationSettings', DB.id, 残り), { 読み: true });
        if (今) {
            出す(今);
        }
    }
    /** 片方だけを保存した後は、もう片方のまだ保存していない入力を残す。 */
    function 出す(設定, 入力 = {}) {
        const 自動 = 要素('input', { type: 'checkbox', checked: 設定.automaticCalibration, 'aria-label': '空き時間に自動校正する' });
        const 遅れ = 要素('input', { type: 'number', min: '0', step: '0.1', value: String(設定.maximumLowMemoryDelayPercent ?? ''), placeholder: '0', 'aria-label': '許す遅れ (%)' });
        async function 保存(変更, 文) {
            const 新しい = await 作業.実行('保存しています。', 残り => 文脈.管理('saveDatabaseCalibrationSettings', {
                databaseId: DB.id, expectedRevision: 設定.revision, maximumLowMemoryDelayPercent: 設定.maximumLowMemoryDelayPercent ?? 0, automaticCalibration: null, ...変更
            }, 残り), { 失敗: 誤り => 誤り.code === 'Conflict' ? { 操作々: [{ 文: '最新の設定を読む', 処理: 読む }] } : {} });
            if (新しい) {
                出す(新しい, 変更.automaticCalibration === undefined ? { 自動: 自動.checked } : { 遅れ: 遅れ.value });
                作業.知らせる(文, '良好');
            }
        }
        function 遅れを保存() {
            // 空欄は既定と同じ 0 にする。文字など、数にならない入力は送らない。
            const 値 = 遅れ.value === '' ? 0 : Number(遅れ.value);
            if (遅れ.validity?.badInput || !Number.isFinite(値) || 値 < 0) {
                作業.知らせる('許す遅れには、0 以上の数を入れてください。', '誤り');
                return undefined;
            }
            return 保存({ maximumLowMemoryDelayPercent: 値 }, '許す遅れを保存しました。次の実行から使います。');
        }
        const 遅れの元 = 遅れ.value;
        自動.checked = 入力.自動 ?? 自動.checked;
        遅れ.value = 入力.遅れ ?? 遅れ.value;
        直した = () => 自動.checked !== 設定.automaticCalibration || 遅れ.value !== 遅れの元;
        const 区切り = (文, 処理, 名, 欄) => [要素('label', {}, 名), 要素('div.道具', {}, 欄, Object.assign(ボタン('保存', 処理), { title: 文 }))];
        入れ替え(下, 要素('div.欄', {}, 区切り('自動校正の設定を保存', () => 保存({ automaticCalibration: 自動.checked }, '自動校正の設定を保存しました。'), '空き時間に自動校正する', 自動),
            区切り('許す遅れを保存', 遅れを保存, 'メモリを節約する方式で許す遅れ (%)', 遅れ)),
            要素('p.薄い', {}, 設定.maximumLowMemoryDelayPercent === null || 設定.maximumLowMemoryDelayPercent === undefined ? '今の許す遅れは、既定の 0% です。' : `今の許す遅れは、この DB の設定の ${数(設定.maximumLowMemoryDelayPercent)}% です。`));
    }
    await 読む();
    // 保存していない入力は消さない。設定がずれていれば、保存のときに分かる。
    return { 状態が変わった: async () => { if (!直した()) { await 読む(); } } };
}
export const 画面 = { 校正: { 題: () => '校正の設定', 描く: 校正を描く } };

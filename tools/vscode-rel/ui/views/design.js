import { 要素, 図形, ボタン, 入れ替え, 作業欄, 確認 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { 層に配置 } from '../layout.js';

const [表の幅, 行の高さ, 頭の高さ] = [210, 22, 30];
const 短い型 = 型 => 型.replaceAll('global::', '').replace(/^.*?([\w]+)(<.*>)?(\?)?$/, (_, 名, 中, 空) => 名 + (空 ?? ''));
/** Schema プロジェクトの表と外部キーを図にする。変更は C# のソースへ書き、DB へは F5 と公開で反映する。 */
async function 関係を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 面 = 要素('div.関係面');
    const 下 = 要素('div');
    let 図面 = null;
    let 位置 = new Map();
    入れ替え(場所, 要素('p', {}, '列を別の表へ引くと、外部キーを足せます。変更は Schema プロジェクトの C# に書きます。DB には、F5 と公開で反映します。'),
        要素('div.道具', {}, ボタン('外部キーを足す', () => 足す()), ボタン('読み直す', 読む, '控えめ')), 作業.場所, 要素('div.図枠', {}, 面), 下);
    async function 読む() {
        受ける(await 作業.実行('ソースを読んでいます。', 残り => 文脈.要求('schemaDiagram', undefined, 残り)));
    }
    async function 変える(変更, 文) {
        const 新しい = await 作業.実行(文, 残り => 文脈.要求('editSchemaDiagram', { revision: 図面.revision, ...変更 }, 残り));
        受ける(新しい);
        if (!新しい) {
            描く();
        }
    }
    function 受ける(新しい) {
        if (新しい) {
            図面 = 新しい;
            const 自動 = 層に配置(図面.tables.map(表 => ({ id: 表.path, 幅: 表の幅, 高さ: 高さ(表) })), 図面.tables.flatMap(表 => 表.relations.map(関係 => ({ from: 関係.referencedTable, to: 表.path }))), { 横間: 90, 縦間: 30 }).置き場;
            位置 = new Map(図面.tables.map(表 => [表.path, 表.x === null ? 自動.get(表.path) : { x: 表.x, y: 表.y }]));
            描く();
        }
    }
    const 高さ = 表 => 頭の高さ + 表.columns.length * 行の高さ + 2;
    function 描く() {
        const 線 = 図形('svg');
        const 箱々 = new Map();
        const 線を描く = () => {
            const 幅 = Math.max(...[...位置.values()].map(({ x }) => x + 表の幅), 300) + 40;
            const 縦 = Math.max(...図面.tables.map(表 => 位置.get(表.path).y + 高さ(表)), 200) + 40;
            面.style.width = 幅 + 'px';
            面.style.height = 縦 + 'px';
            線.setAttribute('width', 幅);
            線.setAttribute('height', 縦);
            const 端 = (表名, 列名, 右) => {
                const 表 = 図面.tables.find(項目 => 項目.path === 表名);
                const 所 = 位置.get(表名);
                return { x: 所.x + (右 ? 表の幅 : 0), y: 所.y + 頭の高さ + (表.columns.findIndex(列 => 列.name === 列名) + 0.5) * 行の高さ };
            };
            線.replaceChildren(...図面.tables.flatMap(表 => 表.relations.filter(関係 => 位置.has(関係.referencedTable)).flatMap(関係 => 関係.columns.map((列, 番号) => {
                const 右 = 位置.get(関係.referencedTable).x >= 位置.get(表.path).x + 表の幅;
                const 元 = 端(表.path, 列, 右);
                const 先 = 端(関係.referencedTable, 関係.referencedColumns[番号], 関係.referencedTable === 表.path ? 右 : !右);
                const 曲げ = 右 ? 40 : -40;
                return 図形('path', { class: '線' + (関係.problem ? ' 誤り線' : ''), d: `M${元.x} ${元.y}C${元.x + 曲げ} ${元.y} ${先.x + (関係.referencedTable === 表.path ? 曲げ : -曲げ)} ${先.y} ${先.x} ${先.y}` });
            }))));
        };
        入れ替え(面, 線, 図面.tables.map(表 => {
            const 必要 = new Set(表.relations.flatMap(関係 => 関係.columns));
            const 箱 = 要素('div.関係表', { 'aria-label': 表.path }, 要素('strong', { title: 表.path, onpointerdown: 出来事 => 動かす(出来事, 表, 箱, 線を描く) }, 表.path),
                表.columns.map(列 => 要素('div', { title: `${列.name}: ${列.type}`, onpointerdown: 出来事 => 引く(出来事, 表, 列, 箱々) }, 要素('span', {}, 列.primaryKey ? '🔑 ' : 必要.has(列.name) ? '↗ ' : '', 列.name), 要素('span', {}, 短い型(列.type)))));
            Object.assign(箱.style, { left: 位置.get(表.path).x + 'px', top: 位置.get(表.path).y + 'px' });
            箱々.set(表.path, 箱);
            return 箱;
        }));
        線を描く();
        入れ替え(下, 要素('h2', {}, '外部キー'), 一覧([{ 名: '表', 値: 行 => 行.表 }, { 名: '列', 値: 行 => 行.columns.join('、') }, { 名: '参照先', 値: 行 => `${行.referencedTable}（${行.referencedColumns.join('、')}）` }, { 名: '名前', 値: 行 => 行.name }, { 名: '問題', 値: 行 => 行.problem ?? '' }, { 名: '操作', 値: 行 => ボタン('消す', () => 消す(行), '控えめ') }], 図面.tables.flatMap(表 => 表.relations.map(関係 => ({ ...関係, 表: 表.path })))));
    }
    function 追う(出来事, 動く, 終わる) {
        出来事.preventDefault();
        const 元 = 出来事.currentTarget;
        元.setPointerCapture(出来事.pointerId);
        const 止める = new AbortController();
        元.addEventListener('pointermove', 動く, { signal: 止める.signal });
        ['pointerup', 'pointercancel'].forEach(名 => 元.addEventListener(名, 別 => { 止める.abort(); 終わる(名 === 'pointerup' ? 別 : null); }, { signal: 止める.signal }));
    }
    function 動かす(出来事, 表, 箱, 線を描く) {
        const 始 = { ...位置.get(表.path), 横: 出来事.clientX, 縦: 出来事.clientY };
        追う(出来事, 別 => {
            const 所 = { x: Math.max(0, Math.round(始.x + 別.clientX - 始.横)), y: Math.max(0, Math.round(始.y + 別.clientY - 始.縦)) };
            位置.set(表.path, 所);
            Object.assign(箱.style, { left: 所.x + 'px', top: 所.y + 'px' });
            線を描く();
        }, 別 => {
            const { x, y } = 位置.get(表.path);
            if (!別) {
                位置.set(表.path, { x: 始.x, y: 始.y });
                描く();
            } else if (x !== 始.x || y !== 始.y) {
                変える({ table: 表.path, move: [x, y] }, '位置を C# に書いています。');
            }
        });
    }
    function 引く(出来事, 表, 列, 箱々) {
        const 当たり = 別 => [...箱々].find(([, 箱]) => 箱.contains(document.elementFromPoint(別.clientX, 別.clientY)))?.[0];
        追う(出来事, 別 => {
            const 先 = 当たり(別);
            箱々.forEach((箱, 名) => 箱.classList.toggle('受け先', 名 === 先 && 名 !== 表.path));
        }, 別 => {
            箱々.forEach(箱 => 箱.classList.remove('受け先'));
            const 先 = 別 && 当たり(別);
            if (先 && 先 !== 表.path) {
                足す(表.path, 先, 列.name);
            }
        });
    }
    async function 足す(元 = 図面?.tables[0]?.path, 先 = 図面?.tables.find(表 => 表.path !== 元)?.path ?? 元, 最初) {
        if (!図面) {
            return;
        }
        const 表を選ぶ = (名, 値) => 要素('select', { 'aria-label': 名, onchange: 対応を描く }, 図面.tables.map(表 => 要素('option', { value: 表.path, selected: 表.path === 値 }, 表.path)));
        const 対応 = 要素('div.全幅');
        const 元の欄 = 表を選ぶ('表', 元);
        const 先の欄 = 表を選ぶ('参照先', 先);
        const 名の欄 = 要素('input', { 'aria-label': '名前' });
        let 列々 = [];
        function 対応を描く() {
            const 子 = 図面.tables.find(表 => 表.path === 元の欄.value);
            const 親 = 図面.tables.find(表 => 表.path === 先の欄.value);
            const 素の型 = 型 => 型.replace(/\?$/, '');
            列々 = 親.columns.filter(列 => 列.primaryKey).map((列, 番号) => {
                const 候補 = 子.columns.filter(別 => 素の型(別.type) === 素の型(列.type));
                const 選ぶ = (番号 === 0 && 候補.find(別 => 別.name === 最初)) || 候補.find(別 => 別.name === 列.name) || 候補[0];
                return { 先: 列.name, 欄: 要素('select', { 'aria-label': 列.name + ' に対応する列', onchange: 名を付ける }, 候補.map(別 => 要素('option', { value: 別.name, selected: 別 === 選ぶ }, 別.name))) };
            });
            入れ替え(対応, 列々.length === 0 ? 要素('p.注意', {}, '参照先に主キーがありません。') : 列々.map(({ 先: 列, 欄 }) => 要素('div.道具', {}, 欄, ` → ${列}`, 欄.options.length === 0 && 要素('span.注意', {}, '同じ型の列がありません'))));
            名を付ける();
        }
        function 名を付ける() {
            名の欄.value = ['FK', 元の欄.value.split('.').at(-1), 先の欄.value.split('.').at(-1), ...列々.map(({ 欄 }) => 欄.value)].join('_');
        }
        対応を描く();
        if (await 確認('外部キーを足す', 要素('div.欄', {}, 要素('label', {}, '表'), 元の欄, 要素('label', {}, '参照先'), 先の欄, 要素('label', {}, '列の対応'), 対応, 要素('label', {}, '名前'), 名の欄), [{ 文: '足す', 値: true }])) {
            await 変える({ table: 元の欄.value, add: { name: 名の欄.value.trim(), referencedTable: 先の欄.value, columns: 列々.map(({ 欄 }) => 欄.value), referencedColumns: 列々.map(({ 先: 列 }) => 列) } }, '外部キーを C# に書いています。');
        }
    }
    async function 消す(行) {
        if (await 確認('外部キーを消しますか？', 要素('p', {}, `${行.表} の ${行.name} を C# から消します。DB には、F5 と公開で反映します。`), [{ 文: '消す', 値: true, 組: '危険' }])) {
            await 変える({ table: 行.表, remove: 行.name }, '外部キーを C# から消しています。');
        }
    }
    await 読む();
    return undefined;
}
async function 校正を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const DB = await 文脈.DB();
    入れ替え(場所, 要素('p', {}, '校正は、結合などの方式を実際に測り、次の実行で速い方式を選ぶための機能です。'), 下, 作業.場所);
    const 出す = 設定 => {
        const 自動 = 要素('input', { type: 'checkbox', checked: 設定.automaticCalibration });
        const 遅れ = 要素('input', { type: 'number', min: '0', max: '1000', step: '0.1', value: String(設定.maximumLowMemoryDelayPercent ?? ''), placeholder: '0（既定）' });
        const 保存 = (変更, 文) => async () => {
            const 新しい = await 作業.実行('保存しています。', 残り => 文脈.管理('saveDatabaseCalibrationSettings', { databaseId: DB.id, expectedRevision: 設定.revision, maximumLowMemoryDelayPercent: 設定.maximumLowMemoryDelayPercent, automaticCalibration: null, ...変更() }, 残り));
            if (新しい) {
                出す(新しい);
                作業.知らせる(文, '良好');
            }
        };
        入れ替え(下, 要素('div.欄', {}, 要素('label', {}, '公開したとき、自動で校正する'), 要素('div.道具', {}, 自動, ボタン('保存', 保存(() => ({ automaticCalibration: 自動.checked }), '自動校正の設定を保存しました。'), '控えめ')),
            要素('label', {}, 'メモリを節約する方式で許す遅れ (%)'), 要素('div.道具', {}, 遅れ, ボタン('保存', 保存(() => ({ maximumLowMemoryDelayPercent: 遅れ.value === '' ? null : Number(遅れ.value) }), '許す遅れを保存しました。'), '控えめ'))),
        要素('p.薄い', {}, '個別の校正は「計測と段階比較」、結合方式の比較は「実行計画」で結合を選んで行います。'));
    };
    const 今 = await 作業.実行('設定を読んでいます。', 残り => 文脈.管理('readDatabaseCalibrationSettings', DB.id, 残り));
    if (今) {
        出す(今);
    }
    return undefined;
}
export const 画面 = {
    関係: { 群: 'ソリューション', 題: () => '表の関係', 共通: true, 一つだけ: true, 描く: 関係を描く },
    校正: { 群: '観測', 題: () => '校正の設定', 描く: 校正を描く }
};

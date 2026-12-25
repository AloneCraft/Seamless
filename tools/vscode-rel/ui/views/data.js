import { 要素, ボタン, 入れ替え, 作業欄, 確認 } from '../dom.js';
import { 表, 一覧 } from '../grid.js';
import { 行の変更, TSVから行 } from '../rows.js';

const 種類名 = { Table: '表', View: 'ビュー', TableFunction: '表を返す関数', ScalarFunction: '値を返す関数', StoredProcedure: '手続き' };
const 完全名 = 物 => 物.schema ? 物.schema + '.' + 物.name : 物.name;

/** 案内に出す、スキーマごとの表・ビュー・関数。 */
/** 表の一覧。システム が真なら System スキーマだけ、偽ならそれ以外を返す。 */
export async function ツリー(文脈, システム = false) {
    const DB = await 文脈.DB();
    const items = (await 文脈.要求('schemas', { databaseId: DB.id })).items.filter(スキーマ => (スキーマ.name === 'System') === システム);
    // 名前のないスキーマ1つだけなら、段を作らずに中身を出す。
    const 段なし = items.length === 1 && !items[0].name;
    return items.map((スキーマ, 位置) => {
        const 中 = 要素('div');
        const 枠 = 段なし ? 中 : 要素('details', { open: items.length === 1 || 位置 === 0 }, 要素('summary', {}, スキーマ.name || '（スキーマなし）'), 中);
        let 読んだ = false;
        const 読む = async () => {
            if (読んだ || (!段なし && !枠.open)) {
                return;
            }
            読んだ = true;
            try {
                const 条件 = { databaseId: DB.id, schema: スキーマ.name };
                const 物々 = await 文脈.要求('objects', 条件);
                const 関数 = await 文脈.要求('functions', 条件);
                // DB の中の関数(origin が 0)は、物の一覧にもう出ている。別に登録した関数だけを足す。
                入れ替え(中, 物々.items.map(物 => 要素('button', { type: 'button', title: (種類名[物.kind] ?? 物.kind) + ' ' + 完全名(物), onclick: () => 文脈.開く(物.kind === 'Table' ? '表' : '対象', { 名: 完全名(物), id: 物.id, 種類: 物.kind }) }, 物.name)),
                    関数.items.filter(物 => 物.target.origin !== 0).map(物 => 要素('button', { type: 'button', title: '関数 ' + 物.name, onclick: () => 文脈.開く('関数', { 名: 物.name, target: 物.target }) }, 物.name + '()')));
            } catch (誤り) {
                読んだ = false;
                入れ替え(中, 要素('p.誤り', {}, 誤り.message));
            }
        };
        枠.addEventListener('toggle', 読む);
        読む();
        return 枠;
    });
}

async function 表を描く(場所, { 名 }, 文脈) {
    const DB = await 文脈.DB();
    const 作業 = 作業欄();
    const 枠 = 要素('div');
    const 貼付 = 要素('textarea.コード', { placeholder: 'タブ区切りの行を貼り付けてください。NULL は NULL と書きます。', 'aria-label': '貼り付ける行' });
    const 貼付欄 = 要素('details', {}, 要素('summary', {}, '行をまとめて貼り付ける'), 貼付, ボタン('追加行にする', () => {
        変更.足す.unshift(...TSVから行(貼付.value, 結果.columns));
        貼付.value = '';
        貼付欄.open = false;
        格子.描く();
        数える();
    }, '控えめ'));
    let 結果;
    let 変更;
    let 格子;
    const 前 = [];
    let 今 = null;
    const 保存 = ボタン('変更を保存', 保存する);
    const 追加 = ボタン('行を追加', () => { 変更.足す.unshift(Object.fromEntries(結果.columns.map(列 => [列.name, null]))); 格子.描く(); 数える(); }, '控えめ');
    const 前へ = ボタン('前のページ', () => 移る(() => 読む(前.pop() ?? null)), '控えめ');
    const 次へ = ボタン('次のページ', () => 移る(() => { 前.push(今); return 読む(結果.nextCursor); }), '控えめ');
    const 案内 = 要素('span.薄い', {}, 'Ctrl+0 で NULL');
    入れ替え(場所, 要素('div.道具', {}, 追加, 保存, 前へ, 次へ, ボタン('読み直す', () => 移る(() => { 前.length = 0; return 読む(null); }), '控えめ'), ボタン('列と定義', () => 文脈.開く('対象', { 名, 種類: 'Table', id: 名 }), '控えめ'), 案内), 作業.場所, 貼付欄, 枠);

    function 数える() {
        作業.消す();
        保存.disabled = 変更.件数 === 0;
        保存.textContent = 変更.件数 === 0 ? '変更を保存' : `変更を保存（${変更.件数} 行）`;
    }
    async function 移る(処理) {
        if (変更?.件数 > 0 && !await 確認('保存していない変更があります', 要素('p', {}, `${変更.件数} 行の変更を捨てて移りますか？`), [{ 文: '変更を捨てる', 値: true, 組: '危険' }], 文脈.対象名)) {
            return;
        }
        await 処理();
    }
    async function 読む(位置) {
        const 受けた = await 作業.実行('読み込んでいます。', 残り => 文脈.要求('readRows', { database: DB.name, table: 名, limit: 200, ...(位置 ? { cursor: 位置, expectedVersion: 結果.version } : {}) }, 残り));
        if (!受けた) {
            return;
        }
        結果 = 受けた;
        今 = 位置;
        結果.columns ??= Object.keys(結果.rows[0]?.values ?? {}).map(name => ({ name }));
        変更 = new 行の変更(結果.rows, 結果.columns);
        格子 = 表(結果.columns, 結果.rows.map(行 => 行.values), { 変更, 変わった: 数える, 補足: 結果.hasMore ? '（続きあり）' : '' });
        入れ替え(枠, 格子.場所);
        次へ.disabled = !結果.hasMore;
        前へ.disabled = 位置 === null;
        数える();
    }
    async function 保存する() {
        const 問題 = 変更.問題();
        if (問題) {
            作業.知らせる(問題, '誤り');
            return;
        }
        if (文脈.対象 === 'production' && !await 確認('運用用の行を変更します', 要素('p', {}, `${名} の ${変更.件数} 行を変更します。運用中のデータです。`), [{ 文: '運用用に保存', 値: true, 組: '危険' }], 文脈.対象名)) {
            return;
        }
        const 済み = await 作業.実行('保存しています。', () => 文脈.要求('commitRows', { database: DB.name, expectedVersion: 結果.version, operationId: crypto.randomUUID(), changes: 変更.要求(名) }));
        if (済み) {
            await 読む(今);
            作業.知らせる(`${済み.changedRows} 行を保存しました。`, '良好');
        }
    }
    await 読む(null);
    return { 閉じてよいか: () => {
        if (!変更 || 変更.件数 === 0 || 変更.捨てる) {
            return true;
        }
        変更.捨てる = true;
        作業.知らせる(`保存していない変更が ${変更.件数} 行あります。捨てる場合は、もう一度閉じてください。`, '注意');
        return false;
    } };
}

const 欄々 = [{ 名: '名前', 値: 列 => 列.displayName ?? 列.name }, { 名: '型', 値: 列 => 列.type.replaceAll('global::', '') }, { 名: 'NULL', 値: 列 => 列.isNullable === false ? '不可' : 列.isNullable ? '可' : '' }];
async function 対象を描く(場所, { 名, id, 種類 }, 文脈) {
    const DB = await 文脈.DB();
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 引数欄 = new Map();
    入れ替え(場所, 作業.場所, 下);
    const 詳細 = await 作業.実行('定義を読んでいます。', 残り => 文脈.要求('objectDetails', { databaseId: DB.id, objectId: id }, 残り));
    if (!詳細) {
        return undefined;
    }
    const 結果 = 要素('div');
    async function 実行() {
        const 受けた = await 作業.実行('実行しています。', 残り => 文脈.要求('executeObject', { database: DB.name, objectId: id, limit: 1000, expectedVersion: DB.version, arguments: 引数を読む(引数欄, 詳細.parameters) }, { ...残り, 長い: true }), { 中止できる: true });
        if (受けた) {
            入れ替え(結果, 実行結果(受けた));
        }
    }
    const 元 = 詳細.viewSource;
    入れ替え(下,
        種類 === 'StoredProcedure' && [
            要素('p', {}, '手続きは、この画面からは実行できません。'),
            要素('h2', {}, '引数'), 一覧(欄々.slice(0, 2), 詳細.parameters),
            要素('h2', {}, '戻り値'), 要素('p', {}, 詳細.returnType ?? 'なし')
        ],
        種類 !== 'Table' && 種類 !== 'StoredProcedure' && [引数の入力(詳細.parameters, 引数欄), 要素('div.道具', {}, ボタン('実行', 実行)), 結果],
        種類 !== 'StoredProcedure' && [要素('h2', {}, '列'), 一覧(欄々, 詳細.columns)],
        詳細.keyMembers.length > 0 && [要素('h2', {}, '主キー'), 要素('p', {}, 詳細.keyMembers.map(列 => 列.displayName ?? 列.name).join('、'))],
        詳細.foreignKeys?.length > 0 && [要素('h2', {}, '外部キー'), 一覧(Object.keys(詳細.foreignKeys[0]).map(名前 => ({ 名: 名前, 値: 行 => typeof 行[名前] === 'object' ? JSON.stringify(行[名前]) : String(行[名前] ?? '') })), 詳細.foreignKeys)],
        元 && [['元の C#', 元.originalCSharp], ['最適化後の C#', 元.optimizedCSharp], ['取り込み元の SQL', 元.importedSql]].filter(([, 文]) => 文).map(([題, 文], 位置) => 要素('details', { open: 位置 === 0 }, 要素('summary', {}, 題), 要素('pre', {}, 文))));
    return undefined;
}
export function 引数の入力(引数々, 欄々) {
    return 引数々.length > 0 && 要素('div.欄', {}, 引数々.map(引数 => {
        const 欄 = 要素('input', { 'aria-label': 引数.name, placeholder: 引数.type.replaceAll('global::', '') });
        欄々.set(引数.name, 欄);
        return [要素('label', {}, 引数.displayName ?? 引数.name), 欄];
    }));
}
export const 引数を読む = (欄々, 引数々) => 引数々.map(引数 => TSVから行((欄々.get(引数.name).value || 'NULL') + '\t', [引数])[0]?.[引数.name] ?? null);
/** 値1つ、または行の並び。どちらの結果も表示する。 */
export function 実行結果(結果) {
    if (!結果.isSequence) {
        return 要素('pre', {}, 結果.value === null || 結果.value === undefined ? 'NULL' : typeof 結果.value === 'string' ? 結果.value : JSON.stringify(結果.value, null, 2));
    }
    const 単純 = 結果.rows.some(行 => 行 === null || typeof 行 !== 'object' || Array.isArray(行));
    const 列々 = 単純 ? [{ name: '値' }] : 結果.columns.length > 0 ? 結果.columns : Object.keys(結果.rows[0] ?? {}).map(name => ({ name }));
    return 表(列々, 単純 ? 結果.rows.map(値 => ({ 値 })) : 結果.rows, { 補足: 結果.hasMore ? '（続きがあります。条件で絞ってください）' : '' }).場所;
}
async function 関数を描く(場所, { target }, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    入れ替え(場所, 作業.場所, 下);
    const 詳細 = await 作業.実行('引数を読んでいます。', 残り => 文脈.管理('functionDetails', target, 残り));
    if (!詳細) {
        return undefined;
    }
    const 引数欄 = new Map();
    const 結果 = 要素('div');
    入れ替え(下, 引数の入力(詳細.parameters, 引数欄), 要素('div.道具', {}, ボタン('実行', async () => {
        const 受けた = await 作業.実行('実行しています。', 残り => 文脈.要求('executeFunction', { target, arguments: 引数を読む(引数欄, 詳細.parameters), limit: 1000 }, { ...残り, 長い: true }), { 中止できる: true });
        if (受けた) {
            入れ替え(結果, 実行結果(受けた));
        }
    })), 結果);
    return undefined;
}
export const 画面 = {
    表: { 題: ({ 名 }) => 名, 描く: 表を描く },
    対象: { 題: ({ 名, 種類 }) => 名 + (種類 === 'Table' ? ' の定義' : ''), 描く: 対象を描く },
    関数: { 題: ({ 名 }) => 名 + '()', 描く: 関数を描く }
};

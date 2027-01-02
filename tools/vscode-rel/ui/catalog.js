// 表・ビュー・関数の一覧。画面の中の一覧(Visual Studio)と、VS Code の一覧の両方がここを読む。
import { 型名 } from './rows.js';

/** 種類ごとの名前と印。icon は VS Code の印の名前、印 は画面の中のアイコン(icons.js)の名前。 */
export const 種類々 = {
    Table: { 名: '表', icon: 'table', 印: 'テーブル', 画面: '表' },
    Set: { 名: '取引を通さない表', icon: 'list-flat', 印: 'テーブル' },
    View: { 名: 'ビュー', icon: 'eye', 印: 'ビュー' },
    Property: { 名: '値を1つ返すビュー', icon: 'symbol-property', 印: '型' },
    TableFunction: { 名: '表を返す関数', icon: 'symbol-array', 印: '関数' },
    ScalarFunction: { 名: '値を返す関数', icon: 'symbol-method', 印: '関数' },
    StoredProcedure: { 名: '手続き', icon: 'symbol-event', 印: '手続き' },
    Function: { 名: '登録した関数', icon: 'plug', 印: '関数' },
    SystemTable: { 名: 'System の表', icon: 'table', 印: 'テーブル' },
    SystemView: { 名: 'System のビュー', icon: 'eye', 印: 'ビュー' },
    SystemProperty: { 名: 'System の値', icon: 'symbol-property', 印: '型' }
};
/** SeamlessDB を入れ直した後、まだ起動していない開発用の一覧は読めない。失敗ではなく、次にすることとして伝える。 */
export const 起動し直す案内 = (target, message) => target === 'development' && message?.startsWith('現在のホストの共有依存DLL')
    ? '開発用を起動すると一覧が出ます（SeamlessDB の版が変わりました）' : null;
export const 種類 = kind => 種類々[kind] ?? { 名: kind, icon: 'symbol-misc', 印: '型' };
/** .rel で読み書きする物は、同じ種類でも名前と印を分ける。 */
const 関係の種類 = {
    Table: { 名: 'リレーション', icon: 'symbol-structure', 印: 'リレーション' },
    View: { 名: '.rel のビュー', icon: 'filter', 印: 'クエリ' },
    TableFunction: { 名: '.rel の表を返す関数', icon: 'symbol-operator', 印: 'クエリ' },
    ScalarFunction: { 名: '.rel の値を返す関数', icon: 'symbol-method', 印: '関数' }
};
export const 物の種類 = 物 => ({ ...種類(物.kind), ...(物.usesRelation ? 関係の種類[物.kind] : undefined) });

/** 値を1つだけ返す物。一覧の下に並べる列が無い。 */
export const 値だけ = ({ kind, recordType }) => kind === 'ScalarFunction' || kind === 'StoredProcedure' || kind === 'Property' && /^System\.[^.]+$/.test(recordType ?? '');

/** 一覧の見出し。この順に並べ、中身のある見出しだけを出す。 */
const 分類々 = [
    { 鍵: 'Table', 名: 'テーブル', icon: 'table', 印: 'テーブル' },
    { 鍵: 'Set', 名: '取引を通さない表', icon: 'list-flat', 印: 'テーブル' },
    { 鍵: 'View', 名: 'ビュー', icon: 'eye', 印: 'ビュー' },
    { 鍵: 'Function', 名: '関数', icon: 'symbol-method', 印: '関数' },
    { 鍵: 'Property', 名: 'プロパティ', icon: 'symbol-property', 印: '型' },
    { 鍵: 'StoredProcedure', 名: '手続き', icon: 'symbol-event', 印: '手続き' },
    { 鍵: 'Relation', 名: 'リレーション', icon: 'symbol-structure', 印: 'リレーション', 文: '.rel から読む入れ物' },
    { 鍵: 'RelationQuery', 名: 'クエリ', icon: 'filter', 印: 'クエリ', 文: '.rel で書いたビューと関数' },
    { 鍵: 'SystemTable', 名: '表', icon: 'table', 印: 'テーブル' },
    { 鍵: 'SystemView', 名: 'システムビュー', icon: 'eye', 印: 'ビュー' }
];
const 分類の鍵 = ({ kind, usesRelation }) => {
    const 鍵 = { ScalarFunction: 'Function', TableFunction: 'Function', SystemProperty: 'SystemView' }[kind] ?? kind;
    return !usesRelation ? 鍵 : 鍵 === 'Table' ? 'Relation' : ['View', 'Function', 'Property'].includes(鍵) ? 'RelationQuery' : 鍵;
};
/** 物を見出しごとに分ける。中の順は宣言の順のまま。知らない種類も、最後に見出しを作って必ず出す。 */
export function 分類する(物々) {
    const 組々 = new Map(分類々.map(({ 鍵 }) => [鍵, []]));
    for (const 物 of 物々) {
        const 鍵 = 分類の鍵(物);
        組々.set(鍵, [...(組々.get(鍵) ?? []), 物]);
    }
    return [...組々].filter(([, 中]) => 中.length > 0).map(([鍵, 中]) => ({
        // 多い見出しは閉じておき、一覧の先を見えるようにする。
        ...(分類々.find(項目 => 項目.鍵 === 鍵) ?? { 鍵, ...種類(鍵) }), 物々: 中, 開く: 中.length <= 30
    }));
}
export const 完全名 = 物 => 物.schema ? 物.schema + '.' + 物.name : 物.name;
/** 一覧の項目を開く画面と引数。 */
export const 開く先 = 物 => 物.kind === 'Function' ? { 画面: '関数', 引数: { 名: 物.name, target: 物.target } } : ({ 画面: 種類(物.kind).画面 ?? '対象', 引数: { 名: 完全名(物), id: 物.id, 種類: 物.kind } });
/** 名前を変えた後の、画面の引数。id は C# での経路。 */
export const 改名後の引数 = (引数, id) => ({ ...引数, id, 名: 引数.名.slice(0, 引数.名.lastIndexOf('.') + 1) + id.slice(id.lastIndexOf('.') + 1) });

const 別名 = { Int32: 'int', Int64: 'long', Int16: 'short', Byte: 'byte', SByte: 'sbyte', UInt16: 'ushort', UInt32: 'uint', UInt64: 'ulong', Boolean: 'bool', String: 'string', Decimal: 'decimal', Double: 'double', Single: 'float', Char: 'char', Object: 'object', 'Byte[]': 'byte[]' };
/** C# で書くときの短い型。NULL を許す列には ? を付ける。 */
export function 短い型(列) {
    const 型 = 型名(列);
    // 名前空間だけを消し、<…> の中の型は残す。
    const 短い = 型.replace(/global::/g, '').replace(/[\w.]+\./g, '').replace(/[A-Z]\w*(\[\])?/g, 語 => 別名[語] ?? 別名[語.replace('[]', '')]?.concat('[]') ?? 語);
    const 許す = 列.isNullable ?? /^System\.Nullable`1|\?$/.test(String(列.type ?? ''));
    return 短い + (許す ? '?' : '');
}

/** 100 件ずつ返る一覧を、最後まで読む。途中で定義が変わったら、サーバーが CatalogChanged で知らせる。 */
export async function 全部読む(読む, 条件) {
    const 全部 = [];
    let 続き = {};
    while (true) {
        const { items, nextCursor, hasMore, versionToken } = await 読む({ ...条件, ...続き });
        全部.push(...items);
        if (!hasMore) {
            return 全部;
        }
        続き = { cursor: nextCursor, versionToken };
    }
}
/** クエリ欄に薄く出す例。今の DB にある表を使うので、そのまま打てば動く。表がまだなければ、書き方だけを示す。 */
export async function クエリの例(要求, databaseId) {
    const 表々 = [];
    for (const { name } of await 全部読む(p => 要求('schemas', p), { databaseId })) {
        if (name !== 'System') 表々.push(...(await 全部読む(p => 要求('objects', p), { databaseId, schema: name })).filter(({ kind }) => kind === 'Table'));
    }
    const 表 = 表々.find(物 => !物.usesRelation) ?? 表々[0];
    const 関係 = 表々.find(物 => 物.usesRelation);
    const 例 = { ...例の書き方 };
    if (表) {
        const { columns, keyMembers } = await 要求('objectDetails', { databaseId, objectId: 表.id });
        const 鍵 = new Set((keyMembers ?? []).map(({ name }) => name));
        const 数の列 = columns.find(列 => !鍵.has(列.name) && /^(int|long|short|decimal|double|float)\??$/.test(短い型(列)));
        例.cs = 'q.' + 表.id + (数の列 ? `.Where(p=>p.${数の列.clrMemberName ?? 数の列.name}>100)` : '');
        例.sql = 'SELECT * FROM ' + [表.schema, 表.name].filter(Boolean).map(名 => '[' + 名.replaceAll(']', ']]') + ']').join('.');
    }
    if (関係) 例.rel = 関係.id;
    return 例;
}
export const 例の書き方 = { cs: 'q.表の名前', sql: 'SELECT * FROM [表の名前]', rel: 'リレーションの名前' };
/** スキーマ1つの中身を、見出しごとに分けて返す。DB の中の関数(origin が 0)は物の一覧に出ているので、別に登録した関数だけを足す。 */
export function ソースと合わせる(一覧, 定義, 所属) {
    if (!定義) return 一覧;
    const 元 = new Map(一覧.map(物 => [物.id, 物]));
    const 種別 = new Set(['Table', 'View', 'TableFunction', 'ScalarFunction', 'Property']);
    const 宣言 = 定義.objects.filter(物 => 物.schema === 所属 && 種別.has(物.kind));
    return [...宣言.map(物 => {
        const 前 = 元.get(物.id);
        const 表 = 物.kind === 'Table' && 定義.tables.find(表 => 表.path === 物.id);
        return { ...前, ...物, parameters: 物.parameters ?? 前?.parameters, ソース表: 表, 未反映: !前 };
    }), ...一覧.filter(物 => !種別.has(物.kind))];
}
export async function 中身を読む(要求, 条件, 定義) {
    const 物々 = await 全部読む(条件 => 要求('objects', 条件), 条件);
    const 関数 = await 全部読む(条件 => 要求('functions', 条件), 条件);
    const 登録 = [];
    for (const 物 of 関数.filter(物 => 物.target.origin !== 0)) {
        try {
            const 詳細 = await 要求('call', { operation: 'functionDetails', payload: 物.target });
            const returnType = 詳細.isSequence && 詳細.elementType ? `IEnumerable<${詳細.elementType}>` : 詳細.returnType;
            登録.push({ ...物, kind: 'Function', parameters: 詳細.parameters, returnType });
        } catch (誤り) {
            登録.push({ ...物, kind: 'Function', 引数エラー: 誤り.message });
        }
    }
    return 分類する([...ソースと合わせる(物々, 定義, 条件.schema), ...登録]);
}

/** C# と DB の違いの印。badge は VS Code の印。 */
export const 変更の印 = {
    Added: { 印: '＋', badge: 'A', 文: 'C# で追加されました。DB にはまだありません。', 組: '追加', 色: 'gitDecoration.addedResourceForeground' },
    Changed: { 印: '●', badge: 'M', 文: 'C# で変更されました。DB にはまだ反映していません。', 組: '変更', 色: 'gitDecoration.modifiedResourceForeground' },
    Removed: { 印: '－', badge: 'D', 文: 'C# から削除されました。DB にはまだあります。', 組: '削除', 色: 'gitDecoration.deletedResourceForeground' }
};
export const 反映の仕方 = { development: 'デバッグを止めて、もう一度 F5 で起動すると反映します。', production: '「運用へ公開」で反映します。' };
const 末尾 = id => String(id).split('.').at(-1);
/** DB の物に、変更の印を引き当てる。 */
export function 変更を引く(変更) {
    const 表 = new Map((変更?.objects ?? []).map(項目 => [項目.kind === 'StoredProcedure' ? '手続き ' + 項目.name : 項目.id, 項目.state]));
    return 物 => 表.get(物.kind === 'StoredProcedure' ? '手続き ' + 末尾(物.id) : 物.id);
}
/** まだ DB にない物。 */
export const 追加された物 = 変更 => (変更?.objects ?? []).filter(項目 => 項目.state === 'Added');
/** 変更を1行の文にする。変わっていなければ空。 */
export function 変更の文(変更) {
    if (!変更 || 変更.files.length === 0) {
        return '';
    }
    if (変更.problems.length > 0) {
        return `C# に誤り ${変更.problems.length} 件`;
    }
    const 数える = 状態 => 変更.objects.filter(項目 => 項目.state === 状態).length;
    const 内訳 = Object.entries(変更の印).map(([状態, { 組 }]) => [組, 数える(状態)]).filter(([, 数]) => 数 > 0).map(([組, 数]) => 組 + ' ' + 数);
    return 'C# に変更あり' + (内訳.length > 0 ? `（${内訳.join('・')}）` : '');
}
/** 一覧の列の下に出す制約。主キーと外部キーは、列の印で示す。 */
export const 制約々 = ({ constraints }) => (constraints ?? []).filter(({ kind }) => kind !== 'PRIMARY KEY' && kind !== 'FOREIGN KEY')
    .map(({ name, kind, isDisabled }) => ({ 名: name, 文: ({ CHECK: '値の検査', UNIQUE: '重複なし' }[kind] ?? kind) + (isDisabled ? '・無効' : '') }));
export function ツリー名(物) {
    if (!['Function', 'ScalarFunction', 'TableFunction', 'StoredProcedure'].includes(物.kind)) return 物.name;
    const 引数 = 物.parameters?.map(列 => 短い型(列) + ' ' + 列.name).join(', ') ?? '…';
    // 戻り値の型も並べる。手続きで型がなければ void。引数がまだ分からない物(DB にない物)は、戻り値も分からない。
    const 型 = 物.returnType ? 短い型({ type: 物.returnType }) : 物.kind === 'StoredProcedure' && 物.parameters ? 'void' : '';
    const 戻り = 型 ? ': ' + 型 : '';
    return 物.name + '(' + 引数 + ')' + 戻り;
}

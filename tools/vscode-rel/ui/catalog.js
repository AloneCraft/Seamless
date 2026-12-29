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
export const 種類 = kind => 種類々[kind] ?? { 名: kind, icon: 'symbol-misc', 印: '型' };
export const 完全名 = 物 => 物.schema ? 物.schema + '.' + 物.name : 物.name;
/** 一覧の項目を開く画面と引数。 */
export const 開く先 = 物 => ({ 画面: 種類(物.kind).画面 ?? '対象', 引数: { 名: 完全名(物), id: 物.id, 種類: 物.kind } });

const 別名 = { Int32: 'int', Int64: 'long', Int16: 'short', Byte: 'byte', SByte: 'sbyte', UInt16: 'ushort', UInt32: 'uint', UInt64: 'ulong', Boolean: 'bool', String: 'string', Decimal: 'decimal', Double: 'double', Single: 'float', Char: 'char', Object: 'object', 'Byte[]': 'byte[]' };
/** C# で書くときの短い型。NULL を許す列には ? を付ける。 */
export function 短い型(列) {
    const 型 = 型名(列);
    // 名前空間だけを消し、<…> の中の型は残す。
    const 短い = 別名[型] ?? 型.replace(/[\w.]+\./g, '');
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
/** スキーマ1つの中身。DB の中の関数(origin が 0)は物の一覧に出ているので、別に登録した関数だけを足す。 */
export async function 中身を読む(要求, 条件) {
    const 物々 = await 全部読む(条件 => 要求('objects', 条件), 条件);
    const 関数 = await 全部読む(条件 => 要求('functions', 条件), 条件);
    return { 物々, 関数: 関数.filter(物 => 物.target.origin !== 0) };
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

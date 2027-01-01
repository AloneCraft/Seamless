import { 要素, 図形, ボタン, 入れ替え, 作業欄, 確認 } from '../dom.js';
import { アイコン } from '../icons.js';
import { 一覧 } from '../grid.js';
import { 動く枠 } from '../graph.js';
import { 表を置く, 線を通す, 道の文字 } from '../layout.js';
import { 開く先 } from '../catalog.js';
import { IDE } from '../host.js';
import { 覚えた値, 覚える } from '../settings.js';

const [表の幅, 列の文字, 頭の文字] = [210, 13, 14];
const 素の型 = 型 => 型.replace(/\?$/, '');
const 末尾 = 経路 => 経路.split('.').at(-1);
/** 名前空間だけを消した型の名前。<…> の中の型と ? は残す。 */
export const 短い型 = 型 => 型.replaceAll('global::', '').replace(/(?:[\p{L}\p{N}_@]+\.)+/gu, '');
/**
 * 外部キーを足すときの、列の対応の初期値。最初 は引いてきた列、先の列 は落とした列。
 * 名前から決められない列は空のままにする。違う列を黙って選ばない。
 */
export function 対応を決める(子, 親, 最初, 先の列) {
    const 主キー々 = 親.columns.filter(列 => 列.primaryKey);
    const 結果 = 主キー々.map(キー => ({ 先: キー.name, 値: '', 候補: 子.columns.filter(列 => 素の型(列.type) === 素の型(キー.type) && !(子.path === 親.path && 列.name === キー.name)).map(列 => 列.name) }));
    const 引いた = [項目 => 項目.先 === 先の列, 項目 => 項目.先 === 最初, () => true].map(合う => 結果.find(項目 => 合う(項目) && 項目.候補.includes(最初))).find(Boolean);
    if (引いた) {
        引いた.値 = 最初;
    }
    const 比べる名 = 名 => 名.replaceAll('_', '').toLowerCase();
    const 単数 = 名 => 名.replace(/ies$/i, 'y').replace(/s$/i, '');
    for (const 項目 of 結果.filter(項目 => 項目 !== 引いた)) {
        const 使った = 結果.map(別 => 別.値);
        // 1列だけの主キー同士は、名前が同じ(Id と Id など)でも同じ物を指すとは限らない。
        const 同じ名でよい = 主キー々.length > 1 || !子.columns.find(列 => 列.name === 項目.先)?.primaryKey;
        const 名々 = [末尾(親.path) + 項目.先, 単数(末尾(親.path)) + 項目.先, ...(同じ名でよい ? [項目.先] : [])].map(比べる名);
        項目.値 = 名々.map(名 => 項目.候補.find(候補 => 比べる名(候補) === 名 && !使った.includes(候補))).find(Boolean) ?? '';
    }
    return 結果;
}
/** 列を別の表へ落とせるか。{ 可, 文 } を返す。落とす先でない所では null。 */
export function 落とせるか(子, 列名, 親, 先の列) {
    if (!子?.columns.some(列 => 列.name === 列名)) return { 可: false, 文: '元の列が見つかりません。ソースを読み直してください。' };
    if (Boolean(子.usesRelation) !== Boolean(親.usesRelation)) return { 可: false, 文: 'Table と Relation の間には外部キーを宣言できません。' };
    if (子.path === 親.path && (!先の列 || 先の列 === 列名)) {
        return null;
    }
    if (!親.columns.some(列 => 列.primaryKey)) {
        return { 可: false, 文: `${親.path} には主キーがありません。` };
    }
    const 相手 = 対応を決める(子, 親, 列名, 先の列).find(項目 => 項目.値 === 列名);
    return 相手 ? { 可: true, 文: `${列名} → ${親.path}.${相手.先}` }
        : { 可: false, 文: `${親.path} の主キーに、${短い型(素の型(子.columns.find(列 => 列.name === 列名).type))} 型の列がありません。` };
}
/** 今の入力で外部キーを足せない理由。足せるときは空。 */
export function 足せない理由(表々, 子, 親, 対応, 名) {
    if (Boolean(子.usesRelation) !== Boolean(親.usesRelation)) return 'Table と Relation の間には外部キーを宣言できません。';
    if (対応.length === 0) {
        return `参照先の ${親.path} に主キーがありません。`;
    }
    const 候補なし = 対応.find(項目 => 項目.候補.length === 0);
    if (候補なし) {
        return `${親.path}.${候補なし.先} と同じ型の列が、${子.path} にありません。`;
    }
    if (対応.some(項目 => !項目.値)) {
        return '参照先の列に対応する列を選んでください。';
    }
    if (new Set(対応.map(項目 => 項目.値)).size < 対応.length) {
        return '同じ列を2回使っています。';
    }
    if (子.relations.some(関係 => 関係.referencedTable === 親.path && 関係.columns.length === 対応.length && 対応.every(項目 => 関係.columns.includes(項目.値)))) {
        return '同じ列から同じ表への外部キーが、もうあります。';
    }
    return 名の理由(表々, 名);
}
function 名の理由(表々, 名) {
    return !名 ? '名前を入力してください。' : 表々.some(表 => 表.relations.some(関係 => 関係.name === 名)) ? `${名} という名前の外部キーが、もうあります。` : '';
}
const NULL可か = 列 => 列.type.endsWith('?');
const 任意か = (表, 関係) => 表.columns.some(列 => 関係.columns.includes(列.name) && NULL可か(列));
const 線の鍵 = (表名, 名) => 表名 + '\n' + 名;
const 関係の文 = (表, 関係) => `${表.path}(${関係.columns.join(', ')}) → ${関係.referencedTable}(${関係.referencedColumns.join(', ')})`;
/** 線の両端の印。凡例にも使う。向き は、表から線が出る方向(右が 1)。 */
const 元の印 = (x, y, 向き, 任意) => 任意 ? 図形('circle', { class: '端', cx: x + 向き * 4, cy: y, r: 3.5 }) : 図形('path', { class: '線', d: `M${x + 向き * 6} ${y - 5}v10` });
const 先の印 = (x, y, 向き) => 図形('path', { class: 'やじり', d: `M${x} ${y}l${向き * 9} -4.5v9z` });

/** Schema プロジェクトの表と外部キーを図にする。変更は C# のソースへ書き、DB へは F5 と公開で反映する。 */
async function 関係を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 面 = 要素('div.関係面');
    // 行の高さは、CSS と線の計算で同じ値を使う。頭の高さは、箱の上の枠・上下の余白 3px・下の線を含む。
    const 行間隔 = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--行間隔'));
    const [行の高さ, 頭の高さ] = [列の文字 + 行間隔, 頭の文字 + 行間隔 + 8];
    const 高さ = 表 => 頭の高さ + 表.columns.length * 行の高さ + 1;
    Object.entries({ '--列の文字': 列の文字, '--頭の文字': 頭の文字, '--行の高さ': 行の高さ, '--頭の高さ': 頭の高さ - 1 }).forEach(([名, 値]) => 面.style.setProperty(名, 値 + 'px'));
    const 台 = 要素('div.関係台', {}, 面);
    const 枠 = 動く枠(台, (幅, 縦, 倍率) => {
        Object.assign(台.style, { width: 幅 + 'px', height: 縦 + 'px' });
        面.style.transform = `scale(${倍率})`;
    });
    const [問題欄, 詳細, 下] = [要素('div'), 要素('div.関係の詳細', { role: 'status' }), 要素('div')];
    const 吹き出し = 要素('div.引く説明', { hidden: true });
    let 図面 = null;
    // 確か は保存済みか自動で決めた位置、手元 は動かしたがまだ保存していない位置。
    let 確か = new Map();
    const 手元 = new Map();
    let 選択 = null;
    let 見える = [];
    let 箱々 = new Map();
    let 線の組 = new Map();
    let 道々 = new Map();
    let 線の絵 = null;
    // ドラッグ中に描き直すと、つかんでいる表が外れる。終わってから描く。
    let 追跡中 = false;
    let 後で描く = false;
    let 順番 = Promise.resolve();
    let 代 = 0;
    let 待ちの数 = 0;
    const 所 = 表名 => 手元.get(表名) ?? 確か.get(表名);
    const 表を探す = 表名 => 図面.tables.find(表 => 表.path === 表名);
    const 直せない理由 = () => !図面 ? 'ソースをまだ読めていません。' : 図面.errors.length > 0 ? 'ソースの構文の誤りを直して読み直すと、変更できます。' : '';
    const 戻す = [];
    const やり直す = [];
    const 整列範囲 = 要素('select', { 'aria-label': '自動整列の対象' }, ['手動の位置を保つ', 'すべての表', '選択した表'].map(文 => 要素('option', {}, 文)));
    枠.表示.addEventListener('keydown', 事象 => {
        if (!(事象.ctrlKey || 事象.metaKey) || 事象.altKey || !/^[zy]$/i.test(事象.key) || 事象.isComposing || 事象.target.closest('input,textarea')) return;
        事象.preventDefault();
        const 再 = 事象.shiftKey || 事象.key.toLowerCase() === 'y';
        履歴へ(再 ? やり直す : 戻す, 再 ? 戻す : やり直す);
    });
    const 関係だけ = 要素('input', { type: 'checkbox', onchange: () => { 覚える('関係のある表だけ', 関係だけ.checked); 描く(); } });
    関係だけ.checked = await 覚えた値('関係のある表だけ', false);
    整列範囲.selectedIndex = await 覚えた値('自動整列の対象', 0);
    整列範囲.addEventListener('change', () => 覚える('自動整列の対象', 整列範囲.selectedIndex));
    const 件数 = 要素('span.薄い');
    const 探す欄 = 要素('input', { type: 'search', placeholder: '表を探す', 'aria-label': '表を探す', oninput: 探した印, onkeydown: 出来事 => { if (出来事.key === 'Enter') { 次を探す(出来事.shiftKey ? -1 : 1); } } });
    枠.枠.setAttribute('aria-label', 'リレーションシップの図');
    枠.枠.addEventListener('click', 出来事 => { if (!出来事.target.closest('.関係表,.辺') && 選択) { 選ぶ(null); } });
    const 説明 = 使い方();
    説明.hidden = true;
    const 使い方ボタン = ボタン('使い方', () => { 説明.hidden = !説明.hidden; 使い方ボタン.setAttribute('aria-expanded', !説明.hidden); }, '控えめ');
    使い方ボタン.setAttribute('aria-expanded', false);
    入れ替え(場所, 要素('div.道具', {}, 整列範囲, ボタン('自動整列', 並べ直す, '控えめ'), ボタン('読み直す', () => 読む(), '控えめ'), 要素('label', {}, 関係だけ, ' 関係のある表だけ'), 探す欄, 件数, 使い方ボタン, 要素('div.関係の知らせ', {}, 作業.場所)),
        説明, 問題欄, 詳細, 枠.表示, 凡例(), 下, 吹き出し);
    詳細を描く();

    /** ソースを読む・書く処理は1つずつ順に行い、直前の結果の revision を使う。 */
    function 順に(処理) {
        const 番 = 順番.then(処理);
        順番 = 番.catch(() => { });
        return 番;
    }
    function 読む(欄 = 作業) {
        return 順に(async () => {
            const 新しい = await 欄.実行('ソースを読んでいます。', 残り => 文脈.要求('schemaDiagram', undefined, 残り), { 読み: true });
            if (新しい) {
                戻す.length = やり直す.length = 0;
                受ける(新しい);
            }
            return 新しい;
        });
    }
    function 保存位置(名前々) {
        return Object.fromEntries(名前々.map(名 => {
            const 表 = 表を探す(名);
            return [名, 表.x == null ? null : [表.x, 表.y]];
        }));
    }
    async function 履歴へ(元, 先) {
        if (待ちの数 || !元.length || 直せない理由()) return;
        const positions = 元.at(-1);
        const 名前々 = Object.keys(positions);
        const 逆 = 保存位置(名前々);
        if (await 変える({ table: 名前々[0], positions }, '表の位置を復元しています。', 作業, undefined, true)) {
            元.pop();
            先.push(逆);
        }
    }
    function 変える(変更, 文, 欄 = 作業, 移した所, 復元 = false) {
        const 始めの代 = 代;
        待ちの数++;
        return 順に(async () => {
            // 前の変更が失敗したら、その結果を見ずに頼んだ変更は送らない。
            if (始めの代 !== 代) {
                return undefined;
            }
            const 新しい = await 欄.実行(文, 残り => 文脈.要求('editSchemaDiagram', { ...変更, revision: 図面.revision }, 残り));
            if (新しい) {
                const 対象 = 変更.positions ? Object.keys(変更.positions) : 変更.move ? [変更.table] : [];
                if (対象.length && !復元) {
                    戻す.push(保存位置(対象));
                    やり直す.length = 0;
                }
                for (const 名 of 対象) 確か.delete(名);
                if (移した所 && 手元.get(変更.table) === 移した所) {
                    手元.delete(変更.table);
                }
                受ける(新しい);
            } else {
                代++;
                手元.clear();
                描く();
            }
            return 新しい;
        }).finally(() => { 待ちの数--; });
    }
    function 位置を決める(前) {
        const 決まった = new Map(図面.tables.map(表 => [表.path, 表.x === null ? 前.get(表.path) : { x: 表.x, y: 表.y }]).filter(([, 値]) => 値));
        確か = 表を置く(図面.tables.map(表 => ({ id: 表.path, 幅: 表の幅, 高さ: 高さ(表) })), 図面.tables.flatMap(表 => 表.relations.map(関係 => ({ from: 関係.referencedTable, to: 表.path }))), 決まった);
    }
    function 受ける(新しい) {
        図面 = 新しい;
        位置を決める(確か);
        描く();
    }
    function 並べ直す() {
        if (!図面 || 待ちの数) return;
        if (整列範囲.selectedIndex === 0) {
            位置を決める(new Map());
            描く();
            return;
        }
        const 対象 = 図面.tables.filter(表 => 整列範囲.selectedIndex === 1 || 表.path === 選択?.表);
        if (!対象.length || 直せない理由()) {
            作業.場所.textContent = 直せない理由() || '整列する表を選択してください。';
            return;
        }
        変える({ table: 対象[0].path, positions: Object.fromEntries(対象.map(表 => [表.path, null])) }, '手動の位置を解除しています。');
    }
    function 描く() {
        if (追跡中) {
            後で描く = true;
            return;
        }
        後で描く = false;
        if (!図面) {
            return;
        }
        const 焦点 = 面.contains(document.activeElement) ? document.activeElement.getAttribute('data-鍵') : null;
        if (選択 && !(表を探す(選択.表) && (!選択.名 || 表を探す(選択.表).relations.some(関係 => 関係.name === 選択.名)))) {
            選択 = null;
        }
        const 相手がある = new Set(図面.tables.flatMap(表 => 表.relations.length > 0 ? [表.path, ...表.relations.map(関係 => 関係.referencedTable)] : []));
        見える = 図面.tables.filter(表 => !関係だけ.checked || 相手がある.has(表.path));
        線の絵 = 図形('svg');
        箱々 = new Map(見える.map(表 => [表.path, 表の箱(表)]));
        入れ替え(面, 線の絵, [...箱々.values()], 見える.length === 0 && 空の案内());
        線を描く();
        問題を描く();
        外部キーの一覧を描く();
        探した印();
        選んだ印();
        if (焦点) {
            [...面.querySelectorAll('[data-鍵]')].find(別 => 別.getAttribute('data-鍵') === 焦点)?.focus({ preventScroll: true });
        }
    }
    function 空の案内() {
        return 要素('div.関係の空', {}, 図面.tables.length > 0 ? 要素('p', {}, '関係のある表はありません。')
            : 図面.errors.length > 0 ? 要素('p', {}, '構文の誤りのため、表を読めません。')
                : [要素('p', {}, '表がまだありません。C# で表を書いて、「読み直す」を押してください。'), 図面.source && ボタン('C# を開く', () => ソースを開く(図面.source))]);
    }
    function 表の説明(表) {
        const 参照する = [...new Set(表.relations.map(関係 => 関係.referencedTable))];
        const される = 図面.tables.filter(別 => 別.relations.some(関係 => 関係.referencedTable === 表.path)).map(別 => 別.path);
        return [表.path, `列: ${表.columns.length}　主キー: ${表.columns.filter(列 => 列.primaryKey).map(列 => 列.name).join(', ') || 'なし'}`,
            '参照する表: ' + (参照する.join(', ') || 'なし'), '参照される表: ' + (される.join(', ') || 'なし'), '引くと動きます。ダブルクリックで C# を開きます。'].join('\n');
    }
    function 列の説明(表, 列) {
        return [列.name, '型: ' + 列.type.replaceAll('global::', ''), 'NULL: ' + (NULL可か(列) ? '可' : '不可'), 列.primaryKey && '主キー',
            ...表.relations.filter(関係 => 関係.columns.includes(列.name)).map(関係 => `参照先: ${関係.referencedTable}.${関係.referencedColumns[関係.columns.indexOf(列.name)]}（${関係.name}）`)].filter(Boolean).join('\n');
    }
    function 表の箱(表) {
        const 参照 = new Set(表.relations.flatMap(関係 => 関係.columns));
        const 箱 = 要素('div.関係表', { role: 'group', 'aria-label': 表.path, onclick: () => 選ぶ({ 表: 表.path }) }, 要素('strong', { tabIndex: 0, title: 表の説明(表), 'data-鍵': 表.path, onpointerdown: 出来事 => 動かす(出来事, 表, 箱), ondblclick: () => ソースを開く(表.source),
            onfocus: () => 選ぶ({ 表: 表.path }), onkeydown: 出来事 => 頭のキー(出来事, 表, 箱), onkeyup: 出来事 => { if (出来事.key === 'Alt') { 位置を書く(表.path); } }, onblur: () => 位置を書く(表.path) }, 表.path),
        表.columns.map(列 => 要素('div', { tabIndex: -1, title: 列の説明(表, 列), 'data-鍵': 線の鍵(表.path, 列.name), 'data-列': 列.name, onpointerdown: 出来事 => 引く(出来事, 表, 列), onkeydown: 出来事 => 列のキー(出来事, 表, 列) },
            要素('span', {}, 列.primaryKey && アイコン('主キー'), 参照.has(列.name) && アイコン('リレーションシップ'), 列.name), 要素('span', {}, 短い型(列.type)))));
        const 形式 = 'application/x-seamless-column';
        箱.addEventListener('dragover', 事象 => {
            if (直せない理由() || !事象.dataTransfer.types.includes(形式)) return;
            事象.preventDefault();
            事象.dataTransfer.dropEffect = 'link';
        });
        箱.addEventListener('drop', 事象 => {
            if (直せない理由() || !事象.dataTransfer.types.includes(形式)) return;
            事象.preventDefault();
            let 元;
            try { 元 = JSON.parse(事象.dataTransfer.getData(形式)); }
            catch { return 作業.知らせる('列の情報を読み取れません。', '注意'); }
            if (!Array.isArray(元) || 元.length !== 2 || !元.every(値 => typeof 値 === 'string')) return 作業.知らせる('列の情報が不正です。', '注意');
            const [経路, 名前] = 元;
            const 先 = 事象.target.closest('[data-列]')?.getAttribute('data-列');
            const 判定 = 落とせるか(表を探す(経路), 名前, 表, 先);
            if (判定?.可) 足す(経路, 表.path, 名前, 先);
            else 作業.知らせる(判定?.文 ?? '自己参照では別の主キー列へ落としてください。', '注意');
        });
        const { x, y } = 所(表.path);
        Object.assign(箱.style, { left: x + 'px', top: y + 'px' });
        return 箱;
    }
    /** 線を引く。動いた に表の名前を渡すと、その表につながる線だけを引き直す。 */
    function 線を描く(動いた) {
        const 四角 = new Map(見える.map(表 => [表.path, { ...所(表.path), 幅: 表の幅, 高さ: 高さ(表) }]));
        const 列の縦 = (表, 列名) => {
            const 番号 = 表.columns.findIndex(列 => 列.name === 列名);
            return 四角.get(表.path).y + (番号 < 0 ? 頭の高さ / 2 : 頭の高さ + (番号 + 0.5) * 行の高さ);
        };
        const 対々 = 見える.flatMap(表 => 表.relations.flatMap(関係 => 関係.columns.map((列, 番号) => ({
            鍵: 線の鍵(表.path, 関係.name) + '\n' + 番号, 元: 表.path, 先: 関係.referencedTable, 元の縦: 列の縦(表, 列),
            先の縦: 四角.has(関係.referencedTable) ? 列の縦(表を探す(関係.referencedTable), 関係.referencedColumns[番号]) : 0
        })))).filter(対 => 四角.has(対.先));
        const 引き直す = 対々.filter(対 => !動いた || 対.元 === 動いた || 対.先 === 動いた);
        const 引く組 = new Set(引き直す.map(対 => 対.鍵));
        const 残す = 対々.filter(対 => !引く組.has(対.鍵));
        const 新しい道 = 線を通す(四角, 引き直す, 残す.map(対 => 道々.get(対.鍵)));
        道々 = new Map([...残す.map(対 => [対.鍵, 道々.get(対.鍵)]), ...引き直す.map((対, 番号) => [対.鍵, 新しい道[番号]])]);
        線の組 = new Map(見える.flatMap(表 => 表.relations.map(関係 => [線の鍵(表.path, 関係.name), 線の絵を作る(表, 関係, 四角, 列の縦)])));
        線の絵.replaceChildren(...線の組.values());
        const 点々 = [...道々.values()].flat();
        const 幅 = Math.max(見える.length === 0 ? 440 : 300, ...[...四角.values()].map(箱 => 箱.x + 箱.幅), ...点々.map(([x]) => x)) + 60;
        const 縦 = Math.max(見える.length === 0 ? 120 : 200, ...[...四角.values()].map(箱 => 箱.y + 箱.高さ), ...点々.map(([, y]) => y)) + 40;
        Object.assign(面.style, { width: 幅 + 'px', height: 縦 + 'px' });
        線の絵.setAttribute('width', 幅);
        線の絵.setAttribute('height', 縦);
        枠.測る(幅, 縦);
        if (動いた) {
            選んだ印();
        }
    }
    function 線の絵を作る(表, 関係, 四角, 列の縦) {
        const 任意 = 任意か(表, 関係);
        const 名 = [関係.name, 関係の文(表, 関係), 任意 ? 'NULL を許す参照です。' : '必須の参照です。', 関係.problem && '問題: ' + 関係.problem].filter(Boolean).join('\n');
        const 相手 = { 表: 表.path, 名: 関係.name };
        const 絵 = 図形('g', { class: '辺' + (関係.problem ? ' 誤り線' : ''), tabindex: 0, role: 'button', 'aria-label': 名, 'data-鍵': 線の鍵(表.path, 関係.name) + '\n', onclick: () => 選ぶ(相手), onfocus: () => 選ぶ(相手), onkeydown: 出来事 => 線のキー(出来事, 表, 関係) }, 図形('title', {}, 名));
        関係.columns.forEach((列, 番号) => {
            const 点々 = 道々.get(線の鍵(表.path, 関係.name) + '\n' + 番号);
            if (点々) {
                const 道 = 道の文字(点々);
                const 向き = [Math.sign(点々[1][0] - 点々[0][0]) || 1, Math.sign(点々.at(-2)[0] - 点々.at(-1)[0]) || 1];
                絵.append(図形('path', { class: '当たり', d: 道 }), 図形('path', { class: '線', d: 道 }), 元の印(...点々[0], 向き[0], 任意), 先の印(...点々.at(-1), 向き[1]));
            } else if (!表を探す(関係.referencedTable)) {
                // 参照先の表がないときは、短い点線で知らせる。右がほかの表でふさがっていれば左へ出す。
                const 箱 = 四角.get(表.path);
                const y = 列の縦(表, 列);
                const 右 = 箱.x < 100 || ![...四角.values()].some(別 => 別 !== 箱 && 別.x < 箱.x + 箱.幅 + 88 && 別.x + 別.幅 > 箱.x + 箱.幅 && 別.y < y + 8 && 別.y + 別.高さ > y - 8);
                const [x, 向き] = 右 ? [箱.x + 箱.幅, 1] : [箱.x, -1];
                絵.append(図形('path', { class: '当たり', d: `M${x} ${y}h${向き * 90}` }), 図形('path', { class: '線 点線', d: `M${x} ${y}h${向き * 24}` }), 元の印(x, y, 向き, 任意),
                    図形('text', { x: x + 向き * 28, y: y + 4, 'text-anchor': 右 ? 'start' : 'end' }, '参照先なし'));
            }
        });
        return 絵;
    }
    function 問題を描く() {
        const 問題々 = 図面.tables.flatMap(表 => 表.relations.filter(関係 => 関係.problem).map(関係 => ({ 表: 表.path, 名: 関係.name, 文: 関係.problem })));
        入れ替え(問題欄, 図面.errors.length > 0 && 要素('div.関係の問題', { role: 'alert' }, 要素('p.誤り', {}, 'ソースに誤りがあります。図は一部だけです。直して「読み直す」を押すまで、図からは変更できません。'),
            図面.errors.slice(0, 20).map(誤り => 要素('button.リンク', { type: 'button', title: 'ソースを開く', onclick: () => ソースを開く(誤り) }, `${誤り.file}(${誤り.line},${誤り.column}): ${誤り.message}`)), 図面.errors.length > 20 && 要素('p.薄い', {}, `ほかに ${図面.errors.length - 20} 件あります。`)),
        問題々.length > 0 && 要素('div.関係の問題', {}, 要素('p.注意', {}, `正しくない外部キーが ${問題々.length} 件あります。`),
            問題々.slice(0, 20).map(問題 => 要素('button.リンク', { type: 'button', title: '図で見せる', onclick: () => 選んで見せる(問題) }, `${問題.表} の ${問題.名}: ${問題.文}`)), 問題々.length > 20 && 要素('p.薄い', {}, `ほかに ${問題々.length - 20} 件あります。下の一覧で確かめてください。`)));
    }
    let 一覧の行々 = [];
    function 外部キーの一覧を描く() {
        一覧の行々 = 図面.tables.flatMap(表 => 表.relations.map(関係 => ({ ...関係, 表: 表.path, 名: 関係.name })));
        入れ替え(下, 要素('h2', {}, '外部キー'), 一覧([{ 名: '操作', 値: 行 => 変更のボタン('消す', () => 消す(行.表, 行.name)) }, { 名: '表', 値: 行 => 行.表 }, { 名: '列', 値: 行 => 行.columns.join('、') }, { 名: '参照先', 値: 行 => `${行.referencedTable}（${行.referencedColumns.join('、')}）` }, { 名: '名前', 値: 行 => 行.name }, { 名: '問題', 値: 行 => 行.problem ?? '' }],
            一覧の行々, { 選ぶ: 選んで見せる }));
    }
    /** 押せない理由を吹き出しに出す。理由が空なら押せる。 */
    function 止める理由を付ける(釦, 文, 理由) {
        釦.disabled = 理由 !== '';
        釦.title = 文 + (理由 && '\n' + 理由);
        return 釦;
    }
    const 変更のボタン = (文, 処理) => 止める理由を付ける(ボタン(文, 出来事 => { 出来事.stopPropagation(); 処理(); }, '控えめ'), 文, 直せない理由());

    /** 選択は null、{ 表 }、{ 表, 名 }(外部キー)のどれか。 */
    function 選ぶ(新しい) {
        if (選択?.表 !== 新しい?.表 || 選択?.名 !== 新しい?.名) {
            選択 = 新しい && { 表: 新しい.表, 名: 新しい.名 };
            選んだ印();
        }
    }
    function 選んで見せる(相手) {
        if (!箱々.has(相手.表)) {
            関係だけ.checked = false;
            描く();
        }
        選ぶ(相手);
        const 点々 = 道々.get(線の鍵(相手.表, 相手.名) + '\n0');
        const 箱 = { ...所(相手.表), 幅: 表の幅, 高さ: Math.min(高さ(表を探す(相手.表)), 200) };
        枠.見せる(点々 ? { x: Math.min(...点々.map(([x]) => x)), y: Math.min(...点々.map(([, y]) => y)), 幅: Math.abs(点々[0][0] - 点々.at(-1)[0]), 高さ: Math.abs(点々[0][1] - 点々.at(-1)[1]) } : 箱);
    }
    function 選んだ印() {
        const 関係 = 選択?.名 && 表を探す(選択.表)?.relations.find(関係 => 関係.name === 選択.名);
        線の組.forEach((絵, 鍵) => 絵.classList.toggle('選択', Boolean(関係) && 鍵 === 線の鍵(選択.表, 選択.名)));
        const 相手 = new Set();
        if (選択 && !関係) {
            for (const 表 of 図面.tables) {
                for (const 辺 of 表.relations) {
                    if (表.path === 選択.表) 相手.add(辺.referencedTable);
                    if (辺.referencedTable === 選択.表) 相手.add(表.path);
                }
            }
            相手.delete(選択.表);
        }
        箱々.forEach((箱, 表名) => {
            箱.classList.toggle('隣接', 相手.has(表名));
            箱.classList.toggle('選択', 選択?.表 === 表名 && !選択.名);
            箱.querySelectorAll('[data-列]').forEach(行 => {
                const 列名 = 行.getAttribute('data-列');
                行.classList.toggle('結ぶ', Boolean(関係) && (表名 === 選択.表 && 関係.columns.includes(列名) || 表名 === 関係.referencedTable && 関係.referencedColumns.includes(列名)));
            });
        });
        下.querySelectorAll('tbody tr').forEach((行, 番号) => 行.classList.toggle('選択', Boolean(関係) && 一覧の行々[番号]?.表 === 選択.表 && 一覧の行々[番号]?.name === 選択.名));
        詳細を描く();
    }
    function 詳細を描く() {
        const 表 = 選択 && 表を探す(選択.表);
        const 関係 = 選択?.名 && 表.relations.find(関係 => 関係.name === 選択.名);
        入れ替え(詳細, !表 ? 要素('span.薄い', {}, '表か線を選んでください。')
            : 関係 ? [変更のボタン('名前を変える', () => 名前を変える(表.path, 関係.name)), 変更のボタン('消す', () => 消す(表.path, 関係.name)), 開くボタン(表),
                説明の行(関係.name, `${関係の文(表, 関係)}・${任意か(表, 関係) ? 'NULL を許す参照' : '必須の参照'}`, 関係.problem)]
                : [開くボタン(表), ボタン('行を開く', () => 行を開く(表), '控えめ'), 説明の行(表.path, `${表.columns.length} 列・主キー ${表.columns.filter(列 => 列.primaryKey).map(列 => 列.name).join(', ') || 'なし'}`)]);
    }
    const 説明の行 = (名, 文, 問題) => 要素('span', { title: [名, 文, 問題].filter(Boolean).join('\n') }, 要素('strong', {}, 名), ' ' + 文, 問題 && 要素('span.誤り', {}, ' ' + 問題));
    const 開くボタン = 表 => 表.source && ボタン('C# を開く', () => ソースを開く(表.source), '控えめ');
    async function ソースを開く(位置) {
        if (位置) {
            await 作業.実行('ソースを開いています。', () => IDE('openSource', { file: 位置.file, line: 位置.line, column: 位置.column }));
        }
    }
    async function 行を開く(表) {
        const 詳しく = await 作業.実行('表を調べています。', async 残り => 文脈.要求('objectDetails', { databaseId: (await 文脈.DB()).id, objectId: 表.path }, 残り));
        if (詳しく) {
            const { 画面: 名, 引数: 渡す } = 開く先(詳しく.object);
            文脈.開く(名, 渡す);
        }
    }
    const 当たる表々 = () => {
        const 文 = 探す欄.value.trim().toLowerCase();
        return 文 === '' ? [] : 見える.filter(表 => 表.path.toLowerCase().includes(文));
    };
    function 探した印() {
        const 当たり = new Set(当たる表々().map(表 => 表.path));
        const 探している = 探す欄.value.trim() !== '';
        箱々.forEach((箱, 表名) => 箱.classList.toggle('外れ', 探している && !当たり.has(表名)));
        件数.textContent = 探している ? `${当たり.size} 件（Enter で次へ）` : '';
    }
    function 次を探す(進む) {
        const 当たり = 当たる表々();
        if (当たり.length > 0) {
            const 今 = 当たり.findIndex(表 => 表.path === 選択?.表);
            選んで見せる({ 表: 当たり[今 < 0 ? 0 : (今 + 進む + 当たり.length) % 当たり.length].path });
        }
    }

    // 処理したキーは IDE へ渡さない。VS Code は Alt＋← を「前へ戻る」に使う。
    const 受け取った = 出来事 => { 出来事.preventDefault(); 出来事.stopPropagation(); };
    function 頭のキー(出来事, 表, 箱) {
        const 向き = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[出来事.key];
        if (向き && 出来事.altKey) {
            受け取った(出来事);
            if (!直せない理由()) {
                const { x, y } = 所(表.path);
                移す(表, 箱, { x: x + 向き[0] * 10, y: y + 向き[1] * 10 });
                枠.見せる({ ...所(表.path), 幅: 表の幅, 高さ: 頭の高さ });
            }
        } else if (出来事.key === 'ArrowDown') {
            受け取った(出来事);
            箱.querySelector('[data-列]')?.focus();
        } else if (出来事.key === 'Enter') {
            受け取った(出来事);
            ソースを開く(表.source);
        }
    }
    function 列のキー(出来事, 表, 列) {
        const 隣 = { ArrowUp: 'previousElementSibling', ArrowDown: 'nextElementSibling' }[出来事.key];
        if (隣 && !出来事.altKey) {
            受け取った(出来事);
            出来事.currentTarget[隣]?.focus();
        } else if (出来事.key === 'Enter' && !直せない理由()) {
            受け取った(出来事);
            足す(表.path, undefined, 列.name);
        }
    }
    function 線のキー(出来事, 表, 関係) {
        const 操作 = { Enter: () => 選ぶ({ 表: 表.path, 名: 関係.name }), Delete: () => 消す(表.path, 関係.name), F2: () => 名前を変える(表.path, 関係.name) }[出来事.key];
        if (操作 && (出来事.key === 'Enter' || !直せない理由())) {
            受け取った(出来事);
            操作();
        }
    }

    const 面の点 = 出来事 => {
        const 縁 = 面.getBoundingClientRect();
        return { x: (出来事.clientX - 縁.left) / 枠.倍率, y: (出来事.clientY - 縁.top) / 枠.倍率 };
    };
    /**
     * 押したまま動かす間の処理。5px 動くまでは始めない。動く(点, 始めの点, 出来事) の点は面の中の位置なので、途中でスクロールしてもずれない。
     * 終わる は 'クリック'(動かさずに離した)・'離した'・'やめた'(Esc や中断)のどれかで呼ぶ。
     */
    function 追う(出来事, 動く, 終わる) {
        if (出来事.button !== 0 || 追跡中) {
            return;
        }
        出来事.preventDefault();
        const 元 = 出来事.currentTarget;
        元.focus({ preventScroll: true });
        元.setPointerCapture(出来事.pointerId);
        const 止める = new AbortController();
        const 条件 = { signal: 止める.signal };
        const 始 = 面の点(出来事);
        let 今 = 出来事;
        let 始めた = false;
        let 次の送り = 0;
        追跡中 = true;
        const 進める = () => { if (始めた) { 動く(面の点(今), 始, 今); } };
        // 枠の端に近い間は、ポインターが止まっていても送り続ける。
        const 送る = () => {
            次の送り = 0;
            const 縁 = 枠.枠.getBoundingClientRect();
            const 量 = (値, 小, 大) => 値 < 小 + 24 ? -12 : 値 > 大 - 24 ? 12 : 0;
            const 前 = [枠.枠.scrollLeft, 枠.枠.scrollTop];
            枠.枠.scrollBy(量(今.clientX, 縁.left, 縁.right), 量(今.clientY, 縁.top, 縁.bottom));
            if (前[0] !== 枠.枠.scrollLeft || 前[1] !== 枠.枠.scrollTop) {
                進める();
                次の送り = requestAnimationFrame(送る);
            }
        };
        const 終える = 結果 => {
            止める.abort();
            cancelAnimationFrame(次の送り);
            追跡中 = false;
            終わる(始めた ? 結果 : 'クリック');
            if (後で描く) {
                描く();
            }
        };
        元.addEventListener('pointermove', 別 => {
            今 = 別;
            始めた ||= Math.hypot(別.clientX - 出来事.clientX, 別.clientY - 出来事.clientY) >= 5;
            進める();
            if (始めた && 次の送り === 0) {
                次の送り = requestAnimationFrame(送る);
            }
        }, 条件);
        元.addEventListener('pointerup', 別 => { 今 = 別; 終える('離した'); }, 条件);
        元.addEventListener('pointercancel', () => 終える('やめた'), 条件);
        枠.枠.addEventListener('scroll', 進める, 条件);
        document.addEventListener('keydown', 別 => { if (別.key === 'Escape') { 受け取った(別); 終える('やめた'); } }, { ...条件, capture: true });
    }
    function 移す(表, 箱, 点) {
        const 新しい = { x: Math.max(0, Math.round(点.x)), y: Math.max(0, Math.round(点.y)) };
        手元.set(表.path, 新しい);
        Object.assign(箱.style, { left: 新しい.x + 'px', top: 新しい.y + 'px' });
        線を描く(表.path);
    }
    function 位置を書く(表名) {
        const 新しい = 手元.get(表名);
        // 書いている途中の位置は、もう頼んである。
        if (!新しい || 新しい.頼んだ) {
            return;
        }
        const 前 = 確か.get(表名);
        if (待ちの数 === 0 && 前.x === 新しい.x && 前.y === 新しい.y) {
            手元.delete(表名);
            return;
        }
        新しい.頼んだ = true;
        変える({ table: 表名, move: [新しい.x, 新しい.y] }, '位置を C# に書いています。', 作業, 新しい);
    }
    function 動かす(出来事, 表, 箱) {
        if (直せない理由()) {
            return;
        }
        const 前 = 手元.get(表.path);
        const 元の所 = 所(表.path);
        追う(出来事, (点, 始) => 移す(表, 箱, { x: 元の所.x + 点.x - 始.x, y: 元の所.y + 点.y - 始.y }), 結果 => {
            if (結果 === '離した') {
                位置を書く(表.path);
                線を描く();
                選んだ印();
            } else if (結果 === 'やめた') {
                if (前) {
                    手元.set(表.path, 前);
                } else {
                    手元.delete(表.path);
                }
                描く();
            }
        });
    }
    function 引く(出来事, 表, 列) {
        if (直せない理由()) {
            return;
        }
        if (!作業.実行中) {
            作業.消す();
        }
        const 仮の線 = 図形('path', { class: '仮の線' });
        const 当たり = 別 => {
            const 物 = document.elementFromPoint(別.clientX, 別.clientY);
            const [先, 箱] = [...箱々].find(([, 箱]) => 箱.contains(物)) ?? [];
            const 先の列 = 物?.closest?.('[data-列]')?.getAttribute('data-列');
            return 先 ? { 先, 箱, 先の列, 判定: 落とせるか(表, 列.name, 表を探す(先), 先の列) } : null;
        };
        const 片付ける = () => {
            仮の線.remove();
            吹き出し.hidden = true;
            箱々.forEach(箱 => 箱.classList.remove('受け先', '断る先'));
        };
        let 見つけた = null;
        追う(出来事, (点, 始, 別) => {
            見つけた = 当たり(別);
            const 判定 = 見つけた?.判定;
            箱々.forEach(箱 => {
                箱.classList.toggle('受け先', 箱 === 見つけた?.箱 && 判定?.可 === true);
                箱.classList.toggle('断る先', 箱 === 見つけた?.箱 && 判定?.可 === false);
            });
            const { x } = 所(表.path);
            const y = 所(表.path).y + 頭の高さ + (表.columns.indexOf(列) + 0.5) * 行の高さ;
            仮の線.setAttribute('d', `M${点.x > x + 表の幅 / 2 ? x + 表の幅 : x} ${y}L${点.x} ${点.y}`);
            仮の線.setAttribute('class', '仮の線' + (判定 ? 判定.可 ? ' 可' : ' 不可' : ''));
            線の絵.append(仮の線);
            吹き出し.textContent = 判定 ? 判定.文 : `${列.name} の参照先の表で離してください。Esc でやめます。`;
            吹き出し.classList.toggle('不可', 判定?.可 === false);
            吹き出し.hidden = false;
            Object.assign(吹き出し.style, { left: 別.clientX + 14 + 'px', top: 別.clientY + 18 + 'px' });
        }, 結果 => {
            片付ける();
            if (結果 === '離した' && 見つけた?.判定) {
                if (見つけた.判定.可) {
                    足す(表.path, 見つけた.先, 列.name, 見つけた.先の列);
                } else {
                    作業.知らせる(見つけた.判定.文, '注意');
                }
            }
        });
    }

    /** 失敗しても閉じず、入力を残す窓。返り値の関数で、決められない理由を出す(空なら決められる)。 */
    function 入力の窓(題, 本文, 決める文, 処理) {
        const 欄 = 作業欄();
        const 理由の欄 = 要素('p.注意', { 'aria-live': 'polite' });
        const 読み直す = ボタン('ソースを読み直す', async () => { if (await 読む(欄)) { 読み直す.hidden = true; 調べ直す?.(); } }, '控えめ');
        読み直す.hidden = true;
        let 理由 = '';
        const 決める = ボタン(決める文, async () => {
            決める.disabled = true;
            if (await 処理(欄)) {
                窓.close();
            } else {
                決める.disabled = 理由 !== '';
                読み直す.hidden = false;
            }
        });
        let 調べ直す;
        const 窓 = 要素('dialog', { onclose: () => 窓.remove(), onkeydown: 出来事 => { if (出来事.key === 'Enter' && 出来事.target.tagName === 'INPUT') { 出来事.preventDefault(); 決める.click(); } }, oncancel: 出来事 => { if (欄.実行中) { 出来事.preventDefault(); } } },
            要素('h1', {}, 題), 本文, 理由の欄, 欄.場所, 要素('div.道具', {}, ボタン('やめる', () => { if (!欄.実行中) { 窓.close(); } }, '控えめ'), 読み直す, 決める));
        document.body.append(窓);
        窓.showModal();
        return 調べる => {
            調べ直す = () => { 理由 = 直せない理由() || 調べる(); 理由の欄.textContent = 理由; 決める.disabled = 理由 !== '' || 欄.実行中; };
            調べ直す();
            return 調べ直す;
        };
    }
    function 足す(元, 先, 最初, 落とした列) {
        if (直せない理由() || 図面.tables.length === 0) {
            return;
        }
        if (!作業.実行中) {
            作業.消す();
        }
        元 ??= 図面.tables[0].path;
        先 ??= 図面.tables.find(表 => 表.path !== 元 && 表.columns.some(列 => 列.primaryKey))?.path ?? 元;
        const 表を選ぶ = (名, 値) => 要素('select', { 'aria-label': 名, onchange: () => 対応を描く() }, 図面.tables.map(表 => 要素('option', { value: 表.path, selected: 表.path === 値 }, 表.path)));
        const 対応の欄 = 要素('div.全幅');
        const [元の欄, 先の欄] = [表を選ぶ('表', 元), 表を選ぶ('参照先', 先)];
        let 手で書いた = false;
        let 対応 = [];
        const 名の欄 = 要素('input', { 'aria-label': '名前', oninput: () => { 手で書いた = 名の欄.value.trim() !== ''; 調べ直す(); } });
        const 名を付ける = () => {
            if (!手で書いた) {
                名の欄.value = ['FK', 末尾(元の欄.value), 末尾(先の欄.value), ...対応.map(項目 => 項目.値).filter(Boolean)].join('_');
            }
        };
        const 対応を描く = () => {
            対応 = 対応を決める(表を探す(元の欄.value), 表を探す(先の欄.value), 元の欄.value === 元 ? 最初 : undefined, 先の欄.value === 先 ? 落とした列 : undefined);
            入れ替え(対応の欄, 対応.map(項目 => 要素('div.対応する列', {}, 要素('select', { 'aria-label': 項目.先 + ' に対応する列', onchange: 出来事 => { 項目.値 = 出来事.currentTarget.value; 名を付ける(); 調べ直す(); } },
                要素('option', { value: '', selected: 項目.値 === '' }, '（列を選ぶ）'), 項目.候補.map(名 => 要素('option', { value: 名, selected: 名 === 項目.値 }, 名))), ` → ${項目.先}`)));
            名を付ける();
            調べ直す?.();
        };
        let 調べ直す;
        対応を描く();
        const 窓 = 入力の窓('外部キーを足す', 要素('div.欄', {}, 要素('label', {}, '表'), 元の欄, 要素('label', {}, '参照先'), 先の欄, 要素('label', {}, '列の対応'), 対応の欄, 要素('label', {}, '名前'), 名の欄), '足す', async 欄 => {
            const 名 = 名の欄.value.trim();
            const 表名 = 元の欄.value;
            const 新しい = await 変える({ table: 表名, add: { name: 名, referencedTable: 先の欄.value, columns: 対応.map(項目 => 項目.値), referencedColumns: 対応.map(項目 => 項目.先) } }, '外部キーを C# に書いています。', 欄);
            if (新しい && 新しい.tables.find(表 => 表.path === 表名)?.relations.some(関係 => 関係.name === 名)) {
                選んで見せる({ 表: 表名, 名 });
            }
            return 新しい;
        });
        調べ直す = 窓(() => {
            const [子, 親] = [表を探す(元の欄.value), 表を探す(先の欄.value)];
            return 子 && 親 ? 足せない理由(図面.tables, 子, 親, 対応, 名の欄.value.trim()) : '選んだ表が、ソースからなくなりました。';
        });
    }
    function 名前を変える(表名, 前の名) {
        const 名の欄 = 要素('input', { 'aria-label': '新しい名前', value: 前の名, oninput: () => 調べ直す() });
        const 窓 = 入力の窓('外部キーの名前を変える', 要素('div.欄', {}, 要素('label', {}, '今の名前'), 要素('span', {}, 前の名), 要素('label', {}, '新しい名前'), 名の欄), '変える', async 欄 => {
            const 名 = 名の欄.value.trim();
            const 新しい = await 変える({ table: 表名, rename: { name: 前の名, newName: 名 } }, '名前を C# に書いています。', 欄);
            if (新しい) {
                選ぶ({ 表: 表名, 名 });
            }
            return 新しい;
        });
        const 調べ直す = 窓(() => 名の欄.value.trim() === 前の名 ? '今と違う名前を入力してください。' : 名の理由(図面.tables, 名の欄.value.trim()));
        名の欄.focus();
        名の欄.select();
    }
    async function 消す(表名, 名) {
        if (await 確認('外部キーを消しますか？', 要素('p', {}, `${表名} の ${名} を C# から消します。DB には、F5 と公開で反映します。`), [{ 文: '消す', 値: true, 組: '危険' }])) {
            await 変える({ table: 表名, remove: 名 }, '外部キーを C# から消しています。');
        }
    }
    await 読む();
    return { ソース更新: 新しい => {
        if (!新しい.errors.length && !待ちの数 && 図面?.revision !== 新しい.revision) {
            戻す.length = やり直す.length = 0;
            受ける(新しい);
        }
    } };
}
function 使い方() {
    return 要素('ul.関係の使い方', {}, ['変更は Schema プロジェクトの C# に書きます。DB には、F5 と公開で反映します。', '列を参照先の表へ引くと、外部キーを足せます。',
        '表の頭を引くと動きます。Alt＋矢印キーでも動きます。「自動整列」は、手動の位置を保つか、全表または選択表の位置を解除します。位置変更は Ctrl+Z で取り消せます。', '表の頭をダブルクリックするか Enter を押すと、C# を開きます。',
        '線を選んで、F2 で名前を変え、Delete で消します。', 'Ctrl＋ホイールで拡大・縮小し、背景を引いて見る場所を動かします。'].map(文 => 要素('li', {}, 文)));
}
function 凡例() {
    const 見本 = (任意, 組 = '') => 図形('svg', { width: 46, height: 14, 'aria-hidden': 'true' }, 図形('g', { class: '辺' + 組 }, 図形('path', { class: '線', d: 'M1 7H44' }), 元の印(1, 7, 1, 任意), 先の印(45, 7, -1)));
    return 要素('div.凡例.関係の凡例', {}, 要素('span', {}, 見本(false), '必須の参照（矢じりが参照先）'), 要素('span', {}, 見本(true), 'NULL を許す参照'), 要素('span', {}, 見本(false, ' 誤り線'), '正しくない外部キー'),
        要素('span', {}, アイコン('主キー'), '主キー'), 要素('span', {}, アイコン('リレーションシップ'), '外部キー'));
}
export const 画面 = {
    関係: { 題: () => 'リレーションシップ', 共通: true, 一つだけ: true, 描く: 関係を描く }
};

import { 要素, ボタン, 入れ替え, 作業欄, 確認, エラー, 右クリック } from '../dom.js';
import { 表, 一覧 } from '../grid.js';
import { 行の変更, 入力値, 表示値 } from '../rows.js';
import { IDE, VSCodeである } from '../host.js';
import { アイコン } from '../icons.js';
import { 種類, 物の種類, 値だけ, 完全名, 開く先, 短い型, 制約々, 全部読む, 中身を読む, ツリー名, 変更を引く, 変更の印, 反映の仕方 } from '../catalog.js';

/** スキーマごとの表・ビュー・関数。システム が真なら System スキーマだけ、偽ならそれ以外を返す。 */
/** 変更の前と後で違う行。行の数が変わるファイルは、違う範囲をまとめて1つにする。 */
export function 直る場所(changes) {
    // 名前の変更の記録は、使っている場所ではない。
    return changes.filter(({ path }) => path !== '名前の変更の記録.cs').flatMap(({ path, before, after }) => {
        const 前 = before.split(/\r?\n/);
        const 後 = after.split(/\r?\n/);
        if (前.length === 後.length) {
            return 前.flatMap((行, i) => 行 === 後[i] ? [] : [{ path, line: i + 1, before: 行.trim(), after: 後[i].trim() }]);
        }
        let 頭 = 0;
        let 尾 = 0;
        while (頭 < 前.length && 前[頭] === 後[頭]) 頭++;
        while (尾 < Math.min(前.length, 後.length) - 頭 && 前[前.length - 1 - 尾] === 後[後.length - 1 - 尾]) 尾++;
        return [{ path, line: 頭 + 1, before: 前.slice(頭, 前.length - 尾).join('\n'), after: 後.slice(頭, 後.length - 尾).join('\n') }];
    });
}
export async function ツリー(文脈, システム = false, 受信) {
    const DB = await 文脈.DB();
    const items = (await 全部読む(条件 => 文脈.要求('schemas', 条件), { databaseId: DB.id })).filter(スキーマ => (スキーマ.name === 'System') === システム);
    const 定義 = !システム && VSCodeである && 文脈.対象 === 'development' ? 受信 ?? await 文脈.要求('schemaDiagram') : null;
    if (定義?.errors.length) throw new Error(定義.errors[0].message);
    for (const 物 of 定義?.objects ?? []) {
        if (物.schema !== 'System' && !items.some(項目 => 項目.name === 物.schema)) items.push({ name: 物.schema });
    }
    // 名前のないスキーマ1つだけなら、段を作らずに中身を出す。
    const 段なし = items.length === 1 && !items[0].name;
    const 状態 = 変更を引く(文脈.変更?.());
    const 定義の釦 = 物 => 物.schema !== 'System' && ボタン('定義を開く', () => 定義へ(文脈, ソース名(物)).catch(誤り => エラー('定義を開けません。\n' + 誤り.message)), '行の操作');
    // 開いている所は、中身がそろってから渡す。先に空で出すと、読み直すたびに位置が動く。
    const 初めの読み = [];
    // 開閉は、読み直しても、利用者が決めたままにする。
    const 開く枠 = (鍵, 初め, 題, ...中身) => {
        const 名 = 文脈.対象 + '|' + 鍵;
        const 枠 = 要素('details', { open: 文脈.開閉?.get(名) ?? 初め, ontoggle: () => 文脈.開閉?.set(名, 枠.open) }, 題, 中身);
        return 枠;
    };
    const ソース名 = 物 => 物.現在の経路 ?? 物.id;
    const 列を引く = 物 => 物.kind !== 'Table' || 物.schema === 'System' || 文脈.対象 !== 'development' ? {} : {
        draggable: true,
        ondragstart(事象) {
            const 行 = 事象.currentTarget;
            if (行.querySelector('input')) return 事象.preventDefault();
            事象.dataTransfer.effectAllowed = 'link';
            事象.dataTransfer.setData('application/x-seamless-column', JSON.stringify([ソース名(物), 行.dataset.column]));
        }
    };
    // 列の名前を変えられる物。型を変えられるのは表の列だけ。
    const 列に名前がある = ['Table', 'View', 'TableFunction'];
    const 編集 = (物, 表示, 型か) => {
        if (!表示 || 表示.hidden || 文脈.対象 !== 'development') return;
        const 行 = 表示.closest('.枝,button');
        const 列 = 行.dataset.column;
        const 元 = 型か ? 表示.textContent : 列 ?? 物.現在名 ?? 物.name;
        const 欄 = 要素('input.名前編集', { value: 元, 'aria-label': 型か ? '列の型' : '名前', spellcheck: false });
        const 経路 = ソース名(物);
        const 読み = 文脈.要求('schemaDiagram').then(図 => ({ 図 }), 誤り => ({ 誤り }));
        const 候補 = 型か && 要素('datalist', { id: '型' + crypto.randomUUID() }, ['int', 'long', 'decimal', 'double', 'float', 'string', 'bool', 'byte', 'short', 'Guid', 'DateTime', 'DateOnly', 'TimeOnly'].map(value => 要素('option', { value })));
        if (候補) {
            欄.setAttribute('list', 候補.id);
            表示.after(候補);
        }
        表示.hidden = true;
        表示.after(欄);
        let 完了 = false;
        let 閉じた = false;
        const 終了 = () => {
            // 入力欄を外すと blur が出て、もう一度呼ばれる。
            if (閉じた) return;
            閉じた = true;
            完了 = true;
            欄.dispatchEvent(new Event('編集終了'));
            欄.remove();
            if (候補) 候補.remove();
            表示.hidden = false;
        };
        const 確定 = async 続き => {
            if (完了) return;
            const 値 = 欄.value.trim();
            if (!値 || 元 === 値) {
                終了();
                続き?.();
                return;
            }
            if (!型か && !/^[_\p{L}][\p{L}\p{N}_\p{M}]*$/u.test(値)) {
                欄.setCustomValidity('有効な名前を入力してください。');
                欄.reportValidity();
                return;
            }
            完了 = true;
            欄.readOnly = true;
            try {
                const { 図, 誤り } = await 読み;
                if (誤り) throw 誤り;
                if (型か) {
                    const 影響 = 関連列(図.tables, 経路, 列);
                    if (影響.length > 1 && !await 確認('関連する列の型を変更します', 要素('div', {}, 影響.map(名前 => 要素('p', {}, 名前 + ' → ' + 値.replace(/\?$/, '') + '（関連列の NULL 許容性は維持）'))), [{ 文: '変更する', 値: true }])) {
                        終了();
                        return;
                    }
                }
                const 変更 = { revision: 図.revision, table: 経路, member: { column: 列, value: 値, changeType: 型か } };
                if (!型か) {
                    const { changes, unresolved = [] } = await 文脈.要求('previewSchemaEdit', 変更);
                    // ほかの所へ移って入力を取り消したときは、何もしない。
                    if (!欄.isConnected) return;
                    const 場所 = 直る場所(changes);
                    // 宣言の1行だけなら、使っている場所はない。
                    const 本文 = 要素('div.直る場所', {},
                        場所.map(({ path, line, before, after }) => 要素('p', {}, 要素('strong', {}, path + ' ' + line + '行'), 要素('span.前', {}, before), 要素('span', {}, after))),
                        unresolved.length > 0 && 要素('h2', {}, '直せたか分からない場所（自分で確かめてください）'),
                        unresolved.map(({ path, line, text }) => 要素('p', {}, 要素('strong', {}, path + ' ' + line + '行'), 要素('span', {}, text))));
                    if ((場所.length > 1 || unresolved.length > 0) && !await 確認('使っている場所も直します', 本文, [{ 文: 場所.length + 'か所を直す', 値: true }])) {
                        終了();
                        return;
                    }
                }
                await 文脈.要求('editSchemaDiagram', 変更);
                if (!列) {
                    物.現在の経路 = 経路.slice(0, 経路.lastIndexOf('.') + 1) + 値;
                    文脈.改名?.(経路, 物.現在の経路);
                    物.現在名 = 値;
                    表示.textContent = ツリー名({ ...物, name: 値 });
                } else {
                    if (!型か) 行.dataset.column = 値;
                    表示.textContent = 値;
                }
                終了();
                続き?.();
            } catch (失敗) {
                if (欄.isConnected && document.activeElement === 欄) {
                    完了 = false;
                    欄.readOnly = false;
                    欄.setCustomValidity(失敗.message);
                    欄.reportValidity();
                } else {
                    終了();
                    エラー(失敗.message);
                }
            }
        };
        欄.addEventListener('input', () => 欄.setCustomValidity(''));
        // 確定するのは Enter と Tab だけ。ほかの所へ移ったら、入力は取り消す。
        欄.addEventListener('blur', 終了);
        for (const 種 of ['click', 'dblclick', 'pointerdown']) 欄.addEventListener(種, 事象 => 事象.stopPropagation());
        欄.addEventListener('keydown', 事象 => {
            事象.stopPropagation();
            if (事象.isComposing || 事象.keyCode === 229) return;
            if (事象.key === 'Escape') {
                事象.preventDefault();
                終了();
                行.focus();
            } else if (事象.key === 'Enter') {
                事象.preventDefault();
                確定(() => 行.focus());
            } else if (事象.key === 'Tab' && 列 && 事象.shiftKey === 型か) {
                事象.preventDefault();
                確定(() => 編集(物, 行.querySelector(型か ? '.列名' : '.列型'), !型か));
            } else if (型か && ((事象.altKey && 事象.key === 'ArrowDown') || (事象.ctrlKey && 事象.code === 'Space'))) {
                事象.preventDefault();
                欄.showPicker?.();
            }
        });
        欄.focus();
        欄.select();
    };
    const 移動 = (物, 列) => {
        if (物.schema === 'System') return {};
        const 右の操作 = 出来事 => {
            出来事.preventDefault();
            出来事.stopPropagation();
            const 行 = 出来事.currentTarget;
            const 名前欄 = 行.querySelector('.列名');
            const 型欄 = 行.querySelector('.列型');
            const 編集できる = 文脈.対象 === 'development';
            const 列の行 = 行.dataset.column !== undefined || 行.classList.contains('列');
            右クリック(出来事, [
                !列の行 && !物.未反映 && { 文: '開く', 処理: () => { const { 画面, 引数 } = 開く先(物); 文脈.開く(画面, 引数); } },
                { 文: '定義を開く', 鍵: 'Enter', 処理: () => 定義へ(文脈, ソース名(物), 物.kind === 'Table' ? 行.dataset.column ?? 列 : 列).catch(誤り => エラー('定義を開けません。\n' + 誤り.message)) },
                編集できる && 名前欄 && { 文: '名前を変更', 鍵: 'F2', 処理: () => 編集(物, 名前欄, false) },
                編集できる && 型欄 && { 文: '型を変更', 処理: () => 編集(物, 型欄, true) }
            ]);
        };
        const 開く = 出来事 => {
            出来事.preventDefault();
            出来事.stopPropagation();
            定義へ(文脈, ソース名(物), 物.kind === 'Table' ? 出来事.currentTarget.dataset.column ?? 列 : 列).catch(誤り => エラー('定義を開けません。\n' + 誤り.message));
        };
        return {
            oncontextmenu: 右の操作,
            ondblclick: 出来事 => {
                const 表示 = 出来事.target.closest('.列名,.列型');
                if (表示 && !出来事.ctrlKey && 文脈.対象 === 'development') {
                    出来事.preventDefault();
                    編集(物, 表示, 表示.classList.contains('列型'));
                } else 開く(出来事);
            },
            onkeydown: 出来事 => {
                if (出来事.isComposing) return;
                if (出来事.key === 'Enter') return 開く(出来事);
                if (出来事.key === 'F2' && 文脈.対象 === 'development') {
                    出来事.preventDefault();
                    return 編集(物, 出来事.currentTarget.querySelector('.列名'), false);
                }
                const 枠 = 出来事.currentTarget.closest('details');
                if (枠 && ['ArrowRight', 'ArrowLeft'].includes(出来事.key)) {
                    出来事.preventDefault();
                    枠.open = 出来事.key === 'ArrowRight';
                    if (!枠.open) 枠.querySelector('summary button')?.focus();
                }
            }
        };
    };
    const 項目 = 物 => {
        const { 名, 印 } = 物の種類(物);
        if (物.kind === 'Function') {
            const { 画面, 引数 } = 開く先(物);
            return 要素('button', { type: 'button', 'data-key': 文脈.鍵?.(画面, 引数), title: 物.引数エラー ?? 名 + ' ' + ツリー名(物), onclick: () => 文脈.開く(画面, 引数) }, アイコン(印), ツリー名(物));
        }
        const 変更 = 変更の印[状態(物)];
        const { 画面, 引数 } = 開く先(物);
        const 釦 = 要素('button' + (変更 ? '.' + 変更.組 : ''), { ...移動(物), 'data-object': 物.id, type: 'button', 'data-key': 文脈.鍵?.(画面, 引数), title: `${名} ${完全名(物)}` + (変更 ? `\n${変更.文}\n${反映の仕方[文脈.対象]}` : ''), onclick: 事象 => { if (事象.ctrlKey && 物.schema !== 'System') 移動(物).ondblclick(事象); else if (事象.detail < 2 && !物.未反映) 文脈.開く(画面, 引数); } }, アイコン(印), 要素('span' + (['Table', 'View', 'ScalarFunction', 'TableFunction', 'StoredProcedure'].includes(物.kind) ? '.列名' : ''), {}, ツリー名(物)), 変更 && 要素('span.変更印', { 'aria-label': 変更.文 }, 変更.印));
        if (値だけ(物)) {
            return 要素('div.行', {}, 釦, 定義の釦(物));
        }
        const 列々 = 要素('div');
        const 枠 = 開く枠('物 ' + 物.id, false, 要素('summary.物', {}, 釦, 定義の釦(物)), 列々);
        const 読む = async () => {
            if (!枠.open || 列々.読んだ) {
                return;
            }
            列々.読んだ = true;
            try {
                const 保存 = 物.未反映 ? {} : await 文脈.要求('objectDetails', { databaseId: DB.id, objectId: 物.id });
                if (物.未反映 && !物.ソース表) {
                    入れ替え(列々, 要素('p.薄い', {}, '結果列はビルド後に表示します。'));
                    return;
                }
                const 詳細 = 物.ソース表 ? { ...保存, columns: 物.ソース表.columns, keyMembers: 物.ソース表.columns.filter(列 => 列.primaryKey), foreignKeys: 物.ソース表.relations } : 保存;
                入れ替え(列々, 列の説明(詳細).map(({ 列, 主キー, 参照 }) => 要素('p.枝.列', { ...列を引く(物), 'data-object': 物.id, tabIndex: 0, 'data-column': 列に名前がある.includes(物.kind) ? 列.clrMemberName ?? 列.name : undefined, ...移動(物, 物.kind === 'Table' ? 列.clrMemberName ?? 列.name : undefined), title: [`${列.displayName ?? 列.name}: ${短い型(列)}`, 主キー && '主キー', ...参照.map(関係 => `${関係.referencedTable} を参照（${関係.name}）`)].filter(Boolean).join('\n') }, 要素('span.印', {}, 主キー ? アイコン('主キー') : 参照.length > 0 ? アイコン('右') : ''), 要素(列に名前がある.includes(物.kind) ? 'span.列名' : 'span', {}, 列.displayName ?? 列.name), 要素(物.kind === 'Table' ? 'span.列型.薄い' : 'span.結果型.薄い', {}, 短い型(列)))),
                    制約々(詳細).map(({ 名, 文 }) => 要素('p.枝.列', { title: `${名}: ${文}` }, 要素('span.印', {}, アイコン('確認')), 名, 要素('span.薄い', {}, ' ' + 文))));
            } catch (誤り) {
                列々.読んだ = false;
                入れ替え(列々, 要素('p.誤り', {}, 誤り.message));
            }
        };
        枠.addEventListener('toggle', 読む);
        初めの読み.push(読む());
        return 枠;
    };
    const 枠々 = items.map((スキーマ, 位置) => {
        const 中 = 要素('div');
        const 枠 = 段なし ? 中 : 開く枠('スキーマ ' + スキーマ.name, items.length === 1 || 位置 === 0, 要素('summary', {}, スキーマ.name || '（スキーマなし）'), 中);
        let 読んだ = false;
        const 読む = async () => {
            if (読んだ || (!段なし && !枠.open)) {
                return;
            }
            読んだ = true;
            try {
                const 条件 = { databaseId: DB.id, schema: スキーマ.name };
                入れ替え(中, (await 中身を読む(文脈.要求, 条件, 定義)).map(({ 鍵, 名, 文, 印, 物々, 開く }) =>
                    開く枠('見出し ' + スキーマ.name + ' ' + 鍵, 開く, 要素('summary', { title: 文 ?? '' }, アイコン(印), 名, 要素('span.薄い', {}, ' ' + 物々.length)), 物々.map(項目))));
                文脈.選択を示す?.();
            } catch (誤り) {
                読んだ = false;
                入れ替え(中, 要素('p.誤り', {}, 誤り.message), ボタン('もう一度読み込む', 読む, '控えめ'));
            }
        };
        枠.addEventListener('toggle', 読む);
        初めの読み.push(読む());
        return 枠;
    });
    // スキーマを読む間に、開いている物の列の読みが加わる。
    for (let 数 = 0; 数 < 初めの読み.length; 数++) {
        await 初めの読み[数];
    }
    return 枠々;
}
/** 今の C# の中の、宣言の場所を開く。 */
const 定義へ = async (文脈, id, column) => IDE('openSource', await 文脈.要求('sourceLocation', { objectId: id, column }));
/** 列ごとに、主キーかどうかと、指している外部キーをまとめる。 */
function 列の説明({ columns, keyMembers, foreignKeys }) {
    const 主キー = new Set(keyMembers.map(({ name }) => name));
    return columns.map(列 => ({ 列, 主キー: 主キー.has(列.name), 参照: (foreignKeys ?? []).filter(関係 => 関係.columns.includes(列.clrMemberName ?? 列.name)) }));
}

// サーバーが書き込みを断ったと分かる誤り。これ以外では、保存できたかどうかが分からない。
const 断られた = /^(Validation|Constraint|RowConflict|SchemaMismatch|Conflict|InvalidRequest|Unsupported|NotFound|Limit|Stopped|Forbidden|Unauthorized|AccessDenied)$/;
const 一度に読む行数 = 200;
/** id は C# での経路。SQL の名前(名)とは違うことがあるので、サーバーへは id を送る。 */
async function 表を描く(場所, { 名, id = 名 }, 文脈) {
    let DB = await 文脈.DB();
    const 作業 = 作業欄();
    const 枠 = 要素('div');
    const 競合欄 = 要素('div');
    let 結果;
    let 変更;
    let 格子;
    let 結果不明 = false;
    const 保存 = ボタン('変更を保存', 保存する);
    const 元に戻す = ボタン('元に戻す', () => 出す(結果, new 行の変更(結果.rows, 結果.columns)), '控えめ');
    // 絞り込み・コピー・件数も、操作の列に並べる。
    const 絞り = 要素('span.道具の組');
    const 変えた数 = 要素('span.注意');
    const 続きを読むボタン = ボタン('続きの行を読み込む', 続きを読む, '控えめ');
    const 案内 = 要素('p.薄い', { hidden: true }, '末尾の ＊ の行に書くと追加。矢印・Enter・Tab で移動、F2 で文字の編集、Alt+Enter で改行、Esc で取り消し、Alt+Delete で行の削除、Ctrl+Z で元に戻し、Ctrl+Y でやり直し、Ctrl+S で保存。Shift+↑↓ と Shift+Space で行を選び、Delete で選んだ行を削除。左端の列で ← を押すと行番号へ移り、Ctrl+C でコピー、＊ の行に Ctrl+V で複数行を追加。');
    const 注意 = 要素('p.注意', { hidden: true }, '取引を通さない表です。保存の途中で失敗しても、それまでの書き込みは取り消せません。同時に行われた他の変更も、見つけられないことがあります。');
    入れ替え(場所, 要素('div.道具', {}, 保存, 元に戻す, ボタン('読み直す', 読み直す, '控えめ'), ボタン('使い方', () => { 案内.hidden = !案内.hidden; }, '控えめ'), 絞り, 変えた数), 案内, 注意, 作業.場所, 競合欄, 枠, 続きを読むボタン);

    function 数える() {
        if (!結果不明) {
            作業.消す();
        }
        文脈.未保存?.(変更.件数);
        // 押す直前にボタンの位置がずれないように、出したり消したりせず、数も文に入れない。
        保存.disabled = 元に戻す.disabled = 変更.件数 === 0 || 結果不明;
        変えた数.textContent = 変更.件数 > 0 ? `変更 ${変更.件数} 行` : '';
    }
    const 頼む = (条件, 残り) => 文脈.要求('readRows', { database: DB.name, table: id, ...条件 }, 残り);
    const 版の条件 = 元 => ({ expectedVersion: 元.version, ...元.runtimeSchemaRevision === undefined ? {} : { runtimeSchemaRevision: 元.runtimeSchemaRevision } });
    /** 先頭から、今までに出していた件数まで読む。 */
    async function 先頭から(件数, 残り) {
        const 受けた = await 頼む({ limit: 一度に読む行数 }, 残り);
        while (受けた.hasMore && 受けた.rows.length < 件数) {
            const 次 = await 頼む({ limit: 一度に読む行数, cursor: 受けた.nextCursor, ...版の条件(受けた) }, 残り);
            受けた.rows.push(...次.rows);
            受けた.hasMore = 次.hasMore;
            受けた.nextCursor = 次.nextCursor;
        }
        受けた.columns ??= Object.keys(受けた.rows[0]?.values ?? {}).map(name => ({ name }));
        return 受けた;
    }
    function 出す(受けた, 新しい変更) {
        // 読み直した後の表では、前の操作は戻せない。
        格子?.捨てる();
        結果 = 受けた;
        変更 = 新しい変更;
        結果不明 = false;
        注意.hidden = !結果.valueComparisonOnly;
        格子 = 表(結果.columns, 変更.値, { 変更, 全体: 文脈.履歴, 見せる: 文脈.見せる, 可能: () => !枠.inert, 変わった: 数える, 保存: () => { if (!保存.disabled) { 保存する(); } }, 主キー: new Set((結果.keyMembers ?? []).map(({ name }) => name)), 補足: 結果.hasMore ? '（続きあり）' : '' });
        入れ替え(枠, 格子.場所);
        入れ替え(絞り, 格子.道具);
        続きを読むボタン.hidden = !結果.hasMore;
        数える();
        競合を見せる();
    }
    async function 読む() {
        const 受けた = await 作業.実行('読み込んでいます。', 残り => 先頭から(変更?.元.length ?? 0, 残り), { 読み: true });
        if (受けた) {
            出す(受けた, new 行の変更(受けた.rows, 受けた.columns));
        }
        return Boolean(受けた);
    }
    async function 入力を残して読む() {
        const 受けた = await 作業.実行('入力を残して読み直しています。', async 残り => {
            const 新しい = await 先頭から(変更.元.length, 残り);
            for (const key of 変更.足りないキー(新しい.rows)) {
                if (新しい.hasMore) {
                    const { rows } = await 頼む({ limit: 1, key, ...版の条件(新しい) }, 残り);
                    新しい.rows.push(...rows);
                }
            }
            return { 新しい, 変更: 変更.引き継ぐ(新しい.rows, 新しい.columns) };
        });
        if (受けた) {
            出す(受けた.新しい, 受けた.変更);
            作業.知らせる(変更.競合.length > 0 ? `入力を残して読み直しました。DB と食い違う所が ${変更.競合.length} か所あります。` : '入力を残して読み直しました。値を確かめてから保存してください。', 変更.競合.length > 0 ? '注意' : '良好');
        }
    }
    async function 読み直す() {
        const 答え = 変更?.件数 > 0 ? await 確認('保存していない変更があります', 要素('p', {}, `${変更.件数} 行の変更があります。`), [{ 文: '入力を残して読み直す', 値: '残す' }, { 文: '変更を捨てて読み直す', 値: '捨てる', 組: '危険' }], 文脈.対象名) : '捨てる';
        if (答え === '残す') {
            await 入力を残して読む();
        } else if (答え === '捨てる') {
            await 読む();
        }
    }
    async function 続きを読む() {
        続きを読むボタン.disabled = true;
        const 受けた = await 作業.実行('続きの行を読み込んでいます。', 残り => 頼む({ limit: 一度に読む行数, cursor: 結果.nextCursor, ...版の条件(結果) }, 残り), { 失敗: やり直し });
        続きを読むボタン.disabled = false;
        if (!受けた) {
            return;
        }
        // 主キーで1行ずつ読んだ行は、続きにもう一度出てくる。
        const ある = new Set(変更.元.map(行 => JSON.stringify(行.key)));
        変更.続ける(受けた.rows.filter(行 => !ある.has(JSON.stringify(行.key))));
        結果.hasMore = 受けた.hasMore;
        結果.nextCursor = 受けた.nextCursor;
        続きを読むボタン.hidden = !結果.hasMore;
        格子.補足を変える(結果.hasMore ? '（続きあり）' : '');
        格子.描く();
    }
    const 残して読み直す = [{ 文: '入力を残して読み直す', 処理: 入力を残して読む }];
    const やり直し = 誤り => /^(RowConflict|SchemaMismatch|Conflict)$/.test(誤り.code) ? { 操作々: 残して読み直す } : {};
    function 競合を見せる() {
        const 選ぶ = (項目, 自分を使う) => {
            変更.解決(項目, 自分を使う);
            格子.描く();
            数える();
            競合を見せる();
        };
        const 文 = 値 => 値 === null || 値 === undefined ? 'NULL' : 表示値(値);
        const 説明 = { 行が消えた: '直した行が、DB で削除されました', 消す行が変わった: '削除する行が、DB で変更されました' };
        const 選び方 = { 値: ['自分の値', 'DB の値'], 行が消えた: ['新しい行として残す', '入力を捨てる'], 消す行が変わった: ['それでも削除する', '削除をやめる'] };
        入れ替え(競合欄, 変更.競合.length > 0 && [要素('h2.注意', {}, 'DB と食い違う変更'),
            一覧([{ 名: '行', 値: ({ キー }) => 文(キー) }, { 名: '列', 値: ({ 列 }) => 列 ?? '' },
                { 名: '内容', 値: 項目 => 項目.種類 === '値' ? `読んだとき「${文(項目.元)}」→ 自分「${文(変更.値[項目.位置][項目.列])}」、DB「${文(項目.DB)}」` : 説明[項目.種類] },
                { 名: '使う方', 値: 項目 => 要素('div.道具', {}, 選び方[項目.種類].map((名前, 番号) => ボタン(名前, () => 選ぶ(項目, 番号 === 0), '控えめ'))) }], 変更.競合)]);
    }
    async function 保存する() {
        if (枠.inert) {
            return;
        }
        const 位置 = 格子.今のセル();
        const 問題 = 変更.問題();
        if (問題) {
            await 作業.知らせる(問題, '誤り');
            // 直す欄へ戻す。絞り込みで隠れているときは、元の所へ戻す。
            格子.誤りへ() || 格子.セルへ(位置);
            return;
        }
        if (文脈.対象 === 'production' && !await 確認('運用用の行を変更します', 要素('p', {}, `${名} の ${変更.件数} 行を変更します（削除 ${変更.消す.size} 行）。運用中のデータです。`), [{ 文: '運用用に保存', 値: true, 組: '危険' }], 文脈.対象名)) {
            格子.セルへ(位置);
            return;
        }
        // 保存の間に書いた値は、読み直しで消える。終わるまで入力を止める。
        枠.inert = true;
        const 済み = await 作業.実行('保存しています。', () => 文脈.要求('commitRows', { database: DB.name, expectedVersion: 結果.version, operationId: crypto.randomUUID(), changes: 変更.要求(id, 結果.runtimeSchemaRevision) }), {
            失敗: 誤り => {
                if (断られた.test(誤り.code)) {
                    return やり直し(誤り);
                }
                結果不明 = true;
                保存.disabled = true;
                return { 補足: '保存できたかどうかを確かめられませんでした。読み直して、DB の値を確かめてください。', 操作々: 残して読み直す };
            }
        });
        if (済み) {
            // 保存した入力は、読み直しに失敗しても、もう一度送らない。
            変更 = new 行の変更(変更.元, 変更.列々);
            const 読めたか = await 読む();
            if (読めたか) {
                作業.知らせる(`${済み.changedRows} 行を保存しました。`, '良好');
            } else {
                結果不明 = true;
                保存.disabled = true;
                作業.知らせる(`${済み.changedRows} 行を保存しましたが、読み直せませんでした。「読み直す」を押してください。`, '注意');
            }
        }
        枠.inert = false;
        格子.セルへ(位置);
    }
    await 読む();
    /** DB が起動し直されたら、行を読み直す。入力の途中なら、消さずに知らせるだけにする。 */
    async function 状態が変わった() {
        if (作業.実行中) {
            return;
        }
        DB = await 文脈.DB();
        if (変更?.件数 > 0) {
            作業.知らせる('DB が起動し直されました。保存する前に、読み直して値を確かめてください。', '注意', 残して読み直す);
        } else {
            await 読む();
        }
    }
    return { 状態が変わった, 名前が変わった(新しい) { ({ 名, id = 名 } = 新しい); }, 片付ける: () => 格子?.捨てる(), 閉じてよいか: () => {
        if (!変更 || 変更.件数 === 0 || 変更.捨てる) {
            return true;
        }
        変更.捨てる = true;
        作業.知らせる(`保存していない変更が ${変更.件数} 行あります。捨てる場合は、もう一度閉じてください。`, '注意');
        return false;
    } };
}

const 欄々 = [{ 名: '名前', 値: 列 => 列.displayName ?? 列.name }, { 名: '型', 値: 短い型 }];
async function 対象を描く(場所, { 名, id, 種類 }, 文脈) {
    let DB = await 文脈.DB();
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 引数欄 = new Map();
    入れ替え(場所, 作業.場所, 下);
    await 定義を描く();
    async function 定義を描く() {
        引数欄.clear();
        const 詳細 = await 作業.実行('定義を読んでいます。', 残り => 文脈.要求('objectDetails', { databaseId: DB.id, objectId: id }, 残り), { 読み: true });
        if (!詳細) {
            return false;
        }
        const 結果 = 要素('div');
        async function 実行() {
            const 受けた = await 作業.実行('実行しています。', 残り => 文脈.要求('executeObject', { database: DB.name, objectId: id, limit: 1000, expectedVersion: DB.version, arguments: 引数を読む(引数欄, 詳細.parameters) }, { ...残り, 長い: true }), { 中止できる: true });
            if (受けた) {
                入れ替え(結果, 実行結果(受けた));
            }
        }
        const 元 = 詳細.viewSource;
        const 手続きか = 種類 === 'StoredProcedure';
        入れ替え(下,
            // 列とキーと制約は、左の一覧で見せる。ここでは繰り返さない。
            要素('div.道具', {}, !手続きか && ボタン('実行', 実行), !String(id).startsWith('System.') && ボタン('定義を開く', () => 作業.実行('定義を探しています。', () => 定義へ(文脈, id)), '控えめ')),
            引数の入力(手続きか ? [] : 詳細.parameters, 引数欄),
            手続きか && [
                要素('p', {}, '手続きは、この画面からは実行できません。'),
                要素('h2', {}, '引数'), 一覧(欄々, 詳細.parameters),
                要素('h2', {}, '戻り値'), 要素('p', {}, 詳細.returnType ? 短い型({ type: 詳細.returnType }) : 'なし')
            ],
            結果,
            元 && [['元の C#', 元.originalCSharp], ['最適化後の C#', 元.optimizedCSharp], ['取り込み元の SQL', 元.importedSql]].filter(([, 文]) => 文).map(([題, 文], 位置) => 要素('details', { open: 手続きか && 位置 === 0 }, 要素('summary', {}, 題), 要素('pre', {}, 文))));
        // 引数のない物は、開いたらすぐ中身を出す。
        if (!手続きか && 詳細.parameters.length === 0) {
            await 実行();
        }
        return true;
    }
    return { 名前が変わった(新しい) { ({ 名, id } = 新しい); }, 状態が変わった: async () => {
        if (!作業.実行中) {
            DB = await 文脈.DB();
            await 定義を描く();
        }
    } };
}
export function 引数の入力(引数々, 欄々) {
    return 引数々.length > 0 && 要素('div.欄', {}, 引数々.map(引数 => {
        const 欄 = 要素('input', { 'aria-label': 引数.name, placeholder: 短い型(引数) });
        欄々.set(引数.name, 欄);
        return [要素('label', {}, 引数.displayName ?? 引数.name), 欄];
    }));
}
export const 引数を読む = (欄々, 引数々) => 引数々.map(引数 => {
    const 文 = 欄々.get(引数.name).value;
    return 文 === '' || 文 === 'NULL' ? null : 入力値(文, 引数);
});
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
    const 詳細 = await 作業.実行('引数を読んでいます。', 残り => 文脈.管理('functionDetails', target, 残り), { 読み: true });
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
    表: { 題: ({ 名 }) => 名, 鍵: ({ 名, id = 名 }) => id, 描く: 表を描く },
    対象: { 鍵: ({ 名, id = 名 }) => id, 題: ({ 名, 種類 }) => 名 + (種類 === 'Table' ? ' の定義' : ''), 描く: 対象を描く },
    関数: { 題: ({ 名 }) => 名 + '()', 描く: 関数を描く }
};
export function 関連列(表々, 表名, 列名) {
    const 集合 = new Set([表名 + '.' + 列名]);
    const 隣 = new Map();
    const 接続 = (左, 右) => {
        if (!隣.has(左)) 隣.set(左, []);
        隣.get(左).push(右);
    };
    for (const 表 of 表々) {
        for (const 外部 of 表.relations) {
            外部.columns.forEach((列, i) => {
                const 左 = 表.path + '.' + 列;
                const 右 = 外部.referencedTable + '.' + 外部.referencedColumns[i];
                接続(左, 右);
                接続(右, 左);
            });
        }
    }
    for (const 列 of 集合) for (const 相手 of 隣.get(列) ?? []) 集合.add(相手);
    return [...集合];
}

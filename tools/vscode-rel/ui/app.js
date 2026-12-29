import { 要素, ボタン, 入れ替え, ソースの開き方, エラーの出し方, エラー } from './dom.js';
import { 要求, 管理, 知らせを受ける, 準備完了, IDE, VSCodeである } from './host.js';
import { アイコン } from './icons.js';
import { 種類, 追加された物, 変更の印, 変更の文, 反映の仕方 } from './catalog.js';
import { 主な画面, 組々 } from './menu.js';
import * as ホーム from './views/home.js';
import * as 作成 from './views/create.js';
import * as データ from './views/data.js';
import * as クエリ from './views/query.js';
import * as 公開 from './views/release.js';
import * as 転送 from './views/transfer.js';
import * as 保全 from './views/backup.js';
import * as 管理設定 from './views/admin.js';
import * as 観測 from './views/observe.js';
import * as 関係 from './views/design.js';
import * as 校正 from './views/calibration.js';

const 画面表 = Object.assign({}, ...[ホーム, 作成, データ, クエリ, 公開, 転送, 保全, 管理設定, 観測, 関係, 校正].map(部品 => 部品.画面));
const 案内 = document.getElementById('案内');
const 見出し = document.getElementById('見出し');
const 本体 = document.getElementById('本体');
export const 対象名 = { production: '運用用', development: '開発用' };
const 開いた = new Map();
let 対象 = 'development';
let 状態 = null;
let 選択中 = null;
let 描いた回 = 0;
let くわしい = false;
let 前の稼働;
// 一覧の開閉と、DB と C# の違い。読み直しても残す。
const 開閉 = new Map();
const 変更々 = new Map();
let 今のツリー = null;
// SeamlessDB をまだ作っていない場所では、作る画面だけを出す。
let 未作成 = false;

/** 画面へ渡す道具。対象は、画面を開いた時点のものに固定する。 */
const 文脈 = (対象, 項目) => ({
    対象,
    開閉,
    鍵: (画面, 引数) => 鍵を作る(画面, 引数, 対象),
    選択を示す,
    変更: () => 変更々.get(対象),
    /** 保存していない行の数を、札と窓の題に示す。 */
    未保存(件数) {
        if (項目 && 項目.未保存 !== 件数) {
            項目.未保存 = 件数;
            項目.札.classList.toggle('未保存', 件数 > 0);
            未保存を伝える();
        }
    },
    対象名: 対象名[対象],
    get 状態() { return 状態; },
    要求: (method, params, 残り) => 要求(method, params, 対象, 残り),
    管理: (operation, payload, 残り) => 管理(operation, payload, 対象, 残り),
    async DB() {
        const 一覧 = await 要求('databases', undefined, 対象);
        const 候補 = 一覧.items.filter(項目 => !項目.isSystem && 項目.definitionId);
        if (候補.length !== 1) {
            throw new Error('対象の DB を1つに決められません。');
        }
        return 候補[0];
    },
    開く: (画面, 引数, 先 = 対象) => 開く(画面, 引数, 先),
    async 作成した(次) {
        未作成 = false;
        閉じる('作成||{}');
        document.body.classList.toggle('一覧なし', VSCodeである);
        案内.hidden = VSCodeである;
        await 案内を更新();
        開く(次.view, 次.args);
    },
    更新: () => 案内を更新()
});

let 伝えた未保存 = 0;
function 未保存を伝える() {
    const 合計 = [...開いた.values()].reduce((計, { 未保存 = 0 }) => 計 + 未保存, 0);
    if ((合計 > 0) !== (伝えた未保存 > 0)) {
        IDE('unsaved', { count: 合計 });
    }
    伝えた未保存 = 合計;
}

// 左の一覧で、選んでいる画面の項目に印を付ける。画面の中では、同じ名前を繰り返さない。
const 鍵を作る = (名前, 引数, 先) => [名前, 画面表[名前]?.共通 ? '' : 先, 画面表[名前]?.鍵?.(引数) ?? JSON.stringify(画面表[名前]?.一つだけ ? {} : 引数)].join('|');
function 選択を示す() {
    const 今の = 選択中?.split('|')[0];
    for (const 釦 of 案内.querySelectorAll('button[data-key]')) {
        const 選んだ = 釦.dataset.key === 選択中 || 組々.some(({ 画面 }) => Object.hasOwn(画面, 今の) && Object.hasOwn(画面, 釦.dataset.key.split('|')[0]));
        選んだ ? 釦.setAttribute('aria-current', 'page') : 釦.removeAttribute('aria-current');
    }
}

export function 開く(名前, 引数 = {}, 先 = 対象) {
    const 定義 = 画面表[名前];
    if (!定義) {
        throw new Error('画面が見つかりません: ' + 名前);
    }
    const 共通 = 定義.共通 === true;
    const 鍵 = 鍵を作る(名前, 引数, 先);
    let 項目 = 開いた.get(鍵);
    if (!項目) {
        const 題 = 定義.題(引数);
        const 場所 = 要素('section' + (共通 ? '' : '.' + 対象名[先]), { role: 'tabpanel', 'aria-label': 題 });
        const 札 = 要素('div' + (共通 ? '' : '.' + 対象名[先]), {},
            要素('button', { type: 'button', role: 'tab', onclick: () => 選ぶ(鍵) }, !共通 && 要素('span.札', {}, 対象名[先]), 題),
            要素('button.閉じる', { type: 'button', 'aria-label': 題 + 'を閉じる', onclick: () => 閉じる(鍵) }, '×'));
        項目 = { 場所, 札, 操作: null, 描き直す: null, 読めなかった: false, 古い: false };
        開いた.set(鍵, 項目);
        見出し.append(札);
        本体.append(場所);
        const 組 = 組々.find(候補 => Object.hasOwn(候補.画面, 名前));
        // 対象を持たない画面からは、今選んでいる DB の画面へ移る。
        const 切替 = [
            組 && Object.entries(組.画面).map(([別, 別の題]) => 要素('button.控えめ', { type: 'button', 'aria-pressed': String(別 === 名前), onclick: () => 開く(別, {}, 共通 ? 対象 : 先) }, 別の題)),
            // VS Code は画面の中にメニューがないので、対象の切り替えを画面の上に置く。
            VSCodeである && !共通 && !引数.名 && ['development', 'production'].map(値 => 要素('button.控えめ.' + 対象名[値], { type: 'button', 'aria-pressed': String(値 === 先), onclick: () => 開く(名前, 引数, 値) }, 対象名[値]))
        ];
        if (組 || (VSCodeである && !共通 && !引数.名)) {
            場所.append(要素('div.道具.切替', {}, 切替));
        }
        const 中 = 要素('div');
        場所.append(中);
        const 今の項目 = 項目;
        const 描く = () => {
            今の項目.読めなかった = false;
            Promise.resolve(定義.描く(中, 引数, 文脈(先, 今の項目))).then(操作 => {
                今の項目.操作 = 操作;
                今の項目.読めなかった = 中.querySelector('.停止') !== null;
            }, 誤り => {
                今の項目.読めなかった = true;
                中.append(要素('p.誤り', { role: 'alert' }, 誤り.message));
            });
        };
        今の項目.描き直す = () => {
            今の項目.操作?.片付ける?.();
            今の項目.操作 = null;
            中.replaceChildren();
            描く();
        };
        描く();
    } else if (定義.一つだけ) {
        項目.操作?.受け取る?.(引数);
    }
    選ぶ(鍵);
}
function 選ぶ(鍵) {
    選択中 = 鍵;
    for (const [別, { 場所, 札 }] of 開いた) {
        場所.hidden = 別 !== 鍵;
        札.classList.toggle('選択', 別 === 鍵);
        札.firstChild.setAttribute('aria-selected', String(別 === 鍵));
    }
    選択を示す();
    新しくする(開いた.get(鍵));
}
/** 起動し直した後に、前の DB の内容を出したままにしない。隠れている画面は、次に選んだときに読む。 */
function 新しくする(項目) {
    if (!項目?.古い) {
        return;
    }
    項目.古い = false;
    if (項目.読めなかった) {
        項目.描き直す();
    } else {
        項目.場所.querySelectorAll('.停止').forEach(知らせ => 知らせ.remove());
        項目.操作?.状態が変わった?.()?.catch(() => { });
    }
}
function 閉じる(鍵) {
    const 項目 = 開いた.get(鍵);
    if (!項目) {
        return;
    }
    if (項目.操作?.閉じてよいか && !項目.操作.閉じてよいか()) {
        選ぶ(鍵);
        return;
    }
    項目.操作?.片付ける?.();
    項目.場所.remove();
    項目.札.remove();
    開いた.delete(鍵);
    未保存を伝える();
    if (選択中 === 鍵) {
        const 残り = [...開いた.keys()].at(-1);
        if (残り) {
            選ぶ(残り);
        } else {
            開く(未作成 ? '作成' : 'ホーム');
        }
    }
}

function 状態の文(情報) {
    if (!情報?.exists) {
        return 'まだありません';
    }
    return 情報.running ? '稼働中' : '停止中';
}
/** 起動や停止、公開の後に、開いている画面の古い表示を残さない。 */
function 状態の変化を伝える() {
    const 前 = 前の稼働;
    前の稼働 = JSON.stringify([状態.development, 状態.production].map(情報 => [情報?.exists, 情報?.running, 情報?.processId, 情報?.generation]));
    if (前 === undefined || 前 === 前の稼働) {
        return;
    }
    for (const 項目 of 開いた.values()) {
        項目.古い = true;
    }
    新しくする(開いた.get(選択中));
}
/** 動いている DB と今の C# の違いを調べ、一覧に印を付ける。 */
async function 変更を調べる(先 = 対象) {
    const 情報 = 状態?.[先];
    if (VSCodeである || 未作成 || !情報?.exists || (先 === 'production' && !情報.running)) {
        return;
    }
    let 見つけた;
    try {
        見つけた = await 要求('sourceChanges', undefined, 先, { 長い: true });
    } catch (誤り) {
        見つけた = { files: [], problems: [], objects: [], 失敗: 誤り.message };
    }
    if (JSON.stringify(見つけた) !== JSON.stringify(変更々.get(先))) {
        変更々.set(先, 見つけた);
        if (先 === 対象) {
            await 案内を描く();
        }
    }
}
/** C# の誤りと、まだ DB にない物。押すとソースを開く。 */
function 変更の一覧() {
    const 変更 = 変更々.get(対象);
    const 追加 = 変更 ? 追加された物(変更) : [];
    return [
        変更?.失敗 && 要素('p.薄い.枝', { title: 変更.失敗 }, 'C# との違いを調べられませんでした'),
        変更?.problems.length > 0 && 要素('details', { open: true }, 要素('summary.誤り', { title: '直すまで、DB の違いは表示できません。' }, `C# に誤りがあります（${変更.problems.length}）`),
            変更.problems.map(({ file, line, column, message }) => 要素('button', { type: 'button', title: `${file}(${line},${column}): ${message}`, onclick: () => IDE('openSource', { file, line, column }) }, `${file} ${line} 行 ${message}`))),
        追加.length > 0 && 要素('details', { open: true }, 要素('summary', { title: 変更の印.Added.文 + '\n' + 反映の仕方[対象] }, `まだ DB にない物（${追加.length}）`),
            追加.map(物 => 要素('button.追加', { type: 'button', title: `${種類(物.kind).名} ${物.id}\n${変更の印.Added.文}`, onclick: async () => IDE('openSource', await 要求('sourceLocation', { objectId: 物.id }, 対象)) }, アイコン(種類(物.kind).印), 物.name, 要素('span.変更印', {}, 変更の印.Added.印))))
    ];
}
/** 上下で項目を移り、左右で開閉する。 */
function 案内のキー(出来事) {
    const { key, target } = 出来事;
    if (!['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(key) || 出来事.ctrlKey || 出来事.altKey) {
        return;
    }
    const 項目々 = [...案内.querySelectorAll('button:not(.行の操作), summary:not(.物)')].filter(項目 => 項目.offsetParent !== null && !項目.closest('.対象'));
    const 今 = 項目々.indexOf(target);
    if (今 < 0) {
        return;
    }
    出来事.preventDefault();
    const 移る = 先 => 項目々[Math.max(0, Math.min(項目々.length - 1, 先))].focus();
    const 枠 = target.closest('details');
    const 見出しか = 枠?.firstElementChild.contains(target);
    if (key === 'ArrowUp' || key === 'ArrowDown') {
        移る(今 + (key === 'ArrowDown' ? 1 : -1));
    } else if (key === 'Home' || key === 'End') {
        移る(key === 'Home' ? 0 : 項目々.length - 1);
    } else if (key === 'ArrowRight') {
        if (見出しか && !枠.open) {
            枠.open = true;
        } else {
            移る(今 + 1);
        }
    } else if (見出しか && 枠.open) {
        枠.open = false;
    } else {
        const 上 = 見出しか ? 枠.parentElement.closest('details') : 枠;
        const 見出しの項目 = 上?.firstElementChild;
        (見出しの項目?.querySelector('button') ?? 見出しの項目)?.focus();
    }
}
async function 案内を更新() {
    if (未作成) {
        return;
    }
    const 今 = ++描いた回;
    try {
        状態 = await 要求('applicationStatus');
        if (!状態[対象]?.exists && 状態[対象 === 'production' ? 'development' : 'production']?.exists) {
            対象 = 対象 === 'production' ? 'development' : 'production';
        }
    } catch (誤り) {
        入れ替え(案内, 要素('p.誤り', { role: 'alert' }, 誤り.message), ボタン('もう一度読み込む', () => 案内を更新()));
        return;
    }
    if (今 !== 描いた回) {
        return;
    }
    // ホームは状態で中身が変わるので、開いていれば読み直す。
    開いた.get('ホーム||{}')?.操作?.受け取る?.();
    状態の変化を伝える();
    if (VSCodeである) {
        return;
    }
    await 案内を描く();
    変更を調べる();
}
async function 案内を描く() {
    const 今 = ++描いた回;
    const 情報 = 状態[対象];
    // 読み直す間は、前の一覧を出したままにする。
    const ツリー = 今のツリー?.対象 === 対象 ? 今のツリー.ツリー : 要素('div');
    const システム = 今のツリー?.対象 === 対象 ? 今のツリー.システム : 要素('div');
    今のツリー = { 対象, ツリー, システム };
    const 位置 = 案内.scrollTop;
    const 変更 = 変更の文(変更々.get(対象));
    const 画面の釦 = (名前, 題, 絵) => 要素('button', { type: 'button', 'data-key': 鍵を作る(名前, {}, 対象), onclick: () => 開く(名前) }, 絵 && アイコン(絵), 題);
    const 詳細 = 要素('details', { open: くわしい, ontoggle: () => { くわしい = 詳細.open; } }, 要素('summary', {}, 'くわしい機能'),
        組々.map(組 => 画面の釦(Object.keys(組.画面)[0], 組.題, '設定')), システム);
    入れ替え(案内,
        要素('div.対象', { role: 'group', 'aria-label': '操作する DB' }, ['development', 'production'].map(値 =>
            要素('button.' + 対象名[値], { type: 'button', 'aria-pressed': String(値 === 対象), onclick: () => { 対象 = 値; 案内を更新(); } }, 対象名[値]))),
        要素('div.状態', {}, 状態.database, 情報?.generation ? ` 版 ${情報.generation}` : '', '・', 状態の文(情報), ' ', ボタン('一覧と状態を読み直す', () => 案内を更新(), '小さい'),
            変更 && 要素('div.注意', { title: 反映の仕方[対象] }, 変更)),
        画面の釦('ホーム', 主な画面.ホーム, 'ホーム'),
        画面の釦('クエリ', 主な画面.クエリ, '実行'),
        要素('h2', {}, '表・ビュー・関数'), 変更の一覧(), ツリー,
        画面の釦('関係', 主な画面.関係, 'リレーションシップ'),
        画面の釦('公開', 主な画面.公開, '公開待ち'),
        詳細);
    選択を示す();
    案内.scrollTop = 位置;
    if (情報?.exists && (対象 === 'development' || 情報.running)) {
        try {
            const 文 = 文脈(対象);
            const 中身 = await データ.ツリー(文);
            const 内部 = await データ.ツリー(文, true);
            if (今 === 描いた回) {
                入れ替え(ツリー, 中身);
                入れ替え(システム, 内部);
                選択を示す();
                案内.scrollTop = 位置;
            }
        } catch (誤り) {
            入れ替え(ツリー, 要素('p.誤り', { title: 誤り.message }, 誤り.message), ボタン('もう一度読み込む', () => 案内を更新(), '控えめ'));
        }
    } else {
        入れ替え(ツリー, 要素('p.薄い.枝', {}, 情報?.exists ? '運用用は止まっています。「運用へ公開」の画面で起動すると表示します。' : 'DB はまだありません'));
    }
}
知らせを受ける('open', ({ view, args, target }) => {
    if (target) {
        対象 = target;
    }
    開く(view, args ?? {}, target ?? 対象);
    案内を更新();
});
知らせを受ける('refresh', () => 案内を更新());
知らせを受ける('sourceChanged', () => 変更を調べる());
案内.addEventListener('keydown', 案内のキー);
知らせを受ける('theme', ({ colors }) => {
    for (const [名前, 値] of Object.entries(colors)) {
        document.documentElement.style.setProperty('--vscode-' + 名前, 値);
    }
});
エラーの出し方((text, actions) => IDE('showError', { text, actions }));
// ボタンの処理で受け止めなかった失敗も、黙って消さない。
addEventListener('unhandledrejection', 出来事 => { エラー(出来事.reason?.message ?? String(出来事.reason)); });
ソースの開き方(場所 => IDE('openSource', 場所));
addEventListener('beforeunload', () => 開いた.forEach(({ 操作 }) => 操作?.片付ける?.()));
if (VSCodeである) {
    document.body.classList.add('一覧なし');
    案内.hidden = true;
}
try {
    未作成 = (await 要求('workspaceStatus')).database === null;
} catch {
    // 古い形のソリューションなどは、これまでどおりホームを出して、そこで理由を示す。
}
if (未作成) {
    document.body.classList.add('一覧なし');
    案内.hidden = true;
    開く('作成');
} else {
    await 案内を更新();
    開く('ホーム');
}
準備完了();

import { 要素, ボタン, 入れ替え, 作業欄, 確認 } from '../dom.js';
import { IDE } from '../host.js';
import { ソリューション名 } from '../connection.js';
import { 接続欄 } from './transfer.js';

/** 作れる見本。値はテンプレートの見本の指定。 */
const 見本々 = [
    { 値: 'edgecase', 名: '限界を試す見本', 説明: '複合キーや外部キーの端の形を含む表。各表6行入り' },
    { 値: 'enterprise', 名: '実用を模した見本', 説明: '製造、受注、会計などの表。各表6行入り' },
    { 値: 'tpce', 名: 'TPC-E の表', 説明: '証券取引を模した33表。作り物のデータ入り' }
];
/** SeamlessDB がまだ無いソリューションやフォルダーで、その場所に作る。 */
async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 中 = 要素('div');
    const 下 = 要素('div');
    入れ替え(場所, 中, 作業.場所, 下);
    const 状態 = await 作業.実行('場所を確認しています。', () => 文脈.要求('workspaceStatus'), { 読み: true });
    if (!状態) {
        return;
    }
    const フォルダー名 = 状態.folder.split(/[\\/]/).at(-1);
    if (状態.database || 状態.reason) {
        入れ替え(中, 要素('p.注意', {}, 状態.reason ?? 'ここには SeamlessDB を作成済みです。'),
            要素('div.道具', {}, ボタン('別の場所に作る', () => IDE('newSolution'), '控えめ')));
        return;
    }

    async function 作る(名, sample, 元) {
        let rename = false;
        if (名 !== 状態.solutionName || 名 !== フォルダー名) {
            const 答え = await 確認('名前を DB に合わせますか', 要素('div', {},
                要素('p', {}, `今はフォルダーが「${フォルダー名}」、ソリューションが「${状態.solutionName}」です。両方を DB と同じ「${名}」に変えますか？`),
                要素('p.薄い', {}, '変えるときは、このソリューションを一度閉じて、開き直します。VS Code では、新しい名前のフォルダーを信頼すると画面が出ます。')),
                [{ 文: '今の名前のまま', 値: false, 組: '控えめ' }, { 文: `「${名}」に変える`, 値: true }]);
            if (答え === undefined) {
                return;
            }
            rename = 答え;
        }
        const then = 元 ? { view: '取り込み', args: { 元 } } : { view: 'ホーム', args: {} };
        // 作っている間にもう一度押すと、作りかけの場所に作ろうとして失敗する。
        中.inert = 下.inert = true;
        const 結果 = await 作業.実行('作っています。', () => IDE('createHere', { name: 名, sample, rename, then }));
        中.inert = 下.inert = false;
        // 開き直すときは、IDE が続きの画面を出す。
        if (結果 === 'created') {
            文脈.作成した(then);
        }
    }

    function 名前を聞く(sample) {
        const 名 = 要素('input', { type: 'text', value: ソリューション名(状態.solutionName), 'aria-label': 'DB の名前' });
        入れ替え(下, 要素('div.欄', {}, 要素('label', {}, 'DB の名前'), 名),
            要素('div.道具', {}, ボタン(sample === 'none' ? '作る' : '見本を作る', () => 名.value.trim() && 作る(ソリューション名(名.value.trim()), sample))));
        名.focus();
    }

    async function 取り込んで作る() {
        const 元 = 要素('select', { 'aria-label': '取り込み元の DB' });
        const 進む = ボタン('この DB を取り込んで作る', () => 作る(ソリューション名(元.value), 'none', { ...接続.記録(), database: 元.value }));
        進む.disabled = true;
        const 接続 = await 接続欄(文脈, () => { 入れ替え(元); 進む.disabled = true; });
        入れ替え(下, 接続.場所, 要素('div.道具', {}, ボタン('接続する', async () => {
            const 情報 = await 作業.実行('接続しています。', 残り => 文脈.要求('externalConnect', 接続.読む(), { ...残り, 長い: true }), { 中止できる: true });
            入れ替え(元, (情報?.databases ?? []).map(名 => 要素('option', {}, 名)));
            進む.disabled = !元.value;
        }), 元, 進む));
    }

    入れ替え(中, 要素('p', {}, 要素('strong', {}, 'この場所に SeamlessDB を作ります。'), ' ', 要素('span.薄い', {}, 状態.folder)),
        要素('div.道具', {}, ボタン('ほかの DB から取り込んで作る', 取り込んで作る), ボタン('空で作る', () => 名前を聞く('none'), '控えめ')),
        // 名前の入力や接続の欄は、見本の上に出す。
        下, 作業.場所,
        要素('div.見本', {}, 要素('div.区切り', {}, '見本'),
            要素('p', {}, '表と操作の例が入ります。動きを先に試すためのものです。'),
            見本々.map(({ 値, 名, 説明 }) => 要素('div.道具', {}, ボタン(名, () => 名前を聞く(値), '控えめ'), 要素('span.薄い', {}, 説明)))));
    // 「＋」で選んだ作り方の入力を、最初から出す。
    async function 受け取る({ 作り方 } = {}) {
        if (作り方 === 'import') {
            await 取り込んで作る();
        } else if (作り方 === 'empty') {
            名前を聞く('none');
        } else if (作り方 === 'sample') {
            中.querySelector('.見本 button').focus();
        }
    }
    await 受け取る(引数);
    return { 受け取る };
}
export const 画面 = { 作成: { 題: () => 'SeamlessDB を作る', 共通: true, 一つだけ: true, 描く } };

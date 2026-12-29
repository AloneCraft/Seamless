import { 要素, ボタン, 入れ替え, 作業欄, 確認, 日時, 数 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { IDE } from '../host.js';

const 長い = { 中止できる: true };
const 知らせの列 = 結果 => (結果.notices ?? []).map(文 => 要素('p', {}, 文));

async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 上 = 要素('div.札列');
    const 版 = 要素('div');
    const 内容 = 要素('div');
    入れ替え(場所, 上, 作業.場所, 内容, 要素('h2', {}, '保管中の版'), 版);

    // 静か: 起動や停止を知って読み直すとき。実行中の表示と、直前の失敗の知らせは消さない。
    async function 更新(静か = false) {
        const 聞く = (文, method) => 静か ? 文脈.要求(method) : 作業.実行(文, () => 文脈.要求(method), { 読み: true });
        const 状態 = await 聞く('状態を確認しています。', 'applicationStatus');
        if (!状態) {
            return;
        }
        const { production: 運用, development: 開発 } = 状態;
        入れ替え(上,
            要素('div.運用用', {}, 要素('strong', {}, '運用用'), 要素('p', {}, !運用 ? 'まだ公開していません。' : `版 ${運用.generation}・${運用.running ? '稼働中（PID ' + 運用.processId + '）' : '停止中'}`),
                要素('div.道具', {}, 運用 && !運用.running && ボタン('起動', () => 操作('運用用の Server を起動しています。', 'startProduction')),
                    運用?.running && ボタン('停止', 停止, '控えめ'), ボタン(運用 ? '変更を確認して公開' : '運用へ公開する', 下見)),
                要素('p.薄い', {}, '今のソースから作ります。開発用の行は運用用へ移りません。')),
            要素('div.開発用', {}, 要素('strong', {}, '開発用'), 要素('p', {}, !開発.exists ? 'まだありません。F5 で作られます。' : 開発.running ? `稼働中（PID ${開発.processId}）` : '停止中'),
                要素('div.道具', {}, 運用 && ボタン('運用用から写す', 写す, '控えめ'), 開発.exists && ボタン('空にして作り直す', 作り直す, '控えめ'))));
        const 版々 = await 聞く('版を確認しています。', 'generations');
        入れ替え(版, 一覧([{ 名: '版', 値: 行 => 行.number }, { 名: '作成', 値: 行 => 日時(行.publishedAt) }, { 名: '状態', 値: 行 => 行.current ? (行.running ? '現行・稼働中' : '現行') : '保管中' },
            { 名: '操作', 値: 行 => 要素('span', {}, ボタン('ソースを開く', () => IDE('openGeneration', { generation: 行.number }), '控えめ'), ' ', !行.current && ボタン('この版へ戻す', () => 戻す(行.number, 版々), '控えめ')) }], 版々 ?? [], { 空: '運用用の版はまだありません。' }));
    }
    async function 操作(文, method, params, 設定) {
        const 結果 = await 作業.実行(文, 残り => 文脈.要求(method, params, { ...残り, 長い: true }), 設定);
        文脈.更新();
        if (結果) {
            入れ替え(内容);
            await 更新();
            入れ替え(作業.場所, 要素('p.良好', {}, '終わりました。'), 知らせの列(結果));
        }
        return 結果;
    }
    async function 停止() {
        if (await 確認('運用用の Server を停止しますか？', 要素('p', {}, 'つないでいる Client は使えなくなります。処理中の仕事が終わってから止まります。'), [{ 文: '停止する', 値: true, 組: '危険' }], '運用用')) {
            await 操作('運用用の Server を停止しています。', 'stopProduction', { confirmed: true });
        }
    }
    async function 写す() {
        if (await 確認('運用用から開発用へ写しますか？', 要素('p', {}, '今の開発用の行は、運用用の写しに置き換わります。運用用は変わりません。'), [{ 文: '開発用を置き換える', 値: true, 組: '危険' }], '開発用')) {
            await 操作('開発用の写しを作っています。', 'cloneDevelopment', { confirmed: true }, 長い);
        }
    }
    async function 作り直す() {
        if (await 確認('開発用を空にしますか？', 要素('p', {}, '開発用の行は全部消えます。次の F5 で、今の定義の空の DB を作ります。運用用は変わりません。'), [{ 文: '開発用を消す', 値: true, 組: '危険' }], '開発用')) {
            await 操作('開発用を消しています。', 'resetDevelopment', { confirmed: true });
        }
    }
    async function 戻す(番号, 版々) {
        const 現行 = 版々.find(行 => 行.current).number;
        const 消える = 版々.filter(行 => 行.number > 番号).map(行 => 行.number).sort((左, 右) => 左 - 右);
        if (await 確認(`版 ${番号} へ戻しますか？`, 要素('div', {}, 要素('p', {}, `版 ${番号} を保管した時点の DB と Server に戻します。`),
            要素('p.注意', {}, `その後の更新は失われます。版 ${消える.join('、')} は、プログラム・ソース・データごと消えます。元には戻せません。途中で失敗したときも、先に消えた間の版は戻りません。`),
            要素('p', {}, '開発中のソースと開発用は変わりません。')), [{ 文: `版 ${番号} へ戻す`, 値: true, 組: '危険' }], '運用用')) {
            await 操作(`版 ${番号} へ戻しています。`, 'restoreGeneration', { generation: 番号, current: 現行, confirmed: true }, 長い);
        }
    }
    function 移行コードを勧める() {
        入れ替え(内容, 要素('p', {}, '今ある行に入れる値は、Migration プロジェクトの C# で決めます。ひな形を作ると、値を書く場所だけが残ります。'),
            要素('div.道具', {}, ボタン('移行コードのひな形を作る', async () => {
                const 作った = await 作業.実行('移行コードを作っています。', 残り => 文脈.要求('createMigrations', undefined, { ...残り, 長い: true }), 長い);
                if (!作った) {
                    return;
                }
                const 開く = file => IDE('openSource', { project: 'Migration', file });
                入れ替え(内容, 作った.length === 0 ? 要素('p', {}, '足りない移行コードはありません。もう一度、変更を確認してください。') : [要素('p.良好', {}, 'ひな形を作りました。値を書いて保存してから、もう一度「変更を確認して公開」を押してください。'),
                    要素('ul', {}, 作った.map(file => 要素('li', {}, ボタン(file, () => 開く(file), '控えめ'))))]);
                if (作った.length > 0) {
                    await 開く(作った[0]);
                }
            })));
    }
    async function 下見() {
        入れ替え(内容);
        const 計画 = await 作業.実行('変更内容を確認しています。', 残り => 文脈.要求('previewRelease', undefined, { ...残り, 長い: true }), { ...長い, 失敗: 誤り => { if (誤り.code === 'MigrationRequired') { 移行コードを勧める(); } } });
        if (!計画) {
            return;
        }
        const 行数 = Object.entries(計画.rows);
        入れ替え(内容, 要素('h2', {}, `${計画.current ? '版 ' + 計画.current + ' → ' : ''}版 ${計画.candidate}`),
            計画.changes.length === 0 ? 要素('p', {}, '表の形と制約は変わりません。プログラム（ビューや関数を含む）だけを新しくします。') : 要素('ul', {}, 計画.changes.map(文 => 要素('li', {}, 文))),
            計画.discarded.length > 0 && [要素('p.注意', {}, '次のデータは新しい版に移りません。'), 一覧([{ 名: '表', 値: 行 => 行.table }, { 名: '列', 値: 行 => 行.column ?? '（表全体）' }, { 名: '消える行', 値: 行 => 行.rows }], 計画.discarded)],
            行数.length > 0 && 要素('details', {}, 要素('summary', {}, `今の行数（${行数.length} 表・${数(行数.reduce((合計, [, 値]) => 合計 + 値, 0))} 行）`), 一覧([{ 名: '表', 値: ([名]) => 名 }, { 名: '行', 値: ([, 値]) => 値 }], 行数)),
            要素('p', {}, 計画.running ? '公開を始めると、運用用の Server を止めて全部の行を移します。成功したら新しい版で再開し、失敗したら今の版で再開します。' : '公開しても Server は起動しません。公開の後に起動してください。'),
            要素('div.道具', {}, ボタン(`版 ${計画.candidate} を公開`, async () => {
                if (計画.discarded.length > 0 && !await 確認('データが消える変更です', 要素('p', {}, `${計画.discarded.length} 件の表または列のデータを、新しい版へ移しません。`), [{ 文: '消して公開する', 値: true, 組: '危険' }], '運用用')) {
                    return;
                }
                await 操作('公開しています。', 'applyRelease', { approval: 計画.approval }, 長い);
            }, 計画.discarded.length > 0 ? '危険' : ''), ボタン('やめる', () => 入れ替え(内容), '控えめ')));
    }
    await 更新();
    // 公開などの実行中は、途中の状態でボタンを出し直さない。終わった後に読み直す。
    return { 受け取る: () => 更新(), 状態が変わった: () => 作業.実行中 ? undefined : 更新(true) };
}
export const 画面 = { 公開: { 題: () => '運用へ公開', 共通: true, 一つだけ: true, 描く } };

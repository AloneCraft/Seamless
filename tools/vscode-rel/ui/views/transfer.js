import { 要素, ボタン, 入れ替え, 作業欄, 確認, 数, 工程を示す, エラー } from '../dom.js';
import { 一覧 } from '../grid.js';
import { IDE } from '../host.js';
import { 接続の形, 接続の要求, 画面に出さない製品 } from '../connection.js';
import { 途中の取り込み } from './home.js';

/** 相手の DB への接続の入力。用途は、製品ごとの説明を選ぶ。Visual Studio では、登録済みの SQL Server の接続も選べる。元は、前の画面から引き継いだ接続。 */
export async function 接続欄(文脈, 変わった, 元, 用途 = '取り込み') {
    const [登録, 全製品] = [await IDE('connections'), await 文脈.要求('externalVendors')];
    const 製品々 = 全製品.filter(({ id }) => !画面に出さない製品.includes(id));
    const 入力 = (種類, 値 = '') => 要素('input', { type: 種類, value: 値, autocomplete: 'off', oninput: 変わった });
    const 選択 = 要素('select', { 'aria-label': '接続', onchange: 選び直す }, 登録.map(({ name }, 位置) => 要素('option', { value: String(位置) }, name)), 要素('option', { value: '' }, '接続先を入力する'));
    const 製品 = 要素('select', { 'aria-label': 'DB の製品', onchange: 選び直す }, 製品々.map(({ id, name }) => 要素('option', { value: id }, name)));
    const サーバー = 入力('text', 元?.server ?? 'localhost');
    const サービス = 入力('text', 元?.service);
    const サービスの欄 = 要素('div.欄', {}, 要素('label', {}, 'サービス'), サービス);
    const 利用者 = 入力('text', 元?.user);
    const パスワード = 入力('password', 元?.password);
    const Windows認証 = 要素('input', { type: 'checkbox', checked: 元?.windows ?? true, onchange: 選び直す });
    const Windows認証の欄 = 要素('label.全幅', {}, Windows認証, ' Windows 認証');
    const 暗号化 = 要素('select', { 'aria-label': '通信の暗号化', onchange: 変わった });
    const 名前の欄 = 要素('div.欄', {}, 要素('label', {}, '利用者名'), 利用者, 要素('label', {}, 'パスワード'), パスワード);
    const 説明 = 要素('p.薄い');
    const 手入力 = 要素('div', {}, 要素('div.欄', {}, 要素('label', {}, 'DB の製品'), 製品, 要素('label', {}, 'サーバー'), サーバー, Windows認証の欄, 要素('label', {}, '通信の暗号化'), 暗号化), サービスの欄, 名前の欄, 説明);
    const OSで = () => 接続の形[製品.value].Windows認証 && Windows認証.checked;
    function 映す() {
        手入力.hidden = 選択.value !== '';
        const { Windows認証: 使える, サービス: 要る, 暗号化: 選べる, 説明: 文々 } = 接続の形[製品.value];
        Windows認証の欄.hidden = !使える;
        サービスの欄.hidden = !要る;
        説明.textContent = 文々?.[用途] ?? '';
        説明.hidden = !文々;
        名前の欄.hidden = OSで();
        const 今 = 暗号化.value || 元?.encryption;
        入れ替え(暗号化, 選べる.map(([値, 文]) => 要素('option', { value: 値 }, 文)));
        暗号化.value = 選べる.some(([値]) => 値 === 今) ? 今 : 選べる[0][0];
    }
    function 選び直す() {
        映す();
        変わった();
    }
    const 記録 = () => ({ provider: 製品.value, server: サーバー.value, service: サービス.value, windows: OSで(), user: 利用者.value, encryption: 暗号化.value });
    選択.value = 登録.length > 0 && !(元 && 元.registered === undefined) ? String(元?.registered ?? 0) : '';
    if (製品々.some(({ id }) => id === 元?.provider)) {
        製品.value = 元.provider;
    }
    映す();
    return {
        製品々,
        場所: 要素('div', {}, 登録.length > 0 && 要素('div.欄', {}, 要素('label', {}, '接続'), 選択), 手入力),
        読む() {
            if (選択.value !== '') {
                return { registered: Number(選択.value) };
            }
            return 接続の要求({ ...記録(), password: パスワード.value });
        },
        // 次の画面へ引き継ぐ内容。パスワードは、保存する側が落とす。
        記録: () => 選択.value === '' ? { ...記録(), password: パスワード.value } : { registered: Number(選択.value) },
        製品の名: () => 選択.value === '' ? 製品.selectedOptions[0].textContent : 'SQL Server'
    };
}
// Server の ImportDecision と同じ順の番号。
const 判断 = { 止める: 0, 行を残す: 1, 定義だけ: 2, 外部キーを無効: 3 };
const 途中で止められる段階 = new Set(['Reading', 'Capturing', 'SizingInterruptible', 'WaitingToBuildInterruptible', 'PreparingBuildInterruptible', 'BuildingInterruptible', 'InspectingBuildInterruptible', 'PreparingStorageInterruptible', 'LoadingInterruptible']);

/** 取り込みの今の表と行数、工程。止まったときは、次をどうするかのボタンを出す。 */
export function 取り込みの状況(状況, 決める) {
    const 釦 = (文, 値, 組 = '') => ボタン(文, () => 決める(値), 組);
    const 行 = 状況.table ? `${状況.table}（${数(状況.rows)} 行）` : null;
    const 止まっている = 状況.phase === 'Paused';
    const 壊れている = 状況.phase === 'ForeignKeyViolations';
    return [状況.timeline && 要素('div.道具', {}, 工程を示す(状況.timeline)),
        行 && 要素('p.薄い', {}, 行 + (状況.processedRows !== null && 状況.processedRows !== undefined ? `・この工程の合計 ${数(状況.processedRows)} 行` : '')),
        途中で止められる段階.has(状況.phase) && 要素('div.道具', {}, 釦('ここで読むのを止める', 判断.止める, '控えめ')),
        (止まっている || 壊れている) && 要素('p.注意', {}, `ここまでに取り込んだ行：${数(状況.totalRows)} 行`),
        壊れている && [要素('p', {}, '取り込んだ行の中に、外部キーの相手がない行があります。'),
            一覧([{ 名: '表', 値: 違反 => 違反.schema + '.' + 違反.table }, { 名: '外部キー', 値: 違反 => 違反.name }, { 名: '相手がない行', 値: 違反 => 違反.rows }], 状況.violations)],
        (止まっている || 壊れている) && 要素('div.道具', {},
            止まっている ? 釦('ここまでの行を取り込む', 判断.行を残す) : 釦('表の外部キーだけを無効にして取り込む', 判断.外部キーを無効),
            釦('定義だけ取り込む', 判断.定義だけ, '控えめ'))];
}
function 取り込みを見張る(文脈) {
    const 場所 = 要素('div', { role: 'status' });
    let 前 = '';
    let 読んでいる = false;
    let 終わった = false;
    const 見張り = { 場所, 定義だけ: false, 止める: () => { 終わった = true; clearInterval(刻み); 入れ替え(場所); } };
    const 描く = 状況 => {
        const 今 = JSON.stringify(状況);
        // 変わらないときは描き直さない。押そうとしているボタンが入れ替わらないようにする。
        if (!終わった && 状況 && 今 !== 前) {
            前 = 今;
            入れ替え(場所, 取り込みの状況(状況, 決める));
        }
    };
    async function 決める(値) {
        try {
            描く(await 文脈.要求('externalImportDecision', { decision: 値 }, { 長い: true }));
            見張り.定義だけ ||= 値 === 判断.定義だけ;
        } catch (誤り) {
            await エラー(誤り.message);
        }
    }
    const 刻み = setInterval(async () => {
        if (読んでいる) {
            return;
        }
        読んでいる = true;
        // 読めなくても取り込みは続くので、次の回にもう一度読む。
        描く(await 文脈.要求('externalImportStatus', undefined, { 長い: true }).catch(() => null));
        読んでいる = false;
    }, 1000);
    return 見張り;
}
const 違いの表 = 項目々 => 一覧([{ 名: '対象', 値: 行 => [行.schema, 行.name, 行.column].filter(Boolean).join('.') }, { 名: '違い', 値: 行 => 行.difference, 組: '折り返し' }, { 名: '対応', 組: '折り返し', 値: 行 => 行.workarounds.map(案 => 案.description).join(' / ') }], 項目々);

async function 取り込みを描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 元 = 要素('select', { 'aria-label': '取り込み元の DB', onchange: () => 入れ替え(下) });
    const 接続 = await 接続欄(文脈, () => { 入れ替え(元); 確かめる.disabled = true; 入れ替え(下); }, 引数.元);
    const 確かめる = ボタン('内容を確認', 下見);
    確かめる.disabled = true;
    const 案内 = 要素('div');
    const 入力欄 = 要素('div', { hidden: true });
    let 状態;
    // 取り込めないソリューションでは、接続を入力する前に理由と次の操作を出す。
    async function 可否を調べる() {
        状態 = await 作業.実行('取り込めるかを確認しています。', () => 文脈.要求('applicationStatus'), { 読み: true });
        入力欄.hidden = !状態?.emptySchema;
        if (!状態) {
            入れ替え(案内, ボタン('もう一度確認する', 可否を調べる));
        } else if (状態.interruptedImport?.length) {
            入力欄.hidden = true;
            入れ替え(案内, 途中の取り込み(状態, 文脈, 作業, 可否を調べる));
        } else if (!状態.emptySchema) {
            入れ替え(案内, 要素('p.注意', {}, 'このソリューションには表かソースがあるので、取り込めません。取り込み先には、空の構成で作ったソリューションが必要です。'),
                要素('div.道具', {}, ボタン('別の場所に新しく作る', () => IDE('newSolution'), '控えめ')));
        } else {
            入れ替え(案内, 状態.production && 要素('p.注意', {}, '運用用があるので、取り込めるのは定義だけです。'));
        }
    }
    async function 接続する() {
        const 情報 = await 作業.実行('接続しています。', 残り => 文脈.要求('externalConnect', 接続.読む(), { ...残り, 長い: true }), { 中止できる: true });
        入れ替え(元, (情報?.databases ?? []).map(名 => 要素('option', {}, 名)));
        if (情報?.databases.includes(引数.元?.database)) {
            元.value = 引数.元.database;
        }
        確かめる.disabled = !元.value;
    }
    入れ替え(入力欄, 接続.場所, 要素('div.道具', {}, ボタン('接続する', 接続する), 元, 確かめる));
    入れ替え(場所, 要素('p', {}, 'ほかの DB を1つ、このソリューションへ取り込みます。'), 案内, 入力欄, 作業.場所, 下);
    async function 下見() {
        const 内容 = { connection: 接続.読む(), sourceDatabase: 元.value };
        const 受けた = await 作業.実行('表とビューを確認しています。', 残り => 文脈.要求('previewSchema', 内容, { ...残り, 長い: true }), { 中止できる: true });
        if (!受けた) {
            return;
        }
        const 取り込む = async includeRows => {
            状態 = await 作業.実行('取り込み先を確認しています。', () => 文脈.要求('applicationStatus'));
            if (!状態) {
                return;
            }
            // 行は空の場所へだけ取り込める。F5 で作られた開発用があれば、確かめてから消す。
            if (includeRows && 状態.development.exists) {
                if (!await 確認('開発用を消してから取り込みますか？', 要素('p', {}, '開発用の DB があるため、そのままでは行を取り込めません。開発用の行は全部消えます。開発用の Server は先に止めてください。'), [{ 文: '開発用を消して取り込む', 値: true, 組: '危険' }], '開発用')) {
                    return;
                }
                if (!await 作業.実行('開発用を消しています。', 残り => 文脈.要求('resetDevelopment', { confirmed: true }, { ...残り, 長い: true }))) {
                    return;
                }
            }
            // 行を取り込む間は、状況を見て、途中で止めるかを選べる。
            const 見張り = includeRows ? 取り込みを見張る(文脈) : null;
            入れ替え(下, 見張り?.場所);
            const 済み = await 作業.実行('取り込んでいます。', 残り => 文脈.要求('importSchema', { ...内容, previewToken: 受けた.token, includeRows }, { ...残り, 長い: true }), { 中止できる: true });
            見張り?.止める();
            文脈.更新();
            if (済み) {
                入れ替え(下, 要素('p.良好', {}, 見張り?.定義だけ ? '定義だけを取り込みました。行は入れていません。' : includeRows ? '取り込みました。行は運用用（版 1）に入り、同じ写しを開発用に置きました。' : '定義を Imported.cs に取り込みました。F5 で空の開発用 DB を作れます。'), ボタン('ホームを開く', () => 文脈.開く('ホーム'), '控えめ'));
            }
        };
        const 行の違い = 行 => 受けた.issues.filter(違い => 違い.kind === 行.kind && 違い.schema === 行.schema && 違い.name === 行.name && !違い.column);
        const 行数 = 受けた.tables.reduce((合計, 表) => 合計 + 表.rows, 0);
        入れ替え(下, 要素('p', {}, `${受けた.sourceDatabase} → ${受けた.targetDatabase}：表 ${数(受けた.tables.length)} 件、行 ${数(行数)} 件、ビュー ${数(受けた.views.length)} 件、ルーチン ${数(受けた.routines.length)} 件`),
            要素('div.道具', {}, !状態?.production && ボタン('定義と行を取り込む', () => 取り込む(true)), ボタン('定義だけ取り込む', () => 取り込む(false), '控えめ')),
            受けた.issues.length > 0 && 要素('details', { open: true }, 要素('summary.注意', {}, `元の DB と同じ動きにならない所が ${受けた.issues.length} 件あります`), 違いの表(受けた.issues)),
            要素('details', {}, 要素('summary', {}, '取り込む表'), 一覧([{ 名: '表', 値: 行 => 行.schema + '.' + 行.name }, { 名: '行', 値: 行 => 行.rows }], 受けた.tables)),
            受けた.views.length > 0 && 要素('details', {}, 要素('summary', {}, 'ビュー'), 一覧([{ 名: 'ビュー', 値: 行 => 行.schema + '.' + 行.name }, { 名: '扱い', 値: 行 => 行.state === 'NotImported' ? '取り込みません' : 'C# に訳します' }], 受けた.views)),
            受けた.routines.length > 0 && 要素('details', {}, 要素('summary', {}, `ルーチン（実行できないもの ${数(受けた.routines.filter(行 => !行.hasExecutableCSharp).length)} 件）`), 一覧([
                { 名: '名前', 値: 行 => 行.schema + '.' + 行.name }, { 名: '種類', 値: 行 => 行.kind }, { 名: '実行', 値: 行 => 行.hasExecutableCSharp ? 'できます' : 'できません' },
                { 名: '理由', 組: '折り返し', 値: 行 => 行の違い(行).map(違い => 違い.difference).join(' ') },
                { 名: '代わりの方法', 組: '折り返し', 値: 行 => 行の違い(行).flatMap(違い => 違い.workarounds.map(案 => 案.description)).join(' / ') }], 受けた.routines)));
    }
    await 可否を調べる();
    // DB を選んでから作ったソリューションでは、選んだ所の続きから始める。
    if (状態?.emptySchema && (引数.元?.windows || 引数.元?.password || 引数.元?.registered !== undefined)) {
        await 接続する();
        if (元.value === 引数.元.database) {
            await 下見();
        }
    }
    return { 受け取る: 可否を調べる };
}
async function 書き出しを描く(場所, 引数, 文脈) {
    const { name } = await 文脈.DB();
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 消す = () => 入れ替え(下);
    const 接続 = await 接続欄(文脈, 消す, undefined, '書き出し');
    const 宛先 = 要素('input', { value: name, maxLength: 128, oninput: 消す, 'aria-label': '新しい DB の名前' });
    const 外部 = 要素('div', {}, 接続.場所, 要素('div.欄', {}, 要素('label', {}, '新しい DB の名前'), 宛先));
    // SQL の形は製品ごとに違うので、ファイルへ書くときも製品を選ぶ。
    const 方法 = 要素('select', { 'aria-label': '出力方法', onchange: () => { 外部.hidden = 方法.value !== 'db'; 消す(); } }, 要素('option', { value: 'db' }, '新しい DB へ'),
        接続.製品々.map(({ id, name }) => 要素('option', { value: id }, `${name} 用の SQL ファイルへ`)));
    const 行も = 要素('input', { type: 'checkbox', checked: true, onchange: 消す });
    入れ替え(場所, 要素('div.欄', {}, 要素('label', {}, '出力方法'), 方法), 外部, 要素('div.道具', {}, ボタン('内容を確認', 下見), 要素('label', {}, 行も, '行データも書き出す')), 作業.場所, 下);
    async function 下見() {
        // 画面を開いた後に起動や公開をすると版が変わるので、確かめるたびに読み直す。
        const DB = await 作業.実行('今の版を確認しています。', () => 文脈.DB());
        if (!DB) {
            return;
        }
        const 内容 = { database: DB.name, definitionId: DB.definitionId, version: DB.version, artifactHash: DB.artifactHash, includeRows: 行も.checked, ...(方法.value === 'db' ? { connection: 接続.読む(), destination: 宛先.value.trim() } : { provider: 方法.value }) };
        const 受けた = await 作業.実行('書き出す内容を確認しています。', 残り => 文脈.要求('previewExport', 内容, { ...残り, 長い: true }), { 中止できる: true });
        if (!受けた) {
            return;
        }
        const 了解 = 要素('input', { type: 'checkbox', onchange: () => { 実行.disabled = !了解.checked; } });
        const 実行 = ボタン('書き出す', async () => {
            let outputPath;
            if (方法.value !== 'db') {
                outputPath = await IDE('saveFile', { name: DB.name + '.sql', filter: 'SQL', extension: 'sql' });
                if (!outputPath) {
                    return;
                }
            }
            const 済み = await 作業.実行('書き出しています。', 残り => 文脈.要求('export', { request: 内容, previewToken: 受けた.token, confirmOmissions: 受けた.notices.length > 0, outputPath }, { ...残り, 長い: true }), { 中止できる: true });
            if (済み) {
                入れ替え(下, 要素('p.良好', {}, 済み.scriptPath ? '書き出しました：' + 済み.scriptPath : `${接続.製品の名()} の ${内容.destination} へ書き出しました。`), !済み.scriptPath && 一覧([{ 名: '表', 値: ([名]) => 名 }, { 名: '行', 値: ([, 値]) => 値 }], Object.entries(済み.rows ?? {})));
            }
        });
        実行.disabled = !受けた.canExport || 受けた.notices.length > 0;
        const 名の一覧 = (題, 名々) => 要素('details', {}, 要素('summary', {}, `書き出す${題} ${名々.length} 件`), 要素('ul', {}, 名々.map(名 => 要素('li', {}, 名))));
        const 表以外 = [['ビュー', ['View']], ['手続き', ['StoredProcedure']], ['関数', ['ScalarFunction', 'TableFunction']]]
            .map(([題, 種類]) => [題, (受けた.objects ?? []).filter(({ kind }) => 種類.includes(kind)).map(({ name }) => name)])
            .filter(([, 名々]) => 名々.length > 0);
        入れ替え(下,
            // 除く物の確認が要るときは、確認の欄を実行の前に置く。
            受けた.notices.length > 0 && [一覧([{ 名: '対象', 値: 行 => 行.object }, { 名: '理由', 組: '折り返し', 値: 行 => 行.reason }, { 名: '扱い', 値: 行 => 行.canOmit ? '除いて書き出せます' : '書き出せません' }], 受けた.notices),
                受けた.canExport && 要素('label', {}, 了解, ' 書き出さない項目を確認しました')],
            要素('div.道具', {}, 実行),
            名の一覧('表', 受けた.tables), 表以外.map(([題, 名々]) => 名の一覧(題, 名々)),
            受けた.canExport && 要素('p.注意', {}, '元のアクセス制限は移しません。書き出した後に、使う人の権限を決めてください。'),
            受けた.issues?.length > 0 && 要素('details', { open: true }, 要素('summary.注意', {}, `SeamlessDB と同じ動きにならない所が ${受けた.issues.length} 件あります`), 違いの表(受けた.issues)));
    }
}
export const 画面 = {
    取り込み: { 題: () => 'ほかの DB から取り込む', 共通: true, 一つだけ: true, 描く: 取り込みを描く },
    書き出し: { 題: () => '書き出し', 描く: 書き出しを描く }
};

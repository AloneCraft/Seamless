import { 要素, ボタン, 入れ替え, 作業欄, 確認, 数 } from '../dom.js';
import { 全部読む, ツリー名, クエリの例, 例の書き方 } from '../catalog.js';
import { IDE, VSCodeである } from '../host.js';
import { 文の履歴 } from '../history.js';
import { 一覧 } from '../grid.js';
import { 実行結果 } from './data.js';
import { 計画を表示, 段階比較を表示, 判断を表示 } from './plan.js';

/** 文の中の位置を、1から数えた行と桁にする。 */
export function 行と桁(文, 位置) {
    const 前 = 文.slice(0, 位置).split('\n');
    return { 行: 前.length, 桁: 前.at(-1).length + 1 };
}

export function 問いの条件(code, isRelational, validateOnly, plan, stages) {
    return { code, isRelational, validateOnly, includePlan: !validateOnly && plan, ...!validateOnly && !isRelational && stages ? { optimizationStages: [0, 1, 2, 3] } : {} };
}
export function SQL候補(前, 物々) {
    const 語 = 前.match(/(?:\[(?:[^\]\r\n]|\]\])*\]\.|[\p{L}\p{N}\p{M}_]+\.)?(?:\[(?:[^\]\r\n]|\]\])*|[\p{L}\p{N}\p{M}_]*)$/u)[0];
    const 接頭 = 語.replaceAll('[', '').replaceAll(']', '').toLowerCase();
    const 引用 = 名 => '[' + 名.replaceAll(']', ']]') + ']';
    const 候補 = new Set();
    for (const 物 of 物々) {
        if (!['Table', 'View', 'TableFunction', 'ScalarFunction'].includes(物.kind)) continue;
        const 部分 = [物.schema, 物.name].filter(Boolean);
        if ([部分.join('.'), 物.name].some(名 => 名.toLowerCase().startsWith(接頭))) 候補.add(部分.map(引用).join('.'));
    }
    if (!語.includes('[')) {
        for (const 語句 of ['SELECT', 'FROM', 'WHERE', 'JOIN', 'ON', 'GROUP BY', 'ORDER BY', 'HAVING', 'DISTINCT', 'AS', 'AND', 'OR', 'IS NULL']) {
            if (語句.toLowerCase().startsWith(接頭)) 候補.add(語句);
        }
    }
    return [...候補].map(挿入 => ({ 表示: 挿入, 挿入, 長さ: 語.length }));
}
export function クエリ同期(送信, 読む, 反映, 通知) {
    let 相手, 世代 = 0, 変換中 = false;
    function 解除(理由) {
        世代++;
        if (相手) 送信('detachQueryEditor', { link: 相手.link }).catch(誤り => 通知(誤り.message));
        相手 = null;
        if (理由) 通知(理由);
    }
    function 競合(理由) {
        解除(理由 + ' 双方の入力を残して同期を停止しました。');
    }
    async function 開く(language) {
        解除();
        const 版 = 世代, code = 読む();
        const 文書 = await 送信('openQueryEditor', { language, code });
        if (版 !== 世代) return 送信('detachQueryEditor', { link: 文書.link });
        相手 = 文書;
        if (読む() !== code && 文書.code !== code) return 競合('開いている間に両方で変更されました。');
        if (文書.code !== code) 反映(文書.code);
        await 入力();
    }
    async function 入力() {
        const 先 = 相手;
        if (!先 || 先.送信中 || 変換中) return;
        try {
            while (先 === 相手 && !変換中 && 読む() !== 先.code) {
                先.送信中 = true;
                先.送信文 = 読む();
                const 結果 = await 送信('syncQueryEditor', { link: 先.link, version: 先.version, code: 先.送信文 });
                先.version = 結果.version;
                先.code = 先.送信文;
            }
        } catch (誤り) {
            if (先 === 相手) 競合(誤り.message);
        } finally {
            先.送信中 = false;
        }
    }
    function 受信({ link, version, code, closed }) {
        if (相手?.link !== link) return;
        if (closed) return 解除('VS Code の未保存文書との同期を終了しました。クエリ欄の入力は残っています。');
        if (version <= 相手.version || (相手.送信中 && code === 相手.送信文)) return;
        if (変換中 || 相手.送信中 || 読む() !== 相手.code) return 競合('同時に変更されました。');
        相手.version = version;
        相手.code = code;
        if (読む() !== code) 反映(code);
    }
    return { 開く, 入力, 受信, 解除, 変換(中) { 変換中 = 中; if (!中) return 入力(); },
        閉じてよいか() {
            if (!相手 || (!相手.送信中 && 読む() === 相手.code && !変換中)) return true;
            通知('同期中です。完了してから閉じてください。');
            return false;
        } };
}
async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 結果 = 要素('div');
    const 欄の枠 = 要素('div.クエリ入力');
    const 位置 = 要素('span.薄い', {}, '1 行 1 桁');
    const 言語 = 要素('select', { 'aria-label': '書き方' }, 要素('option', { value: 'cs' }, 'C#'), 要素('option', { value: 'sql' }, 'SQL'), 要素('option', { value: 'rel' }, '関係代数（.rel）'));
    const 計画も = 要素('input', { type: 'checkbox' });
    const 段階も = 要素('input', { type: 'checkbox' });
    const 実行ボタン = ボタン('実行', () => 実行());
    const 補完する = async (code, position) => {
        if (言語.value === 'sql') {
            const DB = await 文脈.DB();
            const schemas = await 全部読む(p => 文脈.要求('schemas', p), { databaseId: DB.id });
            const 物々 = [];
            for (const schema of schemas) {
                if (schema.name !== 'System') 物々.push(...await 全部読む(p => 文脈.要求('objects', p), { databaseId: DB.id, schema: schema.name }));
            }
            const items = SQL候補(code.slice(0, position), 物々);
            const length = items[0]?.長さ ?? 0;
            return { start: position - length, length, items: items.map(項目 => ({ insertText: 項目.挿入, displayText: '', kind: 'Keyword' })) };
        }
        return 支援(code, position);
    };
    const 支援 = async (code, position) => {
        const DB = await 文脈.DB();
        const 結果 = await 文脈.要求('assistAdHocQuery', { database: DB.name, expectedVersion: DB.version, code, position, isRelational: 言語.value === 'rel' });
        if (結果.unavailableReason) 作業.知らせる(結果.unavailableReason, '注意');
        return 結果;
    };
    const 欄 = await 文脈.編集欄を作る(欄の枠, {
        例: 例の書き方.cs, 補完: 補完する,
        引数: async (code, position) => 言語.value === 'cs' ? 支援(code, position) : null,
        失敗: 説明 => 作業.知らせる(説明, '注意')
    });
    欄.位置((行, 桁) => { 位置.textContent = 行 + ' 行 ' + 桁 + ' 桁'; });
    const 持ち主 = {};
    const 入力の履歴 = 文の履歴(文脈.履歴, 持ち主, { 書く: (文, 番号) => 欄.戻す(文, 番号), 見せる: 文脈.見せる });
    欄.編集(入力の履歴.記録);
    欄.取り消しキー(やり直し => 文脈.履歴.反映(やり直し));
    // VS Code の文書から届いた変更や、別のクエリを受け取った後は、前の入力へは戻さない。
    const 同期 = クエリ同期(IDE, () => 欄.値, 値 => { 文脈.履歴.捨てる(持ち主); 欄.反映(値); }, 説明 => 作業.知らせる(説明, '注意'));
    const IDEで編集 = VSCodeである && ボタン('VS Code で編集', async () => {
        IDEで編集.disabled = true;
        try { await 同期.開く(言語.value); }
        catch (誤り) { 作業.場所.textContent = 誤り.message; }
        finally { IDEで編集.disabled = false; }
    });
    欄.変換(中 => { 入力の履歴.変換(中); 同期.変換(中); });
    欄.入力(同期.入力);
    言語.addEventListener('change', () => 同期.解除());
    const 検査ボタン = ボタン('検査', () => 実行(true));
    const 案内 = 要素('span.薄い', {}, 'q は DB を表します');
    let 例 = 例の書き方;
    /** 例は手がかりなので、読めないときは書き方だけを出す。 */
    async function 例を読む() {
        try {
            例 = await クエリの例(文脈.要求, (await 文脈.DB()).id);
        } catch {
            例 = 例の書き方;
        }
        欄.例(例[言語.value]);
    }
    function 言語を反映() {
        const sql = 言語.value === 'sql';
        段階も.disabled = 言語.value !== 'cs';
        計画も.disabled = sql;
        検査ボタン.disabled = 実行ボタン.disabled;
        検査ボタン.title = sql ? 'SQL の構文だけを検査（Ctrl+Shift+Enter）' : '実行せずに検査（Ctrl+Shift+Enter）';
        案内.textContent = sql ? 'SQL Server 方言。更新文も実行できます。' : 言語.value === 'rel' ? 'リレーションを読む式を入力します。' : 'q は DB を表します';
        欄.例(例[言語.value]);
        欄.言語(言語.value);
    }
    言語.addEventListener('change', 言語を反映);
    言語を反映();
    実行ボタン.title = '実行（Ctrl+Enter）';
    欄.実行キー(検査 => 実行(検査));
    入れ替え(場所, 要素('div.道具', {}, 実行ボタン, 検査ボタン, IDEで編集, 言語, 要素('label', {}, 計画も, ' 計画を出す'), 要素('label', {}, 段階も, ' 最適化の段階を比べる'), 案内, 位置), 欄の枠, 作業.場所, 結果);
    async function 実行(検査 = false) {
        if (実行ボタン.disabled || !欄.値.trim()) {
            return;
        }
        const 送った文 = 欄.値;
        if (言語.value === 'sql') {
            if (検査) {
                検査ボタン.disabled = 実行ボタン.disabled = true;
                try {
                    const 診断 = await 作業.実行('SQL の構文を検査しています。', () => 文脈.要求('checkSqlSyntax', { text: 送った文 }));
                    if (!診断 || 欄.値 !== 送った文 || 言語.value !== 'sql') return;
                    入れ替え(結果, 診断.length ? 診断.map(項目 => 要素('p.誤り', {},
                        場所の釦({ ...項目, path: 'Query.sql' }, 送った文), ' ' + 項目.message))
                        : [要素('p', {}, 'SQL の構文に誤りはありません。表名・列名や権限は検査していません。')]);
                } finally {
                    実行ボタン.disabled = false;
                    言語を反映();
                }
                return;
            }
            if (!await 確認('SQL を実行しますか？', 要素('div', {}, 要素('p', {}, 文脈.対象名 + 'の DB に対して実行します。更新文は保存されます。'), 要素('pre', {}, 送った文)), [{ 文: '実行', 値: true, 組: '危険' }], 文脈.対象名)) return;
            if (欄.値 !== 送った文 || 言語.value !== 'sql' || 実行ボタン.disabled) return;
            検査ボタン.disabled = 実行ボタン.disabled = true;
            try {
                const 応答 = await 作業.実行('SQL を実行しています。', async 残り => {
                    const DB = await 文脈.DB();
                    return 文脈.要求('executeObject', { database: DB.name, expectedVersion: DB.version, objectId: 'SQL', arguments: [], sqlText: 送った文, limit: 1000 }, { ...残り, 長い: true });
                }, { 中止できる: true });
                入れ替え(結果, (応答?.sqlStatements ?? []).map(項目 => {
                    const 行 = SQL行(送った文, 項目.errorLine);
                    return 要素('section', {}, 要素('h3', {}, 項目.number + ' ' + 項目.kind),
                        項目.error && 要素('p.誤り', {}, 行 && 場所の釦({ path: 'Query.sql', ...行 }, 送った文), 項目.error),
                        項目.rowsAffected != null && 要素('p', {}, 項目.rowsAffected + ' 行更新'),
                        項目.data && 実行結果(項目.data));
                }));
            } finally {
                実行ボタン.disabled = false;
                言語を反映();
            }
            return;
        }
        const 条件 = 問いの条件(送った文, 言語.value === 'rel', 検査, 計画も.checked, 段階も.checked);
        検査ボタン.disabled = 実行ボタン.disabled = true;
        const 開始 = performance.now();
        const 受けた = await 作業.実行(検査 ? '検査しています。' : '実行しています。', async 残り => {
            const DB = await 文脈.DB();
            return 文脈.要求('executeAdHocQuery', { database: DB.name, expectedVersion: DB.version, ...条件 }, { ...残り, 長い: true });
        }, { 中止できる: true });
        実行ボタン.disabled = false;
        言語を反映();
        if (!受けた) {
            入れ替え(結果);
            return;
        }
        // 同じ誤りが、生成したコードの位置でも報告される。入力した文の分だけを出す。
        const 自分の = 受けた.diagnostics.filter(項目 => !項目.path || /^Query\.(cs|rel)$/.test(項目.path));
        const 問題 = 自分の.length > 0 ? 自分の : 受けた.diagnostics;
        入れ替え(結果, 検査 && 問題.length === 0 && 要素('p', {}, 欄.値 === 送った文 ? '検査で問題は見つかりませんでした。' : '検査後に入力が変更されました。'), 問題.length > 0 && 一覧([{ 名: '場所', 値: 項目 => 場所の釦(項目, 送った文) }, { 名: '種類', 値: 項目 => ({ Error: '誤り', Warning: '警告' }[項目.severity] ?? 項目.severity) }, { 名: '番号', 値: 項目 => 項目.code }, { 名: '内容', 値: 項目 => 項目.message }], 問題),
            受けた.result && [要素('p.薄い', {}, `${数(Math.round(performance.now() - 開始))} ミリ秒`), 実行結果(受けた.result)], 受けた.plan && [要素('h2', {}, '実行計画'), 計画を表示(受けた.plan)], 判断を表示(受けた.optimizationDecisions), 段階比較を表示(受けた.optimizationComparison));
    }
    /** 押すと、クエリの中の誤りの所を選ぶ。 */
    function 場所の釦({ path, start, length }, 送った文) {
        if (!/^Query\.(cs|rel|sql)$/.test(path ?? '')) {
            return '';
        }
        const { 行, 桁 } = 行と桁(送った文, start);
        return 要素('button.リンク', { type: 'button', title: '誤りの所を選ぶ', onclick: () => {
            // 直した後は位置が違うので、同じ文のときだけ選ぶ。
            if (欄.値 === 送った文) 欄.選ぶ(start, Math.max(length, 1));
            else 欄.焦点();
        } }, `${行} 行 ${桁} 桁`);
    }
    async function 受け取る({ code, relational, sql, run }) {
        if (code === undefined) {
            return;
        }
        同期.解除();
        文脈.履歴.捨てる(持ち主);
        欄.値 = code;
        言語.value = sql ? 'sql' : relational ? 'rel' : 'cs';
        言語を反映();
        if (run && (文脈.対象 !== 'production' || await 確認('運用用で実行します', 要素('p', {}, 'エディターの選択範囲を、運用中の DB で実行します。'), [{ 文: '運用用で実行', 値: true, 組: '危険' }], 文脈.対象名))) {
            await 実行();
        }
    }
    例を読む();
    await 受け取る(引数);
    return { 受け取る, 状態が変わった: 例を読む, クエリ更新: 同期.受信, 片付ける: () => { 同期.解除(); 文脈.履歴.捨てる(持ち主); 欄.片付ける(); }, 閉じてよいか: 同期.閉じてよいか };
}
export const 画面 = { クエリ: { 題: () => 'クエリ', 一つだけ: true, 描く } };
export function SQL行(文, 番号) {
    const 行 = 文.split('\n');
    if (!Number.isInteger(番号) || 番号 < 1 || 番号 > 行.length) return null;
    return { start: 行.slice(0, 番号 - 1).reduce((n, s) => n + s.length + 1, 0), length: 行[番号 - 1].length };
}

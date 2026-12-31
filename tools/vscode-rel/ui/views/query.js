import { 文字倍率, 要素, ボタン, 入れ替え, 作業欄, 確認, 数 } from '../dom.js';
import { 全部読む, ツリー名 } from '../catalog.js';
import { IDE, VSCodeである } from '../host.js';
import { 一覧 } from '../grid.js';
import { 実行結果 } from './data.js';
import { 計画を表示, 段階比較を表示, 判断を表示 } from './plan.js';

/** 文の中の位置を、1から数えた行と桁にする。 */
export function 行と桁(文, 位置) {
    const 前 = 文.slice(0, 位置).split('\n');
    return { 行: 前.length, 桁: 前.at(-1).length + 1 };
}

export function 一致位置(本文, 語, 始, 終, 逆) {
    if (!語) return -1;
    const 位置 = 逆 ? (始 < 語.length ? -1 : 本文.lastIndexOf(語, 始 - 語.length)) : 本文.indexOf(語, 終);
    return 位置 >= 0 ? 位置 : 逆 ? 本文.lastIndexOf(語) : 本文.indexOf(語);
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
export function 補完候補(前, 関係, 物々) {
    const 語 = 前.match(/[\p{L}\p{N}\p{M}_.]*$/u)[0];
    const 候補 = [];
    for (const 物 of 物々) {
        if (!['Table', 'View', 'TableFunction', 'ScalarFunction', 'Property'].includes(物.kind) || (関係 && !物.usesRelation)) continue;
        const 名前 = (関係 ? '' : 'q.') + 物.id;
        const 表示 = 名前.slice(0, -物.name.length) + ツリー名(物);
        if (名前.toLowerCase().startsWith(語.toLowerCase())) 候補.push({ 表示, 挿入: 名前, 長さ: 語.length });
    }
    return 候補;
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
    const 文 = 要素('textarea.コード', { spellcheck: false, 'aria-label': 'クエリ', placeholder: 'q.商品.Where(p=>p.価格>100)' });
    文字倍率(文);
    文.wrap = 'off';
    const 行番号 = 要素('pre.クエリ行', { 'aria-hidden': 'true' });
    const 位置 = 要素('span.薄い');
    const 更新 = () => {
        const { 行, 桁 } = 行と桁(文.value, 文.selectionStart);
        位置.textContent = 行 + ' 行 ' + 桁 + ' 桁';
        const 行数 = 文.value.split('\n').length;
        if (行番号.childElementCount !== 行数) {
            行番号.replaceChildren(...Array.from({ length: 行数 }, (_, i) => 要素('div', {}, String(i + 1))));
        }
        行番号.scrollTop = 文.scrollTop;
    };
    for (const 種 of ['input', 'selectionchange', 'scroll']) 文.addEventListener(種, 更新);
    文.addEventListener('wheel', () => { 行番号.style.fontSize = 文.style.fontSize; });
    更新();
    const 言語 = 要素('select', { 'aria-label': '書き方' }, 要素('option', { value: 'cs' }, 'C#'), 要素('option', { value: 'sql' }, 'SQL'), 要素('option', { value: 'rel' }, '関係代数（.rel）'));
    const 計画も = 要素('input', { type: 'checkbox' });
    const 段階も = 要素('input', { type: 'checkbox' });
    const 実行ボタン = ボタン('実行', () => 実行());
    const 同期 = クエリ同期(IDE, () => 文.value, 値 => {
        let 始 = 0, 末 = 0;
        const 前 = 文.value;
        while (始 < 前.length && 前[始] === 値[始]) 始++;
        while (末 < Math.min(前.length, 値.length) - 始 && 前[前.length - 1 - 末] === 値[値.length - 1 - 末]) 末++;
        文.setRangeText(値.slice(始, 値.length - 末), 始, 前.length - 末, 'preserve');
        取消();
        更新();
    }, 説明 => 作業.知らせる(説明, '注意'));
    const IDEで編集 = VSCodeである && ボタン('VS Code で編集', async () => {
        IDEで編集.disabled = true;
        try { await 同期.開く(言語.value); }
        catch (誤り) { 作業.場所.textContent = 誤り.message; }
        finally { IDEで編集.disabled = false; }
    });
    文.addEventListener('compositionstart', () => 同期.変換(true));
    文.addEventListener('compositionend', () => 同期.変換(false));
    文.addEventListener('input', 同期.入力);
    言語.addEventListener('change', () => 同期.解除());
    const 検査ボタン = ボタン('検査', () => 実行(true));
    const 候補欄 = 要素('select', { hidden: true, size: 6, 'aria-label': 'クエリの入力候補' });
    let 世代 = 0;
    function 取消() { 世代++; 候補欄.hidden = true; }
    文.addEventListener('input', 取消);
    const 案内 = 要素('span.薄い', {}, 'q は DB を表します');
    function 言語を反映() {
        const sql = 言語.value === 'sql';
        段階も.disabled = 言語.value !== 'cs';
        計画も.disabled = sql;
        検査ボタン.disabled = 実行ボタン.disabled;
        検査ボタン.title = sql ? 'SQL の構文だけを検査（Ctrl+Shift+Enter）' : '実行せずに検査（Ctrl+Shift+Enter）';
        案内.textContent = sql ? 'SQL Server 方言。更新文も実行できます。' : 言語.value === 'rel' ? 'リレーションを読む式を入力します。' : 'q は DB を表します';
        文.placeholder = sql ? 'SELECT * FROM [Row].[商品]' : 言語.value === 'rel' ? 'Relational.商品' : 'q.Row.商品.Where(p=>p.単価>100)';
        取消();
    }
    言語.addEventListener('change', 言語を反映);
    言語を反映();
    async function 補完() {
        const sql = 言語.value === 'sql';
        const 版 = ++世代;
        const 先頭 = 文.selectionStart;
        const 末尾 = 文.selectionEnd;
        const 入力 = 文.value;
        const 関係 = 言語.value === 'rel';
        try {
            const DB = await 文脈.DB();
            const schemas = await 全部読む(p => 文脈.要求('schemas', p), { databaseId: DB.id });
            const 物々 = [];
            for (const schema of schemas) {
                if (版 !== 世代) return;
                if (schema.name !== 'System') 物々.push(...await 全部読む(p => 文脈.要求('objects', p), { databaseId: DB.id, schema: schema.name }));
            }
            if (版 !== 世代 || 文.selectionStart !== 先頭 || 文.selectionEnd !== 末尾 || 文.value !== 入力 || document.activeElement !== 文) return;
            const 一致 = sql ? SQL候補(入力.slice(0, 先頭), 物々) : 補完候補(入力.slice(0, 先頭), 関係, 物々);
            if (!一致.length) { 作業.場所.textContent = '一致する候補はありません。'; return; }
            候補欄.replaceChildren(...一致.map(項目 => 要素('option', {}, 項目.表示)));
            候補欄.hidden = false;
            候補欄.selectedIndex = 0;
            const 決定 = () => {
                const 項目 = 一致[候補欄.selectedIndex];
                if (!項目 || 版 !== 世代 || 文.value !== 入力) return;
                文.focus();
                文.setSelectionRange(先頭 - 項目.長さ, 末尾);
                if (!document.execCommand('insertText', false, 項目.挿入)) 作業.場所.textContent = '候補を入力できません。';
            };
            候補欄.ondblclick = 決定;
            候補欄.onblur = 取消;
            候補欄.onkeydown = 事象 => {
                if (事象.isComposing) return;
                if (!['Enter', 'Tab', 'Escape'].includes(事象.key)) return;
                事象.preventDefault();
                事象.stopPropagation();
                if (事象.key === 'Escape') 文.focus();
                else 決定();
            };
            候補欄.focus();
        } catch (誤り) {
            if (版 === 世代) 作業.場所.textContent = 誤り.message;
        }
    }
    実行ボタン.title = '実行（Ctrl+Enter）';
    const 語 = 要素('input', { placeholder: '検索', 'aria-label': '検索する文字列' });
    const 置換 = 要素('input', { placeholder: '置換後', 'aria-label': '置換後の文字列' });
    const 状態 = 要素('span', { role: 'status' });
    const 閉じる = () => { 検索欄.hidden = true; 文.focus(); };
    function 探す(逆 = false) {
        const 始 = 一致位置(文.value, 語.value, 文.selectionStart, 文.selectionEnd, 逆);
        状態.textContent = 始 < 0 ? '一致なし' : '';
        if (始 < 0) return;
        文.focus();
        文.setSelectionRange(始, 始 + 語.value.length);
        文.scrollTop = Math.max(0, (行と桁(文.value, 始).行 - 1) * parseFloat(getComputedStyle(文).lineHeight) - 文.clientHeight / 2);
        更新();
    }
    function 置き換える(全て) {
        if (!語.value || !文.value.includes(語.value) || (!全て && 文.value.slice(文.selectionStart, 文.selectionEnd) !== 語.value)) return 探す();
        const 値 = 全て ? 文.value.replaceAll(語.value, () => 置換.value) : 置換.value;
        文.focus();
        if (全て) 文.select();
        if (!document.execCommand(値 ? 'insertText' : 'delete', false, 値)) {
            状態.textContent = 'この環境では置換できません。';
            return;
        }
        更新();
        if (!全て) 探す();
    }
    const 検索欄 = 要素('div.道具', { hidden: true }, 語, ボタン('前へ', () => 探す(true)), ボタン('次へ', () => 探す()), 置換, ボタン('置換', () => 置き換える(false)), ボタン('すべて置換', () => 置き換える(true)), 状態, ボタン('閉じる', 閉じる));
    語.addEventListener('input', () => { 状態.textContent = ''; });
    function 検索キー(出来事) {
        if (出来事.isComposing || 出来事.keyCode === 229) return;
        const キー = 出来事.key.toLowerCase();
        if ((出来事.ctrlKey || 出来事.metaKey) && ['f', 'h'].includes(キー)) {
            const 選択 = 文.value.slice(文.selectionStart, 文.selectionEnd);
            if (選択 && !選択.includes('\n')) 語.value = 選択;
            検索欄.hidden = false;
            状態.textContent = '';
            const 入力 = キー === 'h' && 語.value ? 置換 : 語;
            入力.focus();
            入力.select();
        } else if (検索欄.hidden) return;
        else if (キー === 'escape') 閉じる();
        else if (キー === 'f3' || (キー === 'enter' && 出来事.target === 語)) 探す(出来事.shiftKey);
        else if (キー === 'enter' && 出来事.target === 置換) 置き換える(false);
        else return;
        出来事.preventDefault();
        出来事.stopPropagation();
    }
    検索欄.addEventListener('keydown', 検索キー);
    文.addEventListener('keydown', 出来事 => {
        検索キー(出来事);
        if (出来事.defaultPrevented) return;
        if (出来事.isComposing || 出来事.keyCode === 229) return;
        if (出来事.ctrlKey && 出来事.code === 'Space') {
            出来事.preventDefault();
            補完();
            return;
        }
        if (出来事.ctrlKey && 出来事.key === 'Enter') {
            出来事.preventDefault();
            実行(出来事.shiftKey);
            return;
        }
        if (出来事.ctrlKey || 出来事.metaKey || 出来事.altKey) return;
        const 編集 = 字下げ(文.value, 文.selectionStart, 文.selectionEnd, 出来事.key, 出来事.shiftKey);
        if (!編集) return;
        出来事.preventDefault();
        文.setSelectionRange(編集.始, 編集.終);
        if (!document.execCommand(編集.挿入 ? 'insertText' : 'delete', false, 編集.挿入)) {
            作業.場所.textContent = 'この環境では字下げを適用できません。';
            return;
        }
        文.setSelectionRange(編集.選択始, 編集.選択終);
        更新();
    });
    入れ替え(場所, 要素('div.道具', {}, 実行ボタン, 検査ボタン, IDEで編集, 言語, 要素('label', {}, 計画も, ' 計画を出す'), 要素('label', {}, 段階も, ' 最適化の段階を比べる'), 案内, 位置), 検索欄, 要素('div.クエリ入力', {}, 行番号, 文), 候補欄, 作業.場所, 結果);
    async function 実行(検査 = false) {
        if (実行ボタン.disabled || !文.value.trim()) {
            return;
        }
        const 送った文 = 文.value;
        if (言語.value === 'sql') {
            if (検査) {
                検査ボタン.disabled = 実行ボタン.disabled = true;
                try {
                    const 診断 = await 作業.実行('SQL の構文を検査しています。', () => 文脈.要求('checkSqlSyntax', { text: 送った文 }));
                    if (!診断 || 文.value !== 送った文 || 言語.value !== 'sql') return;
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
            if (文.value !== 送った文 || 言語.value !== 'sql' || 実行ボタン.disabled) return;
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
        入れ替え(結果, 検査 && 問題.length === 0 && 要素('p', {}, 文.value === 送った文 ? '検査で問題は見つかりませんでした。' : '検査後に入力が変更されました。'), 問題.length > 0 && 一覧([{ 名: '場所', 値: 項目 => 場所の釦(項目, 送った文) }, { 名: '種類', 値: 項目 => ({ Error: '誤り', Warning: '警告' }[項目.severity] ?? 項目.severity) }, { 名: '番号', 値: 項目 => 項目.code }, { 名: '内容', 値: 項目 => 項目.message }], 問題),
            受けた.result && [要素('p.薄い', {}, `${数(Math.round(performance.now() - 開始))} ミリ秒`), 実行結果(受けた.result)], 受けた.plan && [要素('h2', {}, '実行計画'), 計画を表示(受けた.plan)], 判断を表示(受けた.optimizationDecisions), 段階比較を表示(受けた.optimizationComparison));
    }
    /** 押すと、クエリの中の誤りの所を選ぶ。 */
    function 場所の釦({ path, start, length }, 送った文) {
        if (!/^Query\.(cs|rel|sql)$/.test(path ?? '')) {
            return '';
        }
        const { 行, 桁 } = 行と桁(送った文, start);
        return 要素('button.リンク', { type: 'button', title: '誤りの所を選ぶ', onclick: () => {
            文.focus();
            // 直した後は位置が違うので、同じ文のときだけ選ぶ。
            if (文.value === 送った文) {
                文.setSelectionRange(start, start + Math.max(length, 1));
            }
        } }, `${行} 行 ${桁} 桁`);
    }
    async function 受け取る({ code, relational, sql, run }) {
        if (code === undefined) {
            return;
        }
        同期.解除();
        文.value = code;
        更新();
        言語.value = sql ? 'sql' : relational ? 'rel' : 'cs';
        言語を反映();
        if (run && (文脈.対象 !== 'production' || await 確認('運用用で実行します', 要素('p', {}, 'エディターの選択範囲を、運用中の DB で実行します。'), [{ 文: '運用用で実行', 値: true, 組: '危険' }], 文脈.対象名))) {
            await 実行();
        }
    }
    await 受け取る(引数);
    return { 受け取る, クエリ更新: 同期.受信, 片付ける: 同期.解除, 閉じてよいか: 同期.閉じてよいか };
}
export const 画面 = { クエリ: { 題: () => 'クエリ', 一つだけ: true, 描く } };
export function 字下げ(文, 始, 終, キー, 戻す) {
    const 頭 = 文.slice(0, 始).lastIndexOf('\n') + 1;
    const 前 = 文.slice(頭, 始);
    if (キー === 'Enter') {
        const 挿入 = '\n' + 前.match(/^[ \t]*/)[0] + (/[{[(]\s*$/.test(前) ? '    ' : '');
        return { 始, 終, 挿入, 選択始: 始 + 挿入.length, 選択終: 始 + 挿入.length };
    }
    if (キー !== 'Tab') return null;
    if (始 === 終 && !戻す) {
        const 挿入 = ' '.repeat(4 - 前.length % 4);
        return { 始, 終, 挿入, 選択始: 始 + 挿入.length, 選択終: 始 + 挿入.length };
    }
    const 末尾 = 文.indexOf('\n', 終 > 始 ? 終 - 1 : 終);
    const 端 = 末尾 < 0 ? 文.length : 末尾;
    const 元 = 文.slice(頭, 端);
    const 挿入 = 戻す ? 元.replace(/^(?: {1,4}|\t)/gm, '') : 元.replace(/^/gm, '    ');
    if (元 === 挿入) return null;
    const 位置 = Math.max(頭, 始 + 挿入.length - 元.length);
    return { 始: 頭, 終: 端, 挿入, 選択始: 始 === 終 ? 位置 : 頭, 選択終: 始 === 終 ? 位置 : 頭 + 挿入.length };
}
export function SQL行(文, 番号) {
    const 行 = 文.split('\n');
    if (!Number.isInteger(番号) || 番号 < 1 || 番号 > 行.length) return null;
    return { start: 行.slice(0, 番号 - 1).reduce((n, s) => n + s.length + 1, 0), length: 行[番号 - 1].length };
}

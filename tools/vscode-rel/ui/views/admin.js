import { 要素, ボタン, 文を変える, 入れ替え, 作業欄, 確認, 日時, 数, 大きさ } from '../dom.js';
import { 一覧 } from '../grid.js';
import { IDE } from '../host.js';

const 操作名 = ['参照', 'データ更新', '定義変更', '権限変更', '利用者変更', 'ソース参照', '検証', 'その他'];
const 結果名 = ['成功', '失敗', '中止', '拒否', '不明'];
const 変更名 = { UserChanged: '利用者の変更', DraftSaved: '下書きの保存', DatabaseRenamed: 'DB の名前の変更', Rebuilt: '作り直し', Applied: '公開', ValidationPassed: '検証に合格', ValidationFailed: '検証に失敗' };
/** ページ送りのある一覧を、最後まで読む。 */
async function 全部(読む) {
    const 結果 = [];
    let 前;
    do {
        前 = await 読む(前);
        結果.push(...前.items);
    } while (前.hasMore);
    return { items: 結果, version: 前.version };
}

async function 状態を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    入れ替え(場所, 要素('div.道具', {}, ボタン('更新', 読む, '控えめ')), 作業.場所, 下);
    async function 読む() {
        await 作業.実行('状態を確認しています。', async () => {
            const 情報 = await 文脈.管理('info');
            const 健康 = await 文脈.管理('serverHealth');
            const 保存先 = await 文脈.要求('readRows', { database: 'system', table: 'StorageStatus', limit: 25 });
            const 設定 = await 文脈.管理('serverSettings').catch(() => null);
            const 場所々 = await 文脈.要求('readRows', { database: 'system', table: 'StorageLocation', limit: 100 }).catch(() => null);
            const 値 = (名, 中) => [要素('span.薄い', {}, 名), 要素('span', {}, 中)];
            const 重さ = { normal: '正常', warning: '注意', critical: '危険' };
            const 測った = 健康.metrics.filter(項目 => 項目.percent !== null || 項目.severity !== 'normal');
            入れ替え(下,
                要素('div.欄', {}, 値('OS', 情報.operatingSystem), 値('管理の識別番号', 情報.instanceId), 設定 && [値('待ち受け', `${設定.running.address}:${設定.actualTcpPort}`), 値('保存先', 設定.root), 値('プロセス', String(設定.processId))]),
                要素('h2', {}, 'PC の状態'), 一覧([{ 名: '種類', 値: 行 => ({ CPU: 'CPU', Memory: 'メモリ', Network: '通信', Storage: '保存先' }[行.kind] ?? 行.kind) }, { 名: '対象', 値: 行 => 行.target }, { 名: '使用率', 値: 行 => 行.percent === null ? '' : 行.percent.toFixed(1) + ' %', 組: '数' }, { 名: '空き', 値: 行 => 大きさ(行.freeBytes), 組: '数' }, { 名: '状態', 値: 行 => 重さ[行.severity] ?? 行.severity }], 測った, { 空: 'まだ測っていません。' }),
                要素('h2', {}, 'DB の保存先'), 一覧([{ 名: 'DB', 値: 行 => 行.name }, { 名: '状態', 値: 行 => 行.status }, { 名: '見つかったもの', 値: 行 => 行.found }, { 名: '理由', 値: 行 => 行.reason }, { 名: '対処', 値: 行 => 行.action }], 保存先.rows.map(行 => 行.values)),
                場所々?.rows.length > 0 && 要素('details', {}, 要素('summary', {}, '保存先のフォルダー'), 一覧([{ 名: '種類', 値: 行 => 行.role }, { 名: '版', 値: 行 => 行.publishedVersion }, { 名: '実際の場所', 値: 行 => 行.resolvedPath ?? 行.logicalPath }, { 名: '操作', 値: 行 => 行.resolvedPath ? ボタン('開く', () => IDE('openFolder', { path: 行.resolvedPath }), '控えめ') : '' }], 場所々.rows.map(行 => 行.values))),
                要素('h2', {}, 'Server の設定'), 要素('p', {}, '待ち受けの番号は、Server プロジェクトの Program.cs で決めます。ソースを変えたら、公開したときに運用用へ反映されます。'), ボタン('Program.cs を開く', () => IDE('openServerSettings'), '控えめ'));
        }, { 読み: true });
    }
    await 読む();
}

const 管理権限 = [[1, '表示'], [2, 'クエリ実行'], [64, '行参照'], [128, '行更新'], [4, '定義編集'], [8, '検証'], [16, '適用'], [32, '管理']];
async function 利用者を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 左 = 要素('div');
    const 右 = 要素('div');
    入れ替え(場所, 要素('div.道具', {}, ボタン('利用者を追加', () => 編集(null))), 作業.場所, 要素('div.左右', {}, 左, 右));
    async function 読む() {
        const 結果 = await 作業.実行('読み込んでいます。', () => 全部(前 => 文脈.管理('userProfiles', { cursor: 前?.nextCursor ?? 0 })), { 読み: true });
        if (結果) {
            入れ替え(左, 一覧([{ 名: '利用者', 値: 行 => 行.user.name }, { 名: '状態', 値: 行 => 行.user.disabled ? '無効' : '有効' }, { 名: '権限', 値: 行 => 行.user.grants.map(権 => 権.database + '：' + 権限の文(権.permissions)).join(' / ') }], 結果.items, { 選ぶ: 編集 }));
        }
    }
    const 権限の文 = 値 => 値 === 255 ? 'すべて' : 管理権限.filter(([印]) => 値 & 印).map(([, 名]) => 名).join('・') || 'なし';
    function 編集(元) {
        const 名前 = 要素('input', { value: 元?.user.name ?? '', disabled: 元 !== null });
        const パスワード = 要素('input', { type: 'password', autocomplete: 'new-password', placeholder: 元 ? '変えないときは空欄' : '' });
        const 無効 = 要素('input', { type: 'checkbox', checked: 元?.user.disabled ?? false });
        const 許可 = (元?.user.grants ?? [{ database: '*', permissions: 1 }]).map(行 => ({ ...行 }));
        const 権限表 = 要素('div');
        const 描く = () => 入れ替え(権限表, 許可.map((行, 位置) => 要素('div.道具.権限', {},
            要素('input', { value: 行.database, 'aria-label': 'DB（* はすべて）', oninput: 出来事 => { 行.database = 出来事.target.value; } }),
            管理権限.map(([印, 名]) => 要素('label', {}, 要素('input', { type: 'checkbox', checked: (行.permissions & 印) !== 0, onchange: 出来事 => { 行.permissions = 出来事.target.checked ? 行.permissions | 印 : 行.permissions & ~印; } }), 名)),
            ボタン('外す', () => { 許可.splice(位置, 1); 描く(); }, '控えめ'))), ボタン('権限を足す', () => { 許可.push({ database: '*', permissions: 1 }); 描く(); }, '控えめ'));
        描く();
        入れ替え(右, !元 && 要素('h2', {}, '新しい利用者'),
            要素('div.道具', {}, ボタン('保存', async () => {
                const 要求 = { change: { name: 名前.value.trim(), password: パスワード.value || null, grants: 許可, disabled: 無効.checked }, expectedStamp: 元?.stamp ?? null, createOnly: 元 === null };
                const 済み = await 作業.実行('保存しています。', () => 文脈.管理('editUserProfile', 要求));
                if (済み) {
                    await 読む();
                    編集(済み);
                    作業.知らせる('利用者を保存しました。', '良好');
                }
            }), ボタン('閉じる', () => 入れ替え(右), '控えめ')),
            要素('div.欄', {}, 要素('label', {}, '名前'), 名前, 要素('label', {}, 'パスワード'), パスワード, 要素('label.全幅', {}, 無効, ' 使えなくする')), 権限表);
    }
    await 読む();
}

const DB権限 = [[1, '一覧'], [2, '参照'], [4, '追加'], [8, '更新'], [16, '削除'], [32, '実行'], [64, 'ソース参照'], [128, '設計編集'], [256, '検証'], [512, '適用'], [1024, '権限管理'], [2048, 'サーバー管理'], [4096, 'DB の作成']];
async function ロールを描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 範囲 = 要素('select', { 'aria-label': '対象', onchange: () => 読む() });
    const 左 = 要素('div');
    const 右 = 要素('div');
    let 定義 = null;
    let サーバー = null;
    const 追加 = ボタン('ロールを追加', () => 編集({ id: crypto.randomUUID(), name: '' }, true));
    追加.hidden = true;
    入れ替え(場所, 要素('div.道具', {}, 範囲, 追加, 要素('span.薄い', {}, 'できる操作をロールにまとめ、利用者やグループに割り当てます。')), 作業.場所, 要素('div.左右', {}, 左, 右));
    async function 始める() {
        try {
            サーバー = (await 文脈.管理('info')).instanceId;
            const DB々 = await 全部(前 => 文脈.管理('authorizationDatabases', { version: 前?.version ?? 0, cursor: 前?.nextCursor ?? 0 }));
            入れ替え(範囲, DB々.items.map(項目 => 要素('option', { value: 項目.id }, 項目.name)), 要素('option', { value: サーバー }, 'サーバー全体'));
            await 読む();
        } catch (誤り) {
            範囲.hidden = true;
            入れ替え(左, 要素('p' + (誤り.code === 'InitializationRequired' ? '' : '.誤り'), {}, 誤り.code === 'InitializationRequired' ? '共通の権限の方針は、まだ設定していません。今は「利用者」で設定した権限を使います。' : 誤り.message));
        }
    }
    async function 読む() {
        const ID = 範囲.value;
        const 受けた = await 作業.実行('読み込んでいます。', () => 全部(前 => ID === サーバー
            ? 文脈.管理('authorizationScope', { scopeId: ID, version: 前?.version ?? 0, cursor: 前?.nextCursor ?? 0 })
            : 文脈.管理('authorizationDatabase', { databaseId: ID, version: 前?.version ?? 0, cursor: 前?.nextCursor ?? 0 })), { 読み: true });
        if (!受けた) {
            return;
        }
        定義 = { ID, 版: 受けた.version, 資源: 受けた.items.flatMap(項目 => 項目.resource ?? []), ロール: 受けた.items.flatMap(項目 => 項目.role ?? []), 規則: 受けた.items.flatMap(項目 => 項目.rule ?? []), 割当: 受けた.items.flatMap(項目 => 項目.binding ?? []) };
        入れ替え(右);
        追加.hidden = false;
        入れ替え(左, 一覧([{ 名: 'ロール', 値: 行 => 行.name }, { 名: '割り当て', 値: 行 => 定義.割当.filter(割 => 割.roleId === 行.id).length }], 定義.ロール, { 選ぶ: 行 => 編集(行, false) }));
    }
    const 資源名 = 項目 => {
        const 名 = [];
        for (let 今 = 項目; 今; 今 = 定義.資源.find(親 => 親.id === 今.parentId)) {
            名.unshift(今.name);
        }
        return 名.join(' / ');
    };
    function 編集(ロール, 新規) {
        const 名前 = 要素('input', { value: ロール.name, 'aria-label': 'ロール名' });
        const 規則 = 新規 ? [{ resourceId: 定義.ID, allow: 定義.ID === サーバー ? 0 : 2, deny: 0 }] : 定義.規則.filter(項目 => 項目.roleId === ロール.id).map(項目 => ({ ...項目.rule }));
        const 元の割当 = 定義.割当.filter(項目 => 項目.roleId === ロール.id);
        const 割当 = [...元の割当];
        const 中 = 要素('div');
        const 認証元 = 要素('input', { placeholder: '認証元の ID（GUID）', 'aria-label': '認証元の ID' });
        const 主体 = 要素('input', { placeholder: '利用者またはグループ', 'aria-label': '利用者またはグループ' });
        const 種別 = 要素('select', { 'aria-label': '種類' }, 要素('option', { value: '0' }, '利用者'), 要素('option', { value: '1' }, 'グループ'));
        const 描く = () => 入れ替え(中, 規則.map((行, 位置) => {
            const サーバーか = 定義.資源.find(項目 => 項目.id === 行.resourceId)?.kind === 0 || 行.resourceId === サーバー;
            return 要素('div.権限', {}, 要素('div.道具', {}, 要素('select', { 'aria-label': '対象', onchange: 出来事 => { 行.resourceId = 出来事.target.value; 描く(); } },
                (定義.資源.length > 0 ? 定義.資源 : [{ id: 定義.ID, name: '全体' }]).map(項目 => 要素('option', { value: 項目.id, selected: 項目.id === 行.resourceId }, 資源名(項目)))), ボタン('外す', () => { 規則.splice(位置, 1); 描く(); }, '控えめ')),
                ['allow', 'deny'].map(列 => 要素('div.道具', {}, 要素('strong', {}, 列 === 'allow' ? '許可' : '拒否'), DB権限.filter(([印]) => 印 < 2048 || サーバーか).map(([印, 名]) => 要素('label', {}, 要素('input', { type: 'checkbox', checked: (行[列] & 印) !== 0, onchange: 出来事 => { 行[列] = 出来事.target.checked ? 行[列] | 印 : 行[列] & ~印; } }), 名)))));
        }), ボタン('権限を足す', () => { 規則.push({ resourceId: 定義.ID, allow: 0, deny: 0 }); 描く(); }, '控えめ'),
        要素('h2', {}, '割り当て'), 割当.map((項目, 位置) => 要素('div.道具', {}, (項目.kind === 1 ? 'グループ ' : '利用者 ') + 項目.subject.value, ボタン('外す', () => { 割当.splice(位置, 1); 描く(); }, '控えめ'))),
        要素('div.道具', {}, 種別, 主体, 認証元, ボタン('割り当てる', () => {
            if (主体.value.trim() && /^[0-9a-f-]{36}$/i.test(認証元.value.trim())) {
                割当.push({ subject: { authorityId: 認証元.value.trim(), value: 主体.value.trim() }, kind: Number(種別.value), roleId: ロール.id });
                主体.value = '';
                描く();
            } else {
                作業.知らせる('利用者名と、認証元の ID を入力してください。', '誤り');
            }
        }, '控えめ')));
        描く();
        const 同じ = (左, 右) => 左.kind === 右.kind && 左.subject.value === 右.subject.value && 左.subject.authorityId === 右.subject.authorityId;
        入れ替え(右, 新規 && 要素('h2', {}, '新しいロール'), 要素('div.道具', {},
            ボタン('保存', () => 送る({ upsertRoles: [{ id: ロール.id, name: 名前.value.trim(), rules: 規則 }], assign: 割当.filter(項目 => !元の割当.some(元 => 同じ(元, 項目))), unassign: 元の割当.filter(元 => !割当.some(項目 => 同じ(元, 項目))) }, 'ロールを保存しました。')),
            !新規 && ボタン('ロールを削除', async () => {
                if (await 確認('ロールを削除しますか？', 要素('p', {}, `${ロール.name} と、その割り当てを消します。`), [{ 文: '削除', 値: true, 組: '危険' }])) {
                    await 送る({ removeRoles: [ロール.id] }, 'ロールを削除しました。');
                }
            }, '危険'), ボタン('閉じる', () => 入れ替え(右), '控えめ')),
            要素('div.欄', {}, 要素('label', {}, '名前'), 名前), 中);
    }
    async function 送る(変更, 文) {
        const operationId = crypto.randomUUID();
        const 共通 = { operationId, expectedVersion: 定義.版, ...変更 };
        const 済み = await 作業.実行('保存しています。', async () => {
            try {
                return await (定義.ID === サーバー ? 文脈.管理('authorizationScopeChange', { ...共通, scopeId: 定義.ID }) : 文脈.管理('authorizationChange', { ...共通, databaseId: 定義.ID }));
            } catch (誤り) {
                if (誤り.code !== 'Conflict') {
                    throw 誤り;
                }
                // 前の要求が届いていた場合は、その結果を使う。届いていなければ、衝突として知らせる。
                return await 文脈.管理('authorizationOperation', operationId).catch(() => { throw 誤り; });
            }
        });
        if (済み) {
            await 読む();
            作業.知らせる(文, '良好');
        }
    }
    await 始める();
}

async function 監査を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 欄 = (名, 種類 = 'text') => 要素('input', { type: 種類, placeholder: 名, 'aria-label': 名 });
    const 選び = (名, 候補) => 要素('select', { 'aria-label': 名 }, 要素('option', { value: '' }, 名 + '：すべて'), 候補.map((文, 値) => 要素('option', { value: String(値) }, 文)));
    const 種類 = 要素('select', { 'aria-label': '監査の種類', onchange: () => 探す(null) }, ['操作の記録', '参照の集計', 'ログの転記', '定義と公開の履歴'].map((文, 値) => 要素('option', { value: String(値) }, 文)));
    const 言葉 = 欄('検索する言葉');
    const 利用者 = 欄('利用者');
    const 開始 = 欄('開始日時', 'datetime-local');
    const 終了 = 欄('終了日時', 'datetime-local');
    const 操作 = 選び('操作', 操作名);
    const 結果 = 選び('結果', 結果名);
    入れ替え(場所, 要素('form.道具', { onsubmit: 出来事 => { 出来事.preventDefault(); 探す(null); } }, 種類, 言葉, 利用者, 開始, 終了, 操作, 結果, 文を変える(要素('button', { type: 'submit' }), '検索')), 作業.場所, 下);
    let 条件;
    async function 探す(続き) {
        await 作業.実行('検索しています。', async () => {
            if (種類.value === '3') {
                const ページ = await 文脈.管理('history', { cursor: 続き?.nextCursor ?? 0 });
                入れ替え(下, 一覧([{ 名: '日時', 値: 行 => 日時(行.at) }, { 名: 'DB', 値: 行 => 行.database }, { 名: '利用者', 値: 行 => 行.user }, { 名: '操作', 値: 行 => 変更名[行.action] ?? 行.action }, { 名: '版', 値: 行 => 行.version }, { 名: '定義の ID', 値: 行 => 行.definitionId }], ページ.items, { 空: '履歴はありません。' }), 次(ページ));
                return;
            }
            if (種類.value === '2') {
                const ページ = await 文脈.管理('auditDelivery', { cursor: 続き?.nextCursor ?? 0 });
                入れ替え(下, 要素('p', {}, '転記係：' + (ページ.running ? '稼働中' : '停止中') + (ページ.errorCode ? '（' + ページ.errorCode + '）' : '')), 一覧([{ 名: 'DB', 値: 行 => 行.database }, { 名: '世代', 値: 行 => 行.archived ? '前の世代' : '現行' }, { 名: '転記', 値: 行 => 行.drained ? '完了' : `${行.acknowledgedLsn ?? 0} / ${行.durableLsn ?? 0}` }, { 名: '更新', 値: 行 => 日時(行.stateUpdatedUtc) }, { 名: '誤り', 値: 行 => 行.errorCode ?? '' }], ページ.items), 次(ページ));
                return;
            }
            const 時刻 = 欄 => 欄.value ? new Date(欄.value).toISOString() : null;
            条件 = 続き ? { ...条件, before: 続き.nextBefore, ceiling: 続き.ceiling } : { text: 言葉.value.trim() || null, subjectId: 利用者.value.trim() || null, fromUtc: 時刻(開始), toUtc: 時刻(終了), action: 操作.value === '' ? null : Number(操作.value), outcome: 結果.value === '' ? null : Number(結果.value), limit: 100 };
            if (種類.value === '0') {
                const ページ = await 文脈.管理('auditEvents', 条件);
                入れ替え(下, 一覧([{ 名: '終了', 値: 行 => 日時(行.completedAt) }, { 名: 'DB', 値: 行 => 行.database }, { 名: '利用者', 値: 行 => 行.subjectId }, { 名: '操作', 値: 行 => 操作名[行.action] ?? String(行.action) }, { 名: '結果', 値: 行 => 結果名[行.outcome] ?? String(行.outcome) }, { 名: '対象', 値: 行 => 行.methodName ? [行.typeName, 行.methodName].filter(Boolean).join('.') : 行.objectId ?? '' }, { 名: '内容', 値: 行 => 行.message ?? 行.resultCode }], ページ.items), 次(ページ));
                return;
            }
            const ページ = await 文脈.管理('auditSummaries', 条件);
            const 受付 = await 文脈.管理('auditReadBuffer');
            入れ替え(下, 要素('p', {}, `参照の記録：${受付.enabled ? '有効' : '無効'}・受付 ${数(受付.acceptedCount)}・保存 ${数(受付.savedCount)}・待ち ${数(受付.pendingKeys)}・取りこぼし ${数(受付.droppedCount)}`),
                一覧([{ 名: '期間', 値: 行 => 日時(行.key.windowStart) + ' 〜 ' + 日時(行.key.windowEnd) }, { 名: 'DB', 値: 行 => 行.key.database }, { 名: '利用者', 値: 行 => 行.key.subjectId }, { 名: '対象', 値: 行 => 行.method?.methodName ? [行.method.typeName, 行.method.methodName].filter(Boolean).join('.') : 行.key.queryId }, { 名: '回数', 値: 行 => 行.count }], ページ.items), 次(ページ));
        }, { 読み: true });
    }
    const 次 = ページ => ページ.hasMore && ボタン('続きを見る', () => 探す(ページ), '控えめ');
    await 探す(null);
}

const 場面 = ['管理画面を開けない', 'Server が起動しない', '公開が途中で止まった', 'バックアップから戻す'];
async function 手順を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    const 選択 = 要素('select', { 'aria-label': '場面', onchange: 読む }, 場面.map((文, 値) => 要素('option', { value: String(値) }, 文)));
    入れ替え(場所, 要素('div.道具', {}, 選択), 作業.場所, 下);
    async function 読む() {
        const 文書 = await 作業.実行('手順を読んでいます。', () => 文脈.管理('recoveryGuide', { scenario: Number(選択.value) }), { 読み: true });
        if (文書) {
            const 写す = 文 => ボタン('コピー', () => IDE('copy', { text: 文 }), '控えめ');
            入れ替え(下, 要素('h2', {}, 文書.title), 要素('ol', {}, 文書.steps.map(手順 => 要素('li', {}, 手順.text, 手順.command && [要素('pre', {}, 手順.command), 写す(手順.command)], 手順.folder && 要素('div', {}, ボタン('フォルダーを開く', () => IDE('openFolder', { path: 手順.folder }), '控えめ'))))),
                文書.backups.length > 0 && [要素('h2', {}, '見つかったバックアップ'), 一覧([{ 名: 'DB', 値: 行 => 行.database }, { 名: '開始', 値: 行 => 日時(行.startedAt) }, { 名: '場所', 値: 行 => 行.path }], 文書.backups)],
                要素('details', {}, 要素('summary', {}, 'AI に相談する文'), 要素('pre', {}, 文書.chatPrompt), 写す(文書.chatPrompt)), 要素('details', {}, 要素('summary', {}, 'AI に復元を頼む文'), 要素('pre', {}, 文書.agentPrompt), 写す(文書.agentPrompt)));
        }
    }
    await 読む();
}
export const 画面 = {
    状態: { 題: () => 'Server の状態と設定', 描く: 状態を描く },
    利用者: { 題: () => '利用者', 描く: 利用者を描く },
    ロール: { 題: () => 'ロールと権限', 描く: ロールを描く },
    監査: { 題: () => '監査', 描く: 監査を描く },
    手順: { 題: () => '復旧の手順', 描く: 手順を描く }
};

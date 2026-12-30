import { 要素, ボタン, 入れ替え, 作業欄, 確認, 日時 } from '../dom.js';
import { 一覧 } from '../grid.js';
import { IDE } from '../host.js';

const 状態名 = ['実行中', '成功', '失敗', '中止', '結果不明'];
const 曜日名 = ['日', '月', '火', '水', '木', '金', '土'];

async function バックアップを描く(場所, 引数, 文脈) {
    const DB = await 文脈.DB();
    const 作業 = 作業欄();
    const 下 = 要素('div');
    入れ替え(場所, 要素('div.道具', {}, ボタン('今すぐ作る', 作る), ボタン('復元の準備', () => 文脈.開く('復元'), '控えめ'), ボタン('復旧用の確認ファイルを保存', 確認ファイル, '控えめ')), 作業.場所, 下);

    async function 読む() {
        const 概要 = await 作業.実行('読み込んでいます。', 残り => 文脈.要求('backups', { id: DB.definitionId }, 残り), { 読み: true });
        if (!概要) {
            return;
        }
        const 行 = [];
        const 足す = (名, 値) => 行.push([名, 値]);
        足す('最後に保存できた時点', 日時(概要.lastCompleted?.savedAt) || 'まだありません');
        if (概要.lastCompleted) {
            足す('保存先', 要素('span', {}, 概要.lastCompleted.destination, ' ', ボタン('フォルダーを開く', () => IDE('openFolder', { path: 概要.lastCompleted.destination }), '控えめ')));
        }
        if (概要.latest) {
            足す('直近の実行', (概要.latest.skipped ? '未実行' : 状態名[概要.latest.state]) + '・' + 日時(概要.latest.scheduledAt ?? 概要.latest.startedAt) + (概要.latest.error ? '・' + 概要.latest.error : ''));
        }
        入れ替え(下, 要素('div.欄', {}, 行.map(([名, 値]) => [要素('span.薄い', {}, 名), 要素('div', {}, 値)])),
            予定の欄('定期バックアップ', 概要.scheduling, 'saveDatabaseBackupSchedule', true),
            予定の欄('定期復元試験', 概要.rehearsalScheduling, 'saveDatabaseRehearsalSchedule', 概要.rehearsalAvailable),
            概要.rehearsals.length > 0 && [要素('h2', {}, '復元試験の履歴'), 一覧([
                { 名: '予定', 値: 項目 => 日時(項目.scheduledAt) }, { 名: '状態', 値: 項目 => 項目.skipped ? '未実行' : 状態名[項目.state] }, { 名: '終了', 値: 項目 => 日時(項目.completedAt) },
                { 名: 'ファイル', 値: 項目 => 項目.filesVerified ? '確認済み' : '未確認' }, { 名: '開けたか', 値: 項目 => 項目.opened ? 'はい' : 'いいえ' }, { 名: '理由', 値: 項目 => 項目.reason ?? 項目.cleanupError ?? '' }], 概要.rehearsals)]);
    }
    function 予定の欄(題, 予定, operation, 使える) {
        if (!予定) {
            return null;
        }
        const 今 = 予定.schedule;
        const 地域 = 要素('input', { value: 今?.timeZoneId ?? Intl.DateTimeFormat().resolvedOptions().timeZone });
        const 時刻 = 要素('input', { type: 'time', value: (今?.localTime ?? '03:00').slice(0, 5) });
        const 曜日 = 曜日名.map((_, 値) => 要素('input', { type: 'checkbox', checked: 今 ? 今.weekdays.includes(値) : true }));
        const 保存 = async schedule => {
            if (await 作業.実行('予定を保存しています。', () => 文脈.管理(operation, { definitionId: DB.definitionId, expectedRevision: 予定.revision, schedule }))) {
                await 読む();
                作業.知らせる(schedule ? '予定を保存しました。' : '定期実行を止めました。', '良好');
            }
        };
        return 要素('details', { open: 今 !== null }, 要素('summary', {}, 題 + (予定.next ? '（次回 ' + 日時(予定.next) + '）' : '（予定なし）')),
            !使える && 要素('p.注意', {}, '復元試験用の仮想マシンが設定されていません。'),
            要素('div.欄', {}, 要素('label', {}, 'タイムゾーン'), 地域, 要素('label', {}, '時刻'), 時刻, 要素('span', {}, '曜日'), 要素('div.道具', {}, 曜日.map((欄, 値) => 要素('label', {}, 欄, 曜日名[値])))),
            要素('div.道具', {}, Object.assign(ボタン('予定を保存', () => 保存({ timeZoneId: 地域.value, localTime: 時刻.value + ':00', weekdays: 曜日.flatMap((欄, 値) => 欄.checked ? [値] : []) })), { disabled: !使える }),
                今 && ボタン('定期実行を止める', () => 保存(null), '控えめ')));
    }
    async function 作る() {
        const operationId = crypto.randomUUID();
        const 済み = await 作業.実行('バックアップを作っています。', 残り => 文脈.要求('createBackup', { definitionId: DB.definitionId, operationId }, { ...残り, 長い: true }), { 中止できる: true, 進み具合: () => 文脈.要求('operationProgress', { id: operationId }) });
        if (!済み) {
            return;
        }
        await 読む();
        作業.知らせる(済み.state === 1 ? 'バックアップを作りました。' : 'バックアップ：' + 状態名[済み.state] + (済み.error ? '。' + 済み.error : ''), 済み.state === 1 ? '良好' : '注意');
    }
    async function 確認ファイル() {
        const 鍵 = await 作業.実行('確認ファイルを準備しています。', () => 文脈.要求('backupRecoveryKey'));
        if (鍵) {
            const 先 = await IDE('saveBytes', { name: DB.name + '.pub', extension: 'pub', filter: '復旧用の確認ファイル', base64: 鍵 });
            if (先) {
                作業.知らせる('保存しました：' + 先 + '。バックアップとは別の、信頼できる場所で保管してください。', '良好');
            }
        }
    }
    await 読む();
}

/** 署名付きバックアップを確かめて、開発用の保存先と切り替える。 */
async function 復元を描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 下 = 要素('div');
    入れ替え(場所, 要素('p', {}, '署名を確かめてから復元します。切り替えると、' + 文脈.対象名 + 'がバックアップの時点の内容になります。今の行は前の世代として残します。'),
        要素('div.道具', {}, ボタン('バックアップを選ぶ', 準備)), 作業.場所, 要素('h2', {}, '切り替え待ち'), 下);
    async function 読む() {
        const 待ち = await 作業.実行('読み込んでいます。', () => 文脈.要求('pendingRestores'), { 読み: true });
        入れ替え(下, 一覧([{ 名: 'DB', 値: 行 => 行.database }, { 名: '保存した時点', 値: 行 => 日時(行.savedAt) }, { 名: '操作', 値: 行 => 要素('div.道具', {}, ボタン('切り替える', () => 切り替える(行), '控えめ'), ボタン('中身を見る', () => 見る(行), '控えめ')) }], 待ち ?? []));
    }
    async function 準備() {
        const backup = await IDE('selectFolder', { title: '署名付きバックアップのフォルダー' });
        const trustedKey = backup && await IDE('selectFile', { title: '信頼できる復旧用の確認ファイル' });
        if (trustedKey && await 作業.実行('署名を確かめて、復元の準備をしています。', 残り => 文脈.要求('prepareRestore', { backup, trustedKey }, { ...残り, 長い: true }), { 中止できる: true })) {
            await 読む();
        }
    }
    async function 切り替える(行) {
        if (await 確認(文脈.対象名 + 'を切り替えますか？', 要素('p', {}, `${行.database} を ${日時(行.savedAt)} の状態に切り替えます。先に${文脈.対象名}の Server を止めてください。その後に書いた行は、前の世代に残ります。`), [{ 文: '切り替える', 値: true, 組: '危険' }], 文脈.対象)) {
            const 済み = await 作業.実行('切り替えています。', 残り => 文脈.要求('switchRestore', { id: 行.id, confirmed: true }, { ...残り, 長い: true }));
            if (済み) {
                await 読む();
                文脈.更新();
                作業.知らせる('切り替えました：' + 済み.folder, '良好');
            }
        }
    }
    async function 見る(行) {
        const 済み = await 作業.実行('確認用に保存しています。', 残り => 文脈.要求('reviewRestore', { id: 行.id }, { ...残り, 長い: true }));
        if (済み) {
            await IDE('openFolder', { path: 済み.folder });
        }
    }
    await 読む();
}
export const 画面 = {
    バックアップ: { 題: () => 'バックアップ', 描く: バックアップを描く },
    復元: { 題: () => 'バックアップから復元', 描く: 復元を描く }
};

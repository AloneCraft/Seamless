import { 要素, ボタン, 入れ替え, 作業欄 } from '../dom.js';
import { IDE } from '../host.js';
import { 次の一手 } from '../menu.js';

async function 描く(場所, 引数, 文脈) {
    const 作業 = 作業欄();
    const 中 = 要素('div');
    入れ替え(場所, 作業.場所, 中);

    async function 更新() {
        const 状態 = await 作業.実行('状態を確認しています。', () => 文脈.要求('applicationStatus'));
        if (!状態) {
            return;
        }
        const { production: 運用 } = 状態;
        const 手 = 次の一手(状態);
        const 内容 = {
            取り込みか記述: ['このソリューションには、まだ表がありません。', 'SQL Server にある DB を取り込むか、Schema.cs に表を書きます。',
                ボタン('SQL Server から取り込む', () => 文脈.開く('取り込み')), ボタン('Schema.cs を開いて表を書く', () => IDE('openSource', { project: 'Schema', file: 'Schema.cs' }), '控えめ')],
            起動: ['開発用を起動して、試します。', 'F5 でも起動できます。開発用は、この PC で試すための DB です。',
                ボタン('開発用を起動する (F5)', () => IDE('startDevelopment'))],
            試す: ['開発用が動いています。', '左の「表」で行を足すか、クエリを実行して試します。試し終えたら運用へ公開します。',
                ボタン('クエリを試す', () => 文脈.開く('クエリ', {}, 'development')), ボタン('運用へ公開する', () => 文脈.開く('公開'), '控えめ')]
        }[手];
        入れ替え(中, 要素('h2', {}, '次にすること'), 要素('p', {}, 要素('strong', {}, 内容[0])), 要素('p.薄い', {}, 内容[1]),
            要素('div.道具', {}, 内容.slice(2)),
            要素('h2', {}, '運用用'), 要素('p', {}, !運用 ? 'まだ公開していません。' : `版 ${運用.generation}・${運用.running ? '稼働中' : '停止中'}`));
    }
    await 更新();
    return { 受け取る: 更新 };
}
export const 画面 = { ホーム: { 題: () => 'ホーム', 共通: true, 一つだけ: true, 描く } };

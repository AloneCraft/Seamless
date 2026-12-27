// 相手の DB への接続の文と、DB から決めるソリューション名。画面と VS Code の拡張の両方がここを読む。
const 包む = 値 => '"' + 値.replaceAll('"', '""') + '"';

// 暗号化は、安全な順に並べる。初めの値が、画面の初期値になる。
const 証明書まで = ['verify', '暗号化し、証明書を確かめる'];
const 証明書なし = ['trust', '暗号化し、証明書は確かめない'];
const 暗号化なし = ['none', '暗号化しない（同じ PC の中など）'];
// 「名前」「名前:番号」「[IPv6]:番号」を、住所と番号に分ける。
const 分ける = server => {
    const [, 住所, 名, 番号] = /^(?:\[(.+)\]|([^:]+))(?::(\d+))?$/.exec(server) ?? [, server];
    return [住所 ?? 名, 番号];
};
/** 製品ごとの、接続の入力と文の作り方。鍵は、Server が返す製品の id。 */
// 実物で取り込みと書き出しを確かめていない製品は、画面の一覧に出さない。確かめたら、ここから外す。
export const 画面に出さない製品 = ['Oracle'];
export const 接続の形 = {
    SqlServer: {
        Windows認証: true, 暗号化: [証明書まで, 証明書なし],
        文: ({ server, windows, user, encryption }) => ['Data Source=' + 包む(server), 'Encrypt=True', 'TrustServerCertificate=' + (encryption === 'trust' ? 'True' : 'False'),
            windows ? 'Integrated Security=True' : 'User ID=' + 包む(user)]
    },
    PostgreSql: {
        Windows認証: false, 暗号化: [証明書まで, 証明書なし, 暗号化なし],
        文({ server, user, encryption }) {
            const [名, 番号] = 分ける(server);
            return ['Host=' + 包む(名), ...(番号 ? ['Port=' + 番号] : []), 'Username=' + 包む(user), 'SSL Mode=' + { verify: 'VerifyFull', trust: 'Require', none: 'Disable' }[encryption]];
        }
    },
    MySql: {
        Windows認証: false, 暗号化: [証明書まで, 証明書なし, 暗号化なし],
        文({ server, user, encryption }) {
            const [名, 番号] = 分ける(server);
            return ['Server=' + 包む(名), ...(番号 ? ['Port=' + 番号] : []), 'User ID=' + 包む(user), 'SSL Mode=' + { verify: 'VerifyFull', trust: 'Required', none: 'None' }[encryption]];
        }
    },
    // Oracle は、サーバーの中のサービスへつなぐ。画面に出る DB の名前は、表を持つ利用者の名前である。証明書を使う通信には、サーバー側の準備が要る。
    Oracle: {
        Windows認証: false, サービス: true, 暗号化: [証明書なし, 暗号化なし],
        説明: {
            取り込み: 'Oracle では、DB の代わりに、表を持つ利用者を1つ選びます。',
            書き出し: 'Oracle では、スキーマごとに「DB の名前_スキーマの名前」という利用者を作り、その中に表を置きます。パスワードは付けません。書き出した後に、管理者が決めてください。'
        },
        文: ({ server, service, user, encryption }) => ['Data Source=' + 包む(service ? server + '/' + service : server), 'User Id=' + 包む(user), ...(encryption === 'none' ? ['Encrypt=False'] : [])]
    }
};
/** パスワードは接続の文に入れず、別の項目で渡す。 */
export function 接続の要求({ provider, server, service = '', windows, user = '', password = '', encryption }) {
    const 形 = 接続の形[provider];
    const OSで = 形.Windows認証 && windows;
    return { provider, connectionString: 形.文({ server: server.trim(), service: service.trim(), windows: OSで, user: user.trim(), encryption }).join(';'), ...(!OSで && password ? { password } : {}) };
}
/** 元の DB と同じ名前。プロジェクト名に使えない文字だけを _ に変える。テンプレートが作る名前と同じになるようにする。 */
export function ソリューション名(DB名) {
    return DB名.replace(/[^\p{L}\p{N}_.]/gu, '_').split('.').map(部分 => /^[\p{L}_]/u.test(部分) ? 部分 : '_' + 部分).join('.');
}

// SQL Server への接続の文と、DB から決めるソリューション名。画面と VS Code の拡張の両方がここを読む。
const 包む = 値 => '"' + 値.replaceAll('"', '""') + '"';

/** パスワードは接続の文に入れず、別の項目で渡す。 */
export function 接続の要求({ server, windows, user = '', password = '', trust }) {
    const 部分 = ['Data Source=' + 包む(server.trim()), 'Encrypt=True', 'TrustServerCertificate=' + (trust ? 'True' : 'False'),
        windows ? 'Integrated Security=True' : 'User ID=' + 包む(user.trim())];
    return { provider: 'SqlServer', connectionString: 部分.join(';'), ...(!windows && password ? { password } : {}) };
}
/** 元の DB と同じ名前。プロジェクト名に使えない文字だけを _ に変える。テンプレートが作る名前と同じになるようにする。 */
export function ソリューション名(DB名) {
    return DB名.replace(/[^\p{L}\p{N}_.]/gu, '_').split('.').map(部分 => /^[\p{L}_]/u.test(部分) ? 部分 : '_' + 部分).join('.');
}

// 画面と IDE の間の受け渡し。VS Code と Visual Studio の違いは、このファイルの中だけで吸収する。
/** VS Code では左端の一覧がメニューになるので、画面の中のメニューを出さない。 */
export const VSCodeである = typeof acquireVsCodeApi === 'function';
/** VS Code の左端に出す、一覧だけの形。画面は右側の大きな画面に開く。 */
export const 一覧だけ = VSCodeである && document.body.classList.contains('一覧だけ');
const 送る = VSCodeである
    ? (口 => 内容 => 口.postMessage(内容))(acquireVsCodeApi())
    : 内容 => globalThis.chrome.webview.postMessage(内容);
const 受け口 = globalThis.chrome?.webview ?? globalThis;
const 待ち = new Map();
const 通知先 = new Map();
let 番号 = 0;

受け口.addEventListener('message', 出来事 => {
    const 知らせ = 出来事.data;
    if (!知らせ || typeof 知らせ !== 'object') {
        return;
    }
    const 相手 = 待ち.get(知らせ.id);
    if (知らせ.type === 'progress') {
        相手?.進捗?.(知らせ.text);
    } else if (知らせ.type === 'response' && 相手) {
        待ち.delete(知らせ.id);
        if (知らせ.ok) {
            相手.成功(知らせ.result);
        } else {
            相手.失敗(Object.assign(new Error(知らせ.message || '処理に失敗しました。'), { code: 知らせ.code }));
        }
    } else {
        通知先.get(知らせ.type)?.(知らせ);
    }
});

function 頼む(内容, { 進捗, 中止 } = {}) {
    const id = ++番号;
    return new Promise((成功, 失敗) => {
        待ち.set(id, { 成功, 失敗, 進捗 });
        送る({ ...内容, id });
        中止?.addEventListener('abort', () => 送る({ type: 'cancel', id }), { once: true });
    });
}

/** .NET の橋渡しへの要求。長い: true は、ほかの操作を待たせないよう別の接続で動かす。 */
export const 要求 = (method, params, target, { 長い = false, ...残り } = {}) =>
    頼む({ type: 'request', method, params, target, long: 長い }, 残り);
/** 管理の接続口の操作をそのまま呼ぶ。 */
export const 管理 = (operation, payload = {}, target, 残り) => 要求('call', { operation, payload }, target, 残り);
/** IDE の機能(コピー、ファイルの選択など)を使う。 */
export const IDE = (action, params) => 頼む({ type: 'host', action, params });
export const 知らせを受ける = (種類, 処理) => 通知先.set(種類, 処理);
export const 準備完了 = () => 送る({ type: 'ready' });

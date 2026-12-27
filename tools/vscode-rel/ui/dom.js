/** 要素を作る。文字は必ず文字として入れ、HTML としては解釈しない。 */
export function 要素(名前, 属性 = {}, ...中身) {
    const [種類, ...組] = 名前.split('.');
    const 結果 = document.createElement(種類);
    結果.classList.add(...組);
    for (const [項目, 値] of Object.entries(属性 ?? {})) {
        if (値 === undefined || 値 === null) {
            continue;
        }
        if (項目.startsWith('on')) {
            結果.addEventListener(項目.slice(2), 値);
        } else if (項目 in 結果 && 項目 !== 'list') {
            結果[項目] = 値;
        } else {
            結果.setAttribute(項目, 値);
        }
    }
    結果.append(...中身.flat(Infinity).filter(子 => 子 !== undefined && 子 !== null && 子 !== false));
    return 結果;
}
export function 図形(名前, 属性 = {}, ...中身) {
    const 結果 = document.createElementNS('http://www.w3.org/2000/svg', 名前);
    for (const [項目, 値] of Object.entries(属性)) {
        if (項目.startsWith('on')) {
            結果.addEventListener(項目.slice(2), 値);
        } else {
            結果.setAttribute(項目, 値);
        }
    }
    結果.append(...中身.flat(Infinity).filter(子 => 子 !== undefined && 子 !== null && 子 !== false));
    return 結果;
}
export const ボタン = (文, 処理, 組 = '') => 要素('button' + (組 ? '.' + 組 : ''), { type: 'button', onclick: 処理 }, 文);
export const 入れ替え = (親, ...子) => 親.replaceChildren(...子.flat(Infinity).filter(項目 => 項目 !== undefined && 項目 !== null && 項目 !== false));
export const 日時 = 値 => 値 ? new Date(値).toLocaleString('ja-JP') : '';
export const 数 = 値 => typeof 値 === 'number' ? 値.toLocaleString('ja-JP') : String(値 ?? '');
export function 大きさ(値) {
    if (値 === null || 値 === undefined) {
        return '';
    }
    const 単位 = ['B', 'KB', 'MB', 'GB', 'TB'];
    let 段 = 0;
    while (値 >= 1024 && 段 < 単位.length - 1) {
        値 /= 1024;
        段++;
    }
    return 値.toLocaleString('ja-JP', { maximumFractionDigits: 1 }) + ' ' + 単位[段];
}
/** 選ばせて、選んだボタンの値を返す。閉じたときは undefined。 */
export function 確認(題, 本文, 選択肢, 対象 = '') {
    return new Promise(返す => {
        let 答え;
        const 窓 = 要素('dialog' + (対象 ? '.' + 対象 : ''), { onclose: () => { 窓.remove(); 返す(答え); } },
            要素('h1', {}, 題), 本文,
            要素('div.道具', {}, ボタン('やめる', () => 窓.close(), '控えめ'),
                選択肢.map(({ 文, 値, 組 }) => ボタン(文, () => { 答え = 値; 窓.close(); }, 組))));
        document.body.append(窓);
        窓.showModal();
        窓.querySelector('button').focus();
    });
}
/** 処理中の表示と、中止ボタン、失敗の表示をまとめる。 */
export function 作業欄() {
    const 場所 = 要素('div', { role: 'status' });
    let 実行数 = 0;
    async function 実行(文, 処理, { 中止できる = false, 失敗 } = {}) {
        実行数++;
        const 中止 = new AbortController();
        const 進み = 要素('span', {}, 文);
        const 時計 = 要素('span.薄い');
        const 開始 = Date.now();
        const 刻み = setInterval(() => { 時計.textContent = Math.floor((Date.now() - 開始) / 1000) + ' 秒'; }, 1000);
        const 止める = 中止できる && ボタン('中止', () => { 止める.disabled = true; 進み.textContent = '中止しています。後片付けが終わるまでお待ちください。'; 中止.abort(); }, '控えめ');
        入れ替え(場所, 要素('div.道具', {}, 要素('progress'), 進み, 時計, 止める));
        try {
            const 結果 = await 処理({ 進捗: 文章 => { if (!中止.signal.aborted) { 進み.textContent = 文章; } }, 中止: 中止.signal });
            入れ替え(場所);
            return 結果;
        } catch (誤り) {
            入れ替え(場所, 誤り.code === 'Cancelled' ? 要素('p', {}, '中止しました。') : 要素('p.誤り' + (誤り.code === 'Stopped' ? '.停止' : ''), { role: 'alert' }, 誤り.message));
            失敗?.(誤り);
            return undefined;
        } finally {
            clearInterval(刻み);
            実行数--;
        }
    }
    return { 場所, 実行, get 実行中() { return 実行数 > 0; }, 消す: () => 入れ替え(場所), 知らせる: (文, 組 = '') => 入れ替え(場所, 要素('p' + (組 ? '.' + 組 : ''), {}, 文)) };
}

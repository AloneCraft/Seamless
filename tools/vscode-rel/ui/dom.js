import { アイコン, 文のアイコン } from './icons.js';
import { 残り秒 } from './layout.js';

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
/** 操作のボタン。文に合うアイコンを付ける。よく使う操作はアイコンだけにし、文は吹き出しに出す。 */
export const ボタン = (文, 処理, 組 = '') => 文を変える(要素('button' + (組 ? '.' + 組 : ''), { type: 'button', onclick: 処理 }), 文);
export function 文を変える(釦, 文) {
    const { 名, だけ } = 文のアイコン(文);
    釦.classList.toggle('絵だけ', だけ);
    if (だけ) {
        釦.title = 文;
        釦.setAttribute('aria-label', 文);
    }
    釦.replaceChildren(...名 ? [アイコン(名)] : [], ...だけ ? [] : [文]);
    return 釦;
}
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
            要素('div.道具', {}, ボタン(選択肢.length > 0 ? 'やめる' : '閉じる', () => 窓.close(), '控えめ'),
                選択肢.map(({ 文, 値, 組 }) => ボタン(文, () => { 答え = 値; 窓.close(); }, 組))));
        document.body.append(窓);
        窓.showModal();
        窓.querySelector('button').focus();
    });
}
/** ビルドの誤りの行を分ける。ソースの場所があれば、開くための指定を付ける。 */
export function 誤りの行(文) {
    return 文.split(/\r?\n/).map(行 => {
        const 見つけた = /^.*?[\\/][^\\/]+\.(Schema|Migration)[\\/]([^:*?"<>|]+?)\((\d+),(\d+)\):\s*(.*)$/.exec(行);
        if (!見つけた) {
            return { 文: 行 };
        }
        const [, project, file, line, column, 内容] = 見つけた;
        return { 文: `${file}(${line},${column}): ${内容}`, 場所: { project, file: file.replaceAll('\\', '/'), line: Number(line), column: Number(column) } };
    });
}
/** 指した所に、操作の一覧を出す。項目は { 文, 鍵, 処理 } で、偽の項目は飛ばす。 */
export function 右クリック(出来事, 項目々) {
    閉じる操作の一覧?.();
    const 戻る先 = 出来事.currentTarget;
    const 閉じる = 戻す => {
        閉じる操作の一覧 = null;
        removeEventListener('pointerdown', 外を押した, true);
        一覧.remove();
        if (戻す) 戻る先.focus?.();
    };
    const 釦々 = 項目々.filter(Boolean).map(({ 文, 鍵, 処理 }) => 要素('button', { type: 'button', role: 'menuitem', onclick: 事象 => { 事象.stopPropagation(); 閉じる(true); 処理(); } }, 要素('span', {}, 文), 鍵 && 要素('span.薄い', {}, 鍵)));
    const 一覧 = 要素('div.操作の一覧', {
        role: 'menu',
        onkeydown: 事象 => {
            事象.stopPropagation();
            const 今 = 釦々.indexOf(事象.target);
            if (事象.key === 'Escape') 閉じる(true);
            else if (事象.key === 'ArrowDown' || 事象.key === 'ArrowUp') 釦々[(今 + (事象.key === 'ArrowDown' ? 1 : -1) + 釦々.length) % 釦々.length].focus();
            else return;
            事象.preventDefault();
        }
    }, 釦々);
    const 外を押した = 事象 => { if (!一覧.contains(事象.target)) 閉じる(false); };
    addEventListener('pointerdown', 外を押した, true);
    閉じる操作の一覧 = () => 閉じる(false);
    document.body.append(一覧);
    一覧.style.left = Math.max(0, Math.min(出来事.clientX, innerWidth - 一覧.offsetWidth)) + 'px';
    一覧.style.top = Math.max(0, Math.min(出来事.clientY, innerHeight - 一覧.offsetHeight)) + 'px';
    釦々[0]?.focus();
}
let 閉じる操作の一覧 = null;
// ソースを開く方法は IDE によって違うので、画面の入口(app.js)が渡す。
let ソースを開く;
export const ソースの開き方 = 処理 => { ソースを開く = 処理; };
const 誤りの中身 = 文 => 誤りの行(文).map(({ 文, 場所 }, 位置) => [位置 > 0 && '\n', 場所 && ソースを開く ? 要素('button.リンク', { type: 'button', title: 'ソースを開く', onclick: () => ソースを開く(場所) }, 文) : 文]);
// エラーの窓を出す方法も、画面の入口が渡す。渡されていないときは、画面の中に出す。
let 窓を出す;
export const エラーの出し方 = 処理 => { 窓を出す = 処理; };
let 窓の順番 = Promise.resolve();
/** エラーを、IDE の独立した窓で出す。操作々は { 文, 処理 } の組で、窓のボタンになる。閉じるまで待つ。出せなかったら false を返す。 */
export function エラー(文, 操作々 = []) {
    const 場所 = ソースを開く && 誤りの行(文).find(行 => 行.場所)?.場所;
    const 釦々 = [...操作々, ...場所 ? [{ 文: 'ソースを開く', 処理: () => ソースを開く(場所) }] : []];
    const 出す = async () => {
        if (!窓を出す) {
            return false;
        }
        let 選んだ;
        try {
            選んだ = await 窓を出す(文, 釦々.map(({ 文 }) => 文));
        } catch {
            return false;
        }
        await 釦々[選んだ]?.処理();
        return true;
    };
    const 結果 = 窓の順番.then(出す);
    窓の順番 = 結果.catch(() => { });
    return 結果;
}
/** Server が記録した工程の、今の位置・割合・残り時間。 */
export function 工程を示す(記録) {
    const { steps } = 記録;
    const 今 = steps.findLast(工程 => 工程.startedAt && !工程.finishedAt);
    if (!今) {
        return null;
    }
    const 量 = 値 => 今.unitName === 'bytes' ? 大きさ(値) : 数(値);
    const 分かる = 今.totalUnits > 0;
    const 残り = 残り秒(記録);
    return [要素('span', {}, `${steps.filter(工程 => 工程.finishedAt).length + 1}/${steps.length} ${今.name}`),
        分かる && 要素('progress', { max: 今.totalUnits, value: Math.min(今.doneUnits, 今.totalUnits), 'aria-label': 今.name }),
        分かる ? 要素('span.薄い', {}, `${量(今.doneUnits)} / ${量(今.totalUnits)}`) : 今.doneUnits > 0 && 要素('span.薄い', {}, 量(今.doneUnits)),
        残り !== null && 要素('span.薄い', {}, `残り約 ${数(Math.ceil(残り))} 秒`)];
}
/**
 * 処理中の表示と、中止ボタン、失敗の表示をまとめる。知らせは画面の隅に重ね、本文の位置を動かさない。
 * 操作の失敗は IDE の窓で出す。読み: 画面の中身を読む処理。まだ何も出していないときの失敗だけは、本文の代わりに画面の中へ出す。
 * 失敗: 失敗したときに呼ぶ処理。{ 補足, 操作々 } を返すと、窓に足す。
 */
export function 作業欄() {
    const 場所 = 要素('div', { role: 'status' });
    let 実行数 = 0;
    let 読めた = false;
    async function 実行(文, 処理, { 中止できる = false, 読み = false, 失敗, 進み具合 } = {}) {
        実行数++;
        const 中止 = new AbortController();
        const 進み = 要素('span', {}, 文);
        const 時計 = 要素('span.薄い');
        const 選べる物 = 要素('span');
        const 開始 = Date.now();
        const 工程の欄 = 要素('span');
        let 読んでいる = false;
        let 終わった = false;
        const 刻み = setInterval(async () => {
            時計.textContent = Math.floor((Date.now() - 開始) / 1000) + ' 秒';
            if (!進み具合 || 読んでいる) {
                return;
            }
            読んでいる = true;
            // 進み具合が読めなくても、処理は続くので、経過の秒だけを出す。
            const 今 = await 進み具合().catch(() => null);
            読んでいる = false;
            if (!終わった && 今) {
                入れ替え(工程の欄, 工程を示す(今));
            }
        }, 1000);
        const 止める = 中止できる && ボタン('中止', () => { 止める.disabled = true; 入れ替え(進み, '中止しています。後片付けが終わるまでお待ちください。'); 入れ替え(選べる物); 中止.abort(); }, '控えめ');
        入れ替え(場所, 要素('div.道具.浮く', {}, 要素('progress'), 進み, 時計, 工程の欄, 選べる物, 止める));
        let 誤り;
        try {
            const 結果 = await 処理({ 進捗: (文章, ...釦々) => { if (!中止.signal.aborted) { 入れ替え(進み, 文章); 入れ替え(選べる物, 釦々); } }, 中止: 中止.signal });
            入れ替え(場所);
            読めた ||= 読み;
            return 結果;
        } catch (受けた) {
            誤り = 受けた;
        } finally {
            終わった = true;
            clearInterval(刻み);
            実行数--;
        }
        await 失敗を出す(誤り, 読み, 失敗);
        return undefined;
    }
    async function 失敗を出す(誤り, 読み, 失敗) {
        const { 補足, 操作々 = [] } = 失敗?.(誤り) ?? {};
        if (誤り.code === 'Cancelled') {
            知らせる('中止しました。', '良好');
            return;
        }
        const 文 = [誤り.message, 補足].filter(Boolean).join('\n');
        const 中に出す = () => 入れ替え(場所, 要素('p.誤り' + (誤り.code === 'Stopped' ? '.停止' : ''), { role: 'alert' }, 誤りの中身(文)), 操作々.map(({ 文, 処理 }) => ボタン(文, 処理)));
        if (読み) {
            読めた ? 重ねる(文, '誤り' + (誤り.code === 'Stopped' ? '.停止' : ''), 操作々) : 中に出す();
            return;
        }
        // ソースの誤りが何件もあるときは、窓を閉じた後も、1件ずつ開いて直せるように並べておく。
        誤りの行(文).filter(行 => 行.場所).length > 1 ? 中に出す() : 入れ替え(場所);
        if (!await エラー(文, 操作々)) {
            中に出す();
        }
    }
    /** 閉じるまで隅に出しておく知らせ。 */
    function 重ねる(文, 組, 操作々) {
        const 知らせ = 要素('div.道具.浮く' + (組.endsWith('.停止') ? '.停止' : ''), { role: 組.startsWith('誤り') ? 'alert' : 'status' }, 要素('span.' + 組.split('.')[0], {}, 文),
            操作々.map(({ 文, 処理 }) => ボタン(文, () => { 知らせ.remove(); return 処理(); }, '控えめ')), ボタン('閉じる', () => 知らせ.remove(), '控えめ'));
        入れ替え(場所, 知らせ);
    }
    /** 組: 良好(少しで消える)・注意(閉じるまで隅に出す)・誤り(IDE の窓で出し、閉じるまで待つ)。 */
    async function 知らせる(文, 組 = '注意', 操作々 = []) {
        if (組 === '誤り') {
            await エラー(文, 操作々) || 重ねる(文, 組, 操作々);
        } else if (組 === '注意') {
            重ねる(文, 組, 操作々);
        } else {
            const 知らせ = 要素('p.浮く.' + 組, {}, 文);
            入れ替え(場所, 知らせ);
            setTimeout(() => 知らせ.remove(), 6000).unref?.();
        }
    }
    return { 場所, 実行, get 実行中() { return 実行数 > 0; }, 消す: () => 入れ替え(場所), 知らせる };
}
export function 文字倍率(枠, 対象 = 枠) {
    let 元;
    let 段 = 0;
    枠.setAttribute('data-zoom', '');
    枠.addEventListener('zoomreset', () => {
        段 = 0;
        対象.style.fontSize = '';
    });
    枠.addEventListener('wheel', 事象 => {
        if (!事象.ctrlKey || 事象.defaultPrevented || !事象.deltaY) return;
        事象.preventDefault();
        元 ??= parseFloat(getComputedStyle(対象).fontSize);
        段 = Math.max(-6, Math.min(14, 段 - Math.sign(事象.deltaY)));
        対象.style.fontSize = 段 === 0 ? '' : 元 * 1.1 ** 段 + 'px';
    }, { passive: false });
}

import { 要素, 図形, ボタン } from './dom.js';
import { 層に配置, 太さ } from './layout.js';

/** 長い文の後ろを「…」にする。長さ は半角の数で、全角は2つと数える。 */
export function 短く(文, 長さ) {
    const 字々 = [...文];
    const 幅 = 字 => 字.codePointAt(0) > 0xff ? 2 : 1;
    if (字々.reduce((計, 字) => 計 + 幅(字), 0) <= 長さ) {
        return 文;
    }
    let 残り = 長さ - 2;
    const 終わり = 字々.findIndex(字 => (残り -= 幅(字)) < 0);
    return 字々.slice(0, 終わり).join('') + '…';
}
// 節の大きさ。文字は 13px と 12px の2行で、行の間は 2px。
const [節の幅, 節の高さ] = [190, 40];
/**
 * 拡大・縮小、全体の表示、背景を引く移動ができる枠。変える(幅, 高さ, 倍率) で、中身の大きさを合わせる。
 * Ctrl＋ホイールは、ポインターの下を動かさずに拡大する。
 */
export function 動く枠(中身, 変える) {
    let 倍率 = 1;
    let [幅, 高さ] = [1, 1];
    let 引いた = false;
    const 倍 = 要素('button.控えめ', { type: 'button', title: '100% に戻す', onclick: () => 合わせる(1) }, '100%');
    const 目盛 = 要素('input', { type: 'range', min: 2, max: 400, value: 100, 'aria-label': '倍率（%）', oninput: () => 合わせる(目盛.valueAsNumber / 100) });
    const 倍率を示す = () => {
        目盛.value = Math.round(倍率 * 100);
        倍.textContent = 目盛.value + '%';
    };
    const 枠 = 要素('div.図枠', { tabIndex: 0 }, 中身);
    const 合わせる = (値, 横 = 枠.clientWidth / 2, 縦 = 枠.clientHeight / 2) => {
        const [左, 上] = [(枠.scrollLeft + 横) / 倍率, (枠.scrollTop + 縦) / 倍率];
        倍率 = Math.min(4, Math.max(0.02, 値));
        変える(幅 * 倍率, 高さ * 倍率, 倍率);
        枠.scrollLeft = 左 * 倍率 - 横;
        枠.scrollTop = 上 * 倍率 - 縦;
        倍率を示す();
        操作.知らせる?.();
    };
    枠.setAttribute('data-zoom', '');
    枠.addEventListener('zoomreset', () => 合わせる(1));
    // 枠は中身に合わせて縮むので、今の高さではなく、枠が取れる高さに合わせる。収まればスクロールバーは消えるので、その幅は引かない。
    const 全体 = () => 合わせる(Math.min((枠.offsetWidth - 6) / 幅, ((parseFloat(getComputedStyle(枠).maxHeight) || 枠.clientHeight) - 4) / 高さ, 1));
    枠.addEventListener('wheel', 出来事 => {
        if (出来事.ctrlKey) {
            出来事.preventDefault();
            const 縁 = 枠.getBoundingClientRect();
            合わせる(倍率 * (出来事.deltaY < 0 ? 1.15 : 1 / 1.15), 出来事.clientX - 縁.left - 枠.clientLeft, 出来事.clientY - 縁.top - 枠.clientTop);
        }
    }, { passive: false });
    枠.addEventListener('keydown', 出来事 => {
        const 押した = 出来事.target === 枠 && !出来事.ctrlKey && !出来事.altKey && !出来事.metaKey && { '+': () => 合わせる(倍率 * 1.25), '-': () => 合わせる(倍率 / 1.25), 0: 全体 }[出来事.key];
        if (押した) {
            出来事.preventDefault();
            押した();
        }
    });
    枠.addEventListener('pointerdown', 出来事 => {
        const 縁 = 枠.getBoundingClientRect();
        // 押せる物の上と、枠のスクロールバーの上では始めない。指での操作は、枠のスクロールに任せる。
        if (出来事.button !== 0 || 出来事.pointerType === 'touch' || 出来事.defaultPrevented || 出来事.target.closest('[tabindex],button') !== 枠
            || 出来事.clientX - 縁.left - 枠.clientLeft >= 枠.clientWidth || 出来事.clientY - 縁.top - 枠.clientTop >= 枠.clientHeight) {
            return;
        }
        const 始 = [枠.scrollLeft + 出来事.clientX, 枠.scrollTop + 出来事.clientY];
        const 止める = new AbortController();
        引いた = false;
        枠.setPointerCapture(出来事.pointerId);
        枠.classList.add('引く');
        枠.addEventListener('pointermove', 別 => { 引いた = true; 枠.scrollLeft = 始[0] - 別.clientX; 枠.scrollTop = 始[1] - 別.clientY; }, { signal: 止める.signal });
        ['pointerup', 'pointercancel'].forEach(名 => 枠.addEventListener(名, () => { 止める.abort(); 枠.classList.remove('引く'); }, { signal: 止める.signal }));
    });
    // 引いて動かした後の click は、背景を押したことにしない。
    枠.addEventListener('click', 出来事 => { if (引いた) { 引いた = false; 出来事.stopPropagation(); } }, { capture: true });
    const 最大化 = 要素('button.控えめ', { type: 'button', 'aria-pressed': 'false', onclick: () => 切り替える(!表示.classList.contains('最大化')) }, '最大化');
    const 表示 = 要素('div.図表示', {}, 枠, 要素('div.浮動倍率', {}, 最大化, ボタン('全体', 全体, '控えめ'), ボタン('拡大', () => 合わせる(倍率 * 1.25), '控えめ'), 目盛, ボタン('縮小', () => 合わせる(倍率 / 1.25), '控えめ'), 倍));
    function 切り替える(大) {
        表示.classList.toggle('最大化', 大);
        最大化.setAttribute('aria-pressed', String(大));
        最大化.textContent = 大 ? '元に戻す' : '最大化';
        枠.focus();
    }
    表示.addEventListener('keydown', 事象 => {
        if (事象.key === 'Escape' && 表示.classList.contains('最大化') && !事象.defaultPrevented) {
            事象.preventDefault();
            切り替える(false);
        }
    });
    const 操作 = {
        枠, 表示,
        全体,
        get 倍率() { return 倍率; },
        /** ほかの枠と同じ倍率と位置にする。 */
        そろえる: 元 => {
            倍率 = 元.倍率;
            変える(幅 * 倍率, 高さ * 倍率, 倍率);
            倍率を示す();
            枠.scrollLeft = 元.枠.scrollLeft;
            枠.scrollTop = 元.枠.scrollTop;
        },
        /** 中身の元の大きさ(100% のとき)を決める。 */
        測る: (新しい幅, 新しい高さ) => {
            [幅, 高さ] = [新しい幅, 新しい高さ];
            変える(幅 * 倍率, 高さ * 倍率, 倍率);
            倍率を示す();
        },
        /** 中身の四角が見えていなければ、中央まで動かす。 */
        見せる: ({ x, y, 幅: 横, 高さ: 縦 }) => {
            if (x * 倍率 < 枠.scrollLeft || (x + 横) * 倍率 > 枠.scrollLeft + 枠.clientWidth) {
                枠.scrollLeft = (x + 横 / 2) * 倍率 - 枠.clientWidth / 2;
            }
            if (y * 倍率 < 枠.scrollTop || (y + 縦) * 倍率 > 枠.scrollTop + 枠.clientHeight) {
                枠.scrollTop = (y + 縦 / 2) * 倍率 - 枠.clientHeight / 2;
            }
        }
    };
    return 操作;
}
/** 並べた2つの枠を、同じ倍率と位置で動かす。隠れている枠は、見えたときに合わせる。 */
export function 連動(一, 二) {
    for (const [元, 先] of [[一, 二], [二, 一]]) {
        元.知らせる = () => 先.枠.clientWidth > 0 && 先.そろえる(元);
        元.枠.addEventListener('scroll', () => 先.枠.clientWidth > 0 && (先.枠.scrollLeft !== 元.枠.scrollLeft || 先.枠.scrollTop !== 元.枠.scrollTop) && 先.そろえる(元));
    }
}
function 図の枠(絵, 幅, 高さ) {
    const 枠 = 動く枠(絵, (横, 縦) => { 絵.setAttribute('width', 横); 絵.setAttribute('height', 縦); });
    枠.測る(幅, 高さ);
    return 枠.表示;
}
/**
 * 節と線の図。節々は { id, 題, 副, 色 }、辺々は { from, to, 文 }。
 * 返り値の 副を変える と 光らせる は、再生中の表示に使う。
 */
export function 図(節々, 辺々, { 選ぶ, 名 = '図' } = {}) {
    const 大きさ = 節々.map(節 => ({ id: 節.id, 幅: 節の幅, 高さ: 節の高さ }));
    const { 置き場, 線, 幅, 高さ } = 層に配置(大きさ, 辺々);
    const 余白 = 10;
    const 箱 = new Map();
    const 線の絵 = new Map();
    const 矢印 = 'やじり' + Math.random().toString(36).slice(2);
    const 線の説明 = new Map();
    const 絵 = 図形('svg', { viewBox: `${-余白} ${-余白} ${幅 + 余白 * 2} ${高さ + 余白 * 2}`, role: 'group', 'aria-label': 名 },
        図形('defs', {}, 図形('marker', { id: 矢印, viewBox: '0 0 8 8', refX: 8, refY: 4, markerWidth: 8, markerHeight: 8, markerUnits: 'userSpaceOnUse', orient: 'auto' }, 図形('path', { d: 'M0 0L8 4L0 8z', class: 'やじり' }))));
    // 同じ2つの節を結ぶ線は、重ならないように縦へずらす。
    const 組々 = new Map();
    線.forEach(辺 => 組々.set(辺.from + '\n' + 辺.to, [...組々.get(辺.from + '\n' + 辺.to) ?? [], 辺]));
    for (const 辺 of 線) {
        const 組 = 組々.get(辺.from + '\n' + 辺.to);
        const ずれ = (組.indexOf(辺) - (組.length - 1) / 2) * Math.min(8, 32 / 組.length);
        const 元 = 置き場.get(辺.from);
        const 先 = 置き場.get(辺.to);
        const [x1, y1, x2, y2] = [元.x + 節の幅, 元.y + 節の高さ / 2 + ずれ, 先.x, 先.y + 節の高さ / 2 + ずれ];
        const 曲げ = Math.max(24, Math.abs(x2 - x1) / 2);
        const 説明 = 図形('title', {}, 辺.文 ?? '');
        const 道 = 図形('path', { d: `M${x1} ${y1}C${x1 + 曲げ} ${y1} ${x2 - 曲げ} ${y2} ${x2} ${y2}`, class: '線', 'marker-end': `url(#${矢印})` }, 説明);
        線の説明.set(道, { 題: 説明, 元の文: 辺.文 ?? '' });
        線の絵.set(辺.from + '\n' + 辺.to, [...線の絵.get(辺.from + '\n' + 辺.to) ?? [], 道]);
        絵.append(道);
    }
    for (const 節 of 節々) {
        const { x, y } = 置き場.get(節.id);
        const 副 = 図形('text', { x: 10, y: 32, class: '副' }, 短く(節.副 ?? '', 26));
        const 選択 = () => {
            箱.forEach(({ 組 }) => 組.classList.remove('選択'));
            箱.get(節.id).組.classList.add('選択');
            選ぶ(節);
        };
        const 組 = 図形('g', { transform: `translate(${x} ${y})`, class: '節' + (節.色 ? ' ' + 節.色 : ''), ...(選ぶ ? { tabindex: 0, role: 'button', onclick: 選択, onkeydown: 出来事 => { if (出来事.key === 'Enter' || 出来事.key === ' ') { 出来事.preventDefault(); 選択(); } } } : {}) },
            図形('title', {}, 節.題 + (節.副 ? '\n' + 節.副 : '')), 図形('rect', { width: 節の幅, height: 節の高さ, rx: 4 }), 図形('text', { x: 10, y: 17 }, 短く(節.題, 24)), 副);
        箱.set(節.id, { 組, 副 });
        絵.append(組);
    }
    return {
        場所: 図の枠(絵, 幅 + 余白 * 2, 高さ + 余白 * 2),
        副を変える: (id, 文) => { const 項目 = 箱.get(id); if (項目) { 項目.副.textContent = 文; } },
        光らせる: (from, to, か) => 線の絵.get(from + '\n' + to)?.forEach(道 => 道.classList.toggle('流れ', か)),
        /** 線を流れた量で太くする。量々 は 'from\nto' から { 値, 文 } への対応。無い線は元の太さに戻す。 */
        太くする(量々) {
            const 最大 = Math.max(0, ...[...量々.values()].map(({ 値 }) => 値));
            for (const [鍵, 道々] of 線の絵) {
                const 量 = 量々.get(鍵);
                for (const 道 of 道々) {
                    道.style.strokeWidth = 量 ? String(太さ(量.値, 最大)) : '';
                    const { 題, 元の文 } = 線の説明.get(道);
                    題.textContent = 量?.文 ?? 元の文;
                }
            }
        },
        /** 題か副に文を含む節だけを残して薄くし、最初の節を返す。空の文なら戻す。 */
        探す(文) {
            const 語 = 文.trim().toLowerCase();
            const 合う = 節々.filter(節 => 語 && (節.題 + '\n' + (節.副 ?? '')).toLowerCase().includes(語));
            const 残す = new Set(合う.map(節 => 節.id));
            箱.forEach(({ 組 }, id) => 組.classList.toggle('外れ', Boolean(語) && !残す.has(id)));
            return { 件: 合う.length, 最初: 合う[0]?.id };
        }
    };
}
/** 時間に沿った横棒の図。行々は { 名, 棒々: [{ 始, 終, 濃さ, 文 }] }。時刻の単位はミリ秒。 */
export function 時間の図(行々, 長さ, { 名 = '時間の図' } = {}) {
    const [左, 幅, 段] = [230, 760, 15];
    const 位置 = 時 => 左 + Math.min(1, Math.max(0, 時 / (長さ || 1))) * 幅;
    const 高さ = 行々.length * 段 + 26;
    const 絵 = 図形('svg', { viewBox: `0 0 ${左 + 幅 + 12} ${高さ}`, role: 'img', 'aria-label': 名 });
    for (let 目 = 0; 目 <= 4; 目++) {
        const x = 位置(長さ * 目 / 4);
        絵.append(図形('line', { x1: x, x2: x, y1: 18, y2: 高さ, class: '目盛' }), 図形('text', { x, y: 12, 'text-anchor': 目 === 0 ? 'start' : 目 === 4 ? 'end' : 'middle', class: '副' }, (長さ * 目 / 4).toLocaleString('ja-JP', { maximumFractionDigits: 1 }) + ' ms'));
    }
    行々.forEach((行, 番号) => {
        const y = 22 + 番号 * 段;
        絵.append(図形('text', { x: 0, y: y + 11 }, 図形('title', {}, 行.名), 短く(行.名, 32)));
        for (const 棒 of 行.棒々) {
            絵.append(図形('rect', { x: 位置(棒.始), y, width: Math.max(2, 位置(棒.終) - 位置(棒.始)), height: 段 - 3, class: '棒', 'fill-opacity': 0.15 + 0.85 * Math.min(1, Math.max(0, 棒.濃さ ?? 1)) }, 図形('title', {}, 棒.文)));
        }
    });
    return 図の枠(絵, 左 + 幅 + 12, 高さ);
}
/** 折れ線。線々は { 名, 点々: [[x, y]], 組 }。x と y の単位は呼び出し側で文にする。 */
export function 折れ線(線々, { 横, 縦, 対数 = false, 名 = '折れ線' }) {
    const 点々 = 線々.flatMap(線 => 線.点々);
    const 換算 = 値 => 対数 ? Math.log2(値) : 値;
    const [小, 大] = [Math.min(...点々.map(([x]) => 換算(x))), Math.max(...点々.map(([x]) => 換算(x)))];
    const 上 = Math.max(...点々.map(([, y]) => y)) || 1;
    const [左, 幅, 高さ] = [70, 640, 220];
    const X = 値 => 左 + (大 === 小 ? 0.5 : (換算(値) - 小) / (大 - 小)) * 幅;
    const Y = 値 => 10 + (1 - 値 / 上) * 高さ;
    const 絵 = 図形('svg', { viewBox: `0 0 ${左 + 幅 + 20} ${高さ + 40}`, role: 'img', 'aria-label': 名 });
    [0, 0.5, 1].forEach(割 => 絵.append(図形('line', { x1: 左, x2: 左 + 幅, y1: Y(上 * 割), y2: Y(上 * 割), class: '目盛' }), 図形('text', { x: 左 - 6, y: Y(上 * 割) + 4, 'text-anchor': 'end', class: '副' }, 縦(上 * 割))));
    const 目々 = 対数 ? [...new Set(点々.map(([x]) => x))].sort((一, 二) => 一 - 二) : [0, 1, 2, 3, 4].map(番号 => 小 + (大 - 小) * 番号 / 4);
    目々.filter((_, 番号) => 番号 % Math.ceil(目々.length / 8) === 0).forEach(値 => 絵.append(図形('text', { x: X(値), y: 高さ + 28, 'text-anchor': 'middle', class: '副' }, 横(値))));
    線々.forEach((線, 番号) => {
        絵.append(図形('polyline', { points: 線.点々.map(([x, y]) => X(x) + ',' + Y(y)).join(' '), class: '折れ線 色' + 番号 % 6 }));
        線.点々.length <= 60 && 線.点々.forEach(([x, y]) => 絵.append(図形('circle', { cx: X(x), cy: Y(y), r: 3, class: '点 色' + 番号 % 6 }, 図形('title', {}, `${線.名} ${横(x)}: ${縦(y)}`))));
    });
    return 要素('div', {}, 図の枠(絵, 左 + 幅 + 20, 高さ + 40), 線々.length > 1 && 要素('div.凡例', {}, 線々.map((線, 番号) => 要素('span', {}, 要素('i.色' + 番号 % 6), 線.名))));
}

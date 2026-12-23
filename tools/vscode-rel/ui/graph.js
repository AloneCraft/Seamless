import { 要素, 図形, ボタン } from './dom.js';
import { 層に配置 } from './layout.js';

const 短く = (文, 長さ) => 文.length > 長さ ? 文.slice(0, 長さ - 1) + '…' : 文;
/** 図の拡大・縮小と、はみ出した分の移動をまとめる。 */
export function 図の枠(絵, 幅, 高さ) {
    let 倍率 = 1;
    const 倍 = 要素('span.薄い');
    const 枠 = 要素('div.図枠', { tabIndex: 0 }, 絵);
    const 合わせる = 値 => {
        倍率 = Math.min(4, Math.max(0.1, 値));
        絵.setAttribute('width', 幅 * 倍率);
        絵.setAttribute('height', 高さ * 倍率);
        倍.textContent = Math.round(倍率 * 100) + '%';
    };
    枠.addEventListener('wheel', 出来事 => {
        if (出来事.ctrlKey) {
            出来事.preventDefault();
            合わせる(倍率 * (出来事.deltaY < 0 ? 1.15 : 1 / 1.15));
        }
    }, { passive: false });
    合わせる(1);
    return 要素('div', {}, 要素('div.道具', {}, ボタン('縮小', () => 合わせる(倍率 / 1.25), '控えめ'), ボタン('拡大', () => 合わせる(倍率 * 1.25), '控えめ'),
        ボタン('全体', () => 合わせる(Math.min((枠.clientWidth - 4) / 幅, 1)), '控えめ'), 倍), 枠);
}
/**
 * 節と線の図。節々は { id, 題, 副, 色 }、辺々は { from, to, 文 }。
 * 返り値の 副を変える と 光らせる は、再生中の表示に使う。
 */
export function 図(節々, 辺々, { 選ぶ, 名 = '図' } = {}) {
    const 大きさ = 節々.map(節 => ({ id: 節.id, 幅: 190, 高さ: 44 }));
    const { 置き場, 線, 幅, 高さ } = 層に配置(大きさ, 辺々);
    const 余白 = 10;
    const 箱 = new Map();
    const 線の絵 = new Map();
    const 矢印 = 'やじり' + Math.random().toString(36).slice(2);
    const 絵 = 図形('svg', { viewBox: `${-余白} ${-余白} ${幅 + 余白 * 2} ${高さ + 余白 * 2}`, role: 'group', 'aria-label': 名 },
        図形('defs', {}, 図形('marker', { id: 矢印, viewBox: '0 0 8 8', refX: 8, refY: 4, markerWidth: 7, markerHeight: 7, orient: 'auto' }, 図形('path', { d: 'M0 0L8 4L0 8z', class: 'やじり' }))));
    for (const 辺 of 線) {
        const 元 = 置き場.get(辺.from);
        const 先 = 置き場.get(辺.to);
        const [x1, y1, x2, y2] = [元.x + 190, 元.y + 22, 先.x, 先.y + 22];
        const 曲げ = Math.max(24, Math.abs(x2 - x1) / 2);
        const 道 = 図形('path', { d: `M${x1} ${y1}C${x1 + 曲げ} ${y1} ${x2 - 曲げ} ${y2} ${x2} ${y2}`, class: '線', 'marker-end': `url(#${矢印})` }, 図形('title', {}, 辺.文 ?? ''));
        線の絵.set(辺.from + '\n' + 辺.to, 道);
        絵.append(道);
    }
    for (const 節 of 節々) {
        const { x, y } = 置き場.get(節.id);
        const 副 = 図形('text', { x: 10, y: 34, class: '副' }, 短く(節.副 ?? '', 30));
        const 選択 = () => {
            箱.forEach(({ 組 }) => 組.classList.remove('選択'));
            箱.get(節.id).組.classList.add('選択');
            選ぶ(節);
        };
        const 組 = 図形('g', { transform: `translate(${x} ${y})`, class: '節' + (節.色 ? ' ' + 節.色 : ''), ...(選ぶ ? { tabindex: 0, role: 'button', onclick: 選択, onkeydown: 出来事 => { if (出来事.key === 'Enter' || 出来事.key === ' ') { 出来事.preventDefault(); 選択(); } } } : {}) },
            図形('title', {}, 節.題 + (節.副 ? '\n' + 節.副 : '')), 図形('rect', { width: 190, height: 44, rx: 4 }), 図形('text', { x: 10, y: 18 }, 短く(節.題, 24)), 副);
        箱.set(節.id, { 組, 副 });
        絵.append(組);
    }
    return {
        場所: 図の枠(絵, 幅 + 余白 * 2, 高さ + 余白 * 2),
        副を変える: (id, 文) => { const 項目 = 箱.get(id); if (項目) { 項目.副.textContent = 文; } },
        光らせる: (from, to, か) => 線の絵.get(from + '\n' + to)?.classList.toggle('流れ', か)
    };
}
/** 時間に沿った横棒の図。行々は { 名, 棒々: [{ 始, 終, 濃さ, 文 }] }。時刻の単位はミリ秒。 */
export function 時間の図(行々, 長さ, { 名 = '時間の図' } = {}) {
    const [左, 幅, 段] = [230, 760, 20];
    const 位置 = 時 => 左 + Math.min(1, Math.max(0, 時 / (長さ || 1))) * 幅;
    const 高さ = 行々.length * 段 + 26;
    const 絵 = 図形('svg', { viewBox: `0 0 ${左 + 幅 + 12} ${高さ}`, role: 'img', 'aria-label': 名 });
    for (let 目 = 0; 目 <= 4; 目++) {
        const x = 位置(長さ * 目 / 4);
        絵.append(図形('line', { x1: x, x2: x, y1: 18, y2: 高さ, class: '目盛' }), 図形('text', { x, y: 12, 'text-anchor': 目 === 0 ? 'start' : 目 === 4 ? 'end' : 'middle', class: '副' }, (長さ * 目 / 4).toLocaleString('ja-JP', { maximumFractionDigits: 1 }) + ' ms'));
    }
    行々.forEach((行, 番号) => {
        const y = 22 + 番号 * 段;
        絵.append(図形('text', { x: 0, y: y + 13 }, 図形('title', {}, 行.名), 短く(行.名, 32)));
        for (const 棒 of 行.棒々) {
            絵.append(図形('rect', { x: 位置(棒.始), y, width: Math.max(2, 位置(棒.終) - 位置(棒.始)), height: 段 - 4, class: '棒', 'fill-opacity': 0.15 + 0.85 * Math.min(1, Math.max(0, 棒.濃さ ?? 1)) }, 図形('title', {}, 棒.文)));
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

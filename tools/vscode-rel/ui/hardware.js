import { 図形, 大きさ, 数 } from './dom.js';
import { 短く } from './graph.js';
import { CPU々, 容量, コアの区分 } from './estimate.js';

// PC の中身を1枚の図にする。OS の報告は実線、実測からの推定は破線。読めない物は「取れません」と書き、推定で埋めない。

const 一桁 = 値 => 値.toLocaleString('ja-JP', { maximumFractionDigits: 値 < 10 ? 1 : 0 });
export const 時間の文 = 値 => 値 >= 1e6 ? 一桁(値 / 1e6) + ' ms' : 値 >= 1e3 ? 一桁(値 / 1e3) + ' µs' : 一桁(値) + ' ns';
const 番号の文 = 番号 => /^0,/.test(番号) ? 番号.slice(2) : 番号.replace(/^cpu/, '').replace(',', ':');
const 区分の順 = ['高性能', '中間', '省電力', '', undefined];
const 含む = (外, 内) => 内.every(番号 => 外.has(番号));

// PCI Express の1本あたりの速さ。単位は GB/秒。
const 一本の速さ = [0, 0.25, 0.5, 0.985, 1.969, 3.938, 7.563];
const つなぎ = (世代, 本数) => 世代 && 本数 ? `PCIe ${世代}.0 ×${本数}` : 世代 ? `PCIe ${世代}.0` : 本数 ? `PCIe ×${本数}` : '';
/** 今の速さを書く。省電力などで最大より遅いときは、最大も書く。 */
export function 接続の文(接続) {
    if (!接続) {
        return '';
    }
    const [今, 最大] = [つなぎ(接続.generation, 接続.width), つなぎ(接続.maximumGeneration, 接続.maximumWidth)];
    return !今 ? 最大 && '最大 ' + 最大 : 最大 && 最大 !== 今 ? `${今}（最大 ${最大.slice(5)}）` : 今;
}
const 接続の速さ = 接続 => 接続 ? (一本の速さ[接続.generation] ?? 0) * (接続.width ?? 0) * 1e9 : 0;
/** 1秒に送れるバイト数から、線の太さを決める。桁が大きく違うので、対数で縮める。 */
const 太さ = 速さ => 速さ > 0 ? Math.min(10, 1 + 1.3 * Math.log2(1 + 速さ / 1e9)) : 1;

/** 読み取った値から、図に出す物とその入れ子を作る。描くことはしない。 */
export function 構成を作る(今) {
    const 機 = 今.hardware ?? {};
    const 区分 = コアの区分(今);
    const 値々 = new Map(今.samples.map(点 => [点.laneId, 点]));
    const 使用率 = new Map(今.lanes.filter(線 => 線.kind === 'CPU' && 線.topology?.ProcessorInstance).map(線 => [線.topology.ProcessorInstance, 値々.get(線.id)?.percent ?? null]));
    const キャッシュ々 = 今.lanes.filter(線 => 線.kind === 'SharedCache' && CPU々(線).length > 0);
    const 核々 = 今.lanes.filter(線 => 線.kind === 'PhysicalCore').map(線 => {
        const 番号々 = CPU々(線);
        return { id: 線.id, 名: 線.label, 番号々, 区分: 区分.get(番号々[0]) ?? '', 専用: キャッシュ々.filter(別 => CPU々(別).every(番号 => 番号々.includes(番号))) };
    });
    const 専用 = new Set(核々.flatMap(核 => 核.専用));
    const 全番号 = 核々.flatMap(核 => 核.番号々);
    const 部品々 = 機.packages?.length ? 機.packages : 全番号.length > 0 ? [{ number: 0, name: null, baseMegahertz: null, processors: 全番号 }] : [];
    const 枠々 = [
        ...部品々.map(部品 => {
            const 中 = 核々.filter(核 => 部品.processors.includes(核.番号々[0]));
            const 種々 = [...new Set(中.map(核 => 核.区分))].filter(Boolean);
            return { 種: '部品', id: 'package:' + 部品.number, 番号: new Set(部品.processors), 名: 部品.name ?? 'CPU（型番は取れません）',
                副: [種々.length > 0 ? 種々.map(種 => `${種} ${中.filter(核 => 核.区分 === 種).length}`).join('＋') + ' コア' : 中.length + ' コア', 部品.processors.length + ' スレッド', 部品.baseMegahertz ? `基準 ${一桁(部品.baseMegahertz / 1000)} GHz` : '周波数は取れません'].join('・') };
        }),
        ...機.numaNodes?.length > 1 ? 機.numaNodes.map(節 => ({ 種: 'NUMA', id: 'numa:' + 節.number, 番号: new Set(節.processors), 名: 'NUMA ' + 節.number })) : [],
        ...キャッシュ々.filter(線 => !専用.has(線)).map(線 => ({ 種: 'キャッシュ', id: 線.id, 番号: new Set(CPU々(線)), 線々: [線] }))
    ].filter(枠 => 枠.番号.size > 0);
    const 順 = { 部品: 0, NUMA: 1, キャッシュ: 2 };
    枠々.sort((左, 右) => 右.番号.size - 左.番号.size || 順[左.種] - 順[右.種] || (右.線々?.[0].label ?? '').localeCompare(左.線々?.[0].label ?? ''));
    const 根 = { 子: [] };
    for (const 枠 of 枠々) {
        let 親 = 根;
        for (let 次; (次 = 親.子.find(子 => 含む(子.番号, [...枠.番号])));) {
            親 = 次;
        }
        // 同じ CPU が使うキャッシュは、1つの枠にまとめる。
        if (親.線々 && 枠.線々 && 親.番号.size === 枠.番号.size) {
            親.線々.push(...枠.線々);
        } else {
            親.子.push(Object.assign(枠, { 子: [] }));
        }
    }
    const 核を入れる = 節 => {
        節.子.forEach(核を入れる);
        節.子.push(...核々.filter(核 => 含む(節.番号, 核.番号々) && !節.子.some(子 => 子.番号 && 含む(子.番号, 核.番号々))).map(核 => ({ 核 })));
        // 高性能のコアを先に、同じ区分の中では番号の順に並べる。
        const 頭 = 子 => 子.核 ?? 核々.find(核 => 子.番号.has(核.番号々[0]));
        節.子.sort((左, 右) => 区分の順.indexOf(頭(左)?.区分) - 区分の順.indexOf(頭(右)?.区分) || 核々.indexOf(頭(左)) - 核々.indexOf(頭(右)));
        節.子.forEach((子, 番号) => { 子.改行 = 番号 > 0 && 頭(子)?.区分 !== 頭(節.子[番号 - 1])?.区分; });
    };
    根.子.forEach(核を入れる);
    const 残り = 核々.filter(核 => !根.子.some(子 => 含む(子.番号, 核.番号々)));

    const 使用中 = 今.lanes.find(線 => 線.id === 'host:memory');
    const メモリ = { 量: 機.memoryBytes ?? 使用中?.percentBasis?.capacity ?? null, 差し口々: 機.memorySlots ?? [], 使用率: 値々.get('host:memory')?.percent ?? null, 使用量: 値々.get('host:memory')?.value ?? null, 複数の区画: 機.numaNodes?.length > 1 };

    // ディスクの構成の線と、機器の一覧は、同じ番号でつながる。
    const 線々 = new Map([...機.connections ?? [], ...今.lanes].map(線 => [線.id, 線]));
    const 詳細 = new Map((機.devices ?? []).map(物 => [物.id, 物]));
    const 持ち主 = id => {
        for (let 回 = 0; id && 回 < 32; 回++) {
            if (id === 'pci:pch' || id === 'pci:processor') {
                return id;
            }
            id = (線々.get(id) ?? 詳細.get(id))?.parentId;
        }
        return 'pci';
    };
    const ボリューム = 根 => {
        const 値 = 今.volumes.find(先 => 先.root === 根);
        const 店々 = 今.stores.filter(店 => 店.volume === 根);
        return { 根, 空き: 値?.availableBytes ?? null, 全部: 値?.totalBytes ?? null, 保存先々: [...new Set(店々.map(店 => 店.databaseName))].map(名 => ({ 名, 場所々: [...new Set(店々.filter(店 => 店.databaseName === 名).map(店 => 店.path))] })) };
    };
    const ディスク々 = 今.lanes.filter(線 => 線.kind === 'StorageDevice').map(線 => {
        const 物 = 詳細.get(線.id);
        return { id: 線.id, 種: 'ディスク', 名: 線.label, 持ち主: 持ち主(線.parentId), 接続: 物?.bus === 'NVMe' ? 詳細.get(線.parentId)?.link ?? null : null, つなぎ方: 物?.bus ?? null,
            副: 物 ? [物.rotational === true ? 'HDD' : 物.rotational === false ? 'SSD' : '種類は取れません', 物.bus, 大きさ(物.capacityBytes)].filter(Boolean).join('・') : '種類は取れません',
            ボリューム々: 今.lanes.filter(別 => 別.kind === 'StorageVolume' && 別.parentId === 線.id).map(別 => ボリューム(別.topology?.Volume ?? 別.label)) };
    });
    const ほか = (機.devices ?? []).filter(物 => 物.kind === 'Gpu' || 物.kind === 'Network').map(物 => ({
        id: 物.id, 種: 物.kind === 'Gpu' ? 'GPU' : 'ネットワーク', 名: 物.name, 持ち主: 持ち主(物.parentId), 接続: 物.link, つなぎ方: 物.bus, ボリューム々: [],
        副: 物.kind === 'Gpu' ? 'GPU・' + (物.capacityBytes ? 'メモリ ' + 大きさ(物.capacityBytes) : 'メモリの量は取れません') : 'ネットワーク・' + (物.bitsPerSecond ? 一桁(物.bitsPerSecond / 1e9) + ' Gbps' : 'つながっていません')
    })).sort((左, 右) => 左.種.localeCompare(右.種));
    const 出した = new Set(ディスク々.flatMap(物 => 物.ボリューム々.map(先 => 先.根)));
    const 不明 = 今.volumes.filter(先 => !出した.has(先.root));
    const 機器々 = [...ほか, ...ディスク々, ...不明.length > 0 ? [{ id: '不明なディスク', 種: 'ディスク', 名: 'ディスク', 副: 'どのディスクかは取れません', 持ち主: 'pci', 接続: null, つなぎ方: null, ボリューム々: 不明.map(先 => ボリューム(先.root)) }] : []];
    const 名々 = { 'pci:processor': ['CPU 側の PCIe', ''], 'pci:pch': ['チップセット', ''], pci: ['PCIe など', 'つなぎ先は取れません'] };
    const 口々 = Object.entries(名々).map(([id, [名, 副]]) => ({ id, 名, 副, 機器々: 機器々.filter(物 => 物.持ち主 === id) })).filter(口 => 口.機器々.length > 0);
    return { 枠々: [...根.子, ...残り.map(核 => ({ 核 }))], 核々, メモリ, 口々, 使用率 };
}

/** OS が報告した、キャッシュの枠に出す文。 */
const 枠の文 = 線々 => 線々.map(線 => 線.label.replace(' 統合', '') + (容量(線) > 0 ? ' ' + 大きさ(容量(線)) : '（容量は取れません）')).join('・');
/** コアの箱に出す、コア専用のキャッシュの行。L1 はデータと命令を1行にまとめる。 */
function 専用の行々(線々) {
    const 段々 = [...new Set(線々.map(線 => 線.label.split(' ')[0]))].sort().reverse();
    return 段々.map(段 => {
        const 中 = 線々.filter(線 => 線.label.startsWith(段 + ' '));
        const 量々 = 中.map(線 => 容量(線) > 0 ? 大きさ(容量(線)) : '不明');
        return 段 + ' ' + (量々.length > 1 && 量々.every(量 => 量.endsWith(' KB')) ? 量々.map(量 => 量.slice(0, -3)).join('+') + ' KB' : 量々.join('+'));
    });
}

const [核の幅, 札の高さ, 行の高さ, 間] = [75, 17, 13, 6];
const [全幅, メモリの幅] = [900, 160];
const 列々 = [{ x: 22, 幅: 138 }, { x: 254, 幅: 236 }, { x: 556, 幅: 128 }, { x: 742, 幅: 158 }];

/** 入れ子の箱の大きさと位置を、内側から決める。 */
function 並べる(節, 幅, 小さい) {
    if (節.核) {
        節.幅 = 核の幅;
        節.高さ = 20 + (小さい ? 0 : Math.max(1, new Set(節.核.専用.map(線 => 線.label.split(' ')[0])).size) * 行の高さ) + 札の高さ + 6;
        return;
    }
    const 頭 = 節.副 ? 38 : 22;
    let [x, y, 段, 右] = [間, 頭, 0, 0];
    for (const 子 of 節.子) {
        並べる(子, 幅 - 間 * 2, 小さい);
        if (x > 間 && (子.改行 || x + 子.幅 + 間 > 幅)) {
            [x, y, 段] = [間, y + 段 + 間, 0];
        }
        Object.assign(子, { x, y });
        x += 子.幅 + 間;
        段 = Math.max(段, 子.高さ);
        右 = Math.max(右, x);
    }
    const 文の幅 = [...節.名 ?? 枠の文(節.線々)].reduce((計, 字) => 計 + (字.codePointAt(0) > 0xff ? 12 : 7), 16);
    節.幅 = Math.min(幅, Math.max(右, 文の幅));
    節.高さ = y + 段 + 間;
}

/**
 * 図の中身を作る。推定 を渡すと、同じ配置に実測からの値を出す。
 * 推定は { キャッシュ(線) → {文, 詳しく, 食い違い}, 組(番号), メモリ, ディスク(根), 結び々 }。
 * 返り値の 釦 は、論理 CPU の番号から押せる札への対応。
 */
export function 図の中身(構成, { 推定 = null, 選ばれた = [], 選ぶ = null, 小さい = false } = {}) {
    const 絵々 = [];
    const 釦 = new Map();
    const 位置 = new Map();
    const 線 = (d, 組, 幅 = 1, 文 = '') => 図形('path', { d, class: 'ハード線' + 組, 'stroke-width': 幅 }, 文 && 図形('title', {}, 文));
    const 文字 = (x, y, 文, 組 = '', 端 = 'start') => 図形('text', { x, y, class: 組, 'text-anchor': 端 }, 文);
    const 計器 = (x, y, 幅, 率) => 率 === null ? [] : [図形('rect', { x, y, width: 幅, height: 3, class: '計器の溝' }), 図形('rect', { x, y, width: 幅 * Math.min(100, Math.max(0, 率)) / 100, height: 3, class: '計器' + (率 >= 90 ? ' 満杯' : '') })];
    const 箱 = (x, y, 幅, 高さ, 組, 題, 中身) => 図形('g', { transform: `translate(${x} ${y})`, class: '箱' + 組 }, 図形('title', {}, 題), 図形('rect', { width: 幅, height: 高さ, rx: 3 }), 中身);
    /** 動く点の速さで遅れを表す。遅れの桁が大きく違うので、対数で縮める。 */
    const 流れる点 = (d, 遅れ) => {
        const 点 = 図形('path', { d, class: '流れる点' });
        点.style.animationDuration = (0.4 + 0.5 * Math.log10(Math.max(10, 遅れ) / 10)).toFixed(2) + 's';
        return 点;
    };
    const 値 = 線 => 推定.キャッシュ(線);

    const 核を描く = (核, x, y) => {
        const 組 = 推定?.組(核.番号々[0]);
        const 行々 = 小さい ? [] : 推定 ? 核.専用.filter(線 => 線.label !== 'L1 命令').sort((左, 右) => 右.label.localeCompare(左.label)).map(線 => `${線.label.split(' ')[0]} ${値(線).短い}${値(線).食い違い ? ' ▲' : ''}`) : 専用の行々(核.専用);
        const 札幅 = (核の幅 - 8 - (核.番号々.length - 1) * 3) / 核.番号々.length;
        const 札の上 = 20 + 行々.length * 行の高さ;
        const 題 = [核.名, 核.区分 && 核.区分 + 'コア', ...核.専用.map(線 => 推定 ? `${線.label}: ${値(線).詳しく}` : 枠の文([線])), 組 && `近いコアの組 ${組}`].filter(Boolean).join('\n');
        return 図形('g', { transform: `translate(${x} ${y})`, class: '箱 核' + (核.区分 === '省電力' ? ' 省電力' : '') + (推定 ? ' 推定' : '') }, 図形('title', {}, 題), 図形('rect', { width: 核の幅, height: 札の上 + 札の高さ + 6, rx: 3 }),
            文字(5, 14, 核.名), 核.区分 && !組 && 文字(核の幅 - 5, 14, 核.区分 === '高性能' ? '高' : 核.区分 === '省電力' ? '省' : '中', '副', 'end'), 組 && 文字(核の幅 - 5, 14, '組 ' + 組, '副 組の名', 'end'),
            行々.map((文, 番号) => 文字(5, 27 + 番号 * 行の高さ, 短く(文, 14), '細かい')),
            核.番号々.map((番号, 順) => {
                const 率 = 推定 ? null : 構成.使用率.get(番号) ?? null;
                const 札x = 4 + 順 * (札幅 + 3);
                位置.set(番号, [x + 札x + 札幅 / 2, y + 札の上 + 札の高さ / 2]);
                const 押す = 選ぶ && (() => 選ぶ(番号));
                const 札 = 図形('g', { transform: `translate(${札x} ${札の上})`, class: '札', ...選ぶ ? { role: 'button', tabindex: 0, 'aria-pressed': String(選ばれた.includes(番号)), 'aria-label': '論理 CPU ' + 番号, onclick: 押す, onkeydown: 出来事 => { if (出来事.key === 'Enter' || 出来事.key === ' ') { 出来事.preventDefault(); 押す(); } } } : {} },
                    図形('title', {}, `論理 CPU ${番号}` + (率 === null ? '' : `・使用率 ${一桁(率)} %`)), 図形('rect', { width: 札幅, height: 札の高さ, rx: 2 }), 文字(札幅 / 2, 12, 番号の文(番号), '', 'middle'), 計器(1, 札の高さ - 4, 札幅 - 2, 率));
                釦.set(番号, 札);
                return 札;
            }));
    };
    const 枠を描く = (節, x, y) => {
        if (節.核) {
            return 核を描く(節.核, x, y);
        }
        const 値々 = 推定 && 節.線々 ? 節.線々.map(線 => [線, 値(線)]) : null;
        const 名 = 値々 ? 値々.map(([線, 値]) => `${線.label.replace(' 統合', '')} ${値.文}${値.食い違い ? '（▲ OS は ' + 大きさ(容量(線)) + '）' : ''}`).join('・') : 節.名 ?? 枠の文(節.線々);
        const 題 = 値々 ? 値々.map(([線, 値]) => `${線.label}: ${値.詳しく}`).join('\n') : [節.名 ?? 枠の文(節.線々), 節.副].filter(Boolean).join('\n');
        return [箱(x, y, 節.幅, 節.高さ, ' 枠 ' + 節.種 + (値々 ? ' 推定' : ''), 題, [文字(間, 15, 短く(名, Math.floor((節.幅 - 12) / 6.4)), 節.種 === '部品' ? '太い' : '副'), 節.副 && 文字(間, 31, 節.副, '副')]),
            節.子.map(子 => 枠を描く(子, x + 子.x, y + 子.y))];
    };

    // CPU とメモリ
    const CPUの幅 = 全幅 - メモリの幅 - 46;
    let [下, 右] = [0, 0];
    for (const 節 of 構成.枠々) {
        並べる(節, CPUの幅, 小さい);
        Object.assign(節, { x: 0, y: 下 });
        下 += 節.高さ + 10;
        右 = Math.max(右, 節.幅);
    }
    const CPUの下 = Math.max(下 - 10, 0);
    const { メモリ } = 構成;
    const メモリx = 全幅 - メモリの幅;
    const 測 = 推定?.メモリ;
    const 札々 = 推定 ? [] : メモリ.差し口々.slice(0, 16);
    const メモリの高さ = 推定 ? 96 : 44 + (札々.length > 0 ? 札々.length * 38 : 18);
    const 中段 = Math.max(CPUの下, メモリの高さ);
    const メモリy = Math.max(0, (中段 - メモリの高さ) / 2);
    if (構成.枠々.length > 0) {
        const 道 = `M${右} ${メモリy + 30}H${メモリx}`;
        推定 ? 測 && 絵々.push(線(道, ' 推定', 太さ(測.全体.value), '線の太さは、全部のコアで読める量'), 流れる点(道, 測.遅れ.value)) : 絵々.push(線(道, ''));
    }
    絵々.push(構成.枠々.map(節 => 枠を描く(節, 節.x, 節.y)));
    絵々.push(箱(メモリx, メモリy, メモリの幅, メモリの高さ, ' 枠' + (推定 ? ' 推定' : ''), 推定 ? 測 ? 測.詳しく : 'メモリは、まだ測っていません。' : 'メモリ' + (メモリ.複数の区画 ? '\nどの NUMA のメモリかは取れません。' : ''), [
        文字(8, 16, 'メモリ', '太い'), !推定 && 文字(メモリの幅 - 8, 16, メモリ.量 ? 大きさ(メモリ.量) : '量は取れません', '副', 'end'),
        !推定 && メモリ.使用率 !== null && [文字(8, 31, `使用中 ${一桁(メモリ.使用率)} %`, '副'), 計器(8, 36, メモリの幅 - 16, メモリ.使用率)],
        推定 ? 測 ? [文字(8, 36, '遅れ ' + 時間の文(測.遅れ.value)), 文字(8, 54, `1コア ${大きさ(測.一つ.value)}/秒`), 文字(8, 72, `全部 ${大きさ(測.全体.value)}/秒`), 文字(8, 88, 測.確度, '副')] : 文字(8, 40, 'まだ測っていません', '副')
            : 札々.length === 0 && 文字(8, 54, '差し口は取れません', '副'),
        札々.map((口, 番号) => 図形('g', { transform: `translate(8 ${44 + 番号 * 38})`, class: '箱' + (口.capacityBytes === 0 ? ' 空き' : '') }, 図形('title', {}, 口.slot + (口.ratedMegatransfers && 口.ratedMegatransfers !== 口.configuredMegatransfers ? `\n部品の上限は ${口.ratedMegatransfers} MT/秒` : '')), 図形('rect', { width: メモリの幅 - 16, height: 34, rx: 2 }),
            文字(6, 14, 口.capacityBytes === 0 ? '空き' : 口.capacityBytes === null ? '容量は取れません' : 大きさ(口.capacityBytes)), 口.capacityBytes !== 0 && 文字(メモリの幅 - 22, 14, [口.type, 口.configuredMegatransfers ?? 口.ratedMegatransfers].filter(Boolean).join('-') || '種類は取れません', '副', 'end'), 文字(6, 28, 短く(口.slot, 24), '細かい')))]));

    // つなぎ口 → 機器 → ボリューム → DB
    let y = 中段 + 34;
    const 結ぶ = (x1, y1, x2, y2) => `M${x1} ${y1}C${(x1 + x2) / 2} ${y1} ${(x1 + x2) / 2} ${y2} ${x2} ${y2}`;
    const [口列, 物列, 巻列, 店列] = 列々;
    const 幹の終わり = [];
    for (const 口 of 構成.口々) {
        const 上 = y;
        const 物々 = 口.機器々.map(物 => {
            const 巻々 = 物.ボリューム々.map(巻 => ({ 巻, 高さ: Math.max(1, 巻.保存先々.length) * 28 + 8 }));
            const 高さ = Math.max(44, 巻々.reduce((計, 項目) => 計 + 項目.高さ, 0));
            const 置いた = { 物, 巻々, 中: y + 高さ / 2, 上: y };
            y += 高さ + 6;
            return 置いた;
        });
        const 口の中 = (上 + y - 6) / 2;
        if (!推定) {
            // つなぎ先が分からない口は、CPU と線で結ばない。
            口.id !== 'pci' && 幹の終わり.push(口の中);
            絵々.push(箱(口列.x, 口の中 - 19, 口列.幅, 38, 口.id === 'pci' ? ' 不明' : '', 口.名 + (口.副 && '\n' + 口.副), [文字(8, 口.副 ? 16 : 24, 口.名), 口.副 && 文字(8, 31, 口.副, '細かい')]));
        }
        for (const { 物, 巻々, 中, 上: 物の上 } of 物々) {
            const 文 = 接続の文(物.接続) || 物.つなぎ方 || '';
            if (!推定) {
                絵々.push(線(結ぶ(口列.x + 口列.幅, 口の中, 物列.x, 中), 口.id === 'pci' ? ' 不明' : '', 太さ(接続の速さ(物.接続)), 文));
                文 && 絵々.push(文字(物列.x - 5, 中 > 口の中 + 1 ? 中 + 14 + 太さ(接続の速さ(物.接続)) / 2 : 中 - 5 - 太さ(接続の速さ(物.接続)) / 2, 短く(文.replace(/（.*/, ''), 13), '細かい 縁取り', 'end'));
            }
            const 速さ = 推定 && 巻々.map(({ 巻 }) => 推定.ディスク(巻.根)).find(Boolean);
            絵々.push(箱(物列.x, 中 - 20, 物列.幅, 40, 推定 ? 速さ ? ' 推定' : ' 未測定' : '', [物.名, 推定 ? 速さ?.詳しく ?? (物.種 === 'ディスク' ? 'まだ測っていません。' : '速さは測りません。') : 物.副, !推定 && 文].filter(Boolean).join('\n'), [文字(8, 16, 短く(物.名, 32)), 文字(8, 32, 推定 ? 速さ ? `続けて ${大きさ(速さ.続けて.value)}/秒・1回 ${時間の文(速さ.一回.value)}` : 物.種 === 'ディスク' ? 'まだ測っていません' : '速さは測りません' : 物.副, '副')]));
            let 巻y = 物の上 + Math.max(0, 中 * 2 - 物の上 * 2 - 巻々.reduce((計, 項目) => 計 + 項目.高さ, 0)) / 2;
            for (const { 巻, 高さ } of 巻々) {
                const 巻の中 = 巻y + 高さ / 2;
                const 使用 = 巻.全部 > 0 && 巻.空き !== null ? 100 * (1 - 巻.空き / 巻.全部) : null;
                const 測った = 推定?.ディスク(巻.根);
                const 道 = 結ぶ(物列.x + 物列.幅, 中, 巻列.x, 巻の中);
                (!推定 || 測った) && 絵々.push(線(道, 推定 ? ' 推定' : '', 推定 ? 太さ(測った.続けて.value) : 1));
                測った && 絵々.push(流れる点(道, 測った.一回.value));
                絵々.push(箱(巻列.x, 巻の中 - 15, 巻列.幅, 30, 推定 && !測った ? ' 未測定' : '', `${巻.根}\n空き ${大きさ(巻.空き)} / ${大きさ(巻.全部)}`, [文字(8, 14, 短く(巻.根, 7)), 文字(巻列.幅 - 6, 14, 巻.空き === null ? '' : '空き ' + 大きさ(巻.空き), '細かい', 'end'), 推定 ? [] : 計器(8, 21, 巻列.幅 - 16, 使用)]));
                巻.保存先々.forEach((店, 番号) => {
                    const 店y = 巻の中 + (番号 - (巻.保存先々.length - 1) / 2) * 28;
                    絵々.push(線(結ぶ(巻列.x + 巻列.幅, 巻の中, 店列.x, 店y), ''), 箱(店列.x, 店y - 12, 店列.幅, 24, ' 保存先', `DB ${店.名}\n${店.場所々.join('\n')}`, 文字(8, 16, 短く('DB ' + 店.名, 21))));
                });
                巻y += 高さ;
            }
        }
        y += 10;
    }
    if (幹の終わり.length > 0 && 構成.枠々.length > 0) {
        絵々.unshift(線(`M8 ${CPUの下}V${幹の終わり.at(-1)}` + 幹の終わり.map(縦 => `M8 ${縦}H${口列.x}`).join(''), ''));
    }

    // 測ったコアの間は、いちばん上に重ねる。
    const 結び々 = 推定?.結び々 ?? [];
    const 値々 = [];
    for (const 結び of 結び々) {
        const [[x1, y1], [x2, y2]] = [位置.get(結び.一) ?? [], 位置.get(結び.二) ?? []];
        if (x1 === undefined || x2 === undefined) {
            continue;
        }
        const [mx, my] = [(x1 + x2) / 2, (y1 + y2) / 2 + Math.min(40, Math.hypot(x2 - x1, y2 - y1) / 6)];
        絵々.push(図形('path', { d: `M${x1} ${y1}Q${mx} ${my} ${x2} ${y2}`, class: '結び ' + 結び.組, 'stroke-width': 結び.太さ }, 図形('title', {}, 結び.文)));
        // 選んだ CPU に線が集まるので、値は相手の CPU の近くに置く。
        const 先 = 選ばれた?.at(-1) === 結び.一 ? 0.9 : 0.1;
        const 曲線 = (始, 中, 終) => (1 - 先) ** 2 * 始 + 2 * 先 * (1 - 先) * 中 + 先 ** 2 * 終;
        結び々.length <= 28 && 値々.push(文字(曲線(x1, mx, x2), 曲線(y1, my, y2) - 4, 結び.札, '結びの値', 'middle'));
    }
    絵々.push(...値々);
    return { 絵々, 幅: 全幅, 高さ: Math.max(中段, y - 16), 釦 };
}
/** 押すと大きな図を開く、小さな構成の図。 */
export function 小さな図(今, 開く) {
    const { 絵々, 幅, 高さ } = 図の中身(構成を作る(今), { 小さい: true });
    const 余白 = 8;
    return 図形('svg', { viewBox: `${-余白} ${-余白} ${幅 + 余白 * 2} ${高さ + 余白 * 2}`, class: 'ハード図 小さい図', role: 'button', tabindex: 0, 'aria-label': 'PC の構成を大きく開く', onclick: 開く, onkeydown: 出来事 => { if (出来事.key === 'Enter' || 出来事.key === ' ') { 出来事.preventDefault(); 開く(); } } }, 絵々);
}
/** 図の題。コアの数など、図を見なくても分かる1行にする。 */
export const 構成の要約 = 構成 => [`コア ${数(構成.核々.length)}`, 構成.メモリ.量 && 'メモリ ' + 大きさ(構成.メモリ.量), `機器 ${数(構成.口々.flatMap(口 => 口.機器々).length)}`].filter(Boolean).join('・');

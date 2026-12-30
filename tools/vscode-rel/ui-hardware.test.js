// PC の構成の図と推定を、答えの分かっている構成で確かめる。構成は Web 版の管理画面で使っていた9つ。
const test = require('node:test');
const assert = require('node:assert/strict');

class 仮の要素 {
    constructor(種類) { Object.assign(this, { 種類, 子: [], 属性: {}, style: {} }); }
    setAttribute(名, 値) { this.属性[名] = String(値); }
    addEventListener(名, 処理) { this.属性['on' + 名] = 処理; }
    append(...子) { this.子.push(...子); }
    get 全部() { return this.子.flatMap(子 => 子 instanceof 仮の要素 ? [子, ...子.全部] : []); }
    get 文() { return this.子.map(子 => 子 instanceof 仮の要素 ? 子.文 : String(子)).join(' '); }
}
globalThis.document ??= { createElement: 種類 => new 仮の要素(種類), createElementNS: (空間, 種類) => new 仮の要素(種類) };

const [KiB, MiB] = [1024, 1024 * 1024];
/** 群々は { コア, スレッド, L2の組, L3, 区分 }。L3 は MB で、0 なら無い。 */
function 構成(名, 群々, { NUMA = 1, 共有L3 = 0, 共有の群 = null, 使える = null, 欠け = false } = {}) {
    const [lanes, coreKinds, 群の番号々, 群] = [[], [], [], new Map()];
    let 次 = 0;
    const 線 = (label, kind, 番号々, 量) => lanes.push({ id: `${kind}:${lanes.length}`, label, kind, unit: 'None', parentId: null, topology: { Processors: 番号々.join(';'), ...量 ? { CacheSize: String(量) } : {} } });
    群々.forEach(({ コア, スレッド, L2の組, L3 = 0, 区分 = 0 }, 番) => {
        const 核々 = Array.from({ length: コア }, () => Array.from({ length: スレッド }, () => { const 番号 = `${Math.floor(次 / 64)},${次++ % 64}`; 群.set(番号, 番); return 番号; }));
        for (const 核 of 核々) {
            線('コア ' + coreKinds.length, 'PhysicalCore', 核);
            coreKinds.push({ processors: 核, efficiencyClass: 区分 });
            線('L1 命令', 'SharedCache', 核, 32 * KiB);
            線('L1 データ', 'SharedCache', 核, 48 * KiB);
        }
        for (let 始 = 0; 始 < コア; 始 += L2の組) {
            線('L2 統合', 'SharedCache', 核々.slice(始, 始 + L2の組).flat(), L2の組 * 512 * KiB);
        }
        L3 && 線('L3 統合', 'SharedCache', 核々.flat(), 欠け ? 0 : L3 * MiB);
        群の番号々.push(核々.flat());
    });
    共有L3 && 線('L3 統合', 'SharedCache', (共有の群 ?? 群の番号々.map((_, 番) => 番)).flatMap(番 => 群の番号々[番]), 共有L3 * MiB);
    const 全 = 群の番号々.flat();
    const 半分 = Math.ceil(群の番号々.length / NUMA);
    return { 名, 群, 今: { lanes, samples: [], volumes: [], stores: [], probeProcessors: 使える ? [...全.slice(0, 使える / 2), ...全.slice(-使える / 2)] : 全,
        hardware: 欠け ? null : { packages: [{ number: 0, name: 名, baseMegahertz: 3000, processors: 全 }], coreKinds, memorySlots: [], devices: [], connections: [], memoryBytes: 16 * 1024 * MiB,
            numaNodes: Array.from({ length: NUMA }, (_, 番) => ({ number: 番, processors: 群の番号々.slice(番 * 半分, (番 + 1) * 半分).flat() })) } } };
}
const 構成々 = [
    構成('最小構成 1 コア', [{ コア: 1, スレッド: 1, L2の組: 1 }]),
    構成('均質 4 コア・共有 L3', [{ コア: 4, スレッド: 2, L2の組: 1, L3: 8 }]),
    構成('Intel 型 28 論理 CPU', [{ コア: 8, スレッド: 2, L2の組: 1, 区分: 1 }, { コア: 12, スレッド: 1, L2の組: 4 }], { 共有L3: 30 }),
    構成('AMD X3D 型 非対称 2 CCD', [{ コア: 8, スレッド: 2, L2の組: 1, L3: 32 }, { コア: 8, スレッド: 2, L2の組: 1, L3: 96 }]),
    構成('Apple M1 型 4P＋4E', [{ コア: 4, スレッド: 1, L2の組: 4, 区分: 1 }, { コア: 4, スレッド: 1, L2の組: 4 }]),
    構成('Core Ultra 型 タイル', [{ コア: 4, スレッド: 2, L2の組: 1, 区分: 2 }, { コア: 4, スレッド: 1, L2の組: 4, 区分: 1 }, { コア: 2, スレッド: 1, L2の組: 2 }], { 共有L3: 16, 共有の群: [0, 1] }),
    構成('EPYC 型 2 NUMA', Array.from({ length: 4 }, () => ({ コア: 4, スレッド: 2, L2の組: 1, L3: 16 })), { NUMA: 2 }),
    構成('大規模 80 論理 CPU', Array.from({ length: 2 }, () => ({ コア: 20, スレッド: 2, L2の組: 1, L3: 24 })), { NUMA: 2, 使える: 8 }),
    構成('OS 報告の欠落', [{ コア: 4, スレッド: 1, L2の組: 1, L3: 4 }], { 欠け: true })
];
/** 同じ種なら同じ並びになる乱数。 */
const 乱数 = 種 => () => ((種 = Math.imul(種 ^ (種 >>> 15), 0x2c1b3c6d) + 0x9e3779b9 | 0) >>> 0) / 2 ** 32;
const 揺らす = (値, 幅, 乱) => 値 * Math.exp((乱() + 乱() + 乱() - 1.5) * 幅);

test('9つの構成: 全部の CPU を1回ずつ出し、枠の外へはみ出さず、取れない物を隠さない', async () => {
    const { 構成を作る, 図の中身 } = await import('./ui/hardware.js');
    for (const { 名, 今, 群 } of 構成々) {
        const 作った = 構成を作る(今);
        const { 絵々, 釦, 幅, 高さ } = 図の中身(作った, { 選ぶ() { } });
        assert.deepEqual([...釦.keys()].sort(), [...群.keys()].sort(), 名);
        const 図 = new 仮の要素('svg');
        図.append(...絵々.flat(Infinity).filter(Boolean));
        assert.ok(幅 > 0 && 高さ > 0, 名);
        const 確かめる = 節 => {
            const 子々 = 節.子 ?? [];
            子々.forEach(子 => assert.ok(子.x >= 0 && 子.x + 子.幅 <= 節.幅 && 子.y + 子.高さ <= 節.高さ, 名 + ' の枠からはみ出しました'));
            子々.forEach((一, 番) => 子々.slice(番 + 1).forEach(二 => assert.ok(一.x + 一.幅 <= 二.x || 二.x + 二.幅 <= 一.x || 一.y + 一.高さ <= 二.y || 二.y + 二.高さ <= 一.y, 名 + ' の箱が重なりました')));
            子々.forEach(確かめる);
        };
        作った.枠々.forEach(確かめる);
        assert.equal(/容量は取れません/.test(図.文) && /型番は取れません/.test(図.文), 名 === 'OS 報告の欠落', 名);
        assert.match(図.文, /差し口は取れません/);
    }
});

test('9つの構成: 近いコアの組は、ばらつきがあっても、間違えて「確定」としない', async () => {
    const { コアの区分, 近い組の推定, 組の鍵 } = await import('./ui/estimate.js');
    let 確定の数 = 0;
    for (const { 名, 今, 群 } of 構成々) {
        const 区分 = コアの区分(今);
        const 許可 = new Set(今.probeProcessors);
        const 代表々 = 今.lanes.filter(線 => 線.kind === 'PhysicalCore').map(線 => 線.topology.Processors.split(';').find(番号 => 許可.has(番号))).filter(Boolean);
        for (let 種 = 1; 種 <= 40; 種++) {
            const 乱 = 乱数(種 * 7919);
            const 幅 = [0, 0.05, 0.3, 0.8][種 % 4];
            const 結果 = new Map(代表々.flatMap((一, 左) => 代表々.slice(左 + 1).map(二 => [組の鍵(一, 二), { roundTripNanoseconds: 揺らす(群.get(一) === 群.get(二) ? 42 : 108, 幅, 乱), latencyWindow: { batchVariationPercent: 幅 * 60, provisional: 幅 * 60 > 20 } }])));
            for (const 組 of 近い組の推定(代表々, 結果, 区分)) {
                const 答え = Object.values(Object.groupBy(組.番号々, 番号 => 群.get(番号)));
                if (組.確度 === '確定') {
                    確定の数++;
                    assert.deepEqual(組.組々, 答え, `${名} 種 ${種}`);
                }
                if (幅 === 0 && 組.番号々.length > 1) {
                    assert.equal(組.確度, '確定', 名);
                }
                assert.ok(組.番号々.every(番号 => (区分.get(番号) ?? '') === 組.区分), '区分を混ぜない');
            }
            // 1組でも測っていなければ、決めない。
            結果.delete([...結果.keys()][0]);
            assert.ok(代表々.length < 2 || 近い組の推定(代表々, 結果, 区分).some(組 => 組.確度 === '測定不足'), 名);
        }
    }
    assert.ok(確定の数 > 100, '確かめる場面が少なすぎます: ' + 確定の数);
});

test('キャッシュの大きさは、ばらつきがあっても、本当の大きさを外して「確定」としない', async () => {
    const { 有効容量, キャッシュの点々, コアの区分 } = await import('./ui/estimate.js');
    const { 今 } = 構成々[2];
    const 点々 = キャッシュの点々(今.lanes, 今.probeProcessors, コアの区分(今));
    // 高性能と省電力のコアの L1 は同じ大きさでも、別々に測る。
    assert.equal(new Set(点々.filter(点 => 点.名 === 'L1 データ' && 点.詳細 === false && 点.比 === 160).map(点 => 点.processor)).size, 2);
    const 測る = (本当の比, 幅, 乱) => [0, 1].flatMap(trial => [50, 80, 90, 110, 120, 160].map(比 => {
        const 値 = 揺らす(比 <= 本当の比 ? 4 : 10, 幅, 乱);
        return { 比, trial, bytes: 比 * 1e4, 値, 参考: 幅 > 0.2, 詳細: false };
    }));
    let 確定の数 = 0;
    for (let 種 = 1; 種 <= 200; 種++) {
        const 幅 = [0, 0.04, 0.12, 0.6][種 % 4];
        const 範囲 = 有効容量(測る(100, 幅, 乱数(種 * 104729)), 'L2 統合');
        if (範囲?.確度 === '確定') {
            確定の数++;
            assert.ok(範囲.下 <= 1e6 && 範囲.上 >= 1e6, `種 ${種}: ${範囲.下}〜${範囲.上}`);
        }
    }
    assert.ok(確定の数 >= 100, String(確定の数));
    // OS の報告より小さい、または大きいときは、違う範囲を「暫定」で出す。
    assert.deepEqual(有効容量(測る(60, 0, 乱数(1)), 'L2 統合'), { 下: 500000, 上: 800000, 確度: '暫定' });
    assert.deepEqual(有効容量(測る(130, 0, 乱数(1)), 'L2 統合'), { 下: 1200000, 上: 1600000, 確度: '暫定' });
    assert.equal(有効容量(測る(999, 0, 乱数(1)), 'L2 統合'), null);
});

test('測った値の確かさは、回数とばらつきと混み具合で決める', async () => {
    const { 値の確かさ } = await import('./ui/estimate.js');
    const 値 = (samples, variationPercent) => ({ value: 1, samples, variationPercent });
    assert.deepEqual([値の確かさ(null, 1), 値の確かさ(値(4, 1), 1), 値の確かさ(値(5, 1), 1), 値の確かさ(値(5, 21), 1), 値の確かさ(値(5, 1), 16), 値の確かさ(値(5, 1), null)], ['測定不足', '測定不足', '確定', '暫定', '暫定', '暫定']);
});

test('つなぎ方: 今の速さを出し、最大と違えば最大も書き、分からない持ち主を決めつけない', async () => {
    const { 接続の文, 構成を作る, 図の中身 } = await import('./ui/hardware.js');
    assert.equal(接続の文({ generation: 4, width: 8, maximumGeneration: 4, maximumWidth: 8 }), 'PCIe 4.0 ×8');
    assert.equal(接続の文({ generation: 1, width: 8, maximumGeneration: 4, maximumWidth: 8 }), 'PCIe 1.0 ×8（最大 4.0 ×8）');
    assert.equal(接続の文(null), '');
    const 線 = (id, label, kind, parentId, topology = {}) => ({ id, label, kind, unit: '', parentId, topology });
    const 今 = { ...構成々[0].今, volumes: [{ root: 'C:\\', availableBytes: 1, totalBytes: 4 }, { root: 'X:\\', availableBytes: 1, totalBytes: 4 }], stores: [{ databaseName: 'Shop', role: 'store', path: 'C:\\a', volume: 'C:\\' }, { databaseName: 'Shop', role: 'wal', path: 'C:\\b', volume: 'C:\\' }],
        lanes: [...構成々[0].今.lanes, 線('pci:pch', 'チップセット PCH', 'IoController', 'pci:cpu'), 線('pci:a', 'NVMe', 'IoController', 'pci:pch'), 線('disk:0', '速いディスク', 'StorageDevice', 'pci:a'), 線('volume:C:\\', 'C:\\', 'StorageVolume', 'disk:0', { Volume: 'C:\\' })] };
    今.hardware = { ...今.hardware, devices: [{ id: 'pci:a', kind: 'Bridge', name: 'NVMe', parentId: 'pci:pch', link: { generation: 4, width: 4, maximumGeneration: 4, maximumWidth: 4 } }, { id: 'disk:0', kind: 'Disk', name: '速いディスク', parentId: 'pci:a', bus: 'NVMe', rotational: false, capacityBytes: 1024 ** 4 }, { id: 'gpu', kind: 'Gpu', name: '絵の機器', parentId: null, link: null }] };
    const 作った = 構成を作る(今);
    assert.deepEqual(作った.口々.map(口 => [口.id, 口.機器々.map(物 => 物.名)]), [['pci:pch', ['速いディスク']], ['pci', ['絵の機器', 'ディスク']]]);
    assert.deepEqual(作った.口々[0].機器々[0].ボリューム々[0].保存先々, [{ 名: 'Shop', 場所々: ['C:\\a', 'C:\\b'] }]);
    const 文 = 推定 => { const 図 = new 仮の要素('svg'); 図.append(...図の中身(作った, { 推定 }).絵々.flat(Infinity).filter(Boolean)); return 図.文; };
    assert.match(文(null), /PCIe 4\.0 ×4.*SSD・NVMe・1 TB/s);
    assert.match(文(null), /どのディスクかは取れません/);
    // 推定の図には、OS から取ったつなぎ方や容量を混ぜない。
    const 未計測 = 文({ キャッシュ: () => ({ 文: '未計測', 短い: '未計測', 詳しく: '未計測' }), 組: () => undefined, ディスク: () => undefined });
    assert.doesNotMatch(未計測, /PCIe 4|SSD|KB/);
    assert.match(未計測, /まだ測っていません/);
});

test('線の値は、選んだ CPU ではなく相手の CPU の近くに置く', async () => {
    const { 構成を作る, 図の中身 } = await import('./ui/hardware.js');
    const { 今 } = 構成々[1];
    const 札の横 = 結び => {
        const 図 = new 仮の要素('svg');
        図.append(...図の中身(構成を作る(今), { 選ばれた: ['0,0'], 選ぶ() { }, 結び々: [{ ...結び, 組: '速い', 太さ: 1, 札: '目印', 文: '' }] }).絵々.flat(Infinity).filter(Boolean));
        return Number(図.全部.find(子 => 子.種類 === 'text' && 子.文 === '目印').属性.x);
    };
    // 向きを入れ替えて測った組でも、同じ場所に出る。
    assert.ok(Math.abs(札の横({ 一: '0,0', 二: '0,6' }) - 札の横({ 一: '0,6', 二: '0,0' })) < 1);
    assert.ok(札の横({ 一: '0,0', 二: '0,6' }) > 札の横({ 一: '0,0', 二: '0,2' }) + 50);
});

test('測った CPU の間の線は OS の図にも出し、選んでいないときは値を書かない', async () => {
    const { 構成を作る, 図の中身 } = await import('./ui/hardware.js');
    const 描く = 選ばれた => {
        const 図 = new 仮の要素('svg');
        図.append(...図の中身(構成を作る(構成々[1].今), { 選ばれた, 選ぶ() { }, 結び々: [{ 一: '0,0', 二: '0,6', 組: '速い', 太さ: 9, 札: '目印', 文: '' }] }).絵々.flat(Infinity).filter(Boolean));
        return { 線々: 図.全部.filter(子 => 子.種類 === 'path' && String(子.属性.class).startsWith('結び')), 値: 図.全部.some(子 => 子.種類 === 'text' && 子.文 === '目印') };
    };
    assert.equal(描く([]).線々.length, 1);
    assert.equal(Number(描く([]).線々[0].属性['stroke-width']), 9);
    assert.equal(描く([]).値, false);
    assert.equal(描く(['0,0']).値, true);
});

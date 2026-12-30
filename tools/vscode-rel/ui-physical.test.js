// 物理構成・校正・計測の画面を、とても小さい DOM と、仮の Server の返事で動かして確かめる。
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

class 仮の要素 {
    constructor(種類) {
        Object.assign(this, { 種類, 子: [], 組: new Set(), 属性: {}, 処理: {}, style: {}, title: '', checked: false, disabled: false, open: false, textContent: undefined, 入力値: undefined, isConnected: true, clientWidth: 0, clientHeight: 0 });
        const 組 = this.組;
        this.classList = { add: (...名々) => 名々.forEach(名 => 組.add(名)), remove: 名 => 組.delete(名), toggle: (名, 付ける) => 付ける ? 組.add(名) : 組.delete(名) };
    }
    get value() { return this.入力値 ?? (this.種類 === 'select' ? this.子.find(子 => 子.種類 === 'option')?.value : '') ?? ''; }
    set value(値) { this.入力値 = 値; }
    addEventListener(名, 処理) { this.処理[名] = 処理; }
    setAttribute(名, 値) { this.属性[名] = 値; }
    getBoundingClientRect() { return { x: 0, y: 0, left: 0, top: 0, width: 10, height: 10 }; }
    append(...子) { this.子.push(...子); }
    replaceChildren(...子) { this.子 = 子; }
    remove() { }
    get 全部() { return this.子.flatMap(子 => 子 instanceof 仮の要素 ? [子, ...子.全部] : []); }
    get 文() { return [this.textContent, ...this.子.map(子 => 子 instanceof 仮の要素 ? 子.文 : String(子))].filter(Boolean).join(' '); }
}
globalThis.document = { createElement: 種類 => new 仮の要素(種類), createElementNS: (空間, 種類) => new 仮の要素(種類), body: new 仮の要素('body') };
globalThis.addEventListener = () => { };
globalThis.ResizeObserver = class { observe() { } disconnect() { } };

const 待つ = (時間 = 30) => new Promise(返す => setTimeout(返す, 時間));
const 誤り = (code, message) => Object.assign(new Error(message), { code });
/** 画面を1つ開く。返事 は 操作の名 → 処理。呼ばれた操作は 記録 に残る。 */
async function 開く(ファイル, 名, 返事, 対象 = 'development', 引数 = {}) {
    const 場所 = new 仮の要素('div');
    const 記録 = [];
    const 送る = async (操作, 中身) => {
        記録.push([操作, structuredClone(中身)]);
        assert.ok(返事[操作], '未対応: ' + 操作);
        return structuredClone(await 返事[操作](中身));
    };
    const { 画面 } = await import(`./ui/views/${ファイル}.js`);
    const 操作 = await 画面[名].描く(場所, 引数, { 対象, 対象名: 対象, DB: async () => ({ id: '1', name: 'Shop', definitionId: 'd', version: 1 }), 要求: 送る, 管理: 送る, 開く() { } });
    return { 場所, 記録, 操作 };
}
const 釦 = (場所, 文) => {
    const 見つけた = 場所.全部.find(子 => (子.種類 === 'button' || 子.属性.role === 'button') && (子.文 === 文 || 子.属性['aria-label'] === 文));
    assert.ok(見つけた, 文 + ' のボタンがありません: ' + 場所.文);
    return 見つけた;
};
const 押す = async (場所, 文) => {
    const 物 = 釦(場所, 文);
    assert.equal(物.disabled, false, 文 + ' を押せません');
    await 物.処理.click();
    await 待つ();
};
const 印 = (場所, 名) => 場所.全部.find(子 => 子.属性['aria-label'] === 名);

const 番号々 = 数 => Array.from({ length: 数 }, (_, 番号) => '0,' + 番号);
const 核 = (番号, ...CPU) => ({ id: 'core:' + 番号, label: '物理コア ' + 番号, kind: 'PhysicalCore', unit: 'Percent', parentId: null, topology: { Processors: CPU.join(';') } });
const PC = (追加 = {}) => ({
    finished: '2026-12-29T00:00:00Z', placementFingerprint: 'f', probeProcessors: 番号々(4), lanes: [核(0, '0,0', '0,1'), 核(1, '0,2', '0,3')], samples: [], diagnostics: [], numaCountDecisions: [],
    volumes: [{ root: 'C:\\', availableBytes: 1, totalBytes: 2, placementIdentity: 'c', placementAllowed: true, storeMoveAllowed: true }, { root: 'D:\\', availableBytes: 1, totalBytes: 2, placementIdentity: 'd', placementAllowed: false, storeMoveAllowed: true }],
    stores: [{ databaseId: '1', databaseName: 'Shop', publishedVersion: 1, role: 'Table:Items', path: 'C:\\i', volume: 'C:\\', dedicated: true }], ...追加
});
const 窓 = { elapsedMilliseconds: 1, iterations: 1, batchVariationPercent: 1, hostCpuPercent: 1, provisional: false };

test('番号で届く列挙の並びは、C# の宣言と同じ', async () => {
    const 言葉 = await import('./ui/words.js');
    const 名々 = (ファイル, 型) => {
        const 文 = fs.readFileSync(path.join(__dirname, '../../Seamless/Execution', ファイル), 'utf8');
        return new RegExp(`enum ${型}\\s*\\{([^}]*)\\}`).exec(文)[1].split(',').map(名 => 名.trim()).filter(Boolean);
    };
    assert.deepEqual(言葉.比較方式の番号, 名々('ImportedJoinComparison.cs', 'ImportedJoinComparisonMode'));
    assert.deepEqual(言葉.経路の番号, 名々('OptimizationDecision.cs', 'ImportedJoinLookupRoute'));
    言葉.比較方式の番号.forEach(名 => assert.ok(言葉.比較方式[名], 名));
    言葉.経路の番号.forEach(名 => assert.ok(言葉.理由[名], 名));
});

test('校正の設定: 空欄は 0 で送り、もう片方の入力を残し、衝突したら読み直せる', async () => {
    let 衝突 = false;
    let 今 = { databaseId: '1', revision: 0, maximumLowMemoryDelayPercent: null, automaticCalibration: true };
    const { 場所, 記録, 操作 } = await 開く('calibration', '校正', {
        readDatabaseCalibrationSettings: () => 今,
        saveDatabaseCalibrationSettings: 要求 => {
            if (衝突) {
                throw 誤り('Conflict', '別の人が変えました。');
            }
            assert.equal(typeof 要求.maximumLowMemoryDelayPercent, 'number');
            return 今 = { ...今, revision: 今.revision + 1, maximumLowMemoryDelayPercent: 要求.maximumLowMemoryDelayPercent, automaticCalibration: 要求.automaticCalibration ?? 今.automaticCalibration };
        }
    });
    const 保存 = async 名 => { await 場所.全部.find(子 => 子.種類 === 'button' && 子.title === 名).処理.click(); await 待つ(); };
    印(場所, '空き時間に自動校正する').checked = false;
    印(場所, '許す遅れ (%)').value = '7';
    await 保存('自動校正の設定を保存');
    assert.deepEqual([記録.at(-1)[1].maximumLowMemoryDelayPercent, 記録.at(-1)[1].automaticCalibration], [0, false]);
    assert.equal(印(場所, '許す遅れ (%)').value, '7');
    const 前 = 記録.length;
    await 操作.状態が変わった();
    assert.equal(記録.length, 前, '保存していない入力があるときは読み直さない');
    印(場所, '許す遅れ (%)').value = '';
    await 保存('許す遅れを保存');
    assert.deepEqual([記録.at(-1)[1].maximumLowMemoryDelayPercent, 記録.at(-1)[1].automaticCalibration], [0, null]);
    印(場所, '許す遅れ (%)').value = '-1';
    const 数 = 記録.length;
    await 保存('許す遅れを保存');
    assert.equal(記録.length, 数);
    印(場所, '許す遅れ (%)').value = '3';
    衝突 = true;
    const { エラーの出し方 } = await import('./ui/dom.js');
    const 窓 = [];
    エラーの出し方(async (文, 操作々) => { 窓.push([文, 操作々]); return 0; });
    await 保存('許す遅れを保存');
    エラーの出し方(undefined);
    assert.deepEqual(窓, [['別の人が変えました。', ['最新の設定を読む']]]);
    assert.equal(記録.at(-1)[0], 'readDatabaseCalibrationSettings');
});

test('影響の表は、割合を百分率で、大きい順に出し、値の無い組を推定と呼ばない', async () => {
    const { 影響の行々 } = await import('./ui/views/physical.js');
    const 組 = (bandwidthLoss, 追加 = {}) => ({ route: { source: 'a', destination: 'b' }, concurrent: { source: 'c', destination: 'd' }, bandwidthLoss, latencyIncrease: null, bandwidthError: null, samples: 0, measured: false, ...追加 });
    const 行々 = 影響の行々([組(null), 組(0.1, { bandwidthError: 0.04 }), 組(0.25126, { measured: true, samples: 6 })]);
    assert.deepEqual(行々.map(行 => 行.減り), [25.1, 10, '']);
    assert.deepEqual(行々.map(行 => 行.根拠), ['実測 6 回', '推定（誤差 ±4%）', '判定保留']);
});

test('CPU の組は、コアの代表を先にして、重ねずに全部を測る', async () => {
    const { 組の順 } = await import('./ui/estimate.js');
    const 組々 = 組の順(PC().lanes, 番号々(4));
    assert.deepEqual(組々[0], ['0,0', '0,2']);
    assert.equal(new Set(組々.map(組 => [...組].sort().join())).size, 6);
    assert.equal(組々.length, 6);
    assert.deepEqual(組の順(PC().lanes, ['0,1']), []);
});

test('輪と格子の形だけを、つながりとして推定する', async () => {
    const { 接続の形, つながりの推定 } = await import('./ui/estimate.js');
    const 輪 = 数 => Array.from({ length: 数 }, (_, 番号) => new Set([(番号 + 1) % 数, (番号 + 数 - 1) % 数]));
    assert.equal(接続の形(輪(6)), 'リング');
    assert.equal(接続の形(輪(4)), null);
    const 格子 = Array.from({ length: 6 }, (_, 番号) => new Set([番号 % 3 > 0 && 番号 - 1, 番号 % 3 < 2 && 番号 + 1, 番号 > 2 && 番号 - 3, 番号 < 3 && 番号 + 3].filter(値 => 値 !== false)));
    assert.match(接続の形(格子), /^メッシュ (2×3|3×2)$/);
    const 代表 = 番号々(6);
    const 結果 = 参考 => new Map(代表.flatMap((一, 左) => 代表.slice(左 + 1).map((二, 差) => {
        const 離れ = Math.min(差 + 1, 5 - 差);
        return [[一, 二].sort().join('\n'), { roundTripNanoseconds: 離れ * 50, latencyWindow: { ...窓, provisional: 参考 } }];
    })));
    assert.match(つながりの推定(代表, 結果(false)), /^確定: リング/);
    assert.match(つながりの推定(代表, 結果(true)), /^暫定: リング/);
    assert.match(つながりの推定(代表, new Map()), /^判定保留/);
});

test('有効容量は、2つの測り方で一致したときだけ確定と呼ぶ', async () => {
    const { 有効容量 } = await import('./ui/estimate.js');
    const 点々 = (trial, 値々) => [50, 80, 90, 110, 120, 160].map((比, 番号) => ({ 比, trial, bytes: 比 * 10000, 値: 値々[番号], 参考: false, 詳細: false }));
    const 上がる = [4, 4, 4, 9, 10, 10];
    assert.deepEqual(有効容量([...点々(0, 上がる), ...点々(1, 上がる)], 'L2 共有'), { 下: 900000, 上: 1100000, 確度: '確定' });
    assert.equal(有効容量(点々(0, 上がる), 'L2 共有').確度, '暫定');
    assert.equal(有効容量([...点々(0, [4, 4, 4, 4, 4, 4]), ...点々(1, [4, 4, 4, 4, 4, 4])], 'L2 共有'), null);
});

test('保存先の比較は、1回目と2回目以降を分けてまとめる', async () => {
    const { 配置比較の要約 } = await import('./ui/views/physical.js');
    const 回 = (candidate, iteration, readMilliseconds) => ({ candidate, iteration, readMilliseconds });
    const [初回, 後] = 配置比較の要約({ trials: [回(false, 0, 100), 回(false, 1, 10), 回(false, 2, 20), 回(false, 3, 12), 回(true, 0, 50), 回(true, 1, 6), 回(true, 2, 6), 回(true, 3, 9)] });
    assert.deepEqual([初回.今, 初回.先, 初回.差], [100, 50, '-50 %']);
    assert.deepEqual([後.今, 後.先, 後.差], [12, 6, '-50 %']);
});

test('物理構成: 影響の調査は探索完了まで続き、キャッシュは途中と試料不足を取り直す', async () => {
    const 状態々 = ['保存済み', '計測済み', '計測済み', '探索完了', '計測済み'];
    let 試し = 0;
    const { 場所, 記録, 操作 } = await 開く('physical', '物理構成', {
        readPhysicalHost: () => PC(), readStoreMoves: () => [],
        surveyPhysicalInterference: () => ({ state: 状態々.shift(), processors: 4, cpuProfiles: 1, baselines: 1, baselineTotal: 1, comparisons: 0, validated: 0, medianBandwidthError: null, p90BandwidthError: null, missedSevereCases: 0, severeValidationCases: 0, estimates: [] }),
        measurePhysicalCache: 要求 => {
            const state = 要求.bytes !== 16384 ? 'Insufficient' : ['Preparing', 'Insufficient', 'Measured'][試し++] ?? 'Measured';
            return { processor: 要求.processor, bytes: 要求.bytes, instructions: false, nanosecondsPerStep: state === 'Measured' ? 5 : null, state, effectiveBytesPerSecond: null, accessBytes: null, window: 窓 };
        }
    });
    await 押す(場所, '論理 CPU 0,0');
    await 押す(場所, '論理 CPU 0,2');
    await 押す(場所, 'ほかの通信の影響を調べる');
    await 待つ(500);
    assert.deepEqual(記録.filter(([名]) => 名 === 'surveyPhysicalInterference').map(([, 値]) => 値.steps), [0, 8, 8, 8]);
    assert.match(場所.文, /状態: 探索完了/);
    await 押す(場所, 'キャッシュの速さを測る');
    await 待つ(100);
    const 回々 = 記録.filter(([名]) => 名 === 'measurePhysicalCache').map(([, 値]) => 値.bytes);
    assert.equal(回々.filter(bytes => bytes === 16384).length, 3);
    // 試料が足りない点は1回だけ取り直し、それでも足りなければ、測れなかったと書く。
    assert.ok([...new Set(回々)].filter(bytes => bytes !== 16384).every(bytes => 回々.filter(別 => 別 === bytes).length === 2));
    assert.match(場所.文, /測れなかった大きさがあります/);
    操作.片付ける();
});

test('物理構成: 移すと比べるを別々に止め、失敗を隠さず、移動が終わると保存先を読み直す', async () => {
    let 移動 = [];
    let 失敗 = true;
    const { 場所, 記録, 操作 } = await 開く('physical', '物理構成', {
        readPhysicalHost: () => PC(), storePlacementComparison: () => ({ comparison: null }),
        readStoreMoves: () => {
            if (失敗) {
                throw 誤り('Busy', '混んでいます');
            }
            return 移動;
        }
    });
    assert.match(場所.文, /表の移動の状況を読めません: 混んでいます/);
    await 押す(場所, '別のディスクと比べる・移す');
    assert.equal(釦(場所, '読む速さを比べる').disabled, true);
    assert.equal(釦(場所, '移す').disabled, false);
    assert.match(場所.文, /比べられません。移動先に/);
    失敗 = false;
    移動 = [{ id: 'm', databaseId: '1', table: 'Items', sourceVolume: 'C:\\', destinationVolume: 'D:\\', state: 'Pending', error: null, measurement: null }];
    await 操作.状態が変わった();
    assert.match(場所.文, /受付済み/);
    assert.ok(!場所.全部.some(子 => 子.文 === '別のディスクと比べる・移す'), '移動中の DB の表は押せない');
    const 前 = 記録.filter(([名]) => 名 === 'readPhysicalHost').length;
    移動 = [{ ...移動[0], state: 'Succeeded' }];
    await 待つ(2600);
    assert.equal(記録.filter(([名]) => 名 === 'readPhysicalHost').length, 前 + 1);
    操作.片付ける();
});

const 種々 = { schemas: () => ({ items: [{ name: 'dbo' }] }), objects: () => ({ items: [{ id: 'v', schema: 'dbo', name: 'V', kind: 'View' }, { id: 'f', schema: 'dbo', name: 'F', kind: 'TableFunction' }] }), objectDetails: ({ objectId }) => ({ parameters: objectId === 'f' ? [{ name: 'x', type: 'int' }] : [], columns: [] }) };
test('計測: 引数のある対象では校正を押せず、結果は番号ではなく方式の名で出す', async () => {
    const 回 = (mode, route) => [0, 1, 2].map(iteration => ({ mode, route, iteration, milliseconds: iteration === 0 ? 99 : 10, threadAllocatedBytes: 1 }));
    const { 場所, 記録 } = await 開く('observe', '計測', {
        ...種々, queryPlans: () => ({ artifactHash: 'h' }),
        executeObject: () => ({ version: 1, value: { operators: [{ operatorId: 2, calibrationId: 'c', comparison: { rows: 5, trials: [...回(1, 4), ...回(2, 2)] } }, { operatorId: 3, calibrationId: null, unavailableReason: 'TimeLimit', comparison: null }] } })
    });
    await 押す(場所, '結合方式を校正');
    assert.equal(記録.at(-1)[1].calibrate, true);
    assert.match(場所.文, /結合 2: 校正しました/);
    assert.match(場所.文, /主キー探索/);
    assert.match(場所.文, /制限時間の中で測り終わりませんでした/);
    const 欄 = 印(場所, '調べるビューまたは関数');
    欄.value = '1';
    await 欄.処理.change();
    assert.equal(釦(場所, '結合方式を校正').disabled, true);
    assert.match(釦(場所, '結合方式を校正').title, /引数のない対象だけ/);
});

test('実測は、同じコードから作った計画の処理にだけ重ねる', async () => {
    const { 実測を重ねる } = await import('./ui/views/plan.js');
    const callSite = { path: 'Q.cs', start: 1, length: 2, caller: 'm' };
    const 計画 = { methodKey: 'M', sourceHash: 's', generatedBodyHash: 'g', callSite, edges: null, nodes: [['a', 'Fragment', 'Items'], ['w', 'PipelineStage', 'Where']].map(([id, kind, label]) => ({ id, kind, label, inputs: [], layer: 'Selected', properties: {} })) };
    const 区間 = (nodeId, 追加 = {}) => ({ target: { methodKey: 'M', sourceHash: 's', generatedBodyHash: 'g', callSite, nodeId, ...追加 }, startTimestamp: 0, endTimestamp: 5000, inputCount: 9, outputCount: 3, inputCountKnown: true, outputCountKnown: true });
    const 計測 = 区間々 => ({ queryStartedTimestamp: 0, stopwatchFrequency: 1e6, regions: 区間々 });
    const 文々 = 実測を重ねる(計画, 計測([{ ...区間('a'), whereCounts: [{ nodeId: 'w', inputCount: 9, outputCount: 3 }] }]));
    assert.match(文々.get('a'), /^実測 5 ms・出力 3$/);
    assert.match(文々.get('w'), /9 → 3 行/);
    assert.equal(実測を重ねる(計画, 計測([区間('a', { generatedBodyHash: '別' })])).size, 0);
});

test('操作の失敗は窓で出し、読みの失敗は、中身があるときだけ隅に重ねる', async () => {
    const { 作業欄, エラーの出し方, ソースの開き方 } = await import('./ui/dom.js');
    const 窓 = [];
    const 開いた = [];
    let 答え = null;
    エラーの出し方(async (文, 操作々) => { 窓.push([文, 操作々]); return 答え; });
    ソースの開き方(場所 => 開いた.push(場所.file));
    const 作業 = 作業欄();
    const 失敗する = (code, message) => async () => { throw 誤り(code, message); };
    const 重なる = () => 作業.場所.子.length === 1 && 作業.場所.子[0].組.has('浮く');

    // まだ何も出していない画面では、読めなかった理由を本文の代わりに出す。
    assert.equal(await 作業.実行('読む', 失敗する('Stopped', '止まっています'), { 読み: true }), undefined);
    assert.ok(作業.場所.子[0].組.has('停止') && !重なる() && 窓.length === 0);
    await 作業.実行('読む', async () => 1, { 読み: true });
    await 作業.実行('読む', 失敗する('Stopped', '止まっています'), { 読み: true });
    assert.ok(重なる() && 作業.場所.子[0].組.has('停止') && 窓.length === 0);

    // 窓を閉じた後は、処理中とみなさず、画面にも何も残さない。
    let 後 = 0;
    答え = 1;
    await 作業.実行('保存', 失敗する('Conflict', '食い違い'), { 失敗: () => ({ 補足: '確かめてください。', 操作々: [{ 文: 'やめる', 処理() { } }, { 文: '読み直す', 処理: () => { 後++; assert.equal(作業.実行中, false); } }] }) });
    assert.deepEqual(窓.pop(), ['食い違い\n確かめてください。', ['やめる', '読み直す']]);
    assert.deepEqual([後, 作業.場所.子.length], [1, 0]);

    // ソースの誤りは窓から開ける。何件もあれば、窓を閉じた後も並べておく。
    答え = 0;
    const 行 = 番号 => `C:\\x\\Shop.Schema\\A.cs(${番号},5): error CS1002: ; が必要です`;
    await 作業.実行('公開', 失敗する('Error', 行(1)));
    assert.deepEqual([窓.pop()[1], 開いた, 作業.場所.子.length], [['ソースを開く'], ['A.cs'], 0]);
    await 作業.実行('公開', 失敗する('Error', 行(1) + '\n' + 行(2)));
    assert.equal(作業.場所.全部.filter(子 => 子.種類 === 'button').length, 2);

    // 注意と完了は隅に重ねる。窓を出せないときは、画面の中に出して失敗を隠さない。
    作業.知らせる('気をつけてください', '注意');
    assert.ok(重なる());
    作業.知らせる('終わりました', '良好');
    assert.ok(重なる());
    エラーの出し方(async () => { throw new Error('窓を出せません'); });
    await 作業.実行('保存', 失敗する('Error', '保存できません'));
    assert.match(作業.場所.文, /保存できません/);
    エラーの出し方(undefined);
    ソースの開き方(undefined);
});

test('まとめて測る: 書く場所を確かめてから順に測り、混んでいる間は待つか選べ、中止した続きから再開する', async t => {
    // 途中で不合格になっても、空くのを待つ繰り返しを残さない。
    t.after(() => { 混雑 = 0; });
    const 値 = value => ({ value, minimum: value, maximum: value, samples: 5, variationPercent: 1 });
    let 混雑 = Infinity;
    let 止める = true;
    const { 場所, 記録, 操作 } = await 開く('physical', '物理構成', {
        readPhysicalHost: () => PC(), readStoreMoves: () => [],
        measurePhysicalDisk: ({ volume, run }) => ({ volume, directory: volume + 'Seamless', bytes: 100, state: volume === 'D:\\' ? 'NoSpace' : run ? 'Measured' : 'Ready', hostCpuPercent: 1, sequentialBytesPerSecond: 値(1e9), randomNanoseconds: 値(1e5) }),
        measurePhysicalMemory: ({ processor, lowLoadOnly }) => lowLoadOnly && 混雑-- > 0 ? { processor, state: 'HostLoad', hostCpuPercent: 22 } : { processor, state: 'Measured', hostCpuPercent: 1, threads: 2, latencyNanoseconds: 値(80), singleBytesPerSecond: 値(1e10), totalBytesPerSecond: 値(5e10) },
        measurePhysicalCores: ({ source, destination }) => {
            if (止める) {
                throw 誤り('Busy', '別の計測が動いています');
            }
            return { sourceProcessor: source, destinationProcessor: destination, roundTripNanoseconds: 50, transferBytesPerSecond: 1e10, latencyWindow: 窓, bandwidthWindow: 窓 };
        }
    });
    document.body.showModal = () => { };
    仮の要素.prototype.showModal = function () { this.開いている = true; };
    仮の要素.prototype.close = function () { this.処理.close(); };
    仮の要素.prototype.focus = () => { };
    仮の要素.prototype.querySelector = function () { return this; };
    const まとめ = () => 場所.全部.find(子 => 子.種類 === 'button' && /^(まとめて測る|続きを測る)/.test(子.文));
    まとめ().処理.click();
    await 待つ();
    const 窓の中 = document.body.子.at(-1);
    assert.match(窓の中.文, /C:\\Seamless/);
    assert.match(窓の中.文, /D:\\Seamless（空きが少ないため、測りません）/);
    assert.ok(!記録.some(([名, 値]) => 名 === 'measurePhysicalDisk' && 値.run), '答える前には書かない');
    await 押す(窓の中, '測る');
    await 待つ(50);
    assert.match(場所.文, /CPU を 22% 使っています。15% 以下になるのを待っています/);
    assert.ok(!記録.some(([名, 値]) => 名 === 'measurePhysicalDisk' && 値.run), '混んでいる間は進まない');
    assert.doesNotMatch(場所.文, /メモリの速さを測っています/, '待っている間は、測っているとは出さない');
    // 空くまで待てない PC でも、選べば先へ進める。
    await 押す(場所, '待たずに測る（混んでいる間の値は「暫定」）');
    await 待つ(1700);
    assert.doesNotMatch(場所.文, /待っています/);
    assert.deepEqual(記録.filter(([名]) => 名 === 'measurePhysicalMemory').map(([, 値]) => 値.lowLoadOnly), [true, false]);
    assert.deepEqual(記録.filter(([名, 値]) => 名 === 'measurePhysicalDisk' && 値.run).map(([, 値]) => 値.volume), ['C:\\']);
    assert.match(場所.文, /メモリの速さ（実測）/);
    assert.match(まとめ().文, /^続きを測る/);
    止める = false;
    まとめ().処理.click();
    await 待つ(100);
    assert.equal(記録.filter(([名]) => 名 === 'measurePhysicalMemory').length, 2, '測り終えた物は測り直さない');
    assert.match(まとめ().文, /全部測りました/);
    assert.equal(まとめ().disabled, true);
    操作.片付ける();
});

test('線の太さは流れた量で決め、記録が途中までの量は「以上」にする', async () => {
    const { 太さ } = await import('./ui/layout.js');
    const { 流れた量, 増えた節 } = await import('./ui/views/plan.js');
    assert.deepEqual([太さ(0, 10), 太さ(10, 10), 太さ(5, 10)], [1.5, 9, 5.5]);
    const 流れ = [{ nodeId: 'b', complete: false, incoming: [{ sourceNodeId: 'a', ticks: [1, 2, 3] }] }];
    assert.deepEqual(流れた量(流れ, {}, 2, false).get('a\nb'), { 値: 2, 以上: false, 文: '2 行' });
    assert.equal(流れた量(流れ, {}, 9, true).get('a\nb').文, '3 行以上');
    assert.equal(流れた量(流れ, { b: { incoming: { a: 500 } } }, 9, true).get('a\nb').文, '500 行');
    const 節 = (Id, Label) => ({ Id, Kind: 'K', Label, Inputs: [] });
    assert.deepEqual([...増えた節({ Nodes: [節('1', 'Where')] }, { Nodes: [節('7', 'Where'), 節('8', 'Where')] })], ['8']);
});

test('実行履歴の記録は、その版の計画の図で再生し、計画が無ければ理由を出す', async () => {
    const { 履歴の再生 } = await import('./ui/views/plan.js');
    const 節 = (id, inputs) => ({ id, kind: 'Fragment', label: id, inputs, layer: 'Selected', properties: {} });
    const 選択 = { planKeys: ['p'], plans: [{ methodKey: 'N.T.M()', nodes: [節('a', []), 節('b', ['a'])], edges: null }] };
    const 観測 = { elapsed: '00:00:00.0010000', replay: { outputTicks: [5000], complete: true, operatorFlows: [{ planKey: 'p', nodeId: 'b', inputTicks: [], outputTicks: [5000], complete: true, incoming: [{ sourceNodeId: 'a', ticks: [4000] }] }] } };
    const 画面 = new 仮の要素('div');
    画面.append(...[履歴の再生(観測, 選択)].flat());
    assert.match(画面.文, /行の流れ/);
    assert.match(画面.文, /結果 1 行/);
    assert.match(履歴の再生(観測, undefined).文, /版の計画が読めない/);
    assert.match(履歴の再生({ elapsed: 観測.elapsed }).文, /記録はありません/);
});

test('長い処理は、Server の工程から割合と残り時間を出す', async () => {
    const { 残り秒 } = await import('./ui/layout.js');
    const { 工程を示す } = await import('./ui/dom.js');
    const 時 = 秒 => new Date(秒 * 1000).toISOString();
    const 工程 = (name, 追加) => ({ name, heavy: true, doneUnits: 0, totalUnits: 0, unitName: null, startedAt: null, finishedAt: null, ...追加 });
    const 記録 = { at: 時(20), steps: [工程('確認', { startedAt: 時(0), finishedAt: 時(10) }), 工程('写し', { startedAt: 時(10), unitName: 'files', doneUnits: 5, totalUnits: 15 }), 工程('検査')] };
    assert.equal(残り秒(記録), 10 / 0.5 + 10);
    assert.equal(残り秒({ at: 時(11), steps: [工程('写し', { startedAt: 時(10) })] }), null);
    const 画面 = new 仮の要素('div');
    画面.append(...工程を示す(記録).filter(Boolean));
    assert.match(画面.文, /2\/3 写し/);
    assert.match(画面.文, /5 \/ 15/);
    assert.match(画面.文, /残り約 30 秒/);
    assert.equal(工程を示す({ at: 時(1), steps: [] }), null);
});

test('取り込みは、途中で止める操作と、止まった後の選び方を段階に合わせて出す', async () => {
    const { 取り込みの状況 } = await import('./ui/views/transfer.js');
    const 選んだ = [];
    const 出す = 状況 => {
        const 画面 = new 仮の要素('div');
        画面.append(...取り込みの状況({ table: null, rows: 0, totalRows: 7, violations: [], ...状況 }, 値 => 選んだ.push(値)).flat().filter(Boolean));
        return 画面;
    };
    const 釦々 = 画面 => 画面.全部.filter(子 => 子.種類 === 'button');
    assert.deepEqual(釦々(出す({ phase: 'Capturing' })).map(釦 => 釦.文), ['ここで読むのを止める']);
    assert.equal(釦々(出す({ phase: 'Publishing' })).length, 0);
    const 止まった = 出す({ phase: 'Paused' });
    assert.match(止まった.文, /ここまでに取り込んだ行：7 行/);
    const 壊れた = 出す({ phase: 'ForeignKeyViolations', violations: [{ schema: 'dbo', table: 'T', name: 'FK_T', rows: 3 }] });
    assert.match(壊れた.文, /FK_T/);
    for (const 釦 of [...釦々(止まった), ...釦々(壊れた)]) {
        釦.処理.click?.({ currentTarget: 釦, preventDefault() { }, stopPropagation() { } });
    }
    assert.deepEqual(選んだ, [1, 2, 3, 2]);
});

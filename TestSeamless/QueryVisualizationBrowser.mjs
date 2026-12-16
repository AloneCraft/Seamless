import { openPlanTarget, statistic, openMeasurement, runMeasurement, queryRows, selectPlanMode, verifyPlanRoundTrip } from './ManagerPlanDisplay.mjs';
import { createRequire } from 'node:module';
import { readFile, mkdir, writeFile, stat } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { performance } from 'node:perf_hooks';
import { createHash } from 'node:crypto';

const [proofDirectory, artifactDirectory, playwrightEntry, phase = 'all'] = process.argv.slice(2);
const phases = ['all', 'connect', 'language', 'profile', 'heat', 'heat-history', 'restore', 'stage-support', 'replay', 'objects', 'additions',
    'plans', 'generated', 'queries', 'history', 'management-read', 'settings-write', 'settings-read', 'trace-overview', 'trace'];
if (!phases.includes(phase)) throw new Error(`Unknown visualization phase: ${phase}`);
const harnessSha256 = createHash('sha256').update(await readFile(new URL(import.meta.url))).digest('hex').toUpperCase();
const require = createRequire(playwrightEntry);
const { chromium } = require(playwrightEntry);
await mkdir(artifactDirectory, { recursive: true });
const browser = await chromium.connectOverCDP(process.env.SEAMLESS_VISUAL_CDP_URL ?? 'http://127.0.0.1:9231');
const context = browser.contexts()[0];
const page = context.pages()[0] ?? await context.newPage();
await page.setViewportSize({ width: 1500, height: 1080 });
const observations = [];
let languageSession;
const expect = (condition, name) => { if (!condition) throw new Error(name); };
async function openQuery(id = 'ItemList') {
    const active = await openPlanTarget(page, id);
    await active.getByRole('tab', { name: 'データ', exact: true }).click();
    const result = active.getByRole('region', { name: '問い合わせの実行', exact: true });
    await result.waitFor();
    return result;
}
async function verifyDisplayedPlan(id) {
    await page.locator(`[data-対象-id="query:${id}"][data-選択中="true"]:visible`).waitFor();
    const active = page.locator('.対象文書:visible');
    await active.locator('.計画表示切替:visible').getByText('公開版 v1', { exact: true }).waitFor();
    const source = active.locator('[data-plan-code-side="original"]:visible [data-plan-code]').first();
    await source.waitFor();
    expect((await source.textContent()).replace(/\s+/g, '').includes('PlanHelpers.' + id.split('.').at(-1) + '('), `Bound method for ${id}`);
}
async function selectViewProjection(graph) {
    // 大きな計画は全体表示で SVG の簡略ノードになる。元の呼び出しを選んで詳細表示に移る。
    const original = graph.locator('[data-ノード-id][aria-label^="Select、"]').first();
    const nodeId = await original.getAttribute('data-ノード-id');
    await original.click();
    const zoom = graph.locator('[data-graph-zoom-range]');
    await zoom.press('End');
    const node = graph.locator(`button[data-ノード-id="${nodeId}"]`);
    await node.waitFor();
    return node;
}
async function openPlan() {
    const active = page.locator('.対象文書:visible');
    await active.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/ }).click();
    // 表示方式は文書間で共有される。直前のガント表示などから処理の流れを選ぶ。
    await selectPlanMode(active.locator('.実行計画領域:visible'), 'DAG');
    const live = active.getByRole('region', { name: '実行計画グラフ', exact: true }).first();
    await live.waitFor({ timeout: 30000 }); return live;
}
async function waitForEventHandlers(selector, required, name) {
    const session = await context.newCDPSession(page);
    const started = performance.now();
    try {
        while (performance.now() - started < 30000) {
            const { result } = await session.send('Runtime.evaluate', { expression: `document.querySelector(${JSON.stringify(selector)})`, objectGroup: 'seamless-owned-hydration' });
            try {
                if (result.objectId) {
                    const { listeners } = await session.send('DOMDebugger.getEventListeners', { objectId: result.objectId });
                    const ready = required.every(handler => listeners.some(value => value.type === handler.type && (handler.useCapture === undefined || value.useCapture === handler.useCapture)));
                    if (ready) return { initialized: name, waitedMilliseconds: performance.now() - started, observedHandlers: required };
                }
            } finally { await session.send('Runtime.releaseObjectGroup', { objectGroup: 'seamless-owned-hydration' }); }
            // OnAfterRenderからの登録という完了条件を照会する間隔。操作の再送は行わない。
            await new Promise(resolve => setTimeout(resolve, 100));
        }
        throw new Error(`${name} handlers were not registered within 30 seconds.`);
    } finally { await session.detach(); }
}
async function waitForInteractiveWorkspace() {
    return waitForEventHandlers('.管理ワークスペース', [{ type: 'pointerdown' }, { type: 'click', useCapture: true }, { type: 'keydown' }], 'interactive-workspace');
}
async function twoPaints() { await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))); }
async function metricSnapshot(session) {
    const [{ metrics }, dom] = await Promise.all([session.send('Performance.getMetrics'), session.send('Memory.getDOMCounters')]);
    const names = ['JSHeapUsedSize', 'JSHeapTotalSize', 'LayoutDuration', 'RecalcStyleDuration', 'TaskDuration'];
    return { ...Object.fromEntries(metrics.filter(value => names.includes(value.name)).map(value => [value.name, value.value])), dom };
}
async function selectHistoryRecord(startedAt) {
    await page.getByRole('tab', { name: '実行履歴', exact: true }).click();
    const history = page.getByRole('region', { name: 'クエリの実績履歴', exact: true });
    await history.waitFor();
    // 履歴writerの非同期確定を通常の更新操作で照会する。完了時刻を固定しない。
    await page.waitForFunction(time => {
        const region = document.querySelector('.実績履歴');
        if ([...region?.querySelectorAll('tbody button') ?? []].some(button => button.textContent.trim() === time)) return true;
        const refresh = [...region?.querySelectorAll('button') ?? []].find(button => button.textContent.includes('履歴を更新'));
        if (refresh && !refresh.disabled) refresh.click();
        return false;
    }, startedAt, { timeout: 30000, polling: 500 });
    const button = history.getByRole('button', { name: startedAt, exact: true });
    expect(await button.count() === 1, 'Unique execution start in persisted history');
    const row = button.locator('..').locator('..');
    const cells = await row.locator('td').allTextContents();
    await button.click();
    await page.getByRole('region', { name: '実行計画グラフ', exact: true }).first().waitFor();
    return cells.map(value => value.trim());
}
try {
    if (process.env.SEAMLESS_VISUAL_LANGUAGE) {
        const language = process.env.SEAMLESS_VISUAL_LANGUAGE;
        expect(['ja-JP', 'en-US'].includes(language), 'Explicit supported test language');
        languageSession = await context.newCDPSession(page);
        const userAgent = await page.evaluate(() => navigator.userAgent);
        await languageSession.send('Emulation.setUserAgentOverride', { userAgent, acceptLanguage: language });
        observations.push({ explicitBrowserLanguage: language });
    }
    if (process.env.SEAMLESS_VISUAL_RESET_PAGE === '1') {
        await page.reload({ waitUntil: 'domcontentloaded' });
        observations.push({ reloadedOwnedFixture: true });
    }
    if (phase === 'connect' || phase === 'all') {
        const deadline = Date.now() + 150000;
        let launch, ready;
        while (Date.now() < deadline) {
            try {
                if (process.env.SEAMLESS_VISUAL_LAUNCH_FILE) {
                    const file = process.env.SEAMLESS_VISUAL_LAUNCH_FILE;
                    const modified = (await stat(file)).mtimeMs;
                    expect(modified <= Date.now() && Date.now() - modified < 60000, 'Fresh CLI owner launch file');
                    launch = { url: await readFile(file, 'utf8') };
                } else {
                    launch = JSON.parse(await readFile(path.join(proofDirectory, 'private-launch.json'), 'utf8'));
                }
                ready = JSON.parse(await readFile(path.join(proofDirectory, 'ready.json'), 'utf8'));
                break;
            } catch { await new Promise(resolve => setTimeout(resolve, 250)); }
        }
        expect(launch && ready, 'Host readiness');
        if (!process.env.SEAMLESS_VISUAL_LAUNCH_FILE) expect(Date.parse(launch.expiresAt) > Date.now(), 'Launch capability lifetime');
        expect(new URL(launch.url, ready.origin).origin === new URL(ready.origin).origin, 'Owner launch targets the owned host');
        await page.goto(new URL(launch.url, ready.origin).href, { waitUntil: 'domcontentloaded' });
        await page.locator('aside').getByText(process.env.SEAMLESS_VISUAL_DATABASE ?? 'VisualPlanDemo', { exact: true }).waitFor({ timeout: 30000 });
        observations.push({ connected: true, serverPid: ready.pid, browserVersion: browser.version(), browserUserAgent: await page.evaluate(() => navigator.userAgent) });
    }
    observations.push(await waitForInteractiveWorkspace());
    if (phase === 'language') {
        const english = process.env.SEAMLESS_VISUAL_LANGUAGE === 'en-US';
        const language = await page.evaluate(() => ({ preferred: navigator.languages[0], document: document.documentElement.lang }));
        expect(language.preferred === process.env.SEAMLESS_VISUAL_LANGUAGE && language.document === (english ? 'en' : 'ja'), 'The Manager follows the browser language');
        await page.getByRole('navigation', { name: english ? 'Databases' : 'データベース', exact: true }).locator('[data-対象-id^="db:"]').first().click();
        const information = page.getByRole('region', { name: english ? 'Database information' : 'DB情報', exact: true });
        await information.waitFor();
        const version = await information.locator('dt').filter({ hasText: english ? /^Published version$/ : /^公開版$/ }).evaluate(element => element.nextElementSibling.textContent.trim());
        expect(version === 'v1', 'Published version is rendered as a value');
        expect(await information.locator('dt').filter({ hasText: english ? /^Draft$/ : /^下書き$/ }).count() === 1, 'Draft label is localized');
        expect(!(await information.innerText()).includes('v@'), 'No raw Razor expression is displayed');
        await page.screenshot({ path: path.join(artifactDirectory, 'manager-language.png'), fullPage: true });
        observations.push({ browserLanguage: language, publishedVersion: version, localizedDraft: true });
    }
    if (phase === 'profile') {
        const module = await import(pathToFileURL(path.resolve('TestSeamless/ManagerProfileDom.mjs')).href);
        observations.push({ profileHarnessSha256: createHash('sha256').update(await readFile('TestSeamless/ManagerProfileDom.mjs')).digest('hex').toUpperCase() });
        observations.push(await module.verifyNodeProfile(page, { artifactDirectory, proofDirectory }));
    }
    if (phase === 'heat') {
        const module = await import(pathToFileURL(path.resolve('TestSeamless/ManagerResourceHeatDom.mjs')).href);
        observations.push({ heatHarnessSha256: createHash('sha256').update(await readFile('TestSeamless/ManagerResourceHeatDom.mjs')).digest('hex').toUpperCase() });
        observations.push(await module.verifyResourceHeat(page, { artifactDirectory }));
    }
    if (phase === 'heat-history') {
        const module = await import(pathToFileURL(path.resolve('TestSeamless/ManagerResourceHeatDom.mjs')).href);
        observations.push(await module.verifyResourceHeatHistory(page, { artifactDirectory, snapshotPath: process.env.SEAMLESS_VISUAL_HEAT_SOURCE }));
    }
    if (phase === 'restore') {
        const { verifyManagerDocumentRestoration } = await import('./ManagerDocumentRestoreDom.mjs');
        const asset = 'browser-state.js';
        const source = path.resolve('Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components', asset);
        const assetHashes = { [asset]: createHash('sha256').update(await readFile(source)).digest('hex') };
        observations.push(await verifyManagerDocumentRestoration(page, { artifactDirectory, assetHashes }));
    }
    if (phase === 'stage-support') {
        const { verifyStageSupport } = await import('./ManagerObjectDocumentsDom.mjs');
        observations.push(await verifyStageSupport(page));
    }
    if (phase === 'replay') {
        const { verifyStageReplayVisibility } = await import('./ManagerObjectDocumentsDom.mjs');
        observations.push(await verifyStageReplayVisibility(page));
    }
    if (phase === 'objects') {
        const module = await import(pathToFileURL(path.resolve('TestSeamless/ManagerObjectDocumentsDom.mjs')).href);
        observations.push({ objectHarnessSha256: createHash('sha256').update(await readFile('TestSeamless/ManagerObjectDocumentsDom.mjs')).digest('hex').toUpperCase() });
        observations.push(await module.verifyObjectDocuments(page, { artifactDirectory }));
    }
    if (phase === 'plans' || phase === 'all') {
        const results = await openQuery('ItemList');
        await results.waitFor();
        await openMeasurement(results, 'Summary');
        await runMeasurement(results, 'ビュー');
        const rows = await queryRows(results);
        expect(rows.length === 2 && rows.every(row => ['1', '2'].includes(row[0])), 'Actual view cells and row count');
        observations.push({ view: 'ItemList', rows });
        await page.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/ }).click();
        const plan = page.locator('.実行計画領域:visible');
        const modes = plan.locator('.計画表示切替');
        await selectPlanMode(plan, 'DAG');
        const graph = plan.getByRole('region', { name: '実行計画グラフ', exact: true });
        await graph.waitFor({ timeout: 30000 });
        const graphStyles = await page.evaluate(async () => {
            const link = document.querySelector('link[href*="execution-plan.css"]');
            if (!link) return { status: 0 };
            const response = await fetch(link.href);
            return { status: response.status, loaded: !!link.sheet };
        });
        expect(graphStyles.status === 200 && graphStyles.loaded, 'Graph stylesheet is served under the Manager base path');
        const node = await selectViewProjection(graph);
        const nodeStyle = await node.evaluate(element => {
            const style = getComputedStyle(element);
            return { background: style.backgroundColor, border: parseFloat(style.borderTopWidth) };
        });
        expect(nodeStyle.background !== 'rgba(0, 0, 0, 0)' && nodeStyle.border > 0, 'Node boxes survive the shared button reset');
        expect(await graph.count() === 1, 'One integrated call-site graph');
        expect(await graph.getByRole('button', { name: '表示用Result', exact: true }).count() === 1, 'One display Result');
        expect(await modes.locator('[data-表示方式]').count() === 5, 'DAG, Sankey, Gantt, Heat and tree remain available');
        const scale = await verifyPlanRoundTrip(plan, graph, node);
        const sourcePath = await graph.locator('.計画グラフソース code').innerText();
        expect(sourcePath === 'Queries/ItemList.cs', 'The selected node identifies the saved query source');
        expect(await plan.locator('a[download], input[type=file]').count() === 0, 'Individual plans have no file actions');
        observations.push({ displayedGraphs: await graph.count(), displayResult: 1, sourceMapped: true, sourcePath, retainedScale: scale });
        await page.screenshot({ path: path.join(artifactDirectory, 'query-plan.png'), fullPage: true });
        // 計画へポインターを移してから選択済みの行中央に戻っても、削除予定に変わらない。
        const search = graph.getByRole('searchbox', { name: 'ノードを検索' });
        const matches = graph.getByRole('button', { name: /次の一致/ }).locator('span');
        const selected = graph.locator('[data-選択中="true"][data-ノード-id]');
        const initial = await selected.getAttribute('data-ノード-id');
        await search.fill('generated:');
        await matches.filter({ hasText: /^[1-9]/ }).waitFor();
        await search.dispatchEvent('keydown', { key: 'Enter', code: 'Enter', isComposing: true, bubbles: true });
        await search.fill('');
        await matches.filter({ hasText: /^0$/ }).waitFor();
        expect(await selected.getAttribute('data-ノード-id') === initial, 'IME confirmation keeps the selected node');
        await search.fill('generated:');
        await matches.filter({ hasText: /^[1-9]/ }).waitFor();
        await search.press('Enter');
        const hit = graph.locator('[data-選択中="true"][data-ノード-id^="generated:"]');
        const first = await hit.getAttribute('data-ノード-id');
        expect(await search.evaluate(input => input === document.activeElement), 'Enter retains search focus');
        await page.keyboard.press('Enter');
        await graph.locator(`[data-選択中="true"][data-ノード-id^="generated:"]:not([data-ノード-id="${first}"])`).waitFor();
        await search.fill('');
        await matches.filter({ hasText: /^0$/ }).waitFor();
        await search.hover();
        const again = await openQuery('ItemList');
        expect(JSON.stringify(await queryRows(again)) === JSON.stringify(rows), 'Reselecting a view keeps the displayed rows');
        expect(await page.locator('[data-対象-id="query:ItemList"] del').count() === 0, 'Reselecting a view never schedules removal');
    }
    if (phase === 'generated') {
        const proof = JSON.parse(await readFile(path.join(proofDirectory, 'proof.json'), 'utf8'));
        for (const id of ['ItemList', 'dbo0.Amount', 'dbo1.OrderTotals']) {
            const result = await openQuery(id);
            await result.locator('[data-query-run]:enabled').waitFor();
            const view = id !== 'dbo0.Amount';
            if (view) {
                await openMeasurement(result, 'Summary');
                await runMeasurement(result, 'ビュー');
            }
            const executionId = container => statistic(container.getByRole('region', { name: '実行の軽量実測', exact: true }), '実行ID');
            const priorRun = view ? await executionId(result) : null;
            const resultRowsBefore = view ? await queryRows(result) : [];
            const graph = await openPlan();
            const plan = page.locator('.実行計画領域:visible');
            const selected = plan.locator('[data-plan-code-side="selected"]:visible');
            const models = proof.cases.find(item => item.objectId === id).plan.selection.plans;
            const nodeCount = Number(await graph.getAttribute('data-モデルノード数'));
            const edgeCount = Number(await graph.getAttribute('data-モデル接続数'));
            const blocks = models.flatMap(model => model.generatedCode.blocks);
            const successors = models.flatMap(model => model.generatedCode.edges).filter(edge => edge.to !== null);
            expect(nodeCount >= blocks.length && edgeCount > 0 && successors.length > 0, `${id} unified graph includes generated control flow`);
            const backEdges = successors.filter(edge => edge.to <= edge.from).length;
            expect(backEdges > 0, `${id} exercises a generated loop`);
            expect(await graph.getByText('循環を含むため、一部の配置順序は未確定です。', { exact: true }).count() === 0, `${id} generated loops have a defined layout`);
            expect(models.length === 2, `${id} has both the entry and helper plan`);
            await selected.getByRole('button', { name: '生成原文を見る', exact: true }).click();
            await selected.getByRole('button', { name: '展開に戻る', exact: true }).waitFor();
            // 前の操作で拡大している場合も、画面外のブロックを描画してから選ぶ。
            await graph.getByRole('button', { name: '全体表示', exact: true }).click();
            for (const [index, model] of models.entries()) {
                const code = model.generatedCode;
                expect(code.status === 'Available' && code.blocks.length > 1 && code.edges.length > 0, `${id} bound CFG with successors`);
                const block = code.blocks.find(item => item.operations.some(op => op.length > 0));
                const nodeId = `generated:${index}:${block.id}`;
                await graph.locator(`[data-ノード-id="${nodeId}"]`).click();
                const span = selected.locator(`[data-plan-span-node="${nodeId}"]`);
                const originalBody = await span.locator('[data-plan-code]').textContent();
                const bodyHash = createHash('sha256').update(originalBody, 'utf8').digest('hex').toUpperCase();
                expect(bodyHash === code.bodyHash && originalBody === code.bodyText, `${id} block selects the exact published generated body`);
                const start = Number(await span.getAttribute('data-plan-span-start'));
                const length = Number(await span.getAttribute('data-plan-span-length'));
                const ops = [...block.operations, block.branchValue].filter(op => op?.length > 0);
                expect(start === Math.min(...ops.map(op => op.start)) && start + length === Math.max(...ops.map(op => op.start + op.length)), 'Highlighted range covers the block operations exactly');
                expect(length > 0 && start + length <= originalBody.length, 'Generated span stays in the verified source');
                observations.push({ objectId: id, nodeId, blocks: code.blocks.length, edges: code.edges.length, nodeCount, edgeCount, backEdges, bodyCharacters: originalBody.length, bodyHash, sourceSnippetCharacters: length, executionId: priorRun });
            }
            expect(await plan.locator('a[download], input[type=file]').count() === 0, 'Generated plans have no file actions');
            if (view) expect(await executionId(plan) === priorRun, 'Generated code selection preserves the measured plan identity');
            await page.screenshot({ path: path.join(artifactDirectory, `generated-${id}.png`), fullPage: true });
            await page.locator('.対象文書:visible').getByRole('tab', { name: 'データ', exact: true }).click();
            await result.waitFor();
            if (view) {
                // ビューはデータ欄に戻ると計測なしで自動再読込する。
                await result.locator('[data-query-run]:enabled').waitFor();
                expect(resultRowsBefore.length === 2 && JSON.stringify(await queryRows(result)) === JSON.stringify(resultRowsBefore), `${id} reload returns both original rows`);
                expect(await result.locator('.データ実行統計').count() === 0, 'Automatic reload clears previous measurements');
            } else {
                expect(await result.locator('output[aria-label="戻り値"], .データ実行統計').count() === 0, 'No implicit function execution');
            }
        }
    }

    if (phase === 'additions' || phase === 'all') {
        const module = await import(pathToFileURL(path.resolve('TestSeamless/ManagerContextualAddDom.mjs')).href);
        observations.push(await module.verifyManagerContextualAdditions(page, { databaseName: 'VisualPlanDemo', artifactDirectory }));
        const ime = await import(pathToFileURL(path.resolve('TestSeamless/ManagerImeDom.mjs')).href);
        const base = await page.locator('base').getAttribute('href');
        observations.push(await ime.verifyManagerIme(page, new URL('_content/Seamless.Management.Components/interaction.js', new URL(base, page.url())).href));
    }
    if (phase === 'queries') {
        await page.locator('aside [data-対象-id="db:visual-db"]').getByText('VisualPlanDemo', { exact: true }).waitFor();
        for (const query of [
            { id: 'OrderTotals', kind: 'ビュー', rows: [['1', '8'], ['2', '6']] },
            { id: 'dbo0.OrderTotals', kind: 'ビュー', rows: [['1', '80'], ['2', '60']] },
            { id: 'dbo1.Find', kind: '関数', argument: ['minPrice', '250'], rows: [['2', '300']] },
            { id: 'dbo1.Amount', kind: '関数', argument: ['orderId', '10'], scalar: '600' }
        ]) {
            const results = await openQuery(query.id);
            await results.waitFor();
            if (query.argument) await results.getByLabel(`引数 ${query.argument[0]}`, { exact: true }).fill(query.argument[1]);
            await openMeasurement(results, 'Summary');
            await runMeasurement(results, query.kind);
            if (query.rows) {
                const rows = await queryRows(results);
                rows.sort((left, right) => left[0].localeCompare(right[0]));
                expect(JSON.stringify(rows) === JSON.stringify(query.rows), `Actual values for ${query.id}`);
            } else {
                const output = results.getByLabel('戻り値', { exact: true });
                await output.waitFor();
                expect((await output.innerText()).trim() === query.scalar, `Actual scalar for ${query.id}`);
            }
            await page.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/ }).click();
            await page.getByRole('region', { name: '実行計画グラフ', exact: true }).waitFor();
            await verifyDisplayedPlan(query.id);
            expect(!(await page.locator('main').innerText()).includes('v@'), 'Rendered version numbers');
            await page.screenshot({ path: path.join(artifactDirectory, `${query.id}.png`), fullPage: true });
            observations.push({ id: query.id, correctResult: true, displayedSourceMatched: true });
        }
    }
    if (phase === 'history') {
        await page.getByRole('tab', { name: '実行履歴', exact: true }).click();
        const history = page.getByRole('region', { name: 'クエリの実績履歴', exact: true });
        const table = history.getByRole('table', { name: 'クエリの実績履歴', exact: true });
        await table.locator('tbody button').first().waitFor();
        const cells = await table.locator('tbody tr').evaluateAll(elements => elements.map(row => [...row.cells].map(cell => cell.textContent.trim())));
        expect(cells.length > 0 && cells.every(row => row[1] === '正常完了' && row[2] === 'v1'), 'Native history outcomes and versions');
        const status = await history.innerText();
        expect(!status.includes('SaveFailed') && !status.includes('ReadMemoryBudget'), 'Readable native history');
        await table.locator('tbody button').first().click();
        await page.getByRole('region', { name: '実行計画グラフ', exact: true }).waitFor();
        await verifyDisplayedPlan('dbo1.Amount');
        observations.push({ cells, status, historicalPlanBound: true });
        await page.screenshot({ path: path.join(artifactDirectory, 'historical-plan.png'), fullPage: true });
    }
    if (phase === 'management-read') {
        const sidebar = page.locator('aside').first();
        const system = sidebar.locator('[data-対象-id="system"] button.枝の開閉[aria-expanded]');
        if (await system.getAttribute('aria-expanded') !== 'true') await system.click();
        const usersEntry = sidebar.locator('[data-対象-id="users"]'); await usersEntry.waitFor(); await usersEntry.click();
        const users = page.getByRole('region', { name: '利用者管理', exact: true });
        await users.getByRole('heading', { name: '利用者', exact: true }).waitFor();
        const userRows = users.locator('.利用者一覧 [data-対象-id^="user:"]'); await userRows.first().waitFor();
        const userNames = await userRows.locator('strong').allTextContents();
        expect(userNames.length > 0 && await users.locator('[data-エラー="true"]').count() === 0, 'Typed user rows are readable through the normal UI');
        expect(await users.locator('form').count() === 0, 'User inspection does not start an edit');
        await users.screenshot({ path: path.join(artifactDirectory, 'typed-users.png') });
        await sidebar.locator('[data-対象-id="settings"]').click();
        const settings = page.getByRole('region', { name: 'サーバー設定', exact: true });
        await settings.getByRole('textbox', { name: '管理TCPのIPアドレス', exact: true }).waitFor();
        const values = await settings.locator('.設定稼働情報 > div').evaluateAll(elements => elements.filter(element => ['実行形態', 'プロセス', '保存版'].includes(element.querySelector('small')?.textContent.trim())).map(element => ({ label: element.querySelector('small').textContent.trim(), value: element.querySelector('strong').textContent.trim() })));
        const save = settings.getByRole('button', { name: '保存（再起動時に反映）', exact: true });
        expect(await save.isDisabled() && await settings.locator('[data-エラー="true"]').count() === 0, 'Settings are readable without dirtying or saving the form');
        const fields = { address: await settings.getByLabel('管理TCPのIPアドレス', { exact: true }).inputValue(), managerPort: await settings.getByLabel('ローカルManagerのポート', { exact: true }).inputValue() };
        await settings.screenshot({ path: path.join(artifactDirectory, 'typed-settings.png') });
        observations.push({ userNames, values, fields, settingsSaved: false, userEdited: false });
    }
    if (phase === 'settings-write' || phase === 'settings-read') {
        async function settingsView() {
            const sidebar = page.locator('aside').first();
            const system = sidebar.locator('[data-対象-id="system"] button.枝の開閉[aria-expanded]');
            if (await system.getAttribute('aria-expanded') !== 'true') await system.click();
            const entry = sidebar.locator('[data-対象-id="settings"]'); await entry.waitFor(); await entry.click();
            const view = page.getByRole('region', { name: 'サーバー設定', exact: true });
            await view.getByLabel('参照監査の保存間隔', { exact: true }).waitFor(); return view;
        }
        async function settingsSnapshot(view) {
            const values = await view.locator('form input').evaluateAll(inputs => inputs.map(input => ({ label: input.getAttribute('aria-label'), type: input.type, value: input.value, checked: input.checked, readOnly: input.readOnly, disabled: input.disabled })));
            const version = await view.locator('.設定稼働情報 > div').filter({ has: page.locator('small').filter({ hasText: /^保存版$/ }) }).locator('strong').innerText();
            return { values, version: version.trim() };
        }
        let view = await settingsView();
        const before = await settingsSnapshot(view);
        const interval = view.getByLabel('参照監査の保存間隔', { exact: true });
        if (phase === 'settings-write') {
            expect(await interval.inputValue() === '5' && before.version.startsWith('v0'), 'Only the intended initial v0 / 5-second setting may be changed');
            await writeFile(path.join(artifactDirectory, 'settings-before.json'), JSON.stringify({ operation: 'Save only ReadAuditSaveSeconds', oldValue: 5, newValue: 6, before }, null, 2));
            await interval.fill('6');
            await page.waitForFunction(() => [...document.querySelectorAll('.サーバー設定画面 button[type="submit"]')].some(button => !button.disabled));
            await view.getByRole('button', { name: '保存（再起動時に反映）', exact: true }).click();
            await page.waitForFunction(() => [...document.querySelectorAll('.サーバー設定画面 .設定稼働情報 > div')].some(element => element.querySelector('small')?.textContent.trim() === '保存版' && element.querySelector('strong')?.textContent.trim().startsWith('v1')));
            const after = await settingsSnapshot(view);
            expect(after.values.every((value, index) => value.label === '参照監査の保存間隔' || JSON.stringify(value) === JSON.stringify(before.values[index])), 'All other settings and enablement flags are retained');
            await page.reload({ waitUntil: 'domcontentloaded' }); await waitForInteractiveWorkspace(); view = await settingsView();
            const reloaded = await settingsSnapshot(view);
            expect(reloaded.version.startsWith('v1') && await view.getByLabel('参照監査の保存間隔', { exact: true }).inputValue() === '6', 'Saved v1 / 6-second value survives a real reload');
            observations.push({ before, after, reloaded, onlyReadAuditSaveSecondsChanged: true });
        } else {
            expect(before.version.startsWith('v1') && await interval.inputValue() === '6', 'Saved v1 / 6-second value survives host restart');
            expect(await view.getByRole('button', { name: '保存（再起動時に反映）', exact: true }).isDisabled(), 'Read-back keeps the settings form clean');
            observations.push({ readAfterRestart: before, settingsSaved: false });
        }
        await view.screenshot({ path: path.join(artifactDirectory, `${phase}.png`) });
    }
    if (phase === 'trace-overview') {
        await page.reload({ waitUntil: 'domcontentloaded' });
        await waitForInteractiveWorkspace();
        await openQuery(); await openPlan();
        const trace = page.getByRole('region', { name: 'クエリ境界のトレース', exact: true });
        await trace.locator('[data-トレース順]').nth(19).waitFor();
        const points = await trace.locator('[data-トレース順]').evaluateAll(elements => elements.map(node => ({ id: node.getAttribute('data-トレース実行'), sequence: node.getAttribute('data-トレース順'), y: node.querySelector('circle').getAttribute('cy') })));
        expect(new Set(points.map(point => point.id)).size >= 4, 'Overview includes the four actual executions');
        const grouped = trace.locator('button[data-説明観測数]').filter({ hasText: /ほか/ }).first();
        await grouped.waitFor(); const count = Number(await grouped.getAttribute('data-説明観測数'));
        expect(count > 1, 'Dense explanations are grouped without dropping recorded points');
        await grouped.click();
        await page.waitForFunction(count => document.querySelectorAll('.クエリトレース tr[data-対応観測="true"]').length === count, count);
        await page.waitForFunction(() => document.activeElement?.matches('.クエリトレース tr[data-対応観測="true"]'));
        const first = await page.evaluate(() => document.activeElement.cells[1].textContent);
        await grouped.click();
        await page.waitForFunction(first => document.activeElement?.matches('.クエリトレース tr[data-対応観測="true"]') && document.activeElement.cells[1].textContent !== first, first);
        const after = await trace.locator('[data-トレース順]').evaluateAll(elements => elements.map(node => ({ id: node.getAttribute('data-トレース実行'), sequence: node.getAttribute('data-トレース順'), y: node.querySelector('circle').getAttribute('cy') })));
        expect(JSON.stringify(points) === JSON.stringify(after), 'Explanation selection keeps every actual timestamp coordinate unchanged');
        const status = await trace.innerText();
        expect(status.includes('今回起動の収集状況') && status.includes(`表示中の記録${points.length}件`), 'Session counters and displayed records are separately labelled');
        const sessionId = await trace.getByText('今回起動の収集状況', { exact: true }).getAttribute('title');
        expect(/^[\da-f-]{36}$/i.test(sessionId), 'Collection session identity is available as a tooltip');
        observations.push({ points, groupedCount: count, highlightedRows: count, keyboardCycle: true, coordinatesUnchanged: true, sessionId, displayRecords: points.length, noQueryExecuted: true });
        await trace.screenshot({ path: path.join(artifactDirectory, 'trace-overview.png') });
    }
    if (phase === 'trace') {
        const executions = new Set();
        for (const recordMode of ['TimeSampled', 'BoundaryEvents']) {
            for (const eventRefresh of [false, true]) {
                if (executions.size) {
                    await page.reload({ waitUntil: 'domcontentloaded' });
                    await waitForInteractiveWorkspace();
                }
                const results = await openQuery();
                await results.locator('[data-query-run]:enabled').waitFor();
                const initialRows = await queryRows(results);
                await openMeasurement(results, 'Summary');
                const record = results.getByLabel('トレースの記録方式', { exact: true });
                expect(await record.inputValue() === 'None', 'A newly selected query starts without additional recording');
                await record.selectOption(recordMode);
                const reliability = results.getByLabel('トレースの完全性', { exact: true });
                await reliability.waitFor(); // サーバーの条件付き描画が返るまで待つ。
                await page.waitForFunction(mode => {
                    const root = document.querySelector('.問い合わせ結果 .トレース設定');
                    const option = root?.querySelector('select[aria-label="トレースの完全性"] option[value="Complete"]');
                    return root?.querySelector('select[aria-label="トレースの記録方式"]')?.value === mode && option && option.disabled === (mode === 'TimeSampled');
                }, recordMode, { timeout: 30000 });
                const configuredReliability = recordMode === 'BoundaryEvents' && eventRefresh ? 'Complete' : 'BestEffort';
                await reliability.selectOption(configuredReliability);
                if (configuredReliability === 'Complete') await results.getByRole('status').filter({ hasText: '記録容量が空くまでクエリを待たせます。' }).waitFor();
                if (recordMode === 'TimeSampled') expect(await reliability.locator('option[value="Complete"]').getAttribute('disabled') !== null, 'Unsupported sampled-complete combination is disabled');
                expect(JSON.stringify(await queryRows(results)) === JSON.stringify(initialRows), 'Changing recording options preserves the initial view');
                expect(await results.getByRole('region', { name: '実行の軽量実測', exact: true }).count() === 0, 'Changing recording options did not execute a measured query');
                expect(await results.getByRole('button', { name: '実行を取り消す', exact: true }).count() === 0, 'Changing recording options did not start a pending query');
                const started = performance.now();
                await runMeasurement(results, 'ビュー');
                const rows = await queryRows(results);
                expect(rows.length === 2 && rows.map(row => row[0]).sort().join(',') === '1,2', 'Traced ItemList preserves its actual result');
                const statistics = results.getByRole('region', { name: '実行の軽量実測', exact: true });
                await statistics.waitFor();
                const executionId = await statistic(statistics, '実行ID');
                const startedAt = await statistic(statistics, '開始UTC');
                expect(/^[\da-f-]{36}$/i.test(executionId) && !executions.has(executionId), 'Distinct actual trace execution identity');
                executions.add(executionId);
                const resultMilliseconds = performance.now() - started;
                const graph = await openPlan();
                const trace = page.getByRole('region', { name: 'クエリ境界のトレース', exact: true });
                await trace.waitFor();
                const handle = await trace.elementHandle();
                await handle.evaluate(element => {
                    const state = { observations: [] };
                    state.capture = () => {
                        if (state.observations.length >= 64) return;
                        state.observations.push({ at: performance.now(), status: [...element.querySelectorAll('p.小案内')].map(node => node.textContent.trim()).join('\n'), sequences: [...element.querySelectorAll('[data-トレース順]')].map(node => node.getAttribute('data-トレース順')), terminals: element.querySelectorAll('.トレース完了').length });
                    };
                    state.observer = new MutationObserver(state.capture);
                    state.observer.observe(element, { subtree: true, childList: true, characterData: true });
                    element.__seamlessTraceProbe = state; state.capture();
                });
                let traceRows, traceStatus, updates, tooltip, fullSourceLength, timeCoordinates, coordinatesUnchanged, summarySnapshot;
                try {
                    await trace.getByLabel('トレース表示の更新方式', { exact: true }).selectOption(eventRefresh ? 'True' : 'False');
                    await trace.locator(`[data-トレース実行="${executionId}"] circle.トレース完了`).waitFor({ timeout: 30000 });
                    expect(await trace.locator('[data-トレース範囲="QueryBoundariesAndSamples"]').count() === 1, 'Trace explicitly identifies whole-query observation scope');
                    const identifiers = await trace.locator('[data-トレース実行]').evaluateAll(elements => [...new Set(elements.map(element => element.getAttribute('data-トレース実行')))]);
                    expect(identifiers.length === 1 && identifiers[0] === executionId, 'Trace is bound to the executed query identity');
                    timeCoordinates = await trace.locator('[data-トレース順]').evaluateAll(nodes => nodes.map(node => [node.getAttribute('data-トレース順'), node.querySelector('circle').getAttribute('cy')]));
                    await trace.getByLabel('トレースの座標方式', { exact: true }).selectOption('True');
                    await trace.locator('text.トレース時刻').first().filter({ hasText: /^#/ }).waitFor();
                    await trace.getByLabel('トレースの座標方式', { exact: true }).selectOption('False');
                    await trace.locator('text.トレース時刻').first().filter({ hasText: /UTC$/ }).waitFor();
                    const restoredCoordinates = await trace.locator('[data-トレース順]').evaluateAll(nodes => nodes.map(node => [node.getAttribute('data-トレース順'), node.querySelector('circle').getAttribute('cy')]));
                    coordinatesUnchanged = JSON.stringify(timeCoordinates) === JSON.stringify(restoredCoordinates);
                    expect(coordinatesUnchanged, 'Coordinate mode round-trip retains the actual timestamp positions');
                    const detail = trace.locator('details');
                    if (await detail.getAttribute('open') === null) await detail.locator('summary').click();
                    const traceTableRows = trace.getByRole('table', { name: 'トレースの記録一覧', exact: true }).locator('tbody tr');
                    await traceTableRows.first().waitFor();
                    const expectedMode = recordMode === 'TimeSampled' ? '時間サンプリング' : '境界イベント';
                    const consistent = await page.waitForFunction(({ id, mode }) => {
                        const trace = document.querySelector('.クエリトレース');
                        const rows = [...(trace?.querySelectorAll('tbody tr') ?? [])].map(row => [...row.cells].map(cell => cell.textContent.trim()));
                        const completed = [...(trace?.querySelectorAll('[data-トレース実行]') ?? [])].some(node => node.getAttribute('data-トレース実行') === id && node.querySelector('circle.トレース完了'));
                        const summary = document.querySelector('[aria-label="実行の軽量実測"]');
                        const value = label => [...(summary?.querySelectorAll('.設定稼働情報 small') ?? [])].find(node => node.textContent.trim() === label)?.parentElement.querySelector('strong')?.textContent.trim();
                        const values = { executionId: value('実行ID'), observed: Number(value('観測出力数')), returned: Number(value('返却出力数')), elapsed: value('経過時間') };
                        if (!completed || values.executionId !== id || values.observed !== 2 || values.returned !== 2 || rows.length === 0 || !rows.every(row => row[0] === id && row[4] === mode)) return false;
                        return { rows, summary: values };
                    }, { id: executionId, mode: expectedMode }, { timeout: 30000 });
                    const snapshot = await consistent.jsonValue(); await consistent.dispose();
                    traceRows = snapshot.rows; summarySnapshot = snapshot.summary;
                    await writeFile(path.join(artifactDirectory, `trace-table-${recordMode}-${eventRefresh ? 'event' : 'time'}.json`), JSON.stringify({ executionId, expectedMode, traceRows, summarySnapshot }, null, 2));
                    expect(traceRows.length >= 2 && traceRows.every(row => row[0] === executionId && row[4] === expectedMode), 'Saved trace frames retain the selected recording mode and execution ID');
                    expect(traceRows.some(row => row[5] === '観測開始') && traceRows.some(row => row[5] === '観測終了'), 'Actual start and completion boundaries are recorded');
                    expect(traceRows.every((row, index) => index === 0 || Number(row[1]) > Number(traceRows[index - 1][1])), 'Trace sequence increases within the execution');
                    expect(traceRows.at(-1)[7] === 'v1' && !traceRows.some(row => row[7].includes('v@')), 'Trace version is rendered from actual identity');
                    traceStatus = await trace.innerText();
                    expect(!traceStatus.includes('SaveFailed') && !traceStatus.includes('FrameHashMismatch'), 'Trace storage has no failure diagnostic');
                    const sourceNode = await selectViewProjection(graph);
                    const beforeHover = await sourceNode.getAttribute('title');
                    await sourceNode.hover();
                    tooltip = await sourceNode.getAttribute('title');
                    expect(tooltip === beforeHover && tooltip.startsWith('Select\n'), 'The source tooltip is already available before hover');
                    await sourceNode.click();
                    const nodeId = await sourceNode.getAttribute('data-ノード-id');
                    const span = page.locator(`.実行計画領域:visible [data-plan-code-side="original"] [data-plan-span-node="${nodeId}"]`);
                    expect(Number(await span.getAttribute('data-plan-span-length')) > 0, 'The selected node highlights the formatted source');
                    // グラフの本文は整形済み。ツールチップは同じ選択を引き継いだデータ量表示の原文と照合する。
                    const plan = page.locator('.実行計画領域:visible');
                    await selectPlanMode(plan, 'Sankey');
                    const code = plan.getByRole('textbox', { name: '計画ノードの元ソース', exact: true });
                    const full = (await code.inputValue()).replace(/\r\n/g, '\n');
                    await selectPlanMode(plan, 'DAG');
                    fullSourceLength = full.length;
                    const preview = tooltip.replace(/\r\n/g, '\n').slice('Select\n'.length).replace(/\n全文はノードを選択して確認できます。$/, '');
                    expect(preview.length > 0 && preview.length <= 512 && full.startsWith(preview), 'Tooltip matches the authorized full source span');
                    const finalIdentifiers = await trace.locator('[data-トレース実行]').evaluateAll(elements => [...new Set(elements.map(element => element.getAttribute('data-トレース実行')))]);
                    expect(finalIdentifiers.length === 1 && finalIdentifiers[0] === executionId, 'Display and source controls retain the current execution identity');
                    updates = await handle.evaluate(element => element.__seamlessTraceProbe.observations);
                    await trace.screenshot({ path: path.join(artifactDirectory, `trace-${recordMode}-${eventRefresh ? 'event' : 'time'}.png`) });
                    await trace.getByLabel('トレースの座標方式', { exact: true }).selectOption('True');
                    await trace.locator('text.トレース時刻').first().filter({ hasText: /^#/ }).waitFor();
                    await trace.screenshot({ path: path.join(artifactDirectory, `trace-${recordMode}-${eventRefresh ? 'event' : 'time'}-sequence.png`) });
                } finally {
                    await handle.evaluate(element => { element.__seamlessTraceProbe?.observer.disconnect(); delete element.__seamlessTraceProbe; });
                    await handle.dispose();
                }
                const historyCells = await selectHistoryRecord(startedAt);
                expect(historyCells[1] === '正常完了' && historyCells[2] === 'v1', 'Trace execution has a successful persisted terminal history entry');
                const selectedTrace = page.getByRole('region', { name: 'クエリ境界のトレース', exact: true });
                await selectedTrace.locator(`[data-トレース実行="${executionId}"] circle.トレース完了`).waitFor({ timeout: 30000 });
                const pendingObserved = updates.some(item => /保存待ち [1-9]\d* バイト/.test(item.status));
                const arrivalsObserved = new Set(updates.map(item => item.sequences.join(','))).size > 1;
                observations.push({ recordMode, displayRefresh: eventRefresh ? 'event' : 'time', configuredReliability, executionId, startedAt, resultMilliseconds, resultRows: rows, traceRows, traceStatus, summarySnapshot, updates, pendingObserved, arrivalsObserved, sampledFrames: traceRows.filter(row => row[5] === 'サンプル').length, sourceTooltip: tooltip, fullSourceLength, historyCells, timeCoordinates, coordinatesUnchanged, historyTraceIdentityMatched: true, initialRows, noMeasurementBeforeExplicitExecution: true, sameExecutionAfterDisplayChanges: true });
                await writeFile(path.join(artifactDirectory, 'trace-progress.json'), JSON.stringify({ completedCases: observations.filter(item => item.recordMode).length, observations }, null, 2));
            }
        }
    }
    expect(observations.every(observation => observation.passed !== false), 'A child DOM verification failed. See contextual-additions.json.');
    await writeFile(path.join(artifactDirectory, `${phase}.json`), JSON.stringify({ outcome: 'Passed', harnessSha256, observations }, null, 2));
    console.log(JSON.stringify({ outcome: 'Passed', phase }));
} catch (error) {
    await writeFile(path.join(artifactDirectory, `${phase}.json`), JSON.stringify({ outcome: 'Failed', harnessSha256, error: error.name, message: error.message.replace(/https?:\/\/\S+/g, '[url]') }, null, 2));
    await page.screenshot({ path: path.join(artifactDirectory, `${phase}-failure.png`), fullPage: true }).catch(() => {});
    console.log(JSON.stringify({ outcome: 'Failed', phase, error: error.name }));
    process.exitCode = 1;
} finally {
    await languageSession?.detach().catch(() => {});
    await browser.close();
}

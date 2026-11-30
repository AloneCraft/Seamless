import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {readFile,writeFile} from 'node:fs/promises';
import path from 'node:path';

const [launchFile, artifactDirectory, playwrightEntry] = process.argv.slice(2);
assert.ok(launchFile && artifactDirectory && playwrightEntry);
const {chromium} = createRequire(playwrightEntry)(playwrightEntry);
const context = await chromium.launchPersistentContext(path.join(artifactDirectory, 'edge-profile'), {
    channel: 'msedge',
    headless: true,
    viewport: {width: 1680, height: 1050},
    args: ['--no-first-run', '--disable-background-networking', '--disable-sync']
});
const page = context.pages()[0] ?? await context.newPage();
page.setDefaultTimeout(20000);
try {
    const launch = new URL((await readFile(launchFile, 'utf8')).trim());
    let startupPhase = '所有者認証';
    try {
        const session = await context.request.post(new URL('./session', launch).href, {
            headers: {Origin: launch.origin, 'Content-Type': 'text/plain'},
            data: launch.hash.slice(1),
            timeout: 90000
        });
        assert.equal(session.status(), 204);
        startupPhase = '画面応答';
        await page.goto(new URL('./', launch).href, {waitUntil:'commit', timeout: 90000});
    } catch {
        throw new Error(`Manager の初期読み込みに失敗しました（${startupPhase}）。`);
    }
    await page.waitForFunction(() => [...document.styleSheets].some(sheet =>
        sheet.href?.endsWith('/Seamless.Management.Components/manager.css') && sheet.cssRules.length > 0),
        null, {timeout:90000});
    const database = process.env.SEAMLESS_PHYSICAL_TEST_DATABASE ?? 'WideWorldImporters';
    const databaseRow = page.locator('aside.ナビゲーション [data-対象-id]').filter({hasText: database}).first();
    await databaseRow.click();
    const expand = databaseRow.locator('button.枝の開閉');
    if (await expand.getAttribute('aria-expanded') === 'false') await expand.click();
    await page.locator('aside.ナビゲーション [data-対象-id=relationships]:visible').first().click();
    const workspace = page.getByRole('main');
    const relationship = workspace.locator('.関係図');
    await relationship.waitFor();
    const entry = page.locator('aside.ナビゲーション [data-対象-id=physical-topology]');
    const screen = workspace.getByRole('region', {name: '物理構成', exact: true});
    await entry.click();
    await screen.waitFor();
    await relationship.waitFor({state: 'hidden'});
    assert.equal(await entry.getAttribute('data-選択中'), 'true');
    const os = screen.getByRole('region', {name: '静的構成図'});
    const estimated = screen.getByRole('region', {name: '実測から推定したノード図'});
    await os.waitFor();
    await estimated.waitFor();
    assert.ok((await os.boundingBox()).x < (await estimated.boundingBox()).x);
    const links = estimated.getByRole('region', {name: 'コア間経路', exact: true});
    await links.getByRole('checkbox', {name: '低負荷時に自動計測'}).uncheck();
    const cores = estimated.locator('[data-physical-core]');
    const coreCount = await cores.count();
    assert.equal(await os.locator('[data-os-physical-core]').count(), coreCount);
    assert.ok(coreCount > 1);
    await cores.first().click();
    await cores.nth(1).click();
    const result = estimated.locator('[data-core-measurement-result]');
    await estimated.locator('[data-unmeasured]').waitFor({state: 'attached'});
    assert.match(await result.innerText(), /帯域 未計測 · 往復レイテンシ 未計測/);
    const measure = links.getByRole('button', {name: '選択したコア間を計測'});
    await measure.click();
    if (await links.getByRole('alert').count() && (await links.getByRole('alert').innerText()).includes('実行中')) {
        await page.waitForTimeout(3000);
        await measure.click();
    }
    await estimated.locator('[data-measured]').waitFor({state: 'attached'});
    const measurement = await result.innerText();
    assert.match(measurement, /往復レイテンシ · ns/);
    assert.match(measurement, /実効帯域 · GB\/s/);
    assert.match(measurement, /論理 CPU.*計測.*ms .* CPU 負荷/);
    assert.equal(await estimated.locator('[data-motion]').count(), 0);
    await links.getByRole('button', {name: '再生', exact: true}).click();
    const motion = estimated.locator('[data-motion]');
    await motion.waitFor();
    await page.emulateMedia({reducedMotion: 'reduce'});
    await motion.waitFor({state: 'hidden'});
    await page.emulateMedia({reducedMotion: 'no-preference'});
    await links.getByRole('button', {name: '再生停止', exact: true}).click();
    await motion.waitFor({state: 'detached'});

    const start = links.getByRole('button', {name: '今すぐ計測', exact: true});
    const stop = links.getByRole('button', {name: '停止', exact: true});
    const progress = links.locator('[data-cache-probe-status]');
    const completed = async () => Number((await progress.innerText()).match(/(\d+) \/ \d+ 枠/)[1]);
    await start.click();
    await progress.filter({hasText: /(?:[4-9]|[1-9]\d+) \/ \d+ 枠/}).waitFor();
    await stop.click();
    await progress.filter({hasText: '停止中'}).waitFor();
    const stopped = await completed();
    const estimate = estimated.locator('[data-shared-cache="shared-cache:0"]');
    if (await estimate.count()) {
        await estimate.focus();
        await page.keyboard.press('Enter');
        const evidence = estimated.locator('[data-cache-evidence]');
        await evidence.waitFor();
        const sample = evidence.locator('circle[role=button]').first();
        await sample.waitFor({state:'attached'});
        await sample.focus();
        await page.keyboard.press('Enter');
        await evidence.locator('[data-cache-sample]').getByText('測定条件', {exact:true}).waitFor();
        await evidence.screenshot({path:path.join(artifactDirectory,'cache-measurement.png')});
    }
    const provisional = await progress.innerText();
    await start.click();
    await progress.filter({hasText:'代表コアを即時計測'}).waitFor();
    await progress.filter({hasText:'低負荷時にキャッシュ計測'}).waitFor({timeout:90000});
    if (await stop.isEnabled()) await stop.click();
    const measuredCaches = [];
    for (const id of ['shared-cache:0','shared-cache:1','shared-cache:2','shared-cache:3']) {
        const cache = estimated.locator(`[data-shared-cache="${id}"]`);
        if (!(await cache.count())) continue;
        await cache.focus();
        await page.keyboard.press('Enter');
        const evidence = estimated.locator('[data-cache-evidence]');
        const label = (await cache.locator('text').first().textContent()).replace(/\s+\d+$/, '');
        await evidence.locator('strong').filter({hasText:label}).waitFor();
        const points = await evidence.locator('circle[role=button]').count();
        measuredCaches.push({id, points, summary:(await evidence.locator('strong').innerText())});
    }
    await writeFile(path.join(artifactDirectory, 'physical-measurements.json'),
        JSON.stringify({database, coreCount, measurement, stopped, provisional, measuredCaches}, null, 2));
    const canvas = screen.locator('[data-physical-comparison]');
    assert.deepEqual(await canvas.locator('[data-cache-scroll]').evaluateAll(panes =>
        panes.map(pane => [pane.scrollLeft, pane.scrollTop])), [[0, 0], [0, 0]]);
    await canvas.getByRole('button', {name:'左右を最大化'}).click();
    assert.equal(await canvas.getAttribute('data-expanded'), 'both');
    await page.keyboard.press('Escape');
    await estimated.getByRole('button', {name:'グラフを最大化'}).click();
    await os.waitFor({state:'hidden'});
    await page.keyboard.press('Escape');
    await os.waitFor();
    await os.locator('[data-cache-scroll]').focus();
    await page.keyboard.press('+');
    const readZoom = pane => pane.locator('[data-graph-zoom-range]').inputValue();
    assert.equal(await readZoom(os), await readZoom(estimated));
    const physicalViewport = os.locator('[data-cache-scroll]');
    const leftGraph = physicalViewport.locator('svg').first();
    const oldTransform = await leftGraph.evaluate(node => node.style.transform);
    const area = await physicalViewport.boundingBox();
    await page.mouse.move(area.x + area.width * .5, area.y + area.height * .4);
    await page.mouse.down();
    await page.mouse.move(area.x + area.width * .5 - 75, area.y + area.height * .4 + 25, {steps:6});
    await page.mouse.up();
    assert.notEqual(await leftGraph.evaluate(node => node.style.transform), oldTransform);
    const [leftPoints, rightPoints] = await canvas.locator('[data-cache-scroll]').evaluateAll(panes => panes.map(pane => {
        const viewport = pane.getBoundingClientRect();
        return [...pane.querySelectorAll('[data-os-cache-core]')].map(node => {
            const bounds = node.getBoundingClientRect();
            return {id:node.dataset.osCacheCore, x:bounds.left-viewport.left, y:bounds.top-viewport.top, width:bounds.width};
        });
    }));
    assert.equal(leftPoints.length, rightPoints.length);
    assert.ok(leftPoints.every((point, i) => point.id === rightPoints[i].id &&
        ['x','y','width'].every(key => Math.abs(point[key] - rightPoints[i][key]) < 2)),
        JSON.stringify({left:leftPoints[0], right:rightPoints[0]}));

    const storePicker = screen.getByLabel('対象ストア');
    const storeOptions = await storePicker.locator('option').all();
    const stores = await Promise.all(storeOptions.map(async option => ({
        label: await option.innerText(), value: await option.getAttribute('value')
    })));
    const table = stores.find(store => store.label.startsWith(database + ' / Table:'));
    const store = table ?? stores.find(store => store.label.startsWith(database + ' / store-v2'));
    assert.ok(store, JSON.stringify(stores));
    if (process.env.SEAMLESS_PHYSICAL_TEST_REQUIRE_TABLE === '1') assert.ok(table);
    await storePicker.selectOption(store.value);
    const placement = screen.locator('[data-physical-placement]');
    await placement.waitFor();
    const current = await placement.innerText();
    const select = screen.getByLabel('配置候補');
    let planned = null;
    if (await select.locator('option').count() > 1) {
        await select.selectOption({index: 1});
        await screen.getByRole('button', {name: '予定', exact: true}).click();
        await estimated.locator('[data-resource][aria-pressed=true]').waitFor();
        planned = await placement.innerText();
        assert.notEqual(current, planned);
        const leftCapacity = os.locator('[data-resource][aria-pressed=true]');
        assert.equal(await leftCapacity.locator('rect').getAttribute('width'),
            await estimated.locator('[data-resource][aria-pressed=true] rect').getAttribute('width'));
    } else {
        assert.notEqual(process.env.SEAMLESS_PHYSICAL_TEST_REQUIRE_CANDIDATE, '1', '許可済みの配置候補が必要です。');
    }
    await screen.getByRole('heading', {name: '物理構成', exact: true}).scrollIntoViewIfNeeded();
    await page.screenshot({path: path.join(artifactDirectory, 'physical-topology.png')});
    await screen.locator('details.物理構成補足 > summary').click();
    let comparison = null;
    if (planned) {
        await screen.getByRole('heading', {name: '配置候補の比較'}).waitFor();
        comparison = await screen.locator('details.物理構成補足 dl').innerText();
        assert.match(comparison, /観測条件/);
    }
    await screen.getByRole('button', {name: '比較用の観測を追加'}).click();
    await screen.getByLabel('比較する観測時間').locator('option').nth(1).waitFor({state: 'attached'});
    await page.screenshot({path: path.join(artifactDirectory, 'physical-host.png')});
    await workspace.getByRole('button', {name: '元の作業画面へ戻る'}).click();
    await screen.waitFor({state: 'hidden'});
    await relationship.waitFor();
    await writeFile(path.join(artifactDirectory, 'physical-host.json'),
        JSON.stringify({database, store: store.label, coreCount, measurement, stopped, provisional, measuredCaches, current, planned, comparison}, null, 2));
} catch (error) {
    await page.screenshot({path: path.join(artifactDirectory, 'failure.png')}).catch(() => {});
    throw error;
} finally {
    await context.close();
}

import { openPlanTarget, statistic, openMeasurement, runMeasurement, queryRows, selectPlanMode } from './ManagerPlanDisplay.mjs';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import path from 'node:path';

// 色や表示倍率を除き、時刻・値・単位・欠測理由と出所を含む表示内容を比較する。
async function processSnapshot(heat) {
    const samples = heat.locator('[data-帰属="Process"]');
    await samples.first().waitFor();
    const values = await samples.evaluateAll(items => items.map(item => [
        item.getAttribute('data-状態'), item.getAttribute('data-出所'), item.querySelector('title').textContent
    ]));
    return { processSamples: values.length, processHash: createHash('sha256').update(JSON.stringify(values)).digest('hex') };
}

export async function verifyResourceHeat(page, { artifactDirectory }) {
    const active = await openPlanTarget(page, 'ItemList');
    return measureResourceHeat(page, active, artifactDirectory);
}

export async function measureResourceHeat(page, active, artifactDirectory) {
    const check = (value, message) => { if (!value) throw new Error(message); };
    await active.getByRole('tab', { name: 'データ', exact: true }).click();
    const result = active.getByRole('region', { name: '問い合わせの実行', exact: true });
    await openMeasurement(result, 'Summary');
    await result.getByRole('checkbox', { name: '資源使用を計測', exact: true }).check();
    await result.getByLabel('収集間隔', { exact: true }).selectOption('100');
    await runMeasurement(result, 'ビュー');
    const rows = await queryRows(result);
    check(rows.length > 0 && rows.every(row => row.length > 0), 'Measured view returned data cells');
    const statistics = result.getByRole('region', { name: '実行の軽量実測', exact: true });
    const executionId = await statistic(statistics, '実行ID');
    const startedAt = await statistic(statistics, '開始UTC');
    check(/^[0-9a-f-]{36}$/i.test(executionId), 'Actual measured execution ID');
    await active.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/ }).click();
    await selectPlanMode(active, 'Heat');
    const heat = active.getByRole('region', { name: '資源使用ヒートガント', exact: true });
    await heat.locator('[data-レーン]').first().waitFor();
    check((await heat.innerText()).includes(executionId), 'Heat and scalar summary identify the same execution');
    check(await heat.locator('[data-状態="Available"][data-出所="Observed"]').count() > 0, 'Actual OS samples appear as observed');
    await heat.getByLabel('資源の帰属範囲', { exact: true }).selectOption('Process');
    const { processSamples, processHash } = await processSnapshot(heat);
    check(processSamples > 0, 'Actual process observations');
    await heat.getByLabel('ヒートマップの配色', { exact: true }).selectOption('Accessible');
    await heat.getByRole('checkbox', { name: '数値を重ねる', exact: true }).check();
    await heat.getByRole('checkbox', { name: '観測窓の折線を重ねる', exact: true }).check();
    await page.screenshot({ path: path.join(artifactDirectory, 'resource-heat-process.png'), fullPage: true });
    await heat.getByLabel('資源の帰属範囲', { exact: true }).selectOption('Query');
    await heat.getByRole('status').filter({ hasText: 'この帰属範囲の資源レーンは未収集です。' }).waitFor();
    check(await heat.locator('[data-帰属="Host"], [data-帰属="Process"]').count() === 0, 'Host and process usage are never attributed to the query');
    await heat.getByLabel('資源の帰属範囲', { exact: true }).selectOption('Process');
    await heat.locator('[data-帰属="Process"]').first().waitFor();
    check(await active.locator('.実行計画領域 a[download], .実行計画領域 input[type=file]').count() === 0, 'Resource heat has no individual plan file operations');
    return { resourceHeat: true, rows, executionId, startedAt, processSamples, processHash, missingQueryAttributionExplicit: true };
}

export async function verifyResourceHeatHistory(page, { artifactDirectory, snapshotPath }) {
    if (!snapshotPath) throw new Error('SEAMLESS_VISUAL_HEAT_SOURCE must identify the prior heat.json for this store.');
    const snapshot = JSON.parse(await readFile(snapshotPath, 'utf8'));
    const records = snapshot.observations.filter(item => item.resourceHeat === true);
    if (snapshot.outcome !== 'Passed' || records.length !== 1) throw new Error('Expected one successful resource measurement in heat.json.');
    const [{ executionId, startedAt }] = records;
    if (!executionId || !startedAt) throw new Error('The resource measurement has no execution ID or start time.');
    const active = await openPlanTarget(page, 'ItemList');
    return restoreResourceHeat(active, artifactDirectory, records[0]);
}

export async function restoreResourceHeat(active, artifactDirectory, { executionId, startedAt, processHash, processSamples }) {
    const page = active.page();
    await active.getByRole('tab', { name: '実行履歴', exact: true }).click();
    const history = active.getByRole('region', { name: 'クエリの実績履歴', exact: true });
    await history.getByRole('button', { name: startedAt, exact: true }).click();
    await active.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/, selected: true }).waitFor();
    await selectPlanMode(active, 'Heat');
    const heat = active.getByRole('region', { name: '資源使用ヒートガント', exact: true });
    await heat.locator('[data-状態="Available"][data-出所="Observed"]').first().waitFor();
    const text = await heat.innerText();
    if (!text.includes(executionId) || !text.includes('保存済み')) throw new Error('The persisted resource recording does not match the selected historical execution.');
    await heat.getByLabel('資源の帰属範囲', { exact: true }).selectOption('Process');
    const restored = await processSnapshot(heat);
    if (restored.processSamples !== processSamples || restored.processHash !== processHash) throw new Error('Historical process observations differ from the measured values.');
    await page.screenshot({ path: path.join(artifactDirectory, 'resource-heat-history.png'), fullPage: true });
    return { resourceHistory: true, executionId, ...restored, queryWasExecuted: false, persistedRecordingRestored: true };
}

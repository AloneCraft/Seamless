import { openPlanTarget, statistic, openMeasurement, runMeasurement, selectPlanMode } from './ManagerPlanDisplay.mjs';
import { createHash } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';

// Runs only against the isolated acceptance fixture containing profile-sum.
export async function verifyNodeProfile(page, { artifactDirectory, proofDirectory }) {
    const check = (value, message) => { if (!value) throw new Error(message); };
    const active = await openPlanTarget(page, 'registered:profile-sum');
    check(await active.getAttribute('data-文書対象') === 'profile-sum', 'The profile query is active');
    await active.getByRole('tab', { name: 'データ', exact: true }).click();
    const result = active.getByRole('region', { name: '問い合わせの実行', exact: true });
    await openMeasurement(result, 'Profiled');
    await runMeasurement(result, '関数');
    const output = result.getByRole('status');
    const returned = result.locator('output[aria-label="戻り値"]');
    await returned.waitFor();
    check((await returned.innerText()).trim() === '5', `Profiled fixture returns 5. Status: ${await output.allTextContents()}`);
    const executionIdFrom = async container => {
        const statistics = container.getByRole('region', { name: '実行の軽量実測', exact: true });
        return statistic(statistics, '実行ID');
    };
    const executionId = await executionIdFrom(result);
    check(/^[0-9a-f-]{36}$/i.test(executionId), 'Actual Profiled execution ID');
    await active.getByRole('tab', { name: /^(?:rel・|C#・)?実行計画$/ }).click();
    const plan = active.locator('.実行計画領域');
    await selectPlanMode(plan, 'DAG');
    await plan.getByRole('button', { name: /^PipelineTerminal、ノード/ }).click();
    const quantities = plan.getByRole('region', { name: '物理消費区間の実測', exact: true });
    await quantities.locator('tbody tr').waitFor();
    check(await quantities.locator('tbody tr').count() === 1, 'Exactly one actual fused region');
    const row = quantities.locator('tbody tr').first();
    const cells = await row.locator('td').allTextContents();
    check(cells[3].trim() === '2' && cells[4].trim() === '1', 'Consumer input 2 and scalar output 1');
    check(cells[5].trim() === '正常完了', 'Actual region succeeded');
    check(/^managed-thread:\d+$/.test(cells[0].trim()), 'Observed managed thread is retained');
    check(await row.getAttribute('title') === 'FusedPipelineInclusive', 'Inclusive fused scope remains explicit');
    const nodeId = await row.getAttribute('data-ノード');
    const instanceId = await row.getAttribute('data-区間');
    check(nodeId && /^profile:\d+$/.test(instanceId), 'Actual node and region identities');
    check(await executionIdFrom(plan) === executionId, 'Plan and result share the same execution');
    await page.screenshot({ path: path.join(artifactDirectory, 'node-profile-dag.png'), fullPage: true });

    const proof = JSON.parse(await readFile(path.join(proofDirectory, 'proof.json'), 'utf8'));
    const [model] = proof.profilePlan.selection.plans;
    const variant = plan.getByRole('checkbox', { name: '計測あり', exact: true });
    const side = plan.locator('[data-plan-code-side="selected"]:visible');
    await side.getByRole('button', { name: '生成原文を見る', exact: true }).click();
    const readBody = async (value, code) => {
        await variant.setChecked(value === 'Profiled');
        await side.getByRole('button', { name: '展開に戻る', exact: true }).waitFor();
        const text = side.locator('[data-plan-code]');
        await page.waitForFunction(body => [...document.querySelectorAll('.実行計画領域 [data-plan-code-side="selected"] [data-plan-code]')]
            .some(node => node.getClientRects().length && node.textContent === body), code.bodyText);
        const original = await text.textContent();
        const hash = createHash('sha256').update(original, 'utf8').digest('hex').toUpperCase();
        check(hash === code.bodyHash && original === code.bodyText, `${value} original body matches the published plan`);
        if (value === 'Normal') check(!original.includes('QueryProfiler') && !original.includes('QueryProfileRegion'), 'Normal body has no profiling hooks');
        else check(original.includes('.Enter(') && original.includes('RegionProbe(') && original.includes('.Output('), 'Profiled body contains actual region and quantity hooks');
        await page.screenshot({ path: path.join(artifactDirectory, `node-profile-${value.toLowerCase()}.png`), fullPage: true });
        return hash;
    };
    const normalHash = await readBody('Normal', model.generatedCode);
    const profiledHash = await readBody('Profiled', model.profiledGeneratedCode);
    check(normalHash !== profiledHash, 'Normal and Profiled bodies have distinct actual hashes');
    check(await executionIdFrom(plan) === executionId, 'Changing the displayed code retains the measured execution');

    await selectPlanMode(plan, 'Gantt');
    const gantt = plan.getByRole('region', { name: '実行タイムライン', exact: true });
    await gantt.locator(`[data-実行="${executionId}"]`).waitFor();
    const intervalId = instanceId.replace('profile:', 'profile-region:');
    await gantt.locator(`g[data-区間="${intervalId}"]`).waitFor();
    check(await gantt.locator('.ガント時計').count() === 1, 'Whole query and region retain one execution-relative clock');
    check(await executionIdFrom(plan) === executionId, 'Display changes did not replace the execution');
    await page.screenshot({ path: path.join(artifactDirectory, 'node-profile-gantt.png'), fullPage: true });
    await active.getByRole('tab', { name: 'データ', exact: true }).click();
    check(await executionIdFrom(result) === executionId && (await returned.innerText()).trim() === '5', 'View changes retain the original run and return value');
    const report = { nodeProfile: true, objectId: 'profile-sum', executionId, nodeId, instanceId, inputCount: 2, outputCount: 1, normalHash, profiledHash, scope: 'FusedPipelineInclusive', displayChangesReusedExecution: true };
    await writeFile(path.join(artifactDirectory, 'node-profile.json'), JSON.stringify(report, null, 2) + '\n');
    return report;
}

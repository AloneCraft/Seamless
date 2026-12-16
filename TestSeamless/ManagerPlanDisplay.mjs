import assert from 'node:assert/strict';

// 非同期で展開されるツリーは、対象の祖先だけを外側から開く。
export async function openPlanTarget(page, id) {
    const tree = page.getByRole('navigation', { name: 'データベース', exact: true });
    const database = tree.locator('[data-対象-id^="db:"]').first();
    async function expand(row) {
        const caret = row.locator(':scope > .対象内容 > button.枝の開閉');
        // 再読込後の状態復元と重なっても、開いた枝を再び閉じない。
        await caret.waitFor();
        if (await caret.getAttribute('aria-expanded') === 'false') await caret.press('ArrowRight');
        await row.locator(':scope > .対象内容 > button.枝の開閉[aria-expanded="true"]').waitFor();
    }
    await expand(database);
    const contents = database.locator('xpath=following-sibling::*[1][@data-db-tree]');
    await contents.waitFor();
    const target = contents.locator(`[data-対象-id="query:${id}"]`);
    await target.waitFor({ state: 'attached' });
    const parents = target.locator('xpath=ancestor::*[@data-tree-children and not(@data-db-tree)]/preceding-sibling::*[1][@data-対象-id]');
    for (const row of await parents.all()) await expand(row);
    await target.click();
    await contents.locator(`[data-対象-id="query:${id}"][data-選択中="true"]`).waitFor();
    return page.locator('.対象文書:visible');
}

export async function statistic(view, label) {
    return (await view.locator('.設定稼働情報 > div').filter({ has: view.page().locator('small').filter({ hasText: new RegExp(`^${label}$`) }) }).locator('strong').innerText()).trim();
}

export async function openMeasurement(result, mode) {
    await result.locator('.データ計測設定 > summary').click();
    await result.getByLabel('実行時の計測', { exact: true }).selectOption(mode);
}

export async function runMeasurement(result, kind) {
    const name = kind === 'ビュー' ? '計測して再読込' : '計測して実行';
    await result.getByRole('button', { name, exact: true }).click();
    await result.locator('.データ実行統計 > summary').click();
    await result.getByRole('region', { name: '実行の軽量実測', exact: true }).waitFor();
}

export async function queryRows(result) {
    const grid = result.getByRole('grid', { name: '問い合わせ結果', exact: true });
    await grid.waitFor();
    return grid.locator('tbody tr').evaluateAll(rows =>
        rows.map(row => Array.from(row.querySelectorAll('.セル入力'), cell => cell.value)));
}

export async function selectPlanMode(root, mode) {
    const modes = root.locator('.計画表示切替:visible');
    if (mode !== 'DAG' && await modes.locator('details[open]').count() === 0) {
        await modes.locator('summary').click();
    }
    const button = modes.locator(`[data-表示方式="${mode}"]`);
    await button.click();
    await modes.locator(`[data-表示方式="${mode}"][aria-pressed="true"]`).waitFor();
    assert.equal(await modes.locator('[data-表示方式][aria-pressed="true"]').count(), 1, 'Only one plan display is selected');
}

export async function verifyPlanRoundTrip(plan, graph, node) {
    const id = await node.getAttribute('data-ノード-id');
    await node.click();
    const source = plan.locator(`[data-plan-code-side="original"] [data-plan-span-node="${id}"]`);
    assert.ok(Number(await source.getAttribute('data-plan-span-length')) > 0);
    const zoom = graph.locator('[data-graph-zoom-range]');
    const maximum = await zoom.getAttribute('max');
    await zoom.press('End');
    assert.equal(await zoom.inputValue(), maximum);
    await graph.locator('[data-graph-zoom-value]').filter({ hasText: maximum }).waitFor();
    const canvas = graph.locator('.計画グラフ画面');
    const scroll = await canvas.evaluate(element => {
        element.scrollTo(90, 120);
        return [element.scrollLeft, element.scrollTop];
    });
    assert.ok(scroll.some(value => value > 0));
    const original = await canvas.elementHandle();
    try {
        await selectPlanMode(plan, 'Tree');
        const tree = plan.locator('.ノード一覧');
        await tree.waitFor();
        const paths = await tree.locator('.ノード入力[title]').evaluateAll(rows => rows.map(row => row.title));
        assert.ok(paths.every(value => !/^(?:[A-Za-z]:|[\\/])/.test(value)), 'Node paths stay inside the saved source');
        await graph.waitFor({ state: 'hidden' });
        await selectPlanMode(plan, 'DAG');
        const menu = plan.locator('.計画表示切替 details[open] summary');
        if (await menu.count()) await menu.click();
        await zoom.waitFor();
        console.log('plan round trip', await original.evaluate(element => ({attached:element.isConnected,visible:element.getClientRects().length>0})),await zoom.inputValue(),await source.count());
        assert.ok(await original.evaluate(element => element.isConnected && element.getClientRects().length > 0));
        assert.equal(await zoom.inputValue(), maximum);
        assert.equal(await source.count(), 1);
        assert.equal(await graph.locator(`[data-ノード-id="${id}"][aria-pressed="true"]`).count(), 1);
        assert.deepEqual(await canvas.evaluate(element => [element.scrollLeft, element.scrollTop]), scroll);
        console.log('plan restored', { zoom: maximum, scroll, id });
        return maximum;
    } finally {
        await original.dispose();
    }
}

import assert from 'node:assert/strict';
import { treeDocument } from './ManagerTreeDom.mjs';

async function selectView(document, name) {
    const tab = document.getByRole('tab', { name, exact:true });
    await tab.click();
    await document.locator('[role=tab][aria-selected=true]').filter({hasText:name}).waitFor();
}

export async function verifyTableDocument(page, databaseId, tableId, otherKind, otherId) {
    const table = await treeDocument(page,databaseId,'Table',tableId);
    const document = await table.open();
    assert.deepEqual((await document.locator(':scope > [role=tablist] [role=tab]').allTextContents()).map(text=>text.trim()),['C#','データ','アクセス履歴']);
    await selectView(document,'データ');
    const rows = document.locator('[data-grid-row-select]');
    await rows.nth(2).waitFor();
    assert.equal(await rows.count(),3);
    await selectView(document,'C#');
    const other=await treeDocument(page,databaseId,otherKind,otherId);
    await table.expand();
    const columns=table.row.locator('xpath=following-sibling::*[1][@data-tree-children]');
    const row=columns.locator('.ツリー列行').first();
    await row.press('F2');
    const name=columns.locator('[data-column-name-input]');
    const original=await name.inputValue();
    await name.fill('DisplayTitle');
    const identity=await document.elementHandle();
    await other.row.locator(':scope > .対象内容 .対象名').first().click();
    assert.equal(await name.inputValue(),'DisplayTitle');
    assert.ok(await name.evaluate(el=>el===el.ownerDocument.activeElement));
    assert.equal(await table.row.getAttribute('data-選択中'),'true');
    await name.press('Escape');
    await columns.locator('[data-column-name-input]').waitFor({state:'detached'});
    assert.equal(await columns.locator('[data-列名]').first().getAttribute('data-列名'),original);
    await other.open();
    await table.open();
    assert.ok(await document.evaluate((el,previous)=>el===previous,identity),'Reopening reuses the document');
    await identity.dispose();
    console.log('CHECK table row count, document identity, inline edit and cancel');
}

export async function verifyStageSupport(page) {
    const observations = [];
    const run = async (view, kind) => {
        const measure = view.getByRole('checkbox', {name:'計測あり', exact:true});
        const result = view.locator('summary:visible').filter({hasText:/^最終コード/}).locator('..');
        const execute = view.getByRole('button', {name:'この段階を実行', exact:true});
        const status = result.locator(':scope > [role=status]');
        const output = result.locator(':scope > output, .データ表');
        await measure.check();
        await execute.click();
        await status.waitFor();
        const reason = await status.innerText();
        assert.equal(await result.locator(':scope > p code').count(), 0);
        assert.equal(await output.count(), 0);
        await measure.uncheck();
        await execute.click();
        await output.waitFor();
        const values = kind==='Items'
            ? await output.locator('textarea.セル入力').evaluateAll(cells=>cells.map(cell=>cell.value))
            : [await output.innerText()];
        assert.deepEqual(values, kind==='Items' ? ['2','3'] : ['6']);
        assert.equal(await status.count(), 0);
        observations.push({kind, reason, values});
    };
    await page.locator('aside [data-対象-id="db:visual-db"] > .対象内容 > .対象名').click();
    await page.getByRole('tab', {name:'C#クエリ',exact:true}).click();
    const editor=page.locator('section[data-query-run-scope=editor][aria-label="C#クエリ"]');
    await editor.locator('.コード操作枠 textarea').fill('q.Items.Where(x => x.Id > 1).Select(x => x.Id).ToArray()');
    await run(editor,'Items');
    const view=await (await treeDocument(page,'db:visual-db','Function','Amount')).open();
    await selectView(view,'データ');
    await view.getByRole('textbox', { name:'引数 orderId', exact:true }).fill('10');
    await run(view,'Amount');
    assert.deepEqual(observations.map(row=>row.reason),Array(2).fill('この段階は計測に対応していません。「計測あり」を外すと実行できます。'));
    return {stageSupport:observations};
}

export async function verifyStageReplayVisibility(page) {
    await page.locator('aside [data-対象-id="db:visual-db"] > .対象内容 > .対象名').click();
    const tab = name => page.getByRole('tab', {name,exact:true});
    await tab('C#クエリ').click();
    const view = page.locator('section[data-query-run-scope=editor][aria-label="C#クエリ"]');
    const editor = view.locator('.コード操作枠 textarea');
    await editor.fill('new[]{2,-1,3}.Where(x=>10/x>0).Count()');
    await view.getByLabel('実行・表示する段階').selectOption('AfterPipelineOptimization');
    for (const name of ['計測あり', '行の流れを記録']) {
        await view.getByRole('checkbox', {name, exact:true}).check();
    }
    await view.getByRole('button', {name:'この段階を実行'}).click();
    const panel = view.locator('summary').filter({hasText:'行の流れを再生'}).locator('..');
    await panel.locator(':scope > summary').click();
    const range = panel.locator('input[type=range]');
    const duration = Number(await range.getAttribute('max'));
    assert.ok(duration > 1);
    const play = panel.getByRole('button', {name:'再生',exact:true});
    const start = Math.floor(duration / 2);
    await range.fill(String(start));
    await play.click();
    await panel.getByRole('button', {name:'停止',exact:true}).waitFor();
    await tab('SQLクエリ').click();
    await view.waitFor({state:'hidden'});
    await panel.locator('button').filter({hasText:/^再生$/}).waitFor({state:'attached'});
    const paused = Number(await range.inputValue());
    assert.ok(start <= paused && paused < duration, `Replay moved from ${start} to ${paused} of ${duration}`);
    await tab('C#クエリ').click();
    await view.waitFor();
    assert.equal(Number(await range.inputValue()), paused);
    await play.click();
    await panel.getByRole('button', {name:'停止',exact:true}).waitFor();
    await play.waitFor();
    assert.equal(Number(await range.inputValue()), duration);
    const identity = panel.locator(':scope > p').filter({hasText:/[0-9a-f]{8}-[0-9a-f]{4}-/i});
    const previous = await identity.innerText();
    await view.getByRole('button', {name:'この段階を実行'}).click();
    await identity.filter({hasNotText:previous}).waitFor({state:'attached'});
    assert.equal(Number(await range.inputValue()), 0);
    return { start, paused, duration, resumedToEnd:true, newExecutionStartsAtZero:true };
}

export async function verifyObjectDocuments(page, { artifactDirectory }) {
    const { join } = await import('node:path');
    const check = (value, message) => assert.ok(value,message);
    const databaseId='db:visual-db';
    const tree = page.locator(`[data-db-tree="${databaseId}"]`);
    const active = () => page.locator('.対象文書:visible');
    await verifyTableDocument(page,databaseId,'Items','Function','Amount');
    const functionView = await (await treeDocument(page,databaseId,'Function','Amount')).open();
    await selectView(functionView,'データ');
    await functionView.getByRole('textbox', { name: '引数 orderId', exact: true }).fill('10');
    const runScalar = async (view, expected) => {
        await view.getByRole('button', { name: '実行', exact: true }).click();
        const value = view.getByRole('status', { name: '戻り値', exact: true });
        await value.waitFor();
        assert.equal((await value.innerText()).trim(), expected);
    };
    await runScalar(functionView, '6');
    const registered = tree.locator('[data-対象-id="query:registered:arithmetic-fork"]');
    check(await registered.count() === 1, 'Registered queries are listed as functions');
    await registered.click();
    await tree.locator('[data-対象-id^="query:registered:"][data-選択中="true"]').waitFor();
    await selectView(active(), 'データ');
    await runScalar(active(), '11');
    await page.screenshot({ path: join(artifactDirectory, 'registered-function.png'), fullPage: true });
    const db=page.locator(`aside [data-対象-id="${databaseId}"]`);
    await db.locator(':scope > .対象内容 > .対象名').click();
    await db.and(page.locator('[data-選択中=true]')).waitFor();
    assert.match(await db.locator('.DBツリー公開版').innerText(),/v1$/);
    await page.locator('.対象文書:visible').waitFor({ state: 'hidden' });
    check(await page.locator('.対象文書:visible').count() === 0, 'DB selection opens DB information');
    check(await page.locator('.作業領域 .オブジェクトカード:visible').count() === 0, 'DB information has no duplicate object cards');
    await page.screenshot({ path: join(artifactDirectory, 'database-information.png'), fullPage: true });
    return { objectDocuments: true, tableRows: 3, inlineEditCancelled: true, documentReuse: true, functionValue: 6, registeredFunctionValue: 11 };
}

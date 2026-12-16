import { mkdir, writeFile } from 'node:fs/promises';
import path from 'node:path';
import assert from 'node:assert/strict';

// 再読み込み後は分類の開閉状態に依存せず、対象の DB の中だけを探す。
export async function treeDocument(page, databaseId, kind, id) {
    await page.locator('[data-interactive-ready="true"] [data-browser-state="true"]').waitFor({state:'attached'});
    const sidebar = page.locator('aside.ナビゲーション');
    const expand = async row => {
        const button = row.locator(':scope > .対象内容 > button.枝の開閉');
        if (await button.getAttribute('aria-expanded') === 'false') await button.click();
        await button.and(page.locator('[aria-expanded="true"]')).waitFor();
    };
    await expand(sidebar.locator(`[data-対象-id="${databaseId}"]`));
    const tree = sidebar.locator(`[data-db-tree="${databaseId}"]`);
    await expand(tree.locator(`[data-対象-id="group:${kind}:"]`));
    const prefix = kind === 'Table' ? 'table' : 'query';
    const row = tree.locator(`[data-対象-id="${prefix}:${id}"]`);
    const document = page.locator(`[data-文書対象="${id}"]:visible`);
    const open = async () => {
        await row.locator(':scope > .対象内容 .対象名').first().click();
        await row.and(page.locator('[data-選択中="true"]')).waitFor();
        await document.waitFor();
        assert.equal(await page.locator('.対象文書:visible').count(), 1);
        return document;
    };
    return {tree, row, document, open, expand: () => expand(row)};
}

// 呼出元の隔離 Manager で、開閉だけでは現在の文書・表示が変わらないことを検査する。
export async function verifyManagerTreeExpansion(page, {artifactDirectory, databaseId='db:visual-db', tableId='Items'}={}) {
    if (!artifactDirectory || !path.resolve(artifactDirectory).toLowerCase().startsWith('f:\\seamless\\')) throw new Error('Supply an owned artifact directory within F:/Seamless.');
    await mkdir(artifactDirectory,{recursive:true});
    const db=page.locator(`aside [data-対象-id="${databaseId}"]`);
    const caret=row=>row.locator(':scope > .対象内容 > button.枝の開閉');
    const before=await caret(db).getAttribute('aria-expanded');
    await db.locator(':scope > .対象内容 > .対象名').click();
    await db.and(page.locator('[data-選択中=true]')).waitFor();
    assert.equal(await caret(db).getAttribute('aria-expanded'),before);
    const table=await treeDocument(page,databaseId,'Table',tableId);
    const document=await table.open();
    const identity=await document.elementHandle();
    const selected=document.locator(':scope > [role=tablist] [role=tab][aria-selected=true]');
    const view=await selected.textContent();
    assert.ok(view);
    const observations=[];
    const verify=async()=>{
        assert.ok(await document.evaluate((el,prior)=>el===prior,identity));
        assert.equal(await selected.textContent(),view);
        assert.equal(await table.row.getAttribute('data-選択中'),'true');
    };
    const set=async(row,expanded,key)=>{
        const button=caret(row);
        await button.press(key ?? (expanded?'ArrowRight':'ArrowLeft'));
        await button.and(page.locator(`[aria-expanded="${expanded}"]`)).waitFor();
        const children=row.locator('xpath=following-sibling::*[1][@data-tree-children]');
        await children.and(page.locator(expanded?'[data-tree-children]:not([inert])':'[inert]')).waitFor({state:'attached'});
        await verify();
    };
    const exercise=async(row,key)=>{
        const original=await caret(row).getAttribute('aria-expanded');
        await set(row,false);
        await set(row,true,key);
        const id=await row.getAttribute('data-対象-id');
        if(id==='group:Schema:'){
            // 閉じる途中は見えていても操作できない。親が開いている間に子を操作する。
            const schemas=table.tree.locator('[data-対象-id^="schema:"]');
            for(const schema of await schemas.all())await exercise(schema,'Enter');
        }
        if(original==='false')await set(row,false);
        observations.push(id);
    };
    try {
        await set(db,false);
        await page.screenshot({path:path.join(artifactDirectory,'tree-collapsed.png')});
        await set(db,true);
        const groups=table.tree.locator('[data-対象-id^="group:"]:visible');
        const ids=await groups.evaluateAll(rows=>rows.map(row=>row.getAttribute('data-対象-id')));
        assert.ok(ids.includes('group:Table:'));
        for(const id of ids)await exercise(table.tree.locator(`[data-対象-id="${id}"]`));
        await page.screenshot({path:path.join(artifactDirectory,'tree-expanded.png')});
        const evidence={passed:true,physicalInput:false,writes:false,observations};
        await writeFile(path.join(artifactDirectory,'tree.json'),JSON.stringify(evidence,null,2));
        console.log('CHECK branch expansion preserves active document',observations.length);
        return evidence;
    } finally { await identity.dispose(); }
}

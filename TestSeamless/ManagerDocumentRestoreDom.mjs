import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, writeFile } from 'node:fs/promises';
import { join, resolve } from 'node:path';

import { treeDocument } from './ManagerTreeDom.mjs';

async function sidebarKey(page) {
    await page.waitForFunction(()=>Object.keys(localStorage).some(key=>key.startsWith('Seamless.Manager.Sidebar.v1.')));
    return page.evaluate(() => {
        const keys = Object.keys(localStorage).filter(key => key.startsWith('Seamless.Manager.Sidebar.v1.'));
        if (keys.length !== 1) throw new Error('Expected exactly one authenticated instance key.');
        return keys[0];
    });
}

export async function verifyTableRestoration(page, databaseId, first, second) {
    const key = await sidebarKey(page);
    const tab = (doc, name) => doc.getByRole('tab', {name, exact:true});
    const selected = (doc, name) => tab(doc,name).and(page.locator('[aria-selected=true]')).waitFor();
    const open = async name => (await treeDocument(page,databaseId,'Table',name)).open();
    const doc = await open(first);
    await tab(doc,'データ').click();
    await selected(doc,'データ');
    const identity = await doc.elementHandle();
    await open(second);
    await open(first);
    await selected(doc,'データ');
    assert.ok(await doc.evaluate((current,previous)=>current===previous,identity),'Same table document after returning');
    await identity.dispose();
    const current = await open(second);
    await selected(current,'データ');
    await tab(current,'C#').click();
    await selected(current,'C#');
    await page.waitForFunction(({key,first,second})=>{
        const state=JSON.parse(localStorage.getItem(key));
        return state.documents?.[state.selectedDocument]?.objectId===second && state.documents[state.selectedDocument].view==='C#' &&
            state.documents.some(d=>d.objectId===first && d.view==='データ');
    },{key,first,second});
    const read = () => page.evaluate(key=>JSON.parse(localStorage.getItem(key)),key);
    const original = await read();
    for (const id of [first,second]) assert.equal(original.documents.filter(d=>d.objectId===id).length,1);
    await page.reload();
    await selected(current,'C#');
    const restored=await read();
    assert.deepEqual(restored.documents,original.documents);
    assert.equal(restored.selectedDocument,original.selectedDocument);
    const hidden=page.locator(`[data-文書対象="${first}"]`);
    assert.equal(await hidden.locator('[role=tab][aria-selected=true]').textContent(),'データ');
    await open(first);
    await selected(doc,'C#');
    await page.waitForFunction(({key,first})=>{
        const state=JSON.parse(localStorage.getItem(key));
        const selected=state.documents?.[state.selectedDocument];
        return selected?.objectId===first && selected.view==='C#';
    },{key,first});
    console.log('CHECK table reuse and restored selection');
    const mismatch = structuredClone(original);
    mismatch.documents[mismatch.selectedDocument].version++;
    await page.evaluate(({key,mismatch})=>localStorage.setItem(key,JSON.stringify(mismatch)),{key,mismatch});
    await page.reload();
    await page.getByRole('status').filter({hasText:'選択されていた文書を復元できませんでした'}).waitFor();
    assert.equal(await page.locator('.対象文書:visible').count(),0);
    assert.equal(await page.locator(`[data-文書対象="${second}"]`).count(),0);
    await open(second);
    await tab(current,'C#').click();
    await selected(current,'C#');
    console.log('CHECK stale selection rejected, manual reopen OK');
    const table=await treeDocument(page,databaseId,'Table',first);
    await table.open();
    await table.expand();
    await table.tree.locator('[data-列名="ID"]:visible .ツリー列行').first().press('F2');
    const field=table.tree.locator('[data-column-name-input]:visible');
    const marker='Unsaved_'+randomUUID().replaceAll('-','');
    await field.fill(marker);
    await page.getByRole('status').filter({hasText:'未保存の変更がある文書は復元情報に含めません'}).waitFor();
    await page.waitForFunction(({key,first})=>!JSON.parse(localStorage.getItem(key)).documents.some(doc=>doc.objectId===first),{key,first});
    const editing=await read();
    assert.equal(editing.selectedDocument,null);
    assert.ok(!JSON.stringify(editing).includes(marker));
    await field.press('Escape');
    await page.waitForFunction(({key,first})=>{
        const state=JSON.parse(localStorage.getItem(key));
        return state.documents?.[state.selectedDocument]?.objectId===first;
    },{key,first});
    console.log('CHECK unsaved tree input excluded and cancellation restored reference');
}

// 呼出元が所有する隔離Managerと新規ブラウザーContextを使う。DBの保存・適用・クエリ実行は行わない。
export async function verifyManagerDocumentRestoration(page, {
    artifactDirectory, assetHashes, databaseId = 'db:visual-db', databaseName = 'VisualPlanDemo',
    tableId = 'Items', viewId = 'ItemList', functionId = 'Amount'
}) {
    const directory = resolve(artifactDirectory ?? '');
    if (!/^f:[\\/]seamless[\\/]/iu.test(directory) && !directory.startsWith('/mnt/f/Seamless/')) throw new Error('An owned F:/Seamless artifact directory is required.');
    if (!assetHashes?.['browser-state.js']) throw new Error('Supply hashes of the fixed candidate assets.');
    await mkdir(directory, { recursive: true });
    const proof = { passed: false, physicalInput: false, databaseWrites: false, databaseUpgradePerformed: false, steps: [] };
    const digest = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
    const mark = async (stage, data = {}) => { proof.steps.push({ stage, at: new Date().toISOString(), ...data }); await writeFile(join(directory, 'document-restoration-proof.json'), JSON.stringify(proof, null, 2)); };
    const ready = async () => page.waitForFunction(() => { const root = document.querySelector('.管理ワークスペース'); return root?.dataset.interactiveReady === 'true' && !root.inert; });
    const origin = new URL(page.url()).origin;
    const open = async (kind,id) => (await treeDocument(page,databaseId,kind,id)).open();
    const active = page.locator('.対象文書:visible');
    const select = async name => {
        const tab=active.getByRole('tab',{name,exact:true});
        await tab.click();
        await tab.and(page.locator('[aria-selected=true]')).waitFor();
    };
    const reload = async () => {
        await page.reload();
        await ready();
        await page.locator('[data-browser-state=true]').waitFor({state:'attached'});
        assert.equal(new URL(page.url()).origin,origin);
    };
    try {
        await ready();
        await page.locator('aside.ナビゲーション').getByRole('group',{name:databaseName,exact:true}).locator(':scope > .対象内容 > .対象名').click();
        for (const [name, expected] of Object.entries(assetHashes)) {
            assert.match(expected, /^[a-f\d]{64}$/iu);
            const url = new URL('_content/Seamless.Management.Components/' + name, await page.evaluate(() => document.baseURI));
            const response = await page.request.get(url.toString(), { headers: { 'Accept-Encoding': 'identity' } }); assert.equal(response.status(), 200);
            assert.equal(createHash('sha256').update(await response.body()).digest('hex').toLowerCase(), expected.toLowerCase(), 'Asset ' + name);
        }
        const key=await sidebarKey(page);
        const read=()=>page.evaluate(key=>JSON.parse(localStorage.getItem(key)),key);
        const replace=async state=>{
            await page.evaluate(({key,state})=>localStorage.setItem(key,JSON.stringify(state)),{key,state});
            await reload();
        };
        const plan='C#・実行計画';
        await open('Table',tableId);
        await select('C#');
        await open('View',viewId);
        await select(plan);
        const fn=await open('Function',functionId);
        await select('データ');
        const parameter=fn.getByRole('textbox',{name:'引数 orderId',exact:true});
        await parameter.fill('987654321');
        await select(plan);
        await page.waitForFunction(({key,functionId})=>{
            const state=JSON.parse(localStorage.getItem(key));
            const doc=state.documents?.[state.selectedDocument];
            return doc?.objectId===functionId && doc.view==='実行計画';
        },{key,functionId});
        const original=await read();
        assert.deepEqual(original.documents.map(doc=>[doc.kind,doc.objectId,doc.view]),[
            ['Database','','DB情報'],['Table',tableId,'C#'],['View',viewId,'実行計画'],['ScalarFunction',functionId,'実行計画']
        ]);
        assert.doesNotMatch(JSON.stringify(original),/987654321|"(?:arguments|source|sourceCode|rows|token)"/iu);
        await mark('FourDocumentReferencesStored',{sha256:digest(original),assetsVerified:Object.keys(assetHashes)});
        await reload();
        await fn.locator('[role=tab][aria-selected=true]').filter({hasText:plan}).waitFor();
        assert.deepEqual((await read()).documents,original.documents);
        await select('データ');
        assert.notEqual(await parameter.inputValue(),'987654321');
        await open('View',viewId);
        await open('Table',tableId);
        await active.getByRole('tab',{name:'C#',exact:true}).and(page.locator('[aria-selected=true]')).waitFor();
        await mark('ReloadRestoresSelectionAndReferencesWithoutArguments');
        const mismatch=structuredClone(original);
        mismatch.documents[mismatch.selectedDocument].version++;
        await replace(mismatch);
        await page.getByRole('status').filter({hasText:'定義版・成果物または下書きが変わった文書は復元しませんでした。'}).waitFor();
        assert.equal(await active.count(),0);
        assert.equal(await page.locator(`[data-文書対象="${functionId}"]`).count(),0);
        await open('Function',functionId);
        await mark('VersionMismatchRejected',{fixtureInjectedMismatch:true,alteredReferenceHash:digest(mismatch)});
        const table=await treeDocument(page,databaseId,'Table',tableId);
        await table.open();
        await table.expand();
        const column=table.row.locator('xpath=following-sibling::*[1][@data-tree-children]').locator('[data-列名]').first();
        const originalName=await column.getAttribute('data-列名');
        await column.locator('.ツリー列行').press('F2');
        const marker='Unsaved_'+randomUUID().replaceAll('-','');
        await table.tree.locator('[data-column-name-input]:visible').fill(marker);
        await page.waitForFunction(({key,tableId})=>!JSON.parse(localStorage.getItem(key)).documents.some(doc=>doc.objectId===tableId),{key,tableId});
        const editing=await read();
        assert.equal(editing.selectedDocument,null);
        assert.ok(!JSON.stringify(editing).includes(marker));
        // CDP の起動側ではダイアログを自動処理せず、この検証だけが応答する。
        const confirmLeave=page.waitForEvent('dialog').then(async dialog=>{
            assert.equal(dialog.type(),'beforeunload');
            await dialog.accept();
        });
        await Promise.all([confirmLeave,reload()]);
        assert.ok(editing.openDatabaseIds.includes(databaseId));
        await page.locator(`aside [data-対象-id="${databaseId}"] > .対象内容 > .枝の開閉[aria-expanded=true]`).waitFor();
        const reopened=await treeDocument(page,databaseId,'Table',tableId);
        assert.equal(await page.locator(`[data-文書対象="${tableId}"]`).count(),0);
        await reopened.open();
        await reopened.expand();
        assert.equal(await column.getAttribute('data-列名'),originalName);
        await mark('UnsavedColumnExcludedAndServerDefinitionPreserved');
        await page.waitForFunction(({key,tableId})=>{
            const state=JSON.parse(localStorage.getItem(key));
            return state.documents?.[state.selectedDocument]?.objectId===tableId;
        },{key,tableId});
        await reopened.row.press('Control+k');
        const commands=page.getByRole('dialog',{name:'操作メニュー'});
        await commands.getByRole('textbox').fill('この表示を閉じる');
        await commands.getByRole('menuitem',{name:'この表示を閉じる'}).click();
        await reopened.document.waitFor({state:'hidden'});
        await page.waitForFunction(({key,tableId})=>!JSON.parse(localStorage.getItem(key)).documents.some(d=>d.objectId===tableId),{key,tableId});
        await mark('CloseCurrentDocumentViaCommandPalette');
        await replace(original);
        await fn.locator('[role=tab][aria-selected=true]').filter({hasText:plan}).waitFor();
        proof.passed = true; await mark('Completed'); return proof;
    } catch (error) {
        proof.failure = String(error); await writeFile(join(directory, 'document-restoration-proof.json'), JSON.stringify(proof, null, 2)); throw error;
    }
}

// 実サーバーが返したView専用利用者のUserInfoと、その利用者で認証した新規Contextを呼出元が用意する。
// 所有者セッションのDOMやlocalStorageだけを書き換えて権限不足を模擬しない。
export async function verifyViewOnlyDocumentRestoration(page, { artifactDirectory, seed, userInfo, databaseName = 'VisualPlanDemo' }) {
    const directory = resolve(artifactDirectory ?? '');
    if (!/^f:[\\/]seamless[\\/]/iu.test(directory) && !directory.startsWith('/mnt/f/Seamless/')) throw new Error('An owned F:/Seamless artifact directory is required.');
    const grants = userInfo?.grants?.filter(grant => grant.database === '*' || grant.database === databaseName);
    if (!userInfo?.name || userInfo.disabled || !grants?.length || grants.some(grant => grant.permissions !== 1)) throw new Error('Supply actual server UserInfo showing View-only grants for the fixture database.');
    if (seed?.format !== 4 || !seed.documents?.length) throw new Error('Supply the previously observed exact document-reference state.');
    await mkdir(directory, { recursive: true });
    const proof = { passed: false, physicalInput: false, databaseWrites: false, currentContract: 'GetDefinition requires View and Edit', source: 'Authenticated View-only user; saved reference metadata fixture' };
    try {
        const ready = () => page.waitForFunction(() => { const root = document.querySelector('.管理ワークスペース'); return root?.dataset.interactiveReady === 'true' && !root.inert; });
        await ready(); assert.equal((await page.locator('.利用者名').innerText()).trim(), userInfo.name);
        assert.equal(await page.locator('.対象文書').count(), 0, 'Use a fresh View-only session.');
        const suffix = '.' + Buffer.from(userInfo.name).toString('base64');
        const key = await page.evaluate(suffix => { const keys = Object.keys(localStorage).filter(key => /^Seamless\.Manager\.Sidebar\.v1\.[0-9a-f]{32}\./u.test(key) && key.endsWith(suffix)); if (keys.length !== 1) throw new Error('Missing authenticated View-only browser key.'); return keys[0]; }, suffix);
        const state = structuredClone(seed); state.openDatabaseIds = [];
        await page.evaluate(({ key, state }) => localStorage.setItem(key, JSON.stringify(state)), { key, state });
        const origin = new URL(page.url()).origin; await page.reload({ waitUntil: 'domcontentloaded' }); await ready(); assert.equal(new URL(page.url()).origin, origin);
        await page.getByRole('status').filter({ hasText: '文書の参照権限が不足しているため、復元しませんでした。' }).waitFor();
        assert.equal(await page.locator('.対象文書').count(), 0); assert.equal(await page.getByRole('textbox', { name: '対象のC#', exact: true }).count(), 0);
        proof.passed = true; proof.documentCount = state.documents.length; proof.referenceHash = createHash('sha256').update(JSON.stringify(state)).digest('hex');
        await page.screenshot({ path: join(directory, 'view-only-restoration-denied.png'), fullPage: false }); return proof;
    } catch (error) { proof.failure = String(error); throw error; }
    finally { await writeFile(join(directory, 'view-only-restoration-proof.json'), JSON.stringify(proof, null, 2)); }
}

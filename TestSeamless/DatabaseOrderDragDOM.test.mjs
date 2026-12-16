import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { assets, loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
const css = await readFile(new URL('db-order.css', assets), 'utf8');
async function fixture() {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent(`<style>${css}.対象行{height:40px;width:300px;display:flex;align-items:center}button{width:32px;height:32px}.移動プレビュー,.挿入位置{position:fixed;pointer-events:none;background:green;z-index:9999}</style><div id="root"><div class="DB一覧">${['a','b','c'].map(id => `<div class="対象行" id="${id}" data-db-order-row="db:${id}" data-db-order-enabled="true" aria-label="DB ${id}" tabindex="0"><button id="handle-${id}" data-db-order-handle="db:${id}">…</button>${id}</div>`).join('')}<div id="schema" class="対象行" tabindex="0">Schema</div></div><div class="対象行"><button id="object" data-object-order-handle="table:x" draggable="true">Table</button></div><div id="view" class="対象行">View</div><input id="input"></div>`);
    await page.evaluate(async () => {
        const module = await import('/interaction.js'); window.calls = []; window.clicks = [];
        document.addEventListener('pointerdown', event => window.dragPointer = event.pointerId);
        window.engine = module.初期化(document.querySelector('#root'), { async invokeMethodAsync(...args) {
            window.calls.push(args);
            if (args[0] === 'DB表示順ドロップAsync') return window.dropResult;
        } });
        document.querySelector('#root').addEventListener('click', event => window.clicks.push(event.target.id));
    });
    return page;
}
async function point(page, selector, fraction = .5) { const rect = await page.locator(selector).boundingBox(); return { x: rect.x + rect.width / 2, y: rect.y + rect.height * fraction }; }
async function start(page, id = 'a') { const p = await point(page, '#handle-' + id); await page.mouse.move(p.x, p.y); await page.mouse.down(); }
async function move(page, selector, fraction) { const p = await point(page, selector, fraction); await page.mouse.move(p.x, p.y, { steps: 3 }); }
test('DB handle drag shows a horizontal insertion line and drops before or after without selecting', async () => {
    const page = await fixture(); try {
        await start(page); await move(page, '#c', .2);
        assert.equal(await page.locator('#root').evaluate(root => root.classList.contains('DB表示移動中')), true);
        const line = await page.locator('.挿入位置').boundingBox(); assert.equal(line.height, 3); assert.equal(line.width, 300);
        assert.equal(await page.locator('#c').evaluate(row => getComputedStyle(row).cursor), 'grabbing');
        await page.mouse.up(); await page.waitForFunction(() => window.calls.length === 1);
        assert.deepEqual(await page.evaluate(() => window.calls), [['DB表示順ドロップAsync','db:a','db:c',true]]);
        assert.deepEqual(await page.evaluate(() => window.clicks), []);
        await start(page); await move(page, '#b', .8); await page.mouse.up();
        await page.waitForFunction(() => window.calls.length === 2); assert.equal(await page.evaluate(() => window.calls[1][3]), false);
    } finally { await page.close(); }
});
test('DBの表示順は移動成功時だけ確認音を出し、拒否や破棄後の応答では鳴らさない', async () => {
    const page = await fixture();
    try {
        await page.evaluate(() => {
            window.confirmations = 0;
            window.dropResult = false;
            document.addEventListener('seamless-ui-sound', event => {
                if (event.detail === 'confirm') window.confirmations++;
            });
        });
        for (const target of ['#b','#c']) {
            await start(page); await move(page,target,.2); await page.mouse.up();
            await page.evaluate(() => { window.dropResult = true; });
        }
        await page.evaluate(() => { window.dropResult = new Promise(resolve => { window.finishDrop = resolve; }); });
        await start(page); await move(page,'#c',.2); await page.mouse.up();
        await page.evaluate(() => { window.engine.dispose(); window.finishDrop(true); });
        assert.equal(await page.evaluate(() => window.calls.length),3);
        assert.equal(await page.evaluate(() => window.confirmations),1);
    } finally { await page.close(); }
});
test('Escape and pointer cancellation discard the move and its decorations', async () => {
    const page = await fixture(); try {
        await start(page); await move(page, '#c', .3); await page.keyboard.press('Escape'); await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), []); assert.equal(await page.locator('.挿入位置').count(), 0);
        await start(page); await move(page, '#b', .3); await page.evaluate(() => document.dispatchEvent(new PointerEvent('pointercancel', { bubbles: true, pointerId: window.dragPointer }))); await page.mouse.up();
        assert.equal(await page.locator('.移動プレビュー').count(), 0); assert.deepEqual(await page.evaluate(() => window.calls), []);
    } finally { await page.close(); }
});
test('unavailable DBs and schema or view targets are forbidden and never receive a DB drop', async () => {
    const page = await fixture(); try {
        await page.locator('#b').evaluate(row => row.dataset.dbOrderEnabled = 'false');
        for (const target of ['#b','#schema','#view']) {
            await start(page); await move(page, target, .5); assert.equal(await page.locator('#root').evaluate(root => root.classList.contains('DB表示移動禁止')), true);
            assert.equal(await page.locator(target).evaluate(row => getComputedStyle(row).cursor), 'not-allowed'); await page.mouse.up();
        }
        await start(page, 'b'); await move(page, '#c', .3); await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), []);
    } finally { await page.close(); }
});
test('ordinary click and keyboard menu work and unrelated drags never reorder databases', async () => {
    const page = await fixture(); try {
        await page.locator('#handle-a').click(); assert.deepEqual(await page.evaluate(() => window.clicks), ['handle-a']);
        await page.locator('#handle-a').evaluate(button => button.setAttribute('data-メニュー起点', 'db:a'));
        await page.locator('#a').evaluate(row => row.setAttribute('data-対象-id', 'db:a'));
        await page.locator('#a').focus(); await page.keyboard.press('Shift+F10');
        assert.deepEqual(await page.evaluate(() => window.clicks), ['handle-a','handle-a']);
        assert.deepEqual(await page.evaluate(() => window.calls), []);
        const p = await point(page, '#object'); await page.mouse.move(p.x,p.y); await page.mouse.down(); await move(page, '#view', .5); await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), []);
    } finally { await page.close(); }
});
test('startup inert, source removal, permission changes and disposal cannot commit a drag', async () => {
    const page = await fixture(); try {
        await page.locator('#root').evaluate(root => root.inert = true); await start(page); await move(page, '#c', .3); await page.mouse.up();
        await page.locator('#root').evaluate(root => root.inert = false); await start(page); await move(page, '#c', .3);
        await page.locator('#a').evaluate(row => row.dataset.dbOrderEnabled = 'false'); await page.mouse.up();
        await page.locator('#a').evaluate(row => row.dataset.dbOrderEnabled = 'true'); await start(page); await move(page, '#c', .3); await page.locator('#a').evaluate(row => row.remove()); await page.mouse.up();
        await start(page, 'b'); await move(page, '#c', .3); await page.evaluate(() => window.engine.dispose()); await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), []); assert.equal(await page.locator('.移動プレビュー').count(), 0);
    } finally { await page.close(); }
});
test('dragging the row text or composing in another input does not start a DB drag', async () => {
    const page = await fixture(); try {
        const p = await point(page, '#a'); await page.mouse.move(p.x,p.y); await page.mouse.down(); await move(page, '#c', .3); await page.mouse.up();
        await page.locator('#input').focus(); await page.locator('#input').evaluate(input => input.dispatchEvent(new CompositionEvent('compositionstart', { bubbles: true })));
        await page.locator('#input').press('Escape'); assert.deepEqual(await page.evaluate(() => window.calls), []);
    } finally { await page.close(); }
});

test('DB 移動を Esc で中断してもキーボードからの次のクリックを奪わない', async () => {
    const page = await fixture();
    try {
        await start(page);
        await move(page, '#c', .3);
        await page.keyboard.press('Escape');
        await page.locator('#handle-b').press('Enter');
        await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), []);
        assert.deepEqual(await page.evaluate(() => window.clicks), ['handle-b']);
    } finally { await page.close(); }
});
test('別の指の取り消しが DB の並べ替えに干渉しない', async () => {
    const page = await fixture();
    try {
        await start(page);
        await move(page, '#c', .3);
        await page.evaluate(() => document.dispatchEvent(new PointerEvent('pointercancel', { pointerId: 99, pointerType:'touch' })));
        await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), [['DB表示順ドロップAsync','db:a','db:c',true]]);
    } finally { await page.close(); }
});

test('メニューのない DB 行の名前をドラッグして表示順を確定する', async () => {
    const page = await fixture();
    try {
        await page.locator('#a').evaluate(row => {
            row.innerHTML='<div class="対象内容" data-db-order-handle="db:a"><span class="対象名">Sample</span></div>';
        });
        const p = await point(page, '.対象名');
        await page.mouse.move(p.x,p.y);
        await page.mouse.down();
        await move(page, '#c', .7);
        await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls), [['DB表示順ドロップAsync','db:a','db:c',false]]);
    } finally { await page.close(); }
});

test('オブジェクトのドラッグは非表示・行の差し替え・権限喪失で中止し、成功した移動だけ通知する', async () => {
    const page = await newPage();
    try {
        await loadEditorPage(page);
        const result = await page.evaluate(async () => {
            const { initialize } = await import('/object-order.js');
            const root = document.createElement('div');
            root.dataset.interactiveReady = 'true';
            document.body.append(root);
            root.innerHTML = ['a','b'].map(id => `<div data-対象-id="table:${id}" data-object-order-group="g" data-object-order-enabled="true"><button draggable="true" data-object-order-handle="table:${id}">${id}</button></div>`).join('');
            const [a,b] = root.children;
            let calls = 0, sounds = 0, clicks = 0, accepted = false;
            root.addEventListener('seamless-ui-sound', () => sounds++);
            a.addEventListener('click', () => clicks++);
            const engine = initialize(root, { async invokeMethodAsync() { calls++; return accepted; } });
            const drag = async change => {
                const dataTransfer = new DataTransfer();
                const fire = (node,type) => node.dispatchEvent(new DragEvent(type,{ bubbles:true,cancelable:true,dataTransfer }));
                fire(a.firstChild,'dragstart');
                fire(b,'dragover');
                change();
                fire(b,'drop');
                await Promise.resolve();
                if (b.hasAttribute('data-object-drop-position') || a.classList.contains('オブジェクト表示順ドラッグ中')) throw new Error('drag not cleared');
            };
            await drag(() => a.hidden = true); a.hidden = false;
            await drag(() => root.inert = true); root.inert = false;
            await drag(() => a.setAttribute('data-対象-id','table:new')); a.setAttribute('data-対象-id','table:a');
            await drag(() => b.dataset.objectOrderEnabled = 'false'); b.dataset.objectOrderEnabled = 'true';
            const rejected = calls;
            await drag(() => {});
            accepted = true;
            await drag(() => {});
            a.firstChild.click();
            engine.dispose();
            return { rejected, calls, sounds, clicks };
        });
        assert.deepEqual(result,{ rejected:0, calls:2, sounds:1, clicks:1 });
    } finally { await page.close(); }
});

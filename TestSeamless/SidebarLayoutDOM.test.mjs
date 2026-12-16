import { assets, managerTestPages } from './ManagerEditorAssets.mjs';
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const newPage = managerTestPages();
const source = await readFile(new URL('sidebar-layout.js', assets), 'utf8');
const storageSource = await readFile(new URL('browser-state.js', assets), 'utf8');
const css = await readFile(new URL('sidebar-layout.css', assets), 'utf8');
const moduleUrl = 'data:text/javascript;base64,' + Buffer.from(source).toString('base64');
const storageUrl = 'data:text/javascript;base64,' + Buffer.from(storageSource).toString('base64');
const key = 'Seamless.Manager.Sidebar.v1.' + 'a'.repeat(32) + '.b3duZXI=';
async function fixture() {
    const page = await newPage({ viewport: { width: 1200, height: 800 } });
    const html = `<style>body{margin:0}.管理ワークスペース{display:flex}.管理ワークスペース *{box-sizing:border-box}.ナビゲーション{display:flex;flex-direction:column}.作業領域{flex:1;min-width:0}${css}</style><div id="root" class="管理ワークスペース"><aside id="sidebar" class="ナビゲーション"><button id="close" data-sidebar-toggle>Close sidebar</button><input id="inside"><div style="min-height:1000px">Tree</div></aside><div id="resize" class="サイドバー幅調整" data-sidebar-resize role="separator" tabindex="0" aria-orientation="vertical"></div><main class="作業領域"><button id="toggle" data-sidebar-toggle>Toggle sidebar</button><input id="outside"></main></div>`;
    await page.route('http://sidebar-layout.invalid/**', route => route.fulfill({ contentType: 'text/html; charset=utf-8', body: html }));
    await page.goto('http://sidebar-layout.invalid/manager/one/');
    await initialize(page); return page;
}
async function initialize(page) { await page.evaluate(async url => { window.layoutModule = await import(url); window.layout = window.layoutModule.initialize(document.querySelector('#root')); }, moduleUrl); }
async function storage(page, seed = null) {
    return page.evaluate(async ({ url, key, seed }) => {
        if (seed) localStorage.setItem(key, JSON.stringify(seed));
        const module = await import(url); window.stateEngine = module.initialize(document.querySelector('#root'), key, { async invokeMethodAsync() {} });
        return window.stateEngine.read();
    }, { url: storageUrl, key, seed });
}
async function width(page) { return Number(await page.locator('#resize').getAttribute('aria-valuenow')); }
async function active(page) { return page.evaluate(() => document.activeElement.id); }
test('separator keyboard resizing is bounded and leaves text-input arrows alone', async () => {
    const page = await fixture();
    try {
        assert.equal(await width(page),320);
        await page.locator('#resize').focus(); await page.keyboard.press('ArrowRight'); assert.equal(await width(page), 320 + 8);
        await page.keyboard.press('Shift+ArrowLeft'); assert.equal(await width(page), 320 + 8 - 32);
        await page.keyboard.press('Home'); assert.equal(await width(page), 200);
        await page.keyboard.press('End'); assert.equal(await width(page), 600);
        await page.locator('#outside').fill('abc'); await page.locator('#outside').evaluate(input => input.setSelectionRange(1, 1));
        await page.keyboard.press('ArrowRight'); assert.equal(await width(page), 600); assert.equal(await active(page), 'outside');
        assert.equal(await page.locator('#outside').evaluate(input => input.selectionStart), 2);
    } finally { await page.close(); }
});
test('pointer resizing commits on release and Escape restores the prior width', async () => {
    const page = await fixture();
    try {
        const bounds = await page.locator('#resize').boundingBox(); const x = bounds.x + bounds.width / 2;
        await page.mouse.move(x, 200); await page.mouse.down(); await page.mouse.move(x + 80, 200); assert.equal(await width(page), 320 + 80);
        await page.keyboard.press('Escape'); await page.mouse.up(); assert.equal(await width(page), 320);
        await page.mouse.move(x, 200); await page.mouse.down(); await page.mouse.move(x + 64, 200); await page.mouse.up(); assert.equal(await width(page), 320 + 64);
        assert.equal(await page.locator('#root').getAttribute('data-sidebar-resizing'), null);
    } finally { await page.close(); }
});
test('closing makes hidden content inert and the outside toggle reopens it by keyboard', async () => {
    const page = await fixture();
    try {
        await page.locator('#close').click(); assert.equal(await active(page), 'toggle');
        assert.equal(await page.locator('#sidebar').isVisible(), false); assert.equal(await page.locator('#resize').isVisible(), false);
        assert.equal(await page.locator('#sidebar').evaluate(sidebar => sidebar.inert), true);
        await page.keyboard.press('Enter'); assert.equal(await page.locator('#sidebar').isVisible(), true);
        assert.equal(await page.locator('#toggle').getAttribute('aria-expanded'), 'true'); assert.equal(await active(page), 'toggle');
    } finally { await page.close(); }
});
test('legacy state loads and new width/collapse settings survive same-origin restart without dropping database IDs', async () => {
    const page = await fixture();
    try {
        const legacy = { format: 1, openDatabaseIds: ['db:one'], systemExpanded: true, scrollTop: 0 };
        assert.deepEqual(await storage(page, legacy), legacy);
        assert.equal(await width(page),320);
        await page.evaluate(value => window.stateEngine.save(value), legacy);
        await page.locator('#resize').focus(); await page.keyboard.press('ArrowRight'); await page.locator('#close').click();
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key);
        assert.equal(saved.format, 2); assert.equal(saved.sidebarWidth, 320 + 8); assert.equal(saved.sidebarCollapsed, true); assert.deepEqual(saved.openDatabaseIds, ['db:one']);
        await page.goto('http://sidebar-layout.invalid/manager/new-path/'); await initialize(page); await storage(page);
        assert.equal(await page.locator('#sidebar').isVisible(), false); assert.equal(await width(page), 320 + 8);
        await page.locator('#toggle').focus(); await page.keyboard.press('Enter'); assert.equal(await page.locator('#sidebar').isVisible(), true);
    } finally { await page.close(); }
});
test('late authenticated state does not overwrite a layout the user already changed', async () => {
    const page = await fixture();
    try {
        await page.locator('#resize').focus(); await page.keyboard.press('ArrowRight');
        const saved = { format: 2, openDatabaseIds: [], systemExpanded: false, scrollTop: 0, sidebarWidth: 500, sidebarCollapsed: true };
        await storage(page, saved); assert.equal(await width(page), 320 + 8); assert.equal(await page.locator('#sidebar').isVisible(), true);
        await page.evaluate(() => window.stateEngine.save({ format: 1, openDatabaseIds: [], systemExpanded: false, scrollTop: 0 }));
        const value = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key); assert.equal(value.sidebarWidth, 320 + 8); assert.equal(value.sidebarCollapsed, false);
    } finally { await page.close(); }
});
test('narrow windows constrain display width without discarding the preferred width and disposal releases controls', async () => {
    const page = await fixture();
    try {
        await page.locator('#resize').focus(); await page.keyboard.press('End');
        await page.setViewportSize({ width: 500, height: 800 }); await page.waitForFunction(() => document.querySelector('#resize').getAttribute('aria-valuenow') === '340');
        assert.equal(Math.round((await page.locator('#sidebar').boundingBox()).width), 340);
        assert.equal(await page.locator('#root').getAttribute('data-sidebar-width'), '600');
        await page.setViewportSize({ width: 1200, height: 800 }); await page.waitForFunction(() => document.querySelector('#resize').getAttribute('aria-valuenow') === '600');
        await page.evaluate(() => window.layout.dispose()); await page.locator('#toggle').click(); assert.equal(await page.locator('#sidebar').isVisible(), true);
    } finally { await page.close(); }
});

const savedLayout = { format: 2, openDatabaseIds: ['db:one'], systemExpanded: false, scrollTop: 0, sidebarWidth: 468, sidebarCollapsed: false };
async function resizeBy(page, dx) {
    const bounds = await page.locator('#resize').boundingBox();
    const x = bounds.x + bounds.width / 2;
    await page.mouse.move(x, 200);
    await page.mouse.down();
    await page.mouse.move(x + dx, 200);
}

for (const gesture of ['ArrowRight','End','drag-back']) {
    test('狭い画面で幅が変わらない操作は保存幅を失わない ' + gesture, async () => {
        const page = await fixture();
        try {
            await storage(page, savedLayout);
            await page.setViewportSize({width:500,height:800});
            const separator = page.locator('#resize');
            await page.waitForFunction(() => document.querySelector('#resize').getAttribute('aria-valuenow') === '340');
            if (gesture === 'drag-back') {
                const box = await separator.boundingBox();
                await resizeBy(page,-40);
                assert.equal(await width(page),300);
                await page.mouse.move(box.x+box.width/2,200);
                await page.mouse.up();
            } else await separator.press(gesture);
            assert.equal(await width(page),340);
            assert.equal(await page.evaluate(key=>JSON.parse(localStorage.getItem(key)).sidebarWidth,key),468);
            await page.setViewportSize({width:1200,height:800});
            await page.waitForFunction(() => document.querySelector('#resize').getAttribute('aria-valuemax') === '600');
            assert.equal(await width(page),468);
        } finally { await page.close(); }
    });
}

test('DB の展開状態を保存してもドラッグ途中の幅は保存しない', async () => {
    const page = await fixture();
    try {
        await storage(page, savedLayout);
        await resizeBy(page, 40);
        assert.equal(await width(page), 508);
        await page.evaluate(() => window.stateEngine.save({format:1,openDatabaseIds:['db:two'],systemExpanded:true,scrollTop:0}));
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key);
        assert.deepEqual(saved.openDatabaseIds, ['db:two']);
        assert.equal(saved.sidebarWidth, 468);
        await page.mouse.up();
        assert.equal(await page.evaluate(key => JSON.parse(localStorage.getItem(key)).sidebarWidth, key), 508);
    } finally { await page.close(); }
});

for (const action of ['Escape','blur','dispose']) {
    test('左ペインの幅変更を取り消した後に保存済みの幅が復元される ' + action, async () => {
        const page = await fixture();
        try {
            await page.evaluate(() => {
                window.commits = 0;
                document.querySelector('#root').addEventListener('seamless-sidebar-change', () => window.commits++);
            });
            await resizeBy(page, 40);
            if (action === 'Escape') await page.keyboard.press('Escape');
            if (action === 'blur') await page.evaluate(() => window.dispatchEvent(new Event('blur')));
            if (action === 'dispose') await page.evaluate(() => window.layout.dispose());
            await page.mouse.up();
            assert.equal(await width(page), 320);
            assert.equal(await page.evaluate(() => window.commits), 0);
            if (action === 'dispose') await initialize(page);
            await storage(page, savedLayout);
            assert.equal(await width(page), 468);
        } finally { await page.close(); }
    });
}

test('ドラッグ中に認証が完了したら表示中の幅を保ち、取消で保存幅に戻す', async () => {
    const page = await fixture();
    try {
        await resizeBy(page, 40);
        await storage(page, savedLayout);
        assert.equal(await width(page), 360);
        await page.keyboard.press('Escape');
        await page.mouse.up();
        assert.equal(await width(page), 468);
    } finally { await page.close(); }
});

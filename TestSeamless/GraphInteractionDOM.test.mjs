import test from 'node:test';
import assert from 'node:assert/strict';
import { loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
async function graph(kind) {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent(`<main class="管理ワークスペース"><section class="関係文書 計画グラフ">
        <div data-graph-zoom><input data-graph-zoom-range type="range" min="5" max="300"><output data-graph-zoom-value></output><button data-graph-zoom-fit>全体</button></div>
        <input id="search"><div id="view" tabindex="0" style="width:400px;height:260px;overflow:auto">
        ${kind === 'plan' ? '<svg width="2400" height="1600"><rect tabindex="-1" class="計画簡略ノード" data-ノード-id="simple" width="20" height="20"></rect></svg>' :
        '<canvas></canvas><div data-relation-stage></div><div data-relation-hint hidden></div>'}
        </div></section></main>`);
    await page.evaluate(async kind => {
        const view = document.querySelector('#view');
        view.addEventListener('pointerdown', e => window.pointer = e.pointerId);
        window.calls = [];
        const server = {async invokeMethodAsync(name) { window.calls.push(name); }};
        window.api = kind === 'plan'
            ? (await import('/execution-plan.js')).計画グラフを初期化(view, server, 1)
            : (await import('/relationship-graph.js')).関係図を初期化(view, server);
    }, kind);
    return page;
}
test('実行計画の簡略ノードもキーボードで移動して決定できる', async () => {
    const page = await graph('plan');
    try {
        await page.locator('#view').focus();
        await page.evaluate(() => {
            document.querySelector('rect').addEventListener('click', () => window.clicked = true);
            window.api.ノードを表示('simple',0,0,20,20);
        });
        await page.keyboard.press('Enter');
        assert.ok(await page.evaluate(() => window.clicked));
    } finally { await page.close(); }
});

test('遅れて描画したノードは検索入力からフォーカスを奪わない', async () => {
    const page = await graph('plan');
    try {
        await page.locator('#view').focus();
        await page.evaluate(() => window.api.ノードを表示('late',1000,500,120,60));
        await page.locator('#search').fill('filter');
        await page.evaluate(() => document.querySelector('svg').insertAdjacentHTML('beforeend',
            '<foreignObject width="100" height="60"><button data-ノード-id="late">late</button></foreignObject>'));
        assert.equal(await page.evaluate(() => document.activeElement.id),'search');
    } finally { await page.close(); }
});

test('検索に移った後の古い矢印応答は表示位置とフォーカスを変えない', async () => {
    const page = await graph('plan');
    try {
        await page.locator('#view').press('ArrowDown');
        await page.locator('#search').focus();
        const actual = await page.evaluate(() => {
            window.api.ノードを表示('old',1200,700,120,60);
            return [document.activeElement.id,document.querySelector('#view').scrollLeft];
        });
        assert.deepEqual(actual,['search',0]);
    } finally { await page.close(); }
});

for (const [kind, moving] of [['plan','計画移動中'],['relation','関係図移動中']]) {
    for (const action of ['blur','capture','dispose']) {
        test(kind + ' の図の移動を中断する ' + action, async () => {
            const page = await graph(kind);
            try {
                const view = page.locator('#view');
                const box = await view.boundingBox();
                await page.mouse.move(box.x+200,box.y+150);
                await page.mouse.down();
                await page.mouse.move(box.x+160,box.y+110,{steps:3});
                assert.equal(await view.evaluate((el,name) => el.classList.contains(name),moving),true);
                await view.evaluate((el,action) => {
                    if (action === 'blur') window.dispatchEvent(new Event('blur'));
                    if (action === 'capture') el.releasePointerCapture(window.pointer);
                    if (action === 'dispose') window.api.dispose();
                },action);
                await page.mouse.move(box.x+140,box.y+90);
                assert.deepEqual(await view.evaluate((el,name) => [el.classList.contains(name),el.hasPointerCapture(window.pointer)],moving),[false,false]);
                await page.mouse.up();
            } finally { await page.close(); }
        });
    }
}

test('描画待ちの移動先だけをフォーカスし、検索による移動で以前の予約を取り消す', async () => {
    const page = await graph('plan');
    try {
        await page.locator('#view').focus();
        const ids = await page.evaluate(async () => {
            const insert = async id => {
                const el = document.createElementNS('http://www.w3.org/2000/svg','rect');
                el.setAttribute('data-ノード-id',id);
                el.setAttribute('tabindex','-1');
                el.classList.add('計画簡略ノード');
                document.querySelector('svg').append(el);
                await Promise.resolve();
                return document.activeElement.getAttribute('data-ノード-id');
            };
            window.api.ノードを表示('first',0,0,20,20);
            window.api.ノードを表示('second',0,0,20,20,false);
            const old = await insert('first');
            window.api.ノードを表示('値"[]',0,0,20,20);
            return [old,await insert('値"[]')];
        });
        assert.deepEqual(ids,[null,'値"[]']);
    } finally { await page.close(); }
});

for (const action of ['capture','db','permission','restore','replace','escape','commit']) {
test('関係図の表の位置は同じ対象への確定時だけ送る ' + action, async () => {
    const page = await graph('relation');
    try {
        const view = page.locator('#view');
        await view.evaluate(el => {
            el.dataset.relationDb = 'db:a';
            el.dataset.relationDrop = 'true';
            el.querySelector('canvas').style.position = 'absolute';
            el.querySelector('[data-relation-stage]').innerHTML =
                '<article style="width:100px;height:60px;position:absolute" data-relation-table="A"><div data-relation-caption>Table A</div></article>';
        });
        const header = page.locator('[data-relation-caption]');
        await header.hover();
        await page.mouse.down();
        const box = await header.boundingBox();
        await page.mouse.move(box.x+85,box.y+40,{steps:3});
        assert.equal(await view.evaluate(el => el.hasPointerCapture(window.pointer)),true);
        if (action === 'capture') await view.evaluate(el => el.releasePointerCapture(window.pointer));
        if (action === 'db') await view.evaluate(el => el.dataset.relationDb = 'db:b');
        if (action === 'permission') await view.evaluate(el => el.dataset.relationDrop = 'false');
        if (action === 'restore') await view.evaluate(el => {
            el.dataset.relationDrop = 'false';
            el.dataset.relationDrop = 'true';
        });
        if (action === 'replace') await header.evaluate(el => el.parentElement.replaceWith(el.parentElement.cloneNode(true)));
        if (action === 'escape') await page.keyboard.press('Escape');
        await page.mouse.move(box.x+90,box.y+50);
        await page.mouse.up();
        assert.deepEqual(await page.evaluate(() => window.calls),action === 'commit' ? ['MoveRelationshipTable'] : []);
        assert.equal(await page.locator('.関係表移動中').count(),0);
    } finally { await page.close(); }
});
}

test('関係図へ表を追加する前にツリーの所属・対象・表示状態を再確認する', async () => {
    const page = await graph('relation');
    try {
        const calls = await page.evaluate(() => {
            const view = document.querySelector('#view');
            view.dataset.relationDb = 'db:a';
            view.dataset.relationDrop = 'true';
            const tree = document.createElement('aside');
            document.querySelector('main').prepend(tree);
            const source = document.createElement('div');
            tree.append(source);
            const results = [];
            for (const action of ['hidden','db','inert','valid']) {
                tree.hidden = tree.inert = false;
                tree.dataset.dbTree = 'db:a';
                source.dataset.relationSource = 'A';
                const dataTransfer = new DataTransfer();
                const fire = (el,type) => el.dispatchEvent(new DragEvent(type,{bubbles:true,cancelable:true,dataTransfer}));
                fire(source,'dragstart');
                if (action === 'hidden') tree.hidden = true;
                if (action === 'db') tree.dataset.dbTree = 'db:b';
                if (action === 'inert') tree.inert = true;
                fire(view,'dragover');
                fire(view,'drop');
                fire(source,'dragend');
                results.push(window.calls.splice(0));
            }
            return results;
        });
        assert.deepEqual(calls,[[],[],[],['AddRelationshipTable']]);
    } finally { await page.close(); }
});

async function connectedTables() {
    const page = await graph('relation');
    await page.emulateMedia({reducedMotion:'reduce'});
    await page.evaluate(() => {
        const view = document.querySelector('#view');
        view.style.cssText += ';position:relative;overflow:hidden;border:1px solid';
        view.querySelector('canvas').style.cssText = 'position:absolute;pointer-events:none';
        const stage = view.querySelector('[data-relation-stage]');
        stage.style.cssText = 'position:absolute;inset:0;transform-origin:0 0;pointer-events:none';
        stage.innerHTML = ['A','B'].map((name,i) =>
            '<article data-relation-table="'+name+'" data-relation-x="'+(20+i*180)+'" data-relation-y="24" style="position:absolute;width:90px;height:90px">'+
            '<button data-relation-column="id" style="display:block;height:24px">id</button><button data-relation-column="next" style="display:block;height:24px">next</button></article>').join('')+
            '<button style="position:absolute" data-relation-edge="ref" data-relation-id="ref" data-from-table="A" data-to-table="B">ref</button>'+
            '<i hidden data-relation-pair="ref" data-from-column="id" data-to-column="id"></i>';
        window.draw = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    });
    await page.evaluate(() => window.draw());
    return page;
}

test('列名だけの変更で無効になった線を外し、対応列を直したら描き直す', async () => {
    const page = await connectedTables();
    try {
        const edge = page.locator('[data-relation-edge]');
        assert.equal(await edge.isVisible(),true);
        await page.locator('[data-relation-column]').first().evaluate(async el => {
            el.dataset.relationColumn = 'renamed';
            await window.draw();
        });
        assert.equal(await edge.isVisible(),false);
        await page.locator('[data-relation-pair]').evaluate(async el => {
            el.dataset.fromColumn = 'renamed';
            await window.draw();
        });
        assert.equal(await edge.isVisible(),true);
    } finally { await page.close(); }
});

test('ズーム直後の矢印移動で要求した倍率を失わない', async () => {
    const page = await connectedTables();
    try {
        await page.emulateMedia({reducedMotion:'no-preference'});
        await page.evaluate(() => {
            const slider = document.querySelector('[data-graph-zoom-range]');
            slider.value = '180';
            slider.dispatchEvent(new Event('input'));
            document.querySelector('#view').dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowRight'}));
        });
        await page.waitForFunction(() => document.querySelector('[data-relation-stage]').style.transform.includes('scale(1.8)'), null, {timeout:2000});
        assert.match(await page.locator('[data-relation-stage]').evaluate(el => el.style.transform), /scale\(1\.8\)/);
    } finally { await page.close(); }
});

test('図の移動、倍率変更、対応列変更後も表示された線を直接選べる', async () => {
    const page = await connectedTables();
    try {
        const view = page.locator('#view');
        await page.evaluate(() => {
            window.hits = 0;
            document.querySelector('[data-relation-edge]').addEventListener('click', () => window.hits++);
        });
        const verify = async (column, count) => {
            const line = await view.evaluate(async (el,column) => {
                await window.draw();
                const source = el.querySelector('[data-relation-table="A"]').getBoundingClientRect();
                const target = el.querySelector('[data-relation-table="B"]').getBoundingClientRect();
                const col = el.querySelector('[data-relation-column="'+column+'"]').getBoundingClientRect();
                const canvas = el.querySelector('canvas');
                const bounds = canvas.getBoundingClientRect();
                const x = source.right + (target.left - source.right) / 4, y = (col.top + col.bottom) / 2;
                const alpha = canvas.getContext('2d').getImageData(Math.floor(x-bounds.left),Math.floor(y-bounds.top),1,1).data[3];
                return {x,y,alpha};
            },column);
            assert.ok(line.alpha > 0);
            await page.mouse.click(line.x,line.y);
            assert.equal(await page.evaluate(() => window.hits),count);
        };
        await view.evaluate(el => el.style.borderWidth = '8px');
        await verify('id',1);
        await view.press('ArrowRight');
        await verify('id',2);
        await page.locator('[data-graph-zoom-range]').evaluate(el => {
            el.value = '110'; el.dispatchEvent(new Event('input'));
        });
        await verify('id',3);
        await page.locator('[data-relation-pair]').evaluate(el => el.dataset.fromColumn = 'next');
        await verify('next',4);
    } finally { await page.close(); }
});

async function topology() {
    const page = await newPage();
    await loadEditorPage(page);
    const pane = `<div class="物理図枠">
        <input data-graph-zoom-range type="range" min="1" max="200"><output data-graph-zoom-value></output>
        <button data-graph-zoom-fit>全体</button><button data-グラフ表示="maximize"></button><button data-グラフ表示="restore"></button>
        <div tabindex="0" data-cache-scroll style="width:400px;height:220px;position:relative;overflow:clip;border:8px solid">
            <svg width="1200" height="800" viewBox="0 0 1200 800" style="position:absolute;transform-origin:0 0"></svg>
        </div></div>`;
    await page.setContent(`<main data-physical-comparison><button data-physical-expand></button><button data-physical-restore></button>${pane}${pane}</main>`);
    await page.evaluate(async () => {
        const api = await import('/physical-core-links.js');
        const root = document.querySelector('main');
        api.initTopologyViewport(root);
        window.dispose = () => api.disposeTopologyViewport(root);
        root.addEventListener('pointerdown', e => window.pointer = e.pointerId);
    });
    return page;
}

for (const action of ['blur','capture','dispose']) {
    test('キャッシュ構成図の移動を中断する ' + action, async () => {
        const page = await topology();
        try {
            const view = page.locator('[data-cache-scroll]').first();
            const box = await view.boundingBox();
            await page.mouse.move(box.x+180,box.y+100);
            await page.mouse.down();
            await page.mouse.move(box.x+150,box.y+100);
            await page.mouse.move(box.x+130,box.y+100);
            const before = await view.evaluate((el,action) => {
                if (!el.hasPointerCapture(window.pointer)) throw Error('ドラッグが始まっていない');
                if (action === 'capture') el.releasePointerCapture(window.pointer);
                if (action === 'blur') window.dispatchEvent(new Event('blur'));
                if (action === 'dispose') window.dispose();
                return el.querySelector('svg').style.transform;
            },action);
            await page.mouse.move(box.x+90,box.y+100);
            assert.deepEqual(await view.evaluate(el => [el.hasPointerCapture(window.pointer),el.querySelector('svg').style.transform]),[false,before]);
            await page.mouse.up();
        } finally { await page.close(); }
    });
}

test('キャッシュ構成図でホイール直下の点を保ち、左右を同期する', async () => {
    const page = await topology();
    try {
        const [dx,dy,same] = await page.locator('[data-cache-scroll]').last().evaluate(el => {
            const svg = el.querySelector('svg');
            const rect = el.getBoundingClientRect();
            const cursor = new DOMPoint(rect.left+108,rect.top+98);
            const model = cursor.matrixTransform(svg.getScreenCTM().inverse());
            el.dispatchEvent(new WheelEvent('wheel',{clientX:cursor.x,clientY:cursor.y,deltaY:-300}));
            const after = model.matrixTransform(svg.getScreenCTM());
            return [after.x-cursor.x,after.y-cursor.y,document.querySelector('svg').style.transform===svg.style.transform];
        });
        assert.ok(same && Math.abs(dx)<.1 && Math.abs(dy)<.1, JSON.stringify({dx,dy,same}));
    } finally { await page.close(); }
});

test('実行計画のノードをスクロール領域の中央に表示する', async () => {
    const page = await graph('plan');
    try {
        const offsets = await page.locator('#view').evaluate(el => {
            el.style.border='8px solid';
            window.api.ノードを表示('center',1100,700,100,60,false);
            const point = new DOMPoint(1150,730).matrixTransform(el.querySelector('svg').getScreenCTM());
            const rect = el.getBoundingClientRect();
            return [point.x-rect.left-el.clientLeft-el.clientWidth/2,point.y-rect.top-el.clientTop-el.clientHeight/2];
        });
        assert.ok(offsets.every(v => Math.abs(v)<=.5), JSON.stringify(offsets));
    } finally { await page.close(); }
});

test('キャッシュ構成図で全体表示すると直前の慣性移動が止まる', async () => {
    const page = await topology();
    try {
        await page.emulateMedia({reducedMotion:'no-preference'});
        const view = page.locator('[data-cache-scroll]').first();
        const box = await view.boundingBox();
        await view.evaluate(el => {
            document.addEventListener('pointerup', () => {
                document.querySelector('[data-graph-zoom-fit]').click();
                window.fitPosition = el.querySelector('svg').style.transform;
            });
        });
        await page.mouse.move(box.x+180,box.y+100);
        await page.mouse.down();
        await page.mouse.move(box.x+130,box.y+100);
        await page.mouse.up();
        const result = await view.evaluate(async el => {
            await new Promise(requestAnimationFrame);
            return [window.fitPosition,el.querySelector('svg').style.transform];
        });
        assert.equal(result[1],result[0]);
    } finally { await page.close(); }
});

test('キャッシュ構成図のドラッグ直後にノードをクリックできる', async () => {
    const page = await topology();
    try {
        await page.emulateMedia({reducedMotion:'reduce'});
        const view = page.locator('[data-cache-scroll]').first();
        await view.evaluate(el => {
            const node = document.createElementNS('http://www.w3.org/2000/svg','rect');
            node.setAttribute('width','600');
            node.setAttribute('height','260');
            el.querySelector('svg').appendChild(node);
            window.selected = 0;
            node.addEventListener('click',() => window.selected++);
        });
        const box = await view.boundingBox();
        await page.mouse.move(box.x+180,box.y+100);
        await page.mouse.down();
        await page.mouse.move(box.x+130,box.y+100);
        await page.mouse.up();
        assert.equal(await page.evaluate(() => window.selected),0);
        await page.mouse.click(box.x+100,box.y+90);
        assert.equal(await page.evaluate(() => window.selected),1);
    } finally { await page.close(); }
});

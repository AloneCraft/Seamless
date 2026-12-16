import test from 'node:test';
import assert from 'node:assert/strict';
import { loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
async function grid() {
    const page = await newPage();
    await loadEditorPage(page);
    if (process.env.SEAMLESS_TYPE_GRID_SOURCE) await page.route('**/interaction.js', route => route.fulfill({path: process.env.SEAMLESS_TYPE_GRID_SOURCE, contentType: 'text/javascript'}));
    const type = (id, value) => `<div class="型入力" data-候補表示="false"><input id="${id}" role="combobox" aria-expanded="false" value="${value}"><button class="型候補ボタン" type="button" tabindex="-1">Types</button></div>`;
    await page.setContent(`<table id="grid"><thead><tr><th>Name</th><th>Type</th></tr></thead><tbody><tr><td><input id="n0" value="Id"></td><td>${type('t0', 'int')}</td></tr><tr><td><input id="n1" value="Name"></td><td>${type('t1', 'string')}</td></tr><tr><td><input id="n2" value="Other"></td><td>${type('t2', '')}</td></tr></tbody></table>${type('standalone', 'int')}`);
    await page.evaluate(async () => {
        const module = await import('/interaction.js');
        window.calls = []; window.types = [];
        for (const root of document.querySelectorAll('.型入力')) {
            const input = root.querySelector('input');
            let version = 0;
            const show = value => {
                root.dataset.候補表示 = String(value); input.setAttribute('aria-expanded', String(value));
                root.querySelector('[role="listbox"]')?.remove();
                if (value) root.insertAdjacentHTML('beforeend', '<div class="型候補一覧" role="listbox"><button role="option" tabindex="-1" aria-selected="true">int</button><button role="option" tabindex="-1">string</button></div>');
                if (value) {
                    const list = root.querySelector('[role="listbox"]');
                    list.dataset.completionVersion = ++version;
                    list.dataset.completionValue = input.value;
                    list.dataset.completionCaret = input.selectionStart;
                }
            };
            // The Razor bridge owns candidate state. The handlers under test are the real production JS initializers.
            const bridge = { async invokeMethodAsync(method, ...args) {
                window.calls.push({ id: input.id, method, args });
                if (method === 'キー入力Async') show(true);
                if (method === '閉じるAsync') show(false);
            } };
            window.types.push(module.型入力を初期化(root, bridge));
            root.querySelector('button').addEventListener('click', () => show(root.dataset.候補表示 !== 'true'));
            input.addEventListener('input', () => show(document.activeElement === input));
        }
        window.engine = module.編集グリッドを初期化(document.querySelector('#grid'));
    });
    return page;
}
async function select(page, id, start = 0, end) {
    await page.locator('#' + id).focus();
    await page.locator('#' + id).evaluate((input, range) => input.setSelectionRange(range.start, range.end ?? input.value.length), { start, end });
}
async function active(page) { return page.evaluate(() => ({ id: document.activeElement.id, start: document.activeElement.selectionStart, end: document.activeElement.selectionEnd })); }
async function keys(page) { return page.evaluate(() => window.calls.filter(call => call.method === 'キー入力Async')); }

test('Whole-selected type inputs move between grid cells before the completion key handler', async () => {
    const page = await grid();
    try {
        await select(page, 't1'); await page.keyboard.press('ArrowUp'); assert.equal((await active(page)).id, 't0');
        await page.keyboard.press('ArrowDown'); assert.deepEqual(await active(page), { id: 't1', start: 0, end: 6 });
        await page.keyboard.press('ArrowLeft'); assert.equal((await active(page)).id, 'n1');
        await page.keyboard.press('ArrowRight'); assert.equal((await active(page)).id, 't1');
        assert.equal((await keys(page)).length, 0);
    } finally { await page.close(); }
});

test('Automatic suggestions yield to whole-selection navigation but retain caret editing', async () => {
    const page = await grid();
    try {
        await page.locator('#t0').fill('long'); await select(page, 't0');
        assert.equal(await page.locator('#t0').getAttribute('aria-expanded'), 'true');
        await page.keyboard.press('ArrowDown'); assert.equal((await active(page)).id, 't1'); assert.equal((await keys(page)).length, 0);
        await select(page, 't1', 2, 2); await page.keyboard.press('ArrowDown');
        assert.equal((await active(page)).id, 't1'); assert.equal((await keys(page)).at(-1).args[0], 'ArrowDown');
        await select(page, 't1', 1, 3); await page.keyboard.press('ArrowUp'); assert.equal((await active(page)).id, 't1');
    } finally { await page.close(); }
});

test('Explicit AltDown, CtrlSpace and candidate-button opening keep candidate arrow navigation', async () => {
    for (const command of ['Alt+ArrowDown', 'Control+Space', 'button']) {
        const page = await grid();
        try {
            await select(page, 't0');
            if (command === 'button') await page.locator('#t0').locator('..').locator('button').click();
            else await page.keyboard.press(command);
            await select(page, 't0'); await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowUp');
            assert.equal((await active(page)).id, 't0'); assert.equal((await keys(page)).at(-1).args[0], 'ArrowUp');
            await page.keyboard.press('Enter'); assert.equal((await keys(page)).at(-1).args[0], 'Enter');
            await page.locator('#t0').evaluate(input => {
                const root = input.closest('.型入力'); root.dataset.候補表示 = 'false'; input.setAttribute('aria-expanded', 'false'); root.querySelector('[role="listbox"]')?.remove();
            });
            await select(page, 't0'); await page.keyboard.press('ArrowDown'); assert.equal((await active(page)).id, 't1');
        } finally { await page.close(); }
    }
});

test('Empty type cells use the grid navigation marker until F2 explicitly starts editing', async () => {
    const page = await grid();
    try {
        await select(page, 't1'); await page.keyboard.press('ArrowDown'); assert.equal((await active(page)).id, 't2');
        await page.keyboard.press('ArrowUp'); assert.equal((await active(page)).id, 't1');
        await page.keyboard.press('ArrowDown'); await page.keyboard.press('F2'); await page.keyboard.press('ArrowUp');
        assert.equal((await active(page)).id, 't2'); assert.equal((await keys(page)).at(-1).args[0], 'ArrowUp');
    } finally { await page.close(); }
});

test('Composition lifetime and keyCode229 protect both completion and grid navigation', async () => {
    const page = await grid();
    try {
        await select(page, 't0'); await page.locator('#t0').dispatchEvent('compositionstart'); await page.keyboard.press('ArrowDown');
        assert.equal((await active(page)).id, 't0'); assert.equal((await keys(page)).length, 0);
        await page.locator('#t0').dispatchEvent('compositionend');
        await page.locator('#t0').evaluate(input => input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', keyCode: 229, bubbles: true, cancelable: true })));
        assert.equal((await active(page)).id, 't0'); assert.equal((await keys(page)).length, 0);
        await select(page, 't0'); await page.keyboard.press('ArrowDown'); assert.equal((await active(page)).id, 't1');
    } finally { await page.close(); }
});

test('Standalone completion and disposal retain their own keyboard ownership', async () => {
    const page = await grid();
    try {
        await select(page, 'standalone'); await page.keyboard.press('ArrowDown');
        assert.equal((await active(page)).id, 'standalone'); assert.equal((await keys(page)).length, 1);
        await page.evaluate(() => { window.engine.dispose(); for (const type of window.types) type.dispose(); window.calls = []; });
        await select(page, 't0'); await page.keyboard.press('ArrowDown'); assert.equal((await active(page)).id, 't0'); assert.equal((await keys(page)).length, 0);
    } finally { await page.close(); }
});

test('Tab leaves the type field when there is no matching candidate', async () => {
    const page = await grid();
    try {
        await page.locator('#standalone').fill('CustomType');
        await page.evaluate(() => {
            document.querySelector('#standalone + button + [role=listbox]').replaceChildren();
            document.body.insertAdjacentHTML('beforeend', '<input id="next">');
        });
        await page.keyboard.press('Tab');
        assert.equal((await active(page)).id, 'next');
        assert.equal((await keys(page)).length, 0);
    } finally { await page.close(); }
});

test('A stale completion must not replace a type after the caret moves', async () => {
    const page = await grid();
    try {
        await page.locator('#standalone').fill('string');
        await page.keyboard.press('ArrowLeft');
        await page.keyboard.press('Enter');
        assert.equal((await keys(page)).length, 0);
    } finally { await page.close(); }
});

test('Tab accepts a matching suggestion and Shift+Tab navigates backwards', async () => {
    const page = await grid();
    try {
        await page.locator('#standalone').fill('in');
        await page.keyboard.press('Tab');
        assert.deepEqual((await keys(page)).map(call => call.args[0]), ['Enter']);
        await page.keyboard.press('Shift+Tab');
        assert.notEqual((await active(page)).id, 'standalone');
        assert.equal((await keys(page)).length, 1);
    } finally { await page.close(); }
});

test('A delayed replacement cannot reclaim focus or overwrite a field after Tab', async () => {
    const page = await grid();
    try {
        await page.locator('#standalone').fill('in');
        await page.keyboard.press('ArrowLeft');
        assert.equal(await page.evaluate(() => window.types.at(-1).replace('in', 0, 2, 'int', 3, 3, 1)), false);
        await page.keyboard.press('End');
        await page.locator('#n0').focus();
        const applied = await page.evaluate(() => window.types.at(-1).replace('in', 0, 2, 'int', 3, 3, 1));
        assert.equal(applied, false);
        assert.equal((await active(page)).id, 'n0');
        assert.equal(await page.locator('#standalone').inputValue(), 'in');
    } finally { await page.close(); }
});

test('A delayed replacement cannot commit a previous list with the same text and caret', async () => {
    const page = await grid();
    try {
        const input = page.locator('#standalone');
        await input.fill('in');
        const version = await input.evaluate(element => {
            const list = element.closest('.型入力').querySelector('[role="listbox"]');
            const previous = Number(list.dataset.completionVersion);
            list.dataset.completionVersion = previous + 1;
            list.querySelector('[role="option"]').textContent = 'internal';
            return previous;
        });
        assert.equal(await page.evaluate(old => window.types.at(-1).replace('in', 0, 2, 'int', 3, 3, old), version), false);
        assert.equal(await input.inputValue(), 'in');
        assert.deepEqual(await active(page), { id: 'standalone', start: 2, end: 2 });
        await page.keyboard.press('Enter');
        assert.equal((await keys(page)).at(-1).args[3], version + 1);
    } finally { await page.close(); }
});

test('型名の変換中は自動の山括弧を挿入せず、変換終了後に再開する',async()=>{
    const page=await grid();
    try{
        const input=page.locator('#standalone');
        await input.fill('List');
        const state=await input.evaluate(field=>{
            field.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
            const untouched=field.dispatchEvent(new InputEvent('beforeinput',{bubbles:true,cancelable:true,inputType:'insertText',data:'<'}));
            field.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
            return [untouched,field.value];
        });
        assert.deepEqual(state,[true,'List']);
        await input.press('Shift+Comma');
        assert.equal(await input.inputValue(),'List<>');
    }finally{await page.close();}
});

for(const state of ['変換中','破棄後','フォーカス時の本文変更','フォーカス時の候補更新']){
    test('遅れた型候補を確定しない '+state,async()=>{
        const page=await grid();
        try{
            await page.locator('#standalone').fill('in');
            const result=await page.evaluate(state=>{
                const input=document.querySelector('#standalone');
                const type=window.types.at(-1);
                const list=input.parentElement.querySelector('[role=listbox]');
                const version=Number(list.dataset.completionVersion);
                if(state==='変換中')input.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
                else if(state==='破棄後')type.dispose();
                else{
                    list.querySelector('button').focus();
                    input.addEventListener('focus',()=>{
                        if(state==='フォーカス時の本文変更')input.value='string';
                        else list.dataset.completionVersion=version+1;
                    },{once:true});
                }
                const applied=type.replace('in',0,2,'int',3,3,version);
                return [applied,input.value];
            },state);
            assert.deepEqual(result,[false,state==='フォーカス時の本文変更'?'string':'in']);
        }finally{await page.close();}
    });
}

test('型欄の破棄後は予約済みの候補終了を通知しない',async()=>{
    const page=await grid();
    try{
        await page.locator('#standalone').fill('in');
        const closed=await page.evaluate(async()=>{
            document.querySelector('#n0').focus();
            window.types.at(-1).dispose();
            await Promise.resolve();
            return window.calls.filter(call=>call.id==='standalone'&&call.method==='閉じるAsync').length;
        });
        assert.equal(closed,0);
    } finally { await page.close(); }
});

for(const target of ['入力欄','候補行'])test('表示中の候補は本文と位置が同じなら確定できる '+target, async () => {
    const page = await grid();
    try {
        await page.locator('#standalone').fill('in');
        if(target==='候補行')await page.getByRole('option',{name:'int',exact:true}).focus();
        assert.equal(await page.evaluate(() => window.types.at(-1).replace('in', 0, 2, 'int', 3, 3, 1)), true);
        assert.equal(await page.locator('#standalone').inputValue(), 'int');
        assert.deepEqual(await active(page), { id: 'standalone', start: 3, end: 3 });
    } finally { await page.close(); }
});

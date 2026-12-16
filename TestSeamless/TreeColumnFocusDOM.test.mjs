import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { assets, loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
async function fixture() {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent('<div id="root"><div class="DB一覧"><div id="table" class="対象行" data-対象-id="table:Items" tabindex="0"><button id="menu" data-メニュー起点="table:Items">Menu</button></div><div data-tree-children><section class="ツリー列一覧"><button class="ツリー列行" id="column" data-列名="Title">Title</button></section></div></div><input id="outside"></div>');
    await page.evaluate(async () => {
        window.module = await import('/interaction.js');
        window.engine = window.module.初期化(document.querySelector('#root'), { async invokeMethodAsync() {} });
        window.insert = () => {
            const form = document.createElement('div'); form.setAttribute('data-column-editor', ''); form.className = 'ツリー列入力';
            form.innerHTML = '<input id="name" data-column-name-input value="Column"><input id="type" value="int"><button id="cancel" data-edit-cancel>Cancel</button><button id="commit">Commit</button>';
            form.querySelector('#cancel').onclick = () => form.remove(); form.querySelector('#commit').onclick = () => form.remove();
            form.querySelector('#name').onkeydown = event => { if (event.key === 'Enter') form.remove(); };
            document.querySelector('.ツリー列一覧').append(form);
        };
    });
    return page;
}
async function focusIs(page, id) { await page.waitForFunction(id => document.activeElement?.id === id, id); }
async function settle(page) { await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))); }
test('editing a column focuses its name once and Escape returns to that column while IME confirmation is preserved', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus(); await page.evaluate(() => window.insert()); await focusIs(page, 'name');
        assert.deepEqual(await page.locator('#name').evaluate(input => [input.selectionStart, input.selectionEnd]), [0, 6]);
        await page.locator('#name').evaluate(input => { input.dispatchEvent(new CompositionEvent('compositionstart', { bubbles: true })); input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, isComposing: true })); input.dispatchEvent(new CompositionEvent('compositionend', { bubbles: true })); });
        assert.equal(await page.locator('[data-column-editor]').count(), 1);
        const cancel = page.locator('#cancel');
        await cancel.evaluate(button => button.disabled = true);
        await page.keyboard.press('Escape');
        assert.equal(await page.locator('[data-column-editor]').count(), 1);
        await cancel.evaluate(button => button.disabled = false);
        await page.keyboard.press('Escape'); await focusIs(page, 'column');
    } finally { await page.close(); }
});
test('adding from a table returns to that table after commit', async () => {
    const page = await fixture();
    try {
        await page.locator('#table').focus(); await page.evaluate(() => window.insert()); await focusIs(page, 'name');
        await page.getByRole('button', { name: 'Commit', exact: true }).click(); await focusIs(page, 'table');
    } finally { await page.close(); }
});
test('rerenders and validation messages preserve the active caret and another input', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus(); await page.evaluate(() => window.insert()); await focusIs(page, 'name');
        await page.locator('#name').evaluate(input => input.setSelectionRange(2, 2));
        await page.evaluate(() => document.querySelector('[data-column-editor]').append(document.createElement('p'))); await settle(page);
        assert.deepEqual(await page.locator('#name').evaluate(input => [document.activeElement.id, input.selectionStart, input.selectionEnd]), ['name', 2, 2]);
        await page.locator('#type').focus(); await page.evaluate(() => document.querySelector('[data-column-editor]').append(document.createElement('p'))); await settle(page);
        await focusIs(page, 'type');
    } finally { await page.close(); }
});
test('a different control focused before the editor arrives keeps focus', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus(); await page.locator('#outside').focus(); await page.evaluate(() => window.insert()); await settle(page);
        await focusIs(page, 'outside');
        await page.evaluate(() => document.querySelector('[data-column-editor]').remove()); await settle(page); await focusIs(page, 'outside');
    } finally { await page.close(); }
});
test('column editing retains focus until completion and then releases it', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus(); await page.evaluate(() => window.insert()); await focusIs(page, 'name');
        await page.locator('#outside').focus(); await settle(page);
        assert.equal(await page.evaluate(() => document.activeElement.id), 'name');
        await page.locator('#commit').click(); await focusIs(page, 'column');
        await page.locator('#outside').focus();
        await focusIs(page, 'outside');
    } finally { await page.close(); }
});
test('列の編集中は外側クリックを抑止し、参照先の確認と取消後も入力を保持する', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus();
        await page.evaluate(() => window.insert());
        await focusIs(page, 'name');
        await page.locator('#name').fill('NewColumn');
        await page.locator('#outside').click();
        assert.equal(await page.evaluate(() => document.activeElement.id), 'name');
        assert.equal(await page.locator('dialog[open]').count(), 0);
        await page.evaluate(() => {
            const root = document.querySelector('#root');
            root.insertAdjacentHTML('beforeend', `<template data-tree-reference-dialog><dialog><form method="dialog">
                <div data-reference-option="short"><pre></pre><button value="short">短縮</button></div>
                <div data-reference-option="full"><pre></pre><button value="full">完全修飾</button></div>
                <button value="cancel" autofocus>取消</button></form></dialog></template>`);
            window.answer = window.module.名前参照確認(root, null, 'global::Items.NewColumn');
        });
        assert.equal(await page.locator('dialog button:focus').getAttribute('value'), 'cancel');
        await page.keyboard.press('Escape');
        assert.equal(await page.evaluate(() => window.answer), 'cancel');
        assert.equal(await page.locator('dialog').count(), 0);
        assert.equal(await page.evaluate(() => document.activeElement.id), 'name');
        assert.equal(await page.locator('#name').inputValue(), 'NewColumn');
    } finally { await page.close(); }
});
test('the real context menu can open a column editor and disposal removes focus observers', async () => {
    const page = await fixture();
    try {
        await page.locator('#table').focus();
        await page.evaluate(() => {
            const menu = document.createElement('div'); menu.className = '操作ポップ'; menu.innerHTML = '<input><button role="menuitem">Add column</button>'; document.querySelector('#root').append(menu);
            window.menu = window.module.メニューを開く(menu, document.querySelector('#menu'), 0, 0, false, { async invokeMethodAsync() {} });
            menu.querySelector('button').onclick = () => { menu.remove(); window.insert(); window.menu.dispose(); };
        });
        await page.getByRole('menuitem', { name: 'Add column' }).click(); await focusIs(page, 'name');
        await page.evaluate(() => window.engine.dispose());
        await page.locator('#cancel').click(); await settle(page); assert.notEqual(await page.evaluate(() => document.activeElement.id), 'table');
    } finally { await page.close(); }
});

for (const form of ['data-column-editor', 'data-relation-column-editor']) {
    test(form + ' で最初の Esc は型候補だけを閉じ、次の Esc で編集を取り消す', async () => {
        const page = await fixture();
        try {
            await page.evaluate(form => {
                const root = document.querySelector('#root');
                root.insertAdjacentHTML('beforeend', `<fieldset ${form}><div class="型入力" data-候補表示="true">
                    <input role="combobox" aria-expanded="true" value="str">
                    <div class="型候補一覧" role="listbox"><button role="option">string</button></div>
                    </div><button data-edit-cancel>取消</button></fieldset>`);
                const type = root.querySelector('.型入力');
                const input = type.querySelector('input');
                const list = type.querySelector('[role=listbox]');
                root.querySelector('[data-edit-cancel]').onclick = () => type.parentElement.remove();
                input.focus();
                const menu = window.module.メニューを開く(list, type, 0, 0, false, {
                    async invokeMethodAsync(method) {
                        if (method !== '閉じるAsync') throw new Error(method);
                        menu.dispose();
                        list.remove();
                        type.dataset.候補表示 = 'false';
                        input.setAttribute('aria-expanded', 'false');
                    }
                }, input);
            }, form);
            await page.keyboard.press('Escape');
            assert.equal(await page.locator('[role=listbox]').count(), 0);
            assert.equal(await page.evaluate(() => document.activeElement.value), 'str');
            await page.keyboard.press('Escape');
            assert.equal(await page.locator('fieldset').count(), 0);
        } finally { await page.close(); }
    });
}

test('関係列の主キー構成を Tab で開いて列を選び、Shift+Tab で戻れる', async () => {
    const page = await fixture();
    try {
        await page.addStyleTag({content: await readFile(new URL('manager.css', assets), 'utf8')});
        await page.evaluate(() => document.querySelector('#root').insertAdjacentHTML('beforeend', `<fieldset class="関係列入力" data-relation-column-editor>
            <input id="field"><label class="列主キー切替"><input type="checkbox" id="primary"><span>鍵</span></label>
            <details class="関係列キー"><summary id="key">主キーの構成</summary>
                <fieldset class="関係図キー選択"><input type="checkbox" disabled><input type="checkbox" id="part"></fieldset>
            </details>
            <button id="discard" data-edit-cancel>取消</button></fieldset>`));
        await page.locator('#field').focus();
        for (const [key, id] of [
            ['Tab','primary'], ['Tab','key'], ['Tab','discard'], ['Tab','field'],
            ['Shift+Tab','discard'], ['Shift+Tab','key'], ['Enter','key'], ['Tab','part'],
            ['Space','part'], ['Shift+Tab','key'], ['Shift+Tab','primary'], ['Shift+Tab','field']
        ]) {
            await page.keyboard.press(key);
            assert.equal(await page.evaluate(() => document.activeElement.id), id);
        }
        assert.equal(await page.locator('#part').isChecked(), true);
    } finally { await page.close(); }
});

test('編集欄を離れた直後に画面を破棄しても、新しい画面からフォーカスを奪わない', async () => {
    const page = await fixture();
    try {
        await page.locator('#column').focus();
        await page.evaluate(() => window.insert());
        await focusIs(page, 'name');
        await page.evaluate(() => {
            document.activeElement.blur();
            window.engine.dispose();
            document.querySelector('#outside').focus();
        });
        assert.equal(await page.evaluate(() => document.activeElement.id), 'outside');
    } finally { await page.close(); }
});

for (const [key, expected] of [['Escape','Title'], ['Enter','Changed']]) {
    test(`列の行を作り直した後に ${key} で同じ一覧の ${expected} に戻る`, async () => {
        const page = await fixture();
        try {
            await page.evaluate(() => {
                const column = document.querySelector('#column');
                column.setAttribute('aria-label', 'Title');
                column.focus();
                column.remove();
                window.insert();
                const form = document.querySelector('[data-column-editor]');
                form.dataset.columnEditor = 'Title';
                const input = form.querySelector('#name');
                const render = name => {
                    const row = document.createElement('div');
                    row.className = 'ツリー列行';
                    row.setAttribute('aria-label', name);
                    row.tabIndex = 0;
                    form.replaceWith(row);
                };
                input.onkeydown = event => { if (event.key === 'Enter') render(input.value); };
                form.querySelector('#cancel').onclick = () => render('Title');
            });
            await settle(page);
            assert.equal(await page.evaluate(() => document.activeElement.id), 'name');
            await page.locator('#name').fill('Changed');
            await page.keyboard.press(key);
            await settle(page);
            assert.equal(await page.evaluate(() => document.activeElement.getAttribute('aria-label')), expected);
        } finally { await page.close(); }
    });
}

test('追加された枝の型編集欄を認識し、無関係の枝を更新しても入力位置を保持する', async () => {
    const page = await fixture();
    try {
        await page.locator('#table').focus();
        await page.evaluate(() => {
            document.querySelector('.ツリー列一覧').outerHTML = `<section class="ツリー列一覧">
                <div data-column-editor="Title" data-editor-initial-focus="type">
                    <input data-column-name-input value="Title"><input id="nested" role="combobox" value="string">
                </div></section>`;
        });
        await settle(page);
        assert.equal(await page.evaluate(() => document.activeElement.id), 'nested');
        await page.evaluate(() => {
            document.activeElement.setSelectionRange(1, 3);
            document.querySelector('.DB一覧').insertAdjacentHTML('beforeend', '<div><span>追加</span></div>');
        });
        await settle(page);
        assert.deepEqual(await page.evaluate(() => {
            const input = document.activeElement;
            return [input.id, input.selectionStart, input.selectionEnd];
        }), ['nested', 1, 3]);
    } finally { await page.close(); }
});

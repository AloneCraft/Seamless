import test from 'node:test';
import { isDeepStrictEqual } from 'node:util';
import assert from 'node:assert/strict';
import { loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
async function grid() {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent(`<button id="before">Before</button><table id="grid"><thead><tr><th></th><th>A</th><th>B</th><th>C</th></tr></thead><tbody>
      <tr><td class="行操作列"><button>Delete</button></td><td><input id="a" value="Alpha"></td><td><input id="b" value="Beta"></td><td><input id="c" value=""></td></tr>
      <tr><td class="行操作列"><button>Delete</button></td><td><input id="d" value="Delta"></td><td><input id="e" value="Echo"></td><td><input id="f" value="Foxtrot"></td></tr>
      </tbody></table><button id="after">After</button>`);
    await page.evaluate(async () => {
        window.engine = (await import('/interaction.js')).編集グリッドを初期化(document.querySelector('#grid'));
        window.inputEvents = 0;
        document.querySelector('#grid').addEventListener('input', () => window.inputEvents++);
    });
    return page;
}
async function select(page, id, start = 0, end) {
    await page.locator('#' + id).focus();
    await page.locator('#' + id).evaluate((input, range) => input.setSelectionRange(range.start, range.end ?? input.value.length), { start, end });
}
async function state(page) {
    return page.evaluate(() => ({ id: document.activeElement.id, start: document.activeElement.selectionStart, end: document.activeElement.selectionEnd, value: document.activeElement.value }));
}
async function selected(page, id) {
    const current = await state(page);
    assert.equal(current.id, id); assert.equal(current.start, 0); assert.equal(current.end, current.value.length);
}

test('full selection moves across rows and columns while caret and partial selections stay native', async () => {
    const page = await grid();
    try {
        await select(page, 'a'); await page.keyboard.press('ArrowRight'); await selected(page, 'b');
        await page.keyboard.press('ArrowDown'); await selected(page, 'e');
        await page.keyboard.press('ArrowLeft'); await selected(page, 'd');
        await page.keyboard.press('ArrowUp'); await selected(page, 'a');
        await select(page, 'a', 2, 2); await page.keyboard.press('ArrowRight'); assert.deepEqual(await state(page), { id: 'a', start: 3, end: 3, value: 'Alpha' });
        await select(page, 'a', 1, 3); await page.keyboard.press('ArrowLeft'); assert.equal((await state(page)).id, 'a');
        await select(page, 'a'); await page.keyboard.press('Shift+ArrowRight'); assert.equal((await state(page)).id, 'a');
    } finally { await page.close(); }
});
test('F2 starts editing at the beginning and Tab wraps with full selection without trapping boundary focus', async () => {
    const page = await grid();
    try {
        await select(page, 'a'); await page.keyboard.press('F2'); assert.deepEqual(await state(page), { id: 'a', start: 0, end: 0, value: 'Alpha' });
        await page.keyboard.press('ArrowRight'); assert.equal((await state(page)).start, 1);
        await page.keyboard.press('Tab'); await selected(page, 'b');
        await page.keyboard.press('Tab'); await selected(page, 'c');
        await page.keyboard.press('Tab'); await selected(page, 'd');
        await page.keyboard.press('Shift+Tab'); await selected(page, 'c');
        await select(page, 'f'); await page.keyboard.press('Tab'); assert.equal((await state(page)).id, 'after');
        await select(page, 'a'); await page.keyboard.press('Shift+Tab'); assert.equal((await state(page)).id, 'before');
    } finally { await page.close(); }
});
test('empty cells navigate only after movement selection and pointer or F2 restores native editing', async () => {
    const page = await grid();
    try {
        await select(page, 'b'); await page.keyboard.press('ArrowRight'); await selected(page, 'c');
        await page.keyboard.press('ArrowDown'); await selected(page, 'f');
        await page.keyboard.press('ArrowUp'); await selected(page, 'c');
        await page.keyboard.press('F2'); await page.keyboard.press('ArrowDown'); assert.equal((await state(page)).id, 'c');
        await select(page, 'b'); await page.keyboard.press('Tab'); await page.locator('#c').click(); await page.keyboard.press('ArrowLeft'); assert.equal((await state(page)).id, 'c');
    } finally { await page.close(); }
});
test('Escape restores the edit and does not emit duplicate changes for an unchanged cell', async () => {
    const page = await grid();
    try {
        await page.locator('#a').fill('Changed'); await page.keyboard.press('Escape'); await selected(page, 'a'); assert.equal((await state(page)).value, 'Alpha');
        const count = await page.evaluate(() => window.inputEvents); await page.keyboard.press('Escape'); assert.equal(await page.evaluate(() => window.inputEvents), count);
    } finally { await page.close(); }
});
test('IME and expanded comboboxes keep their arrow keys and native selects remain editable', async () => {
    const page = await grid();
    try {
        await select(page, 'a'); await page.locator('#a').dispatchEvent('compositionstart'); await page.keyboard.press('ArrowRight'); assert.equal((await state(page)).id, 'a');
        await page.locator('#a').dispatchEvent('compositionend'); await select(page, 'a'); await page.keyboard.press('ArrowRight'); await selected(page, 'b');
        await select(page, 'a');
        await page.locator('#a').dispatchEvent('compositionstart');
        await page.locator('#before').focus();
        await select(page, 'a');
        await page.keyboard.press('ArrowRight');
        assert.equal((await state(page)).id, 'b', 'an interrupted composition cannot block the next edit');
        await page.locator('#b').evaluate(input => { input.setAttribute('role', 'combobox'); input.setAttribute('aria-expanded', 'true'); });
        await page.keyboard.press('ArrowRight'); assert.equal((await state(page)).id, 'b');
        await page.locator('#c').evaluate(input => { input.parentElement.innerHTML = '<select id="native"><option value="1">One</option><option value="2">Two</option></select>'; });
        await page.locator('#native').focus(); await page.keyboard.press('ArrowDown'); assert.equal((await state(page)).id, 'native'); assert.equal(await page.locator('#native').inputValue(), '2');
    } finally { await page.close(); }
});
test('new rows acquire the same navigation and disposal removes the key handler', async () => {
    const page = await grid();
    try {
        await page.locator('tbody').evaluate(body => body.insertAdjacentHTML('beforeend', '<tr><td class="行操作列"></td><td><input id="g" value="Golf"></td><td><input id="h" value="Hotel"></td><td><input id="i" value="India"></td></tr>'));
        await page.waitForFunction(() => document.querySelector('#g').closest('td').getAttribute('role') === 'gridcell');
        await select(page, 'd'); await page.keyboard.press('ArrowDown'); await selected(page, 'g');
        await page.evaluate(() => window.engine.dispose()); await select(page, 'a'); await page.keyboard.press('ArrowRight'); assert.equal((await state(page)).id, 'a');
    } finally { await page.close(); }
});

test('行の再描画は未操作の表や離れた表にフォーカスを戻さない', async () => {
    const page = await grid();
    try {
        const replace = () => page.evaluate(async () => {
            const body = document.querySelector('tbody');
            body.innerHTML = body.innerHTML;
            await Promise.resolve();
            return document.activeElement.tagName;
        });
        assert.equal(await replace(), 'BODY');
        await select(page, 'b');
        await page.locator('#after').focus();
        await page.locator('#after').evaluate(el => el.blur());
        assert.equal(await replace(), 'BODY');
        await select(page, 'e');
        await replace();
        await selected(page, 'e');
    } finally { await page.close(); }
});

test('編集中の行を削除すると同じ列へ移動し、別の表に移された行へは移動しない', async () => {
    const page = await grid();
    try {
        await select(page, 'b');
        await page.evaluate(() => document.querySelector('#a').closest('tr').remove());
        await selected(page, 'e');
        await page.evaluate(() => {
            const other = document.createElement('table');
            document.body.append(other);
            other.createTBody().append(document.querySelector('#e').closest('tr'));
        });
        assert.equal(await page.locator('#grid').getAttribute('tabindex'), '0');
        await page.evaluate(() => document.querySelector('#grid tbody').innerHTML = '<tr><td><input id="g"></td></tr>');
        await page.waitForFunction(() => document.querySelector('#g').closest('td').getAttribute('role') === 'gridcell');
        assert.equal(await page.locator('#g').locator('..').getAttribute('tabindex'), '0');
    } finally { await page.close(); }
});

test('表本体と見出しの差し替えでもセルの操作と列数を更新する', async () => {
    const page = await grid();
    try {
        await select(page, 'e');
        await page.evaluate(() => {
            const table = document.querySelector('#grid');
            table.tHead.outerHTML = '<thead><tr><th>A</th><th>B</th></tr></thead>';
            table.tBodies[0].outerHTML = '<tbody><tr><td><input id="x"></td><td><input id="y" value="New"></td></tr></tbody>';
        });
        assert.equal(await page.locator('#grid').getAttribute('aria-colcount'), '2');
        await selected(page, 'y');
        await page.keyboard.press('Shift+Tab');
        await selected(page, 'x');
        await page.evaluate(() => document.querySelector('#grid thead tr').insertCell());
        assert.equal(await page.locator('#grid').getAttribute('aria-colcount'), '3');
    } finally { await page.close(); }
});

test('Tab は操作列だけの行を越えて別の tbody に移り、Shift+Tab で戻る', async () => {
    const page = await grid();
    try {
        await page.evaluate(() => {
            const table = document.querySelector('#grid');
            table.createTBody().innerHTML = '<tr><td class="行操作列"></td></tr><tr><td><input id="g" value="Golf"></td></tr>';
        });
        await select(page, 'f');
        await page.keyboard.press('Tab');
        await selected(page, 'g');
        await page.keyboard.press('Shift+Tab');
        await selected(page, 'f');
    } finally { await page.close(); }
});

test('ラジオボタンの取消は同じ組の元の選択を戻し、前のセルの編集には触れない', async () => {
    const page = await grid();
    try {
        await page.evaluate(() => {
            document.querySelector('#b').parentElement.innerHTML = '<input id="one" type="radio" name="value" checked>';
            document.querySelector('#e').parentElement.innerHTML = '<input id="two" type="radio" name="value">';
        });
        await page.locator('#a').fill('edited');
        await page.locator('#two').click();
        assert.equal(await page.locator('#one').isChecked(), false);
        await page.keyboard.press('Escape');
        assert.equal(await page.locator('#one').isChecked(), true);
        assert.equal(await page.locator('#two').isChecked(), false);
        assert.equal(await page.locator('#a').inputValue(), 'edited');
    } finally { await page.close(); }
});

for(const key of ['Enter','Tab','ArrowDown','Control+Enter','＊']){
    test(key+' で新規行を待つ間に操作を続けたら古い要求でフォーカスを動かさない',async()=>{
        const page=await newPage();
        try{
            await loadEditorPage(page);
            const failures=[];
            const add=key==='Control+Enter'||key==='＊';
            for(const action of key==='＊'?['待機','ほかのセル']:['待機','追加入力','ほかのセル','往復','変換開始','左移動','取消']){
                await page.setContent(`<div class="結果グリッド領域"><table><tbody>
                    <tr><td class="行操作列"></td><td><textarea id="other" class="セル入力"></textarea></td></tr>
                    <tr data-grid-placeholder><td class="行操作列"><button data-grid-add>＊</button></td>
                    <td><textarea id="source" class="セル入力"></textarea></td></tr>
                </tbody></table></div>`);
                await page.evaluate(async()=>{
                    window.grid=(await import('/interaction.js')).編集グリッドを初期化(document.querySelector('table'),true);
                });
                const input=page.locator(add?'#other':'#source');
                await input.fill('1');
                if(key==='＊')await page.locator('[data-grid-add]').click();
                else await input.press(key);
                if(action==='追加入力')await page.keyboard.type('2');
                if(action==='ほかのセル'||action==='往復')await page.locator(add?'#source':'#other').focus();
                if(action==='往復')await input.focus();
                if(action==='変換開始')await input.dispatchEvent('compositionstart');
                if(action==='左移動')await input.press('ArrowLeft');
                if(action==='取消')await input.press('Escape');
                const before=await state(page);
                await page.evaluate(add=>{
                    const row=document.querySelector('[data-grid-placeholder]');
                    const next=row.cloneNode(true);
                    next.querySelector('textarea').id='new';
                    next.querySelector('textarea').value='';
                    if(!add){
                        row.removeAttribute('data-grid-placeholder');
                        row.setAttribute('data-grid-new','');
                        row.after(next);
                    }else{
                        next.removeAttribute('data-grid-placeholder');
                        next.setAttribute('data-grid-new','');
                        row.before(next);
                    }
                },add);
                const after=await state(page);
                await page.evaluate(()=>window.grid.dispose());
                if(action==='待機')assert.equal(after.id,'new');
                else if(!isDeepStrictEqual(after,before))failures.push(action);
            }
            assert.deepEqual(failures,[]);
        }finally{await page.close();}
    });
}

test('新規行の別の列だけに値があれば、空の列からも次行の同じ列に進む',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent('<table><tbody><tr data-grid-placeholder><td><textarea class="セル入力"></textarea></td><td><textarea class="セル入力"></textarea></td></tr></tbody></table>');
        await page.evaluate(async()=>{
            window.grid=(await import('/interaction.js')).編集グリッドを初期化(document.querySelector('table'),true);
        });
        const fields=page.locator('textarea');
        await fields.first().fill('1');
        await fields.nth(1).press('Enter');
        await page.evaluate(()=>{
            const row=document.querySelector('tr');
            const next=row.cloneNode(true);
            next.querySelector('textarea').value='';
            row.removeAttribute('data-grid-placeholder');
            row.after(next);
        });
        assert.equal(await fields.nth(3).evaluate(el=>el===document.activeElement),true);
        assert.equal(await fields.first().inputValue(),'1');
    }finally{await page.close();}
});

async function clipboardGrid() {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent('<table><thead><tr><th></th></tr></thead><tbody><tr><td><button data-grid-row-select aria-pressed="true">1</button></td></tr><tr data-grid-placeholder><td></td><td><textarea class="セル入力"></textarea></td></tr></tbody></table>');
    await page.evaluate(async () => {
        const grid = document.querySelector('table');
        const values = ['A\tB', '引用"符', '前\n後', '改\r\n行', ''];
        for (const value of values) {
            const cell = document.createElement('textarea');
            if (value.includes('\r')) cell.dataset.gridCr = value;
            cell.className = 'セル入力';
            cell.value = value;
            grid.tBodies[0].rows[0].insertCell().append(cell);
        }
        const module = await import('/interaction.js');
        window.pasted = [];
        grid.dataset.gridMaxRows = "1000";
        grid.dataset.gridMaxBytes = String(16 * 1024 * 1024);
        window.grid = module.編集グリッドを初期化(grid, true, {
            async invokeMethodAsync(method, rows, overLimit) {
                if (method === 'PasteGridRows') {
                    window.pasted.push(rows);
                    window.overLimit = overLimit;
                }
            }
        });
        window.transfer = (type, text) => {
            const data = new DataTransfer();
            if (type === 'paste') data.setData('text/plain', text);
            const button = grid.querySelector('[data-grid-row-select]');
            button.setAttribute('aria-pressed', 'true');
            button.dispatchEvent(new ClipboardEvent(type, {bubbles:true,cancelable:true,clipboardData:data}));
            return data.getData('text/plain');
        };
    });
    return page;
}

test('行貼付の上限超過は本文を送らず、引用内の改行と末尾の改行は行数に含めない', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const full = '"a\nb"\r\n'.repeat(1000);
            const paste = text => {
                window.transfer('paste', text);
                return [window.pasted.at(-1)?.length ?? null, window.overLimit];
            };
            return [paste(full + 'x'.repeat(17 * 1024 * 1024)), paste(full), paste('"a'), window.pasted.length];
        });
        assert.deepEqual(result, [[null, 'rows'], [1000, null], [null, null], 3]);
    } finally { await page.close(); }
});

test('通信上限を超える行とセルの貼付は本文を渡さず元の入力と選択を保持する', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const field = document.querySelector('[data-grid-placeholder] textarea');
            field.value = '先頭と末尾';
            field.setSelectionRange(2, 3);
            const paste = text => {
                const data = new DataTransfer();
                data.setData('text/plain', text);
                const prevented = !field.dispatchEvent(new ClipboardEvent('paste', {bubbles:true,cancelable:true,clipboardData:data}));
                return [prevented, window.pasted.length, window.pasted.at(-1) === null, window.overLimit];
            };
            const large = '表'.repeat(6 * 1024 * 1024);
            return [paste('1\t'+large), paste(large), paste('1\t'+'\\'.repeat(8 * 1024 * 1024)),
                paste('小'), paste('1\t小'), field.value, field.selectionStart, field.selectionEnd];
        });
        assert.deepEqual(result, [[true,1,true,'bytes'], [true,2,true,'bytes'], [true,3,true,'bytes'],
            [false,3,true,'bytes'], [true,4,false,null], '先頭と末尾', 2, 3]);
    } finally { await page.close(); }
});

test('送信枠に収まる境界をJSONのUTF-8容量と照合し、セルは置換後の値で判定する', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const grid = document.querySelector('table');
            const field = grid.querySelector('[data-grid-placeholder] textarea');
            const text = '表💡"\\\u0001'.repeat(20);
            const limit = value => 1024 + new TextEncoder().encode(JSON.stringify(value)).length;
            const row = '"'+text.replaceAll('"','""')+'"\t末尾';
            grid.dataset.gridMaxBytes = String(limit([[text, '末尾']]));
            window.transfer('paste', row);
            const accepted = window.pasted.at(-1)?.[0][0] === text;
            window.transfer('paste', row+'a');
            const rejected = window.overLimit;
            field.value = '前置換後';
            field.setSelectionRange(1, 3);
            grid.dataset.gridMaxBytes = String(limit('前'+text+'後'));
            const paste = value => {
                const data = new DataTransfer();
                data.setData('text/plain', value);
                return field.dispatchEvent(new ClipboardEvent('paste', {bubbles:true,cancelable:true,clipboardData:data}));
            };
            return [accepted, rejected, paste(text), paste(text+'a'), window.pasted.length];
        });
        assert.deepEqual(result, [true,'bytes',true,false,3]);
    } finally { await page.close(); }
});

test('行コピーと再貼付でタブ・引用符・改行・空文字を保持する', async () => {
    const page = await clipboardGrid();
    try {
        const pasted = await page.evaluate(() => {
            window.transfer('paste', window.transfer('copy'));
            return window.pasted;
        });
        assert.deepEqual(pasted, [[['A\tB', '引用"符', '前\n後', '改\r\n行', '']]]);
    } finally { await page.close(); }
});

test('行形式があれば改行を統一された後もセルごとの CR・LF・CRLF と空欄を復元する', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const row = document.querySelector('tbody tr');
            row.cells[1].innerHTML = '<textarea class="セル入力" data-grid-null></textarea>';
            const value = '単独\r引用"符\n末尾\r\n';
            const cell = row.cells[2].firstElementChild;
            cell.dataset.gridCr = cell.value = value;
            row.after(row.cloneNode(true));
            const button = row.querySelector('button');
            for (const newline of ['\r\n','\n']) {
                const clipboardData = new DataTransfer();
                button.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
                const text = clipboardData.getData('text/plain');
                clipboardData.setData('text/plain',text.replace(/\r\n?|\n/g,newline));
                button.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData}));
            }
            return window.pasted;
        });
        const row = [null,'単独\r引用"符\n末尾\r\n','前\n後','改\r\n行',''];
        assert.deepEqual(result, [[row,row],[row,row]]);
    } finally { await page.close(); }
});

test('途中の行に閉じ忘れや閉じ引用符の後の余分な文字があれば全体を拒否する', async () => {
    const page = await clipboardGrid();
    try {
        const pasted = await page.evaluate(() => {
            for (const text of ['1\t先頭\r\n2\t"途中\n3\t末尾', '1\t"値"余分']) window.transfer('paste', text);
            window.transfer('paste', '1\t"正""常"\r\n2\t"複数\n行"\r\n');
            return window.pasted;
        });
        assert.deepEqual(pasted, [null, null, [['1', '正"常'], ['2', '複数\n行']]]);
    } finally { await page.close(); }
});

test('Esc は再描画前の連続編集でも CRLF と NULL と空文字を区別して戻す', async () => {
    const page = await clipboardGrid();
    try {
        const edits = await page.evaluate(async () => {
            const fields = document.querySelectorAll('tr:first-child .セル入力');
            const events = [];
            for (const field of [fields[3], fields[4], fields[4]]) {
                field.addEventListener('gridrestore', record);
                function record(event) { events.push(event.detail); }
                field.focus();
                for (const text of ['a','b']) {
                    field.value = text;
                    field.dispatchEvent(new Event('input', {bubbles:true}));
                    field.removeAttribute('data-grid-cr');
                    field.removeAttribute('data-grid-null');
                    field.value = '';
                    field.dispatchEvent(new Event('input', {bubbles:true}));
                    field.dispatchEvent(new KeyboardEvent('keydown', {key:'Escape', bubbles:true, cancelable:true}));
                }
                field.blur();
                field.removeEventListener('gridrestore', record);
                await Promise.resolve();
                if (field === fields[4]) field.setAttribute('data-grid-null', '');
            }
            return events;
        });
        assert.deepEqual(edits, ['改\r\n行','改\r\n行','','',null,null]);
    } finally { await page.close(); }
});

test('描画応答を待たずに行コピーしても、入力後と Esc 直後の空欄と改行が一致する', async () => {
    const page = await clipboardGrid();
    try {
        const pasted = await page.evaluate(() => {
            const row = document.querySelector('tbody tr');
            const button = row.querySelector('button');
            const copy = () => {
                const clipboardData = new DataTransfer();
                button.setAttribute('aria-pressed','true');
                button.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
                button.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData}));
            };
            for (const field of [row.cells[5].firstElementChild, row.cells[4].firstElementChild]) {
                if (field.value === '') field.setAttribute('data-grid-null','');
                field.focus();
                const original = field.value;
                for (const value of ['変更',original]) {
                    field.value = value;
                    field.dispatchEvent(new Event('input',{bubbles:true}));
                }
                copy();
                field.removeAttribute('data-grid-null');
                field.removeAttribute('data-grid-cr');
                field.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true,cancelable:true}));
                copy();
            }
            return window.pasted.map(rows=>rows[0].slice(-2));
        });
        assert.deepEqual(pasted, [['改\r\n行',''],['改\r\n行',null],['改\n行',null],['改\r\n行',null]]);
    } finally { await page.close(); }
});

test('行形式だけが空文字と削除予定行を含む NULL を区別する', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const row = document.querySelector('tbody tr');
            row.cells[1].innerHTML = '<textarea class="セル入力" data-grid-null></textarea>';
            row.cells[3].innerHTML = '<textarea class="セル入力"></textarea>';
            row.cells[5].innerHTML = '<span class="削除セル" data-grid-null></span>';
            const clipboardData = new DataTransfer();
            const button = row.querySelector('button');
            button.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
            button.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData}));
            window.transfer('paste', clipboardData.getData('text/plain'));
            return window.pasted;
        });
        assert.deepEqual(result, [
            [[null,'引用"符','','改\r\n行',null]],
            [['','引用"符','','改\r\n行','']]
        ]);
    } finally { await page.close(); }
});

test('空の表ではコピー元が一列一行でも引用符を復元し、通常の文字貼り付けは引き取らない', async () => {
    const page = await clipboardGrid();
    try {
        const result = await page.evaluate(() => {
            const row = document.querySelector('tbody tr');
            while (row.cells.length > 2) row.deleteCell(-1);
            const button = row.querySelector('button');
            const target = document.querySelector('[data-grid-placeholder] textarea');
            const paste = clipboardData => target.dispatchEvent(new ClipboardEvent('paste', {bubbles:true, cancelable:true, clipboardData}));
            const plain = new DataTransfer();
            plain.setData('text/plain','"文字"');
            const native = paste(plain);
            for (const value of ['引用"符','',null,'NULL']) {
                const input = row.querySelector('textarea');
                input.toggleAttribute('data-grid-null', value === null || value === 'NULL');
                input.value = value ?? '';
                button.setAttribute('aria-pressed','true');
                const clipboardData = new DataTransfer();
                button.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
                paste(clipboardData);
            }
            return { native, pasted: window.pasted };
        });
        assert.deepEqual(result, { native:true, pasted:[[['引用"符']],[['']],[[null]],[['NULL']]] });
    } finally { await page.close(); }
});

async function rowGrid() {
    const page = await newPage();
    await loadEditorPage(page);
    await page.setContent('<style>div{margin:80px;height:200px;overflow:auto;width:400px}table{border-spacing:0;width:100%}td,th{height:28px}th{position:sticky;top:0;background:white}</style><div><table><thead><tr><th>#</th><th>値</th></tr></thead><tbody></tbody></table></div>');
    await page.evaluate(async () => {
        const table = document.querySelector('table');
        table.tBodies[0].innerHTML = Array.from({length:30}, (_, i) =>
            '<tr><td class="行操作列"><button data-grid-row-select aria-pressed="false">'+i+'</button></td><td><textarea class="セル入力" rows="1">'+i+'</textarea><input type="date" data-grid-accessory></td></tr>').join('');
        window.engine = (await import('/interaction.js')).編集グリッドを初期化(table, true, {});
    });
    return page;
}
async function selectedRows(page) {
    return page.locator('tbody tr[aria-selected=true] button').allTextContents();
}
async function pointAtRow(page, index) {
    const box = await page.locator('tbody button').nth(index).boundingBox();
    await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
}
test('行のドラッグを縮めても Ctrl で追加する前の選択を残し、表示順にコピーする', async () => {
    const page = await rowGrid();
    try {
        await page.locator('tbody button').first().click();
        await page.keyboard.down('Control');
        await pointAtRow(page, 2);
        await page.mouse.down();
        await pointAtRow(page, 4);
        assert.deepEqual(await selectedRows(page), ['0','2','3','4']);
        await pointAtRow(page, 1);
        assert.deepEqual(await selectedRows(page), ['0','1','2']);
        await pointAtRow(page, 3);
        await page.mouse.up();
        await page.keyboard.up('Control');
        assert.deepEqual(await selectedRows(page), ['0','2','3']);
        assert.equal(await page.evaluate(() => {
            const clipboardData = new DataTransfer();
            document.activeElement.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
            return clipboardData.getData('text/plain');
        }), '0\r\n2\r\n3');
    } finally { await page.close(); }
});

test('日付の補助入力を操作しても行選択を変更しない', async () => {
    const page = await rowGrid();
    try {
        await page.locator('tbody button').first().click();
        const date = page.locator('[data-grid-accessory]').nth(1);
        await date.click({position:{x:10,y:10}});
        assert.deepEqual(await selectedRows(page), ['0']);
        assert.equal(await date.evaluate(el => el === document.activeElement), true);
    } finally { await page.close(); }
});

test('表の外までドラッグしても自動スクロール中の表示端まで選び、離すと止まる', async () => {
    const page = await rowGrid();
    try {
        await pointAtRow(page, 1);
        await page.mouse.down();
        const box = await page.locator('div').boundingBox();
        await page.mouse.move(box.x + 30, box.y + box.height + 40);
        await page.waitForFunction(() => document.querySelector('div').scrollTop > 50);
        await page.mouse.up();
        const end = await page.locator('div').evaluate(async el => {
            const before = el.scrollTop;
            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            const rows = [...el.querySelectorAll('tbody tr')].filter(row => row.getBoundingClientRect().bottom <= el.getBoundingClientRect().bottom);
            return {before, after:el.scrollTop, last:rows.at(-1).querySelector('button').textContent};
        });
        assert.equal(end.before, end.after);
        assert.ok((await selectedRows(page)).includes(end.last));
    } finally { await page.close(); }
});

test('ドラッグ途中で上の行が消えても新しい終点まで選択する', async () => {
    const page = await rowGrid();
    try {
        await pointAtRow(page, 2);
        await page.mouse.down();
        await pointAtRow(page, 3);
        assert.deepEqual(await selectedRows(page), ['2','3']);
        await page.locator('tbody tr').first().evaluate(row => row.remove());
        await pointAtRow(page, 3);
        await page.mouse.up();
        assert.deepEqual(await selectedRows(page), ['2','3','4']);
    } finally { await page.close(); }
});

test('選択中の行見出しからも続けてドラッグできる', async () => {
    const page = await rowGrid();
    try {
        await page.locator('tbody button').nth(1).click();
        await pointAtRow(page, 1);
        await page.mouse.down();
        await pointAtRow(page, 3);
        await page.mouse.up();
        assert.deepEqual(await selectedRows(page), ['1','2','3']);
    } finally { await page.close(); }
});

test('行見出しのキー操作で範囲を伸縮し、Ctrl で選択を保って移動できる', async () => {
    const page = await rowGrid();
    try {
        await page.locator('tbody button').nth(1).click();
        await page.keyboard.press('Shift+ArrowDown');
        await page.keyboard.press('Shift+ArrowDown');
        assert.deepEqual(await selectedRows(page), ['1','2','3']);
        await page.keyboard.press('Shift+ArrowUp');
        assert.deepEqual(await selectedRows(page), ['1','2']);
        await page.keyboard.press('Control+ArrowDown');
        await page.keyboard.press('Control+ArrowDown');
        await page.keyboard.press('Control+Space');
        assert.deepEqual(await selectedRows(page), ['1','2','4']);
    } finally { await page.close(); }
});

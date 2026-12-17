import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

import { assets,loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
const css = await readFile(new URL('manager.css',assets), 'utf8');

async function withBuildCopy(check){
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.evaluate(async()=>{
            document.body.innerHTML=`<section class="比較ソース"><div><button data-比較コードコピー="a" data-コピー成功="ok" data-コピー失敗="error">C#</button></div>
                <div class="比較スクロール"><div class="比較内側"><div id="editor"></div></div></div></section>
                <textarea>SQL</textarea><button data-テキストコピー><span>保存先</span></button><button id="other">詳細</button>`;
            const {mount}=await import('./source-merge.js');
            window.writes=[];
            window.ClipboardItem=class{constructor(items){this.items=items;}};
            Object.defineProperty(navigator,'clipboard',{value:{
                writeText:async value=>writes.push(value),
                write:([item])=>window.pending=item.items['text/plain'].then(async blob=>writes.push(await blob.text()))
            }});
            window.fixture=mount(document.querySelector('section'),document.querySelector('#editor'),{
                invokeMethodAsync(method,file,version,draft){
                    if(method==='EditV'&&version!==1){window.lastEdit=draft;return Promise.resolve(true);}
                    if(method==='EditV')return new Promise(resolve=>{window.accept=resolve;});
                    if(method==='BuildCopyV'){
                        window.request={file,version,draft};
                        if(window.immediate)return Promise.resolve("different version");
                        return new Promise(resolve=>{window.finish=resolve;});
                    }
                    return Promise.resolve(null);
                }
            });
            window.show=(file,version,left,right)=>fixture.update(file,left,right,[[0,right.length]],false,false,null,null,false,version,null,null,true);
            show('code.cs',1,'old','new');
            document.querySelector('[data-テキストコピー]').onclick=()=>navigator.clipboard.writeText('保存先');
        });
        await check(page);
    }finally{await page.close();}
}

for(const action of ['cut','manager','unrelated']){
    test('宣言の取得中に別の欄で操作したときのコピー順 '+action,()=>withBuildCopy(async page=>{
        await page.locator('[data-比較コードコピー]').click();
        if(action==='cut'){
            const input=page.locator('textarea');
            await input.focus();
            await input.dispatchEvent('cut',{bubbles:true});
        }else{
            await page.locator(action==='manager'?'button span':'#other').click();
        }
        const actual=await page.evaluate(async()=>{
            finish('先のコード');
            try{await pending;}catch(error){if(error.name!=='AbortError')throw error;}
            return writes;
        });
        assert.deepEqual(actual,action==='unrelated'?['先のコード']:action==='manager'?['保存先']:[]);
    }));
}

for(const side of ["a","b"]){
    test("コードのコピー要求前に同じパスの版が変わっても新しい本文を渡さない "+side,()=>withBuildCopy(async page=>{
        const result=await page.evaluate(async side=>{
            const button=document.querySelector("[data-比較コードコピー]");
            window.immediate=true;
            button.dataset.比較コードコピー=side;
            button.click();
            show("code.cs",2,"other","changed");
            const success=await pending.then(()=>true,()=>false);
            return {success,writes,requested:!!window.request};
        },side);
        assert.deepEqual(result,{success:false,writes:[],requested:false});
    }));
}
for(const action of ["切替","破棄"]){
    test("宣言取得の途中で対象が消えたらコピーを完了しない "+action,()=>withBuildCopy(async page=>{
        await page.locator("[data-比較コードコピー]").click();
        await page.waitForFunction(()=>!!window.finish,null,{timeout:3000});
        const actual=await page.evaluate(async action=>{
            if(action==="切替")show("other.cs",1,"other","other");
            else fixture.dispose();
            finish("stale");
            return {success:await pending.then(()=>true,()=>false),writes};
        },action);
        assert.deepEqual(actual,{success:false,writes:[]});
    }));
}
test("比較欄の差分が拒否された後に同時に始まった確認はすべて失敗し、再操作は受け付ける",()=>withBuildCopy(async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("End");
    await page.keyboard.insertText("X");
    await page.locator('#other').focus();
    await page.waitForFunction(()=>!!window.accept);
    await page.evaluate(()=>accept(false));
    await page.waitForFunction(()=>document.querySelector('[aria-label="下書きのC#"]').innerText==='new');
    const confirmations=await page.evaluate(async()=>{
        const both=await Promise.all([fixture.flush(),fixture.flush()]);
        return [...both,await fixture.flush()];
    });
    assert.deepEqual(confirmations,[false,false,true]);
}));

test('比較欄が差分を拒否したら後続差分を新しい版に送らず、次の編集は新しい本文から始める',()=>withBuildCopy(async page=>{
    const draft=page.getByLabel('下書きのC#',{exact:true});
    await draft.press('End');
    await page.keyboard.insertText('X');
    await page.evaluate(()=>{window.first=fixture.flush();});
    await page.keyboard.insertText('Y');
    const result=await page.evaluate(async()=>{
        const second=fixture.flush();
        show('code.cs',2,'old','remote');
        accept(false);
        return [await first,await second,!!window.lastEdit];
    });
    assert.deepEqual(result,[false,false,false]);
    assert.equal(await draft.innerText(),'remote');
    await draft.press('End');
    await page.keyboard.insertText('Z');
    assert.deepEqual(await page.evaluate(async()=>[await fixture.flush(),window.lastEdit]),[true,[{from:6,to:6,insert:'Z'}]]);
    assert.equal(await draft.innerText(),'remoteZ');
}));

for(const change of ['版','範囲','同じ内容']){
    test('比較欄の入力確認中に本文が同じまま更新された場合 '+change,()=>withBuildCopy(async page=>{
        const draft=page.getByLabel('下書きのC#',{exact:true});
        await draft.press('End');
        await page.keyboard.insertText('X');
        const result=await page.evaluate(async change=>{
            const checking=fixture.flush();
            fixture.update('code.cs',change==='版'?'latest':'old','newX',change==='範囲'?[]:[[0,4]],false,false,null,null,false,change==='版'?3:2);
            accept(true);
            return [await checking,await fixture.flush()];
        },change);
        assert.deepEqual(result,[change==='同じ内容',true]);
        assert.equal(await draft.innerText(),'newX');
    }));
}

test("比較欄の公開版コピーは先行編集の受理後に確認済みの版を要求する",()=>withBuildCopy(async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("End");
    await page.keyboard.insertText("X");
    await page.evaluate(()=>{window.first=fixture.flush();});
    await page.keyboard.insertText("Y");
    await page.locator("[data-比較コードコピー]").click();
    const early=await page.evaluate(()=>{const early=!!window.request;accept(true);return early;});
    assert.equal(early,false);
    await page.waitForFunction(()=>!!window.finish,null,{timeout:3000});
    const actual=await page.evaluate(async()=>{
        finish("published");
        await pending;
        return {request,writes};
    });
    assert.deepEqual(actual,{request:{file:"code.cs",version:3,draft:false},writes:["published"]});
}));

test('ツリー行の空白を押しても後から現れた削除操作には当たらない',async()=>{
    const page=await newPage();
    try{
        const sidebar=await readFile(new URL('sidebar-layout.css',assets),'utf8');
        await page.setContent(`<style>${css}${sidebar}</style><div class="DB一覧" style="width:300px">
            <div class="対象行" tabindex="0"><div class="対象内容"><span class="対象名">ItemList</span></div>
            <span class="行右操作"><button class="行右ボタン">複製</button><button class="行右ボタン">削除</button></span></div></div>
            <input aria-label="別の欄">`);
        const row=page.locator('.対象行'), label=page.locator('.対象名'), remove=page.getByText('削除');
        await row.evaluate(el=>el.addEventListener('click',e=>{el.dataset.hit=e.target.closest('button')?.textContent??'行';el.dataset.選択中='true';}));
        await row.focus();
        const rect=await remove.boundingBox();
        const initial=await row.boundingBox();
        const x=rect.x+rect.width/2,y=rect.y+rect.height/2;
        await page.locator('input').focus();
        await page.mouse.move(x,initial.y-4);
        assert.equal(await remove.isVisible(),false);
        assert.deepEqual(await row.boundingBox(),initial);
        await page.mouse.click(x,y);
        assert.equal(await row.getAttribute('data-hit'),'行');
        await page.mouse.click(x,y);
        assert.equal(await row.getAttribute('data-hit'),'行');
        await page.mouse.move(x,initial.y-4);
        await page.locator('input').focus();
        await page.mouse.click(x,y);
        assert.equal(await row.getAttribute('data-hit'),'行','別の欄から選択済み行の同じ位置に戻る');
        await page.mouse.move(x,initial.y-4);
        await page.keyboard.press('Tab');
        assert.equal(await page.getByText('複製').evaluate(el=>el===document.activeElement),true);
        await row.evaluate(el=>el.dataset.選択中='false');
        await page.locator('input').focus();
        await label.hover();
        assert.equal(await remove.isVisible(),true);
        await page.mouse.move(x,y,{steps:10});
        await remove.click({timeout:2000});
        assert.equal(await row.getAttribute('data-hit'),'削除');
    }finally{await page.close();}
});

test('編集操作は左上に現れ、別の欄に移っても本文の位置を変えない',async()=>{
    const page=await newPage();
    try{
        await page.setContent(`<style>${css}</style><main class="管理ワークスペース"><section class="作業領域">
            ${['C#','SQL'].map(name=>`<div class="コード操作枠"><div class="編集操作欄"><div class="コードコピー操作"><button class="コードコピーボタン">コピー</button></div><button>実行</button></div><textarea>${name}</textarea></div>`).join('')}
            <div class="グリッド見出し"><div>商品</div><div class="グリッド操作"><button>保存</button></div></div>
            </section></main>`);
        const editor=page.locator('textarea').first();
        const bar=page.locator('.編集操作欄').first();
        const visible=()=>bar.evaluate(el=>getComputedStyle(el).opacity);
        for(const width of [1100,360]){
            await page.setViewportSize({width,height:600});
            await page.locator('.グリッド操作 button').focus();
            const before=await editor.boundingBox();
            assert.equal(await visible(),'0');
            await editor.focus();
            assert.equal(await visible(),'1');
            const copy=await bar.locator('button').first().boundingBox();
            assert.ok(Math.abs(copy.x-before.x)<2&&copy.y+copy.height<=before.y);
            await bar.locator('button').first().click();
            assert.equal(await visible(),'1');
            await page.locator('textarea').last().focus();
            assert.equal(await visible(),'0');
            assert.deepEqual(await editor.boundingBox(),before);
            const title=await page.locator('.グリッド見出し>div').first().boundingBox();
            const action=await page.locator('.グリッド操作 button').boundingBox();
            assert.ok(action.x-title.x-title.width<=20);
        }
    }finally{await page.close();}
});
test('比較欄・計画・ツリーの操作は対象の左上に集まり、狭い幅でも重ならない',async()=>{
    const page=await newPage();
    try{
        const styles=await Promise.all(['sidebar-layout.css','plan-code-link.css'].map(name=>readFile(new URL(name,assets),'utf8')));
        const copy='<div class="コードコピー操作"><button class="コードコピーボタン">複製</button></div>';
        await page.setContent(`<style>${css}${styles.join('')}</style>
            <div class="比較内側"><div class="比較見出し"><div>${copy}<span>現在</span></div><div>${copy}<span>下書き</span></div></div><textarea></textarea></div>
            <div class="計画コード欄"><div class="計画コード見出し">${copy}<strong>生成コード</strong></div><pre tabindex="0">x</pre></div>
            <div class="物理図枠"><div class="キャッシュ図スクロール" style="height:320px"></div><div class="グラフズーム操作"><button>全体表示</button></div></div>
            <div class="DB一覧"><div class="対象行" tabindex="0"><span class="操作帯"></span><div class="対象内容"><span class="対象名">商品</span></div><span class="行右操作"><button>変更</button></span></div></div>`);
        for(const width of [1100,600]){
            await page.setViewportSize({width,height:640});
            for(const [scope,target] of [['.比較内側','textarea'],['.計画コード欄','pre']]){
                await page.locator(target).focus();
                const buttons=page.locator(scope+' button');
                for(const button of await buttons.all()){
                    assert.equal(await button.evaluate(el=>getComputedStyle(el.parentElement).opacity),'1');
                    const bounds=await button.boundingBox();
                    const pane=await button.locator('../..').boundingBox();
                    assert.ok(Math.abs(bounds.x-pane.x)<=2 && bounds.x+bounds.width<=pane.x+pane.width);
                }
            }
            const zoom=await page.locator('.物理図枠 .グラフズーム操作').boundingBox();
            const graph=await page.locator('.キャッシュ図スクロール').boundingBox();
            assert.ok(zoom.x+zoom.width<=graph.x&&graph.width>0&&Math.abs(zoom.y-graph.y)<12);
            await page.locator('.対象行').focus();
            const label=await page.locator('.対象名').boundingBox();
            const command=await page.locator('.行右操作 button').boundingBox();
            assert.ok(command.x>=label.x+label.width && command.x-label.x-label.width<20);
            assert.equal(await page.locator('.計画コード欄 .コードコピー操作').evaluate(el=>getComputedStyle(el).opacity),'0');
        }
    }finally{await page.close();}
});
async function editor({ database = true, lines = 200, rows = 18, sync = false, language = "cs", symbols = null } = {}) {
    const page = await newPage({ viewport: { width: 1100, height: 900 } });
    await loadEditorPage(page);
    await page.setContent(`<style>${css}</style><div class="管理ワークスペース"><main class="作業領域"><header class="上部バー">Workspace</header><section class="文書領域 コード文書"><div class="文書見出し"><h1>Database</h1></div><nav class="表示切替"><button>C#</button></nav><div class="コード見出し">Database.cs</div><div id="editor" class="色付きコード" style="--コード行数:${rows}"><div class="コード行番号"><pre id="numbers"></pre></div><div class="コード編集枠"><pre id="color" class="コード色表示"><code></code></pre><textarea id="input" wrap="off" spellcheck="false"></textarea></div></div></section></main></div>`);
    await page.evaluate(async ({ url, database, lines, sync, language, symbols }) => {
        const root = document.querySelector('#editor');
        if (language === "rel") root.parentElement.dataset.codeLanguage = language;
        if (database) root.classList.add('DBコード枠');
        const input = document.querySelector('#input');
        input.value = Array.from({ length: lines }, (_, i) => `int value${i} = ${'1234567890'.repeat(35)};`).join('\n');
        const color = document.querySelector('#color');
        color.querySelector('code').textContent = input.value + '\n';
        const numbers = document.querySelector('#numbers');
        numbers.textContent = Array.from({ length: lines }, (_, i) => i + 1).join('\n');
        window.sent=[];window.versions=[];
        const receiver=sync?{invokeMethodAsync:async(method,value,version)=>{window.sent.push(value);window.versions.push(version);}}:null;
        window.engine = (await import(url)).コード表示を初期化(root, input, color, numbers, receiver, language === "sql",
            symbols && {invokeMethodAsync:async()=>symbols});
    }, { url: '/interaction.js', database, lines, sync, language, symbols });
    await page.waitForFunction(() => document.querySelector('#color').style.height !== '');
    return page;
}

for (const language of ['sql','cs','rel']) test(language+' 貼り付けが上限を超えても選択中の本文を部分置換せず、再入力とUndoを保つ',async()=>{
    const page=await editor({language,lines:0,sync:true});
    try {
        const result=await page.evaluate(async language=>{
            const input=document.querySelector('#input');
            const status=document.createElement('small');
            status.dataset.codeInputLimit='入力が長すぎます';
            status.hidden=true;
            input.closest('#editor').before(status);
            input.dataset.maxBytes=String(16*1024*1024);
            if(language==='sql') input.maxLength=65536;
            input.focus();
            const original='SELECT 1';
            input.value=original;
            input.setSelectionRange(7,8,'backward');
            const paste=text=>{
                const data=new DataTransfer();
                data.setData('text/plain',text);
                if(!input.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data})))return false;
                // 合成イベントでは既定の挿入が起きないため、許可されたSQLだけブラウザーの編集経路へ渡す。
                if(language==='sql'||text.length<100)document.execCommand('insertText',false,text);
                return true;
            };
            const allowed=paste(language==='sql'?'2'.repeat(65530):'表'.repeat(6*1024*1024));
            const before=[allowed,input.value.length,input.value===original,input.selectionStart,input.selectionEnd,input.selectionDirection,status.hidden];
            const retry=paste('2\r\n-- ok');
            const after=[retry,input.value,status.hidden];
            document.execCommand('undo');
            return [before,after,input.value];
        },language);
        assert.deepEqual(result,[[false,8,true,7,8,'backward',false],[true,'SELECT 2\n-- ok',true],'SELECT 1']);
    } finally {await page.close();}
});

test('SQL貼り付けは改行正規化後の上限ちょうどを許可し、破棄後に警告や制限を残さない',async()=>{
    const page=await editor({language:'sql',lines:0});
    try {
        const result=await page.evaluate(()=>{
            const input=document.querySelector('#input');
            const status=document.createElement('small');
            status.dataset.codeInputLimit='';
            status.hidden=true;
            input.closest('#editor').before(status);
            input.maxLength=65536;
            input.dataset.maxBytes=String(16*1024*1024);
            input.value='SELECT 1';
            input.setSelectionRange(7,8);
            const paste=text=>{
                const data=new DataTransfer();
                data.setData('text/plain',text);
                return input.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data}));
            };
            const full='2\r\n'+'x'.repeat(65527);
            const allowed=paste(full);
            const tooLong=paste(full+'x');
            window.engine.dispose();
            return [allowed,tooLong,status.hidden,paste(full+'x')];
        });
        assert.deepEqual(result,[true,false,true,true]);
    } finally {await page.close();}
});

async function dimensions(page) {
    return page.evaluate(() => {
        const input = document.querySelector('#input');
        const root = document.querySelector('#editor').getBoundingClientRect();
        const color = document.querySelector('#color').getBoundingClientRect();
        return { rootHeight: root.height, bottom: root.bottom, viewport: innerHeight, inputHeight: input.offsetHeight, clientHeight: input.clientHeight, colorHeight: color.height, documentBottom: document.querySelector('.文書領域').getBoundingClientRect().bottom, scrollHeight: document.documentElement.scrollHeight };
    });
}

test('Long source keeps a single bounded viewport and its horizontal scrollbar at the document bottom', async () => {
    const page = await editor();
    try {
        const size = await dimensions(page);
        assert.ok(Math.abs(size.rootHeight - size.inputHeight - 2) <= 1, JSON.stringify(size));
        assert.ok(size.bottom > size.viewport - 70 && size.bottom < size.viewport, JSON.stringify(size));
        assert.ok(size.documentBottom >= size.bottom && size.scrollHeight <= size.viewport + 2, JSON.stringify(size));
        assert.equal(size.colorHeight, size.clientHeight);
    } finally { await page.close(); }
});

test('Horizontal and vertical scroll move the colored text and gutter inside unchanged clipped viewports', async () => {
    const page = await editor();
    try {
        await page.locator('#input').evaluate(input => { input.scrollLeft = 240; input.scrollTop = 500; input.dispatchEvent(new Event('scroll')); });
        const state = await page.evaluate(() => {
            const input = document.querySelector('#input');
            return { x: input.scrollLeft, y: input.scrollTop, code: document.querySelector('#color code').style.transform, number: document.querySelector('#numbers').style.transform, colorTop: document.querySelector('#color').getBoundingClientRect().top, inputTop: input.getBoundingClientRect().top, gutterHeight: document.querySelector('.コード行番号').getBoundingClientRect().height, clientHeight: input.clientHeight };
        });
        assert.ok(state.x > 0 && state.y > 0);
        assert.equal(state.code, `translate(${-state.x}px, ${-state.y}px)`);
        assert.equal(state.number, `translateY(${-state.y}px)`);
        assert.equal(state.colorTop, state.inputTop);
        assert.equal(state.gutterHeight, state.clientHeight);
    } finally { await page.close(); }
});

test('Window resizing adjusts only database editors while snippets preserve their requested rows', async () => {
    const page = await editor();
    const snippet = await editor({ database: false, lines: 200, rows: 10 });
    try {
        const initial = await dimensions(page);
        const short = await dimensions(snippet);
        assert.equal(short.inputHeight, 172);
        assert.equal(short.rootHeight, 174);
        await page.setViewportSize({ width: 700, height: 650 });
        await page.waitForFunction(height => document.querySelector('#input').offsetHeight < height - 100, initial.inputHeight);
        const resized = await dimensions(page);
        assert.ok(resized.bottom > 580 && resized.bottom < 650, JSON.stringify(resized));
        assert.equal(resized.colorHeight, resized.clientHeight);
        await snippet.setViewportSize({ width: 700, height: 650 });
        assert.equal((await dimensions(snippet)).inputHeight, short.inputHeight);
    } finally { await page.close(); await snippet.close(); }
});

test('Highlight refresh preserves scrolling and disposal releases resize and scroll observation', async () => {
    const page = await editor();
    try {
        await page.evaluate(() => {
            const input = document.querySelector('#input');
            input.scrollTop = 200;
            input.dispatchEvent(new Event('scroll'));
            input.value += '\n// appended';
            window.engine.update();
        });
        assert.equal(await page.locator('#color code').textContent(), await page.locator('#input').inputValue() + '\n');
        assert.equal(await page.locator('#numbers').textContent().then(text => text.split('\n').at(-1)), '201');
        assert.equal(await page.locator('#editor').getAttribute('data-待機中'), 'false');
        assert.equal(await page.locator('#input').evaluate(input => input.scrollTop), 200);
        const before = await page.locator('#editor').getAttribute('style');
        await page.evaluate(() => window.engine.dispose());
        await page.setViewportSize({ width: 800, height: 700 });
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        assert.equal(await page.locator('#editor').getAttribute('style'), before);
    } finally { await page.close(); }
});

test('関係の警告は図の左上で編集欄を遮らず、選択すると欠落した参照の線が中央に来る',async()=>{
    const page=await newPage({viewport:{width:480,height:640},reducedMotion:'reduce'});
    try{
        await loadEditorPage(page);
        await page.setContent(`<style>${css}</style><main class="管理ワークスペース"><section class="関係文書" style="width:100%">
            <aside class="関係エラー吹き出し"><button data-relation-focus="r">参照先がありません</button></aside>
            <div class="関係図枠"><div class="関係図"><canvas></canvas><div class="関係図面" data-relation-stage>
                <article class="関係表" data-relation-table="A">注文</article>
                <button data-relation-edge="r" data-relation-id="r" data-from-table="A" data-to-table="B" data-relation-error="true">参照</button>
            </div><div data-relation-hint hidden></div><fieldset class="関係図入力" data-relation-panel>編集中</fieldset></div>
            <div class="グラフズーム操作" data-graph-zoom><output data-graph-zoom-value></output><div class="グラフズームトラック"><input type="range" min="1" max="200" data-graph-zoom-range></div><button data-graph-zoom-fit></button></div></div></section></main>`);
        await page.evaluate(async()=>{window.graph=(await import('./relationship-graph.js')).関係図を初期化(document.querySelector('.関係図'),{});});
        const warning=page.locator('[data-relation-focus]');
        const box=await page.locator('.関係図').boundingBox();
        const badge=await warning.boundingBox();
        const zoom=await page.locator('[data-graph-zoom]').boundingBox();
        assert.ok(badge.y+badge.height<=box.y&&Math.abs(badge.x-zoom.x)<12);
        assert.ok(zoom.x+zoom.width<=box.x&&Math.abs(zoom.y-box.y)<12);
        await page.locator('[data-relation-overview]').waitFor();
        await warning.click();
        await page.waitForFunction(()=>{
            const graph=document.querySelector('.関係図').getBoundingClientRect();
            const table=document.querySelector('.関係表').getBoundingClientRect();
            return Math.abs(table.right+40-graph.left-graph.width/2)<2;
        });
        await page.evaluate(()=>window.graph.dispose());
    }finally{await page.close();}
});

test('送信前に編集を取り消した後の再読込と、変換開始前の送信予約を区別する',async()=>{
    const page=await editor({lines:0,sync:true});
    try{
        await page.clock.install({time:new Date('2026-01-01T00:00:00Z')});
        await page.clock.pauseAt(new Date('2026-01-01T01:00:00Z'));
        const input=page.locator('#input');
        await input.focus();
        const result=await input.evaluate(async field=>{
            const edit=value=>{field.value=value;field.dispatchEvent(new InputEvent('input',{bubbles:true}));};
            edit('x');
            window.engine.update('older',null);
            const pending=field.value;
            edit('');
            await window.engine.flush();
            window.engine.update('loaded',null);
            const loaded=field.value;
            edit('a');
            field.dispatchEvent(new CompositionEvent('compositionstart'));
            edit('aか');
            return {pending,loaded};
        });
        await page.clock.fastForward(1100);
        const during=await input.evaluate(async field=>{
            field.blur();
            const synchronized=await window.engine.flush();
            field.focus();
            return {sent:window.sent.slice(),synchronized};
        });
        await input.evaluate(field=>{
            field.value='a漢';
            field.dispatchEvent(new CompositionEvent('compositionend',{data:'漢'}));
            field.dispatchEvent(new InputEvent('input',{bubbles:true}));
        });
        await page.clock.fastForward(1100);
        const after=await page.evaluate(()=>window.sent);
        assert.deepEqual({...result,during,after},{pending:'x',loaded:'loaded',during:{sent:[],synchronized:false},after:['a漢']});
    }finally{await page.close();}
});

test('A、B を送った後に A に戻した場合、最初の A の応答で最後の編集を消さない',async()=>{
    const page=await editor({lines:0,sync:true});
    try{
        const sent=await page.locator('#input').evaluate(async field=>{
            const edit=value=>{field.value=value;field.dispatchEvent(new InputEvent('input',{bubbles:true}));};
            edit('A');
            await window.engine.flush();
            edit('B');
            await window.engine.flush();
            edit('A');
            window.engine.update('A','A',1,1);
            window.engine.update('B','A',2,1);
            window.engine.update('B','B',2,2);
            await window.engine.flush();
            return [field.value,...window.sent];
        });
        assert.deepEqual(sent,['A','A','B','A']);
    }finally{await page.close();}
});

test('同じ行の編集では行番号を維持し、開始行や改行数が変わると更新する',async()=>{
    const page=await editor({lines:2,sync:true});
    try{
        const values=await page.evaluate(()=>{
            const input=document.querySelector('#input'),numbers=document.querySelector('#numbers');
            const old=numbers.firstChild;
            input.value+='x';
            input.dispatchEvent(new InputEvent('input',{bubbles:true}));
            const same=old===numbers.firstChild;
            document.querySelector('#editor').dataset.行番号開始='99';
            window.engine.update(input.value,input.value);
            const moved=numbers.textContent;
            input.value+='\n';
            input.dispatchEvent(new InputEvent('input',{bubbles:true}));
            return {same,moved,added:numbers.textContent};
        });
        assert.deepEqual(values,{same:true,moved:'99\n100',added:'99\n100\n101'});
    }finally{await page.close();}
});

test('編集範囲の上下端は改行の増減とスクロールに追従し、保護範囲での編集拒否は選択方向を保つ',async()=>{
    const page=await editor({lines:0,sync:true});
    try{
        const result=await page.locator('#input').evaluate(field=>{
            const root=document.querySelector('#editor');
            const prefix='前\n\n',suffix='\n後\n';
            root.dataset.codeEditStart=prefix.length;
            root.dataset.codeEditSuffix=suffix.length;
            const bounds=()=>{
                const style=getComputedStyle(field);
                return Array.from(root.querySelectorAll('.コード行番号,.コード編集枠'),area=>{
                    const paint=getComputedStyle(area);
                    const line=key=>Math.round((parseFloat(paint.getPropertyValue(key))+field.scrollTop-parseFloat(style.paddingTop))/parseFloat(style.lineHeight));
                    return [line('--編集上端'),line('--編集下端'),paint.backgroundImage.includes('linear-gradient')];
                });
            };
            window.engine.update(prefix+'a\nb'+suffix,null);
            const initial=bounds();
            window.engine.update(prefix+'x\n'.repeat(80)+suffix,null);
            field.scrollTop=parseFloat(getComputedStyle(field).lineHeight);
            field.dispatchEvent(new Event('scroll'));
            const scrolled=bounds();
            window.engine.update(prefix+suffix,null);
            const empty=bounds();
            field.focus();
            field.setSelectionRange(0,2,'backward');
            field.dispatchEvent(new InputEvent('beforeinput',{inputType:'historyUndo',bubbles:true}));
            field.value='invalid';
            field.dispatchEvent(new InputEvent('input',{inputType:'historyUndo',bubbles:true}));
            return {initial,scrolled,empty,restored:field.value===prefix+suffix,selection:[field.selectionStart,field.selectionEnd,field.selectionDirection]};
        });
        assert.deepEqual(result,{initial:[[2,4,true],[2,4,true]],scrolled:[[2,83,true],[2,83,true]],empty:[[2,3,true],[2,3,true]],restored:true,selection:[0,2,'backward']});
    }finally{await page.close();}
});

test('行番号を逆向きにドラッグでき、本文の差し替え後は以前のドラッグで選択を変えない',async()=>{
    const page=await editor({lines:0,sync:true});
    try{
        const input=page.locator('#input');
        const selection=()=>input.evaluate(f=>[f.selectionStart,f.selectionEnd,f.selectionDirection]);
        const {x,y,h}=await page.locator('#numbers').evaluate(gutter=>{
            window.engine.update('一\n😀\n三\n四',null);
            const box=gutter.getBoundingClientRect(),style=getComputedStyle(gutter);
            const h=parseFloat(style.lineHeight);
            return {x:box.left+box.width/2,y:box.top+parseFloat(style.paddingTop)+h/2,h};
        });
        await page.mouse.move(x,y+2*h);
        await page.mouse.down();
        assert.deepEqual(await selection(),[5,7,'forward']);
        await page.mouse.move(x,y+h);
        assert.deepEqual(await selection(),[2,7,'backward']);
        await page.evaluate(()=>window.dispatchEvent(new Event('blur')));
        await page.mouse.move(x,y);
        await page.mouse.up();
        assert.deepEqual(await selection(),[2,7,'backward']);
        await page.mouse.move(x,y+2*h);
        await page.mouse.down();
        await page.mouse.move(x,y+h);
        assert.deepEqual(await selection(),[2,7,'backward']);
        await page.evaluate(()=>window.engine.update('new first line\nnext',null));
        assert.equal(await input.inputValue(),'new first line\nnext');
        const after=await selection();
        await page.mouse.move(x,y);
        await page.mouse.up();
        assert.deepEqual(await selection(),after);
        await page.mouse.click(x,y+h);
        assert.deepEqual(await selection(),[15,19,'forward']);
        await page.evaluate(()=>window.engine.update('\n一\n\n二\n',null));
        await page.mouse.move(x,y+4*h);
        await page.mouse.down();
        await page.mouse.move(x,y);
        await page.mouse.up();
        assert.deepEqual(await selection(),[0,6,'backward']);
        await page.mouse.down();
        await page.mouse.move(x,y+3*h);
        await page.mouse.up();
        assert.deepEqual(await selection(),[0,6,'forward']);
        await page.mouse.move(x,y+2*h);
        await page.mouse.down();
        await page.mouse.move(x,y);
        assert.deepEqual(await selection(),[0,4,'backward']);
        await page.mouse.move(x,y+3*h);
        assert.deepEqual(await selection(),[3,6,'forward']);
        await page.mouse.move(x,y+h);
        await page.mouse.up();
        assert.deepEqual(await selection(),[1,4,'backward']);
    }finally{await page.close();}
});

async function loadPlanCode(page,numbers,spans){
    await loadEditorPage(page);
    const style=await readFile(new URL('plan-code-link.css',assets),'utf8');
    await page.setContent('<style>'+style+'</style><main data-plan-code-side="selected"><p>最適化前</p><div class="計画コードスクロール" tabindex="0"><pre class="計画コード行番号">'+numbers+'</pre><pre class="計画コード本文"><code data-plan-code data-plan-document="42" role="textbox" aria-multiline="true" aria-readonly="true">'+spans+'</code></pre></div><p>最適化後</p></main>');
    await page.evaluate(async()=>{
        window.engine=(await import('/plan-code-link.js')).attach(document.querySelector('main'),{invokeMethodAsync:async(...args)=>{window.chosen=args;}});
    });
}

test('実行計画の対応位置は改行と補助文字を含む原文のUTF-16単位で色の境界をまたぐ',async()=>{
    const page=await newPage();
    try{
        await loadPlanCode(page,'1\n2\n3','<span></span><span>受注</span><span>一覧</span>');
        const prefix='// 😀𠮷\r\n'.repeat(40)+'\r末尾\n';
        const errors=[];
        page.on('pageerror',error=>errors.push(error.message));
        await page.evaluate(prefix=>{
            const pane=document.querySelector('.計画コードスクロール');
            pane.querySelector('code span').textContent=prefix;
            Object.assign(pane.dataset,{planSpanNode:'n',planSpanStart:String(prefix.length),planSpanLength:'4',planReveal:'1'});
        },prefix);
        const marks=page.locator('.計画コード強調');
        await marks.first().waitFor({state:'attached'});
        const drawn=()=>page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>resolve()))));
        const verify=async()=>{
            const bounds=await page.evaluate(()=>{
                const root=document.querySelector('main').getBoundingClientRect();
                const marks=[...document.querySelectorAll('.計画コード強調')];
                const spans=document.querySelectorAll('code span');
                return [Number(marks[0].getAttribute('x'))+root.left,Number(marks[0].getAttribute('y'))+root.top,
                    spans[1].getBoundingClientRect().left,spans[1].getBoundingClientRect().top,
                    marks.reduce((sum,item)=>sum+Number(item.getAttribute('width')),0),
                    spans[1].getBoundingClientRect().width+spans[2].getBoundingClientRect().width];
            });
            for(const [a,b] of [[0,2],[1,3],[4,5]])assert.ok(Math.abs(bounds[a]-bounds[b])<1,JSON.stringify(bounds));
        };
        await verify();
        await page.locator('.計画コードスクロール').evaluate(pane=>pane.scrollTop-=20);
        await drawn();
        await verify();
        await page.locator('code span').last().click({position:{x:1,y:4}});
        assert.deepEqual(await page.evaluate(()=>window.chosen),['コード位置選択Async','selected','42',prefix.length+2]);
        await page.evaluate(()=>{
            const spans=document.querySelectorAll('code span');
            spans[0].firstChild.data=spans[0].textContent.slice(0,-1)+' ';
            spans[1].firstChild.data='新';
            spans[2].firstChild.data='受注先';
        });
        await drawn();
        await verify();
        for(const [start,length] of [[-1,1],[0,-1],[1.5,1],[prefix.length,5],[0,0]]){
            await page.evaluate(([start,length])=>{
                Object.assign(document.querySelector('.計画コードスクロール').dataset,{planSpanStart:start,planSpanLength:length});
            },[start,length]);
            await drawn();
            assert.equal(await marks.count(),0);
        }
        await page.locator('.計画コードスクロール').evaluate((pane,start)=>{
            Object.assign(pane.dataset,{planSpanStart:start,planSpanLength:'3'});
        },prefix.length+1);
        await drawn();
        assert.equal(await marks.count(),1);
        assert.deepEqual(errors,[]);
    }finally{await page.close();}
});

test('実行計画では表示順で行を選び、コード差し替えでドラッグとShiftの起点を解除する',async()=>{
    const page=await newPage();
    try{
        await loadPlanCode(page,'2\n5\n9','<span>一\n二</span><span>行\n三</span>');
        const {x,y,h}=await page.evaluate(()=>{
            const gutter=document.querySelector('.計画コード行番号'),box=gutter.getBoundingClientRect(),style=getComputedStyle(gutter);
            const h=parseFloat(style.lineHeight);
            return {x:box.left+box.width/2,y:box.top+parseFloat(style.paddingTop)+h/2,h};
        });
        const selected=()=>page.evaluate(()=>getSelection().toString());
        await page.mouse.click(x,y+2*h);
        assert.equal(await selected(),'三');
        await page.keyboard.down('Shift');
        await page.mouse.click(x,y);
        await page.keyboard.up('Shift');
        assert.equal(await selected(),'一\n二行\n三');
        await page.keyboard.press('Shift+ArrowRight');
        assert.equal(await selected(),'\n二行\n三');
        await page.mouse.move(x,y+h);
        await page.mouse.down();
        assert.equal(await selected(),'二行\n');
        await page.evaluate(()=>window.dispatchEvent(new Event('blur')));
        await page.mouse.move(x,y);
        await page.mouse.up();
        assert.equal(await selected(),'二行\n');
        await page.mouse.move(x,y+h);
        await page.mouse.down();
        assert.equal(await selected(),'二行\n');
        await page.locator('code').evaluate(code=>code.firstChild.firstChild.data='新しい\n本文');
        const after=await selected();
        await page.mouse.move(x,y);
        await page.mouse.up();
        assert.equal(await selected(),after);
        await page.keyboard.down('Shift');
        await page.mouse.click(x,y+2*h);
        await page.keyboard.up('Shift');
        assert.equal(await selected(),'三');
        await page.evaluate(()=>window.engine.dispose());
    }finally{await page.close();}
});

test('実行計画の全選択は本文内に限り、IME変換と確定でも表示と色付けを変えない',async()=>{
    const page=await newPage();
    try{
        await loadPlanCode(page,'2\n5','<span>日本語</span><span>\nSELECT 1</span>');
        const pane=page.locator('.計画コードスクロール'),code=page.locator('code');
        const cdp=await page.context().newCDPSession(page);
        const original=await code.innerHTML();
        await pane.focus();
        await page.keyboard.press('Control+a');
        const selected=await page.evaluate(()=>getSelection().toString());
        await code.click();
        await page.keyboard.press('Control+a');
        const clicked=await page.evaluate(()=>getSelection().toString());
        await page.keyboard.press('Shift+ArrowRight');
        assert.equal(await page.evaluate(()=>getSelection().toString()),clicked);
        await code.locator('span').first().click({position:{x:1,y:5}});
        await page.keyboard.press('Shift+ArrowRight');
        await page.keyboard.press('Shift+ArrowRight');
        assert.equal(await page.evaluate(()=>getSelection().toString()),'日本');
        await page.keyboard.press('Control+Shift+End');
        assert.equal(await page.evaluate(()=>getSelection().toString()),clicked);
        await page.keyboard.press('Control+a');
        await page.keyboard.insertText('入力');
        await cdp.send('Input.imeSetComposition',{text:'にほん',selectionStart:3,selectionEnd:3});
        const composing=await code.innerHTML();
        await cdp.send('Input.insertText',{text:'日本'});
        assert.deepEqual({selected,clicked,composing,final:await code.innerHTML()},
            {selected:'日本語\nSELECT 1',clicked:'日本語\nSELECT 1',composing:original,final:original});
        await page.evaluate(()=>window.engine.dispose());
    }finally{await page.close();}
});

for (const [language,source,roles,examples] of [
    ["cs","event Action<A,B,C> Changed; void Run(int n){ Changed?.Invoke(); }",["keyword","event","function","type","variable"],{event:"Changed"}],
    ["rel","注文 where @group > 0 project 計 = sum(金額)",["keyword","variable","number","function"],{variable:"@group",function:"sum"}],
    ["sql","CREATE TABLE dbo.注文(Id int); EXEC dbo.[集計] @p; SELECT SUM(t.額) FROM 注文 t",["keyword","variable","relation","member","function"],{function:"[集計]"}]
]) test(language+" の通常欄と比較欄で分類ごとに同じ色を使う", async()=>{
    const page=await editor({language,lines:1});
    const colors=async(page,selector)=>{
        for(const [role,name] of Object.entries(examples))assert.equal(await page.locator(selector+" ."+role).first().textContent(),name);
        return page.evaluate(({selector,roles})=>roles.map(role=>{
            const item=document.querySelector(selector+" ."+role);
            return item && getComputedStyle(item).color;
        }),{selector,roles});
    };
    let expected;
    try {
        await page.locator("#input").fill(source);
        await page.waitForFunction(source=>document.querySelector("#color").textContent.trim()===source,source);
        expected=await colors(page,"#color");
        assert.ok(expected.every(Boolean),JSON.stringify(expected));
        assert.equal(new Set(expected).size,roles.length);
    } finally { await page.close(); }
    await withBuildCopy(async page=>{
        await page.addStyleTag({content:css});
        await page.evaluate(({language,source})=>show("query."+language,2,"",source),{language,source});
        assert.deepEqual(await colors(page,".cm-merge-b .cm-content"),expected);
    });
});

test("比較欄で隣接する補間と深い補間を表示し、その後の編集も受け付ける",()=>withBuildCopy(async page=>{
    const source='$"{x}{y}" + ' + '$"{'.repeat(4000)+'値'+'}"'.repeat(4000)+' + 42';
    await page.evaluate(source=>show("nested.cs",2,source,source),source);
    const draft=page.locator(".cm-merge-b .cm-content");
    // 長い行は表示範囲だけが DOM にある。末尾まで移動して装飾と送信位置を確かめる。
    assert.equal(await draft.locator(".variable").first().textContent(),"x");
    await draft.focus();
    await page.keyboard.press("Control+End");
    await page.waitForFunction(()=>document.querySelector(".cm-merge-b .number")?.textContent==="42");
    await page.keyboard.insertText("0");
    await page.waitForFunction(()=>window.lastEdit);
    assert.equal((await draft.locator(".number").allTextContents()).join(""),"420");
    assert.deepEqual(await page.evaluate(()=>window.lastEdit),[{from:source.length,to:source.length,insert:"0"}]);
}));

test("中央の語だけを編集しても前後の描画を維持し、複数行コメントの境界を引き直す",async()=>{
    const page=await editor({lines:0});
    try {
        const result=await page.evaluate(()=>{
            const field=document.querySelector("#input"), code=document.querySelector("#color code");
            function edit(value){
                field.value=value;
                field.dispatchEvent(new InputEvent("input",{bubbles:true}));
                if(code.textContent!==value+"\n") throw Error("表示と入力が不一致");
            }
            edit("int a;\nint b;\nint c;");
            const [a,,c]=code.querySelectorAll(".variable");
            edit("int a;\nint 新;\nint c;");
            const kept=a.isConnected && c.isConnected;
            edit("int a;\n/*int 新;\nint c;");
            const comment=code.querySelector(".comment")?.textContent;
            edit("int a;\n/*int 新;*/\nint c;");
            const names=Array.from(code.querySelectorAll(".variable"),el=>el.textContent);
            edit("");
            edit("int x;");
            return {kept,comment,names};
        });
        assert.deepEqual(result,{kept:true,comment:"/*int 新;\nint c;",names:["a","c"]});
    }finally{await page.close();}
});

test("本文が同じでも参照強調を付け外しし、次の編集に古い強調を残さない",async()=>{
    const ranges=[{from:4,to:6},{from:9,to:11}];
    const page=await editor({lines:0,symbols:{active:ranges[0],ranges}});
    try {
        const input=page.locator("#input");
        await input.fill("var 合計 = 合計 + 1;");
        await input.evaluate(field=>field.setSelectionRange(5,5));
        const mark=page.locator("#color .参照先のシンボル");
        await mark.waitFor();
        assert.equal(await mark.textContent(),"合計");
        assert.equal(await page.locator("#color .キャレットのシンボル").textContent(),"合計");
        await input.blur();
        await mark.waitFor({state:"detached"});
        assert.equal(await page.locator("#color .コードシンボル").count(),0);
        await input.focus();
        await mark.waitFor();
        await input.fill("var 数 = 2;");
        await input.blur();
        assert.equal(await page.locator("#color .コードシンボル").count(),0);
        assert.equal(await page.locator("#color .variable").textContent(),"数");
    }finally{await page.close();}
});

test("A、B、Aをすべて送信しても古い確認で入力がBに戻らず、確定後は再読込できる",async()=>{
    const page=await editor({lines:0,sync:true});
    try {
        const result=await page.locator("#input").evaluate(async field=>{
            for(const value of ["A","B","A"]){
                field.value=value;
                field.dispatchEvent(new InputEvent("input",{bubbles:true}));
                await window.engine.flush();
            }
            const shown=[];
            for(const [body,version] of [["A",1],["B",2],["A",3],["B",2],["reload",3]]){
                window.engine.update(body,body,version,version);
                shown.push(field.value);
            }
            return {shown,sent:window.sent,versions:window.versions};
        });
        assert.deepEqual(result,{shown:["A","A","A","A","reload"],sent:["A","B","A"],versions:[1,2,3]});
    }finally{await page.close();}
});

test("即時同期する保存候補は同じ内容に戻しても古い描画で上書きしない",async()=>{
    const page=await editor({lines:0});
    try {
        const result=await page.locator("#input").evaluate(field=>{
            for(const text of ["A","B","A"]){
                field.value=text;
                field.dispatchEvent(new InputEvent("input",{bubbles:true}));
            }
            return ["A","B","A"].map(value=>{
                window.engine.update(value,value);
                return [field.value,document.querySelector("#color").textContent];
            });
        });
        assert.deepEqual(result,Array(3).fill(["A","A\n"]));
    }finally{await page.close();}
});

test("通常欄は未確認の間だけ古い本文を遮り、確認後は外部の変更を反映する",async()=>{
    const page=await editor({lines:0,sync:true});
    try {
        const result=await page.locator("#input").evaluate(async field=>{
            for(const text of ["q","q.Or"]){
                field.value=text;
                field.dispatchEvent(new InputEvent("input",{bubbles:true}));
                await window.engine.flush();
            }
            return [["old","q",1],["q.Orders","q.Or",2],["x\r\ny",null,2]].map(([text,ack,id])=>{
                window.engine.update(text,ack,id,id);
                return field.value;
            });
        });
        assert.deepEqual(result,["q.Or","q.Orders","x\ny"]);
    }finally{await page.close();}
});

test("入力欄の初期化前の編集と変換中の入力を初回描画で消さない",async()=>{
    const page=await newPage();
    try {
        await loadEditorPage(page);
        await page.setContent('<main><section class="色付きコード" data-待機中="true"><div><pre id="numbers"></pre></div><pre id="color"><code></code></pre><textarea>int</textarea></section></main>');
        const result=await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const main=document.querySelector('main');
            const receiver={invokeMethodAsync:async(method,text)=>{if(method==='入力を同期Async')sent.push(text);return true;}};
            const sent=[];
            const controller=interaction.初期化(main,receiver);
            const field=main.querySelector('textarea');
            const mount=()=>interaction.コード表示を初期化(field.parentElement,field,main.querySelector('#color'),main.querySelector('#numbers'),receiver);
            field.focus();
            field.value='long';
            field.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText'}));
            const engine=mount();
            engine.update('int',null,1,0);
            const shown=field.value;
            await engine.flush();
            engine.dispose();
            field.parentElement.dataset.待機中='true';
            field.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
            field.value='名前';
            field.dispatchEvent(new InputEvent('input',{bubbles:true,isComposing:true}));
            const ime=mount();
            ime.update('long',null,1,0);
            const accepted=await ime.flush();
            const composing=field.value;
            field.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
            await ime.flush();
            ime.dispose();
            field.parentElement.dataset.待機中='true';
            field.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
            const cancel=mount();
            field.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
            await cancel.flush();
            cancel.dispose();controller.dispose();
            return {shown,composing,accepted,sent};
        });
        assert.deepEqual(result,{shown:'long',composing:'名前',accepted:false,sent:['long','名前']});
    }finally{await page.close();}
});

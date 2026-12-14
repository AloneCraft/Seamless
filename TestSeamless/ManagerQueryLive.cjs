const {spawn}=require('node:child_process');
const {readFile,writeFile}=require('node:fs/promises');
const {join}=require('node:path');
const {chromium}=require(process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY);
const assert=require('node:assert/strict');
const [store,output]=process.argv.slice(2);
assert.match(store,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}[\\/]rel-samples-[0-9a-f]{32}$/i);
assert.match(output,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}$/i);
const stop=join(output,'stop');
const launch=join(output,'launch');
const dll=join(process.cwd(),'Seamless/Database/Server/bin/Debug/net10.0/Server.dll');
const server=spawn('dotnet',[dll,'ide-standalone','--root',store,'--launch-file',launch,'--stop-file',stop],{windowsHide:true,stdio:['ignore','inherit','inherit']});
const closed=new Promise(resolve=>server.once('exit',resolve));
let browser,page;
(async()=>{
    try{
        let url;
        for(let i=0;i<180&&!url;i++){
            if(server.exitCode!==null) throw new Error('The isolated server exited before launch.');
            try{url=await readFile(launch,'utf8');}catch(error){if(error.code!=='ENOENT') throw error;}
            if(!url) await new Promise(resolve=>setTimeout(resolve,250));
        }
        assert.ok(url,'The isolated server published its launch URL.');
        browser=await chromium.launch({executablePath:process.env.SEAMLESS_TEST_CHROME_EXECUTABLE,headless:true,args:['--disable-background-networking']});
        page=await browser.newPage();
        page.setDefaultTimeout(20000);
        await page.goto(url);
        await page.getByText('RELサンプル',{exact:true}).first().click();
        for(const [language,text] of [['C#','from a in q.在庫切れ商品 select a'],['REL','在庫切れ商品'],['SQL','SELECT * FROM 在庫切れ商品']]){
            const tab=page.getByRole('tab',{name:language+'クエリ',exact:true});
            await tab.click();
            await page.getByRole('tab',{name:language+'クエリ',exact:true,selected:true}).waitFor();
            const editor=page.locator('section[data-query-run-scope]:visible textarea');
            await editor.focus();
            await editor.fill(text);
            await page.waitForFunction(value=>document.activeElement?.value===value,text);
            if(language==='C#'){
                await editor.press('End');
                await editor.press('Control+Space');
                await page.getByRole('option',{name:/^a\s/}).first().waitFor();
            }
            if(language==='REL'){
                const prefix='注文 as o |> join 顧客 as c |> where o.';
                await editor.fill(prefix);
                await editor.press('End');
                await editor.press('Control+Space');
                const column=page.getByRole('option',{name:/^顧客ID/}).first();
                await column.waitFor();
                assert.equal(await page.getByRole('option',{name:/^名前/}).count(),0);
                await column.click();
                await page.waitForFunction(value=>document.querySelector('section[data-query-run-scope] textarea:focus')?.value===value,prefix+'顧客ID');
                console.log('REL qualified join column inserted');
                await editor.fill(text);
            }
            if(language==='SQL'){
                for(const [source,included,excluded] of [
                    ['select a.| from 在庫切れ商品 a','商品ID','単価'],
                    ['with c as (select 名前 as 商品名 from 商品) select c.| from c','商品名','名前'],
                    ['select * from 商品 a where exists(select a.| from 注文 b)','単価','注文ID'],
                    ['select * from 商品 a where exists(select a.| from 注文 a)','注文ID','単価']
                ]){
                    const pos=source.indexOf('|');
                    await editor.fill(source.replace('|',''));
                    await editor.evaluate((input,offset)=>input.setSelectionRange(offset,offset),pos);
                    await editor.press('Control+Space');
                    await page.getByRole('option',{name:included,exact:true}).first().waitFor();
                    assert.equal(await page.getByRole('option',{name:excluded,exact:true}).count(),0);
                    await editor.press('Escape');
                    await page.getByRole('listbox').waitFor({state:'hidden'});
                }
                console.log('SQL projections, CTE, correlation and shadowing verified');
                await editor.fill(text);
            }
            await page.evaluate(()=>{
                window.runClicks=0;
                if(!window.tracking){
                    document.addEventListener('click',e=>{if(e.target.closest('[data-query-run]'))window.runClicks++;},true);
                    window.tracking=true;
                }
            });
            if(language==='C#'){
                await editor.evaluate(input=>{
                    const button=input.closest('[data-query-run-scope]').querySelector('[data-query-run]');
                    window.busyProbe=false;
                    const observer=new MutationObserver(()=>{
                        if(!button.disabled)return;
                        observer.disconnect();
                        window.busyProbe=true;
                        input.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',ctrlKey:true,bubbles:true,cancelable:true}));
                    });
                    observer.observe(button,{attributes:true,attributeFilter:['disabled']});
                });
            }
            await editor.press('Control+Enter');
            await editor.dispatchEvent('keydown',{key:'Enter',ctrlKey:true,repeat:true});
            try{await page.waitForFunction(()=>Array.from(document.querySelectorAll('input.セル入力')).some(input=>input.value==='みかん'&&input.getClientRects().length),{},{timeout:8000});}
            catch(error){
                console.log(await page.evaluate(()=>({
                    runClicks:window.runClicks,active:document.activeElement?.outerHTML?.slice(0,240),
                    scope:document.activeElement?.closest('[data-query-run-scope]')?.innerText,
                    buttons:[...document.querySelectorAll('[data-query-run]')].map(el=>({disabled:el.disabled,visible:!!el.getClientRects().length})),
                    values:[...document.querySelectorAll('input.セル入力')].slice(0,12).map(el=>el.value)
                })));
                await page.screenshot({path:join(output,'failure.png')});
                throw error;
            }
            console.log(language+' Ctrl+Enter returned みかん');
            if(language==='C#')assert.equal(await page.evaluate(()=>window.busyProbe),true);
            assert.equal(await page.evaluate(()=>window.runClicks),1);
            const values=await page.locator('section[data-query-run-scope]:visible input.セル入力:visible').evaluateAll(items=>items.map(el=>el.value));
            assert.deepEqual(values.slice(0,3),['2','みかん','0']);
            if(language!=='SQL'){
                const button=page.locator('section[data-query-run-scope]:visible').getByRole('button',{name:'実行計画',exact:true});
                await button.waitFor({state:'visible'});
                await button.click();
                await page.getByText('最適化前C#',{exact:true}).filter({visible:true}).first().waitFor();
                await page.getByText('最適化後',{exact:true}).filter({visible:true}).first().waitFor();
                const before=await page.locator('[data-plan-code-side="original"]:visible [data-plan-code]').first().textContent();
                assert.match(before,/\.Where\(/);
                await writeFile(join(output,language+'-before.txt'),before);
                const after=await page.locator('[data-plan-code-side="selected"]:visible [data-plan-code]').first().textContent();
                assert.ok(after.trim());
                await writeFile(join(output,language+'-after.txt'),after);
                if(language==='C#'){
                    const original=page.locator('[data-plan-code-side="original"]:visible').first();
                    const node=page.locator('button[data-ノード-id^="expanded:"][aria-label^="Where"]:visible').first();
                    await page.locator('.計画コード対:visible').first().screenshot({path:join(output,'comparison.png')});
                    await node.click();
                    const id=await node.getAttribute('data-ノード-id');
                    await original.locator('[data-plan-span-node="'+id+'"]').waitFor();
                    const select=original.getByLabel('コードからノードを選択');
                    const option=select.locator('option').filter({hasText:'Select'}).first();
                    await select.selectOption(await option.getAttribute('value'));
                    await page.locator('button[data-ノード-id^="expanded:"][aria-label^="Select"][aria-pressed="true"]').first().waitFor();
                    console.log('C# plan selectable in both directions');
                }else{
                    const original=page.locator('[data-plan-code-side="original"]:visible').first();
                    const filter=page.locator('button[data-ノード-id^="Original"][aria-label^="Filter"]:visible').first();
                    await filter.click();
                    const filterId=await filter.getAttribute('data-ノード-id');
                    const mapped=original.locator('[data-plan-span-node="'+filterId+'"]');
                    await mapped.waitFor();
                    const source=await mapped.locator('[data-plan-code]').textContent();
                    const start=Number(await mapped.getAttribute('data-plan-span-start'));
                    const length=Number(await mapped.getAttribute('data-plan-span-length'));
                    assert.match(source.slice(start,start+length),/where 在庫数 == 0/);
                    const select=original.getByLabel('コードからノードを選択');
                    const project=select.locator('option').filter({hasText:'Project'}).first();
                    await select.selectOption(await project.getAttribute('value'));
                    await page.locator('button[data-ノード-id^="Original"][aria-label^="Project"][aria-pressed="true"]').first().waitFor();
                    console.log('REL plan selectable in both directions');
                }
                await page.screenshot({path:join(output,language+'-plan.png')});
                console.log(language+' before/after panels returned actual code');
            }
        }
        const expand=page.getByRole('button',{name:/RELサンプル.*表示を切り替え/}).first();
        if(await expand.getAttribute('aria-expanded')==='false')await expand.click();
        const open=async (group,pattern)=>{
            const header=page.locator('[data-対象-id="group:'+group+':"]:visible .枝の開閉').first();
            if(await header.getAttribute('aria-expanded')==='false') await header.click();
            const entries=page.locator('[data-対象-id^="query:"]:visible .対象名');
            await entries.first().waitFor();
            console.log('tree',group,(await entries.allTextContents()).join(','));
            const entry=entries.filter({hasText:pattern}).first();
            const old=await page.locator('section.問い合わせ結果[data-query-run-scope]:visible').last().elementHandles();
            await entry.click();
            if(old.length)await old[0].waitForElementState('hidden');
            await page.getByRole('tab',{name:'データ',exact:true}).last().click();
            const region=page.locator('section.問い合わせ結果[data-query-run-scope]:visible').last();
            await region.waitFor();
            await region.evaluate(el=>{
                window.clicks=0;
                el.addEventListener('click',e=>{if(e.target.closest('[data-query-run]'))window.clicks++;});
            });
            return region;
        };
        for (const [kind,group,pattern] of [['view','RelationQuery',/^在庫切れ商品$/],['function','RelationQuery',/^顧客の注文$/],['registered','Function',/選択と射影|在庫切れ商品のクエリ/]]){
            console.log('opening',kind);
            const region=await open(group,pattern);
            const button=region.locator('[data-query-run]');
            await region.locator('[data-query-run]:enabled').waitFor();
            assert.equal(await button.getAttribute('aria-keyshortcuts'),'Control+Enter');
            const focus=kind==='function'?region.locator('.引数入力 input:visible').first():region;
            if(kind==='function')await focus.fill('1');
            await focus.focus();
            await focus.dispatchEvent('compositionstart');
            await focus.press('Control+Enter');
            await focus.dispatchEvent('compositionend');
            await focus.dispatchEvent('keydown',{key:'Enter',ctrlKey:true,repeat:true});
            assert.equal(await page.evaluate(()=>window.clicks),0);
            await focus.press('Control+Enter');
            await page.waitForFunction(()=>window.clicks===1);
            await region.locator('[data-query-run]:enabled').waitFor();
            const cells=region.locator('input.セル入力:visible');
            await cells.first().waitFor();
            const values=await cells.evaluateAll(items=>items.map(el=>el.value));
            console.log(kind,'Ctrl+Enter',values);
            if(kind!=='function')assert.deepEqual(values.slice(0,3),['2','みかん','0']);
            else {
                assert.deepEqual(values,['10','1','11','1']);
                await focus.fill('2');
                await button.click();
                await region.locator('[data-query-run]:enabled').waitFor();
                await page.waitForFunction(()=>Array.from(document.querySelectorAll('section.問い合わせ結果 input.セル入力')).some(cell=>cell.getClientRects().length&&cell.value==='12'));
                assert.equal(await page.evaluate(()=>window.clicks),2);
                console.log('Function button used the second argument');
                assert.deepEqual(await cells.evaluateAll(items=>items.map(el=>el.value)),['12','2']);
            }
            assert.equal(await page.evaluate(()=>window.clicks),kind==='function'?2:1);
            await page.screenshot({path:join(output,kind+'.png')});
        }
        const gridDb=page.getByRole('button',{name:/編集試験.*表示を切り替え/}).first();
        if(await gridDb.getAttribute('aria-expanded')==='false')await gridDb.click();
        const tree=page.locator('[data-db-tree="db:grid-test"]');
        const tables=tree.locator('[data-対象-id="group:Table:"] .枝の開閉').first();
        if(await tables.getAttribute('aria-expanded')==='false')await tables.click();
        await tree.locator('[data-対象-id^="table:"] .対象名').filter({hasText:/^入力行$/}).first().click();
        await page.locator('[data-文書対象="入力行"]:visible').getByRole('tab',{name:'データ',exact:true}).first().click();
        const table=page.locator('.結果グリッド領域:visible').first();
        await table.locator('[data-grid-add]:enabled').waitFor();
        const input=table.locator('input.セル入力:visible').first();
        const newRows=table.locator('[data-grid-new]');
        assert.equal(await newRows.count(),0);
        await input.press('Control+Enter');
        await newRows.first().waitFor();
        assert.equal(await newRows.count(),1);
        await page.screenshot({path:join(output,'grid.png')});
        console.log('Grid Ctrl+Enter added one unsaved row');
        console.log('Manager accepted');
    }catch(error){
        if(page){
            console.log((await page.locator('body').innerText()).slice(0,1400));
            await page.screenshot({path:join(output,'failure.png')});
        }
        throw error;
    }finally{
        await browser?.close();
        await writeFile(stop,'stop');
        let timer;
        await Promise.race([closed,new Promise(resolve=>{timer=setTimeout(resolve,10000);})]);
        clearTimeout(timer);
        if(server.exitCode===null) server.kill();
    }
})().catch(error=>{console.error(error);process.exitCode=1;});

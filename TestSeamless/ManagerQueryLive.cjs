const {spawn}=require('node:child_process');
const {readFile,writeFile}=require('node:fs/promises');
const {join}=require('node:path');
const {createHash}=require('node:crypto');
const {chromium}=require(process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY);
const assert=require('node:assert/strict');
const [store,output]=process.argv.slice(2);
assert.match(store,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}[\\/]rel-samples-[0-9a-f]{32}$/i);
assert.match(output,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}$/i);
// 外部DBの取り込みはサーバー型のローカル所有者だけが利用できる。
const importHistory=process.argv[4]==='import-history';
const publishedOpen=process.argv[4]==='published-open';
const draftOpen=process.argv[4]==='draft-open'||publishedOpen;
const historyOnly=process.argv[4]==='heat-history';
const restoredGrid=process.argv[4]==='restored-grid';
const prefix=historyOnly?'history-':restoredGrid?'restored-':process.argv[4]==='online-backup'?'backup-':'';
const stop=join(output,prefix+'stop');
const launch=join(output,prefix+'launch');
const dll=process.env.SEAMLESS_TEST_MANAGER_DLL??join(process.cwd(),'Seamless/Database/Server/bin/Debug/net10.0/Server.dll');
const server=spawn('dotnet',[dll,importHistory?'ide-server':'ide-standalone','--root',store,'--launch-file',launch,'--stop-file',stop],{windowsHide:true,stdio:['ignore','inherit','inherit']});
const closed=new Promise(resolve=>server.once('exit',resolve));
let browser,page,second;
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
        const context=await browser.newContext();
        page=await context.newPage();
        page.setDefaultTimeout(20000);
        // ビルド出力に旧版が残っていても機能試験だけでは気づけない。実際に読んだモジュールと作業版を照合する。
        const modules=new Map(['interaction.js','editor-input.js','code-completion.js','source-merge.js'].map(name=>[name,null]));
        if(!process.argv[4]||process.argv[4]==='plan-focus')for(const name of ['execution-plan.js','plan-code-link.js','csharp-highlight.js'])modules.set(name,null);
        const sidebarModules=['sidebar-layout.js','browser-state.js','interaction.js','object-order.js'];
        if(process.argv[4]==='sidebar-order')for(const name of sidebarModules)modules.set(name,null);
        const cacheModules=['physical-core-links.js','execution-plan.js'];
        if(process.argv[4]==='cache-view')for(const name of cacheModules)modules.set(name,null);
        if(process.argv[4]==='relation-view')modules.set('relationship-graph.js',null);
        const digest=data=>createHash('sha256').update(data).digest('hex');
        page.on('response',response=>{
            const name=new URL(response.url()).pathname.split('/').at(-1);
            if(!response.ok()&&response.status()>=400)console.error('Manager response',response.status(),new URL(response.url()).pathname);
            if(modules.has(name)&&response.ok())modules.set(name,response);
        });
        page.on('pageerror',error=>console.error('Manager script error',error.message));
        page.on('requestfailed',request=>console.error('Request failed',new URL(request.url()).pathname,request.failure()?.errorText));
        page.on('console',message=>{
            if(message.type()==='error')console.error('Manager console',message.location().url.split(/[?#]/)[0],message.text().replace(/https?:\/\/\S+/g,'[url]'));
        });
        await page.goto(url);
        if(!restoredGrid&&!importHistory)await page.getByText('RELサンプル',{exact:true}).first().click();
        const icon=page.locator('head link[rel="icon"]');
        await icon.waitFor({state:'attached'});
        assert.ok(await icon.evaluate(async element=>{
            const image=new Image();
            image.src=element.href;
            await image.decode();
            return image.naturalWidth>0&&image.naturalHeight>0;
        }));
        if(draftOpen){
            await verifyDraftConflict(context);
            return;
        }
        const verifyModules=async entries=>{
            for(const [name,response] of entries){
                assert.ok(response,name+' が読み込まれていません');
                const source=await readFile(join(process.cwd(),'Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components',name));
                assert.equal(digest(await response.body()),digest(source),name+' が作業版と異なります');
            }
        };
        const openGridTree=async(name='入力行',owner=page)=>{
            await owner.locator('[data-interactive-ready="true"] [data-browser-state="true"]').waitFor({state:'attached'});
            const gridDb=owner.getByRole('button',{name:/編集試験.*表示を切り替え/}).first();
            if(await gridDb.getAttribute('aria-expanded')==='false')await gridDb.click();
            const tree=owner.locator('[data-db-tree="db:grid-test"]');
            const tables=tree.locator('[data-対象-id="group:Table:"] .枝の開閉').first();
            if(await tables.getAttribute('aria-expanded')==='false')await tables.click();
            const tableName=tree.locator('[data-対象-id^="table:"] .対象名').filter({hasText:new RegExp('^'+name+'$')}).first();
            return {tree,tableName};
        };
        if(process.argv[4]==='doc-tree'){
            const {verifyTableRestoration}=await import('./ManagerDocumentRestoreDom.mjs');
            await verifyTableRestoration(page,'db:grid-test','入力行','取消確認');
            const {verifyTableDocument}=await import('./ManagerObjectDocumentsDom.mjs');
            await verifyTableDocument(page,'db:grid-test','取消確認','Table','入力行');
            const {verifyManagerTreeExpansion}=await import('./ManagerTreeDom.mjs');
            await verifyManagerTreeExpansion(page,{artifactDirectory:join(output,'tree-restore'),databaseId:'db:grid-test',tableId:'入力行'});
            return;
        }
        // 初回描画ではボタンが有効でも、貼り付け処理を登録するまで表全体が inert。
        const waitForGridInput=table=>table.locator('table[role=grid]:not([inert]) [data-grid-add]:enabled').waitFor();
        const pasteRows=(table,text)=>table.locator('[data-grid-placeholder] .セル入力').first().evaluate((el,value)=>{
            const clipboardData=new DataTransfer();
            clipboardData.setData('text/plain',value);
            return !el.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData}));
        },text);
        const openDataGrid=async(name='入力行',owner=page)=>{
            const {tableName}=await openGridTree(name,owner);
            await tableName.click();
            await owner.locator('[data-文書対象="'+name+'"]:visible').getByRole('tab',{name:'データ',exact:true}).first().click();
            const table=owner.locator('.結果グリッド領域:visible').first();
            await waitForGridInput(table);
            return {table,paste:text=>pasteRows(table,text)};
        };
        const backup=page.locator('section[aria-label="DB バックアップ"]');
        const openBackup=async()=>{
            await page.locator('[data-対象-id="db:grid-test"] .対象名').first().click();
            await page.locator('[data-対象-id="db:grid-test"][data-選択中="true"]').waitFor();
            const toggle=backup.getByRole('button',{name:'バックアップ',exact:true});
            if(await toggle.getAttribute('aria-expanded')==='false')await toggle.click();
            await backup.locator('[data-manager-clock-action="backup:grid-test"]').waitFor();
        };
        if(restoredGrid||process.argv[4]==='backup-source'){
            const summary=join(output,'backup-grid.json');
            if(!restoredGrid){
                const id=process.argv[5];
                assert.match(id,/^[a-f0-9]{32}$/);
                await openBackup();
                const path=await backup.getByRole('textbox',{name:'バックアップの保存先'}).inputValue();
                assert.equal(require('node:path').basename(path),id);
                await backup.getByRole('button',{name:'復旧用の確認ファイルを取得'}).click();
                const [download]=await Promise.all([page.waitForEvent('download'),backup.getByRole('link',{name:'復旧用の確認ファイルを保存'}).click()]);
                await download.saveAs(join(output,'recovery.der'));
            }
            const tables={};
            for(const name of ['入力行','取消確認']){
                const {table}=await openDataGrid(name);
                const columns=await table.locator('th .列見出し > span:first-child').allTextContents();
                assert.equal(columns.length,name==='入力行'?1:2);
                const rows=await table.locator('tbody tr:not([data-grid-placeholder])').evaluateAll(items=>
                    items.map(row=>[...row.querySelectorAll('.セル入力')].map(cell=>
                        cell.hasAttribute('data-grid-null')?null:cell.dataset.gridCr??cell.value)).sort((a,b)=>Number(a[0])-Number(b[0])));
                assert.ok(rows.every(row=>row.length===columns.length));
                tables[name]={columns,count:rows.length,digest:digest(JSON.stringify(rows))};
            }
            if(restoredGrid){
                assert.deepEqual(tables,JSON.parse(await readFile(summary,'utf8')));
                console.log('Restored grid matched the original tables and displayed rows');
            }else{
                await writeFile(summary,JSON.stringify(tables),{flag:'wx'});
                console.log('Captured backup verification key and original grid');
            }
            return;
        }
        if(process.argv[4]==='online-backup'){
            const {resolve,basename}=require('node:path');
            await openBackup();
            await backup.locator('[data-manager-clock-action="backup:grid-test"]').click();
            await backup.getByRole('status').filter({hasText:'バックアップ完了'}).waitFor();
            const location=backup.getByRole('textbox',{name:'バックアップの保存先'});
            const folder=await location.inputValue();
            const id=basename(folder);
            assert.match(id,/^[a-f0-9]{32}$/);
            assert.equal(resolve(folder),resolve(store,'backups','grid-test',id));
            const manifest=JSON.parse(await readFile(join(folder,'manifest.json'),'utf8'));
            assert.equal(manifest.databaseId,'grid-test');
            assert.equal(manifest.database,'編集試験');
            assert.equal(manifest.id.replaceAll('-',''),id);
            assert.ok((await readFile(join(folder,'manifest.sig'))).length>0);
            await page.reload();
            await openBackup();
            assert.equal(await location.inputValue(),folder);
            console.log('Online backup matched the selected database and survived reload');
            return;
        }
        if(process.argv[4]==='export-file'){
            await page.getByRole('button',{name:'エクスポート',exact:true}).click();
            const panel=page.locator('section.DBエクスポート');
            const mode=panel.getByRole('combobox').first();
            await mode.selectOption({label:'ファイルにエクスポート'});
            const contents=panel.getByRole('combobox').last();
            const inspect=panel.getByRole('button',{name:'エクスポート内容を確認'});
            const execute=panel.getByRole('button',{name:'エクスポートを実行'});
            // REL の対象外一覧が画面より長くても、確認欄と実行ボタンまで操作できる。
            await inspect.click();
            await panel.getByRole('checkbox',{name:/対象外の項目/}).check();
            await execute.click({trial:true});
            await page.getByRole('dialog').getByRole('button',{name:'閉じる',exact:true}).click();
            await panel.waitFor({state:'detached'});
            const {table}=await openDataGrid();
            await table.locator('[data-grid-placeholder] .セル入力').first().fill('372519');
            await table.locator('[data-grid-save]').click();
            await table.locator('[data-grid-save]').waitFor({state:'detached'});
            await page.locator('[data-対象-id="db:grid-test"] .対象名').first().click();
            await page.getByRole('button',{name:'エクスポート',exact:true}).click();
            await page.getByRole('dialog',{name:/エクスポート.*編集試験/}).waitFor();
            await mode.selectOption({label:'ファイルにエクスポート'});
            await inspect.click();
            await execute.waitFor();
            await contents.selectOption({label:'スキーマ＋データ'});
            await execute.waitFor({state:'detached'});
            await inspect.click();
            await execute.waitFor();
            const confirm=panel.getByRole('checkbox',{name:/対象外の項目/});
            if(await confirm.count())await confirm.check();
            assert.equal(await mode.inputValue(),'ファイル');
            await execute.click();
            const link=panel.getByRole('link',{name:'復元用 SQL をダウンロード'});
            const [download]=await Promise.all([page.waitForEvent('download'),link.click()]);
            assert.equal(download.suggestedFilename(),'編集試験.sql');
            const sql=await readFile(await download.path(),'utf8');
            assert.ok(/CREATE TABLE /i.test(sql));
            assert.ok(/INSERT INTO /i.test(sql)&&sql.includes("372519"));
            await link.waitFor({state:'detached'});
            await panel.getByText(/再取得するには/).waitFor();
            console.log('Exported SQL schema and rows with single-use download');
            return;
        }
        const updateViaSql=async(table,text)=>{
            const names=await table.locator('th .列見出し > span:first-child').allTextContents();
            assert.equal(names.length,2);
            for(const name of names)assert.match(name,/^[\p{L}0-9_]+$/u);
            await page.locator('[data-対象-id="db:grid-test"] .対象名').first().click();
            await page.getByRole('tab',{name:'SQLクエリ',exact:true}).click();
            const scope=page.locator('.SQLクエリ:visible');
            const editor=scope.locator('.コード操作枠 textarea');
            const sql='UPDATE [取消確認] SET ['+names[1]+"] = '"+text+"' WHERE ["+names[0]+']=3';
            await editor.fill(sql);
            await editor.press('Control+Enter');
            const status=scope.locator('.SQL実行結果 p,[role=alert]').first();
            await status.waitFor();
            assert.match(await status.innerText(),/更新件数 1 件/);
        };
        if(process.argv[4]==='sql-switch'){
            const sqlTab=page.getByRole('tab',{name:'SQLクエリ',exact:true});
            const editor=page.locator('.SQLクエリ:visible .コード操作枠 textarea');
            const root=page.locator('.SQLクエリ:visible');
            await sqlTab.click();
            const first="SELECT 11 AS [番号]\n-- 日本語の入力";
            const secondText="SELECT 22 AS [番号]\n-- もう一つの入力";
            await editor.fill(first);
            await editor.evaluate(input=>input.setSelectionRange(7,9,'backward'));
            await page.keyboard.insertText('x'.repeat(65536));
            assert.equal((await editor.inputValue()).length,first.length);
            await root.locator('[data-code-input-limit]:visible').waitFor();
            await editor.press('End');
            await page.keyboard.insertText(' ');
            await root.locator('[data-code-input-limit]:visible').waitFor({state:'detached'});
            await editor.fill(first);
            const blocked=await editor.evaluate(input=>{
                input.setSelectionRange(7,9,'backward');
                const data=new DataTransfer();
                data.setData('text/plain','x'.repeat(input.maxLength));
                return !input.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data}));
            });
            assert.ok(blocked);
            assert.equal(await editor.inputValue(),first);
            await root.locator('[data-code-input-limit]:visible').waitFor();
            const gridDb=page.locator('[data-対象-id="db:grid-test"] .対象名').first();
            await gridDb.click();
            await page.getByRole('tab',{name:'C#定義',exact:true,selected:true}).waitFor();
            await sqlTab.click();
            await page.locator('.SQLクエリ[data-query-context^="db:grid-test:"]:visible').waitFor();
            assert.equal(await root.locator('[data-code-input-limit]:visible').count(),0);
            assert.equal(await editor.inputValue(),'');
            await editor.fill(secondText);
            await page.getByText('RELサンプル',{exact:true}).first().click();
            await page.locator('.SQLクエリ:visible:not([data-query-context^="db:grid-test:"])').waitFor();
            assert.equal(await editor.inputValue(),first);
            await gridDb.click();
            await page.locator('.SQLクエリ[data-query-context^="db:grid-test:"]:visible').waitFor();
            assert.equal(await editor.inputValue(),secondText);
            // 途中の入力はフォーカス移動で送信し、元の本文に戻した直後に実行する。
            await editor.fill("SELECT 33 AS [番号]");
            await editor.blur();
            await editor.fill(secondText);
            await editor.press('Control+Enter');
            await root.locator('.SQL実行結果,[role=alert]').first().waitFor();
            const statement=root.locator('.SQL実行結果').first();
            assert.match(await statement.innerText(),/1 行を表示/);
            const row=await statement.evaluate(section=>Array.from(section.querySelectorAll('tbody td')).map(cell=>[cell.textContent.trim(),...Array.from(cell.querySelectorAll('input,textarea'),e=>e.value)]));
            assert(row.flat().includes('22'));
            assert.equal(await editor.inputValue(),secondText);
            await page.getByText('RELサンプル',{exact:true}).first().click();
            await page.locator('.SQLクエリ:visible:not([data-query-context^="db:grid-test:"])').waitFor();
            assert.equal(await editor.inputValue(),first);
            assert.equal(await root.locator('.SQL実行結果,[role=alert]').count(),0);
            await verifyModules(modules);
            console.log("SQL switch verified");
            return;
        }
        if(process.argv[4]==='grid-sql-refresh'){
            const {table}=await openDataGrid('取消確認');
            const rows=table.locator('tbody tr:not([data-grid-placeholder])');
            const index=await rows.evaluateAll(items=>items.findIndex(el=>el.querySelector('.セル入力').value==='3'));
            assert.ok(index>=0);
            const input=rows.nth(index).locator('.セル入力').nth(1);
            assert.equal(await input.inputValue(),'');
            const update=async text=>{
                await input.fill('編集を保持');
                await table.locator('[data-grid-save]:enabled').waitFor();
                await updateViaSql(table,text);
                await (await openGridTree('取消確認')).tableName.click();
                await page.locator('[data-文書対象="取消確認"]:visible').getByRole('tab',{name:'データ',exact:true}).first().click();
                await table.waitFor();
                assert.equal(await input.inputValue(),'編集を保持');
                assert.doesNotMatch(await table.innerText(),/公開版が更新されました/);
            };
            await update('');
            await table.locator('[data-grid-save]:enabled').waitFor();
            await table.getByRole('button',{name:/元に戻す/}).click();
            await table.locator('[data-grid-save]').waitFor({state:'detached'});
            assert.equal(await input.inputValue(),'');
            await update('SQL');
            await rows.nth(index).getByRole('button',{name:'DBの値',exact:true}).waitFor();
            assert.ok(await table.locator('[data-grid-save]').isDisabled());
            await rows.nth(index).getByRole('button',{name:'DBの値',exact:true}).click();
            await table.locator('[data-grid-save]').waitFor({state:'detached'});
            assert.equal(await input.inputValue(),'SQL');
            await input.fill('');
            await table.locator('[data-grid-save]').click();
            await table.locator('[data-grid-save]').waitFor({state:'detached'});
            assert.equal(await input.inputValue(),'');
            console.log('SQL refresh retained pending edit, resolved cell conflict and restored row');
            return;
        }
        if(process.argv[4]==='grid-batch'||process.argv[4]==='grid-batch-limit'){
            const {tree}=await openGridTree();
            const openBatch=async()=>{
                await tree.locator('[data-対象-id="group:Table:"] .分類名').first().click();
                await page.locator('.コード文書:visible').getByRole('tab',{name:'データ',exact:true}).click();
            };
            await openBatch();
            const select=page.locator('.一括表示選択 select');
            const open=async name=>{
                await select.selectOption(name);
                const table=page.locator('.結果グリッド領域:visible').filter({has:page.getByRole('heading',{name,exact:true})});
                await waitForGridInput(table);
                return table;
            };
            const batch=page.locator('[data-grid-batch-save]');
            if(process.argv[4]==='grid-batch-limit'){
                const first=await open('入力行');
                assert.ok(await pasteRows(first,Array.from({length:999},(_,i)=>String(2001+i)).join('\r\n')));
                await first.locator('[data-grid-new]').nth(998).waitFor();
                const next=await open('取消確認');
                assert.ok(await pasteRows(next,'2001\t先頭\r\n2002\t末尾'));
                await batch.filter({hasText:/\(1001\)/}).click();
                await page.locator('[data-エラー="true"] [data-操作結果]').filter({hasText:/1001.*1000/}).waitFor({state:'attached'});
                assert.equal(await next.locator('[data-grid-new] .セル入力').last().inputValue(),'末尾');
                assert.equal(await (await open('入力行')).locator('[data-grid-new]').count(),999);
                console.log('grid combined limit retained both tables OK');
                return;
            }
            const save=async()=>{
                await batch.filter({hasText:/\(2\)/}).click();
                await batch.waitFor({state:'detached'});
                await page.locator('[data-操作結果]').filter({hasText:'2 行の変更を保存しました'}).waitFor({state:'attached'});
            };
            const tables=['入力行','取消確認'];
            const index=table=>table.locator('tbody tr:not([data-grid-placeholder])').evaluateAll(rows=>
                rows.findIndex(row=>row.querySelector('.セル入力')?.value==='147'));
            const stageRows=async()=>{
                for(const name of tables){
                    const table=await open(name);
                    assert.equal(await index(table),-1);
                    await table.locator('[data-grid-placeholder] .セル入力').first().fill(name==='取消確認'?'3':'147');
                    const cells=table.locator('[data-grid-new] .セル入力');
                    await cells.first().waitFor();
                    if(name==='取消確認')await cells.nth(1).fill('一括保存の検証');
                }
            };
            await stageRows();
            await page.locator('.テーブル一括:visible').getByRole('button',{name:/元に戻す \(2\)/}).click();
            await batch.waitFor({state:'detached'});
            for(const name of tables)assert.equal(await (await open(name)).locator('[data-grid-new]').count(),0);
            console.log('batch undo cleared both tables');
            await stageRows();
            await updateViaSql(await open('取消確認'),'');
            await openBatch();
            for(const name of tables){
                const table=await open(name);
                assert.doesNotMatch(await table.innerText(),/公開版が更新されました/);
                assert.equal(await table.locator('[data-grid-new] .セル入力').first().inputValue(),name==='取消確認'?'3':'147');
            }
            await batch.filter({hasText:/\(2\)/}).click();
            await page.locator('[data-エラー="true"] [data-操作結果]').filter({hasText:/重複/}).waitFor({state:'attached'});
            second=await context.newPage();
            second.setDefaultTimeout(20000);
            await second.addInitScript(()=>{
                const observer=new MutationObserver(()=>{
                    const toggle=document.querySelector('[data-interactive-ready="true"] [data-対象-id="db:grid-test"] button.枝の開閉');
                    if(!toggle)return;
                    window.firstGridExpansion=toggle.getAttribute('aria-expanded');
                    observer.disconnect();
                });
                observer.observe(document,{subtree:true,childList:true,attributes:true,attributeFilter:['data-interactive-ready','aria-expanded']});
            });
            await second.goto(page.url());
            await second.locator('[data-interactive-ready="true"] [data-対象-id="db:grid-test"]').waitFor();
            assert.equal(await second.evaluate(()=>window.firstGridExpansion),'true','最初の操作受付から保存済みのDBを開いて表示する');
            const other=await openDataGrid('入力行',second);
            assert.equal(await index(other.table),-1);
            await second.close();
            const first=await open('入力行');
            assert.equal(await first.locator('[data-grid-new] .セル入力').first().inputValue(),'147');
            const pending=(await open('取消確認')).locator('[data-grid-new] .セル入力');
            assert.equal(await pending.first().inputValue(),'3');
            assert.equal(await pending.nth(1).inputValue(),'一括保存の検証');
            await pending.first().fill('147');
            await save();
            for(const name of tables){
                const table=await open(name);
                const position=await index(table);
                assert.ok(position>=0,name);
                const row=table.locator('tbody tr').nth(position);
                if(name==='取消確認')assert.equal(await row.locator('.セル入力').nth(1).inputValue(),'一括保存の検証');
                await row.getByRole('button',{name:'削除',exact:true}).click();
                await row.getByRole('button',{name:'削除を取り消す'}).waitFor();
            }
            await save();
            for(const name of tables)assert.equal(await index(await open(name)),-1);
            console.log('grid batch duplicate rollback, correction, insert and delete OK');
            return;
        }
        if(process.argv[4]==='grid-delete-conflict'){
            const {table}=await openDataGrid('取消確認');
            second=await context.newPage();
            second.setDefaultTimeout(20000);
            await second.goto(page.url());
            const {table:other}=await openDataGrid('取消確認',second);
            const rows=new Map();
            for(const grid of [table,other]){
                const data=grid.locator('tbody tr:not([data-grid-placeholder])');
                const index=await data.evaluateAll(items=>items.findIndex(el=>el.querySelector('.セル入力').value==='3'));
                assert.ok(index>=0);
                rows.set(grid,data.nth(index));
            }
            const row=grid=>rows.get(grid);
            const value=grid=>row(grid).locator('.セル入力').nth(1);
            const save=async(grid,text)=>{
                await value(grid).fill(text);
                await grid.locator('[data-grid-save]').click();
                await grid.locator('[data-grid-save]').waitFor({state:'detached'});
                assert.equal(await value(grid).inputValue(),text);
            };
            for(const grid of [table,other]){
                assert.equal(await row(grid).locator('.セル入力').first().inputValue(),'3');
                assert.equal(await value(grid).inputValue(),'');
                assert.equal(await value(grid).getAttribute('data-grid-null'),null);
            }
            const conflict=async text=>{
                await value(table).fill('自分の編集');
                await row(table).getByRole('button',{name:'削除',exact:true}).click();
                await row(table).getByRole('button',{name:'削除を取り消す'}).waitFor();
                await save(other,text);
                await table.getByRole('button',{name:'再読込',exact:true}).click();
            };
            try{
                await conflict('別画面の編集');
                await row(table).getByRole('button',{name:'この行を削除する'}).click();
                await table.locator('[data-grid-save]:enabled').waitFor();
                await row(table).getByRole('button',{name:'削除を取り消す'}).click();
                assert.equal(await value(table).inputValue(),'自分の編集');
                assert.ok(await table.locator('[data-grid-save]').isDisabled());
                await row(table).getByRole('button',{name:'DBの値',exact:true}).click();
                await table.locator('[data-grid-save]').waitFor({state:'detached'});
                assert.equal(await value(table).inputValue(),'別画面の編集');
                await conflict('再編集');
                await row(table).getByRole('button',{name:'DBの状態を採用'}).click();
                await table.locator('[data-grid-save]').waitFor({state:'detached'});
                assert.equal(await value(table).inputValue(),'再編集');
                assert.ok(await value(table).isEditable());
            }finally{
                if(await value(other).inputValue()!=='')await save(other,'');
            }
            console.log('grid delete undo conflict OK');
            return;
        }
        if(['grid-restore','grid-reopen','grid-copy-save','grid-copy-reopen'].includes(process.argv[4])){
            const saveCopies=process.argv[4]==='grid-copy-save';
            const {table,paste}=await openDataGrid('取消確認');
            const rows=table.locator('[data-grid-new]');
            const save=table.locator('[data-grid-save]');
            if(saveCopies){
                assert.ok(await paste('1\tx\r\n'.repeat(1000)+'2\t'+'x'.repeat(17*1024*1024)));
                const warning=table.locator('.状態通知[data-エラー=true]');
                await warning.waitFor();
                assert.match(await warning.innerText(),/1000.*1000/);
                assert.ok(await paste('1\t'+'表'.repeat(6*1024*1024)));
                await warning.filter({hasText:'通信上限'}).waitFor();
                assert.equal(await rows.count(),0);
            }
            if(process.argv[4]==='grid-restore'||saveCopies){
                assert.ok(await paste('1\t初期値\r\n2\t"前\r\n後"\r\n3\t""'));
                await rows.nth(2).waitFor();
                await rows.first().locator('button[data-grid-accessory]').click();
                await rows.first().locator('[data-grid-null]').waitFor();
                await save.click();
                await rows.first().waitFor({state:'detached'});
            }
            const cells=table.locator('tbody tr:not([data-grid-placeholder]) .セル入力');
            const originals=[['1',null],['2','前\r\n後'],['3','']];
            const mixed='単独\r改行\n引用"符\t末尾\r\n';
            const saved=[...originals,...originals.map(([id,text])=>[String(Number(id)+3),text]),['7',mixed]];
            const values=()=>cells.evaluateAll(items=>items.map(el=>el.hasAttribute('data-grid-null')?null:el.dataset.gridCr??el.value));
            const verify=async(expected=originals)=>{
                await cells.nth(expected.length*2-1).waitFor();
                const data=await values();
                assert.equal(data.length,expected.length*2);
                const byId=new Map();
                for(let i=0;i<data.length;i+=2)byId.set(data[i],data[i+1]);
                assert.deepEqual(byId,new Map(expected));
            };
            if(process.argv[4]==='grid-copy-reopen'){
                await verify(saved);
                assert.equal(await rows.count(),0);
                console.log('grid persisted copies after restart OK');
                return;
            }
            await verify();
            const headers=table.locator('[data-grid-row-select]');
            const pressed=table.locator('[data-grid-row-select][aria-pressed=true]');
            await headers.first().click();
            await headers.first().hover();
            await page.mouse.down();
            await headers.nth(2).hover();
            await page.mouse.up();
            assert.equal(await pressed.count(),3);
            await headers.nth(1).click({modifiers:['Control']});
            assert.deepEqual(await pressed.allTextContents(),['1','3']);
            await cells.first().press('Tab');
            assert.ok(await cells.nth(1).evaluate(el=>el===document.activeElement));
            await page.keyboard.press('ArrowDown');
            assert.ok(await cells.nth(3).evaluate(el=>el===document.activeElement));
            await page.keyboard.press('Control+Enter');
            await rows.locator('.セル入力:focus').waitFor();
            await page.keyboard.press('Alt+Delete');
            await rows.first().waitFor({state:'detached'});
            await table.locator('[data-grid-placeholder] .セル入力:focus').waitFor();
            await verify();
            for(const index of [1,3,5]){
                const field=cells.nth(index);
                await field.focus();
                await field.fill('変更');
                await save.waitFor();
                await field.press('Escape');
                await save.waitFor({state:'detached'});
                await verify();
            }
            await headers.first().click();
            await headers.nth(2).click({modifiers:['Shift']});
            assert.equal(await pressed.count(),3);
            await headers.first().evaluate(el=>{
                const clipboardData=new DataTransfer();
                el.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
                // テキスト転送で改行が LF にそろっても Manager 同士では保存値を保つ。
                clipboardData.setData('text/plain',clipboardData.getData('text/plain').replace(/\r\n?/g,'\n'));
                el.closest('table').querySelector('[data-grid-placeholder] .セル入力')
                    .dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData}));
            });
            await rows.nth(2).waitFor();
            const copied=await values();
            assert.deepEqual(copied.slice(6),copied.slice(0,6));
            if(saveCopies){
                for(let i=0;i<originals.length;i++){
                    await rows.nth(i).locator('.セル入力').first().fill(String(Number(copied[2*i])+3));
                }
                assert.ok(await paste('7\t"'+mixed.replaceAll('"','""')+'"'));
                await rows.nth(3).waitFor();
                await save.click();
                await rows.first().waitFor({state:'detached'});
                await verify(saved);
                console.log('grid pasted copies saved OK');
            }
            await verifyModules([['interaction.js',modules.get('interaction.js')]]);
            console.log('grid stored NULL CRLF empty restore OK');
            return;
        }
        if(process.argv[4]==='audit-tabs'){
            const system=page.getByRole('button',{name:'システム',exact:true});
            await system.waitFor();
            if(await system.getAttribute('aria-expanded')==='false')await system.click();
            await page.locator('.システム操作 [data-対象-id="audit"]').click();
            const audit=page.locator('.監査画面:visible');
            const select=async name=>audit.getByRole('tab',{name,exact:true}).click();
            const worker=audit.getByText(/転記ワーカー/);
            await audit.getByText(/操作イベント ·/).waitFor();
            await select('転記状態');
            await worker.waitFor();
            assert.match(await worker.innerText(),/稼働中|停止中/);
            await select('参照集計');
            await audit.locator('.監査状態枠').waitFor();
            assert.equal(await worker.count(),0);
            await select('イベント');
            await audit.getByText(/操作イベント ·/).waitFor();
            assert.equal(await audit.locator('.監査状態枠').count(),0);
            await select('転記状態');
            await worker.waitFor();
            assert.doesNotMatch(await audit.locator('.監査ページ操作').innerText(),/件を検索/);
            assert.equal(await audit.locator('[data-エラー=true]').count(),0);
            console.log('audit tabs OK',await worker.innerText());
            return;
        }
        if(process.argv[4]==='grid-limit'||process.argv[4]==='grid-limit-reopen'){
            const {table,paste}=await openDataGrid();
            const rows=table.locator('[data-grid-new]');
            const stored=table.locator('tbody tr:not([data-grid-new],[data-grid-placeholder]) .セル入力');
            const ids=Array.from({length:1000},(_,i)=>String(i+1));
            if(process.argv[4]==='grid-limit'){
                assert.equal(await stored.count(),0);
                assert.ok(await paste('1\r\n'));
                await rows.first().waitFor();
                assert.ok(await paste(ids.map(id=>String(Number(id)+1)).join('\r\n')));
                const warning=table.locator('.状態通知[data-エラー=true]');
                await warning.or(rows.nth(1)).first().waitFor();
                assert.equal(await rows.count(),1);
                assert.equal(await rows.first().locator('.セル入力').inputValue(),'1');
                assert.match(await warning.innerText(),/1000.*999/);
                assert.ok(await paste(ids.slice(1).join('\r\n')));
                await rows.nth(999).waitFor();
                assert.equal(await warning.count(),0);
                await table.locator('[data-grid-save]').click();
                await rows.first().waitFor({state:'detached'});
            }
            const more=table.getByRole('button',{name:'さらに読み込む'});
            let loaded=100;
            if(process.argv[4]==='grid-limit-reopen'){
                assert.ok(await paste('2001\r\n'));
                await rows.first().waitFor();
                const scope=page.locator('[data-文書対象="入力行"]:visible');
                await scope.evaluate(el=>{
                    const tab=Array.from(el.querySelectorAll('[role=tab]')).find(t=>t.textContent.includes('アクセス履歴'));
                    if(!tab)throw Error('アクセス履歴タブがありません');
                    el.querySelector('.次ページ枠 button').click();
                    tab.click();
                });
                await table.waitFor({state:'hidden'});
                const history=scope.getByRole('region',{name:'アクセス履歴',exact:true});
                const reload=history.getByRole('button',{name:'再読込'});
                await reload.click();
                await history.locator('tbody tr,.空の構造').first().waitFor();
                const bounds=await history.evaluate(section=>{
                    const table=section.querySelector('table').getBoundingClientRect();
                    const header=section.querySelector('h2').getBoundingClientRect();
                    const actions=Array.from(section.querySelectorAll('button'),button=>button.getBoundingClientRect());
                    return actions.every(rect=>rect.bottom<=table.top&&rect.left>=header.left&&rect.right<=table.right);
                });
                assert.ok(bounds,'履歴の操作を表の上にまとめ、表示幅に収める');
                console.log('history reload OK',await history.locator('tbody tr').count());
                await scope.getByRole('tab',{name:'データ',exact:true}).click();
                await more.waitFor();
                loaded=await stored.count();
                assert.ok(loaded===100||loaded===200);
                console.log('grid return',loaded);
                await more.click();
                loaded+=100;
                await stored.nth(loaded-1).waitFor();
                assert.equal(await rows.first().locator('.セル入力').inputValue(),'2001');
                await table.getByRole('button',{name:/元に戻す/}).click();
                await rows.first().waitFor({state:'detached'});
            }
            for(let count=loaded;count<=ids.length;count+=100){
                await stored.nth(count-1).waitFor();
                assert.equal(await stored.count(),count);
                if(count<ids.length)await more.click();
            }
            assert.equal(await more.count(),0);
            const actual=await stored.evaluateAll(items=>items.map(el=>el.value));
            assert.deepEqual(actual.sort((a,b)=>Number(a)-Number(b)),ids);
            console.log('grid limit and paging OK',actual.length);
            return;
        }
        if(process.argv[4]==='grid-clipboard'){
            const {table,paste}=await openDataGrid();
            const rows=table.locator('[data-grid-new]');
            const error=page.getByText(/貼り付ける値の引用符/);
            assert.ok(await paste('1\r\n"不正'));
            await error.waitFor();
            assert.equal(await rows.count(),0);
            assert.ok(await paste('"前\r\n後"\r\n"引用""符"'));
            await rows.nth(1).waitFor();
            await error.waitFor({state:'hidden'});
            assert.deepEqual(await rows.locator('.セル入力').evaluateAll(items=>items.map(el=>el.value)),['前\n後','引用"符']);
            const first=rows.first().locator('.セル入力');
            assert.equal(await first.getAttribute('data-grid-cr'),'前\r\n後');
            await first.focus();
            await first.fill('19');
            await rows.first().locator('.セル入力:not([data-grid-cr])').waitFor();
            await first.press('Escape');
            assert.ok(await paste('2\r\n3'));
            await rows.nth(3).waitFor();
            assert.equal(await first.getAttribute('data-grid-cr'),'前\r\n後');
            const header=rows.first().locator('[data-grid-row-select]');
            await header.click();
            assert.equal(await header.evaluate(el=>{
                const clipboardData=new DataTransfer();
                el.dispatchEvent(new ClipboardEvent('copy',{bubbles:true,cancelable:true,clipboardData}));
                return clipboardData.getData('text/plain');
            }),'"前\r\n後"');
            await verifyModules([['interaction.js',modules.get('interaction.js')]]);
            console.log('grid clipboard OK');
            return;
        }
        if(process.argv[4]==='type-input'){
            const {tree,tableName}=await openGridTree();
            const expand=tableName.locator('xpath=ancestor::*[@data-対象-id][1]').locator('.枝の開閉').first();
            if(await expand.getAttribute('aria-expanded')==='false')await expand.click();
            const column=tree.locator('[data-列名="ID"]:visible').first();
            await column.locator('small[title="int"]').first().dblclick();
            const field=tree.getByRole('combobox',{name:'列の型',exact:true});
            const list=tree.locator('.型候補一覧:visible');
            await field.waitFor();
            assert.equal(await field.evaluate(input=>document.activeElement===input),true);
            for(const [prefix,value,key] of [['strin','string','Enter'],['lon','long','Tab']]){
                await field.fill(prefix);
                await list.locator('[role="option"][aria-selected="true"]').filter({hasText:value}).first().waitFor();
                assert.ok(Number(await list.getAttribute('data-completion-version'))>0);
                await field.press(key);
                await list.waitFor({state:'hidden'});
                assert.equal(await field.inputValue(),value);
                assert.equal(await field.evaluate(input=>document.activeElement===input),true);
            }
            await tree.locator('[data-column-name-input]').press('Escape');
            await column.locator('small[title="int"]').first().waitFor();
            const row=column.locator('.ツリー列行');
            assert.equal(await row.evaluate(item=>document.activeElement===item),true);
            await page.keyboard.press('F2');
            const name=tree.locator('[data-column-name-input]');
            await name.waitFor();
            assert.equal(await name.evaluate(input=>document.activeElement===input),true);
            await name.fill('Changed');
            await page.keyboard.press('Escape');
            await row.waitFor();
            assert.equal(await row.evaluate(item=>document.activeElement===item),true);
            await verifyModules(['interaction.js','editor-input.js'].map(name=>[name,modules.get(name)]));
            console.log('Manager type input accepted');
            return;
        }
        const open=async (group,pattern)=>{
            const expand=page.getByRole('button',{name:/RELサンプル.*表示を切り替え/}).first();
            if(await expand.getAttribute('aria-expanded')==='false')await expand.click();
            const header=page.locator('[data-対象-id="group:'+group+':"]:visible .枝の開閉').first();
            if(await header.getAttribute('aria-expanded')==='false') await header.click();
            const entries=page.locator('[data-対象-id^="query:"]:visible .対象名');
            await entries.first().waitFor();
            console.log('tree',group,(await entries.allTextContents()).join(','));
            const entry=entries.filter({hasText:pattern}).first();
            const old=await page.locator('section.問い合わせ結果[data-query-run-scope]:visible').last().elementHandles();
            await entry.click();
            if(historyOnly)return;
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
        if(process.argv[4]==='registered-restore'){
            await open('Function',/選択と射影|在庫切れ商品のクエリ/);
            const selected=page.locator('[data-対象-id^="query:registered:"][data-選択中="true"]:visible');
            const id=(await selected.getAttribute('data-対象-id')).slice('query:'.length);
            const active=page.locator('.対象文書:visible');
            const name=await active.getAttribute('data-文書対象');
            await page.waitForFunction(id=>Object.keys(localStorage).some(key=>{
                if(!key.startsWith('Seamless.Manager.Sidebar.v1.'))return false;
                const state=JSON.parse(localStorage.getItem(key));
                const doc=state.documents?.[state.selectedDocument];
                return doc?.kind==='RegisteredFunction'&&doc.objectId===id&&doc.view==='データ';
            }),id);
            await page.reload();
            await page.locator('[data-interactive-ready="true"] [data-browser-state="true"]').waitFor({state:'attached'});
            assert.equal(await active.getAttribute('data-文書対象'),name);
            // 保存するのは DB の開閉状態。分類を展開するだけで復元済みの選択を確認する。
            const group=page.locator('[data-対象-id="group:Function:"]:visible .枝の開閉').first();
            if(await group.getAttribute('aria-expanded')==='false')await group.click();
            assert.equal(await selected.getAttribute('data-対象-id'),'query:'+id);
            const region=page.locator('section.問い合わせ結果[data-query-run-scope]:visible');
            await region.locator('[data-query-run]:enabled').waitFor();
            await region.focus();
            await region.press('Control+Enter');
            const cells=region.locator('.セル入力:visible');
            await cells.first().waitFor();
            assert.deepEqual(await cells.evaluateAll(items=>items.map(el=>el.value)),['2','みかん','0']);
            console.log('CHECK registered function restored and executed',id);
            return;
        }
        if(process.argv[4]==='heat'||historyOnly){
            const {measureResourceHeat,restoreResourceHeat}=await import('./ManagerResourceHeatDom.mjs');
            await open('RelationQuery',/^在庫切れ商品$/);
            const active=page.locator('.対象文書:visible');
            const idFile=join(output,'measurement.json');
            if(historyOnly){
                const measurement=JSON.parse(await readFile(idFile,'utf8'));
                console.log(await restoreResourceHeat(active,output,measurement));
                console.log('Manager history accepted');
            }else{
                const measured=await measureResourceHeat(page,active,output);
                assert.deepEqual(measured.rows,[['2','みかん','0']]);
                console.log(measured);
                await writeFile(idFile,JSON.stringify({executionId:measured.executionId,startedAt:measured.startedAt,processSamples:measured.processSamples,processHash:measured.processHash}),{flag:'wx'});
                console.log('Manager heat accepted');
            }
            return;
        }
        if(importHistory){
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            await page.waitForFunction(()=>Object.keys(localStorage).some(k=>k.startsWith('Seamless.Manager.Sidebar.v1.')));
            await page.evaluate(()=>{
                const key=Object.keys(localStorage).find(k=>k.startsWith('Seamless.Manager.Sidebar.v1.')).replace('Sidebar','ExternalConnections');
                localStorage.setItem(key,JSON.stringify(['Data Source=ExampleA;Integrated Security=True','Data Source=ExampleB;Integrated Security=False;User ID=ExampleUser','Unexpected=1','Data Source=Example;Connect Timeout=9999999999999999']));
            });
            await page.locator('button.外部取り込み入口').click();
            const dialog=page.getByRole('dialog',{name:'外部DBからインポート'});
            const history=dialog.getByLabel('接続履歴');
            const server=dialog.getByLabel('サーバー名');
            await history.locator('option:disabled').nth(1).waitFor({state:'attached'});
            assert.deepEqual(await history.locator('option:disabled').allTextContents(),['接続履歴を読めません。','接続履歴を読めません。']);
            await history.selectOption({label:'ExampleB · ExampleUser'});
            await dialog.getByLabel('ユーザー名').waitFor();
            assert.equal(await server.inputValue(),'ExampleB');
            assert.match(await dialog.locator('.取り込み接続文字列 pre').textContent(),/Data Source=ExampleB;/);
            assert.equal(await history.locator('option:checked').textContent(),'ExampleB · ExampleUser');
            await server.fill('EditedServer');
            await page.waitForFunction(()=>document.querySelector('.外部DB取り込み select')?.value==='');
            assert.match(await dialog.locator('.取り込み接続文字列 pre').textContent(),/Data Source=EditedServer;/);
            await history.selectOption({label:'ExampleA · Windows 認証'});
            await dialog.getByLabel('ユーザー名').waitFor({state:'detached'});
            assert.equal(await server.inputValue(),'ExampleA');
            assert.match(await dialog.locator('.取り込み接続文字列 pre').textContent(),/Data Source=ExampleA;/);
            assert.equal(await history.locator('option:checked').textContent(),'ExampleA · Windows 認証');
            await dialog.getByRole('button',{name:'閉じる',exact:true}).click();
            await dialog.waitFor({state:'detached'});
            console.log('CHECK external import history selection and edit without connecting');
            return;
        }
        if(process.argv[4]==='sidebar-quota'){
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            const divider=page.locator('[data-sidebar-resize]');
            const width=async()=>Number(await divider.getAttribute('aria-valuenow'));
            const original=await width();
            await page.waitForFunction(()=>Object.keys(localStorage).some(key=>key.startsWith('Seamless.Manager.Sidebar.v1.')));
            await page.evaluate(()=>{
                const write=Storage.prototype.setItem;
                window.sidebarAttempts=0;
                Storage.prototype.setItem=function(key,value){
                    if(key.startsWith('Seamless.Manager.Sidebar.v1.')){
                        window.sidebarAttempts++;
                        throw new DOMException('Full','QuotaExceededError');
                    }
                    return write.call(this,key,value);
                };
            });
            await divider.press('ArrowRight');
            await page.getByRole('status').filter({hasText:'このブラウザーの表示状態を保存・復元できません。'}).waitFor();
            await divider.press('ArrowRight');
            assert.equal(await width(),original+16);
            assert.equal(await page.evaluate(()=>window.sidebarAttempts),1);
            await page.reload();
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            assert.equal(await width(),original);
            await divider.press('ArrowRight');
            assert.equal(await width(),original+8);
            await page.reload();
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            assert.equal(await width(),original+8);
            console.log('CHECK sidebar quota reported once and saving resumed after reload');
            return;
        }
        if(process.argv[4]==='sidebar-order'){
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            const expand=page.getByRole('button',{name:/RELサンプル.*表示を切り替え/}).first();
            if(await expand.getAttribute('aria-expanded')==='false')await expand.click();
            for(const group of ['Relation','RelationQuery']){
                const head=page.locator('[data-対象-id="group:'+group+':"]:visible').first();
                const branch=head.locator('.枝の開閉');
                if(await branch.getAttribute('aria-expanded')==='false')await branch.click();
                const items=head.locator('..').locator('[data-object-order-enabled=true]:visible');
                await items.nth(1).waitFor();
                const order=()=>items.evaluateAll(rows=>rows.map(row=>row.getAttribute('data-対象-id')));
                const original=await order();
                for(let pass=0;pass<2;pass++){
                    const expected=await order();
                    [expected[0],expected[1]]=[expected[1],expected[0]];
                    await items.nth(1).locator('.対象名').first().dragTo(items.first(),{targetPosition:{x:45,y:3}});
                    await items.first().and(page.locator('[data-対象-id='+JSON.stringify(expected[0])+']')).waitFor();
                    assert.deepEqual(await order(),expected);
                }
                assert.deepEqual(await order(),original);
                await branch.click();
                await branch.and(page.locator('[aria-expanded=false]')).waitFor();
                console.log(group,'drag and reverse verified');
            }
            const divider=page.locator('[data-sidebar-resize]');
            const width=async()=>Number(await divider.getAttribute('aria-valuenow'));
            const original=await width();
            const box=await divider.boundingBox();
            const x=box.x+box.width/2,y=box.y+box.height/2;
            await page.mouse.move(x,y);
            await page.mouse.down();
            await page.mouse.move(x+49,y);
            assert.equal(await width(),original+49);
            await page.keyboard.press('Escape');
            await page.mouse.up();
            assert.equal(await width(),original);
            await divider.press('ArrowRight');
            assert.equal(await width(),original+8);
            const rows=page.locator('aside [data-db-order-enabled="true"]');
            const handles=rows.locator('[data-db-order-handle]');
            const count=await rows.count();
            console.log('DB order sources',count);
            assert.ok(count>=2,'表示順の確認には並べ替えできるDBが2件以上必要です');
            assert.equal(await handles.evaluateAll(items=>items.some(item=>item.draggable)),false);
            const names=()=>rows.evaluateAll(items=>items.map(item=>item.dataset.dbOrderRow));
            const ids=await names();
            // 分類を閉じた直後は、展開属性の反映後も下の DB 行が移動している。
            await rows.nth(1).hover({trial:true});
            await handles.first().locator('.対象名').first().hover({trial:true});
            const source=await handles.first().locator('.対象名').first().boundingBox();
            const target=await rows.nth(1).boundingBox();
            await page.mouse.move(source.x+10,source.y+source.height/2);
            await page.mouse.down();
            await page.mouse.move(target.x+40,target.y+target.height*.8,{steps:5});
            await page.locator('.挿入位置').waitFor();
            await page.mouse.up();
            await page.waitForFunction(id=>document.querySelector('aside [data-db-order-enabled="true"]')?.dataset.dbOrderRow===id,ids[1]);
            [ids[0],ids[1]]=[ids[1],ids[0]];
            await verifyModules(sidebarModules.map(name=>[name,modules.get(name)]));
            await page.reload();
            await page.locator('[data-browser-state="true"]').waitFor({state:'attached'});
            assert.equal(await width(),original+8);
            assert.deepEqual(await names(),ids);
            console.log('Sidebar cancel, commit and reload verified',original,await width());
            return;
        }
        const verifyZoom=async(frame,target)=>{
            const [controls,view]=await frame.evaluate((root,target)=>['[data-graph-zoom]',target].map(selector=>root.querySelector(selector).getBoundingClientRect().toJSON()),target);
            console.log(target,controls.x,controls.y,controls.width,view.x,view.y,view.width,view.height);
            assert.ok(view.width>0&&view.height>0&&controls.x+controls.width<=view.x&&Math.abs(controls.y-view.y)<12);
        };
        const verifyRelationship=async()=>{
            await page.locator('aside.ナビゲーション [data-対象-id=relationships]:visible').first().click();
            const frame=page.locator('.関係図枠:visible').first();
            await frame.locator('[data-relation-overview]').waitFor();
            await verifyZoom(frame,'.関係図');
            await frame.locator('[data-グラフ表示="maximize"]').click();
            await frame.locator('[data-グラフ表示="restore"]:visible').waitFor();
            await verifyZoom(frame,'.関係図');
            await page.keyboard.press('Escape');
            await frame.locator('[data-グラフ表示="maximize"]:visible').waitFor();
            console.log('Relationship zoom verified in normal and maximized views');
            return frame;
        };
        if(process.argv[4]==='store-selection'){
            await page.locator('aside.ナビゲーション [data-対象-id=physical-topology]').click();
            const screen=page.locator('section.物理構成');
            const picker=screen.getByLabel('対象ストア');
            const placement=screen.locator('[data-physical-placement]');
            await picker.selectOption({index:1});
            await placement.waitFor();
            const selected=await picker.locator('option:checked').textContent();
            assert.notEqual(selected,'すべてのストア');
            await screen.locator('.物理構成補足 > summary').click();
            const history=screen.getByLabel('比較する観測時間').locator('option');
            const count=await history.count();
            await screen.getByRole('button',{name:'比較用の観測を追加'}).click();
            await history.nth(count).waitFor({state:'attached'});
            const comparison=screen.getByLabel('比較する観測時間');
            const heading=screen.locator('.物理構成補足 table').first().locator('thead th').last();
            const period=await history.nth(count).textContent();
            assert.match(period,/ ～ /);
            assert.equal(await comparison.locator('option:checked').textContent(),period);
            assert.equal(await heading.textContent(),'比較 '+period);
            await comparison.selectOption({label:'未選択'});
            await screen.getByRole('columnheader',{name:'比較 未選択',exact:true}).waitFor();
            await comparison.selectOption({label:period});
            await screen.getByRole('columnheader',{name:'比較 '+period,exact:true}).waitFor();
            assert.equal(await picker.locator('option:checked').textContent(),selected);
            await picker.selectOption({label:'すべてのストア'});
            await placement.waitFor({state:'detached'});
            console.log('CHECK store selection through observation and reset');
            return;
        }
        if(process.argv[4]==='cache-view'){
            await page.locator('aside.ナビゲーション [data-対象-id=physical-topology]').click();
            const canvas=page.locator('[data-physical-comparison]');
            const panes=canvas.locator('.物理図枠');
            const views=canvas.locator('[data-cache-scroll]');
            await views.last().waitFor();
            await page.waitForFunction(()=>document.querySelector('[data-cache-scroll] svg')?.style.transform);
            for(const pane of await panes.all())await verifyZoom(pane,'[data-cache-scroll]');
            await canvas.locator('[data-physical-expand]').click();
            assert.equal(await canvas.getAttribute('data-expanded'),'both');
            await page.keyboard.press('Escape');
            assert.equal(await canvas.getAttribute('data-expanded'),null);
            await views.first().press('+');
            const zoom=await panes.evaluateAll(elements=>elements.map(el=>{
                const slider=el.querySelector('[data-graph-zoom-range]');
                return [slider.value,slider.getAttribute('aria-valuetext'),el.querySelector('output[data-graph-zoom-value]').value];
            }));
            assert.equal(zoom.length,2);
            assert.deepEqual(zoom[0],zoom[1]);
            assert.deepEqual(zoom[0].slice(1),[zoom[0][0]+'%',zoom[0][0]+'%']);
            const positions=()=>views.evaluateAll(elements=>elements.map(el=>el.querySelector('svg').style.transform));
            const before=await positions();
            await views.last().press('ArrowRight');
            const after=await positions();
            assert.ok(after.every((value,i)=>value!==before[i]));
            console.log('Cache zoom and synchronized pan',zoom);
            await verifyModules(cacheModules.map(name=>[name,modules.get(name)]));
            return;
        }
        if(process.argv[4]==='relation-view'){
            const expand=page.getByRole('button',{name:/RELサンプル.*表示を切り替え/}).first();
            if(await expand.getAttribute('aria-expanded')==='false')await expand.click();
            const frame=await verifyRelationship();
            await frame.locator('.関係図').evaluate(el=>{
                const slider=el.closest('.関係図枠').querySelector('[data-graph-zoom-range]');
                slider.value='150';
                slider.dispatchEvent(new Event('input',{bubbles:true}));
                el.dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowRight',bubbles:true}));
            });
            await page.waitForFunction(()=>[...document.querySelectorAll('[data-relation-stage]')].some(el=>el.style.transform.includes('scale(1.5)')&&el.getClientRects().length));
            console.log('Zoom and pan verified, edges',await frame.locator('[data-relation-edge]:not([hidden])').count());
            await verifyModules([['relationship-graph.js',modules.get('relationship-graph.js')]]);
            return;
        }
        async function checkStageReplay(scope,editor){
            await editor.fill('new[]{10,4,-1,4,0,7}.Where(x=>x>0).Where(x=>x<10).ToArray()');
            const runStage=scope.getByRole('button',{name:'この段階を実行',exact:true});
            const playback=scope.locator('details.データ実行統計').filter({has:page.locator('summary',{hasText:'行の流れを再生'})});
            const execution=playback.locator(':scope > p').filter({hasText:'消費'});
            await runStage.click();
            await playback.locator(':scope > summary').click();
            async function checkReplayCounts(){
                const slider=playback.locator(':scope > label input[type=range]');
                const counts=playback.locator(':scope > p').filter({hasText:'結果の記録'});
                await counts.filter({hasText:'0 / 3 件'}).waitFor();
                await slider.press('End');
                await counts.filter({hasText:'3 / 3 件'}).waitFor();
                await slider.press('Home');
                await counts.filter({hasText:'0 / 3 件'}).waitFor();
            }
            await checkReplayCounts();
            const original=await execution.innerText();
            await playback.getByRole('button',{name:'この実行を保存',exact:true}).click();
            const runs=playback.getByRole('combobox',{name:/再生する実行/});
            await runs.waitFor();
            const id=await runs.locator('option').nth(1).getAttribute('value');
            assert.ok(id&&original.includes(id));
            await runStage.click();
            await execution.filter({hasNotText:id}).waitFor();
            const latest=await execution.innerText();
            await runs.selectOption(id);
            await execution.filter({hasText:id}).waitFor();
            assert.equal(await execution.innerText(),original);
            await checkReplayCounts();
            console.log('Current and saved playback counts 0 -> 3 -> 0');
            await runs.selectOption('');
            await execution.filter({hasText:latest}).waitFor();
            console.log('C# saved replay and latest run have distinct execution IDs');
        }
        async function checkSamplingReset(scope){
            const flow=scope.getByRole('checkbox',{name:'行の流れを記録',exact:true});
            const sample=scope.getByRole('checkbox',{name:'結果出力の値をサンプル表示',exact:true});
            await flow.check();
            await sample.check();
            await flow.uncheck();
            await sample.waitFor({state:'detached'});
            await flow.check();
            await sample.waitFor();
            assert.equal(await sample.isChecked(),false,'記録を解除した後に以前の値の採取指定を復活させない');
        }
        for(const [language,text] of [['SQL','SELECT * FROM 在庫切れ商品'],['C#','from a in q.在庫切れ商品 select a'],['REL','在庫切れ商品']]){
            if(['plan-focus','wiring-reload','stage-replay'].includes(process.argv[4])&&language!=='C#')continue;
            const tab=page.getByRole('tab',{name:language+'クエリ',exact:true});
            await tab.click();
            await page.getByRole('tab',{name:language+'クエリ',exact:true,selected:true}).waitFor();
            const editor=page.locator('section[data-query-run-scope]:visible .コード操作枠 textarea:not([readonly])');
            await editor.focus();
            if(process.argv[4]==='plan-range'){
                const scope=page.locator('section[data-query-run-scope="editor"]:visible');
                if(language==='SQL'){
                    const sql='SELECT 在庫数, COUNT(*) FROM 商品 GROUP BY 在庫数; SELECT 商品ID, COUNT(*) FROM 商品 GROUP BY 商品ID;';
                    await editor.fill(sql);
                    await editor.press('Control+Enter');
                    const nodes=scope.locator('[data-group-by-node]');
                    await nodes.nth(1).waitFor();
                    const active=scope.locator('[data-group-by-node][aria-pressed=true]');
                    assert.equal(await active.count(),1);
                    assert.ok(await nodes.first().evaluate(el=>el.matches('[aria-pressed=true]')));
                    await nodes.nth(1).click();
                    await scope.locator('.SQL実行結果').nth(1).locator('[data-group-by-node][aria-pressed=true]').waitFor();
                    assert.equal(await active.count(),1);
                    await editor.press('Control+Enter');
                    await scope.locator('.SQL実行結果').first().locator('[data-group-by-node][aria-pressed=true]').waitFor();
                    assert.equal(await active.count(),1);
                    console.log('SQL group selection reset on rerun');
                    const rows=scope.locator('[data-grid-row-select]');
                    await rows.first().click();
                    const pressed=scope.locator('[data-grid-row-select][aria-pressed=true]');
                    await pressed.waitFor();
                    const cell=scope.locator('.セル入力').first();
                    const value=await cell.inputValue();
                    await editor.fill('SELECT 42 AS Answer');
                    await scope.locator('[data-query-modified]').waitFor();
                    assert.equal(await pressed.count(),1);
                    assert.equal(await cell.inputValue(),value);
                    await editor.press('Control+Enter');
                    await scope.locator('.列見出し').filter({hasText:'Answer'}).waitFor();
                    assert.equal(await cell.inputValue(),'42');
                    assert.equal(await pressed.count(),0);
                    assert.equal(await nodes.count(),0);
                    console.log('SQL row retained during editing and cleared on new result');
                    continue;
                }
                await editor.fill(text);
                await scope.getByRole('button',{name:'実行計画',exact:true}).click();
                const original=scope.locator('[data-plan-code-side="original"]:visible').first();
                const code=original.locator('[data-plan-code]');
                await code.waitFor();
                const rel=language==='REL';
                if(rel){
                    await scope.locator('button[data-ノード-id^="Original"][aria-label^="Filter"]:visible').first().click();
                }
                const select=original.getByLabel('コードからノードを選択');
                const option=select.locator('option').filter({hasText:rel?'Project':'Select'}).first();
                await select.selectOption(await option.getAttribute('value'));
                const selected=original.locator('[data-plan-span-node]');
                await scope.locator(rel?'button[aria-label^="Project"][aria-pressed=true]':'button[aria-label^="Select"][aria-pressed=true]').first().waitFor();
                const first=await selected.getAttribute('data-plan-span-node');
                await code.locator('span').filter({hasText:rel?/^where$/:/^Where$/}).first().click();
                await original.locator('[data-plan-span-node]:not([data-plan-span-node="'+first+'"])').waitFor();
                const start=Number(await selected.getAttribute('data-plan-span-start'));
                const length=Number(await selected.getAttribute('data-plan-span-length'));
                assert.match((await code.textContent()).slice(start,start+length),rel?/where 在庫数 == 0/:/Where/);
                const choice=select.locator('option:checked');
                assert.match(await choice.textContent(),rel?/Filter/:/Where/);
                await select.selectOption(await option.getAttribute('value'));
                await original.locator('[data-plan-span-node="'+first+'"]').waitFor();
                assert.match(await choice.textContent(),rel?/Project/:/Select/);
                console.log(language,'plan code menu and pointer selection');
                if(!rel)continue;
                console.log('CHECK plan code menu and pointer selection');
                return;
            }
            if(process.argv[4]==='stage-replay'){
                const scope=page.locator('section[data-query-run-scope="editor"]:visible');
                await scope.getByRole('checkbox',{name:'計測あり',exact:true}).check();
                await scope.getByRole('checkbox',{name:'行の流れを記録',exact:true}).check();
                await checkStageReplay(scope,editor);
                return;
            }
            if(process.argv[4]==='wiring-reload'){
                const expression='1 + (2 /*keep*/ + 3) + 4';
                await editor.fill(expression);
                await page.getByRole('button',{name:/クエリの配線図/}).click();
                const graph=page.locator('.query-wiring');
                const output=graph.getByRole('button',{name:'出力を選択'});
                const source=n=>graph.locator('.query-wiring-node').filter({has:page.locator('code[title="'+n+'"]')}).getByRole('button',{name:'出力を選択'});
                await source(1).click();
                const port=graph.locator('select');
                const blocked=port.locator('option').filter({hasText:'/*keep*/'}).first();
                const warning=graph.getByText(/安全に接続できません/);
                await port.selectOption(await blocked.getAttribute('value'));
                await warning.waitFor();
                assert.equal(await editor.inputValue(),expression);
                assert.equal(await port.inputValue(),'','拒否された配線を接続済みとして残さない');
                await source(4).click();
                await graph.locator('.query-wiring-node').filter({has:page.locator('code[title="4"]')}).locator('button[aria-pressed=true]').waitFor();
                assert.equal(await warning.count(),0,'前の出力元に対する拒否を残さない');
                assert.equal(await port.inputValue(),'');
                const target=port.locator('option').filter({hasText:/· 1$/});
                await port.selectOption(await target.getAttribute('value'));
                await port.waitFor({state:'detached'});
                assert.equal(await editor.inputValue(),'4 + (2 /*keep*/ + 3) + 4');
                await editor.fill('3');
                await graph.getByText(/コードが変わりました/).waitFor();
                await graph.getByRole('button',{name:'コードから図を読み込む'}).click();
                await graph.getByText(/コードが変わりました/).waitFor({state:'detached'});
                await graph.locator('.query-wiring-node code').filter({hasText:/^3$/}).waitFor();
                assert.equal(await graph.locator('select').count(),0);
                await output.click();
                await graph.locator('select').waitFor();
                await graph.getByRole('button',{name:'選択を取り消す'}).click();
                await graph.locator('select').waitFor({state:'detached'});
                assert.equal(await editor.inputValue(),'3');
                const lambda='q.商品.Where(row => row.在庫数 == 0)';
                await editor.fill(lambda);
                await graph.getByText(/コードが変わりました/).waitFor();
                await graph.getByRole('button',{name:'コードから図を読み込む'}).click();
                const fold=graph.getByRole('button',{name:'内側'});
                await fold.click();
                await source(0).click();
                await port.waitFor();
                await fold.click();
                await source(0).waitFor({state:'detached'});
                assert.equal(await port.count(),0,'非表示になった出力元への接続を取り消す');
                await fold.click();
                await source(0).waitFor();
                assert.equal(await port.count(),0);
                assert.equal(await editor.inputValue(),lambda);
                await editor.fill('');
                await graph.getByText(/コードが変わりました/).waitFor();
                await graph.getByRole('button',{name:'コードから図を読み込む'}).click();
                const left=graph.getByLabel('左入力');
                const right=graph.getByLabel('右入力');
                const leftKey=graph.getByLabel('左キー');
                const rightKey=graph.getByLabel('右キー');
                const apply=graph.getByRole('button',{name:'接続を反映'});
                await left.selectOption('q.@商品');
                await right.selectOption('q.@商品');
                await leftKey.selectOption('商品ID');
                await rightKey.selectOption('商品ID');
                await graph.locator('fieldset button:enabled').waitFor();
                await left.selectOption('q.@注文明細');
                await leftKey.locator('option[value="注文ID"]').waitFor({state:'attached'});
                assert.equal(await leftKey.inputValue(),'商品ID');
                await right.selectOption('q.@注文明細');
                await rightKey.locator('option[value="注文ID"]').waitFor({state:'attached'});
                assert.equal(await rightKey.inputValue(),'商品ID');
                await right.selectOption('q.@顧客');
                await rightKey.locator('option[value="顧客ID"]').waitFor({state:'attached'});
                assert.equal(await rightKey.inputValue(),'');
                assert.ok(await apply.isDisabled());
                await right.selectOption('q.@商品');
                await rightKey.locator('option[value="商品ID"]').waitFor({state:'attached'});
                assert.equal(await rightKey.inputValue(),'');
                assert.ok(await apply.isDisabled());
                await rightKey.selectOption('商品ID');
                await graph.locator('fieldset button:enabled').waitFor();
                const op=graph.getByRole('combobox',{name:'演算',exact:true});
                await op.selectOption('Except');
                await graph.getByText(/差集合には同じ行型/).waitFor();
                assert.ok(await apply.isDisabled());
                await op.selectOption('Any');
                await graph.locator('fieldset button:enabled').waitFor();
                assert.equal(await leftKey.inputValue(),'商品ID');
                assert.equal(await rightKey.inputValue(),'商品ID');
                await op.selectOption('Join');
                await graph.getByRole('combobox',{name:'出力',exact:true}).waitFor();
                const displayed=await leftKey.inputValue();
                assert.equal(await rightKey.inputValue(),'商品ID');
                assert.ok(await apply.isEnabled());
                await apply.click();
                await graph.getByText(/コードが変わりました/).waitFor();
                const generated=await editor.inputValue();
                console.log('Join',displayed,generated);
                assert.ok(generated.includes('left => left.@'+displayed+','),generated);
                assert.equal(displayed,'商品ID');
                assert.ok(generated.includes('right => right.@商品ID,'),generated);
                await editor.press('Control+Enter');
                const results=page.locator('section[data-query-run-scope="editor"]:visible table.データ表 tbody tr');
                await results.first().waitFor();
                assert.equal(await results.count(),5);
                const pairs=await results.evaluateAll(rows=>rows.map(row=>[...row.querySelectorAll('textarea')].map(cell=>JSON.parse(cell.value))));
                assert.deepEqual(pairs.map(([detail,product])=>[detail.注文ID,detail.行番号,detail.商品ID,product.商品ID]).sort(),
                    [[10,1,1,1],[10,2,2,2],[10,3,3,3],[11,1,1,1],[12,1,1,1]]);
                console.log('CHECK query wiring reload and selection');
                return;
            }
            if(!process.argv[4]){
                if(language!=='SQL'){
                    await editor.fill('    x  ');
                    await editor.evaluate(el=>el.setSelectionRange(1,1));
                    await editor.press('Control+/');
                    assert.deepEqual(await editor.evaluate(el=>[el.value,el.selectionStart]),['    // x  ',1]);
                    await editor.press('Control+Shift+f');
                    assert.deepEqual(await editor.evaluate(el=>[el.value,el.selectionStart]),['    // x',1]);
                    await editor.press('Control+/');
                    assert.deepEqual(await editor.evaluate(el=>[el.value,el.selectionStart]),['    x',1]);
                }
                const [sample,expected]={
                    SQL:['SELECT COUNT /*全件*/ (@値) FROM 注文',{keyword:'SELECT',function:'COUNT',variable:'@値',relation:'注文',comment:'/*全件*/'}],
                    'C#':['event Action 完了 /*通知*/; void 処理(int 値) {}',{keyword:'event',type:'Action',event:'完了',function:'処理',variable:'値',comment:'/*通知*/'}],
                    REL:['注文 | extend 金額 = ABS /*絶対値*/ (額)',{relation:'注文',keyword:'extend',variable:'金額',function:'ABS',comment:'/*絶対値*/'}]
                }[language];
                await editor.fill(sample);
                const colors=new Set();
                for(const [category,word] of Object.entries(expected)){
                    const token=page.locator('section[data-query-run-scope]:visible .コード色表示 .'+category).filter({hasText:word}).first();
                    await token.waitFor({state:'attached'});
                    assert.equal(await token.textContent(),word);
                    colors.add(await token.evaluate(el=>getComputedStyle(el).color));
                }
                assert.equal(colors.size,Object.keys(expected).length,language);
                console.log(language,'distinct syntax colors',colors.size);
            }
            // 変換中に別の欄へ移り終了通知が欠けても、次の入力から補完・実行できる。
            await editor.dispatchEvent('compositionstart');
            await tab.focus();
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
                await page.waitForFunction(value=>document.querySelector('section[data-query-run-scope] .コード操作枠 textarea:focus')?.value===value,prefix+'顧客ID');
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
            const started=performance.now();
            await editor.press('Control+Enter');
            await editor.dispatchEvent('keydown',{key:'Enter',ctrlKey:true,repeat:true});
            try{await page.waitForFunction(()=>Array.from(document.querySelectorAll('section[data-query-run-scope] .セル入力')).some(input=>input.value==='みかん'&&input.getClientRects().length),{},{timeout:8000});}
            catch(error){
                console.log(language,'elapsed ms',performance.now()-started);
                console.log(await page.evaluate(()=>({
                    runClicks:window.runClicks,active:document.activeElement?.outerHTML?.slice(0,240),
                    scope:document.activeElement?.closest('[data-query-run-scope]')?.innerText,
                    buttons:[...document.querySelectorAll('[data-query-run]')].map(el=>({disabled:el.disabled,visible:!!el.getClientRects().length})),
                    values:[...document.querySelectorAll('.セル入力')].slice(0,12).map(el=>el.value)
                })));
                await page.screenshot({path:join(output,'failure.png')});
                throw error;
            }
            console.log(language+' Ctrl+Enter returned みかん',performance.now()-started,'ms');
            if(language==='C#')assert.equal(await page.evaluate(()=>window.busyProbe),true);
            assert.equal(await page.evaluate(()=>window.runClicks),1);
            const values=await page.locator('section[data-query-run-scope]:visible .セル入力:visible').evaluateAll(items=>items.map(el=>el.value));
            assert.deepEqual(values.slice(0,3),['2','みかん','0']);
            if(language==='SQL'){
                const scope=page.locator('section[data-query-run-scope]:visible');
                const notice=scope.locator('[data-query-modified]');
                await editor.fill('SELECT 42 AS Answer');
                await notice.waitFor();
                assert.equal(await notice.locator('pre').textContent(),text);
                await editor.fill(text);
                await notice.waitFor({state:'detached'});
                await editor.fill('SELECT 42 AS Answer');
                await scope.locator('[data-query-run]').click();
                await page.waitForFunction(()=>[...document.querySelectorAll('section[data-query-run-scope] .セル入力')].some(input=>input.value==='42'&&input.getClientRects().length));
                assert.equal(await notice.count(),0);
                console.log('SQL previous result identified and immediate button click returned 42');
            }
            if(language!=='SQL'){
                const button=page.locator('section[data-query-run-scope]:visible').getByRole('button',{name:'実行計画',exact:true});
                await button.waitFor({state:'visible'});
                const previous=await page.locator('section[data-query-run-scope]:visible .実行計画領域:visible').elementHandle();
                await button.click();
                try{
                    await previous.waitForElementState('hidden');
                }finally{await previous.dispose();}
                await page.locator('[data-plan-code-side="original"]:visible strong').filter({hasText:'最適化前C#'}).first().waitFor();
                await page.locator('[data-plan-code-side="selected"]:visible strong').filter({hasText:'最終コード'}).first().waitFor();
                const modes=page.locator('.計画表示切替:visible').first();
                if(language==='C#'){
                    const active=modes.locator('[data-表示方式][aria-pressed="true"]');
                    assert.equal(await active.getAttribute('data-表示方式'),'DAG');
                    const {verifyPlanRoundTrip}=await import('./ManagerPlanDisplay.mjs');
                    const plan=page.locator('.実行計画領域:visible').first();
                    const graph=plan.locator('.計画グラフ:visible').first();
                    const where=graph.locator('button[data-ノード-id^="expanded:"][aria-label^="Where"]').first();
                    await verifyPlanRoundTrip(plan,graph,where);
                    if(process.argv[4]==='plan-focus'){
                        const canvas=graph.locator('.計画グラフ画面');
                        await canvas.focus();
                        await page.keyboard.press('ArrowDown');
                        await canvas.locator('[data-ノード-id]:focus').waitFor();
                        const search=graph.locator('.計画グラフ検索 input');
                        await search.fill('Where');
                        await search.press('Enter');
                        await graph.locator('[data-検索一致=match]:is([aria-pressed=true],[data-選択中=true])').first().waitFor();
                        assert.ok(await search.evaluate(el=>el===document.activeElement));
                        await verifyModules([['execution-plan.js',modules.get('execution-plan.js')]]);
                        console.log('plan keyboard and search focus OK');
                        return;
                    }
                    const search=graph.locator('.計画グラフ検索 input');
                    await search.click();
                    await page.keyboard.type('Where');
                    assert.equal(await search.inputValue(),'Where');
                    await search.fill('');
                    await graph.locator('[data-graph-zoom-fit]').click();
                    console.log(language+' plan switched DAG / Tree / DAG');
                }else{
                    assert.equal(await modes.count(),0,'元の計画だけを持つ REL では実行計画の表示方式を切り替えない');
                }
                await verifyZoom(page.locator('.計画グラフ表示枠:visible').first(),'.計画グラフ画面');
                const before=await page.locator('[data-plan-code-side="original"]:visible [data-plan-code]').first().textContent();
                assert.match(before,/\.Where\(/);
                await writeFile(join(output,language+'-before.txt'),before);
                const selected=page.locator('[data-plan-code-side="selected"]:visible').first();
                if(language==='REL'){
                    assert.match(await selected.locator('[data-plan-code]').textContent(),/\.Select\(/);
                    await selected.getByRole('button',{name:'生成原文を見る',exact:true}).click();
                    await selected.getByText('RELの最適化を経てコンパイルに渡したC#',{exact:true}).waitFor();
                }
                const after=await selected.locator('[data-plan-code]').textContent();
                assert.ok(after.trim());
                await writeFile(join(output,language+'-after.txt'),after);
                if(language==='C#'){
                    const original=page.locator('[data-plan-code-side="original"]:visible').first();
                    const node=page.locator('button[data-ノード-id^="expanded:"][aria-label^="Where"]:visible').first();
                    await page.locator('.計画コード対:visible').first().screenshot({path:join(output,'comparison.png')});
                    await original.getByRole('button',{name:'入力を見る',exact:true}).click();
                    await original.getByRole('button',{name:'展開に戻る',exact:true}).waitFor();
                    const id=await node.getAttribute('data-ノード-id');
                    await node.click();
                    const mapped=original.locator('[data-plan-span-node="'+id+'"]');
                    await mapped.waitFor();
                    assert.ok(Number(await mapped.getAttribute('data-plan-span-length'))>0,'選択した Where に対応する範囲を表示する');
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
                if(language==='C#'){
                    const scope=page.locator('section[data-query-run-scope="editor"]:visible');
                    const measure=scope.getByRole('checkbox',{name:'計測あり',exact:true});
                    const error=scope.locator(':scope > p[role="status"]:not(.処理表示)');
                    const messages=[];
                    for(const measured of [false,true]){
                        await measure.setChecked(measured);
                        await editor.fill('new[]{2,0,1}.Where(x=>10/x>0).ToArray()');
                        const notice=scope.locator(':scope > [data-ui-sound-notice]');
                        const sequence=await notice.textContent();
                        await editor.press('Control+Enter');
                        await notice.filter({hasText:new RegExp('^'+(Number(sequence)+1)+'$')}).waitFor({state:'attached'});
                        assert.equal(await notice.getAttribute('data-ui-sound-notice'),'error');
                        messages.push(await error.innerText());
                    }
                    assert.ok(messages[0].length>0);
                    assert.equal(messages[1],messages[0]);
                    await checkSamplingReset(scope);
                    const sample=scope.getByRole('checkbox',{name:'結果出力の値をサンプル表示',exact:true});
                    await sample.check();
                    await editor.fill(text);
                    await error.waitFor({state:'detached'});
                    assert.equal(await sample.isChecked(),false,'別のクエリに採取指定を引き継がない');
                    await checkStageReplay(scope,editor);
                    await measure.uncheck();
                    console.log('C# measured and normal failures agree');
                    const directive=scope.locator('[data-diagnostic-jump]').filter({hasText:'QuerySyntax'});
                    await editor.fill('1\n#region sample\n#endregion');
                    await directive.waitFor({state:'attached'});
                    await editor.fill('"#region sample"');
                    await editor.press('Control+Enter');
                    await scope.locator('output').filter({hasText:'#region sample'}).waitFor();
                    assert.equal(await directive.count(),0);
                    await editor.fill(text);
                    await scope.locator('output').filter({hasText:'#region sample'}).waitFor({state:'detached'});
                    console.log('C# rejected trailing directive and ran the same text inside a string');
                    await editor.press('Control+End');
                    await editor.press('ArrowLeft');
                    const marks=scope.locator('.コード色表示 .コードシンボル');
                    await marks.nth(1).waitFor({state:'attached'});
                    assert.deepEqual(await marks.allTextContents(),['a','a']);
                    assert.equal(await scope.locator('.コード色表示 .キャレットのシンボル').count(),1);
                    await editor.press('Control+Home');
                    await marks.first().waitFor({state:'detached'});
                    console.log('C# highlighted both references and cleared them on the keyword');
                }
            }
        }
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
            // ビューは自動取得済みの行を持つ。クリック直後の有効状態では手動実行の完了を識別できない。
            const run=async (action,expected)=>{
                const notice=region.locator(':scope > [data-ui-sound-notice]');
                const next=Number((await notice.allTextContents())[0]??0)+1;
                await action();
                await notice.filter({hasText:new RegExp('^'+next+'$')}).waitFor({state:'attached'});
                assert.equal(await notice.getAttribute('data-ui-sound-notice'),expected);
                await region.locator('[data-query-run]:enabled').waitFor();
            };
            await run(()=>focus.press('Control+Enter'),'success');
            assert.equal(await page.evaluate(()=>window.clicks),1);
            const cells=region.locator('.セル入力:visible');
            await cells.first().waitFor();
            const values=await cells.evaluateAll(items=>items.map(el=>el.value));
            console.log(kind,'Ctrl+Enter',values);
            if(kind!=='function')assert.deepEqual(values.slice(0,3),['2','みかん','0']);
            else {
                // 顧客の注文は並び順を指定しない。注文と顧客の組を保って照合する。
                assert.equal(values.length,4);
                assert.deepEqual([values.slice(0,2),values.slice(2)].sort(([a],[b])=>Number(a)-Number(b)),[['10','1'],['11','1']]);
                await focus.fill('invalid-number');
                await run(()=>focus.press('Control+Enter'),'error');
                const error=region.locator(':scope > p[role="status"]:not(.処理表示)');
                await error.waitFor();
                assert.equal(await cells.count(),0,'引数エラーに前回の注文行を表示しない');
                await focus.fill('2');
                await run(()=>button.click(),'success');
                assert.deepEqual(await cells.evaluateAll(items=>items.map(el=>el.value)),['12','2']);
                assert.equal(await page.evaluate(()=>window.clicks),3);
                assert.equal(await error.count(),0);
                console.log('Function recovered after invalid argument');
                const measure=region.getByRole('checkbox',{name:'計測あり',exact:true});
                await measure.check();
                await checkSamplingReset(region);
                await measure.uncheck();
                assert.deepEqual(await cells.evaluateAll(items=>items.map(el=>el.value)),['12','2']);
            }
            assert.equal(await page.evaluate(()=>window.clicks),kind==='function'?3:1);
            await page.screenshot({path:join(output,kind+'.png')});
        }
        const openRelSource=async()=>{
            await page.getByText('RELサンプル',{exact:true}).first().click();
            await page.getByRole('tab',{name:'REL定義',exact:true}).click();
            const input=page.locator('[aria-label="下書きの rel"]:visible').first();
            await input.waitFor();
            return input;
        };
        const source=await openRelSource();
        await source.press('Control+Home');
        const original=await source.locator('.cm-line').first().textContent();
        const comment='// A\fB\u0085C\u2028D\u2029E';
        await page.keyboard.insertText(comment+'\n');
        await verifyRelationship();
        const returned=await openRelSource();
        await returned.press('Control+Home');
        assert.equal(await returned.locator('.cm-line').first().textContent(),comment);
        assert.equal(await returned.locator('.cm-line').nth(1).textContent(),original);
        await returned.press('Shift+End');
        await returned.press('Shift+ArrowRight');
        await returned.press('Delete');
        await page.waitForFunction(text=>[...document.querySelectorAll('[aria-label="下書きの rel"]')].some(el=>el.getClientRects().length&&el.querySelector('.cm-line')?.textContent===text),original);
        console.log('REL draft preserved during immediate navigation and restored');
        const {table}=await openDataGrid();
        const input=table.locator('.セル入力:visible').first();
        const newRows=table.locator('[data-grid-new]');
        assert.equal(await newRows.count(),0);
        await input.press('Control+Enter');
        await newRows.first().waitFor();
        assert.equal(await newRows.count(),1);
        const newCell=newRows.locator('.セル入力').first();
        await newCell.fill('');
        await page.keyboard.type('123456789');
        assert.equal(await newCell.inputValue(),'123456789');
        await page.screenshot({path:join(output,'grid.png')});
        console.log('Grid Ctrl+Enter added one unsaved row');
        await page.keyboard.press('Control+k');
        const palette=page.locator('[data-操作メニュー]');
        const commandSearch=palette.locator('.操作検索');
        await commandSearch.click();
        await page.keyboard.type('Manager');
        assert.equal(await commandSearch.inputValue(),'Manager');
        await commandSearch.fill('一覧を更新');
        await palette.getByRole('menuitem',{name:'一覧を更新',exact:true}).click();
        await palette.waitFor({state:'hidden'});
        await page.locator('[data-操作結果]').filter({hasText:/^接続済み$/}).waitFor({state:'attached'});
        assert.equal(await page.locator('[data-文書対象="入力行"]:visible [data-grid-new]').count(),1);
        assert.equal(await newCell.inputValue(),'123456789');
        console.log('Catalog refresh preserved the active table and its unsaved row');
        await verifyModules(modules);
        console.log('Editor modules match the worktree');
        await verifyDraftConflict(context);
        console.log('Manager accepted');
    }catch(error){
        if(second&&!second.isClosed())await second.screenshot({path:join(output,'second-failure.png')});
        if(page){
            console.log('Plan selection',await page.locator('[data-ノード-id][aria-pressed=true], [data-plan-span-node]').evaluateAll(items=>items.map(item=>[item.getAttribute('data-ノード-id'),item.getAttribute('data-plan-span-node'),item.getAttribute('aria-label')])));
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
    async function verifyDraftConflict(context){
        const draftName='Review'+require('node:crypto').randomUUID().replaceAll('-','').slice(0,12);
        await page.getByRole('button',{name:'データベースを追加',exact:true}).click();
        const create=page.getByRole('textbox',{name:'新しいデータベース名'});
        await create.fill(draftName);
        await create.press('Enter');
        const saveDraft=async(view,revision)=>{
            await view.getByRole('button',{name:'下書きを保管',exact:true}).click();
            await view.locator('[data-操作結果]').filter({hasText:'下書きを保管しました · r'+revision}).waitFor({state:'attached'});
        };
        const created=page.locator('.DB一覧 [data-対象-id^="db:db-"]').filter({has:page.locator('.対象名[title="'+draftName+'"]')});
        const draftId=await created.getAttribute('data-対象-id');
        assert.match(draftId,/^db:db-[0-9a-f]{32}$/);
        await saveDraft(page,1);
        // 復元済みのタブを選び直すと初回読込の待ち時間を検出できない。
        const clock='manager-stopwatch[data-clock-key="validate"]';
        let sequence;
        if(draftOpen)context=await browser.newContext({storageState:{cookies:await context.cookies(),origins:[]}});
        second=await context.newPage();
        second.setDefaultTimeout(20000);
        await second.goto(page.url());
        const row=second.locator('[data-対象-id="'+draftId+'"]');
        await row.waitFor();
        if(draftOpen){
            const {readdir}=require('node:fs/promises');
            await page.getByText('下書きを検証中…',{exact:true}).waitFor();
            await second.exposeFunction('sdkBuildActive',async()=>{
                const folder=join(store,'Temp','sdk-drafts');
                try{
                    for(const entry of await readdir(folder)){
                        if(!/^build-[a-f0-9]{32}$/.test(entry))continue;
                        const owner=JSON.parse(await readFile(join(folder,entry,'workspace-owner.json'),'utf8'));
                        if(owner.Sdk)return true;
                    }
                }catch(error){if(error.code!=='ENOENT')throw error;}
                return false;
            });
            await second.waitForFunction(()=>window.sdkBuildActive());
            sequence=await page.locator(clock).getAttribute('data-clock-sequence');
            assert.match(sequence,/^\d+$/);
            assert.equal(await second.locator('[data-manager-clock-action="apply:'+draftId.slice(3)+'"]').count(),0);
        }
        const started=performance.now();
        if(publishedOpen){
            const definition=second.getByRole('tab',{name:'REL定義',exact:true});
            assert.equal(await definition.count(),0);
            await second.getByText('RELサンプル',{exact:true}).first().click();
            await definition.waitFor();
            console.log('Published open ms',performance.now()-started);
            const restarted=page.locator(clock+':not([data-clock-sequence="'+sequence+'"])');
            await restarted.waitFor({state:'attached'});
            const next=await restarted.getAttribute('data-clock-sequence');
            console.log('Validation sequence',sequence,next);
            assert.equal(Number(next),Number(sequence)+1);
            console.log('Published database opened with one validation restart');
            return;
        }
        await row.locator('.対象名[title="'+draftName+'"]').click();
        await second.getByRole('button',{name:'下書きを保管',exact:true}).waitFor();
        await second.locator('[data-manager-clock-action="apply:'+draftId.slice(3)+'"]').waitFor();
        console.log('Draft open ms',performance.now()-started);
        if(sequence){
            await page.locator(clock+':not([data-clock-sequence="'+sequence+'"])').waitFor({state:'attached'});
            console.log('Validation restarted after opening the draft');
        }
        const renameDraft=async(view,target,suffix)=>{
            const rename=view.getByRole('textbox',{name:'データベース名を変更'});
            // 途中の描画で末尾の文字が消えたり、別の要素にフォーカスが移ったりしないことを調べる。
            const typeName=async()=>{
                await target.locator('.対象名[title="'+draftName+'"]').dblclick();
                await rename.press('End');
                await view.keyboard.type(suffix);
                assert.equal(await rename.inputValue(),draftName+suffix);
            };
            await typeName();
            await view.keyboard.press('Escape');
            await rename.waitFor({state:'detached'});
            await typeName();
            await view.keyboard.press('Enter');
            try{
                await view.locator('[data-対象-id="'+draftId+'"] .対象名[title="'+draftName+suffix+'"]').waitFor();
            }catch(error){
                console.log('Rename state',await rename.evaluateAll(inputs=>inputs.map(input=>({
                    focused:document.activeElement===input,disabled:input.disabled,
                    revision:input.parentElement.dataset.treeEditRevision,
                    changed:input.value!==input.dataset.treeOriginalName
                }))));
                throw error;
            }
        };
        await renameDraft(page,created,'Local');
        await renameDraft(second,row,'Other');
        await saveDraft(second,2);
        console.log('Second Manager stored the renamed draft');
        const discard='[data-manager-clock-action="delete-draft:'+draftId+'"]';
        await page.locator('[data-対象-id="'+draftId+'"]').hover();
        let earlyConfirm=false;
        const rejectDiscard=async dialog=>{earlyConfirm=true;await dialog.dismiss();};
        page.on('dialog',rejectDiscard);
        await page.locator(discard).click();
        await page.locator('[data-操作結果]').filter({hasText:'差分を確認してください'}).waitFor({state:'attached'});
        page.off('dialog',rejectDiscard);
        assert.equal(earlyConfirm,false);
        const choices=page.getByRole('group',{name:'下書きの競合'});
        assert.deepEqual(await choices.locator('code').allTextContents(),[draftName+'Other',draftName+'Local']);
        const toolbar=await choices.boundingBox();
        const comparison=await page.locator('.変更比較:visible .変更ソース表示:visible').first().boundingBox();
        assert.ok(toolbar&&comparison&&toolbar.y+toolbar.height<=comparison.y);
        const sides=page.locator('.変更比較:visible .cm-content');
        await sides.nth(0).locator('.cm-line').filter({hasText:'namespace '+draftName+'Other'}).waitFor();
        await sides.nth(1).locator('.cm-line').filter({hasText:'namespace '+draftName+'Local'}).waitFor();
        await page.screenshot({path:join(output,'draft-conflict.png')});
        await page.getByRole('button',{name:'保管済みを使う',exact:true}).click();
        await page.getByRole('button',{name:'保管済みを使う',exact:true}).waitFor({state:'hidden'});
        await page.locator('[data-対象-id="'+draftId+'"] .対象名[title="'+draftName+'Other"]').waitFor();
        await row.hover();
        second.once('dialog',async dialog=>{
            if(dialog.type()==='confirm'&&dialog.message().includes(draftName+'Other'))await dialog.accept();
            else await dialog.dismiss();
        });
        await second.locator(discard).click();
        await row.waitFor({state:'detached'});
        await second.close();
        console.log('Stale discard required review and only the confirmed draft was removed');
    }
})().catch(error=>{console.error(error);process.exitCode=1;});

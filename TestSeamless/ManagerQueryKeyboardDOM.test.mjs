import test from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {createServer} from 'node:http';
import {readFile} from 'node:fs/promises';
const entry=process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY;
const executablePath=process.env.SEAMLESS_TEST_CHROME_EXECUTABLE;
if(!entry||!executablePath) throw new Error('Explicit Playwright and Edge paths are required.');
const {chromium}=createRequire(entry)(entry);
const assets=new URL('../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/',import.meta.url);
test('query keyboard routing, SQL completion, and IME',async()=>{
    const server=createServer(async(request,response)=>{
        if(request.url==='/'){
            response.setHeader('Content-Type','text/html; charset=utf-8');
            response.end('<main><section data-query-run-scope data-sql-completion-scope="db:1"><div class="コード操作枠"><textarea></textarea></div><button data-query-run>Run</button><div class="結果グリッド領域"><input></div></section></main>');
            return;
        }
        const name=request.url.slice(1);
        if(!/^[a-z-]+\.js$/.test(name)){response.writeHead(404).end();return;}
        try{
            const source=await readFile(new URL(name,assets));
            response.writeHead(200,{'Content-Type':'text/javascript; charset=utf-8'}).end(source);
        }catch{response.writeHead(404).end();}
    });
    await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
    let browser;
    try{
        browser=await chromium.launch({executablePath,headless:true,args:['--no-first-run','--disable-background-networking']});
        const page=await browser.newPage();
        await page.goto('http://127.0.0.1:'+server.address().port);
        await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const completion=await import('/code-completion.js');
            const root=document.querySelector('main');
            const editor=root.querySelector('textarea');
            const receiver={invokeMethodAsync:async()=>({start:0,end:editor.value.length,items:[
                {name:'SELECT',text:'SELECT'}, {name:'SELECT DISTINCT',text:'SELECT DISTINCT'}
            ]})};
            completion.SQL補完を初期化(editor,receiver);
            interaction.初期化(root,receiver);
            window.executed=[];
            root.querySelector('[data-query-run]').onclick=()=>window.executed.push(editor.value);
        });
        const editor=page.locator('textarea');
        await editor.pressSequentially('sel');
        await page.getByRole('option',{name:'SELECT',exact:true}).waitFor();
        await editor.press('ArrowDown');
        await editor.press('Tab');
        assert.equal(await editor.inputValue(),'SELECT DISTINCT');
        await editor.press('Control+Space');
        await page.getByRole('option',{name:'SELECT',exact:true}).waitFor();
        await editor.press('Control+Enter');
        assert.deepEqual(await page.evaluate(()=>window.executed),['SELECT DISTINCT']);
        await editor.evaluate(el=>{
            const run=()=>el.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',ctrlKey:true,cancelable:true,bubbles:true}));
            run();run();
        });
        assert.deepEqual(await page.evaluate(()=>window.executed.splice(1)),['SELECT DISTINCT']);
        await editor.evaluate(el=>{
            el.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',ctrlKey:true,cancelable:true,bubbles:true}));
            el.closest('section').dataset.sqlCompletionScope='other:1';
        });
        assert.deepEqual(await page.evaluate(()=>window.executed),['SELECT DISTINCT']);
        await editor.dispatchEvent('compositionstart');
        await editor.press('Control+Enter');
        await editor.dispatchEvent('compositionend',{data:'在'});
        await editor.press('Escape');
        await page.locator('.結果グリッド領域 input').press('Control+Enter');
        assert.deepEqual(await page.evaluate(()=>window.executed),['SELECT DISTINCT']);
        await editor.focus();
        // Windows のネイティブ入力では、キー名があっても scan code が空の場合がある。
        await editor.dispatchEvent('keydown',{key:' ',code:'',ctrlKey:true,bubbles:true,cancelable:true});
        await page.getByRole('option',{name:'SELECT',exact:true}).waitFor();
        await page.locator('[data-sql-completion-scope]').evaluate(node=>{node.dataset.sqlCompletionScope='db:2';});
        await page.getByRole('listbox').waitFor({state:'hidden'});
    }finally{
        await browser?.close();
        await new Promise(resolve=>server.close(resolve));
    }
});

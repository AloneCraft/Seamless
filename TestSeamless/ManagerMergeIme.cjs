// 比較エディター本体を隔離ブラウザーで動かし、編集応答と再描画の順序だけを制御する。
// Windows の日本語 IME の実機試験は別途行う。
const assert=require('node:assert/strict');
const {resolve}=require('node:path');
const {chromium}=require(process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY);
const script=resolve(process.argv[2]??'Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/source-merge.js');

async function verify(){
    const browser=await chromium.launch({headless:true,executablePath:process.env.SEAMLESS_TEST_CHROME_EXECUTABLE});
    try{
        const page=await browser.newPage();
        page.setDefaultTimeout(7000);
        const errors=[];
        page.on('pageerror',e=>errors.push(e.message));
        await page.route('**/*',route=>route.request().url()==='https://manager.invalid/source-merge.js'
            ?route.fulfill({path:script,contentType:'text/javascript'})
            :route.fulfill({contentType:'text/html;charset=utf-8',body:'<section class="比較ソース"><div class="比較スクロール"><div class="比較エディター"></div></div></section>'}));
        await page.goto('https://manager.invalid/');
        await page.evaluate(async()=>{
            const {mount}=await import('./source-merge.js');
            const requests=[],completions=[];
            const editor=mount(document.querySelector('section'),document.querySelector('.比較エディター'),{
                async invokeMethodAsync(method,file,version,value){
                    if(method==='EditV'){
                        requests.push({version,changes:value});
                        if(requests.length===1)return new Promise(resolve=>window.accept=resolve);
                        return true;
                    }
                    if(method==='CompleteV'){
                        completions.push(version);
                        return {start:2,length:value-2,items:[{kind:'Property',insertText:'在庫切れ商品',displayText:'在庫切れ商品'}]};
                    }
                    return null;
                }
            });
            function draw(version,text){
                editor.update('Draft.cs','q.',text,[[0,text.length]],false,false,null,null,false,version);
            }
            draw(1,'q.');
            window.probe={editor,draw,requests,completions};
        });
        const input=page.locator('.cm-content[aria-label="下書きのC#"]');
        await input.focus();
        await input.press('End');
        await page.keyboard.insertText('商品');
        await page.evaluate(async()=>{
            const {editor,draw}=window.probe;
            const flush=editor.flush();
            draw(1,'q.');
            window.accept(true);
            await flush;
        });
        assert.equal(await input.innerText(),'q.商品','受理した本文を保留中の古い通知で巻き戻さない');
        await page.evaluate(()=>window.probe.draw(1,'q.'));
        assert.equal(await input.innerText(),'q.商品','応答後の遅い通知でも巻き戻さない');
        await page.evaluate(()=>window.probe.draw(3,'q.在庫'));
        assert.equal(await input.innerText(),'q.在庫','新しい版は反映する');
        await page.evaluate(()=>window.probe.editor.flush());
        assert.equal(await page.evaluate(()=>window.probe.requests.length),1,'外部からの更新は再送しない');

        await input.press('End');
        await input.press('Shift+Home');
        await page.keyboard.insertText('q.');
        const ime=await page.context().newCDPSession(page);
        for(const text of ['ざいこぎれ','在庫切れ']){
            await ime.send('Input.imeSetComposition',{text,selectionStart:text.length,selectionEnd:text.length});
        }
        await ime.send('Input.insertText',{text:'在庫切れ'});
        const option=page.locator('.cm-tooltip-autocomplete [role=option]').first();
        await option.waitFor();
        assert.match(await option.innerText(),/^在庫切れ商品/);
        assert.equal(await input.innerText(),'q.在庫切れ');
        await option.click();
        assert.equal(await input.innerText(),'q.在庫切れ商品');
        await page.evaluate(()=>window.probe.editor.flush());
        // 比較欄の行はLFで区切る。文字列リテラル中の区切り文字はそのまま送る。
        const literal='@"A\fB\u0085C\u2028D\u2029E"';
        await input.press('Control+End');
        await page.keyboard.insertText(literal);
        await page.evaluate(()=>window.probe.editor.flush());
        assert.equal(await page.evaluate(()=>window.probe.requests.at(-1).changes.at(-1).insert),literal);
        assert.equal(await input.locator('.cm-line').count(),1);
        await page.evaluate(()=>window.probe.draw(99,'event Action 完了 /*通知*/; void 処理 /*呼出*/ (int 値) {}'));
        assert.deepEqual(await input.locator('.event,.function').allTextContents(),['完了','処理']);
        await page.evaluate(()=>window.probe.draw(100,'    x'));
        await input.press('Control+Home');
        await input.press('ArrowRight');
        await input.press('Control+/');
        assert.equal(await input.innerText(),'    // x');
        await page.keyboard.insertText('a');
        assert.equal(await input.innerText(),' a   // x');
        assert.deepEqual(errors,[]);
        console.log('Manager merge IME passed');
    }finally{
        await browser.close();
    }
}
verify().catch(error=>{console.error(error);process.exitCode=1;});

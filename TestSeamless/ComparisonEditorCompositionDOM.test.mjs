import test from "node:test";
import assert from "node:assert/strict";
import {createRequire} from "node:module";
import {readFile} from "node:fs/promises";

const entry=process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY;
const executablePath=process.env.SEAMLESS_TEST_CHROME_EXECUTABLE;
if(!entry||!executablePath)throw new Error("Explicit owned Playwright and browser paths are required.");
const {chromium}=createRequire(entry)(entry);
const assets=new URL("../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/",import.meta.url);
const bundle=await readFile(new URL("source-merge.js",assets),"utf8");
const css=await readFile(new URL("manager.css",assets),"utf8");

// Chromium の変換イベントと編集差分を検証する。Windows の日本語 IME 実機確認は別に行う。
test("Comparison keeps the final character through deletion, composition, completion and reloading",async()=>{
    const browser=await chromium.launch({executablePath,headless:true,args:["--no-first-run","--disable-extensions"]});
    try{
        const page=await browser.newPage();
        const start=Date.now();
        await page.clock.setFixedTime(start);
        const cdp=await page.context().newCDPSession(page);
        const errors=[];
        page.on("pageerror",error=>errors.push(error.message));
        await page.setContent(`<style>${css}</style><section id="root" class="変更ソース表示 比較ソース"><div class="比較スクロール"><div class="比較内側"><div id="editor" class="比較エディター"></div></div></div></section>`);
        await page.evaluate(async script=>{
            const {mount}=await import(script);
            const original="q.在庫切;";
            const file="Query.cs";
            window.saved={text:original,version:1};
            window.events=[];
            for(const name of ["compositionstart","compositionupdate","compositionend"]){
                document.addEventListener(name,event=>window.events.push([name,event.data]));
            }
            const bridge={async invokeMethodAsync(method,path,version,arg){
                const saved=window.saved;
                if(path!==file||version!==saved.version)return null;
                if(method==="EditV"){
                    for(const {from,to,insert} of arg.slice().reverse()){
                        saved.text=saved.text.slice(0,from)+insert+saved.text.slice(to);
                    }
                    saved.version++;
                    return true;
                }
                if(method==="CompleteV"&&saved.text.slice(0,arg)==="q.在庫切れ"){
                    return {start:2,length:arg-2,items:[{insertText:"在庫切れ商品",displayText:"在庫切れ商品",kind:"Property"}]};
                }
                return null;
            }};
            window.reopen=()=>{
                window.fixture?.dispose();
                window.fixture=mount(document.querySelector("#root"),document.querySelector("#editor"),bridge);
                const {text,version}=window.saved;
                window.fixture.update(file,original,text,[[0,text.length]],false,false,null,null,false,version);
            };
            window.reopen();
        },"data:text/javascript;base64,"+Buffer.from(bundle).toString("base64"));
        const draft=page.getByLabel("下書きのC#",{exact:true});
        const line=draft.locator(".cm-line");
        await draft.focus();
        await page.keyboard.press("End");
        await page.keyboard.press("ArrowLeft");
        await page.keyboard.press("Backspace");
        for(const text of ["きれ","切れ"]){
            await cdp.send("Input.imeSetComposition",{text,selectionStart:text.length,selectionEnd:text.length});
        }
        await cdp.send("Input.insertText",{text:"切れ"});
        await page.waitForFunction(()=>window.events.some(([name])=>name==="compositionend"));
        await page.evaluate(()=>window.fixture.flush());
        assert.equal(await line.textContent(),"q.在庫切れ;");
        assert.equal(await page.evaluate(()=>window.saved.text),"q.在庫切れ;");
        const candidate=page.locator(".cm-completionLabel").filter({hasText:"在庫切れ商品"});
        // 変換確定で自動表示された候補と、手動で再度要求した候補を区別する。
        await candidate.waitFor();
        await page.keyboard.press("Escape");
        await candidate.waitFor({state:"detached"});
        await page.keyboard.press("Control+Space");
        await candidate.waitFor();
        // CodeMirror の interactionDelay 中は Tab で確定できない。仮想時計で受付開始時刻に合わせる。
        await page.clock.setFixedTime(start+75);
        await page.keyboard.press("Tab");
        await page.waitForFunction(()=>window.saved.text==="q.在庫切れ商品;");
        await page.evaluate(async()=>{await window.fixture.flush();window.reopen();});
        assert.equal(await line.textContent(),"q.在庫切れ商品;");
        assert.deepEqual(errors,[]);
        await page.evaluate(()=>window.fixture.dispose());
    }finally{
        await browser.close();
    }
});

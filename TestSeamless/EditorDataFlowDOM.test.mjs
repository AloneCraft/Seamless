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

test("比較エディターは操作中の欄だけで同じシンボルを強調する",async()=>{
    const browser=await chromium.launch({executablePath,headless:true,args:["--no-first-run","--disable-extensions"]});
    try{
        const page=await browser.newPage({viewport:{width:1200,height:800},reducedMotion:"no-preference"});
        const errors=[];
        page.on("pageerror",error=>errors.push(error.message));
        await page.setContent(`<style>${css}</style><section id="root" class="変更ソース表示 比較ソース"><div class="比較スクロール"><div class="比較内側"><div id="editor" class="比較エディター"></div></div></div></section>`);
        await page.evaluate(async script=>{
            const {mount}=await import(script);
            const before="int x = 1;\nUse(x);";
            const after="int count = 2;\nUse(count);";
            const file="Example.cs";
            const bridge={async invokeMethodAsync(method,path,version,position,draft){
                if(method!=="SymbolsV"||path!==file||version!==1)return null;
                const name=draft?"count":"x";
                const source=draft?after:before;
                const ranges=[4,source.lastIndexOf(name)].map(from=>({from,to:from+name.length}));
                const active=ranges.find(range=>range.from<=position&&position<range.to);
                return active?{active,ranges}:null;
            }};
            window.fixture=mount(document.querySelector("#root"),document.querySelector("#editor"),bridge);
            window.fixture.update(file,before,after,[[0,after.length]],false,false,null,null,false,1);
        },"data:text/javascript;base64,"+Buffer.from(bundle).toString("base64"));
        const panes=page.locator(".cm-editor");
        assert.equal(await panes.count(),2);
        for(const [side,name] of [[0,"x"],[1,"count"]]){
            const pane=panes.nth(side);
            await pane.locator(".cm-content").focus();
            for(let i=0;i<4;i++)await page.keyboard.press("ArrowRight");
            await pane.locator(".参照先のシンボル").waitFor();
            assert.equal(await pane.locator(".キャレットのシンボル").innerText(),name);
            assert.equal(await pane.locator(".参照先のシンボル").innerText(),name);
            assert.equal(await panes.nth(1-side).locator(".コードシンボル").count(),0);
        }
        const reference=page.locator(".参照先のシンボル");
        assert.equal(await reference.evaluate(el=>getComputedStyle(el).animationIterationCount),"infinite");
        await page.emulateMedia({reducedMotion:"reduce"});
        assert.equal(await reference.evaluate(el=>getComputedStyle(el).animationName),"none");
        await page.keyboard.press("Home");
        await page.locator(".コードシンボル").first().waitFor({state:"detached"});
        assert.deepEqual(errors,[]);
        await page.evaluate(()=>window.fixture.dispose());
    }finally{
        await browser.close();
    }
});

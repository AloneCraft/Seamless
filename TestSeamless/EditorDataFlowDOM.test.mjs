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

test("The comparison editor draws both panes and repeats the selected flow",async()=>{
    const browser=await chromium.launch({executablePath,headless:true,args:["--no-first-run","--disable-extensions"]});
    try{
        const page=await browser.newPage({viewport:{width:1200,height:800}});
        const errors=[];
        page.on("pageerror",error=>errors.push(error.message));
        await page.setContent(`<style>${css}</style><section id="root"><div class="比較スクロール"><div class="比較内側"><div id="editor" class="比較エディター"></div></div></div></section>`);
        await page.evaluate(async script=>{
            const {mount}=await import(script);
            const before="int x = 1;\nUse(x);";
            const after="int count = 2;\nUse(count);";
            const file="Example.cs";
            const bridge={async invokeMethodAsync(method,_file,source){
                if(method!=="Flow")return null;
                const name=source===before?"x":"count";
                const point=(start,line)=>({開始:start,長さ:name.length,パス:file,元行:line,元位置:start});
                return [{元:point(4,1),先:point(source.lastIndexOf(name),2),候補か:true,参照か:true,理由:"候補の理由"}];
            }};
            window.fixture=mount(document.querySelector("#root"),document.querySelector("#editor"),bridge);
            window.fixture.update(file,before,after,[[0,after.length]],false,false);
        },"data:text/javascript;base64,"+Buffer.from(bundle).toString("base64"));
        await page.waitForFunction(()=>document.querySelectorAll(".cm-editor svg path[stroke-dasharray]").length===4);
        const actual=await page.locator(".cm-editor svg path[stroke-dasharray]").evaluateAll(paths=>paths.map(path=>path.getAttribute("d")));
        assert.notEqual(actual[0],actual[1],"the double line uses two distinct paths");
        await page.evaluate(()=>window.fixture.goToFlow("int count = 2;\nUse(".length,true));
        await page.waitForFunction(()=>document.querySelectorAll("animateMotion[repeatCount=indefinite]").length===2);
        await page.locator("select").selectOption("off");
        await page.waitForFunction(()=>document.querySelectorAll(".cm-editor svg path[stroke-dasharray]").length===0);
        await page.locator("select").selectOption("all");
        await page.waitForFunction(()=>document.querySelectorAll(".cm-editor svg path[stroke-dasharray]").length===4);
        assert.deepEqual(errors,[]);
        await page.evaluate(()=>window.fixture.dispose());
    }finally{
        await browser.close();
    }
});

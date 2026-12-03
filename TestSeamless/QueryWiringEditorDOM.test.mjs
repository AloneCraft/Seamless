import test from "node:test";
import assert from "node:assert/strict";
import {createRequire} from "node:module";
import {readFile} from "node:fs/promises";

const entry=process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY;
const executablePath=process.env.SEAMLESS_TEST_CHROME_EXECUTABLE;
if(!entry||!executablePath)throw new Error("Explicit owned Playwright and browser paths are required.");
const {chromium}=createRequire(entry)(entry);
const assets=new URL("../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/",import.meta.url);
const moduleUrl=source=>"data:text/javascript;base64,"+Buffer.from(source).toString("base64");
const inputScript=moduleUrl(await readFile(new URL("editor-input.js",assets),"utf8"));
const editorScript=moduleUrl((await readFile(new URL("interaction.js",assets),"utf8")).replace("./editor-input.js",inputScript));

test("A wiring edit keeps adjacent source and is undone and redone as one editor action",async()=>{
    const browser=await chromium.launch({executablePath,headless:true,args:["--no-first-run","--disable-extensions"]});
    try{
        const page=await browser.newPage();
        const initial="q.Rows.Where(row =>\r\n    row.Value > 2) // 保持";
        const original=initial.replaceAll("\r\n","\n");
        const changed=original.replace("2","7");
        await page.setContent('<div id="editor"><div><pre id="numbers">1\n2</pre></div><pre id="colors"><code></code></pre><textarea></textarea></div>');
        await page.evaluate(async ({script,original})=>{
            const root=document.querySelector("#editor");
            const input=root.querySelector("textarea");
            input.value=original;
            const {コード表示を初期化}=await import(script);
            window.queryEditor=コード表示を初期化(root,input,root.querySelector("#colors"),root.querySelector("#numbers"));
            window.edits=[];
            input.addEventListener("input",event=>window.edits.push(event.inputType));
        },{script:editorScript,original});
        const input=page.locator("textarea");
        const replace=value=>page.evaluate(({initial,value})=>window.queryEditor.replace(initial,initial.indexOf("2"),1,value),{initial,value});
        assert.equal(await replace("7"),true);
        assert.equal(await input.inputValue(),changed);
        assert.equal(await replace("9"),false);
        assert.equal(await input.inputValue(),changed);
        await input.press("Control+z");
        assert.equal(await input.inputValue(),original);
        await input.press("Control+y");
        assert.equal(await input.inputValue(),changed);
        assert.deepEqual(await page.evaluate(()=>window.edits),["insertReplacementText","historyUndo","historyRedo"]);
    }finally{
        await browser.close();
    }
});

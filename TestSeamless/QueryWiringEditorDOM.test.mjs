import test from "node:test";
import assert from "node:assert/strict";
import { loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
test("A wiring edit keeps adjacent source and is undone and redone as one editor action",async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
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
        },{script:"/interaction.js",original});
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
        await page.evaluate(async()=>{
            const {初期化}=await import("/code-completion.js");
            const input=document.querySelector("textarea");
            window.requests=[];
            window.completion=初期化(document.querySelector("#editor"),input,{async invokeMethodAsync(method,position,source){
                if(method==="補完要求Async")window.requests.push(source);
                return null;
            }});
        });
        await input.dispatchEvent("compositionstart");
        await input.press("Control+Space");
        assert.deepEqual(await page.evaluate(()=>window.requests),[]);
        await input.blur();
        await input.fill("    x;");
        await input.press("Control+Space");
        assert.deepEqual(await page.evaluate(()=>window.requests),["    x;"]);
        await input.press("Control+End");
        await input.press("Enter");
        assert.equal(await input.inputValue(),"    x;\n    ");
        await input.press("Control+z");
        assert.equal(await input.inputValue(),"    x;");
        await page.evaluate(()=>{window.completion.dispose();window.queryEditor.dispose();});
    }finally{
        await page.close();
    }
});

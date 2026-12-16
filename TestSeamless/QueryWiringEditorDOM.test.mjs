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
        const mixed="先頭\r\n😀\r\nold\r\ntext\r末尾";
        await input.fill(mixed);
        assert.equal(await page.evaluate(text=>window.queryEditor.replace(text,text.indexOf("old"),"old\r\ntext".length,"新\r\n値"),mixed),true);
        assert.equal(await input.inputValue(),"先頭\n😀\n新\n値\n末尾");
        await input.press("Control+z");
        assert.equal(await input.inputValue(),"先頭\n😀\nold\ntext\n末尾");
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

for(const limit of ['文字数','通信容量']){
    test('配線図の置換が'+limit+'を超えたら本文と選択を保ち、上限内で再試行できる',async()=>{
        const page=await newPage();
        try{
            await loadEditorPage(page);
            await page.setContent('<small data-code-input-limit hidden>入力上限</small><div id="editor"><div><pre id="numbers"></pre></div><pre id="colors"><code></code></pre><textarea>q.Rows</textarea></div>');
            const actual=await page.evaluate(async limit=>{
                const {コード表示を初期化}=await import('/interaction.js');
                const input=document.querySelector('textarea');
                const status=document.querySelector('small');
                if(limit==='文字数')input.maxLength=7;
                input.dataset.maxBytes=String(1024+(limit==='通信容量'?10:100));
                const editor=コード表示を初期化(input.parentElement,input,document.querySelector('#colors'),document.querySelector('#numbers'));
                input.focus();
                input.setSelectionRange(0,1,'backward');
                let edits=0;
                input.addEventListener('input',()=>edits++);
                const apply=text=>[editor.replace('q.Rows',2,4,text),input.value,input.selectionStart,input.selectionEnd,input.selectionDirection,edits,status.hidden];
                const rejected=apply(limit==='文字数'?'Orders':'表情報');
                const accepted=apply(limit==='文字数'?'Items':'表名');
                document.execCommand('undo');
                editor.dispose();
                return [rejected,accepted.slice(0,2),accepted.slice(-2),input.value];
            },limit);
            assert.deepEqual(actual,[[false,'q.Rows',0,1,'backward',0,false],[true,limit==='文字数'?'q.Items':'q.表名'],[1,true],'q.Rows']);
        }finally{await page.close();}
    });
}

test('上限に届いたコードでは括弧の片側やコメントだけを残さない',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent('<small data-code-input-limit hidden>入力上限</small><div id="editor"><div><pre id="numbers"></pre></div><pre id="colors"><code></code></pre><textarea data-max-bytes="1032">abc </textarea></div>');
        await page.evaluate(async()=>{
            const {コード表示を初期化}=await import('/interaction.js');
            const {初期化}=await import('/code-completion.js');
            const input=document.querySelector('textarea');
            window.view=コード表示を初期化(input.parentElement,input,document.querySelector('#colors'),document.querySelector('#numbers'));
            window.completion=初期化(input.parentElement,input,{async invokeMethodAsync(){return null;}},'error');
        });
        const input=page.locator('textarea');
        await input.press('Control+End');
        await input.press('Control+/');
        assert.equal(await input.inputValue(),'abc ');
        await input.evaluate(el=>el.dataset.maxBytes='1031');
        await page.keyboard.insertText('(');
        assert.equal(await input.inputValue(),'abc ');
        await page.keyboard.insertText('x');
        assert.equal(await input.inputValue(),'abc x');
        await page.keyboard.insertText('y');
        assert.equal(await input.inputValue(),'abc x');
        await input.press('Enter');
        assert.equal(await input.inputValue(),'abc x');
        await input.fill('abc()');
        await input.evaluate(el=>el.setSelectionRange(4,4));
        await page.keyboard.insertText(')');
        assert.deepEqual(await input.evaluate(el=>[el.value,el.selectionStart]),['abc()',5]);
        await page.evaluate(()=>{window.completion.dispose();window.view.dispose();});
    }finally{await page.close();}
});

for(const state of ['変換中','読み取り専用','破棄済み','フォーカス時の再読込']){
    test('配線図の応答で編集中の本文を上書きしない '+state,async()=>{
        const page=await newPage();
        try{
            await loadEditorPage(page);
            await page.setContent('<button>適用</button><div id="editor"><div><pre id="numbers"></pre></div><pre id="colors"><code></code></pre><textarea>q.Rows</textarea></div>');
            const actual=await page.evaluate(async state=>{
                const {コード表示を初期化}=await import('/interaction.js');
                const input=document.querySelector('textarea');
                const editor=コード表示を初期化(input.parentElement,input,document.querySelector('#colors'),document.querySelector('#numbers'));
                let edits=0;
                input.addEventListener('input',()=>edits++);
                document.querySelector('button').focus();
                if(state==='変換中'){
                    input.focus();
                    input.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
                }
                if(state==='読み取り専用')input.readOnly=true;
                if(state==='破棄済み')editor.dispose();
                if(state==='フォーカス時の再読込')input.addEventListener('focus',()=>{input.value='q.Other';},{once:true});
                const applied=editor.replace('q.Rows',2,4,'Items');
                if(state!=='破棄済み')editor.dispose();
                return [applied,input.value,edits,document.activeElement.tagName];
            },state);
            const reload=state==='フォーカス時の再読込';
            assert.deepEqual(actual,[false,reload?'q.Other':'q.Rows',0,state==='変換中'||reload?'TEXTAREA':'BUTTON']);
        }finally{await page.close();}
    });
}

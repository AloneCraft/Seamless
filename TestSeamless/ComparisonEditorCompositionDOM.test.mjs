import { assets, managerTestPages } from './ManagerEditorAssets.mjs';
import test from "node:test";
import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";

const newPage = managerTestPages();
const bundle=await readFile(new URL("source-merge.js",assets),"utf8");
const css=await readFile(new URL("manager.css",assets),"utf8");

// Chromium の変換イベントと編集差分を検証する。Windows の日本語 IME 実機確認は別に行う。
test("Comparison keeps the final character through deletion, composition, completion and reloading",async()=>{
    const page=await newPage();
    try{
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
        await draft.focus();
        await page.keyboard.press("Control+End");
        await page.keyboard.press("Enter");
        await page.evaluate(()=>window.fixture.flush());
        assert.equal(await page.evaluate(()=>window.saved.text),"q.在庫切れ商品;\n");
        assert.equal(await line.count(),2);
        await cdp.send("Input.insertText",{text:"\t  "});
        await page.keyboard.press("Backspace");
        await page.evaluate(()=>window.fixture.flush());
        assert.equal(await page.evaluate(()=>window.saved.text),"q.在庫切れ商品;\n\t");
        assert.deepEqual(errors,[]);
        await page.evaluate(()=>window.fixture.dispose());
    }finally{
        await page.close();
    }
});

async function deferredEdit(check){
    const page=await newPage();
    try{
        await page.setContent(`<style>${css}</style><section id="root" class="変更ソース表示 比較ソース"><div class="比較スクロール"><div class="比較内側"><div id="editor" class="比較エディター"></div></div></div></section>`);
        await page.evaluate(async script=>{
            const {mount}=await import(script);
            window.edits=[];
            window.fixVersions=[];
            const bridge={async invokeMethodAsync(method,file,version,changes){
                if(method==="QuickFixesV"){window.fixVersions.push(version);return [];}
                if(method!=="EditV")return null;
                window.edits.push([file,version,changes]);
                if(version===1)return new Promise(resolve=>{window.accept=resolve;});
                if(version===window.rejectVersion)return false;
                return true;
            }};
            window.fixture=mount(document.querySelector("#root"),document.querySelector("#editor"),bridge);
            window.show=(version,text,ranges)=>window.fixture.update("Query.cs","A",text,ranges,false,false,null,null,false,version);
            window.show(1,"A",[[0,1]]);
        },"data:text/javascript;base64,"+Buffer.from(bundle).toString("base64"));
        const draft=page.getByLabel("下書きのC#",{exact:true});
        await draft.press("End");
        await page.keyboard.insertText("B");
        try{await check(page,draft);}
        finally{await page.evaluate(()=>window.fixture.dispose());}
    }finally{await page.close();}
}
test("送信中に同じ版の編集範囲が変わっても、確定後に最新の範囲を使用する",()=>deferredEdit(async(page,draft)=>{
    await page.evaluate(async()=>{
        const flushed=window.fixture.flush();
        window.show(2,"AB",[]);
        window.accept(true);
        await flushed;
    });
    await draft.press("End");
    await page.keyboard.insertText("C");
    await page.evaluate(()=>window.fixture.flush());
    const locked=await draft.locator(".cm-line").textContent();
    const count=await page.evaluate(()=>window.edits.length);
    await page.evaluate(()=>window.show(2,"AB",[[0,2]]));
    await draft.press("End");
    await page.keyboard.insertText("D");
    await page.evaluate(()=>window.fixture.flush());
    const unlocked=await draft.locator(".cm-line").textContent();
    assert.deepEqual({locked,count,unlocked},{locked:"AB",count:1,unlocked:"ABD"});
}));
test("編集を拒否した場合に保管や画面移動の前提となる同期は成功しない",()=>deferredEdit(async(page,draft)=>{
    const result=await page.evaluate(async()=>{
        const pending=window.fixture.flush();
        window.accept(false);
        return await pending;
    });
    assert.equal(await draft.locator(".cm-line").textContent(),"A");
    assert.equal(result,false);
    await draft.press("End");
    await page.keyboard.insertText("X");
    assert.equal(await page.evaluate(async()=>{
        const pending=window.fixture.flush();
        window.accept(true);
        return await pending;
    }),true);
    assert.equal(await draft.locator(".cm-line").textContent(),"AX");
}));
for(const accepted of [false,true]){
    test("先行編集の確認前に次の差分を別の本文へ送らない "+(accepted?"受理":"拒否"),()=>deferredEdit(async(page,draft)=>{
        await page.evaluate(()=>{window.first=window.fixture.flush();});
        await page.keyboard.insertText("C");
        const result=await page.evaluate(async accepted=>{
            const second=window.fixture.flush();
            const sentBeforeReply=window.edits.length;
            if(!accepted)window.show(2,"AX",[[0,2]]);
            window.accept(accepted);
            return {sentBeforeReply,first:await window.first,second:await second,versions:window.edits.map(([,version])=>version)};
        },accepted);
        assert.deepEqual(result,{sentBeforeReply:1,first:false,second:accepted,versions:accepted?[1,2]:[1]});
        assert.equal(await draft.locator(".cm-line").textContent(),accepted?"ABC":"AX");
        await draft.press("End");
        await page.keyboard.insertText("Z");
        assert.equal(await page.evaluate(()=>window.fixture.flush()),true);
        assert.equal(await draft.locator(".cm-line").textContent(),accepted?"ABCZ":"AXZ");
    }));
}
test("連続編集の途中で拒否されたら最後に受理された本文へ戻し後続を送らない",()=>deferredEdit(async(page,draft)=>{
    await page.evaluate(()=>{window.rejectVersion=2;window.first=window.fixture.flush();});
    await page.keyboard.insertText("C");
    await page.evaluate(()=>{window.second=window.fixture.flush();});
    await page.keyboard.insertText("D");
    const results=await page.evaluate(async()=>{
        const third=window.fixture.flush();
        window.accept(true);
        return Promise.all([window.first,window.second,third]);
    });
    assert.deepEqual(results,[false,false,false]);
    assert.deepEqual(await page.evaluate(()=>window.edits.map(([,version])=>version)),[1,2]);
    assert.equal(await draft.locator(".cm-line").textContent(),"AB");
    await page.evaluate(()=>{window.rejectVersion=null;});
    await draft.press("End");
    await page.keyboard.insertText("X");
    assert.equal(await page.evaluate(()=>window.fixture.flush()),true);
    assert.deepEqual(await page.evaluate(()=>window.edits.at(-1)),["Query.cs",2,[{from:2,to:2,insert:"X"}]]);
    assert.equal(await draft.locator(".cm-line").textContent(),"ABX");
}));
test("拒否された編集の予測版で修正候補を問い合わせない",()=>deferredEdit(async(page,draft)=>{
    const versions=await page.evaluate(async()=>{
        const first=window.fixture.flush();
        window.fixture.goTo(1,true);
        window.show(2,"AX",[[0,2]]);
        window.accept(false);
        await first;
        return window.fixVersions;
    });
    assert.deepEqual(versions,[]);
    assert.equal(await draft.locator(".cm-line").textContent(),"AX");
    await page.keyboard.press("Control+.");
    await page.waitForFunction(()=>window.fixVersions.length===1);
    assert.deepEqual(await page.evaluate(()=>window.fixVersions),[2]);
}));
test("同期の応答待ちに追加入力があれば古い本文で保管を進めない",()=>deferredEdit(async(page,draft)=>{
    await page.evaluate(()=>{window.waiting=window.fixture.flush();});
    await page.keyboard.insertText("C");
    const result=await page.evaluate(async()=>{
        window.accept(true);
        return await window.waiting;
    });
    assert.equal(result,false);
    assert.equal(await page.evaluate(()=>window.fixture.flush()),true);
    assert.equal(await draft.locator(".cm-line").textContent(),"ABC");
    assert.deepEqual(await page.evaluate(()=>window.edits.map(([,v])=>v)),[1,2]);
}));

test("比較欄の行番号を押したまま下書きが更新されても、新しい本文の選択を動かさない",()=>deferredEdit(async(page,draft)=>{
    await page.evaluate(async()=>{
        const flushed=window.fixture.flush();
        window.accept(true);
        await flushed;
        window.show(3,"one\ntwo\nthree",[[0,13]]);
    });
    const numbers=draft.locator('..').locator('.cm-lineNumbers .cm-gutterElement');
    const second=numbers.filter({hasText:/^2$/});
    const first=numbers.filter({hasText:/^1$/});
    const selection=()=>page.evaluate(()=>window.getSelection().toString());
    await second.hover({timeout:3000});
    await page.mouse.down();
    assert.equal((await selection()).trim(),"two");
    await page.evaluate(()=>window.dispatchEvent(new Event("blur")));
    const original=await first.boundingBox();
    await page.mouse.move(original.x+original.width/2,original.y+original.height/2);
    await page.mouse.up();
    assert.equal((await selection()).trim(),"two");
    await second.hover({timeout:3000});
    await page.mouse.down();
    assert.equal((await selection()).trim(),"two");
    await page.evaluate(()=>window.show(4,"first\nnext\nlast",[[0,15]]));
    assert.equal(await draft.locator(".cm-line").first().textContent(),"first");
    const after=await selection();
    const box=await first.boundingBox();
    await page.mouse.move(box.x+box.width/2,box.y+box.height/2);
    await page.mouse.up();
    assert.equal(await selection(),after);
    await second.click({timeout:3000});
    assert.equal((await selection()).trim(),"next");
}));

async function withAssistance(method,check){
    const page=await newPage();
    try{
        await page.setContent(`<style>${css}</style><section id="root" class="変更ソース表示 比較ソース"><div class="比較スクロール" data-definition-label="定義に移動" data-definition-retry="定義を再取得" data-definition-unavailable="定義なし"><div class="比較内側"><div id="editor" class="比較エディター"></div></div></div></section>`);
        await page.evaluate(async ([script,target])=>{
            const {mount}=await import(script);
            document.addEventListener("keydown",event=>{
                if(event.key==="Enter"&&event.shiftKey){
                    window.explicit=true;
                    document.addEventListener("keyup",()=>{window.explicit=false;},{once:true});
                }
            },true);
            const bridge={async invokeMethodAsync(method,file,version,position,draft,request){
                if(target==="navigation"){
                    if(method==="SymbolsV"&&position===0){
                        const active={from:0,to:1};
                        return version===1?{active,ranges:[active]}:null;
                    }
                    if(method==="DefinitionV"){
                        if(window.failNavigation)throw new Error("disconnected");
                        window.request=request;
                        return new Promise(resolve=>{window.resolveDefinition=resolve;});
                    }
                    return null;
                }
                if(target==="fix"){
                    if(method==="EditV")return true;
                    if(method!=="QuickFixesV")return null;
                    if(window.failFix)throw new Error("disconnected");
                    if(window.deferFix)await new Promise(resolve=>{window.release=resolve;});
                    const names=window.names??["G","H"];
                    return names.map(insert=>({title:insert+" に変更",start:0,length:1,insert,before:"F();",after:insert+"();"}));
                }
                if(target==="statement"){
                    if(method==="EditV")return true;
                    if(method!=="ClosingV"||!window.explicit)return null;
                    if(!window.release)await new Promise(resolve=>{window.release=resolve;});
                    return {text:");",existing:0};
                }
                if(method!==target)return null;
                if(!window.release)await new Promise(resolve=>{window.release=resolve;});
                if(target==="ClosingV")return {text:")",existing:1};
                return [{type:"F",parameters:["int x"],activeParameter:0}];
            }};
            window.fixture=mount(document.querySelector("#root"),document.querySelector("#editor"),bridge);
            const text=target==="statement"?"F(":"F();";
            window.fixture.update("Query.cs",text,text,[[0,text.length]],false,false,null,null,false,1);
        },["data:text/javascript;base64,"+Buffer.from(bundle).toString("base64"),method]);
        await page.getByLabel("下書きのC#",{exact:true}).focus();
        await page.keyboard.press("Home");
        await page.keyboard.press("ArrowRight");
        await page.keyboard.press("ArrowRight");
        await check(page);
    }finally{await page.close();}
}

for(const action of ["Escape","カーソル往復"]){
    test("比較欄の文の完成を取り消す "+action,()=>withAssistance("statement",async page=>{
        const line=page.getByLabel("下書きのC#",{exact:true}).locator(".cm-line");
        await page.keyboard.press("Control+Shift+Enter");
        await page.waitForFunction(()=>!!window.release);
        if(action==="Escape")await page.keyboard.press("Escape");
        else{
            await page.keyboard.press("ArrowLeft");
            await page.keyboard.press("ArrowRight");
        }
        await page.evaluate(()=>window.release());
        assert.equal(await line.textContent(),"F(");
        await page.keyboard.press("Control+Shift+Enter");
        assert.equal(await line.textContent(),"F();");
    }));
}

for(const [method,selector,label,expected] of [
    ["SignatureV",".比較署名","引数案内","F(int x)"],
    ["ClosingV",".比較閉じ記号プレビュー","閉じ記号",")"]
])test("比較欄でEscapeを押した後に遅れて届く"+label+"を表示しない",()=>withAssistance(method,async page=>{
        await page.waitForFunction(()=>!!window.release);
        const advice=page.locator(selector);
        await page.keyboard.press("Escape");
        await page.evaluate(()=>window.release());
        assert.equal(await advice.isVisible(),false);
        await page.keyboard.press("ArrowLeft");
        await page.keyboard.press("ArrowRight");
        await advice.waitFor({timeout:3000});
        assert.equal(await advice.textContent(),expected);
        await page.keyboard.press("Escape");
        assert.equal(await advice.isVisible(),false);
}));

for(const change of ["公開版","編集範囲"]){
    test("比較欄の修正候補を無効化する "+change,()=>withAssistance("fix",async page=>{
        const popup=page.locator(".比較修正候補");
        await page.evaluate(()=>{window.deferFix=true;});
        await page.keyboard.press("Control+.");
        await page.waitForFunction(()=>!!window.release);
        await page.evaluate(change=>{
            const publish=change==="公開版";
            window.fixture.update("Query.cs",publish?"A();":"F();","F();",publish?[[0,4]]:[[1,4]],false,false,null,null,false,publish?2:1);
            window.deferFix=false;
            window.release();
        },change);
        assert.equal(await popup.isVisible(),false);
        await page.evaluate(()=>window.fixture.update("Query.cs","A();","F();",[[0,4]],false,false,null,null,false,3));
        await page.keyboard.press("Control+.");
        await popup.locator(".比較修正差分").waitFor({timeout:3000});
        await page.keyboard.press("ArrowDown");
        assert.equal(await popup.locator("pre").last().textContent(),"H();");
        await page.keyboard.press("Enter");
        const line=page.getByLabel("下書きのC#",{exact:true}).locator(".cm-line");
        assert.equal(await line.textContent(),"H();");
        await page.keyboard.press("Control+z");
        assert.equal(await line.textContent(),"F();");
    }));
}

test("比較欄の修正候補の通信失敗を候補なしと区別して再取得できる",()=>withAssistance("fix",async page=>{
    const popup=page.locator(".比較修正候補");
    await page.evaluate(()=>{window.failFix=true;});
    await page.keyboard.press("Control+.");
    assert.match(await popup.getByRole("status").textContent({timeout:3000}),/取得できません/);
    await page.evaluate(()=>{window.failFix=false;});
    await page.keyboard.press("Control+.");
    await popup.locator(".比較修正差分").waitFor({timeout:3000});
    await page.keyboard.press("Escape");
    assert.equal(await popup.isVisible(),false);
}));

test("比較欄で多数の修正候補を選んでも選択行を表示し、確認した差分だけを適用する",()=>withAssistance("fix",async page=>{
    await page.evaluate(()=>{window.names=Array.from({length:32},(_,i)=>"G"+i);});
    const popup=page.locator(".比較修正候補");
    const line=page.getByLabel("下書きのC#",{exact:true}).locator(".cm-line");
    await page.keyboard.press("Control+.");
    const last=popup.getByRole("option",{name:"G31 に変更",exact:true});
    await last.waitFor({timeout:3000});
    await page.keyboard.press("ArrowUp");
    assert.equal(await last.getAttribute("aria-selected"),"true");
    assert.equal(await last.evaluate(node=>{
        const box=node.parentElement.getBoundingClientRect();
        const row=node.getBoundingClientRect();
        return row.top>=box.top-1&&row.bottom<=box.bottom+1;
    }),true);
    await popup.getByRole("option",{name:"G30 に変更",exact:true}).click();
    assert.equal(await popup.locator("pre").last().textContent(),"G30();");
    assert.equal(await line.textContent(),"F();");
    await popup.getByRole("button",{name:"修正を適用"}).click();
    assert.equal(await line.textContent(),"G30();");
    assert.equal(await popup.isVisible(),false);
}));

test("比較欄で公開版だけが変わっても以前の参照強調を残さない",()=>withAssistance("navigation",async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("Home");
    const mark=draft.locator(".コードシンボル");
    await mark.waitFor({timeout:3000});
    await page.evaluate(()=>window.fixture.update("Query.cs","G();","F();",[[0,4]],false,false,null,null,false,2));
    assert.equal(await mark.count(),0);
}));

test("比較欄で定義を検索中に公開版が変わったらメニューを閉じ再操作できる",()=>withAssistance("navigation",async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("Home");
    const menu=page.getByRole("button",{name:"定義に移動"});
    await openDefinition(draft);
    await menu.click({timeout:3000});
    await page.waitForFunction(()=>!!window.resolveDefinition);
    await page.evaluate(()=>{
        window.fixture.update("Query.cs","G();","F();",[[0,4]],false,false,null,null,false,2);
        window.resolveDefinition(2);
    });
    assert.equal(await menu.isVisible(),false);
    await draft.focus();
    await openDefinition(draft);
    assert.equal(await menu.isEnabled({timeout:3000}),true);
    await page.keyboard.press("Escape");
    assert.equal(await draft.evaluate(node=>document.activeElement===node),true);
}));

function openDefinition(draft){
    return draft.evaluate(node=>node.dispatchEvent(new MouseEvent("contextmenu",{bubbles:true,cancelable:true})));
}

test("同じ場所で定義の検索をやり直しても取り消した要求から別ペインを開かない",()=>withAssistance("navigation",async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("Home");
    await openDefinition(draft);
    const menu=page.getByRole("button",{name:"定義に移動"});
    await menu.click();
    await page.waitForFunction(()=>!!window.resolveDefinition);
    await page.evaluate(()=>{
        window.oldRequest=window.request;
        window.oldResolve=window.resolveDefinition;
    });
    await page.keyboard.press("Escape");
    assert.equal(await page.evaluate(()=>window.fixture.isDefinitionCurrent(window.oldRequest)),false);
    await openDefinition(draft);
    await menu.click();
    await page.waitForFunction(()=>window.request!==window.oldRequest);
    assert.deepEqual(await page.evaluate(()=>{
        window.oldResolve(3);
        return [window.fixture.isDefinitionCurrent(window.oldRequest),window.fixture.isDefinitionCurrent(window.request)];
    }),[false,true]);
    assert.equal(await menu.isVisible(),true);
    await page.evaluate(()=>window.resolveDefinition(0));
    assert.equal(await menu.isVisible(),false);
}));

test("定義の取得に失敗しても同じ位置から再試行できる",()=>withAssistance("navigation",async page=>{
    const draft=page.getByLabel("下書きのC#",{exact:true});
    await draft.press("Home");
    await page.evaluate(()=>{window.failNavigation=true;});
    await openDefinition(draft);
    await page.getByRole("button",{name:"定義に移動"}).click();
    const retry=page.getByRole("button",{name:"定義を再取得"});
    await retry.waitFor({timeout:3000});
    await page.evaluate(()=>{window.failNavigation=false;});
    await retry.click();
    await page.waitForFunction(()=>!!window.resolveDefinition);
    await page.evaluate(()=>window.resolveDefinition(null));
    assert.equal(await page.getByRole("button",{name:"定義なし"}).isDisabled({timeout:3000}),true);
}));

import test from 'node:test';
import assert from 'node:assert/strict';
import { loadEditorPage, managerTestPages } from './ManagerEditorAssets.mjs';

const newPage = managerTestPages();
test('変換中や処理済みの矢印ではタブを移らず通常の矢印は無効なタブを飛ばす',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent('<main><nav role="tablist"><button role="tab" aria-selected="true">SQL</button><button role="tab" disabled>REL</button><button role="tab">C#</button></nav></main>');
        const result=await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const root=document.querySelector('main');
            const controller=interaction.初期化(root,{invokeMethodAsync:async()=>{}});
            const first=root.querySelector('button');
            first.focus();
            const selected=[];
            root.addEventListener('click',e=>selected.push(e.target.textContent));
            const arrow=options=>new KeyboardEvent('keydown',{key:'ArrowRight',bubbles:true,cancelable:true,...options});
            const handled=arrow();
            handled.preventDefault();
            first.dispatchEvent(handled);
            first.dispatchEvent(arrow({keyCode:229}));
            first.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
            first.dispatchEvent(arrow());
            first.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
            first.dispatchEvent(arrow());
            controller.dispose();
            first.dispatchEvent(arrow());
            return selected;
        });
        assert.deepEqual(result,['C#']);
    }finally{await page.close();}
});

test('部分式の実行キーと同期中の本文変更・移動で親クエリを実行しない',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent(`<main><section data-query-run-scope="editor">
            <div class="コード操作枠"><div class="編集操作欄"><button data-query-run>実行</button></div>
            <div class="色付きコード"><div><pre id="numbers"></pre></div><pre id="color"><code></code></pre><textarea id="query"></textarea></div></div>
            <div class="コード操作枠"><textarea id="part"></textarea></div>
            <div class="結果グリッド領域"><input></div></section>
            <section data-query-run-scope tabindex="0"><label class="引数入力"><input id="arg"></label><button data-query-run>関数</button></section></main>`);
        await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const editor=document.querySelector('#query');
            window.calls=[];
            window.saved='';
            const receiver={invokeMethodAsync(method,value,version){
                if(method!=='入力を同期Async')return Promise.resolve();
                window.version=version;
                return new Promise((resolve,reject)=>{
                    window.finish=()=>{window.saved=value;resolve();};
                    window.fail=()=>reject(new Error('通信失敗'));
                    window.refuse=()=>resolve(false);
                });
            }};
            interaction.初期化(document.querySelector('main'),receiver);
            window.engine=interaction.コード表示を初期化(editor.parentElement,editor,document.querySelector('#color'),document.querySelector('#numbers'),receiver);
            document.querySelector('button').onclick=()=>window.calls.push(window.saved);
        });
        const query=page.locator('#query');
        const drain=()=>page.evaluate(async()=>{window.finish();await Promise.resolve();return window.calls.splice(0);});
        await page.locator('#part').press('Control+Enter');
        const nested=await page.evaluate(()=>window.calls.splice(0));
        await query.fill('first');
        await query.press('Control+Enter');
        await page.locator('.結果グリッド領域 input').focus();
        const moved=await drain();
        await query.fill('second');
        await query.press('Control+Enter');
        await query.fill('third');
        const changed=await drain();
        await page.getByRole('button',{name:'実行'}).click();
        const before=await page.evaluate(()=>window.calls.splice(0));
        const clicked=await drain();
        await query.fill('fourth');
        await query.press('Control+Enter');
        await query.press('Control+Enter');
        const repeated=await drain();
        await page.evaluate(()=>window.engine.update('fourth','fourth',0,window.version));
        const recovered=await query.evaluate(async editor=>{
            const edit=value=>{editor.value=value;editor.dispatchEvent(new InputEvent('input',{bubbles:true}));};
            const run=()=>editor.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',ctrlKey:true,bubbles:true,cancelable:true}));
            const results=[];
            for(const late of [false,true]){
                edit('未送信'+late);
                const failed=window.engine.flush();
                if(!late){window.fail();await failed.catch(()=>{});}
                // 補完の問い合わせが次の本文を先に届け、親が確認した状態。
                edit('確定'+late);
                window.saved=editor.value;
                window.engine.update(editor.value,editor.value,0,window.version);
                run();
                await Promise.resolve();
                results.push(window.calls.splice(0));
                if(late){window.fail();await failed.catch(()=>{});}
            }
            return results;
        });
        assert.deepEqual(recovered,[['確定false'],['確定true']]);
        const stale=await query.evaluate(async editor=>{
            const scope=editor.closest('[data-query-run-scope]');
            const results=[];
            for(const action of ['composition','scope','hidden','resolved']){
                editor.focus();
                const previous=window.finish;
                editor.value=action;
                editor.dispatchEvent(new InputEvent('input',{bubbles:true}));
                editor.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',ctrlKey:true,bubbles:true,cancelable:true}));
                if(previous===window.finish) throw new Error('同期が開始されていません');
                if(action==='resolved')window.finish();
                if(action==='composition'){
                    editor.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
                    editor.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
                }else if(action==='scope'){
                    scope.dataset.queryContext='db:other';
                    delete scope.dataset.queryContext;
                }else{
                    scope.parentElement.hidden=true;
                    scope.parentElement.hidden=false;
                }
                if(action!=='resolved')window.finish();
                await Promise.resolve();
                results.push(window.calls.splice(0));
            }
            return results;
        });
        assert.deepEqual(stale,[[],[],[],[]]);
        await query.fill('受領拒否後の再送');
        await query.press('Control+Enter');
        const previous=await page.evaluate(async()=>{window.refuse();await Promise.resolve();return window.version;});
        await query.press('Control+Enter');
        assert.equal(await page.evaluate(()=>window.version),previous+1);
        assert.deepEqual(await drain(),['受領拒否後の再送']);
        await query.fill('再送');
        await query.press('Control+Enter');
        await page.evaluate(()=>window.fail());
        await query.press('Control+Enter');
        assert.deepEqual(await drain(),['再送']);
        await page.evaluate(()=>document.querySelector('#arg').closest('section').querySelector('button').onclick=()=>window.calls.push('function'));
        await page.locator('#arg').press('Control+Enter');
        await page.getByRole('button',{name:'関数'}).click();
        assert.deepEqual(await page.evaluate(()=>window.calls),['function','function']);
        assert.deepEqual({nested,moved,changed,before,clicked,repeated},{nested:[],moved:[],changed:[],before:[],clicked:['third'],repeated:['fourth']});
    }finally{await page.close();}
});
test('query keyboard routing, SQL completion, and IME',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent('<main><section data-query-run-scope="editor" data-query-context="db:1"><div class="コード操作枠"><div><pre id="numbers"></pre></div><pre id="color"><code></code></pre><textarea></textarea></div><button data-query-run>Run</button><div class="結果グリッド領域"><input></div></section></main>');
        await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const completion=await import('/code-completion.js');
            const root=document.querySelector('main');
            const editor=root.querySelector('textarea');
            let synchronized;
            const receiver={invokeMethodAsync:async(method,value)=>{
                if(method==='入力を同期Async'){synchronized=value;return;}
                return {start:0,end:editor.value.length,items:[
                {name:'SELECT',text:'SELECT'}, {name:'SELECT DISTINCT',text:'SELECT DISTINCT'}
                ]};
            }};
            interaction.コード表示を初期化(editor.parentElement,editor,root.querySelector('#color'),root.querySelector('#numbers'),receiver,true);
            completion.SQL補完を初期化(editor,receiver);
            interaction.初期化(root,receiver);
            window.executed=[];
            root.querySelector('[data-query-run]').onclick=()=>window.executed.push(synchronized);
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
            el.closest('section').dataset.queryContext='other:1';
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
        await page.locator('[data-query-context]').evaluate(node=>{node.dataset.queryContext='db:2';});
        await page.getByRole('listbox').waitFor({state:'hidden'});
        // 変換終了が欠けたまま結果へ移り、新たに入力した本文を実行する。
        await editor.dispatchEvent('compositionstart');
        await page.locator('.結果グリッド領域 input').focus();
        await editor.focus();
        await editor.evaluate(input=>{
            input.value='SELECT へ';
            input.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertCompositionText',data:'へ'}));
        });
        await editor.press('Control+Enter');
        assert.deepEqual(await page.evaluate(()=>window.executed),['SELECT DISTINCT']);
        await editor.fill('SELECT 2');
        await editor.press('Control+Enter');
        assert.deepEqual(await page.evaluate(()=>window.executed),['SELECT DISTINCT','SELECT 2']);
        await editor.press('Control+Space');
        await page.getByRole('option',{name:'SELECT',exact:true}).waitFor();
    }finally{await page.close();}
});

test('SQL補完が文字数の上限を超えたら本文とキャレットを保ち、上限ちょうどなら全文を挿入する',async()=>{
    await withCandidates('SQL',async(page,editor,option)=>{
        for(const [length,action] of [[65534,'Enter'],[65536,'click'],[65533,'Tab']]){
            await editor.evaluate((input,length)=>{
                input.maxLength=65536;
                input.value='sel\n'+'x'.repeat(length-4);
                input.focus();
                input.setSelectionRange(3,3);
                input.scrollTop=0;
                input.oninput=()=>input.dataset.edited='true';
            },length);
            await editor.press('Control+Space');
            await option.waitFor();
            if(action==='click')await option.click();else await editor.press(action);
            const state=await editor.evaluate(input=>[input.value.split('\n')[0],input.value.length,input.selectionStart,input.selectionEnd,!!input.dataset.edited]);
            const fits=length===65533;
            assert.deepEqual(state,fits?['SELECT',65536,6,6,true]:['sel',length,3,3,false]);
            assert.equal(await option.isVisible(),false);
            const status=page.getByRole('status');
            assert.equal(await status.textContent(),fits?'':'補完すると文字数の上限（65536文字）を超えます。');
            if(fits){
                await editor.press('Control+z');
                assert.equal(await editor.inputValue(),'sel\n'+'x'.repeat(length-4));
            }else{
                await editor.press('Escape');
                assert.equal(await status.textContent(),'');
            }
        }
    });
});

async function withCandidates(language,check){
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent('<button id="previous">前</button><div class="コード操作枠"><textarea rows="4"></textarea></div>');
        await page.evaluate(async language=>{
            const module=await import('/code-completion.js');
            const input=document.querySelector('textarea');
            const root=input.parentElement;
            const names=Array.from({length:50},(_,i)=> (language==='SQL'?'SELECT':'Select')+(i||''));
            const receiver={async invokeMethodAsync(method){
                if(method===window.delayRequest)await new Promise(resolve=>{window.releaseRequest=resolve;});
                if(method==='文の続きを取得')return {text:');',existing:0};
                if(method==='引数案内Async')return [{type:'F',parameters:['int x'],activeParameter:0}];
                if(method==='SQL補完候補Async')return {start:0,end:3,items:names.map(name=>({name,text:name}))};
                if(method==='補完取消Async')input.dataset.cancels=String(Number(input.dataset.cancels||0)+1);
                if(method===window.failRequest){
                    return window.rejected=new Promise((_,reject)=>{window.rejectRequest=reject;});
                }
                if(method==='補完要求Async'){
                    input.dataset.requests=String(Number(input.dataset.requests||0)+1);
                    root.querySelector('[role=listbox]')?.remove();
                    root.insertAdjacentHTML('beforeend','<div role="listbox">'+names.map((name,i)=>
                        `<div role="option" data-code-completion-index="${i}" data-completion-name="${name}" data-completion-kind="Type">${name}</div>`).join('')+'</div>');
                    window.completion.update();
                }
                if(method==='補完候補を選ぶAsync')return {text:'Select',position:6};
            }};
            window.completion=language==='SQL'?module.SQL補完を初期化(input,receiver):module.初期化(root,input,receiver,'error');
        },language);
        const editor=page.locator('textarea');
        const option=page.getByRole('option').first();
        try{await check(page,editor,option);}finally{await page.evaluate(()=>window.completion.dispose());}
    }finally{await page.close();}
}

test('C# 補完が通信上限を超えると成功音や入力通知を出さず、再確定できる',()=>withCandidates('C#',async(page,editor,option)=>{
    await editor.fill('Sel');
    await editor.evaluate(input=>{
        input.dataset.maxBytes='1031';
        window.historyEvents=[];
        for(const name of ['input','seamless-input-limit','seamless-ui-sound']){
            input.addEventListener(name,()=>window.historyEvents.push(name));
        }
    });
    await editor.press('Control+Space');
    await option.waitFor();
    await editor.press('Enter');
    assert.equal(await editor.inputValue(),'Sel');
    assert.deepEqual(await page.evaluate(()=>window.historyEvents),['seamless-input-limit']);
    await editor.evaluate(input=>input.dataset.maxBytes='1032');
    await editor.press('Control+Space');
    await option.waitFor();
    await editor.press('Enter');
    assert.equal(await editor.inputValue(),'Select');
    assert.deepEqual(await page.evaluate(()=>window.historyEvents),['seamless-input-limit','input','seamless-ui-sound']);
}));

test('字下げ内でコメントを切り替えた後も同じ位置から入力できる',()=>withCandidates('C#',async(page,editor)=>{
    await editor.fill('    x');
    await editor.evaluate(el=>el.setSelectionRange(1,1));
    await editor.press('Control+/');
    assert.deepEqual(await editor.evaluate(el=>[el.value,el.selectionStart]),['    // x',1]);
    await editor.press('Control+/');
    await page.keyboard.insertText('a');
    assert.equal(await editor.inputValue(),' a   x');
}));

test('変換中のコードには括弧やコメントを自動挿入せず、変換終了後に再開する',()=>withCandidates('C#',async(page,editor)=>{
    await editor.fill('value');
    const state=await editor.evaluate(input=>{
        input.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
        const bracket=input.dispatchEvent(new InputEvent('beforeinput',{bubbles:true,cancelable:true,inputType:'insertText',data:'('}));
        const comment=input.dispatchEvent(new KeyboardEvent('keydown',{bubbles:true,cancelable:true,key:'/',ctrlKey:true}));
        input.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
        return [bracket,comment,input.value];
    });
    assert.deepEqual(state,[true,true,'value']);
    await editor.press('(');
    assert.equal(await editor.inputValue(),'value()');
}));

for(const language of ['SQL','C#']){
    test(language+' 補完を閉じると同じ入力欄のキーと候補選択を解放する',()=>withCandidates(language,async(page,editor,option)=>{
        await editor.fill('sel');
        await editor.press('Control+Space');
        await option.waitFor();
        await page.evaluate(()=>window.completion.dispose());
        assert.equal(await editor.getAttribute('aria-activedescendant'),null);
        assert.equal(await option.isVisible(),false);
        const unhandled=await editor.evaluate(input=>input.dispatchEvent(new KeyboardEvent('keydown',{
            key:' ',code:'Space',ctrlKey:true,bubbles:true,cancelable:true
        })));
        assert.equal(unhandled,true);
    }));
    test(language+' 置換入力で古い候補を閉じ、本文を戻しても遅れた候補を復活させない',()=>withCandidates(language,async(page,editor,option)=>{
        await editor.fill('sel');
        await editor.press('Control+Space');
        await option.waitFor();
        const replace=(input,text)=>{
            input.value=text;
            input.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertReplacementText',data:text}));
            return input.getAttribute('aria-activedescendant');
        };
        assert.equal(await editor.evaluate(replace,'abc'),null);
        assert.equal(await option.isVisible(),false);
        await page.evaluate(language=>{window.delayRequest=language==='SQL'?'SQL補完候補Async':'補完要求Async';},language);
        await editor.press('Control+Space');
        await page.waitForFunction(()=>!!window.releaseRequest);
        await editor.evaluate(replace,'xyz');
        await editor.evaluate(replace,'abc');
        await page.evaluate(()=>{
            window.delayRequest=null;
            window.releaseRequest();
        });
        assert.equal(await option.isVisible(),false);
        assert.equal(await editor.getAttribute('aria-activedescendant'),null);
        await editor.press('Control+Space');
        await option.waitFor();
    }));
    test(language+' 補完の応答待ちにカーソルを往復しても古い候補を表示しない',()=>withCandidates(language,async(page,editor,option)=>{
        await editor.evaluate((input,language)=>{
            input.focus();
            input.value='sel';
            window.delayRequest=language==='SQL'?'SQL補完候補Async':'補完要求Async';
        },language);
        await editor.press('Control+Space');
        await page.waitForFunction(()=>!!window.releaseRequest);
        for(const key of ['ArrowLeft','ArrowRight']){
            await editor.evaluate(input=>{window.moved=new Promise(resolve=>input.addEventListener('selectionchange',()=>resolve(),{once:true}));});
            await editor.press(key);
            await page.evaluate(()=>window.moved);
        }
        await page.evaluate(()=>{
            window.delayRequest=null;
            window.releaseRequest();
        });
        assert.equal(await option.isVisible(),false);
        assert.equal(await editor.getAttribute('aria-activedescendant'),null);
        await editor.press('Control+Space');
        await option.waitFor({timeout:3000});
    }));
    test(language+' 補完中に横スクロールでカーソルが隠れても見えない候補を確定しない',()=>withCandidates(language,async(page,editor,option)=>{
        await editor.evaluate(input=>{
            input.wrap='off';
            input.style.lineHeight='20px';
            input.focus();
            input.value='sel'+'x'.repeat(200);
            input.setSelectionRange(3,3);
            input.scrollLeft=0;
        });
        await editor.press('Control+Space');
        await option.waitFor();
        await editor.evaluate(input=>new Promise(resolve=>{
            input.addEventListener('scroll',()=>resolve(),{once:true});
            input.scrollLeft=input.scrollWidth;
        }));
        await page.keyboard.press('Enter');
        assert.equal(await editor.inputValue(),'sel\n'+'x'.repeat(200));
        assert.equal(await editor.getAttribute('aria-activedescendant'),null);
    }));
    test(language+' 補完中に同じ枠のツールバーへ移ると候補を閉じる',()=>withCandidates(language,async(page,editor,option)=>{
        await editor.fill('sel');
        await editor.press('Control+Space');
        await option.waitFor();
        await editor.evaluate(input=>{
            const copy=document.createElement('button');
            copy.textContent='コピー';
            input.parentElement.prepend(copy);
            copy.focus();
        });
        assert.equal(await editor.getAttribute('aria-activedescendant'),null);
        assert.equal(await option.isVisible(),false);
        assert.equal(await editor.inputValue(),'sel');
    }));
    test(language+' 補完は主ボタンだけで確定する',()=>withCandidates(language,async(page,editor,option)=>{
        const values=[];
        for(const button of ['right','middle','left']){
            await editor.evaluate(input=>{input.focus();input.value='sel';input.setSelectionRange(3,3);});
            await editor.press('Control+Space');
            await option.click({button});
            values.push(await editor.inputValue());
        }
        assert.deepEqual(values,['sel','sel',language==='SQL'?'SELECT':'Select']);
    }));
    test(language+' 補完中の修飾キーは選択と逆方向のフォーカス移動に使う',()=>withCandidates(language,async(page,editor,option)=>{
        // 自動補完の次フレームを待たずに明示要求し、届いた候補を選ぶ。
        await editor.evaluate(input=>{
            input.focus();
            input.value='sel';
            input.dispatchEvent(new InputEvent('input',{inputType:'insertText',data:'sel',bubbles:true}));
            input.dispatchEvent(new KeyboardEvent('keydown',{key:' ',code:'Space',ctrlKey:true,bubbles:true,cancelable:true}));
        });
        await option.waitFor();
        if(language==='C#')assert.equal(await editor.getAttribute('data-requests'),'1');
        const writes=await editor.evaluate(input=>{
            const observer=new MutationObserver(()=>{});
            observer.observe(input.parentElement,{subtree:true,attributeFilter:['aria-selected']});
            input.dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowDown',bubbles:true,cancelable:true}));
            const count=observer.takeRecords().length;
            observer.disconnect();
            return count;
        });
        assert.equal(await page.getByRole('option',{selected:true}).innerText(),language==='SQL'?'SELECT1':'Select1');
        assert.equal(writes,2);
        await editor.press('Shift+Tab');
        assert.equal(await editor.inputValue(),'sel');
        assert.equal(await page.evaluate(()=>document.activeElement.id),'previous');
        await editor.fill('sel\nsecond');
        await editor.press('Control+Home');
        await editor.press('End');
        await editor.press('Control+Space');
        await option.waitFor();
        await editor.press('Shift+ArrowDown');
        assert.ok(await editor.evaluate(input=>input.selectionEnd>input.selectionStart));
        await option.waitFor({state:'hidden'});
    }));
}

for(const action of ['Escape','カーソル往復']){
    test('通常欄の文の完成を取り消す '+action,()=>withCandidates('C#',async(page,editor)=>{
        await editor.evaluate(input=>{
            input.focus();
            input.value='F(';
            window.delayRequest='文の続きを取得';
        });
        await editor.press('Control+Shift+Enter');
        await page.waitForFunction(()=>!!window.releaseRequest);
        if(action==='Escape')await editor.press('Escape');
        else for(const position of [1,2])await editor.evaluate((input,p)=>new Promise(resolve=>{
            input.addEventListener('selectionchange',()=>resolve(),{once:true});
            input.setSelectionRange(p,p);
        }),position);
        await page.evaluate(()=>{window.delayRequest=null;window.releaseRequest();});
        assert.equal(await editor.inputValue(),'F(');
        await editor.press('Control+Shift+Enter');
        assert.equal(await editor.inputValue(),'F();');
    }));
}

for(const action of ['応答前のEscape','解析範囲の変更','カーソル移動']){
    test('C# 引数案内を残さない '+action,()=>withCandidates('C#',async(page,editor)=>{
        await editor.evaluate(input=>{
            input.parentElement.insertAdjacentHTML('beforeend','<div data-code-signature hidden></div>');
            input.focus();
            input.value='F';
            window.delayRequest='引数案内Async';
        });
        await page.keyboard.insertText('(');
        await page.waitForFunction(()=>!!window.releaseRequest);
        const advice=page.locator('[data-code-signature]');
        if(action==='応答前のEscape')await editor.press('Escape');
        await page.evaluate(()=>window.releaseRequest());
        if(action!=='応答前のEscape'){
            await advice.waitFor({timeout:3000});
            assert.equal(await advice.textContent(),'F(int x)');
            if(action==='解析範囲の変更')await editor.evaluate(input=>{
                input.parentElement.dataset.completionScope='other';
                window.completion.update();
            });
            else await editor.evaluate(input=>new Promise(resolve=>{
                input.addEventListener('selectionchange',()=>resolve(),{once:true});
                input.setSelectionRange(0,0);
            }));
        }
        assert.equal(await advice.isVisible(),false);
    }));
}

test('C# 自動補完の描画予約中に Escape を押すと候補を要求しない',()=>withCandidates('C#',async(page,editor,option)=>{
    const result=await editor.evaluate(async input=>{
        input.focus();
        input.blur();
        input.focus();
        input.value='sel';
        input.dispatchEvent(new InputEvent('input',{inputType:'insertText',data:'sel',bubbles:true}));
        const handled=!input.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true,cancelable:true}));
        await new Promise(requestAnimationFrame);
        return {handled,requests:Number(input.dataset.requests||0),cancels:Number(input.dataset.cancels||0)};
    });
    assert.deepEqual(result,{handled:true,requests:0,cancels:0});
    await editor.press('Control+Space');
    await option.waitFor({timeout:3000});
    await editor.press('Escape');
    assert.equal(await editor.getAttribute('data-cancels'),'1');
}));

test('C# 候補がなくてもサーバーの補完案内が残っていれば取り消す',()=>withCandidates('C#',async(page,editor)=>{
    await editor.evaluate(input=>{
        input.focus();
        input.parentElement.insertAdjacentHTML('beforeend','<div data-code-completion><p role="status">候補なし</p></div>');
        input.blur();
    });
    assert.equal(await editor.getAttribute('data-cancels'),'1');
}));

for(const scenario of ['retry','blur','escape','late-cancel']){
    test('C# 補完の古いエラーを残さない '+scenario,()=>withCandidates('C#',async(page,editor,option)=>{
        await editor.evaluate((input,scenario)=>{
            input.focus();
            input.value='sel';
            window.failRequest=scenario==='late-cancel'?'補完取消Async':'補完要求Async';
        },scenario);
        await editor.press('Control+Space');
        const alert=page.getByRole('alert');
        if(scenario==='late-cancel'){
            await option.waitFor({timeout:3000});
            await editor.press('Escape');
            await editor.press('Control+Space');
            await option.waitFor({timeout:3000});
        }
        if(scenario==='blur')await page.locator('#previous').focus();
        if(scenario==='escape')await editor.press('Escape');
        await page.evaluate(async()=>{
            window.failRequest=false;
            window.rejectRequest(new Error('failed'));
            await window.rejected.catch(()=>{});
        });
        if(scenario==='retry'){
            await alert.waitFor({timeout:3000});
            await editor.press('Control+Space');
            await option.waitFor({timeout:3000});
        }
        assert.equal(await alert.count(),0);
    }));
}

test('開発ソースは入力の受領後にだけ移動し、再編集・同じ名前への戻り・受領拒否で古い移動を破棄する',async()=>{
    const page=await newPage();
    try{
        await loadEditorPage(page);
        await page.setContent(`<main><section class="ソース領域" data-source-document="A" data-source-file="a.cs">
            <button data-source-sync title="b.cs"><span>b.cs</span></button>
            <div class="プロジェクトコード枠 色付きコード" data-待機中="true"><div><pre id="numbers"></pre></div><pre id="color"><code></code></pre><textarea></textarea></div>
        </section></main>`);
        await page.evaluate(async()=>{
            const interaction=await import('/interaction.js');
            const input=document.querySelector('textarea');
            const button=document.querySelector('button');
            window.moves=[];
            const receiver={invokeMethodAsync(method,value){
                if(method!=='入力を同期Async')return Promise.resolve();
                return new Promise(resolve=>{window.complete=ok=>{if(ok)window.saved=value;resolve(ok);};});
            }};
            interaction.初期化(document.querySelector('main'),receiver);
            window.mount=()=>interaction.コード表示を初期化(input.parentElement,input,document.querySelector('#color'),document.querySelector('#numbers'),receiver);
            button.onclick=()=>window.moves.push(window.saved);
        });
        const input=page.locator('textarea');
        const move=page.locator('button span');
        const finish=ok=>page.evaluate(async ok=>{window.complete(ok);await Promise.resolve();return window.moves.splice(0);},ok);
        await move.click();
        await page.evaluate(()=>{window.engine=window.mount();});
        assert.equal(await page.evaluate(()=>{
            window.engine.dispose();
            document.querySelector('textarea').parentElement.dataset.待機中='true';
            return window.moves.splice(0).length;
        }),1);
        await input.fill('初期化待ち');
        await move.click();
        assert.deepEqual(await page.evaluate(()=>{window.engine=window.mount();return window.moves;}),[]);
        assert.deepEqual(await finish(true),['初期化待ち']);
        await input.fill('確定');
        await move.click();
        assert.deepEqual(await page.evaluate(()=>window.moves),[]);
        assert.deepEqual(await finish(true),['確定']);
        await input.fill('拒否');
        await move.click();
        assert.deepEqual(await finish(false),[]);
        await move.click();
        await page.evaluate(()=>{const s=document.querySelector('section');s.dataset.sourceFile='c.cs';s.dataset.sourceFile='a.cs';});
        assert.deepEqual(await finish(true),[]);
        await input.fill('次');
        await move.click();
        await input.fill('追加入力');
        assert.deepEqual(await finish(true),[]);
        await move.click();
        assert.deepEqual(await finish(true),['追加入力']);
        await input.fill('変換前');
        await input.dispatchEvent('compositionstart');
        await move.click();
        assert.deepEqual(await page.evaluate(()=>window.moves),[]);
        await input.dispatchEvent('compositionend');
        await move.click();
        await page.locator('button').evaluate(button=>button.title='別の宣言');
        assert.deepEqual(await finish(true),[]);
        await move.click();
        assert.deepEqual(await page.evaluate(()=>window.moves.splice(0)),['変換前']);
        await input.fill('移動応答前');
        await page.evaluate(()=>{window.closing=window.engine.finish();});
        await input.fill('確定待ちの追記');
        assert.equal(await page.evaluate(()=>{window.complete(true);return window.closing;}),false);
        assert.equal(await input.isEditable(),true);
        await input.dispatchEvent('compositionstart');
        assert.equal(await page.evaluate(()=>window.engine.finish()),false);
        await input.dispatchEvent('compositionend');
        assert.equal(await page.evaluate(()=>{const closing=window.engine.finish();window.complete(false);return closing;}),false);
        assert.equal(await input.isEditable(),true);
        await input.fill('交換前');
        await move.click();
        await input.evaluate(el=>el.replaceWith(el.cloneNode()));
        assert.deepEqual(await finish(true),[]);
        await input.evaluate(el=>el.readOnly=true);
        await move.click();
        assert.deepEqual(await page.evaluate(()=>window.moves),['交換前']);
    }finally{await page.close();}
});

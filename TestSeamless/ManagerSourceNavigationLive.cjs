const {spawn}=require('node:child_process');
const fs=require('node:fs/promises');
const {join}=require('node:path');
const {chromium}=require(process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY);
const assert=require('node:assert/strict');
const wait=require('node:timers/promises').setTimeout;
// Manager・DB・ブラウザーの一時領域は試験単位で分離し、既存の開発先は開かない。
const folder=require('node:fs').mkdtempSync('F:/Seamless/source-live-');
process.env.TEMP=process.env.TMP=folder;
console.log(folder);
const launch=join(folder,'launch'),stop=join(folder,'stop');
assert.ok(process.env.SEAMLESS_TEST_MANAGER_DLL);
const server=spawn('dotnet',[process.env.SEAMLESS_TEST_MANAGER_DLL,'ide-standalone','--root',join(folder,'store'),'--launch-file',launch,'--stop-file',stop],{windowsHide:true,stdio:['ignore','inherit','inherit']});
const closed=new Promise(resolve=>server.once('exit',resolve));
let browser,page;
const step=async message=>{console.log(message);await fs.appendFile(join(folder,'steps.log'),message+'\n');};
async function verifyConcurrent(input,errors){
    const other=await page.context().newPage();
    other.setDefaultTimeout(30000);
    other.on('pageerror',e=>errors.push(e.message));
    await other.goto(page.url());
    await other.locator('[data-interactive-ready="true"]').waitFor();
    await other.locator('.DB一覧 .対象名[title="SourceLive"]').first().click();
    await other.getByRole('button',{name:'プロジェクトを開く',exact:true}).click();
    await step('second requested');
    const second=other.locator('.ソース領域:visible .プロジェクトコード枠 textarea');
    await second.or(other.locator('[data-エラー="true"] [data-操作結果]:visible')).first().waitFor();
    if(!await second.isVisible())throw Error(await other.locator('[data-操作結果]').innerText());
    await step('second opened');
    const original=await input.inputValue();
    assert.equal(await second.inputValue(),original);
    assert.ok(original.includes('int Id'));
    const edits=['long','short'].map(type=>original.replace('int Id',type+' Id'));
    await Promise.all([input.fill(edits[0]),second.fill(edits[1])]);
    const views=[page,other].map(p=>p.locator('.ソース領域:visible'));
    const sync=view=>view.getByRole('button',{name:'同期',exact:true});
    await Promise.all(views.map(view=>sync(view).click()));
    const pending=views.map(view=>view.locator('button').filter({hasText:'C#同期の競合を確認'}));
    const index=await Promise.any(pending.map(async(b,i)=>{await b.waitFor();return i;}));
    await step('conflict found');
    await pending[index].click();
    const conflict=views[index].locator('.ソース競合');
    await conflict.waitFor();
    const editor=await conflict.locator('.競合比較 textarea').nth(1).inputValue();
    const disk=await conflict.locator('.競合比較 textarea').nth(2).inputValue();
    assert.ok(edits.includes(editor)&&edits.includes(disk)&&editor!==disk);
    const file=join(folder,'solution','Server','Database','SourceLive.cs');
    const draft=editor+'\n// 未確定の手入力';
    const candidate=conflict.locator('textarea[aria-label="保存候補 SourceLive.cs"]');
    const save=conflict.locator('footer button');
    await conflict.getByRole('button',{name:'Managerを優先'}).click();
    await conflict.locator('footer button:enabled').waitFor();
    assert.equal(await candidate.inputValue(),editor);
    await candidate.fill(draft);
    const addition='\n// IDEからの追記\n';
    await fs.appendFile(file,addition);
    await save.click();
    await views[index].locator('.ソース通知[data-エラー="true"]').filter({hasText:'再度確認'}).waitFor();
    const read=async()=>(await fs.readFile(file,'utf8')).replace(/\r\n?/g,'\n');
    assert.equal(await read(),disk+addition);
    assert.equal(await candidate.inputValue(),draft);
    await pending[index].click();
    await views[index].locator('.ソース通知[data-エラー="false"]').filter({hasText:'両側の内容'}).waitFor();
    assert.equal(await save.isDisabled(),true);
    assert.equal(await candidate.inputValue(),editor+addition);
    const previous=conflict.locator('details');
    assert.equal(await previous.count(),1);
    await previous.locator('summary').click();
    const restored=await previous.locator('textarea').inputValue();
    assert.equal(restored,draft);
    assert.equal(await previous.locator('textarea').isEditable(),false);
    await candidate.fill(restored+addition);
    await save.click();
    await conflict.waitFor({state:'hidden'});
    assert.equal(await read(),draft+addition);
    await step('saved');
    const remaining=1-index;
    await sync(views[remaining]).click();
    await views[remaining].locator('.ソース通知').filter({hasText:'ファイル保存済み'}).waitFor();
    assert.equal(await [input,second][remaining].inputValue(),draft+addition);
    assert.equal(await read(),draft+addition);
    assert.deepEqual(errors,[]);
    await other.close();
    await step('two editors verified');
}
(async()=>{
    try{
    let url;
    for(let i=0;i<450&&!url;i++){
        assert.equal(server.exitCode,null);
        try{url=await fs.readFile(launch,'utf8');}catch(e){if(e.code!=='ENOENT')throw e;await wait(200);}
    }
    assert.ok(url);assert.ok(['localhost','127.0.0.1','[::1]'].includes(new URL(url).hostname));
    browser=await chromium.launch({executablePath:process.env.SEAMLESS_TEST_CHROME_EXECUTABLE,headless:true,args:['--disable-background-networking','--disable-extensions','--no-first-run']});
    const context=await browser.newContext({viewport:{width:1750,height:1000},locale:'ja-JP'});
    page=await context.newPage();
    page.setDefaultTimeout(25000);
    const errors=[];page.on('pageerror',e=>errors.push(e.message));
    // 実通信の応答だけを保留し、入力直後の移動要求が先に処理されないことを調べる。
    let hold=false;const pending=[];
    await page.routeWebSocket(/\/_blazor/,socket=>{
        const upstream=socket.connectToServer();
        upstream.onMessage(data=>{if(hold){pending.push(()=>socket.send(data));}else socket.send(data);});
    });
    const script=page.waitForResponse(r=>new URL(r.url()).pathname.endsWith('/interaction.js'));
    try{await page.goto(url);}catch{throw Error('起動ページへの接続に失敗');}
    finally{await fs.unlink(launch);}
    assert.ok((await (await script).body()).equals(await fs.readFile('Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/interaction.js')),'画面スクリプトの版が異なります');
    await step('Manager initialized');
    const button=name=>page.getByRole('button',{name,exact:true});
    await page.locator('[data-interactive-ready="true"]').waitFor();
    await button('データベースを追加').click();
    const db=page.getByRole('textbox',{name:'新しいデータベース名'});
    await db.fill('SourceLive');await db.press('Enter');
    await step('DB submitted');
    await button('開発ソリューションを作成').click();
    const path=page.getByLabel('プロジェクト保存先フォルダー');
    await path.fill(join(folder,'solution'));await path.press('Enter');
    await step('solution submitted');
    const area=page.locator('.ソース領域:visible');
    await area.or(page.locator('[data-エラー="true"] [data-操作結果]:visible')).first().waitFor({timeout:80000});
    if(!await area.isVisible())throw Error(await page.locator('[data-操作結果]').innerText());
    const input=area.locator('.プロジェクトコード枠 textarea');
    await input.waitFor();
    assert.equal(await input.isEditable(),true);
    await verifyConcurrent(input,errors);
    const files=area.locator('.ソースファイル');
    // 作成直後の単一ファイルに、IDEからの追加に相当する二つ目のファイルを加える。
    assert.equal(await files.count(),1);
    const dir=join(folder,'solution','Server','Database');
    await fs.writeFile(join(dir,'Extra.cs'),'// 二番目\n',{flag:'wx'});
    await files.nth(1).or(button('プロジェクトを再評価')).first().waitFor();
    if(await button('プロジェクトを再評価').isVisible())await button('プロジェクトを再評価').click();
    await files.nth(1).waitFor();
    const first=files.nth(0),second=files.nth(1);
    const names=await files.evaluateAll(list=>list.map(file=>file.title));
    assert.deepEqual([...names].sort(),['Extra.cs','SourceLive.cs']);
    const disk=async index=>(await fs.readFile(join(dir,names[index]),'utf8')).replace(/\r\n?/g,'\n');
    const text=await disk(0),other=await disk(1);
    await first.click();
    await page.waitForFunction(()=>document.querySelector('.ソースファイル')?.dataset.選択中==='true');
    const visible=async value=>page.waitForFunction(expected=>document.querySelector('.プロジェクトコード枠 textarea').value===expected,value);
    await visible(text);
    const edited=text+'\n// 同期中の編集';
    await second.evaluate(el=>{el.addEventListener('click',()=>el.dataset.dispatched='true',{once:true});});
    hold=true;
    await input.fill(edited);
    await second.click();
    for(let i=0;i<100&&!pending.length;i++)await wait(50);
    assert.ok(pending.length,'遅延する応答なし');
    assert.equal(await input.inputValue(),edited);
    assert.equal(await second.getAttribute('data-dispatched'),null);
    hold=false;for(const send of pending.splice(0))send();
    await page.waitForFunction(()=>document.querySelectorAll('.ソースファイル')[1]?.dataset.選択中==='true');
    await visible(other);
    assert.equal(await second.getAttribute('data-dispatched'),'true');
    await first.click();
    await visible(edited);
    const sync=area.getByRole('button',{name:'同期',exact:true});
    await sync.click();
    await area.locator('.ソース通知').filter({hasText:'ファイル保存済み'}).waitFor();
    assert.equal(await disk(0),edited);
    assert.equal(await disk(1),other);
    let before=edited;
    for(const blur of [true,false]){
        if(!blur){await first.click();await visible(before);}
        // 移動クリックの送信後、切替応答が届くまでに見えている欄を再編集する。
        // 初期化の応答を保留すると移動要求そのものが送られない。ここでは配送後の追記を検証する。
        await area.locator('.プロジェクトコード枠[data-待機中="false"]').waitFor();
        await second.evaluate(el=>{
            delete el.dataset.dispatched;
            el.addEventListener('click',()=>el.dataset.dispatched='true',{once:true});
        });
        hold=true;
        await second.click();
        assert.equal(await second.getAttribute('data-dispatched'),'true');
        for(let i=0;i<100&&!pending.length;i++)await wait(50);
        assert.ok(pending.length,'切替応答なし');
        assert.equal(await input.inputValue(),before);
        const late=before+'\n// 移動応答前の入力 '+blur;
        await input.fill(late);
        if(blur)await input.blur();
        hold=false;for(const send of pending.splice(0))send();
        await page.waitForFunction(()=>document.querySelectorAll('.ソースファイル')[1]?.dataset.選択中==='true');
        await visible(other);
        await sync.click();
        await area.locator('.ソース通知').filter({hasText:'ファイル保存済み'}).waitFor();
        for(let i=0;i<100&&await disk(0)!==late&&await disk(1)!==late;i++)await wait(50);
        await step('late edit blur='+blur);
        assert.equal(await disk(1),other);
        assert.equal(await disk(0),late);
        before=late;
    }
    // パスを指定して同じプロジェクトを開いても、選択中の2番目のファイルや追記を失わない。
    const kept=other+'\n// プロジェクトを再選択';
    const location=area.locator('.場所入力 input');
    await location.fill(join(folder,'solution','Server','Server.csproj'));
    await input.fill(kept);
    // ファイルが書き込まれた直後でも、手動同期の応答が届くまでフォームは送信できない。
    await area.locator('.場所入力 button[type=submit]:enabled').waitFor();
    await location.press('Enter');
    await area.locator('.ソース通知').filter({hasText:'接続済み'}).waitFor();
    assert.equal(await second.getAttribute('data-選択中'),'true');
    assert.equal(await input.inputValue(),kept);
    await sync.click();
    for(let i=0;i<100&&await disk(1)!==kept;i++)await wait(50);
    assert.equal(await disk(1),kept);
    assert.equal(await disk(0),before);
    await step('project reselected');
    await button('DBへ戻る').click();
    await area.waitFor({state:'hidden'});
    await button('データベースを追加').click();
    await db.fill('OtherLive');await db.press('Enter');
    await button('開発ソリューションを作成').click();
    await path.fill(join(folder,'other'));await path.press('Enter');
    await area.waitFor({timeout:80000});
    const otherFile=join(folder,'other','Server','Database','OtherLive.cs');
    const readOther=async()=>(await fs.readFile(otherFile,'utf8')).replace(/\r\n?/g,'\n');
    const initial=await readOther();
    await visible(initial);
    await step('second DB opened');
    const reopen=async name=>{
        const row=page.locator('.DB一覧 .対象行[aria-label="'+name+'"]');
        await row.locator('.対象名').click();
        await page.locator('.DB一覧 .対象行[aria-label="'+name+'"][data-選択中="true"]').waitFor();
        await button('プロジェクトを開く').click();
        await area.waitFor({timeout:80000});
        await area.locator('.プロジェクトコード枠[data-待機中="false"]').waitFor();
    };
    hold=true;
    await button('DBへ戻る').click();
    for(let i=0;i<100&&!pending.length;i++)await wait(50);
    assert.ok(pending.length,'DBに戻る応答なし');
    const last=initial+'\n// DB切替前の入力';
    await input.fill(last);
    hold=false;for(const send of pending.splice(0))send();
    await area.waitFor({state:'hidden'});
    await reopen('SourceLive');
    await step('first DB reopened '+await area.locator('.ソースファイル[data-選択中="true"]').getAttribute('title'));
    assert.equal(await input.inputValue(),kept);
    await button('DBへ戻る').click();
    await area.waitFor({state:'hidden'});
    await reopen('OtherLive');
    assert.equal(await input.inputValue(),last);
    await sync.click();
    for(let i=0;i<100&&await readOther()!==last;i++)await wait(50);
    assert.equal(await readOther(),last);
    assert.equal(await disk(0),before);
    assert.equal(await disk(1),kept);
    await step('two databases verified');
    await area.locator('.場所入力 button[type=submit]:enabled').waitFor();
    await button('DBへ戻る').click();
    await area.waitFor({state:'hidden'});
    await reopen('SourceLive');
    const selected=await area.locator('.ソースファイル[data-選択中="true"]').getAttribute('title');
    await step('saved DB reopened '+selected);
    assert.equal(selected,names[1]);
    assert.equal(await input.inputValue(),kept);
    // 次のDBを選んだ後、表示の入れ替え前に古い開発ボタンを押しても選択を巻き戻さない。
    await button('DBへ戻る').click();
    await area.waitFor({state:'hidden'});
    const open=button('プロジェクトを開く');
    await open.waitFor();
    const row=page.locator('.DB一覧 .対象行[aria-label="OtherLive"]');
    hold=true;
    await row.locator('.対象名').click();
    await open.click();
    hold=false;for(const send of pending.splice(0))send();
    const ready=page.locator('.DB一覧 .対象行[aria-label="OtherLive"][data-選択中="true"]');
    await ready.or(area).first().waitFor();
    await area.or(open.and(page.locator(':enabled'))).first().waitFor();
    if(await area.isVisible())await step('unexpected project '+await area.locator('.ソース通知').innerText());
    assert.equal(await area.isVisible(),false);
    await ready.waitFor();
    await open.click();
    await area.waitFor({timeout:80000});
    await visible(last);
    await step('rapid selection verified');
    assert.deepEqual(errors,[]);
    await step('navigation verified');
    }catch(e){
    if(page){
        for(const [index,tab] of page.context().pages().entries()){
            const name=index===0?'state':'state-'+index;
            await tab.screenshot({path:join(folder,name+'.png')}).catch(()=>{});
            await fs.writeFile(join(folder,name+'.txt'),await tab.locator('body').innerText().catch(()=>''));
        }
    }
    throw e;
    }finally{
    await fs.writeFile(stop,'stop');
    await browser?.close();
    assert.equal(await closed,0);
    }
})().catch(e=>{console.error(e);process.exitCode=1;});

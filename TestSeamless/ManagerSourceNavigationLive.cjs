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
(async()=>{
    try{
    let url;
    for(let i=0;i<450&&!url;i++){
        assert.equal(server.exitCode,null);
        try{url=await fs.readFile(launch,'utf8');}catch(e){if(e.code!=='ENOENT')throw e;await wait(200);}
    }
    assert.ok(url);assert.ok(['localhost','127.0.0.1','[::1]'].includes(new URL(url).hostname));
    browser=await chromium.launch({executablePath:process.env.SEAMLESS_TEST_CHROME_EXECUTABLE,headless:true,args:['--disable-background-networking','--disable-extensions','--no-first-run']});
    page=await browser.newPage({viewport:{width:1750,height:1000},locale:'ja-JP'});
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
    assert.deepEqual(errors,[]);
    await step('navigation verified');
    }catch(e){
    if(page){await page.screenshot({path:join(folder,'state.png')}).catch(()=>{});await fs.writeFile(join(folder,'state.txt'),await page.locator('body').innerText().catch(()=>''));}
    throw e;
    }finally{
    await fs.writeFile(stop,'stop');
    await browser?.close();
    assert.equal(await closed,0);
    }
})().catch(e=>{console.error(e);process.exitCode=1;});

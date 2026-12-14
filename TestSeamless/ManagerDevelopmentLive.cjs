const {spawn}=require('node:child_process');
const {readFile,writeFile,access,realpath,unlink,appendFile}=require('node:fs/promises');
const {join,resolve}=require('node:path');
const {chromium}=require(process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY);
const assert=require('node:assert/strict');
const sleep=require('node:timers/promises').setTimeout;
// この試験で作った隔離 v3 のみを対象にする。prepare と release の間に同じソリューションを IDE で試験できる。
const [phase,directory]=process.argv.slice(2);
assert.ok(['prepare','release','profile'].includes(phase));
const profile=phase==='profile';
const currentVersion=profile?4:3;
const releaseConfiguration=profile?'Release-O0':'Release-O3';
const store=resolve(directory);
const output=resolve(store,'..');
assert.match(output,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}$/i);
assert.match(store,/^F:[\\/]Seamless[\\/]manager-inline-[0-9a-f]{32}[\\/]rel-samples-[0-9a-f]{32}$/i);
assert.equal(resolve(store,'..'),output);
const sdk=resolve(process.env.SEAMLESS_PACKAGE_FEED);
const solution=join(output,'solution');
const launch=join(output,'open-'+process.pid), stop=join(output,'stop-'+process.pid);
// 開発ソリューションの SDK を固定したまま、更新した Manager で公開・再読込も確認できる。
const dll=process.env.SEAMLESS_TEST_MANAGER_DLL?resolve(process.env.SEAMLESS_TEST_MANAGER_DLL):join(sdk,'..','Server.dll');
const marker=join(output,profile?'profile-requested':'apply-requested');
const children=[];
let browser,page;
const checkpoint=join(output,'verified-transfer.json');
async function progress(message){
    await appendFile(join(output,phase+'-steps.log'),new Date().toISOString()+' '+message+'\n');
    console.log(message);
}
function run(args,cwd,stopFile){
    const child=spawn('dotnet',args,{windowsHide:true,cwd,stdio:['ignore','inherit','inherit']});
    const closed=new Promise((resolve,reject)=>{child.once('exit',resolve);child.once('error',reject);});
    children.push({child,closed,stopFile});
    return {child,closed};
}
async function exists(p){
    try{await access(p);return true;}catch(e){if(e.code!=='ENOENT')throw e;return false;}
}
async function waitFile(p,child){
    for(let i=0;i<1200;i++){
        if(child.exitCode!==null)throw Error('起動に失敗しました。'+child.exitCode);
        try{const value=await readFile(p,'utf8');if(value)return value;}catch(e){if(e.code!=='ENOENT'&&e.code!=='EBUSY')throw e;}
        await sleep(200);
    }
    throw Error('出力を確認できません。'+p);
}
const button=(page,name)=>page.getByRole('button',{name,exact:true});
async function openManager(server,file){
    const url=await waitFile(file,server.child);
    const manager=await browser.newPage({viewport:{width:1750,height:1000}});
    manager.setDefaultTimeout(45000);
    manager.on('pageerror',e=>console.error(e.message));
    try{await manager.goto(url);}
    catch{throw new Error('試験用 Manager の起動ページに接続できません。');}
    finally{await unlink(file);}
    await manager.getByText('RELサンプル',{exact:true}).first().click();
    return manager;
}
(async()=>{
    try{
        await access(join(sdk,'source-packages.json'));
        await access(dll);
        assert.equal((await realpath(store)).toLowerCase(),store.toLowerCase());
        if(phase==='prepare'){
            assert.ok(!await exists(solution));
            assert.ok(!await exists(checkpoint));
        }else{
            assert.deepEqual(JSON.parse(await readFile(checkpoint,'utf8')),{store,solution,sdk});
            assert.equal((await realpath(solution)).toLowerCase(),solution.toLowerCase());
            assert.equal(JSON.parse(await readFile(join(output,'before-release.json'),'utf8')).Directory,store);
            if(profile){
                assert.equal(await readFile(join(output,'after-release.json'),'utf8'),await readFile(join(output,'before-release.json'),'utf8'));
            }
            assert.ok(!await exists(marker));
        }
        const source=run([dll,'ide-standalone','--root',store,'--launch-file',launch,'--stop-file',stop],process.cwd(),stop);
        browser=await chromium.launch({executablePath:process.env.SEAMLESS_TEST_CHROME_EXECUTABLE,headless:true,args:['--disable-background-networking']});
        const owner=page=await openManager(source,launch);
        await owner.getByText('公開版 v'+currentVersion,{exact:false}).first().waitFor();
        await progress('公開元 v'+currentVersion+' を選択');
        if(phase==='prepare'){
            await button(owner,'開発ソリューションを作成').click();
            const folder=owner.getByLabel('プロジェクト保存先フォルダー');
            await folder.fill(solution);
            await folder.press('Enter');
            await folder.waitFor({state:'hidden',timeout:150000});
            await button(owner,'公開データを取り込む').waitFor();
            await owner.screenshot({path:join(output,'created.png')});
            console.log('作成操作終了');
            await owner.reload();
            await owner.getByText('RELサンプル',{exact:true}).first().click();
        }
        await button(owner,'プロジェクトを開く').waitFor();
        await owner.screenshot({path:join(output,'owner.png')});
        await access(join(solution,'RELサンプル.slnx'));
        const serverFile=join(solution,'Server','Program.cs');
        const serverText=await readFile(serverFile,'utf8');
        const clientFile=join(solution,'Client','Program.cs');
        const clientText=await readFile(clientFile,'utf8');
        const ready=join(solution,'.seamless','headless-launch');
        const end=join(solution,'.seamless','headless-stop');

        if(phase==='prepare'){
            assert.ok(serverText.includes('if(development){ManagerBrowserLauncher.Open('));
            await writeFile(serverFile,serverText.slice(0,serverText.indexOf('if(development){ManagerBrowserLauncher.Open('))+
                'if(!development)throw new InvalidOperationException();\n'+
                'var folder=Path.Combine(root,".seamless");\n'+
                'await File.WriteAllTextAsync(Path.Combine(folder,"headless-launch"),host.Manager.Sessions.CreateLaunch().Url,stop.Token);\n'+
                'while(!File.Exists(Path.Combine(folder,"headless-stop")))await Task.Delay(200,stop.Token);\n');

            await writeFile(clientFile,clientText+
                '\nvar page=await database.在庫切れ商品Async(100,stop.Token);\n'+
                'if(page.Rows.Count!=1||page.Rows[0].商品ID!=2||page.Rows[0].名前!="みかん"||page.Rows[0].在庫数!=0)throw new InvalidDataException();\n'+
                'Console.WriteLine("stock OK");\n');
        }
        const build=async configuration=>{
            const cmd=run(['build','RELサンプル.slnx','-c',configuration,'-p:SeamlessCompilerOptimization=Off','-m:1','-nr:false','-p:UseSharedCompilation=false'],solution);
            assert.equal(await cmd.closed,0);
        };
        if(phase==='prepare')await build('Debug-O3');
        await button(owner,'プロジェクトを開く').click();
        const sourcePath=owner.getByLabel('サーバー側のソースパス');await sourcePath.waitFor();
        await owner.screenshot({path:join(output,'reopen.png')});
        assert.equal(resolve(await sourcePath.inputValue()),join(solution,'Server','Server.csproj'));
        await button(owner,'公開データを取り込む').waitFor();
        await progress('同じ開発先を再度開きました');
        if(phase==='prepare'){
            const app=name=>join(solution,name,'bin','Debug-O3','Off','net10.0','Seamless.User'+name+'.dll');
            const test=run([app('Server'),'--development','.'],solution,end);
            const target=page=await openManager(test,ready);
            const client=run([app('Client'),'--development','.'],solution);
            assert.equal(await client.closed,0);
            for(const [language,text] of [['C#','from a in q.在庫切れ商品 select a'],['REL','在庫切れ商品'],['SQL','SELECT * FROM 在庫切れ商品']]){
                await target.getByRole('tab',{name:language+'クエリ',exact:true}).click();
                await target.getByRole('tab',{name:language+'クエリ',exact:true,selected:true}).waitFor();
                const editor=target.locator('section[data-query-run-scope]:visible textarea');
                await editor.fill(text);
                await editor.press('Control+Enter');
                await target.waitForFunction(()=>Array.from(document.querySelectorAll('input.セル入力')).some(input=>input.value==='みかん'&&input.getClientRects().length));
                const cells=await target.locator('input.セル入力:visible').evaluateAll(items=>items.map(item=>item.value));
                console.log(language,cells);
                assert.ok(cells.includes('2')&&cells.includes('みかん')&&cells.includes('0'));
            }
            await target.screenshot({path:join(output,'test.png')});
            page=owner;
            await button(owner,'公開データを取り込む').click();
            await button(owner,'退避して置き換える').waitFor({timeout:120000});
            const confirmation=await owner.getByLabel('テスト用 DB の行を置き換える').innerText();
            console.log('確認',confirmation);
            assert.match(confirmation,/テスト用 DB v[0-9]+ を置き換え/);
            assert.match(confirmation,/公開版 v3 .*検証後 18 行/);
            await owner.screenshot({path:join(output,'transfer.png')});
            await button(owner,'退避して置き換える').click();
            await button(owner,'公開データを取り込む').waitFor({timeout:120000});
            console.log('取得結果',await owner.locator('p.状態通知:visible').allTextContents());
            await owner.getByText('に切り替えました。前回の退避先',{exact:false}).first().waitFor();
            await progress('Manager 取得を実行');
            await writeFile(checkpoint,JSON.stringify({store,solution,sdk}),{flag:'wx'});
            return;
        }
        const relFile=join(solution,'Server','Database','見本.rel');
        const before=await readFile(relFile,'utf8');
        const original='顧客の注文(int 顧客ID)';
        const renamed='顧客の注文(int 対象顧客)';
        if(!profile&&before.includes(original)){
            assert.ok(before.includes('注文.顧客ID == 顧客ID'));
            await writeFile(relFile,before.replace(original,renamed).replace('注文.顧客ID == 顧客ID','注文.顧客ID == 対象顧客'));
        }else{
            assert.ok(before.includes(renamed)&&before.includes('注文.顧客ID == 対象顧客'));
        }
        if(!profile)await writeFile(join(solution,'Server','Database','追加.cs'),'namespace RELサンプル; internal static class 追加{internal const int 版=4;}\n',{flag:'wx'});
        await build(releaseConfiguration);
        await progress(releaseConfiguration+' / Off ビルド完了');
        if(profile){
            // 前回公開した入力をそのまま使う。ファイルの増減による同期停止がないことも確認する。
            await owner.getByText('同期基準 v4',{exact:false}).first().waitFor();
            assert.equal(await button(owner,'プロジェクトを再評価').count(),0);
        }else{
            await button(owner,'プロジェクトを再評価').click();
        }
        await owner.getByText('追加.cs',{exact:false}).first().waitFor();
        await progress('評価済み入力に追加.cs を確認');
        const configuration=owner.getByLabel('プロジェクトのビルド構成');
        const compiler=owner.getByLabel('C# 最適化',{exact:true});
        await configuration.selectOption(releaseConfiguration);
        await owner.getByText('ビルド構成を '+releaseConfiguration,{exact:false}).first().waitFor({timeout:75000});
        if(await compiler.inputValue()!=='Off'){
            await compiler.selectOption('Off');
            await owner.getByText(releaseConfiguration+' / C# Off',{exact:false}).first().waitFor({timeout:75000});
        }
        await button(owner,'DB下書きへ反映').click();
        await button(owner,'プロジェクトを開く').waitFor({timeout:120000});
        await progress('DB 下書きへ反映');
        const validated=owner.locator('[data-manager-clock-action^="apply:"]:visible:enabled').first();
        if(profile){
            assert.equal(await validated.count(),0);
            await progress('定義変更なし。取り込み前に適用できないことを確認');
        }else{
            await validated.waitFor({timeout:600000});
            await progress('下書き検証完了');
        }
        await button(owner,'プロジェクトを開く').click();
        await sourcePath.waitFor();
        assert.equal(resolve(await sourcePath.inputValue()),join(solution,'Server','Server.csproj'));
        if(!await owner.getByLabel('ビルド済みDLLのパス').isVisible())await owner.getByText('ビルド成果物を検査',{exact:true}).click();
        const release=join(solution,'Server','bin',releaseConfiguration,'Off','net10.0','Database','Seamless.UserDatabase.dll');
        await owner.getByLabel('ビルド済みDLLのパス').fill(release);
        await button(owner,'検査').click();
        await button(owner,'この成果物を取り込む').waitFor({timeout:120000});
        await owner.screenshot({path:join(output,phase+'-checked.png')});
        await button(owner,'この成果物を取り込む').click();
        await button(owner,'この変更を適用').first().waitFor({timeout:120000});
        await progress('検査済みの Release DLL を取り込みました');
        if(profile)await owner.getByText('定義一致・成果物相違',{exact:false}).first().waitFor();
        await owner.screenshot({path:join(output,phase+'-imported.png')});
        await validated.waitFor({timeout:600000});
        await owner.getByText('公開版 v'+currentVersion,{exact:false}).first().waitFor();
        await progress('取り込んだ DLL の検証完了');
        // 中断後は台帳から結果を確認する。適用要求を自動再送しない。
        await writeFile(marker,new Date().toISOString(),{flag:'wx'});
        await validated.click();
        await progress('適用要求を送信');
        await owner.locator('.DBツリー公開版:visible').filter({hasText:new RegExp('^公開版 v'+(currentVersion+1)+'$')}).waitFor({timeout:600000});
        await owner.screenshot({path:join(output,phase+'-released.png')});
        const workspace=JSON.parse(await readFile(join(solution,'.seamless','workspace.json'),'utf8'));
        assert.equal(workspace.current.baseVersion,currentVersion+1);
        await button(owner,'プロジェクトを開く').click();
        await sourcePath.waitFor();
        assert.equal(resolve(await sourcePath.inputValue()),join(solution,'Server','Server.csproj'));
        await owner.getByText('同期基準 v'+(currentVersion+1),{exact:false}).first().waitFor();
        await progress('適用した版と同じ基準で再度開きました');
        await progress('明示適用完了');
    }catch(error){
        if(page){
            console.log((await page.locator('body').innerText()).slice(-1300));
            await page.screenshot({path:join(output,'failure.png')});
        }
        throw error;
    }finally{
        await browser?.close();
        for(const {child,closed,stopFile} of children.reverse()){
            if(child.exitCode!==null)continue;
            if(stopFile)await writeFile(stopFile,'stop');
            let timer;
            await Promise.race([closed,new Promise(resolve=>{timer=setTimeout(resolve,15000);})]);
            clearTimeout(timer);
            if(child.exitCode===null){child.kill();await closed;}
        }
    }
})().catch(e=>{console.error(e.message);process.exitCode=1;});

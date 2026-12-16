// 通信条件ごとに C# クエリ欄の入力結果と転送量を記録する。
// 使い方:
//   node measure.mjs --server <Server.exe> --work <F:\Seamless\... の空のフォルダー> [--mode <記録の名前。省くと current>]
//                    [--conditions all|<条件名>,...] [--interval 80] [--text "q.Orders.Count()"] [--attempts 3]
// サーバー・中継・ヘッドレス Edge を自分で起動し、終わると止める。結果は <work>/results-<mode>.json と .md に書く。
// 条件ごとに、新しい一回限りの起動 URL(Server.exe manager --root)と新しい Edge を使い、前の条件の画面や接続を持ち込まない。
import fs from 'node:fs';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { setTimeout as 待つ } from 'node:timers/promises';
import { 引数を読む, 条件を読む, 条件一覧, 中継を開始, 中継ポート, サーバーポート } from './relay.mjs';

let 経過ファイル = null;
// 途中で止まったときに場所が分かるよう、各段階をファイルへ書く(標準出力は強制終了で失われることがある)。
const 経過 = 文 => { const 行 = `${new Date().toISOString()} ${文}`; console.error(行); if (経過ファイル) fs.appendFileSync(経過ファイル, 行 + '\n'); };

async function ファイルを待つ(file, 秒, 子) {
    const 期限 = Date.now() + 秒 * 1000;
    while (Date.now() < 期限) {
        if (子.exitCode !== null || 子.signalCode !== null) throw new Error(`${path.basename(file)} の作成前に終了しました (${子.exitCode ?? 子.signalCode})。`);
        if (fs.existsSync(file)) return;
        await 待つ(200);
    }
    throw new Error(`${file} ができませんでした。`);
}

function サーバーを起動(exe, work) {
    const launch = path.join(work, 'launch.url'), stop = path.join(work, 'stop.request');
    const 子 = spawn(exe, ['ide-server', '--root', path.join(work, 'root'), '--manager-https',
        '--manager-port', String(サーバーポート), '--manager-public-port', String(中継ポート), '--launch-file', launch, '--stop-file', stop],
        { cwd: path.dirname(exe), stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
    // サーバーの出力は読み続ける(読まないと出力が詰まって止まる)。画面の接続が切れた理由もここに出る。
    const 出力 = fs.createWriteStream(path.join(work, 'server.log'));
    const 終了 = new Promise(resolve => 子.once('close', code => { 出力.end(); resolve(code); }));
    let 標準エラー = '';
    子.on('error', 誤り => { 標準エラー = 誤り.message; });
    子.stdout.on('data', 塊 => 出力.write(塊));
    子.stderr.on('data', 塊 => { 標準エラー += 塊; 出力.write(塊); });
    return { 子, 終了, launch, stop, 標準エラー: () => 標準エラー };
}

// 稼働中のサーバーから、新しい一回限りの起動 URL を受け取る。
function 起動URLを作る(exe, work, 番号) {
    const file = path.join(work, `launch-${番号}.url`);
    const 結果 = spawnSync(exe, ['manager', '--root', path.join(work, 'root'), '--launch-file', file], { cwd: path.dirname(exe), windowsHide: true, timeout: 60000 });
    if (結果.status !== 0 || !fs.existsSync(file)) throw new Error(`起動 URL を作れませんでした: ${結果.stderr?.toString().trim()}`);
    const url = fs.readFileSync(file, 'utf8').trim();
    fs.rmSync(file, { force: true });
    return url;
}

async function Edgeを起動(profile) {
    const exe = ['C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe'].find(fs.existsSync);
    if (!exe) throw new Error('Microsoft Edge が見つかりません。');
    fs.mkdirSync(path.dirname(profile), { recursive: true });
    profile = fs.mkdtempSync(profile + '-');
    // 互換性確認による別 PID での再起動を避け、所有する子プロセスの寿命を直接追跡する。
    const 子 = spawn(path.normalize(exe), ['--edge-skip-compat-layer-relaunch', '--disable-background-mode', '--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run', '--window-size=1400,900', 'about:blank'],
        { stdio: 'ignore', windowsHide: true });
    const 終了 = new Promise(resolve => 子.once('close', resolve));
    let CDP;
    const 止める = async () => {
        CDP?.閉じる();
        if (子.pid && 子.exitCode === null && 子.signalCode === null) {
            子.kill();
        }
        await 終了;
    };
    try {
        await new Promise((resolve, reject) => { 子.once('spawn', resolve); 子.once('error', reject); });
        const port = path.join(profile, 'DevToolsActivePort');
        await ファイルを待つ(port, 60, 子);
        const [番号] = fs.readFileSync(port, 'utf8').split('\n');
        const 一覧 = await (await fetch(`http://127.0.0.1:${番号}/json/list`)).json();
        const ページ = 一覧.find(項目 => 項目.type === 'page');
        CDP = await CDPにつなぐ(ページ.webSocketDebuggerUrl);
        return { CDP, 止める };
    } catch (誤り) {
        await 止める();
        throw 誤り;
    }
}

async function CDPにつなぐ(url) {
    const ws = new WebSocket(url);
    await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
    let 番号 = 0;
    const 待ち = new Map(), 受け手 = new Map();
    ws.onclose = () => {
        for (const 呼出し of 待ち.values()) 呼出し.reject(new Error('応答前に Edge との接続が閉じました。'));
        待ち.clear();
    };
    ws.onmessage = 届いた => {
        const 内容 = JSON.parse(届いた.data);
        if (内容.id && 待ち.has(内容.id)) {
            const { resolve, reject } = 待ち.get(内容.id); 待ち.delete(内容.id);
            if (内容.error) reject(new Error(内容.error.message)); else resolve(内容.result);
        } else if (内容.method) for (const 手 of 受け手.get(内容.method) ?? []) 手(内容.params);
    };
    // 応答が来ない呼び出しで止まり続けないよう、すべての呼び出しに期限を付ける。
    const 送る = (method, params = {}, 秒 = 60) => new Promise((resolve, reject) => {
        if (ws.readyState !== WebSocket.OPEN) throw new Error('Edge との接続が閉じています。');
        const id = ++番号;
        const 時計 = setTimeout(() => { 待ち.delete(id); reject(new Error(`${method} の応答が ${秒} 秒来ません。`)); }, 秒 * 1000);
        待ち.set(id, { resolve: 値 => { clearTimeout(時計); resolve(値); }, reject: 誤り => { clearTimeout(時計); reject(誤り); } });
        ws.send(JSON.stringify({ id, method, params }));
    });
    const 評価 = async 式 => {
        const 結果 = await 送る('Runtime.evaluate', { expression: 式, awaitPromise: true, returnByValue: true }, 30);
        if (結果.exceptionDetails) throw new Error(結果.exceptionDetails.exception?.description ?? 結果.exceptionDetails.text);
        return 結果.result.value;
    };
    const 聞く = (method, 手) => 受け手.set(method, [...(受け手.get(method) ?? []), 手]);
    return { 送る, 評価, 聞く, 閉じる: () => ws.close() };
}

async function 条件を待つ(CDP, 式, 秒, 説明) {
    const 期限 = Date.now() + 秒 * 1000;
    while (Date.now() < 期限) { if (await CDP.評価(式)) return; await 待つ(200); }
    throw new Error(`${説明} を待ちきれませんでした。`);
}

async function キーを押す(CDP, 文字) {
    await CDP.送る('Input.dispatchKeyEvent', { type: 'keyDown', key: 文字, text: 文字, unmodifiedText: 文字 });
    await CDP.送る('Input.dispatchKeyEvent', { type: 'keyUp', key: 文字 });
}

const 操作できる = `!!document.querySelector('.管理ワークスペース[data-interactive-ready="true"]')`;
const DB名 = `[...document.querySelectorAll('.対象名')].find(e=>e.textContent.trim()==='UxMeasure')`;
const 追加ボタン = `[...document.querySelectorAll('button')].find(b=>(b.getAttribute('aria-label')||b.textContent).includes('データベースを追加'))`;
const クエリのタブ = `[...document.querySelectorAll('[role=tab]')].find(t=>t.textContent.trim()==='C#クエリ')`;

// 計測用の DB を用意し、C# クエリの欄を開いて、計測の仕掛けを入れる。
async function 入力欄を準備(CDP) {
    // 先に描かれた HTML ではなく、サーバーとつながって操作できる状態を待つ。
    await 条件を待つ(CDP, 操作できる, 90, '画面が操作できる状態');
    // 操作できる状態になっても、DB の一覧はまだ読み込み中のことがある。どちらかが出るまで待つ。
    await 条件を待つ(CDP, `!!(${DB名}||${追加ボタン})`, 60, 'DB の一覧');
    if (!await CDP.評価(`!!${DB名}`)) {
        await 条件を待つ(CDP, `(()=>{if(document.querySelector('[data-tree-name-editor]'))return true;${追加ボタン}?.click();return false;})()`, 60, 'DB名の入力欄');
        await CDP.評価(`document.querySelector('[data-tree-name-editor]').focus()`);
        await CDP.送る('Input.insertText', { text: 'UxMeasure' });
        await CDP.送る('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
        await CDP.送る('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
    }
    // DB を選ぶと C# クエリのタブが出る。画面の描き直しでクリックが落ちることがあるので、出るまで押し直す。
    await 条件を待つ(CDP, `(()=>{if(${クエリのタブ})return true;${DB名}?.click();return false;})()`, 60, 'DB の選択');
    await 条件を待つ(CDP, `(()=>{const t=${クエリのタブ};if(t?.getAttribute('aria-selected')==='true')return true;if(t&&!t.disabled)t.click();return false;})()`, 60, 'C# クエリのタブの選択');
    await 条件を待つ(CDP, `[...document.querySelectorAll('.色付きコード')].some(r=>r.getClientRects().length&&!r.querySelector('textarea').readOnly)`, 60, 'C# クエリの入力欄');
    await CDP.評価(`(()=>{
        const root=[...document.querySelectorAll('.色付きコード')].find(r=>r.getClientRects().length&&!r.querySelector('textarea').readOnly);
        const ta=root.querySelector('textarea');ta.focus();ta.select();document.execCommand('delete');
        const 記録={灰色:[],書き換え:[],灰色の開始:()=>st};window.__計測=記録;let st=null;
        new MutationObserver(()=>{const w=root.dataset.待機中==='true';if(w&&st==null)st=performance.now();else if(!w&&st!=null){記録.灰色.push(performance.now()-st);st=null;}})
            .observe(root,{attributes:true,attributeFilter:['data-待機中']});
        const d=Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value');
        Object.defineProperty(ta,'value',{configurable:true,get(){return d.get.call(this)},set(v){記録.書き換え.push({前:d.get.call(this),後:v});d.set.call(this,v);}});
        window.__入力欄=ta;return true;})()`);
    await 待つ(1500);
}

async function 一回測る(設定, 条件, 回) {
    const 中継 = await 中継を開始({ listen: 中継ポート, targetHost: '127.0.0.1', targetPort: サーバーポート, rtt: 条件.rtt, bps: 条件.bps });
    let Edge;
    try {
        const url = 起動URLを作る(設定.server, 設定.work, `${条件.rtt}-${条件.bps}-${回}`);
        Edge = await Edgeを起動(path.join(設定.work, 'edge', `${条件.rtt}-${条件.bps}-${回}`));
        const 記録 = [];
        const 時刻 = () => Math.round(performance.now() - 開始時刻);
        const 開始時刻 = performance.now();
        Edge.CDP.聞く('Network.webSocketCreated', 値 => 記録.push(`${時刻()} WS開 ${値.url.replace(/\?.*/, '')}`));
        Edge.CDP.聞く('Network.webSocketClosed', () => 記録.push(`${時刻()} WS閉`));
        Edge.CDP.聞く('Network.loadingFailed', 値 => 記録.push(`${時刻()} 失敗 ${値.errorText}`));
        Edge.CDP.聞く('Runtime.consoleAPICalled', 値 => { if (値.type !== 'debug') 記録.push(`${時刻()} ${値.type} ${値.args.map(a => a.value ?? '').join(' ').slice(0, 160)}`); });
        await Edge.CDP.送る('Network.enable');
        await Edge.CDP.送る('Runtime.enable');
        await Edge.CDP.送る('Page.enable');
        await Edge.CDP.送る('Page.navigate', { url });
        await 入力欄を準備(Edge.CDP).catch(誤り => { 経過('ブラウザーの記録: ' + JSON.stringify(記録.slice(-12))); throw 誤り; });
        経過(`準備の間に中継を通った量: ${JSON.stringify(中継.数)} 記録: ${JSON.stringify(記録.slice(-6))}`);
        await Edge.CDP.評価(`window.__計測.灰色.length=0;window.__計測.書き換え.length=0;true`);
        中継.数を戻す();
        const 開始 = performance.now();
        let 打鍵数 = 0;
        for (const 文字 of 設定.本文) {
            await キーを押す(Edge.CDP, 文字);
            打鍵数++;
            await 待つ(設定.間隔);
        }
        const 打鍵ms = performance.now() - 開始;
        await 待つ(Math.max(3000, 条件.rtt * 10));
        const 数 = { ...中継.数 };
        if (数.上り量 === 0) 経過('打鍵の間のブラウザーの記録: ' + JSON.stringify(記録.slice(-12)));
        // 終わった時点でまだ色が消えている区間も、そこまでの長さで数える(数えないと、ずっと消えている場合が0回に見える)。
        const 画面 = await Edge.CDP.評価(`(()=>{const s=window.__計測.灰色の開始();return {値:window.__入力欄.value,カーソル:window.__入力欄.selectionStart,選択末尾:window.__入力欄.selectionEnd,
            灰色:[...window.__計測.灰色,...(s==null?[]:[performance.now()-s])],終了時に灰色:s!=null,書き換え:window.__計測.書き換え.length};})()`);
        const 灰色 = 画面.灰色.slice().sort((a, b) => a - b);
        return {
            条件: 条件.名前, 往復の遅れms: 条件.rtt, 帯域bps: 条件.bps, 試行: 回, 打鍵数, 打鍵ms: Math.round(打鍵ms),
            // selectionStart と selectionEnd は打鍵数とは異なり UTF-16 単位。
            文字が正しい: 画面.値 === 設定.本文, カーソルが末尾: 画面.カーソル === 画面.値.length && 画面.選択末尾 === 画面.カーソル, 最終の値: 画面.値,
            スクリプトの書き換え回数: 画面.書き換え, 上り回数: 数.上り回数, 上り量: 数.上り量, 下り回数: 数.下り回数, 下り量: 数.下り量,
            色が消えた回数: 灰色.length, 終了時も色が消えていた: 画面.終了時に灰色, 色が消えた合計ms: Math.round(灰色.reduce((a, b) => a + b, 0)),
            色が消えた中央値ms: 灰色.length ? Math.round(灰色[灰色.length >> 1]) : 0, 色が消えた最大ms: 灰色.length ? Math.round(灰色.at(-1)) : 0,
        };
    } finally {
        try { await Edge?.止める(); } finally { await 中継.閉じる(); }
    }
}

// 打った文字がサーバーへ届いていない計測は、画面がつながっていなかったとみなして測り直す。
async function 一条件を測る(設定, 条件) {
    let 最後;
    for (let 回 = 1; 回 <= 設定.試行回数; 回++) {
        try {
            const 行 = await 一回測る(設定, 条件, 回);
            if (!行.文字が正しい || !行.カーソルが末尾) return { ...行, 失敗: '入力本文またはカーソル位置が不一致' };
            if (行.上り量 > 0) return 行;
            最後 = { ...行, 失敗: 'サーバーへの送信がなかった' };
        } catch (誤り) { 最後 = { 条件: 条件.名前, 往復の遅れms: 条件.rtt, 帯域bps: 条件.bps, 試行: 回, 失敗: 誤り.message }; }
        経過(`測り直し: ${JSON.stringify(最後)}`);
    }
    return 最後;
}

function 表にする(mode, 結果) {
    const 列 = ['条件', '失敗', '試行', '文字が正しい', 'カーソルが末尾', 'スクリプトの書き換え回数', '上り回数', '上り量', '下り量', '色が消えた回数', '終了時も色が消えていた', '色が消えた合計ms', '色が消えた中央値ms', '色が消えた最大ms'];
    return [`# 比較試験の結果(${mode})`, '', '上り・下りは中継を通ったバイト数(TLS で暗号化したままの量)。', '',
        `| ${列.join(' | ')} |`, `| ${列.map(() => '---').join(' | ')} |`,
        ...結果.map(行 => `| ${列.map(名 => String(行[名] ?? '').replace(/\n/g, ' ')).join(' | ')} |`), ''].join('\n');
}

async function 主() {
    const 値 = 引数を読む(process.argv.slice(2));
    値.mode ??= 'current';
    if (!値.server || !値.work) throw new Error('--server <Server.exe> --work <フォルダー> を指定してください。');
    const 条件 = !値.conditions || 値.conditions === 'all' ? 条件一覧 : 値.conditions.split(',').map(条件を読む);
    値.server = path.resolve(値.server);
    値.work = path.resolve(値.work);
    const 設定 = { server: 値.server, work: 値.work, 本文: 値.text ?? 'q.Orders.Where(x => x.Id > 0).Count()', 間隔: Number(値.interval ?? 80), 試行回数: Number(値.attempts ?? 3) };
    if (!Number.isSafeInteger(設定.試行回数) || 設定.試行回数 < 1) throw new Error('--attempts は正の整数で指定してください。');
    if (!Number.isFinite(設定.間隔) || 設定.間隔 < 0) throw new Error('--interval は0以上のミリ秒で指定してください。');
    if (!値.mode || /[<>:"/\\|?*]/u.test(値.mode)) throw new Error('--mode はファイル名に使える記録名で指定してください。');
    fs.mkdirSync(値.work, { recursive: true });
    if (fs.readdirSync(値.work).length) throw new Error('--work には空の専用フォルダーを指定してください。');
    const 記録先 = path.join(値.work, 'progress.log');
    fs.writeFileSync(記録先, '', { flag: 'wx' });
    経過ファイル = 記録先;
    経過(`開始 mode=${値.mode} 条件=${条件.length}件`);
    const サーバー = サーバーを起動(値.server, 値.work);
    try {
        await ファイルを待つ(サーバー.launch, 120, サーバー.子).catch(誤り => { throw new Error(`${誤り.message} ${サーバー.標準エラー()}`); });
        fs.rmSync(サーバー.launch, { force: true });
        経過('サーバーが起動した');
        const 結果 = [];
        for (const 一つ of 条件) {
            経過(`測定 ${一つ.名前}`);
            const 行 = await 一条件を測る(設定, 一つ);
            結果.push(行);
            経過(JSON.stringify(行));
        }
        fs.writeFileSync(path.join(値.work, `results-${値.mode}.json`), JSON.stringify({ mode: 値.mode, 本文: 設定.本文, 間隔ms: 設定.間隔, 結果 }, null, 2));
        fs.writeFileSync(path.join(値.work, `results-${値.mode}.md`), 表にする(値.mode, 結果));
        if (結果.some(行 => 行.失敗)) throw new Error('測定に失敗した条件があります。結果ファイルを確認してください。');
    } finally {
        if (サーバー.子.exitCode === null && サーバー.子.signalCode === null) fs.writeFileSync(サーバー.stop, '');
        const 終了 = await Promise.race([サーバー.終了, 待つ(30000, undefined, { ref: false })]);
        if (終了 === undefined) {
            サーバー.子.kill();
            throw new Error('サーバーが停止要求に応答しませんでした。');
        }
    }
}

try { await 主(); 経過('終了'); }
catch (誤り) { 経過(`失敗: ${誤り.message}`); process.exitCode = 1; }

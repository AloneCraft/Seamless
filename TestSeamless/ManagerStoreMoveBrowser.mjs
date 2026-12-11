import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const [launchFile, artifacts, edge, volume, stage] = process.argv.slice(2);
assert.ok(launchFile && artifacts && edge && volume);
const profile = path.join(artifacts, 'edge-profile');
const browser = spawn(edge, ['--headless=new', '--no-first-run', '--disable-background-networking',
    '--disable-sync', '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'],
    { windowsHide: true, stdio: 'ignore' });
const closed = once(browser, 'exit');
let socket;
let call;
let step = 'Edge 起動';
try {
    const portFile = path.join(profile, 'DevToolsActivePort');
    const port = await until(async () => {
        try { return (await readFile(portFile, 'utf8')).split(/\r?\n/)[0]; }
        catch (error) { if (error.code !== 'ENOENT' && error.code !== 'EBUSY') throw error; }
    });
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
    socket = new WebSocket(pages.find(page => page.type === 'page').webSocketDebuggerUrl);
    await once(socket, 'open');
    let sequence = 0;
    call = (method, params = {}) => new Promise((resolve, reject) => {
        const id = ++sequence;
        function answer(event) {
            const message = JSON.parse(event.data);
            if (message.id !== id) return;
            socket.removeEventListener('message', answer);
            if (message.error) reject(new Error(message.error.message));
            else resolve(message.result);
        }
        socket.addEventListener('message', answer);
        socket.send(JSON.stringify({ id, method, params }));
    });

    await call('Emulation.setDeviceMetricsOverride', { width: 1680, height: 1050, deviceScaleFactor: 1, mobile: false });
    step = '所有者認証';
    const launch = new URL((await readFile(launchFile, 'utf8')).trim());
    await call('Page.navigate', { url: launch.href });
    await until(() => evaluate(`location.origin===${JSON.stringify(launch.origin)}&&Boolean(document.querySelector('aside.ナビゲーション'))`));

    step = '物理構成';
    const physical = '[data-対象-id="physical-topology"]';
    await until(() => evaluate(`(()=>{if(document.querySelector('section.物理構成'))return true;document.querySelector(${JSON.stringify(physical)})?.click();return false})()`));
    const store = 'section.物理構成 .物理配置操作 select';
    step = '専用ストア選択';
    await until(() => choose(store, 0, 'Native / Table:Rows', 'text'));
    step = '宛先ボリューム選択';
    await until(() => choose(store, 1, volume, 'value'));

    step = '移動開始';
    const startMove = 'section.物理構成 button[data-manager-clock-action^="store-move:"]:enabled';
    await until(() => evaluate(`Boolean(document.querySelector(${JSON.stringify(startMove)}))`));
    await evaluate(`document.querySelector(${JSON.stringify(startMove)}).click()`);
    const moving = '.表ストア線 .転送中';
    const target = 'button.表ストア[aria-label="Native / Rows 転送中"]';
    const source = 'button.表ストア[aria-label="Native / Rows 移動元"]';
    await until(() => evaluate(`Boolean(document.querySelector(${JSON.stringify(moving)})&&document.querySelector(${JSON.stringify(target)})&&document.querySelector(${JSON.stringify(source)}))`));
    const timeline = 'manager-stopwatch[data-clock-key^="store-move:"]:not([hidden])';
    await until(() => evaluate(`document.querySelector(${JSON.stringify(timeline)})?.querySelectorAll('.進捗タイムライン [role="progressbar"]').length === 2`));

    step = 'アニメーションとツールチップ';
    const animation = await evaluate(`getComputedStyle(document.querySelector(${JSON.stringify(moving)})).animationName`);
    assert.notEqual(animation, 'none');
    const offset = await evaluate(`getComputedStyle(document.querySelector(${JSON.stringify(moving)})).strokeDashoffset`);
    await until(() => evaluate(`getComputedStyle(document.querySelector(${JSON.stringify(moving)})).strokeDashoffset!==${JSON.stringify(offset)}`));
    await evaluate(`document.querySelector(${JSON.stringify(target)}).scrollIntoView({block:'center',inline:'center'})`);
    const pointer = await evaluate(`(()=>{const r=document.querySelector(${JSON.stringify(target)}).getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
    await call('Input.dispatchMouseEvent', { type: 'mouseMoved', ...pointer });
    const tooltip = `${target} [role="tooltip"]`;
    await until(() => evaluate(`getComputedStyle(document.querySelector(${JSON.stringify(tooltip)})).display!=='none'`));
    assert.equal(await evaluate(`document.querySelector(${JSON.stringify(tooltip)}).textContent.trim()`), 'Native / Rows');
    await screenshot('moving.png');

    step = 'テーブルへの遷移';
    await evaluate(`document.querySelector(${JSON.stringify(target)}).click()`);
    await until(() => evaluate(`document.querySelector('section.物理構成')===null&&Boolean(document.querySelector('main [data-文書対象="Rows"]')?.getClientRects().length)`));
    await screenshot('table.png');
    await writeFile(path.join(artifacts, 'browser.json'), JSON.stringify({ volume, animation, tooltip: 'Native / Rows', table: 'Rows' }, null, 2));
    if (stage === 'published') await writeFile(path.join(artifacts, 'release-copy'), '');
} catch (error) {
    if (call) await screenshot('failure.png').catch(() => {});
    throw new Error(`Manager のストア移動受入に失敗しました（${step}）。`, { cause: error });
} finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 0, method: 'Browser.close' }));
    if (!await Promise.race([closed.then(() => true), delay(5000, false)])) browser.kill();
    socket?.close();
    await closed;
}

async function until(check) {
    const deadline = Date.now() + 45000;
    while (Date.now() < deadline) {
        const result = await check();
        if (result) return result;
        await delay(100);
    }
    throw new Error('画面が期待する状態になりませんでした。');
}

async function evaluate(expression) {
    const result = await call('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? result.exceptionDetails.text);
    return result.result.value;
}

function choose(selector, index, value, field) {
    return evaluate(`(()=>{const s=document.querySelectorAll(${JSON.stringify(selector)})[${index}];
        const o=[...s?.options??[]].find(item=>item[${JSON.stringify(field)}].trim()===${JSON.stringify(value)});
        if(!o)return false;s.value=o.value;s.dispatchEvent(new Event('change',{bubbles:true}));return true})()`);
}

async function screenshot(name) {
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    await writeFile(path.join(artifacts, name), Buffer.from(data, 'base64'));
}

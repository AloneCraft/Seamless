'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { PassThrough } = require('node:stream');
const { ManagementBridgeClient } = require('./managementBridge');

function createFakeSpawn(handler) {
    const calls = [];
    const spawnFn = (command, args, options) => {
        calls.push({ command, args, options });
        const child = new EventEmitter();
        child.stdin = new PassThrough();
        child.stdout = new PassThrough();
        child.stderr = new PassThrough();
        child.kill = () => child.emit('close', 0);
        let inputBuffer = '';
        child.stdin.setEncoding('utf8');
        child.stdin.on('data', chunk => {
            inputBuffer += chunk;
            while (true) {
                const index = inputBuffer.indexOf('\n');
                if (index < 0) {
                    break;
                }
                const line = inputBuffer.slice(0, index).trim();
                inputBuffer = inputBuffer.slice(index + 1);
                if (!line) {
                    continue;
                }
                const request = JSON.parse(line);
                const response = handler(request);
                // チャンク分割を模擬して 2 回に分けて返す。
                const text = JSON.stringify(response) + '\n';
                const mid = Math.floor(text.length / 2);
                child.stdout.write(text.slice(0, mid));
                child.stdout.write(text.slice(mid));
            }
        });
        return child;
    };
    return { spawnFn, calls };
}

test('分割チャンクの JSON-Lines 応答を正しく対応付けて返す', async () => {
    const { spawnFn, calls } = createFakeSpawn(request => ({
        id: request.id,
        ok: true,
        result: { method: request.method, protocolVersion: 1 }
    }));
    const client = new ManagementBridgeClient('G:\\bin\\Server.dll', 'G:\\Sol', { spawn: spawnFn });
    const result = await client.request('ping');
    assert.deepEqual(result, { method: 'ping', protocolVersion: 1 });
    assert.equal(calls.length, 1);
    assert.deepEqual(calls[0].args, ['G:\\bin\\Server.dll', 'ide-management-bridge', '--solution', 'G:\\Sol']);
    client.dispose();
});

test('ok=false の応答は errorCode 付きの Error として拒否する', async () => {
    const { spawnFn } = createFakeSpawn(request => ({
        id: request.id,
        ok: false,
        errorCode: 'SolutionRequired',
        message: 'ソリューションを開いてください。'
    }));
    const client = new ManagementBridgeClient('Server.dll', undefined, { spawn: spawnFn });
    await assert.rejects(() => client.request('status'), error => {
        assert.equal(error.code, 'SolutionRequired');
        assert.match(error.message, /ソリューション/);
        return true;
    });
    client.dispose();
});

test('進み具合を渡し、取り消しは対象の要求番号で伝える', async () => {
    const received = [];
    const spawnFn = () => {
        const child = new EventEmitter();
        child.stdin = new PassThrough();
        child.stdout = new PassThrough();
        child.kill = () => child.emit('close', 0);
        const write = message => child.stdout.write(JSON.stringify(message) + '\n');
        child.stdin.setEncoding('utf8');
        // 実際の子プロセスと同じく、書き込みが終わった後に答える。
        child.stdin.on('data', line => setImmediate(() => {
            const request = JSON.parse(line);
            received.push(request);
            if (request.method === 'cancel') {
                write({ id: request.id, ok: true, result: { cancelled: true } });
                write({ id: request.params.id, ok: false, errorCode: 'Cancelled', message: '中止しました。' });
            } else {
                write({ id: request.id, progress: '1/3 行' });
            }
        }));
        return child;
    };
    const client = new ManagementBridgeClient('Server.dll', undefined, { spawn: spawnFn });
    const texts = [];
    let cancel;
    const token = { isCancellationRequested: false, onCancellationRequested: callback => { cancel = callback; return { dispose() { } }; } };
    const running = client.request('importSchema', {}, undefined, { token, progress: text => { texts.push(text); cancel(); } });
    await assert.rejects(running, error => error.code === 'Cancelled');
    assert.deepEqual(texts, ['1/3 行']);
    assert.deepEqual(received.map(request => request.method), ['importSchema', 'cancel']);
    assert.equal(received[1].params.id, received[0].id);
    client.dispose();
});

test('途中で終わったら理由を返し、次の要求で起動し直す', async () => {
    const children = [];
    const client = new ManagementBridgeClient('C:\\S\\Server.dll', 'C:\\Shop', {
        spawn() {
            const child = new EventEmitter();
            Object.assign(child, { stdin: new PassThrough(), stdout: new PassThrough(), stderr: new PassThrough(), kill() { } });
            child.stdin.setEncoding('utf8');
            child.stdin.on('data', line => {
                if (children.length > 1) {
                    child.stdout.write(JSON.stringify({ id: JSON.parse(line).id, ok: true, result: '動いた' }) + '\n');
                }
            });
            children.push(child);
            return child;
        }
    });
    const first = client.request('ping');
    children[0].stdout.write('{"id":"1","途中');
    children[0].stderr.write('.NET 10 が見つかりません');
    await new Promise(resolve => setImmediate(resolve));
    children[0].emit('close', 150);
    await assert.rejects(first, /150.*\.NET 10 が見つかりません/);
    assert.equal(await client.request('ping'), '動いた');
    // 起動そのものに失敗しても、次の要求で起動し直す。
    const third = client.request('stop');
    children[1].stdin.removeAllListeners('data');
    children[1].emit('error', Object.assign(new Error('spawn dotnet ENOENT'), { code: 'ENOENT' }));
    await third.catch(error => assert.match(error.message, /dotnet を起動できません/));
    client.request('ping').catch(() => { });
    assert.equal(children.length, 3);
    client.dispose();
});

test('detached なら、VS Code が要求の途中で終わっても、管理プログラムは最後まで続ける', async context => {
    const fs = require('node:fs');
    const os = require('node:os');
    const path = require('node:path');
    const { execFileSync } = require('node:child_process');
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-bridge-'));
    context.after(() => fs.rmSync(folder, { recursive: true, force: true }));
    const done = path.join(folder, 'done');
    // 要求を受けたら知らせ、少し後に仕事を終える。
    const worker = `process.stdin.once('data', () => {
        process.stdout.write('{"id":"1","progress":"始めた"}\\n');
        setTimeout(() => require('node:fs').writeFileSync(${JSON.stringify(done)}, ''), 500);
    });`;
    const host = `const { spawn } = require('node:child_process');
        const { ManagementBridgeClient } = require(${JSON.stringify(path.join(__dirname, 'managementBridge'))});
        const client = new ManagementBridgeClient('Server.dll', undefined, {
            detached: true, spawn: (command, args, options) => spawn(process.execPath, ['-e', ${JSON.stringify(worker)}], { ...options, cwd: undefined })
        });
        client.request('createSolution', {}, undefined, { progress: () => process.exit() }).catch(() => { });`;
    execFileSync(process.execPath, ['-e', host]);
    for (let i = 0; i < 100 && !fs.existsSync(done); i++) {
        await new Promise(resolve => setTimeout(resolve, 100));
    }
    assert.ok(fs.existsSync(done));
});

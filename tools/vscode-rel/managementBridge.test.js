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
        child.kill = () => child.emit('exit', 0);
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

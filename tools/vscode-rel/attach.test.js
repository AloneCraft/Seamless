'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { register } = require('./attach');

function harness() {
    const target = {
        processId: 317, creationUtc: '2026-12-14T01:00:00Z', instanceId: 'original',
        database: '販売', version: 3, bundleHash: 'AABB', moduleVersionId: 'MVID-1', configuration: 'Debug-O3', isTest: true
    };
    const result = { reads: [], errors: [], confirm: true, root: '', next: { ...target } };
    const folder = { uri: { fsPath: '販売 DB', scheme: 'file' } };
    register({
        commands: {
            registerCommand(name, handler) {
                assert.equal(name, 'seamless.attachServer');
                result.run = handler;
            }
        },
        workspace: {
            workspaceFolders: [],
            getConfiguration(section, uri) {
                assert.equal(section, 'seamless');
                assert.equal(uri, folder.uri);
                return { get(key) { assert.equal(key, 'attachServerRoot'); return result.root; } };
            }
        },
        window: {
            async showWorkspaceFolderPick() { return folder; },
            async showWarningMessage(message, options, action) {
                result.message = message;
                result.options = options;
                return result.confirm ? action : undefined;
            },
            async showErrorMessage(error) { result.errors.push(error); }
        }
    }, { subscriptions: [] }, 'Server.dll', async (...args) => {
        result.reads.push(args);
        if (result.failure) { throw result.failure; }
        return result.reads.length === 1 ? target : result.next;
    });
    return result;
}
test('テスト用 Server の世代を表示し、再照合後に PID を返す', async () => {
    const ui = harness();
    assert.equal(await ui.run(), '317');
    assert.match(ui.message, /PID 317/);
    assert.equal(ui.options.modal, true);
    assert.match(ui.options.detail, /テスト.*販売 v3.*Debug-O3.*MVID-1.*AABB.*共有/s);
    assert.deepEqual(ui.reads, Array(2).fill(['Server.dll', '販売 DB', '']));
});
test('明示した領域へのアタッチを取り消すと再照合せず終了する', async () => {
    const ui = harness();
    ui.root = '別の領域';
    ui.confirm = false;
    assert.equal(await ui.run(), undefined);
    assert.deepEqual(ui.reads, [['Server.dll', '販売 DB', '別の領域']]);
    assert.deepEqual(ui.errors, []);
});
test('同じ PID でも確認中に Server の生成時刻や DB の束が変わると停止する', async () => {
    for (const changed of [{ creationUtc: '2026-12-14T01:01:00Z' }, { bundleHash: 'CCDD' }]) {
        const ui = harness();
        Object.assign(ui.next, changed);
        assert.equal(await ui.run(), undefined);
        assert.match(ui.errors[0], /確認中/);
    }
});
test('接続情報を取得できないときは理由を表示し、別プロセスを選択しない', async () => {
    const ui = harness();
    ui.failure = { stderr: 'Server が起動していません。' };
    assert.equal(await ui.run(), undefined);
    assert.deepEqual(ui.errors, ['Server が起動していません。']);
    assert.equal(ui.message, undefined);
});

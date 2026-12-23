'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { register } = require('./attach');

const production = {
    processId: 317, creationUtc: '2026-12-14T01:00:00Z', instanceId: 'original',
    development: false, database: '販売', version: 3, bundleHash: 'AABB'
};
const development = { ...production, processId: 512, instanceId: 'other', development: true };
function harness(...reads) {
    const result = { reads: [], errors: [], confirm: true };
    const folder = { uri: { fsPath: '販売 DB', scheme: 'file' } };
    register({
        commands: {
            registerCommand(name, handler) {
                assert.equal(name, 'seamless.attachServer');
                result.run = handler;
            }
        },
        workspace: { workspaceFolders: [] },
        window: {
            async showWorkspaceFolderPick() { return folder; },
            async showQuickPick(items) {
                result.items = items.map(item => item.label);
                return items[result.pick];
            },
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
        return structuredClone(reads[Math.min(result.reads.length, reads.length) - 1]);
    });
    return result;
}
test('1 つだけ動いていれば選ばせず、確認と再照合の後に PID を返す', async () => {
    const ui = harness([production]);
    assert.equal(await ui.run(), '317');
    assert.match(ui.message, /運用用 販売 版 3.*PID 317/);
    assert.equal(ui.options.modal, true);
    assert.match(ui.options.detail, /他の処理も停止.*AABB/s);
    assert.equal(ui.items, undefined);
    assert.deepEqual(ui.reads, Array(2).fill(['Server.dll', '販売 DB']));
});
test('運用用と開発用が動いていれば選んだ方へ接続する', async () => {
    const ui = harness([production, development]);
    ui.pick = 1;
    assert.equal(await ui.run(), '512');
    assert.deepEqual(ui.items, ['運用用 販売 版 3', '開発用 販売']);
    ui.pick = undefined;
    ui.message = undefined;
    assert.equal(await ui.run(), undefined);
    assert.equal(ui.message, undefined);
});
test('取り消すと再照合せず終了する', async () => {
    const ui = harness([production]);
    ui.confirm = false;
    assert.equal(await ui.run(), undefined);
    assert.equal(ui.reads.length, 1);
    assert.deepEqual(ui.errors, []);
});
test('同じ PID でも確認中に Server の生成時刻や DB の版が変わると停止する', async () => {
    for (const changed of [{ creationUtc: '2026-12-14T01:01:00Z' }, { bundleHash: 'CCDD' }]) {
        const ui = harness([production], [{ ...production, ...changed }]);
        assert.equal(await ui.run(), undefined);
        assert.match(ui.errors[0], /確認中/);
    }
});
test('接続情報を取得できないときは理由を表示し、別プロセスを選択しない', async () => {
    const ui = harness([production]);
    ui.failure = { stderr: '動いている Server がありません。' };
    assert.equal(await ui.run(), undefined);
    assert.deepEqual(ui.errors, ['動いている Server がありません。']);
    assert.equal(ui.message, undefined);
});

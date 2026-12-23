// 4 プロジェクトのソリューションで、公開・運用・変更・移行・中止・復元を最後まで通す試験。
// 使い方: node Test-ApplicationFlow.mjs <Server.dll> <商品例のひな形から作ったばかりのソリューションのフォルダー>
// 運用用の Server を起動するので、ポート 51234 を空けておく。ソリューションは試験専用のものを使う。
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';

const { ManagementBridgeClient } = createRequire(import.meta.url)('./managementBridge.js');
const [dll, folder] = process.argv.slice(2);
if (!dll || !folder) {
    throw new Error('Server.dll と、試験用のソリューションのフォルダーを指定してください。');
}
const root = path.resolve(folder);
const name = path.parse(fs.readdirSync(root).find(file => file.endsWith('.slnx'))).name;
const generations = path.join(root, 'generations');
assert.equal(fs.existsSync(generations), false, '公開したことのないソリューションを使ってください。');
const schema = path.join(root, name + '.Schema', 'Schema.cs');
const migration = path.join(root, name + '.Migration');
const bridge = new ManagementBridgeClient(dll, root);
const began = Date.now();
const say = text => console.log(((Date.now() - began) / 1000).toFixed(1).padStart(6) + ' 秒  ' + text);
const call = (method, params, options) => bridge.request(method, params, undefined, options);
const data = (method, params) => bridge.request(method, params, 'production');
const refused = (code, work) => assert.rejects(work, error => {
    assert.equal(error.code, code, error.message);
    return true;
});
const attachTargets = () => JSON.parse(execFileSync('dotnet', [path.resolve(dll), 'development-attach', '--solution', root], { encoding: 'utf8', timeout: 20000 }));
const status = async () => (await call('applicationStatus')).production;
const edit = (file, before, after) => {
    const text = fs.readFileSync(file, 'utf8');
    assert.ok(text.includes(before), file + ' に「' + before + '」がありません。');
    fs.writeFileSync(file, text.replaceAll(before, after));
};
async function database() {
    const list = await data('databases');
    return (list.items ?? list).find(item => !item.isSystem && item.name === name);
}
async function rows() {
    const page = await data('readRows', { database: name, table: 'Items', limit: 50 });
    return page.rows.map(row => row.values).sort((left, right) => left.id - right.id);
}
async function insert(values) {
    const { version } = await database();
    await data('commitRows', { database: name, expectedVersion: version, operationId: randomUUID(), changes: [{ table: 'Items', kind: 0, values }] });
}
async function cancelAfterPhase(approval, phase) {
    const listeners = [];
    const token = { isCancellationRequested: false, onCancellationRequested: listener => { listeners.push(listener); return { dispose() { } }; } };
    const progress = text => {
        if (text.includes(phase)) {
            token.isCancellationRequested = true;
            for (const listener of listeners) {
                listener();
            }
        }
    };
    await refused('Cancelled', call('applyRelease', { approval }, { token, progress }));
}

try {
    const first = await call('previewRelease');
    assert.equal(first.candidate, 1);
    assert.equal(fs.existsSync(path.join(generations, '1')), false, '確認だけで版を作りました。');
    await call('applyRelease', { approval: first.approval });
    say('最初の版を公開した');
    assert.equal((await status()).running, false, '初回の公開で Server が勝手に動きました。');
    await call('startProduction');
    assert.equal((await status()).running, true);
    await insert({ id: 1, price: 120 });
    await insert({ id: 2, price: 80.5 });
    const [target, ...rest] = attachTargets();
    assert.deepEqual(rest, []);
    assert.deepEqual([target.development, target.database, target.version, target.processId], [false, name, 1, (await status()).processId]);
    say('運用用の Server を動かして 2 行を入れた');

    edit(schema, 'public partial decimal Price{get;}', 'public partial decimal UnitPrice{get;}\n        public partial string Label{get;}');
    edit(schema, 'item.Price', 'item.UnitPrice');
    edit(schema, 'new Tables.Item(new(id),price)', 'new Tables.Item(new(id),price,"")');
    edit(schema, 'new Tables.Item(new(row.Id),price)', 'new Tables.Item(new(row.Id),price,row.Label)');
    edit(path.join(root, name + '.Client', 'Program.cs'), 'item.Price', 'item.UnitPrice');
    await refused('MigrationRequired', call('previewRelease'));
    const [file, ...others] = await call('createMigrations');
    assert.deepEqual(others, []);
    await refused('BuildFailed', call('previewRelease'));
    edit(path.join(migration, file), '        // UnitPrice=…;', '        UnitPrice=from.Price;');
    edit(path.join(migration, file), '        // Label=…;', '        Label="商品"+from.Id;');
    say('移行コードのひな形を作り、値を書いた');

    const next = await call('previewRelease');
    assert.deepEqual([next.current, next.candidate], [1, 2]);
    assert.deepEqual(next.discarded, [{ table: 'Items', column: 'Price', rows: 2 }]);
    await refused('Conflict', call('applyRelease', { approval: '0'.repeat(64) }));
    await cancelAfterPhase(next.approval, 'データを新しい版へ移しています');
    assert.deepEqual([(await status()).generation, (await status()).running], [1, true]);
    assert.deepEqual(await rows(), [{ id: 1, price: 120 }, { id: 2, price: 80.5 }]);
    assert.equal(fs.existsSync(path.join(generations, '2.tmp')), false, '作りかけの版が残りました。');
    say('違う承認値を断り、途中で中止しても前の版が動いている');

    const done = await call('applyRelease', { approval: next.approval });
    assert.deepEqual([done.generation, done.restarted], [2, true]);
    assert.deepEqual(await rows(), [{ id: 1, unitPrice: 120, label: '商品1' }, { id: 2, unitPrice: 80.5, label: '商品2' }]);
    assert.equal(fs.existsSync(path.join(migration, file)), false, '使い終わった移行コードが残りました。');
    assert.equal(fs.existsSync(path.join(generations, '2', 'Source', name + '.Migration', file)), true, '移行コードの控えがありません。');
    say('データを移して版 2 に切り替え、運用を続けた');

    await refused('ConfirmationRequired', call('restoreGeneration', { generation: 1, current: 2 }));
    await refused('Conflict', call('restoreGeneration', { generation: 1, current: 1, confirmed: true }));
    await call('restoreGeneration', { generation: 1, current: 2, confirmed: true });
    assert.deepEqual(await rows(), [{ id: 1, price: 120 }, { id: 2, price: 80.5 }]);
    say('版 1 の内容へ戻した');
    console.log('PASS: 公開・運用・変更・移行・中止・復元');
} finally {
    if ((await status().catch(() => undefined))?.running) {
        await call('stopProduction', { confirmed: true });
    }
    bridge.dispose();
}

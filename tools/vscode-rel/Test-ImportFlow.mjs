// 空の構成へ SQL Server の DB を取り込み、運用し、定義を変えて移行するまでを通す試験。
// 使い方: node Test-ImportFlow.mjs <Server.dll> <空の構成のソリューション> <取込元の接続文字列> <取込元の DB 名>
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';

const { ManagementBridgeClient } = createRequire(import.meta.url)('./managementBridge.js');
const [dll, folder, connectionString, sourceDatabase] = process.argv.slice(2);
const root = path.resolve(folder);
const name = path.parse(fs.readdirSync(root).find(file => file.endsWith('.slnx'))).name;
const imported = path.join(root, name + '.Schema', 'Imported.cs');
const migration = path.join(root, name + '.Migration');
const bridge = new ManagementBridgeClient(dll, root);
const began = Date.now();
const say = text => console.log(((Date.now() - began) / 1000).toFixed(1).padStart(6) + ' 秒  ' + text);
const call = (method, params) => bridge.request(method, params, undefined);
const data = (method, params) => bridge.request(method, params, 'production');
const status = async () => (await call('applicationStatus')).production;
const rows = async () => (await data('readRows', { database: name, table: 'dbo.Stock', limit: 50 })).rows.map(row => row.values).sort((left, right) => left.id - right.id);
const edit = (file, before, after) => {
    const text = fs.readFileSync(file, 'utf8');
    assert.ok(text.includes(before), file + ' に「' + before + '」がありません。');
    fs.writeFileSync(file, text.replaceAll(before, after));
};

try {
    const source = { connection: { provider: 'SqlServer', connectionString }, sourceDatabase };
    const preview = await call('previewSchema', source);
    await call('importSchema', { ...source, previewToken: preview.token, includeRows: true });
    assert.ok(fs.existsSync(imported), 'Imported.cs がありません。');
    say('取り込んだ');
    console.log(JSON.stringify(await call('applicationStatus')));
    await call('startProduction');
    assert.equal((await status()).running, true);
    assert.deepEqual(await rows(), [{ id: 1, qty: 5 }, { id: 2, qty: null }]);
    const list = await data('databases');
    const database = (list.items ?? list).find(item => !item.isSystem && item.name === name);
    await data('commitRows', { database: name, expectedVersion: database.version, operationId: randomUUID(), changes: [{ table: 'dbo.Stock', kind: 0, values: { id: 3, qty: 7 } }] });
    say('運用用を起動し、取り込んだ 2 行を確かめて 1 行足した');

    edit(imported, 'public partial int? Qty{get;}', 'public partial int? Qty{get;}\n                public partial string Label{get;}');
    await assert.rejects(call('previewRelease'), error => {
        assert.equal(error.code, 'MigrationRequired', error.message);
        return true;
    });
    const [file, ...others] = await call('createMigrations');
    assert.deepEqual(others, []);
    edit(path.join(migration, file), '        // Label=…;', '        Label="商品"+from.Id;');
    const next = await call('previewRelease');
    const done = await call('applyRelease', { approval: next.approval });
    assert.equal(done.restarted, true);
    assert.deepEqual(await rows(), [{ id: 1, qty: 5, label: '商品1' }, { id: 2, qty: null, label: '商品2' }, { id: 3, qty: 7, label: '商品3' }]);
    say('定義を変えて移行し、版 ' + done.generation + ' で運用を続けた');
    console.log('PASS: 取り込み・運用・変更・移行');
} finally {
    if ((await status().catch(() => undefined))?.running) {
        await call('stopProduction', { confirmed: true });
    }
    bridge.dispose();
}

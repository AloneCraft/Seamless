// 新規に生成した空の RowsApp 専用。SQL Server の Northwind は読み取りのみ。
'use strict';
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs');
const { spawn, execFileSync } = require('node:child_process');
const { ManagementBridgeClient } = require('../../tools/vscode-rel/managementBridge');

async function verify(root, bridge) {
    assert(fs.existsSync(path.join(root, 'RowsApp.slnx')));
    assert(!fs.existsSync(path.join(root, '.seamless/test')));
    const client = new ManagementBridgeClient(bridge, root);
    let server;
    try {
        const connection = { provider: 'SqlServer', connectionString: 'Server=lpc:localhost;Integrated Security=true;TrustServerCertificate=true' };
        const info = await client.request('externalConnect', connection);
        const sourceDatabase = info.databases.find(name => name.toLowerCase() === 'northwind');
        assert(sourceDatabase);
        const params = { connection, sourceDatabase, includeRows: true };
        const preview = await client.request('previewSchema', params);
        assert.equal(preview.tables.length, 13);
        await assert.rejects(client.request('importSchema', { ...params, previewToken: 'stale' }), { code: 'Conflict' });
        const request = { ...params, previewToken: preview.token };
        await client.request('importSchema', request);
        await assert.rejects(client.request('importSchema', request), { code: 'Conflict' });
        const database = 'RowsApp';
        const page = await client.request('readRows', { database, table: 'dbo.Orders', limit: 10 });
        assert.equal(page.rows.length, 10);
        execFileSync('dotnet', ['build', 'RowsApp.slnx', '-c', 'Release', '-m:1', '--no-restore'], { cwd: root, stdio: 'inherit', windowsHide: true });
        server = spawn('dotnet', [path.join(root, 'RowsApp.Server/bin/Release/net10.0/RowsApp.Server.dll'), '0'],
            { cwd: root, windowsHide: true, stdio: ['ignore', 'pipe', 'inherit'] });
        await new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error('起動待ち時間超過')), 90000);
            server.once('error', error => { clearTimeout(timer); reject(error); });
            server.once('exit', () => { clearTimeout(timer); reject(new Error('Server が終了しました')); });
            server.stdout.on('data', chunk => {
                if (chunk.toString().includes('listening')) { clearTimeout(timer); resolve(); }
            });
        });
        assert.equal((await client.request('status')).processId, server.pid);
        for (const { schema, name, rows } of preview.tables) {
            const table = schema + '.' + name.replaceAll(' ', '_');
            let total = 0, cursor, expectedVersion;
            do {
                const data = await client.request('readRows', { database, table, limit: 100, cursor, expectedVersion });
                expectedVersion ??= data.version;
                assert.equal(data.version, expectedVersion);
                total += data.rows.length;
                cursor = data.nextCursor;
                if (data.hasMore) assert(cursor && data.rows.length && total < rows);
                assert(total <= rows);
            } while (cursor);
            assert.equal(total, rows, table);
            console.log(table, total);
        }
    } finally {
        client.dispose();
        if (server && server.exitCode === null) server.kill();
    }
}
if (process.argv.length !== 4) throw new Error('node VerifyNorthwind.js <復元済みの空の RowsApp フォルダー> <管理用 Server.dll>');
verify(path.resolve(process.argv[2]), path.resolve(process.argv[3])).catch(error => { console.error(error); process.exitCode = 1; });

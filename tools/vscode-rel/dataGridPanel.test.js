'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { renderGridHtml, handleGridMessage, parseTsvRows, filterAndSortRows } = require('./dataGridPanel');

test('削除中は編集できず、戻すと他行も含めて未保存の編集を確定できる', () => {
    function element() {
        return {
            children: [], classList: { add() {} },
            set innerHTML(value) { this.children = []; },
            appendChild(child) { this.children.push(child); },
            addEventListener(name, handler) { this[name] = handler; }
        };
    }
    const ids = new Map();
    const get = id => {
        if (!ids.has(id)) ids.set(id, element());
        return ids.get(id);
    };
    const messages = [];
    const window = element();
    const html = renderGridHtml('db', 'Items', 'test');
    const script = html.match(/<script nonce="test">([\s\S]*?)<\/script>/)[1];
    require('node:vm').runInNewContext(script, {
        document: { getElementById: get, createElement: element }, window,
        acquireVsCodeApi: () => ({ postMessage: message => messages.push(message) })
    });
    const rows = [1, 2].map(key => ({ key, stamp: key, values: { qty: 5 } }));
    const nextCursor = { offset: 2, prefixHash: 'A'.repeat(64) };
    window.message({ data: { type: 'rows', data: { version: 3, columns: ['qty'], rows, nextCursor, hasMore: true } } });
    get('nextBtn').click();
    assert.equal(messages.at(-1).expectedVersion, 3);
    assert.equal(messages.at(-1).cursor, nextCursor);
    const cell = (row, column) => get('body').children[row].children[column].children[0];
    for (const i of [0, 1]) {
        cell(i, 0).value = '6';
        cell(i, 0).change();
    }
    cell(0, 1).click();
    assert.equal(cell(0, 0).disabled, true);
    cell(0, 1).click();
    get('saveBtn').click();
    const changes = Array.from(messages.at(-1).changes, c => [c.key, c.kind, c.values.qty]);
    assert.deepEqual(changes.sort(), [[1, 'Replace', 6], [2, 'Replace', 6]]);
    for (const isNullable of [false, true]) {
        window.message({ data: { type: 'rows', data: { version: 3, columns: [{ name: 'qty', isNullable }], rows } } });
        cell(0, 0).value = 'null';
        cell(0, 0).change();
        const before = messages.length;
        get('saveBtn').click();
        if (isNullable) {
            assert.equal(messages.length, before + 1);
            assert.equal(messages.at(-1).changes[0].values.qty, null);
        } else {
            assert.equal(messages.length, before);
            assert.match(get('error').textContent, /qty.*NULL/);
        }
    }
});

test('グリッド HTML はタイトルをエスケープし CSP nonce を含む', () => {
    const html = renderGridHtml('<db>', 't"1', 'NONCE123');
    assert.match(html, /&lt;db&gt; \/ t&quot;1/);
    assert.match(html, /script-src 'nonce-NONCE123'/);
    assert.match(html, /default-src 'none'/);
    assert.match(html, /TSVコピー/);
    assert.match(html, /TSV貼付/);
    assert.match(html, /filterInput/);
    const script = html.match(/<script nonce="NONCE123">([\s\S]*?)<\/script>/);
    assert.ok(script);
    new (require('node:vm').Script)(script[1]);
});

test('parseTsvRows は型と null を保って行オブジェクトへ変換する', () => {
    const rows = parseTsvRows('1\t"apple"\tnull\n2\tbanana\t', ['Id', 'Name', 'Note']);
    assert.deepEqual(rows, [
        { Id: 1, Name: 'apple', Note: null },
        { Id: 2, Name: 'banana', Note: null }
    ]);
});

test('filterAndSortRows は元インデックスを保って絞り込みと数値ソートを行う', () => {
    const rows = [
        { values: { Id: 30, Name: 'apple' } },
        { values: { Id: 10, Name: 'orange' } },
        { values: { Id: 20, Name: 'apple pie' } }
    ];
    const filtered = filterAndSortRows(rows, ['Id', 'Name'], 'apple', 'Id', 'asc');
    assert.deepEqual(filtered.map(e => e.rowIndex), [2, 0]);
    const desc = filterAndSortRows(rows, ['Id', 'Name'], '', 'Id', 'desc');
    assert.deepEqual(desc.map(e => e.row.values.Id), [30, 20, 10]);
});

test('copy メッセージはクリップボード関数へテキストを渡す', async () => {
    let copied = '';
    await handleGridMessage(
        { async request() { throw new Error('should not call bridge'); } },
        { database: 'db1', table: 'Items' },
        { type: 'copy', text: 'Id\tName\n1\tA' },
        () => {},
        undefined,
        async text => { copied = text; }
    );
    assert.equal(copied, 'Id\tName\n1\tA');
});

test('load メッセージで readRows を呼び rows を返す', async () => {
    const calls = [];
    const posted = [];
    const client = {
        async request(method, params) {
            calls.push({ method, params });
            return { version: 3, rows: [], hasMore: false };
        }
    };
    await handleGridMessage(
        client,
        { database: 'db1', table: 'Items', limit: 50 },
        { type: 'load', expectedVersion: 7, cursor: { offset: 50, prefixHash: 'ABC' } },
        msg => posted.push(msg)
    );
    assert.deepEqual(calls, [{
        method: 'readRows',
        params: { database: 'db1', table: 'Items', limit: 50, expectedVersion: 7, cursor: { offset: 50, prefixHash: 'ABC' } }
    }]);
    assert.equal(posted[0].type, 'rows');
    assert.equal(posted[0].data.version, 3);
});

test('commit メッセージで table と operationId を補い commitRows を呼ぶ', async () => {
    const calls = [];
    const posted = [];
    const client = {
        async request(method, params) {
            calls.push({ method, params });
            return { version: 4, changedRows: 1 };
        }
    };
    await handleGridMessage(
        client,
        { database: 'db1', table: 'Items' },
        { type: 'commit', expectedVersion: 3, changes: [{ kind: 'Insert', values: { Id: 1 } }, { kind: 'Replace' }, { kind: 'Delete' }] },
        msg => posted.push(msg),
        () => '00000000-0000-0000-0000-000000000001'
    );
    assert.equal(calls[0].method, 'commitRows');
    assert.equal(calls[0].params.expectedVersion, 3);
    assert.equal(calls[0].params.operationId, '00000000-0000-0000-0000-000000000001');
    assert.deepEqual(calls[0].params.changes.map(c => c.kind), [0, 1, 2]);
    assert.equal(calls[0].params.changes[0].table, 'Items');
    assert.equal(posted[0].type, 'committed');
});

test('エラー時は error メッセージとして通知する', async () => {
    const posted = [];
    const client = { async request() { throw new Error('競合しました'); } };
    await handleGridMessage(
        client,
        { database: 'db1', table: 'Items' },
        { type: 'load' },
        msg => posted.push(msg)
    );
    assert.deepEqual(posted, [{ type: 'error', message: '競合しました' }]);
});

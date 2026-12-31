const assert = require('node:assert/strict');
const test = require('node:test');

test('名前の変更で直る場所を、ファイルと行で示す', async () => {
    globalThis.document = { body: { classList: { contains: () => false } } };
    globalThis.addEventListener = () => { };
    const { 直る場所 } = await import('./ui/views/data.js');
    assert.deepEqual(直る場所([
        { path: '名前の変更の記録.cs', before: null, after: 'x' },
        { path: 'Data.cs', before: 'a\r\n  Name x\r\nb', after: 'a\r\n  Title x\r\nb' },
        { path: 'View.cs', before: 'using A;\nrow.Name', after: 'using A;\nusing B;\nrow.Title' }
    ]), [
        { path: 'Data.cs', line: 2, before: 'Name x', after: 'Title x' },
        { path: 'View.cs', line: 2, before: 'row.Name', after: 'using B;\nrow.Title' }
    ]);
});

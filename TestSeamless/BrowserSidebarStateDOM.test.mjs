import { assets, managerTestPages } from './ManagerEditorAssets.mjs';
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const newPage = managerTestPages();
const source = await readFile(new URL('browser-state.js', assets), 'utf8');
const moduleUrl = 'data:text/javascript;base64,' + Buffer.from(source).toString('base64');
const key = 'Seamless.Manager.Sidebar.v1.' + 'a'.repeat(32) + '.b3duZXI=';
async function openTab(page) {
    const tab = page.waitForEvent('popup');
    await page.evaluate(() => { window.open('about:blank','_blank'); });
    return tab;
}
async function fixture(opener) {
    const page = opener ? await openTab(opener) : await newPage();
    await page.route('http://sidebar.invalid/**', route => route.fulfill({ contentType: 'text/html; charset=utf-8', body: '<div id="root"><aside class="ナビゲーション" style="height:100px;overflow:auto"><div style="height:1000px">Sidebar</div></aside></div>' }));
    await page.goto('http://sidebar.invalid/manager/first/');
    return page;
}
async function initialize(page, storageKey = key) {
    return page.evaluate(async ({ moduleUrl, storageKey }) => {
        const module = await import(moduleUrl);
        window.failures = [];
        window.engine = module.initialize(document.querySelector('#root'), storageKey, { async invokeMethodAsync(method) { window.failures.push(method); } });
        return window.engine.read();
    }, { moduleUrl, storageKey });
}
test('same browser origin restores DB and sidebar state after reload and changed launch path', async () => {
    const page = await fixture();
    try {
        assert.equal(await initialize(page), null);
        await page.evaluate(() => {
            document.querySelector('aside').scrollTop = 160;
            window.engine.save({ format: 1, openDatabaseIds: ['db:one'], systemExpanded: true, scrollTop: 0, sourceCode: 'must not persist' });
        });
        await page.goto('http://sidebar.invalid/manager/new-random-path/');
        const state = await initialize(page);
        assert.deepEqual(state, { format: 2, openDatabaseIds: ['db:one'], systemExpanded: true, scrollTop: 160, sidebarWidth: 320, sidebarCollapsed: false });
        await page.evaluate(() => window.engine.restoreScroll());
        assert.equal(await page.locator('aside').evaluate(element => element.scrollTop), 160);
        assert.equal(await page.evaluate(key => localStorage.getItem(key).includes('sourceCode'), key), false);
    } finally { await page.close(); }
});
test('instances and authenticated users have independent browser state', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        await page.evaluate(() => window.engine.save({ format: 1, openDatabaseIds: ['db:one'], systemExpanded: false, scrollTop: 0 }));
        for (const other of [key.replace('a'.repeat(32), 'b'.repeat(32)), key.replace('b3duZXI=', 'b3RoZXI=')]) {
            await page.evaluate(() => window.engine.dispose());
            assert.equal(await initialize(page, other), null);
        }
    } finally { await page.close(); }
});
test('unknown format, oversized content and name-derived object IDs are rejected without overwriting storage', async () => {
    const page = await fixture();
    try {
        for (const raw of [JSON.stringify({ format: 6 }), 'x'.repeat(65537), JSON.stringify({ format: 1, openDatabaseIds: ['dbo0.Items'], systemExpanded: false, scrollTop: 0 })]) {
            await page.evaluate(({ key, raw }) => localStorage.setItem(key, raw), { key, raw });
            await assert.rejects(initialize(page), /Invalid sidebar state|exceeds its limit/u);
            assert.equal(await page.evaluate(key => localStorage.getItem(key), key), raw);
        }
    } finally { await page.close(); }
});
function documentReference(overrides = {}) {
    return { databaseId:'db:a', databaseVersion:1, databaseArtifactHash:'A'.repeat(64), definitionId:'a', version:1, artifactHash:'A'.repeat(64), definitionHash:'B'.repeat(64), kind:'Table', objectId:'Items', schema:'', view:'構造', ...overrides };
}
test('published metadata uses format five without a source hash and preserves old source-document format four', async () => {
    const page = await fixture(); try {
        await initialize(page);
        const published = documentReference({publishedOnly:true,definitionHash:'',view:'データ'});
        await page.evaluate(doc => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[doc],selectedDocument:0}),published);
        const state = await page.evaluate(key => JSON.parse(localStorage.getItem(key)),key); assert.equal(state.format,5); assert.deepEqual(state.documents,[published]);
        await page.goto('http://sidebar.invalid/manager/published/'); assert.deepEqual((await initialize(page)).documents,[published]);
        await page.evaluate(doc => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[doc],selectedDocument:0}),documentReference());
        assert.equal((await page.evaluate(key => JSON.parse(localStorage.getItem(key)),key)).format,4);
        for (const doc of [documentReference({publishedOnly:true,definitionHash:'',view:'C#'}),documentReference({publishedOnly:true,view:'データ'})]) {
            await assert.rejects(page.evaluate(doc => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[doc],selectedDocument:0}),doc));
        }
    } finally { await page.close(); }
});
test('another tab keeps its documents and DB order when the older tab scrolls, resizes or expands a DB', async () => {
    const page = await fixture();
    const other = await fixture(page);
    try {
        const base = { format:1, openDatabaseIds:['db:a'], systemExpanded:false, scrollTop:0 };
        const old = documentReference();
        const current = documentReference({objectId:'Current', kind:'View', view:'最適化'});
        await initialize(page);
        await page.evaluate(({base,old}) => window.engine.save(base,['db:a','db:b'],{documents:[old],selectedDocument:0}),{base,old});
        await initialize(other);
        await other.evaluate(({base,current}) => window.engine.save({...base,systemExpanded:true},['db:b','db:a'],{documents:[current],selectedDocument:0}),{base,current});
        const read = () => other.evaluate(key => JSON.parse(localStorage.getItem(key)),key);
        const expected = await read();
        await page.evaluate(() => {
            const sidebar = document.querySelector('aside');
            sidebar.scrollTop = 150;
            sidebar.dispatchEvent(new Event('scroll'));
        });
        expected.scrollTop = 150;
        assert.deepEqual(await read(),expected);
        await page.evaluate(() => {
            const root = document.querySelector('#root');
            root.dataset.sidebarWidth = '410';
            root.dispatchEvent(new CustomEvent('seamless-sidebar-change'));
        });
        expected.sidebarWidth = 410;
        assert.deepEqual(await read(),expected);
        await page.evaluate(({base,old}) => window.engine.save({...base,openDatabaseIds:['db:b']},['db:a','db:b'],{documents:[old],selectedDocument:0}),{base,old});
        expected.openDatabaseIds = ['db:b'];
        assert.deepEqual(await read(),expected);
        await other.evaluate(({base,current,old}) => window.engine.save({...base,systemExpanded:true},['db:b','db:a'],{documents:[current,old],selectedDocument:1}),{base,current,old});
        expected.documents = [current,old];
        expected.selectedDocument = 1;
        assert.deepEqual(await read(),expected);
    } finally { await other.close(); await page.close(); }
});

test('duplicate scroll notifications do not repeat writes or resurrect cleared documents', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        const result = await page.evaluate(({key,doc}) => {
            window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[doc],selectedDocument:0});
            const set = Storage.prototype.setItem;
            let writes = 0;
            Storage.prototype.setItem = function(k,v) { writes++; set.call(this,k,v); };
            const sidebar = document.querySelector('aside');
            sidebar.scrollTop = 180;
            sidebar.dispatchEvent(new Event('scroll'));
            sidebar.dispatchEvent(new Event('scroll'));
            const position = JSON.parse(localStorage.getItem(key)).scrollTop;
            localStorage.removeItem(key);
            sidebar.scrollTop = 90;
            sidebar.dispatchEvent(new Event('scroll'));
            document.querySelector('#root').dispatchEvent(new CustomEvent('seamless-sidebar-change'));
            return [position,writes,localStorage.getItem(key)];
        },{key,doc:documentReference()});
        assert.deepEqual(result,[180,1,null]);
    } finally { await page.close(); }
});

test('保存を消した後に古いタブでDBを開いても、変更していない文書と表示順は復活しない', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        const result = await page.evaluate(({ key, doc }) => {
            const base = { format:1, openDatabaseIds:[], systemExpanded:true, scrollTop:0 };
            const order = ['db:b','db:a'];
            const documents = { documents:[doc], selectedDocument:0 };
            window.engine.save(base, order, documents);
            localStorage.removeItem(key);
            const opened = { ...base, openDatabaseIds:['db:b'] };
            window.engine.save(opened, order, documents);
            const saved = JSON.parse(localStorage.getItem(key));
            window.engine.save(opened, order, { documents:[{ ...doc, view:'データ' }], selectedDocument:0 });
            return [saved, JSON.parse(localStorage.getItem(key))];
        }, { key, doc:documentReference() });
        const [saved, edited] = result;
        assert.deepEqual(saved.openDatabaseIds,['db:b']);
        assert.equal(saved.documents,undefined);
        assert.equal(saved.databaseOrder,undefined);
        assert.equal(saved.systemExpanded,false);
        assert.deepEqual(edited.documents,[documentReference({ view:'データ' })]);
        assert.equal(edited.selectedDocument,0);
        assert.deepEqual(edited.databaseOrder,[]);
    } finally { await page.close(); }
});

test('a tab initialized before the first save preserves the other tab’s new documents', async () => {
    const page = await fixture();
    const other = await fixture(page);
    try {
        await initialize(page);
        await initialize(other);
        const doc = documentReference();
        await other.evaluate(doc => {
            document.querySelector('#root').dataset.sidebarWidth = '470';
            window.engine.save({format:1,openDatabaseIds:['db:a'],systemExpanded:true,scrollTop:0},['db:a'],{documents:[doc],selectedDocument:0});
        },doc);
        await page.evaluate(() => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0}));
        const initial = await page.evaluate(key => JSON.parse(localStorage.getItem(key)),key);
        assert.deepEqual(initial.documents,[doc]);
        assert.equal(initial.sidebarWidth,470);
        await page.evaluate(() => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[],selectedDocument:null}));
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)),key);
        assert.deepEqual(saved.documents,[doc]);
        assert.equal(saved.selectedDocument,0);
        assert.deepEqual(saved.databaseOrder,['db:a']);
        assert.deepEqual(saved.openDatabaseIds,['db:a']);
        assert.equal(saved.systemExpanded,true);
    } finally { await other.close(); await page.close(); }
});

test('invalid state written elsewhere is reported once and not overwritten on scroll', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        const outcome = await page.evaluate(key => {
            window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0});
            localStorage.setItem(key,'bad-json');
            document.querySelector('aside').scrollTop = 123;
            for (let i=0;i<2;i++) document.querySelector('aside').dispatchEvent(new Event('scroll'));
            return [localStorage.getItem(key),window.failures];
        },key);
        assert.deepEqual(outcome,['bad-json',['表示状態保存失敗Async']]);
    } finally { await page.close(); }
});

test('mixed workspace restores data-only objects, properties and optimization tabs together', async () => {
    const page = await fixture(); try {
        await initialize(page);
        const documents = [['Set','データ'],['SystemView','データ'],['SystemProperty','データ'],['Property','C#'],
            ['View','最適化'],['ScalarFunction','最適化'],['TableFunction','最適化']]
            .map(([kind,view]) => documentReference({kind,view,objectId:kind+'1'}));
        await page.evaluate(documents => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents,selectedDocument:4}),documents);
        await page.goto('http://sidebar.invalid/manager/mixed/');
        const state = await initialize(page);
        assert.deepEqual(state.documents,documents);
        assert.equal(state.selectedDocument,4);
        for (const kind of ['Set','SystemView','SystemProperty','Property','RegisteredFunction','Table']) {
            await assert.rejects(page.evaluate(doc => window.engine.save({format:1,openDatabaseIds:[],systemExpanded:false,scrollTop:0},[],{documents:[doc],selectedDocument:0}),documentReference({kind,view:'最適化'})));
        }
    } finally { await page.close(); }
});
test('format four restores bounded document references and selection while stripping code, arguments and row values', async () => {
    const page = await fixture(); try {
        await initialize(page);
        await page.evaluate(doc => window.engine.save({ format:1, openDatabaseIds:['db:a'], systemExpanded:false, scrollTop:0 }, ['db:a'], { documents:[{ ...doc, sourceCode:'secret-code', arguments:['secret-argument'], rows:['secret-row'] }], selectedDocument:0, token:'secret-token' }), documentReference());
        const raw = await page.evaluate(key => localStorage.getItem(key), key); assert.doesNotMatch(raw, /secret|sourceCode|arguments|rows|token/u);
        await page.goto('http://sidebar.invalid/manager/restarted/'); const restored = await initialize(page);
        assert.equal(restored.format, 4); assert.deepEqual(restored.documents, [documentReference()]); assert.equal(restored.selectedDocument, 0);
        await page.evaluate(() => { document.querySelector('#root').dataset.sidebarWidth = '350'; document.querySelector('#root').dispatchEvent(new CustomEvent('seamless-sidebar-change')); window.engine.save({ format:1, openDatabaseIds:['db:a'], systemExpanded:true, scrollTop:0 }, ['db:a']); });
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key); assert.equal(saved.format, 4); assert.equal(saved.sidebarWidth,350); assert.deepEqual(saved.documents, [documentReference()]); assert.equal(saved.selectedDocument, 0);
    } finally { await page.close(); }
});
test('invalid document identity, view, hash, duplicate and selection metadata are rejected before overwriting', async () => {
    const page = await fixture(); try {
        await initialize(page);
        await page.evaluate(() => window.engine.save({ format:1, openDatabaseIds:[], systemExpanded:false, scrollTop:0 }, []));
        const before = await page.evaluate(key => localStorage.getItem(key), key);
        const cases = [ {documents:[documentReference({version:0})]}, {documents:[documentReference({artifactHash:'invalid'})]}, {documents:[documentReference({view:'実行計画'})]}, {documents:[documentReference(),documentReference()]}, {documents:[documentReference()],selectedDocument:1}, {documents:Array.from({length:33},(_,index)=>documentReference({objectId:'Item'+index}))} ];
        for (const value of cases) {
            const rejected = await page.evaluate(value => { try { window.engine.save({ format:1, openDatabaseIds:[], systemExpanded:false, scrollTop:0 }, [], value); return false; } catch { return true; } }, value);
            assert.equal(rejected,true); assert.equal(await page.evaluate(key => localStorage.getItem(key), key), before);
        }
        await page.evaluate(() => window.engine.save({ format:1, openDatabaseIds:[], systemExpanded:false, scrollTop:0 }, [], {documents:[],selectedDocument:null}));
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key); assert.equal(saved.format,4); assert.deepEqual(saved.documents,[]); assert.equal(saved.selectedDocument,null);
    } finally { await page.close(); }
});
test('oversized document metadata fails explicitly and retains the last stored state without dropping documents', async () => {
    const page = await fixture(); try {
        await initialize(page); await page.evaluate(() => window.engine.save({ format:1, openDatabaseIds:[], systemExpanded:false, scrollTop:0 }, []));
        const before = await page.evaluate(key => localStorage.getItem(key), key);
        await assert.rejects(page.evaluate(doc => window.engine.save({ format:1, openDatabaseIds:[], systemExpanded:false, scrollTop:0 }, [], {documents:Array.from({length:32},(_,index)=>({...doc,objectId:String(index)+'x'.repeat(4000)})),selectedDocument:0}),documentReference()),/exceeds its limit/u);
        assert.equal(await page.evaluate(key => localStorage.getItem(key), key),before);
    } finally { await page.close(); }
});
test('unavailable browser storage is reported and never replaced with a shared key', async () => {
    const page = await fixture();
    try {
        await page.evaluate(() => { Storage.prototype.getItem = () => { throw new DOMException('Blocked', 'SecurityError'); }; });
        await assert.rejects(initialize(page));
    } finally { await page.close(); }
});
test('scroll persistence reports quota failures once and disposal removes the listener', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        await page.evaluate(() => {
            window.engine.save({ format: 1, openDatabaseIds: [], systemExpanded: false, scrollTop: 0 });
            Storage.prototype.setItem = () => { throw new DOMException('Full', 'QuotaExceededError'); };
            const sidebar = document.querySelector('aside');
            sidebar.scrollTop = 120; sidebar.dispatchEvent(new Event('scroll'));
            sidebar.scrollTop = 140; sidebar.dispatchEvent(new Event('scroll'));
        });
        assert.deepEqual(await page.evaluate(() => window.failures), ['表示状態保存失敗Async']);
        await page.evaluate(() => { window.engine.dispose(); document.querySelector('aside').dispatchEvent(new Event('scroll')); });
        assert.equal(await page.evaluate(() => window.failures.length), 1);
    } finally { await page.close(); }
});
test('format three persists display IDs including unread pages and layout changes keep that order', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        await page.evaluate(() => window.engine.save({ format: 1, openDatabaseIds: ['db:a'], systemExpanded: true, scrollTop: 0 }, ['db:b', 'db:later', 'db:a']));
        await page.evaluate(() => { const root = document.querySelector('#root'); root.dataset.sidebarWidth = '320'; root.dataset.sidebarCollapsed = 'false'; root.dispatchEvent(new CustomEvent('seamless-sidebar-change')); });
        const saved = await page.evaluate(key => JSON.parse(localStorage.getItem(key)), key);
        assert.equal(saved.format, 3); assert.equal(saved.sidebarWidth, 320); assert.deepEqual(saved.databaseOrder, ['db:b', 'db:later', 'db:a']);
        await page.goto('http://sidebar.invalid/manager/next/');
        assert.deepEqual((await initialize(page)).databaseOrder, ['db:b', 'db:later', 'db:a']);
    } finally { await page.close(); }
});
test('failed order persistence keeps the previous saved data and does not silently retry from layout or scroll', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        const outcome = await page.evaluate(key => {
            const base = { format: 1, openDatabaseIds: [], systemExpanded: false, scrollTop: 0 };
            window.engine.save(base, ['db:a', 'db:b']); const before = localStorage.getItem(key); let attempts = 0, rejected = false;
            Storage.prototype.setItem = () => { attempts++; throw new DOMException('Full', 'QuotaExceededError'); };
            try { window.engine.save(base, ['db:b', 'db:a']); } catch { rejected = true; }
            document.querySelector('#root').dispatchEvent(new CustomEvent('seamless-sidebar-change')); document.querySelector('aside').dispatchEvent(new Event('scroll'));
            return { rejected, attempts, savedUnchanged: localStorage.getItem(key) === before, pendingOrder: window.engine.read().databaseOrder };
        }, key);
        assert.deepEqual(outcome, { rejected: true, attempts: 1, savedUnchanged: true, pendingOrder: ['db:b', 'db:a'] });
    } finally { await page.close(); }
});
test('display order rejects duplicate, unbounded and name-derived identifiers', async () => {
    const page = await fixture();
    try {
        await initialize(page);
        for (const order of [['table:Items'], ['db:a', 'db:a'], Array.from({ length: 257 }, (_, index) => 'db:' + index)]) {
            const invalid = await page.evaluate(order => { try { window.engine.save({ format: 1, openDatabaseIds: [], systemExpanded: false, scrollTop: 0 }, order); return false; } catch { return true; } }, order);
            assert.equal(invalid, true);
        }
    } finally { await page.close(); }
});
test('外部接続は別タブの最新履歴を維持し、破損時には書き込まない', async () => {
    const url = 'data:text/javascript;base64,' + (await readFile(new URL('external-history.js', assets))).toString('base64');
    const id = key.replace('Sidebar', 'ExternalConnections');
    const first = await fixture();
    try {
        const second = await fixture(first);
        for (const page of [first, second]) {
            await page.evaluate(async url => { window.connections = await import(url); }, url);
        }
        await first.evaluate(id => localStorage.removeItem(id), id);
        const add = (page, value) => page.evaluate(([id, value]) => connections.remember(id, value), [id, value]);
        assert.deepEqual(await second.evaluate(id => connections.read(id), id), []);
        await add(first, 'Server=A');
        assert.deepEqual(await add(second, 'Server=B'), ['Server=B', 'Server=A']);
        assert.deepEqual(await add(first, 'Server=A'), ['Server=A', 'Server=B']);
        await assert.rejects(add(first, 'Server=A;Pwd=example'), /password/);
        const full = Array.from({ length: 20 }, (_, i) => 'Server=' + i);
        await first.evaluate(([id, list]) => localStorage.setItem(id, JSON.stringify(list)), [id, full]);
        assert.deepEqual(await add(second, 'Server=C'), ['Server=C', ...full.slice(0, 19)]);
        for (const raw of ['', '{', '[null]']) {
            await first.evaluate(([id, raw]) => localStorage.setItem(id, raw), [id, raw]);
            await assert.rejects(add(second, 'Server=D'), /SyntaxError|Invalid connection history/);
            assert.equal(await first.evaluate(id => localStorage.getItem(id), id), raw);
        }
        await second.close();
    } finally { await first.close(); }
});

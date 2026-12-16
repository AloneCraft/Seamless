import { assets } from './ManagerEditorAssets.mjs';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { runInNewContext } from 'node:vm';
const { 通知の回避位置 } = await import(new URL('progress-notice-position.js', assets));

const source = await readFile(new URL('interaction.js', assets), 'utf8');
const start = source.indexOf("if (typeof customElements !== 'undefined' && !customElements.get('manager-stopwatch'))");
assert.ok(start >= 0);

test('the import clock is hosted in a floating notice separate from its action bar', async () => {
    const components = '../Seamless/SeamlessManager/Components/';
    const markup = await readFile(new URL(components + '外部DB取り込み.razor', import.meta.url), 'utf8');
    const clock = await readFile(new URL(components + '管理経過時計.razor', import.meta.url), 'utf8');
    assert.match(markup, /<div class="処理通知 取り込み処理通知">\s*<管理経過時計[^\n]+\/>\s*<\/div>/u);
    const actions = markup.indexOf('<div class="外部DB操作">');
    const body = markup.indexOf('<div class="外部DB本体">');
    assert.ok(actions>=0 && actions<body);
    assert.doesNotMatch(markup.slice(actions,body), /<管理経過時計/u);
    assert.doesNotMatch(clock, /<details|<summary/u);
});

test('the first notice starts at the visible top left', () => {
    const frame = {left:35,right:300,top:66,bottom:220};
    assert.deepEqual(通知の回避位置(null,null,null,frame,100,60,false).次,{x:35,y:66});
});
test('the notice can change sides around the cursor with a safe path', () => {
    const frame = { left: 0, right: 300, top: 0, bottom: 220 };
    const mouse = { x: 3, y: 76 };
    const width = 100, height = 60;
    let position = { x: 0, y: 0 };
    let contact = { 辺: 3, 差: -3 };
    // The preferred position is below the pointer, but a straight line would cover it.
    for (let step = 0; step < 3; step++) {
        const result = 通知の回避位置(position, contact, mouse, frame, width, height, false);
        assert.ok(result.次 && !result.急避難);
        for (let part = 0; part <= 1; part += 0.01) {
            const x = position.x + (result.次.x - position.x) * part;
            const y = position.y + (result.次.y - position.y) * part;
            assert.ok(Math.max(x - mouse.x, mouse.x - x - width, y - mouse.y, mouse.y - y - height) >= 12);
        }
        position = result.次;
        contact = result.接触;
    }
    assert.ok(position.y - mouse.y >= 24);
});

function fixture(overlay = true) {
    let now = 0, sequence = 0, Clock, click;
    const timers = new Map();
    const fields = Object.fromEntries(['label-text','target-text','time','total="actual"']
        .map(name => ['[data-clock-' + name + ']', { textContent: '' }]));
    class Element {
        dataset = { clockKey: 'delete', clockSequence: '1', clockState: 'running' };
        hidden = true;
        isConnected = true;
        parentElement = { classList: { contains: name => overlay && name === '処理通知' } };
        attributes = new Set();
        handlers = new Map();
        addEventListener(type, callback) { this.handlers.set(type, callback); }
        removeEventListener(type) { this.handlers.delete(type); }
        setAttribute(name) { this.attributes.add(name); }
        removeAttribute(name) { this.attributes.delete(name); }
        hasAttribute(name) { return this.attributes.has(name); }
        toggleAttribute(name, enabled) { if (enabled) this.setAttribute(name); else this.removeAttribute(name); }
        querySelector(selector) { return fields[selector] ?? null; }
    }
    runInNewContext(source.slice(start), {
        HTMLElement: Element,
        customElements: { get() {}, define(_name, constructor) { Clock = constructor; } },
        document: { addEventListener(type, handler) { if (type === 'click') click = handler; } },
        addEventListener() {},
        requestAnimationFrame: () => 1,
        queueMicrotask,
        performance: { now: () => now },
        setTimeout(callback, delay) {
            const id = ++sequence;
            timers.set(id, { callback, due: now + delay });
            return id;
        },
        clearTimeout(id) { timers.delete(id); }
    });
    const clock = new Clock();
    clock.connectedCallback();
    return {
        clock,
        time: fields['[data-clock-time]'],
        async press(key) {
            let prevented = false;
            const button = {
                dataset: { managerClockAction: key, managerClockLabel: '削除予定を保存中', managerClockTarget: 'Demo' },
                closest: () => ({ querySelector: () => clock })
            };
            click({
                target: { closest: () => button },
                preventDefault: () => { prevented = true; },
                stopImmediatePropagation() {}
            });
            await Promise.resolve();
            return prevented;
        },
        async render(state, attributes = {}) {
            Object.assign(clock.dataset, attributes, { clockState: state });
            clock.attributeChangedCallback();
            await Promise.resolve();
        },
        advance(milliseconds) {
            const end = now + milliseconds;
            while (true) {
                const next = [...timers].sort(([, a], [, b]) => a.due - b.due)[0];
                if (!next || next[1].due > end) break;
                const [id, timer] = next;
                now = timer.due;
                timers.delete(id);
                timer.callback();
            }
            now = end;
        },
        dismiss() {
            clock.handlers.get('click')({ target: { closest: selector => selector === '[data-clock-dismiss]' } });
        }
    };
}

test('a completed overlay expires once and stays hidden after the same result renders again', async () => {
    const view = fixture();
    await view.render('succeeded');
    view.advance(4000);
    await view.render('succeeded', { clockLabel: '別の画面を表示' });
    assert.equal(view.clock.hidden, false);
    view.advance(1000);
    assert.equal(view.clock.hidden, true);
    await view.render('succeeded', { clockOffset: '1000' });
    assert.equal(view.clock.hidden, true);
});

test('a pending receipt and its running operation are protected from an older result timer', async () => {
    const view = fixture();
    await view.render('succeeded');
    view.advance(4000);
    assert.equal(view.clock.受付を待つ({ dataset: { managerClockAction: 'backup' } }), true);
    await Promise.resolve();
    view.advance(2000);
    assert.equal(view.clock.hidden, false);
    assert.equal(view.clock.hasAttribute('data-clock-dismissible'), false);
    await view.render('running', { clockKey: 'backup', clockSequence: '2' });
    view.advance(10000);
    assert.equal(view.clock.hidden, false);
    await view.render('cancelled');
    view.advance(5000);
    assert.equal(view.clock.hidden, true);
});

test('the close button dismisses a completed overlay immediately', async () => {
    const view = fixture();
    await view.render('succeeded');
    assert.equal(view.clock.hidden, false);
    view.dismiss();
    assert.equal(view.clock.hidden, true);
});

test('errors can be dismissed and inline results stay with their operation', async () => {
    const error = fixture();
    await error.render('failed');
    error.advance(15000);
    assert.equal(error.clock.hidden, false);
    error.dismiss();
    assert.equal(error.clock.hidden, true);

    const inline = fixture(false);
    await inline.render('succeeded');
    inline.advance(15000);
    assert.equal(inline.clock.hidden, false);
    assert.equal(inline.clock.hasAttribute('data-clock-dismissible'), false);
});

test('the import clock can close immediately or expire without reappearing on render', async () => {
    const view = fixture(false);
    await view.render('succeeded', { clockDismissOnSuccess: 'true' });
    assert.equal(view.clock.hasAttribute('data-clock-dismissible'), true);
    view.dismiss();
    await view.render('succeeded', { clockLabel: '下書きを保存しました' });
    assert.equal(view.clock.hidden, true);

    await view.render('running', { clockSequence: '2' });
    view.advance(5000);
    assert.equal(view.clock.hidden, false);
    await view.render('succeeded');
    view.advance(5000);
    assert.equal(view.clock.hidden, true);
});

test('クリックからの計時を受付後も引き継ぎ、連打を防ぐ', async () => {
    const view = fixture();
    const key = 'delete-draft:Demo';
    await view.render('idle', { clockSequence: '0' });
    assert.equal(await view.press(key), false);
    assert.equal(view.clock.hidden, false);
    assert.equal(await view.press(key), true);
    view.advance(1500);
    await view.render('idle', { clockSequence: '1', clockKey: 'another' });
    assert.equal(view.time.textContent, '00:01');
    await view.render('running', { clockSequence: '2', clockKey: key, clockOffset: '1200' });
    view.advance(63750);
    assert.equal(view.time.textContent, '01:05');
    assert.equal(view.time.dateTime, 'PT65S');
    await view.render('idle');
    assert.equal(view.clock.hidden, true);
    assert.equal(await view.press(key), false);
});

test('確認待ちと結果不明の時間を除外し、同じ処理を再開して1時間を超える', async () => {
    const view = fixture(false);
    await view.render('running', { clockKey: 'import' });
    view.advance(2800);
    assert.equal(view.time.textContent, '00:02');
    await view.render('paused');
    view.advance(88000);
    assert.equal(view.time.textContent, '00:02');
    await view.render('running');
    view.advance(1400);
    await view.render('unknown');
    view.advance(10000);
    assert.equal(view.time.textContent, '00:04');
    await view.render('running');
    view.advance(3600000);
    assert.equal(view.time.textContent, '1:00:04');
    assert.equal(view.time.dateTime, 'PT3604S');
});

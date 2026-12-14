import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { runInNewContext } from 'node:vm';
import { 通知の回避位置 } from '../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/progress-notice-position.js';

const sourcePath = '../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/interaction.js';
const source = await readFile(new URL(sourcePath, import.meta.url), 'utf8');
const start = source.indexOf("if (typeof customElements !== 'undefined' && !customElements.get('manager-stopwatch'))");
assert.ok(start >= 0);

test('the import clock is hosted in a floating notice separate from its action footer', async () => {
    const components = '../Seamless/SeamlessManager/Components/';
    const markup = await readFile(new URL(components + '外部DB取り込み.razor', import.meta.url), 'utf8');
    const clock = await readFile(new URL(components + '管理経過時計.razor', import.meta.url), 'utf8');
    assert.match(markup, /<div class="処理通知 取り込み処理通知">\s*<管理経過時計[^\n]+\/>\s*<\/div>/u);
    assert.doesNotMatch(markup.split('<footer')[1], /<管理経過時計/u);
    assert.doesNotMatch(clock, /<details|<summary/u);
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
    let now = 0, sequence = 0, Clock;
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
        document: { addEventListener() {} },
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

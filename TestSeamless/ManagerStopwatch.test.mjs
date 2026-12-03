import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const module = await readFile(new URL('../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/interaction.js', import.meta.url), 'utf8');
const marker = '// ブラウザーで計時する。';
assert.ok(module.includes(marker));

function clockFixture(reduceMotion = false) {
    let now = 0;
    let frame;
    let clockType;
    let click;
    const microtasks = [];
    const nodes = new Map();
    const attributes = new Set();
    class HTMLElement {
        dataset = { clockSequence: '0', clockState: 'idle' };
        isConnected = true;
        hidden = true;
        querySelector(key) {
            if (!nodes.has(key)) {
                nodes.set(key, { textContent: '', setAttribute: (_, value) => { nodes.get(key).rotation = value; } });
            }
            return nodes.get(key);
        }
        hasAttribute(key) { return attributes.has(key); }
        setAttribute(key) { attributes.add(key); }
        toggleAttribute(key, value) { if (value) attributes.add(key); else attributes.delete(key); }
    }
    vm.runInNewContext(module.slice(module.indexOf(marker)), {
        HTMLElement,
        customElements: { get: () => undefined, define: (_, type) => { clockType = type; } },
        document: { addEventListener: (_, callback) => { click = callback; } },
        matchMedia: () => ({ matches: reduceMotion }),
        performance: { now: () => now },
        requestAnimationFrame: callback => { frame = callback; return 1; },
        cancelAnimationFrame: () => { frame = undefined; },
        queueMicrotask: callback => microtasks.push(callback)
    });
    const element = new clockType();
    const render = () => { while (microtasks.length) microtasks.shift()(); };
    const press = key => {
        let prevented = false;
        const button = {
            dataset: { managerClockAction: key, managerClockLabel: '削除予定を保存中', managerClockTarget: 'Demo' },
            closest: () => ({ querySelector: () => element })
        };
        click({
            target: { closest: () => button },
            preventDefault: () => { prevented = true; },
            stopImmediatePropagation: () => {}
        });
        render();
        return prevented;
    };
    const update = values => { Object.assign(element.dataset, values); element.attributeChangedCallback(); render(); };
    const tick = milliseconds => { now += milliseconds; frame?.(now); };
    const text = () => element.querySelector('[data-clock-time]').textContent;
    const angle = () => Number(element.querySelector('[data-clock-second]').rotation.split(' ')[0].slice(7));
    element.connectedCallback();
    render();
    return { element, press, update, tick, text, angle };
}

test('the click starts timing, and matching server acknowledgment preserves browser elapsed time', () => {
    const clock = clockFixture();
    assert.equal(clock.press('delete-draft:Demo'), false);
    assert.equal(clock.element.hidden, false);
    assert.equal(clock.press('delete-draft:Demo'), true);
    clock.tick(1_500);
    clock.update({ clockSequence: '1', clockKey: 'another', clockState: 'idle' });
    assert.equal(clock.text(), '00:01');
    clock.update({ clockSequence: '2', clockKey: 'delete-draft:Demo', clockState: 'running', clockOffset: '1200' });
    clock.tick(63_750);
    assert.equal(clock.text(), '01:05');
    assert.equal(clock.angle(), 31.5);
    clock.update({ clockState: 'idle' });
    assert.equal(clock.element.hidden, true);
    assert.equal(clock.press('delete-draft:Demo'), false);
});

test('waiting for the user and an unknown result freeze elapsed time until the same operation resumes', () => {
    const clock = clockFixture(true);
    clock.update({ clockSequence: '1', clockKey: 'import', clockState: 'running' });
    clock.tick(2_800);
    assert.equal(clock.angle(), 12);
    clock.update({ clockState: 'paused' });
    clock.tick(88_000);
    assert.equal(clock.text(), '00:02');
    clock.update({ clockState: 'running' });
    clock.tick(1_400);
    clock.update({ clockState: 'unknown' });
    clock.tick(10_000);
    assert.equal(clock.text(), '00:04');
    clock.update({ clockState: 'running' });
    clock.tick(3_600_000);
    assert.equal(clock.text(), '1:00:04');
});

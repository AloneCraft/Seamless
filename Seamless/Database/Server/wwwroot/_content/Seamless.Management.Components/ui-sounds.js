const preferenceKey = 'seamless.manager.sound-effects';
const presetKey = 'seamless.manager.sound-preset';
const workspace = '.管理ワークスペース[data-interactive-ready="true"]';
const toggleSelector = '[data-ui-sound-toggle]';
const presetSelector = '[data-ui-sound-preset]';
const previewSelector = '[data-ui-sound-preview]';
const noticeSelector = '[data-ui-sound-notice]';
const replaySelector = '[data-ui-sound-replay]';
const healthSelector = '[data-ui-health-monitor]';
const feedbackSelector = '[role="alert"],[data-エラー="true"],.計画グラフ警告,[data-ui-sound-warning]';
const inputSelector = 'textarea,input:not([type]),input[type="text"],input[type="search"],input[type="number"],[contenteditable="true"]';
const actionSelector = 'button,a[href],summary,[role="button"],[role="tab"],[role="treeitem"],[data-対象-id]';
const presetOne = {
    click: [[590, 0, 0.043, 0.11]],
    pending: [[450, 0, 0.036, 0.13]],
    select: [[700, 0, 0.046, 0.09]],
    open: [[410, 0, 0.060, 0.10], [620, 0.035, 0.068, 0.09]],
    cancel: [[480, 0, 0.058, 0.10], [320, 0.032, 0.062, 0.08]],
    tick: [[820, 0, 0.037, 0.075]],
    success: [[520, 0, 0.073, 0.11], [760, 0.055, 0.105, 0.10]],
    error: [[305, 0, 0.080, 0.12], [240, 0.065, 0.100, 0.09]]
};
const presets = {
    '1': presetOne,
    '2': {
        click: [[390, 0, 0.065, 0.09]],
        pending: [[340, 0, 0.052, 0.11]],
        select: [[480, 0, 0.072, 0.09]],
        open: [[355, 0, 0.082, 0.09], [475, 0.049, 0.098, 0.08]],
        cancel: [[380, 0, 0.076, 0.09], [285, 0.051, 0.090, 0.08]],
        tick: [[560, 0, 0.053, 0.065]],
        success: [[390, 0, 0.102, 0.10], [585, 0.080, 0.153, 0.09]],
        error: [[270, 0, 0.107, 0.11], [195, 0.082, 0.139, 0.09]]
    },
    '3': {
        click: [[770, 0, 0.032, 0.085, 'triangle']],
        pending: [[610, 0, 0.030, 0.10, 'triangle']],
        select: [[920, 0, 0.036, 0.075, 'triangle']],
        open: [[650, 0, 0.042, 0.075, 'triangle'], [910, 0.028, 0.052, 0.075, 'triangle']],
        cancel: [[610, 0, 0.040, 0.08, 'triangle'], [430, 0.031, 0.047, 0.075, 'triangle']],
        tick: [[1050, 0, 0.029, 0.06, 'triangle']],
        success: [[720, 0, 0.047, 0.085, 'triangle'], [1080, 0.041, 0.070, 0.08, 'triangle']],
        error: [[425, 0, 0.062, 0.095, 'triangle'], [285, 0.054, 0.085, 0.08, 'triangle']]
    }
};
const addedCues = {
    close: [[600, 0, 0.049, 0.09], [400, 0.033, 0.060, 0.08]],
    change: [[510, 0, 0.037, 0.08]],
    input: [[330, 0, 0.024, 0.045]],
    move: [[260, 0, 0.034, 0.04]],
    confirm: [[750, 0, 0.032, 0.105], [610, 0.022, 0.039, 0.07]],
    edit: [[360, 0, 0.045, 0.095], [510, 0.028, 0.045, 0.085]],
    caution: [[380, 0, 0.049, 0.10], [380, 0.065, 0.049, 0.09]],
    stop: [[290, 0, 0.035, 0.10]],
    warning: [[850, 0, 0.085, 0.16], [460, 0.10, 0.13, 0.15]],
    critical: [[890, 0, 0.075, 0.20], [890, 0.10, 0.075, 0.20], [410, 0.22, 0.18, 0.19]]
};
for (const [id, frequencyScale, timeScale, waveform] of [['1', 1, 1, 'sine'], ['2', 0.76, 1.3, 'sine'], ['3', 1.23, 0.76, 'triangle']]) {
    for (const [kind, notes] of Object.entries(addedCues)) {
        presets[id][kind] = notes.map(([frequency, offset, duration, level]) =>
            [frequency * frequencyScale, offset * timeScale, duration * timeScale, level, waveform]);
    }
}
const AudioEngine = window.AudioContext ?? window.webkitAudioContext;
const notices = new WeakMap();
const replays = new WeakMap();
const health = new Map();
const pointerMotion = new Map();
const compositions = new WeakSet();
const scrollPositions = new WeakMap();
const voices = new Set();
let enabled = readPreference();
let preset = readPreset();
let context;
let output;
let pendingResume;
let revision = 0;
let lastSound = -Infinity;
let lastTick = -Infinity;
let lastMotionSound = -Infinity;
let lastGesture = -Infinity;
let lastPriorityEnd = 0;
let pendingInitialHealth = true;

function readPreference() {
    try {
        return localStorage.getItem(preferenceKey) !== 'off';
    } catch {
        return true;
    }
}

function readPreset() {
    try {
        const value = localStorage.getItem(presetKey);
        if (Object.hasOwn(presets, value)) return value;
    } catch {}
    return '1';
}

function updateSoundControl(control) {
    if (control.matches(toggleSelector)) {
        control.setAttribute('aria-pressed', String(enabled && Boolean(AudioEngine)));
        control.disabled = !AudioEngine;
    } else if (control.matches(presetSelector)) {
        control.value = preset;
        control.disabled = !AudioEngine;
    } else {
        control.disabled = !enabled || !AudioEngine;
    }
}

function applyPreference(value, selectedPreset = preset) {
    enabled = value;
    preset = selectedPreset;
    revision++;
    setVolume();
    document.querySelectorAll(soundControlSelector).forEach(updateSoundControl);
}

function setVolume() {
    if (!output) return;
    const audible = enabled && !document.hidden;
    output.gain.setValueAtTime(audible ? 0.64 : 0, context.currentTime);
    if (!audible) {
        for (const voice of voices) voice.stop(context.currentTime);
        voices.clear();
        lastPriorityEnd = context.currentTime;
    }
}

function createAudio() {
    if (context || !AudioEngine) return;
    context = new AudioEngine();
    output = context.createGain();
    output.connect(context.destination);
    setVolume();
}

function play(kind, preview = false) {
    const cues = presets[preset];
    if (!enabled || document.hidden || context?.state !== 'running' || !Object.hasOwn(cues, kind)) return;
    const now = performance.now();
    const motion = kind === 'input' || kind === 'move';
    const priority = ['warning', 'critical', 'error', 'success', 'cancel', 'confirm', 'caution', 'pending'].includes(kind);
    if (!preview) {
        if (kind === 'tick' && (now - lastSound < 65 || now - lastTick < 130 || context.currentTime < lastPriorityEnd)) return;
        if (motion && (now - lastMotionSound < 120 || context.currentTime < lastPriorityEnd)) return;
    }
    if (motion) lastMotionSound = now;
    lastSound = now;
    if (kind === 'tick') lastTick = now;
    const startAt = priority && !preview ? Math.max(context.currentTime, lastPriorityEnd) : context.currentTime;
    for (const [frequency, offset, duration, level, waveform = 'sine'] of cues[kind]) {
        const start = startAt + offset;
        const end = start + duration;
        if (priority && !preview) lastPriorityEnd = Math.max(lastPriorityEnd, end);
        const tone = context.createOscillator();
        const envelope = context.createGain();
        tone.type = waveform;
        tone.frequency.setValueAtTime(frequency, start);
        envelope.gain.setValueAtTime(0.0001, start);
        envelope.gain.exponentialRampToValueAtTime(level, start + 0.006);
        envelope.gain.exponentialRampToValueAtTime(0.0001, end);
        tone.connect(envelope).connect(output);
        voices.add(tone);
        tone.onended = () => { voices.delete(tone); tone.disconnect(); envelope.disconnect(); };
        tone.start(start);
        tone.stop(end);
    }
}

function playInitialHealth() {
    if (!pendingInitialHealth) return;
    pendingInitialHealth = false;
    const active = document.querySelector(healthSelector)?.dataset.uiHealthActive;
    if (active) play(active);
}

function playFromGesture(kind, preview = false) {
    if (!enabled || !AudioEngine || document.hidden) return;
    try {
        createAudio();
        if (context.state === 'running') {
            play(kind, preview);
            playInitialHealth();
            return;
        }
        if (pendingResume) return;
        const request = revision;
        pendingResume = context.resume().then(() => {
            if (revision === request) {
                play(kind, preview);
                playInitialHealth();
            }
        }).catch(() => {}).finally(() => { pendingResume = null; });
    } catch {
        // 音声出力を開けない環境でも、元の操作は続行する。
    }
}

function validTarget(target) {
    return target instanceof Element && target.closest(workspace)
        && !target.closest('[inert],[aria-disabled="true"]') && !target.matches(':disabled');
}

document.addEventListener('click', event => {
    if (!event.isTrusted || !validTarget(event.target)) return;
    lastGesture = performance.now();
    const action = event.target.closest(actionSelector);
    if (!validTarget(action)) return;
    if (action.matches(toggleSelector)) {
        applyPreference(!enabled);
        try { localStorage.setItem(preferenceKey, enabled ? 'on' : 'off'); } catch {}
        if (enabled) playFromGesture('select');
        return;
    }
    if (action.matches(previewSelector)) {
        playFromGesture(action.dataset.uiSoundPreview, true);
        return;
    }
    if (action.closest('label') || event.target.closest('input,select,textarea,[contenteditable="true"]')) return;
    playFromGesture(clickSound(action));
}, true);

function clickSound(action) {
    if (action.matches('[role="tab"][aria-selected="true"]')) return;
    if (action.dataset.uiSound) return action.dataset.uiSound;
    if (action.matches('summary')) return action.parentElement.open ? 'close' : 'open';
    if (action.matches('[data-sidebar-toggle]')) return action.getAttribute('aria-expanded') === 'true' ? 'close' : 'open';
    if (action.matches('[value="cancel"]')) return 'cancel';
    if (action.matches('[data-グラフ表示="restore"]')) return 'close';
    if (action.matches('[data-破壊的="true"]')) return 'caution';
    if (action.matches('[data-menu-trigger],[data-メニュー起点],[data-サブメニュー],[data-グラフ表示="maximize"],[role="tab"],[aria-haspopup]')) return 'open';
    if (action.matches('[aria-expanded]')) return action.getAttribute('aria-expanded') === 'true' ? 'close' : 'open';
    if (action.matches('[data-対象-id][data-選択中="true"],[role="treeitem"][aria-selected="true"]')) return;
    if (action.matches('[data-対象-id],[data-grid-row-select],[role="treeitem"],[aria-pressed]') || action.closest('[data-対象-id]') && action.matches('.対象内容')) return 'select';
    if (action.matches('[data-code-completion-index]')) return;
    return 'click';
}

document.addEventListener('change', event => {
    const control = event.target;
    if (!event.isTrusted || !validTarget(control)) return;
    lastGesture = performance.now();
    if (control.matches(presetSelector)) {
        if (!Object.hasOwn(presets, control.value)) return;
        applyPreference(enabled, control.value);
        try { localStorage.setItem(presetKey, preset); } catch {}
    }
    if (control.matches('select,input[type="checkbox"],input[type="radio"]')) {
        playFromGesture('change');
    }
}, true);

document.addEventListener('input', event => {
    const target = event.target;
    if (!event.isTrusted || !validTarget(target)) return;
    lastGesture = performance.now();
    if (target.matches('input[type="range"]')) playFromGesture('move');
    if (target.matches(inputSelector) && !target.matches('[readonly]') && !event.isComposing && !compositions.has(target)) {
        playFromGesture('input');
    }
}, true);
document.addEventListener('compositionstart', event => {
    if (event.isTrusted && validTarget(event.target)) compositions.add(event.target);
}, true);
document.addEventListener('compositionend', event => {
    const target = event.target;
    if (!event.isTrusted || !validTarget(target) || !compositions.delete(target)) return;
    lastGesture = performance.now();
    if (event.data) playFromGesture('input');
}, true);
document.addEventListener('keydown', event => {
    if (!event.isTrusted || !validTarget(event.target) || event.isComposing || event.keyCode === 229) return;
    lastGesture = performance.now();
    const target = event.target;
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') playFromGesture('open');
    else if (event.key === 'Escape' && target.closest('[data-操作メニュー],dialog[open],[data-tree-name-editor]')) {
        if (target.matches('[data-tree-name-editor]')) playFromGesture('cancel');
        else if (!target.closest('[data-操作メニュー]')) playFromGesture('close');
    } else if (event.key === 'Enter' && target.matches('[data-tree-name-editor]') && target.value !== target.dataset.treeOriginalName) {
        playFromGesture('confirm');
    } else if (event.key.startsWith('Arrow') && target.matches('[role="separator"]')) {
        playFromGesture('move');
    } else if (event.key.startsWith('Arrow') && target.matches('[role="treeitem"],[data-対象-id]')) {
        playFromGesture('select');
    }
    if (!context) playFromGesture();
}, true);
document.addEventListener('contextmenu', event => {
    if (event.isTrusted && validTarget(event.target) && event.target.closest('[data-対象-id]')) {
        lastGesture = performance.now();
        playFromGesture('open');
    }
}, true);
const motionSelector = '[data-sidebar-resize],[data-db-order-handle],.関係図,.計画グラフ画面';
document.addEventListener('pointerdown', event => {
    if (!event.isTrusted || !validTarget(event.target)) return;
    lastGesture = performance.now();
    if (!context && !event.target.closest(actionSelector)) playFromGesture();
    if (event.target.closest(motionSelector)) pointerMotion.set(event.pointerId, [event.clientX, event.clientY]);
}, true);
document.addEventListener('pointermove', event => {
    const previous = pointerMotion.get(event.pointerId);
    if (!event.isTrusted || !previous || (previous[0] === event.clientX && previous[1] === event.clientY)) return;
    pointerMotion.set(event.pointerId, [event.clientX, event.clientY]);
    play('move');
}, true);
for (const eventName of ['pointerup', 'pointercancel', 'lostpointercapture']) {
    document.addEventListener(eventName, event => pointerMotion.delete(event.pointerId), true);
}
document.addEventListener('wheel', event => {
    if (!event.isTrusted || !validTarget(event.target)) return;
    lastGesture = performance.now();
    if (!event.target.closest('.関係図') && event.target.closest(motionSelector) && (event.deltaX || event.deltaY)) play('move');
}, { capture: true, passive: true });
document.addEventListener('scroll', event => {
    const target = event.target;
    if (!event.isTrusted || !validTarget(target) || performance.now() - lastGesture > 500) return;
    const previous = scrollPositions.get(target);
    const position = target.scrollLeft + ':' + target.scrollTop;
    scrollPositions.set(target, position);
    if (position !== previous) play('move');
}, { capture: true, passive: true });
document.addEventListener('dragover', event => {
    if (event.isTrusted && validTarget(event.target) && event.target.closest('[data-object-order-group],[data-db-order-row],[data-列名]')) play('move');
}, true);
document.addEventListener('seamless-ui-sound', event => {
    if (validTarget(event.target)) playFromGesture(event.detail === 'menu-action' ? clickSound(event.target) : event.detail);
}, true);

function readNotice(notice) {
    const kind = notice.dataset.uiSoundNotice;
    const message = notice.textContent.trim();
    const key = kind + '\n' + message;
    const changed = notices.get(notice) !== key && kind && message;
    if (changed) play(kind);
    notices.set(notice, key);
    return changed ? kind : undefined;
}

function readHealth(element) {
    const key = element.dataset.uiHealthMonitor;
    const transition = Number(element.dataset.uiHealthTransition);
    if (!transition || transition <= (health.get(key) ?? 0)) return;
    health.set(key, transition);
    if (!pendingInitialHealth) play(element.dataset.uiHealthAlert);
}

function readFeedback(element, initial, directKinds) {
    const message = element.textContent.trim();
    const key = element.matches('.計画グラフ警告:not([role="alert"]),[data-ui-sound-warning]') ? 'warning' : 'error';
    const active = element.matches(feedbackSelector) ? message : '';
    if (!initial && active && notices.get(element) !== active && !directKinds?.has(key)) play(key);
    notices.set(element, active);
}

function readReplay(section) {
    const state = section.dataset.uiSoundReplay;
    const observed = Number(section.dataset.replayObserved);
    const before = replays.get(section);
    replays.set(section, { state, observed });
    if (!before || before.state !== 'running') return;
    if (state === 'complete') {
        const outcome = section.dataset.replayOutcome;
        play(outcome === 'Failed' ? 'error' : outcome === 'Cancelled' ? 'cancel' : 'success');
    } else if (state === 'running' && observed > before.observed) {
        play('tick');
    }
}

function visit(element, initial = false, directKinds) {
    if (element.matches(soundControlSelector)) updateSoundControl(element);
    if (!element.closest(workspace)) return;
    if (element.matches(noticeSelector)) {
        const kind = readNotice(element);
        if (kind) directKinds?.add(kind);
    } else if (element.matches(feedbackSelector) || notices.has(element)) {
        readFeedback(element, initial, directKinds);
    }
    if (element.matches(replaySelector)) readReplay(element);
    if (element.matches(healthSelector)) readHealth(element);
}

const soundControlSelector = [toggleSelector, presetSelector, previewSelector].join(',');
const selector = [soundControlSelector, noticeSelector, replaySelector, healthSelector, feedbackSelector].join(',');
new MutationObserver(records => {
    const changed = new Set();
    for (const record of records) {
        const element = record.target instanceof Element ? record.target : record.target.parentElement;
        const marked = element?.closest(selector);
        if (marked) changed.add(marked);
        else if (element && notices.has(element)) changed.add(element);
        for (const node of record.addedNodes) {
            if (!(node instanceof Element)) continue;
            if (node.matches(selector)) changed.add(node);
            node.querySelectorAll(selector).forEach(element => changed.add(element));
        }
    }
    const directKinds = new Set();
    for (const element of changed) if (element.matches(noticeSelector)) visit(element, false, directKinds);
    for (const element of changed) if (!element.matches(noticeSelector)) visit(element, false, directKinds);
}).observe(document.body, {
    subtree: true, childList: true, characterData: true, attributes: true,
    attributeFilter: ['data-ui-sound-notice', 'data-ui-sound-replay', 'data-replay-observed', 'data-ui-health-transition', 'data-ui-sound-warning', 'data-エラー']
});

document.querySelectorAll(selector).forEach(element => visit(element, true));
document.addEventListener('visibilitychange', setVolume);
window.addEventListener('storage', event => {
    if (event.key === preferenceKey || event.key === presetKey || event.key === null) {
        applyPreference(readPreference(), readPreset());
    }
});

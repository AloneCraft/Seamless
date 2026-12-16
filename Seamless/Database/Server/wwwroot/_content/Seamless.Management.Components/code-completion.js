import {入力の変換を監視,候補の編集,名前の一致,編集差分,入力欄の対,入力欄に適用} from './editor-input.js';

let nextOptionId = 0;
function caretBounds(input) {
    const style = getComputedStyle(input);
    const mirror = document.createElement('div');
    Object.assign(mirror.style, {
        position: 'fixed', top: '0', left: '0', visibility: 'hidden', pointerEvents: 'none',
        whiteSpace: 'pre', fontFamily: style.fontFamily, fontSize: style.fontSize, fontWeight: style.fontWeight,
        fontStyle: style.fontStyle, lineHeight: style.lineHeight, fontVariantLigatures: style.fontVariantLigatures,
        tabSize: style.tabSize, letterSpacing: style.letterSpacing, wordSpacing: style.wordSpacing
    });
    const marker = document.createElement('span');
    marker.textContent = '\u200b';
    mirror.append(input.value.slice(0, input.selectionEnd), marker);
    document.body.append(mirror);
    const point = marker.getBoundingClientRect();
    mirror.remove();
    const bounds = input.getBoundingClientRect();
    const x = bounds.left + input.clientLeft + parseFloat(style.paddingLeft) + point.left - input.scrollLeft;
    const y = bounds.top + input.clientTop + parseFloat(style.paddingTop) + point.top - input.scrollTop;
    const height = parseFloat(style.lineHeight) || point.height;
    const viewportWidth = document.documentElement.clientWidth;
    const viewportHeight = document.documentElement.clientHeight;
    if (x < Math.max(0, bounds.left) || x > Math.min(viewportWidth, bounds.right)
        || y + height < Math.max(0, bounds.top) || y > Math.min(viewportHeight, bounds.bottom)) return null;
    return {x, y, height, viewportWidth, viewportHeight};
}
// 候補リスト自体のスクロールでは本文のキャレット位置は変わらない。
function 位置に影響するか(input, event) {
    return event?.type !== 'scroll' || event.target === document || event.target === window || event.target.contains(input);
}
// 修飾キー付きの移動・改行・逆方向の Tab を候補操作として消費しない。
function 補完操作を譲る(event) {
    return (event.shiftKey || event.ctrlKey || event.altKey || event.metaKey) &&
        (event.key === 'ArrowUp' || event.key === 'ArrowDown' || event.key === 'Tab' || event.key === 'Enter');
}
function 補完選択を移す(input, previous, next) {
    if (previous !== next) previous?.setAttribute('aria-selected', 'false');
    next.setAttribute('aria-selected', 'true');
    input.setAttribute('aria-activedescendant', next.id);
    next.scrollIntoView({block:'nearest'});
}

export function SQL補完を初期化(input, receiver) {
    const events = new AbortController();
    const list = document.createElement('div');
    const status = document.createElement('small');
    list.id = 'sql-completion-' + ++nextOptionId;
    list.className = 'コード補完候補';
    list.dataset.caretPositioned = 'true';
    list.setAttribute('role', 'listbox');
    list.setAttribute('aria-label', 'SQL の補完候補');
    status.setAttribute('role', 'status');
    list.hidden = true;
    list.style.position = 'fixed';
    input.closest('.コード操作枠').append(list, status);
    input.setAttribute('aria-controls', list.id);
    let timer = 0, active = 0, current = null;
    const scope = () => input.closest('[data-query-context]')?.dataset.queryContext;
    const scopeObserver = new MutationObserver(hide);
    const scopeElement = input.closest('[data-query-context]');
    if (scopeElement) scopeObserver.observe(scopeElement, {attributes:true, attributeFilter:['data-query-context']});
    const options = {signal: events.signal};
    function hide() {
        clearTimeout(timer);
        list.hidden = true;
        if (list.firstChild) list.replaceChildren();
        current = null;
        status.textContent = '';
        input.removeAttribute('aria-activedescendant');
    }
    function position(event) {
        if (list.hidden || !位置に影響するか(input, event)) return;
        const caret = caretBounds(input);
        if (!caret) { hide(); return; }
        const {x,y,height,viewportWidth,viewportHeight} = caret;
        const width = list.offsetWidth;
        list.style.left = Math.max(0, Math.min(x, viewportWidth - width - 4)) + 'px';
        list.style.top = Math.max(0, y + height + list.offsetHeight < viewportHeight ? y + height : y - list.offsetHeight) + 'px';
    }
    function select(index) {
        const previous = list.children[active];
        active = index;
        補完選択を移す(input, previous, list.children[index]);
    }
    function matches(value, caret) {
        return !IME.変換中 && !input.readOnly && input.value === value && input.selectionStart === caret && input.selectionEnd === caret;
    }
    function apply(index) {
        const choice = current;
        hide();
        if (!choice?.items || choice.scope !== scope() || !matches(choice.value, choice.caret)) return;
        const insert = choice.items[index].text.replace(/\r\n?/g, '\n');
        // maxlength を超えるとブラウザーが候補の途中までを確定してしまう。
        const limit = input.maxLength;
        if (limit >= 0 && choice.value.length - (choice.end - choice.start) + insert.length > limit) {
            status.textContent = `補完すると文字数の上限（${limit}文字）を超えます。`;
            return;
        }
        入力欄に適用(input, {開始:choice.start, 終了:choice.end, 挿入:insert, アンカー:choice.start + insert.length});
    }
    function request(explicit) {
        hide();
        const value = input.value, caret = input.selectionStart;
        if (!matches(value, caret) || (!explicit && !/[.\p{L}\p{N}_\["\]]$/u.test(value.slice(0, caret)))) return;
        const owner = current = {value, caret, scope:scope()};
        const isCurrent = () => current === owner && owner.scope === scope() && document.activeElement === input && matches(value, caret);
        timer = setTimeout(async () => {
            timer = 0;
            if (!isCurrent()) return;
            try {
                const result = await receiver.invokeMethodAsync('SQL補完候補Async', value, caret);
                if (!isCurrent()) return;
                if (!result?.items.length) { hide(); return; }
                owner.items = result.items;
                owner.start = result.start;
                owner.end = result.end;
                list.replaceChildren(...result.items.map((item, i) => {
                    const option = document.createElement('div');
                    option.className = '補完候補行';
                    option.id = list.id + '-' + i;
                    option.setAttribute('role', 'option');
                    option.setAttribute('aria-selected', 'false');
                    option.textContent = item.name;
                    option.dataset.sqlCompletion = i;
                    return option;
                }));
                list.hidden = false;
                position();
                active = 0;
                if (!list.hidden) select(0);
            } catch {
                if (isCurrent()) {
                    status.textContent = 'SQL の補完候補を取得できませんでした。';
                }
            }
        }, explicit ? 0 : 120);
    }
    input.addEventListener('input', event => {
        if (event.isComposing || event.inputType === 'insertReplacementText') hide();
        else request(false);
    }, options);
    const IME = 入力の変換を監視(input, hide, () => request(false));
    input.addEventListener('keydown', event => {
        if (IME.変換中 || event.isComposing || event.keyCode === 229) return;
        if ((event.ctrlKey || event.metaKey) && (event.code === 'Space' || event.key === ' ')) {
            event.preventDefault(); request(true); return;
        }
        if (event.key === 'Escape' && (current || status.textContent)) { event.preventDefault(); hide(); return; }
        if (補完操作を譲る(event)) { if (current) hide(); return; }
        if (!current?.items) return;
        if (!matches(current.value, current.caret) || current.scope !== scope()) { hide(); return; }
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            select((active + (event.key === 'ArrowDown' ? 1 : -1) + current.items.length) % current.items.length);
        } else if (event.key === 'Enter' || event.key === 'Tab') {
            event.preventDefault(); apply(active);
        }
    }, options);
    input.addEventListener('selectionchange', () => { if (current && !matches(current.value, current.caret)) hide(); }, options);
    input.addEventListener('blur', hide, options);
    window.addEventListener('scroll', position, {...options,capture:true});
    window.addEventListener('resize', position, options);
    list.addEventListener('pointerdown', event => {
        const item = event.target.closest('[data-sql-completion]');
        if (item && event.button === 0) { event.preventDefault(); apply(Number(item.dataset.sqlCompletion)); }
    }, options);
    return {dispose() { IME.dispose(); hide(); scopeObserver.disconnect(); events.abort(); list.remove(); status.remove(); input.removeAttribute('aria-controls'); }};
}

export function 初期化(root, input, receiver, failureMessage) {
    if (!root?.isConnected || !input?.isConnected || !root.contains(input)) return null;
    let disposed = false;
    let compositionEnded = false;
    let inFlight = false;
    let selected = 0;
    let explicitlySelected = false;
    let generation = 0;
    let pendingRequest = null;
    let requestFrame = null;
    let requested = null;
    let pendingChoice = null;
    let statementRequest = null;
    let signatureRequest = null;
    let signatureTimer = 0;
    const signature = () => root.querySelector('[data-code-signature]');
    const list = () => root.querySelector('[role="listbox"]');
    const options = () => root.querySelectorAll('[data-code-completion-index]:not([hidden])');
    const ownsFocus = () => root.contains(document.activeElement);
    const place = event => {
        if (document.activeElement !== input || !位置に影響するか(input, event)) return;
        const advice = signature();
        const popup = list();
        const showAdvice = advice && !advice.hidden;
        const showPopup = popup && !popup.hidden;
        if (!showAdvice && !showPopup) return;
        const caret = caretBounds(input);
        if (showAdvice) advice.style.visibility = caret ? 'visible' : 'hidden';
        if (!caret) {
            if (showPopup) void cancel();
            return;
        }
        const {x, y, height, viewportWidth, viewportHeight} = caret;
        const margin = 8;
        if (showAdvice) {
            const size = advice.getBoundingClientRect();
            advice.style.left = `${Math.max(margin, Math.min(x, viewportWidth - size.width - margin))}px`;
            advice.style.top = `${y >= size.height + 8 ? y - size.height - 4 : y + height + 4}px`;
        }
        if (!showPopup) return;
        const size = popup.getBoundingClientRect();
        let left = x + margin;
        let top = y;
        if (left + size.width > viewportWidth - margin) {
            left = x - margin - size.width;
            if (left < margin) { left = Math.max(margin, viewportWidth - size.width - margin); top = y + height; }
        }
        top = Math.max(margin, Math.min(top, viewportHeight - size.height - margin));
        popup.style.left = `${left}px`;
        popup.style.top = `${top}px`;
        popup.dataset.caretPositioned = 'true';
    };
    let alert;
    const clearError = () => {
        alert?.remove();
        alert = null;
    };
    const report = (error, snapshot) => {
        if (!matches(snapshot)) return;
        if (!alert) {
            alert = document.createElement('p');
            alert.setAttribute('role', 'alert');
            alert.dataset.completionError = 'true';
            root.append(alert);
        }
        alert.textContent = failureMessage;
        console.error('Code completion interop failed', error);
    };
    const cancelScheduled = () => {
        if (requestFrame === null) return;
        cancelAnimationFrame(requestFrame);
        requestFrame = null;
    };
    const resetCompletion = () => {
        cancelScheduled();
        clearError();
        statementRequest = null;
        generation++; pendingRequest = null; requested = null; pendingChoice = null;
        const popup = list(); if (popup) popup.hidden = true;
        input.removeAttribute('aria-activedescendant');
        return popup;
    };
    const cancel = () => {
        const sent = inFlight || requested !== null;
        const popup = resetCompletion();
        // 表示前の予約だけならサーバー側に取り消す解析も候補もない。
        if (!sent && !popup && !root.querySelector('[data-code-completion] [role="status"]')) return;
        const snapshot = capture();
        return receiver.invokeMethodAsync('補完取消Async').catch(error => {
            if (!requested) report(error, snapshot);
        });
    };
    const hideSignature = () => {
        signatureRequest = null;
        clearTimeout(signatureTimer);
        const advice = signature();
        if (advice) advice.hidden = true;
    };
    const updateSignature = () => {
        hideSignature();
        if (disposed || IME.変換中 || input.readOnly || document.activeElement !== input) return;
        const snapshot = capture();
        if (snapshot.position !== input.selectionEnd) return;
        const before = snapshot.text.slice(0, snapshot.position);
        if (!/\bnew\b[^;\r\n]*\(|[\p{ID_Continue}>)]\s*\([^()]*$/u.test(before)
            && signature()?.childElementCount === 0) return;
        signatureRequest = snapshot;
        signatureTimer = setTimeout(async () => {
            if (signatureRequest !== snapshot) return;
            if (!matches(snapshot)) { hideSignature(); return; }
            try {
                const hints = await receiver.invokeMethodAsync('引数案内Async', snapshot.position, snapshot.text);
                const advice = signature();
                if (signatureRequest !== snapshot) return;
                if (!advice || !matches(snapshot)) { hideSignature(); return; }
                const rows = [];
                for (const hint of hints ?? []) {
                    const row = document.createElement('div');
                    row.append(hint.type, '(');
                    hint.parameters.forEach((text, index) => {
                        if (index > 0) row.append(', ');
                        const parameter = document.createElement(index === hint.activeParameter ? 'strong' : 'span');
                        parameter.textContent = text;
                        row.append(parameter);
                    });
                    row.append(')');
                    rows.push(row);
                }
                if (hints?.some(hint => hint.fromReturnType)) {
                    const note = document.createElement('small');
                    note.textContent = advice.dataset.inferredNote;
                    rows.push(note);
                }
                advice.replaceChildren(...rows);
                if (!rows.length) { hideSignature(); return; }
                advice.hidden = false;
                place();
            } catch (error) {
                if (signatureRequest !== snapshot) return;
                hideSignature();
                report(error, snapshot);
            }
        }, 120);
    };
    const update = () => {
        if (disposed) return;
        invalidateAssistance();
        if (requested && requested.scope !== root.dataset.completionScope) {
            const previous = requested;
            requested = null;
            pendingRequest = null;
            pendingChoice = null;
            if (matchesInput(previous)) {
                // 入力を受けて解析用の範囲が変わった場合は、古い結果を隠して同じ位置から取得し直す。
                const current = capture();
                scheduleRequest(current);
            }
        }
        const popup = list();
        if (popup) {
            const prefix = requested?.prefix;
            const entries = popup.querySelectorAll('[data-code-completion-index]');
            for (const entry of entries) {
                const name=entry.dataset.completionName.replace(/^@/, '');
                const sql=entry.querySelector('.コード補完詳細')?.textContent.split(' · SQL ')[1];
                const shortName = name.split('.').at(-1).replace(/^@/, '');
                entry.hidden=prefix!=null&&名前の一致(shortName,prefix)===Infinity&&(!sql||名前の一致(sql,prefix)===Infinity);
                if (entry.hidden) entry.setAttribute('aria-selected', 'false');
            }
        }
        const entries = options();
        if (popup) popup.hidden = !requested || !matches(requested) || entries.length === 0;
        selected = Math.min(selected, Math.max(0, entries.length - 1));
        entries.forEach((entry, index) => {
            if (!entry.id) entry.id = `completion-option-${++nextOptionId}`;
            entry.setAttribute('aria-selected', String(index === selected));
        });
        if (entries.length && !list()?.hidden) input.setAttribute('aria-activedescendant', entries[selected].id);
        else input.removeAttribute('aria-activedescendant');
        place();
    };
    const matchesInput = request => !disposed && !IME.変換中 && !input.readOnly && document.activeElement === input
        && generation === request.generation && input.value === request.text
        && input.selectionStart === request.position && input.selectionEnd === request.end;
    const matches = request => matchesInput(request) && root.dataset.completionScope === request.scope;
    const capture = () => ({
        text: input.value, position: input.selectionStart, end: input.selectionStart,
        scope: root.dataset.completionScope, generation
    });
    const request = async snapshot => {
        if (!matches(snapshot)) return;
        cancelScheduled();
        if (inFlight) { pendingRequest = snapshot; return; }
        clearError();
        inFlight = true; requested = snapshot;
        if (snapshot.prefix == null) {
            selected = 0;
            explicitlySelected = false;
        }
        try {
            const method = snapshot.prefix == null ? '補完要求Async' : '補完再要求Async';
            await receiver.invokeMethodAsync(method, snapshot.position, snapshot.text);
            snapshot.ready = true;
        }
        catch (error) { report(error, snapshot); }
        finally {
            inFlight = false;
            const next = pendingRequest; pendingRequest = null;
            if (next) void request(next);
            else if (pendingChoice?.snapshot === snapshot && snapshot.ready) {
                const choice = pendingChoice; pendingChoice = null;
                void apply(choice);
            }
        }
    };
    const apply = async ({ snapshot, name, kind }) => {
        if (disposed || IME.変換中 || !ownsFocus() || !snapshot || snapshot !== requested) return;
        if (!matches(snapshot)) { await cancel(); return; }
        if (!snapshot.ready) { pendingChoice = { snapshot, name, kind }; return; }
        if (inFlight) return;
        inFlight = true;
        try {
            const result = await receiver.invokeMethodAsync('補完候補を選ぶAsync', name, kind, input.value);
            if (result && matches(snapshot)) {
                // 解析側の応答中に入力やキャレットが変わっていない場合だけ、通常の入力イベントへ渡す。
                let 変更={...編集差分(input.value,result.text),アンカー:result.position};
                if (kind==='Method'&&result.text[result.position]!=='(') {
                    変更={...編集差分(input.value,result.text.slice(0,result.position)+'()'+result.text.slice(result.position)),
                        アンカー:result.position+1,対:{開き:'(',閉じ:')',位置:result.position}};
                }
                if (対入力.適用(変更))
                    input.dispatchEvent(new CustomEvent('seamless-ui-sound', { bubbles: true, detail: 'confirm' }));
            }
        } catch (error) { report(error, snapshot); }
        finally {
            inFlight = false;
            const next = pendingRequest; pendingRequest = null;
            if (next) void request(next);
        }
    };
    const choose = entry => {
        if (entry) return apply({ snapshot: requested, name: entry.dataset.completionName, kind: entry.dataset.completionKind });
    };
    const keydown = async event => {
        if (disposed || event.target !== input || input.readOnly || IME.変換中 || event.isComposing || event.keyCode === 229) return;
        if (compositionEnded && ['Enter', 'Escape'].includes(event.key)) { compositionEnded = false; return; }
        compositionEnded = false;
        if (event.ctrlKey&&event.shiftKey&&!event.altKey&&event.key==='Enter') {
            event.preventDefault();event.stopPropagation();
            if (input.selectionStart !== input.selectionEnd) return;
            const 状態=statementRequest=capture();
            try {
                const 続き=await receiver.invokeMethodAsync('文の続きを取得',状態.position,状態.text);
                if (続き&&statementRequest===状態&&matches(状態)) 対入力.適用({開始:状態.position,終了:状態.position+続き.existing,
                    挿入:続き.text,アンカー:状態.position+続き.text.length});
            } catch (error) {
                if (statementRequest===状態) report(error, 状態);
            } finally {
                if (statementRequest===状態) statementRequest=null;
            }
            return;
        }
        if (event.key === 'Escape' && (signatureRequest || statementRequest)) {
            event.preventDefault(); event.stopPropagation(); hideSignature(); await cancel(); return;
        }
        if (event.ctrlKey && !event.altKey && !event.metaKey && (event.code === 'Space' || event.key === ' ')) {
            event.preventDefault(); event.stopPropagation();
            await request(capture());
            return;
        }
        if (event.key === 'Escape' && (requestFrame !== null || inFlight || pendingRequest || alert)) {
            event.preventDefault(); event.stopPropagation(); await cancel(); return;
        }
        if (補完操作を譲る(event)) {
            if (requestFrame !== null || requested || pendingRequest) await cancel();
            return;
        }
        const popup = list();
        if (!popup || popup.hidden) return;
        if (!requested || !matches(requested)) { await cancel(); return; }
        if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); await cancel(); }
        else if (['ArrowDown', 'ArrowUp'].includes(event.key)) {
            const entries = options();
            if (!entries.length) { await cancel(); return; }
            event.preventDefault(); event.stopPropagation();
            const previous = entries[selected];
            const delta = event.key === 'ArrowDown' ? 1 : -1;
            selected = (selected + delta + entries.length) % entries.length;
            explicitlySelected = true;
            補完選択を移す(input, previous, entries[selected]);
        } else if (event.key === 'Enter' || event.key === 'Tab') {
            const entry = options()[selected];
            if (!entry) { await cancel(); return; }
            event.preventDefault(); event.stopPropagation(); await choose(entry);
        } else if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) { await cancel(); }
    };
    const pointerdown = event => {
        const entry = event.target.closest('[data-code-completion-index]');
        if (event.target === input && (requestFrame !== null || list() || inFlight)) { void cancel(); return; }
        if (event.button !== 0 || !entry || !root.contains(entry)) return;
        event.preventDefault(); void choose(entry);
    };
    const scheduleRequest = snapshot => {
        // 同じフレームで明示要求が届いたら、自動要求で選択を先頭へ戻さない。
        cancelScheduled();
        requestFrame = requestAnimationFrame(() => {
            requestFrame = null;
            void request(snapshot);
        });
    };
    const requestAfterInput = data => {
        const snapshot = capture();
        const offset = snapshot.position;
        const dot = snapshot.text[offset - 1] === '.' && (data == null || data.endsWith('.'));
        const alias = snapshot.text.slice(Math.max(0, offset - 2), offset) === '::' && (data == null || data.endsWith(':'));
        const identifier = /[\p{ID_Continue}@]$/u.test(snapshot.text.slice(0, offset))
            && (data == null || /[\p{ID_Continue}@]$/u.test(data));
        if (dot || alias || identifier) scheduleRequest(snapshot);
    };
    const inputChanged = event => {
        const previous = requested;
        const popup = resetCompletion();
        updateSignature();
        if (IME.変換中 || event.isComposing) return;
        if (event.inputType === 'insertReplacementText' && event.data === '.') {
            requestAfterInput(event.data);
            return;
        }
        if (event.inputType !== 'insertText') return;
        const snapshot = capture();
        const added = snapshot.position - (previous?.position ?? snapshot.position);
        if (popup && previous && previous.scope === snapshot.scope && added > 0) {
            const before = snapshot.text.slice(0, snapshot.position);
            const inserted = before.slice(previous.position);
            if (/^[\p{ID_Continue}@]+$/u.test(inserted)
                && previous.text === before.slice(0, previous.position) + snapshot.text.slice(snapshot.position)) {
                snapshot.prefix = (before.match(/[\p{ID_Continue}@]+$/u)?.[0] ?? '').replace(/^@/, '');
                selected = 0; explicitlySelected = false; requested = snapshot;
                update();
                options()[0]?.scrollIntoView({ block: 'nearest' });
                scheduleRequest(snapshot);
                return;
            }
        }
        requestAfterInput(event.data);
    };
    const beforeinput = event => {
        const character = event.data;
        if (event.inputType !== 'insertText' || event.isComposing || IME.変換中 || !event.cancelable
            || !requested || !matches(requested) || input.selectionEnd !== input.selectionStart || list()?.hidden !== false) return;
        const entry = options()[selected];
        if (!entry) return;
        const kind = entry.dataset.completionKind;
        const cursor = input.selectionStart;
        const prefix = input.value.slice(0, cursor).match(/@?[\p{ID_Continue}]+$/u)?.[0] ?? '';
        const name = entry.dataset.completionName;
        const sql=entry.querySelector('.コード補完詳細')?.textContent.split(' · SQL ')[1];
        if (prefix&&名前の一致(name.replace(/^@/, ''),prefix.replace(/^@/, ''))===Infinity&&
            (!sql||名前の一致(sql,prefix.replace(/^@/, ''))===Infinity)) return;
        const suffix = input.value.slice(cursor).match(/^[\p{ID_Continue}]+/u)?.[0] ?? '';
        const 変更=候補の編集(input.value,{開始:cursor-prefix.length,終了:cursor+suffix.length,名前:name,種類:kind,位置:cursor},character,explicitlySelected);
        if (変更&&対入力.適用(変更,character)) event.preventDefault();
    };
    const compositionStart = () => { compositionEnded = false; hideSignature(); void cancel(); };
    const compositionEnd = event => {
        compositionEnded = true;
        if (event.data) requestAfterInput(event.data);
        updateSignature();
    };
    const blur = () => { hideSignature(); void cancel(); };
    const listeners = new AbortController();
    const listenerOptions = { signal: listeners.signal };
    input.addEventListener('keydown', keydown, listenerOptions);
    input.addEventListener('beforeinput', beforeinput, listenerOptions);
    const IME = 入力の変換を監視(input, compositionStart, compositionEnd);
    const 対入力=入力欄の対(input,IME);
    input.addEventListener('input', inputChanged, listenerOptions);
    // 同じ位置へ戻っても、移動前に要求した候補は確定できないようにする。
    const invalidateAssistance = () => {
        if (statementRequest && !matches(statementRequest)) statementRequest = null;
        if (signatureRequest && !matches(signatureRequest)) hideSignature();
    };
    const selectionChanged = () => {
        invalidateAssistance();
        const snapshot = pendingRequest ?? requested;
        if (snapshot && !matchesInput(snapshot)) void cancel();
    };
    input.addEventListener('selectionchange', selectionChanged, listenerOptions);
    input.addEventListener('select', updateSignature, listenerOptions);
    input.addEventListener('click', updateSignature, listenerOptions);
    const caretMoved = event => {
        if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'].includes(event.key)) updateSignature();
    };
    input.addEventListener('keyup', caretMoved, listenerOptions);
    root.addEventListener('pointerdown', pointerdown, listenerOptions);
    input.addEventListener('blur', blur, listenerOptions);
    window.addEventListener('scroll', place, { ...listenerOptions, capture: true });
    window.addEventListener('resize', place, listenerOptions);
    return {
        update,
        dispose() {
            disposed = true;
            resetCompletion();
            hideSignature();
            対入力.dispose();
            listeners.abort();
            IME.dispose();
            input.removeAttribute('aria-activedescendant');
        }
    };
}

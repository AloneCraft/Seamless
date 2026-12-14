import {候補の編集,名前の一致,編集差分,入力欄の対,入力欄に適用} from './editor-input.js';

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
    return {
        x: bounds.left + input.clientLeft + parseFloat(style.paddingLeft) + point.left - input.scrollLeft,
        y: bounds.top + input.clientTop + parseFloat(style.paddingTop) + point.top - input.scrollTop,
        height: parseFloat(style.lineHeight), bounds
    };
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
    let generation = 0, timer = 0, active = 0, current = null, composing = false, pending = false;
    const scope = () => input.closest('[data-sql-completion-scope]')?.dataset.sqlCompletionScope;
    const scopeObserver = new MutationObserver(hide);
    const scopeElement = input.closest('[data-sql-completion-scope]');
    if (scopeElement) scopeObserver.observe(scopeElement, {attributes:true, attributeFilter:['data-sql-completion-scope']});
    const options = {signal: events.signal};
    function hide() {
        generation++;
        clearTimeout(timer);
        pending = false;
        list.hidden = true;
        current = null;
        status.textContent = '';
        input.removeAttribute('aria-activedescendant');
    }
    function position() {
        if (list.hidden) return;
        const {x,y,height,bounds} = caretBounds(input);
        if (y + height < bounds.top || y > bounds.bottom) { hide(); return; }
        const width = list.offsetWidth;
        list.style.left = Math.max(0, Math.min(x, innerWidth - width - 4)) + 'px';
        list.style.top = Math.max(0, y + height + list.offsetHeight < innerHeight ? y + height : y - list.offsetHeight) + 'px';
    }
    function select(index) {
        active = index;
        Array.from(list.children).forEach((item, i) => item.setAttribute('aria-selected', String(i === active)));
        const item = list.children[active];
        input.setAttribute('aria-activedescendant', item.id);
        item.scrollIntoView({block:'nearest'});
    }
    function matches(value, caret) {
        return !composing && !input.readOnly && input.value === value && input.selectionStart === caret && input.selectionEnd === caret;
    }
    function apply(index) {
        const choice = current;
        hide();
        if (!choice || choice.scope !== scope() || !matches(choice.value, choice.caret)) return;
        const insert = choice.items[index].text;
        入力欄に適用(input, {開始:choice.start, 終了:choice.end, 挿入:insert, アンカー:choice.start + insert.length});
    }
    function request(explicit) {
        hide();
        const value = input.value, caret = input.selectionStart, version = generation, requestedScope = scope();
        if (!matches(value, caret) || (!explicit && !/[.\p{L}\p{N}_\["\]]$/u.test(value.slice(0, caret)))) return;
        pending = true;
        timer = setTimeout(async () => {
            timer = 0;
            try {
                const result = await receiver.invokeMethodAsync('SQL補完候補Async', value, caret);
                if (version !== generation || requestedScope !== scope() || document.activeElement !== input || !matches(value, caret) || !result?.items.length) return;
                current = {...result, value, caret, scope:requestedScope};
                list.replaceChildren(...result.items.map((item, i) => {
                    const option = document.createElement('div');
                    option.className = '補完候補行';
                    option.id = list.id + '-' + i;
                    option.setAttribute('role', 'option');
                    option.textContent = item.name;
                    option.dataset.sqlCompletion = i;
                    return option;
                }));
                list.hidden = false;
                position();
                if (!list.hidden) select(0);
            } catch {
                if (version === generation && !events.signal.aborted && matches(value,caret)) {
                    status.textContent = 'SQL の補完候補を取得できませんでした。';
                }
            } finally {
                if (version === generation) pending = false;
            }
        }, explicit ? 0 : 120);
    }
    input.addEventListener('input', event => {
        if (!event.isComposing && event.inputType !== 'insertReplacementText') request(false);
    }, options);
    input.addEventListener('compositionstart', () => { composing = true; hide(); }, options);
    input.addEventListener('compositionend', () => { composing = false; request(false); }, options);
    input.addEventListener('keydown', event => {
        if (composing || event.isComposing || event.keyCode === 229) return;
        if ((event.ctrlKey || event.metaKey) && (event.code === 'Space' || event.key === ' ')) {
            event.preventDefault(); request(true); return;
        }
        if (event.key === 'Escape' && (current || pending)) { event.preventDefault(); hide(); return; }
        if (!current) return;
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
        if (item) { event.preventDefault(); apply(Number(item.dataset.sqlCompletion)); }
    }, options);
    return {dispose() { hide(); scopeObserver.disconnect(); events.abort(); list.remove(); status.remove(); input.removeAttribute('aria-controls'); }};
}

export function 初期化(root, input, receiver, failureMessage) {
    if (!root?.isConnected || !input?.isConnected || !root.contains(input)) return null;
    let disposed = false;
    let composing = false;
    let compositionEnded = false;
    let inFlight = false;
    let selected = 0;
    let explicitlySelected = false;
    let generation = 0;
    let pendingRequest = null;
    let requested = null;
    let pendingChoice = null;
    let signatureGeneration = 0;
    let signatureTimer = 0;
    const signature = () => root.querySelector('[data-code-signature]');
    const list = () => root.querySelector('[role="listbox"]');
    const options = () => Array.from(root.querySelectorAll('[data-code-completion-index]:not([hidden])'));
    const ownsFocus = () => root.contains(document.activeElement);
    const place = () => {
        const advice = signature();
        if (advice && !advice.hidden && document.activeElement === input) {
            const { x, y, height, bounds } = caretBounds(input);
            const onScreen = x >= Math.max(0, bounds.left) && x <= bounds.right
                && y + height >= Math.max(0, bounds.top) && y <= Math.min(innerHeight, bounds.bottom);
            advice.style.visibility = onScreen ? 'visible' : 'hidden';
            const size = advice.getBoundingClientRect();
            advice.style.left = `${Math.max(8, Math.min(x, innerWidth - size.width - 8))}px`;
            advice.style.top = `${y >= size.height + 8 ? y - size.height - 4 : y + height + 4}px`;
        }
        const popup = list();
        if (!popup || popup.hidden || document.activeElement !== input) return;
        const { x, y, height, bounds } = caretBounds(input);
        const margin = 8;
        const viewportWidth = document.documentElement.clientWidth;
        const viewportHeight = document.documentElement.clientHeight;
        if (x < Math.max(0, bounds.left) || x > Math.min(viewportWidth, bounds.right)
            || y + height < Math.max(0, bounds.top) || y > Math.min(viewportHeight, bounds.bottom)) {
            delete popup.dataset.caretPositioned;
            return;
        }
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
    const report = error => {
        if (disposed) return;
        root.dataset.completionError = 'true';
        let alert = root.querySelector('[data-completion-error]');
        if (!alert) {
            alert = document.createElement('p'); alert.setAttribute('role', 'alert');
            alert.dataset.completionError = 'true'; root.append(alert);
        }
        alert.textContent = failureMessage;
        console.error('Code completion interop failed', error);
    };
    const cancel = () => {
        generation++; pendingRequest = null; requested = null; pendingChoice = null;
        const popup = list(); if (popup) popup.hidden = true;
        input.removeAttribute('aria-activedescendant');
        return receiver.invokeMethodAsync('補完取消Async').catch(report);
    };
    const hideSignature = () => {
        signatureGeneration++;
        clearTimeout(signatureTimer);
        const advice = signature();
        if (advice) advice.hidden = true;
    };
    const updateSignature = () => {
        hideSignature();
        if (disposed || composing || input.readOnly || document.activeElement !== input) return;
        const snapshot = capture();
        const current = signatureGeneration;
        const before = snapshot.text.slice(0, snapshot.position);
        if (!/\bnew\b[^;\r\n]*\(|[\p{ID_Continue}>)]\s*\([^()]*$/u.test(before)
            && signature()?.childElementCount === 0) return;
        signatureTimer = setTimeout(async () => {
            if (!matches(snapshot) || current !== signatureGeneration) return;
            try {
                const hints = await receiver.invokeMethodAsync('引数案内Async', snapshot.position, snapshot.text);
                const advice = signature();
                if (!advice || !matches(snapshot) || current !== signatureGeneration) return;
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
                advice.hidden = rows.length === 0;
                place();
            } catch (error) { report(error); }
        }, 120);
    };
    const update = () => {
        if (disposed) return;
        if (requested && requested.scope !== root.dataset.completionScope) {
            const previous = requested;
            requested = null;
            pendingRequest = null;
            pendingChoice = null;
            if (matchesInput(previous)) {
                // 入力を受けて解析用の範囲が変わった場合は、古い結果を隠して同じ位置から取得し直す。
                const current = capture();
                requestAnimationFrame(() => { if (!requested) void request(current); });
            }
        }
        const popup = list();
        if (popup) {
            const prefix = requested?.prefix;
            const entries = Array.from(popup.querySelectorAll('[data-code-completion-index]'));
            for (const entry of entries) {
                const name=entry.dataset.completionName.replace(/^@/, '');
                const sql=entry.querySelector('.コード補完詳細')?.textContent.split(' · SQL ')[1];
                const shortName = name.split('.').at(-1).replace(/^@/, '');
                entry.hidden=prefix!=null&&名前の一致(shortName,prefix)===Infinity&&(!sql||名前の一致(sql,prefix)===Infinity);
                if (entry.hidden) entry.setAttribute('aria-selected', 'false');
            }
            popup.hidden = !requested || !matches(requested) || options().length === 0;
        }
        const entries = options();
        selected = Math.min(selected, Math.max(0, entries.length - 1));
        entries.forEach((entry, index) => {
            if (!entry.id) entry.id = `completion-option-${++nextOptionId}`;
            entry.setAttribute('aria-selected', String(index === selected));
        });
        if (entries.length && !list()?.hidden) input.setAttribute('aria-activedescendant', entries[selected].id);
        else input.removeAttribute('aria-activedescendant');
        place();
    };
    const matchesInput = request => !disposed && !composing && !input.readOnly && document.activeElement === input
        && generation === request.generation && input.value === request.text
        && input.selectionStart === request.position && input.selectionEnd === request.end;
    const matches = request => matchesInput(request) && root.dataset.completionScope === request.scope;
    const capture = () => ({
        text: input.value, position: input.selectionStart, end: input.selectionStart,
        scope: root.dataset.completionScope, generation
    });
    const request = async snapshot => {
        if (!matches(snapshot)) return;
        if (inFlight) { pendingRequest = snapshot; return; }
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
        catch (error) { report(error); }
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
        if (disposed || composing || !ownsFocus() || !snapshot || snapshot !== requested) return;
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
        } catch (error) { report(error); }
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
        if (disposed || event.target !== input || input.readOnly || composing || event.isComposing || event.keyCode === 229) return;
        if (compositionEnded && ['Enter', 'Escape'].includes(event.key)) { compositionEnded = false; return; }
        compositionEnded = false;
        if (event.ctrlKey&&event.shiftKey&&!event.altKey&&event.key==='Enter') {
            event.preventDefault();event.stopPropagation();
            const 状態=capture();
            try {
                const 続き=await receiver.invokeMethodAsync('文の続きを取得',状態.position,状態.text);
                if (続き&&matches(状態)) 対入力.適用({開始:状態.position,終了:状態.position+続き.existing,
                    挿入:続き.text,アンカー:状態.position+続き.text.length});
            } catch (error) {report(error);}
            return;
        }
        if (event.key === 'Escape' && signature() && !signature().hidden) {
            event.preventDefault(); event.stopPropagation(); hideSignature(); await cancel(); return;
        }
        if (event.ctrlKey && !event.altKey && !event.metaKey && (event.code === 'Space' || event.key === ' ')) {
            event.preventDefault(); event.stopPropagation();
            await request(capture());
            return;
        }
        if (event.key === 'Escape' && (inFlight || pendingRequest)) {
            event.preventDefault(); event.stopPropagation(); await cancel(); return;
        }
        const popup = list();
        if (!popup || popup.hidden) return;
        const entries = options();
        if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); await cancel(); }
        else if (['ArrowDown', 'ArrowUp'].includes(event.key)) {
            event.preventDefault(); event.stopPropagation();
            const delta = event.key === 'ArrowDown' ? 1 : -1;
            selected = (selected + delta + entries.length) % entries.length;
            explicitlySelected = true;
            update(); entries[selected]?.scrollIntoView({ block: 'nearest' });
        } else if (event.key === 'Enter' || event.key === 'Tab') {
            event.preventDefault(); event.stopPropagation(); await choose(entries[selected]);
        } else if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) { await cancel(); }
    };
    const pointerdown = event => {
        const entry = event.target.closest('[data-code-completion-index]');
        if (event.target === input && (list() || inFlight)) { void cancel(); return; }
        if (!entry || !root.contains(entry)) return;
        event.preventDefault(); void choose(entry);
    };
    const requestAfterInput = data => {
        const snapshot = capture();
        const offset = snapshot.position;
        const dot = snapshot.text[offset - 1] === '.' && (data == null || data.endsWith('.'));
        const alias = snapshot.text.slice(Math.max(0, offset - 2), offset) === '::' && (data == null || data.endsWith(':'));
        const identifier = /[\p{ID_Continue}@]$/u.test(snapshot.text.slice(0, offset))
            && (data == null || /[\p{ID_Continue}@]$/u.test(data));
        if (dot || alias || identifier) requestAnimationFrame(() => { void request(snapshot); });
    };
    const inputChanged = event => {
        const previous = requested;
        generation++; pendingRequest = null; requested = null; pendingChoice = null;
        const popup = list(); if (popup) popup.hidden = true;
        input.removeAttribute('aria-activedescendant');
        updateSignature();
        if (composing || event.isComposing) return;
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
                requestAnimationFrame(() => { void request(snapshot); });
                return;
            }
        }
        requestAfterInput(event.data);
    };
    const beforeinput = event => {
        const character = event.data;
        if (event.inputType !== 'insertText' || event.isComposing || composing || !event.cancelable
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
    const compositionStart = () => { composing = true; compositionEnded = false; hideSignature(); void cancel(); };
    const compositionEnd = event => {
        composing = false; compositionEnded = true;
        if (event.data) requestAfterInput(event.data);
        updateSignature();
    };
    const focusout = event => { if (!root.contains(event.relatedTarget)) { hideSignature(); void cancel(); } };
    input.addEventListener('keydown', keydown);
    input.addEventListener('beforeinput', beforeinput);
    const 対入力=入力欄の対(input);
    input.addEventListener('input', inputChanged);
    input.addEventListener('select', updateSignature);
    input.addEventListener('click', updateSignature);
    const caretMoved = event => {
        if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'].includes(event.key)) updateSignature();
    };
    input.addEventListener('keyup', caretMoved);
    input.addEventListener('compositionstart', compositionStart);
    input.addEventListener('compositionend', compositionEnd);
    root.addEventListener('pointerdown', pointerdown);
    root.addEventListener('focusout', focusout);
    window.addEventListener('scroll', place, true);
    window.addEventListener('resize', place);
    return {
        update,
        dispose() {
            disposed = true; generation++; pendingRequest = null; requested = null; pendingChoice = null;
            hideSignature();
            対入力.dispose();
            input.removeEventListener('keydown', keydown);
            input.removeEventListener('beforeinput', beforeinput);
            input.removeEventListener('input', inputChanged);
            input.removeEventListener('select', updateSignature);
            input.removeEventListener('click', updateSignature);
            input.removeEventListener('keyup', caretMoved);
            input.removeEventListener('compositionstart', compositionStart);
            input.removeEventListener('compositionend', compositionEnd);
            root.removeEventListener('pointerdown', pointerdown);
            root.removeEventListener('focusout', focusout);
            window.removeEventListener('scroll', place, true);
            window.removeEventListener('resize', place);
            input.removeAttribute('aria-activedescendant');
        }
    };
}

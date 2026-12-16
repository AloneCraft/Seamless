const maximumLength = 65536;

function validDatabaseId(id) {
    return typeof id === 'string' && id.startsWith('db:') && id.length >= 4 && id.length <= 131 && !/[\u0000-\u001f\u007f-\u009f]/u.test(id);
}

function validDatabaseList(ids) {
    return Array.isArray(ids) && ids.length <= 256 && ids.every(validDatabaseId) && (ids.length < 2 || new Set(ids).size === ids.length);
}

function validate(state) {
    if (!state || ![1, 2, 3, 4, 5].includes(state.format) || !validDatabaseList(state.openDatabaseIds) ||
        typeof state.systemExpanded !== 'boolean' || !Number.isFinite(state.scrollTop) || state.scrollTop < 0 || state.scrollTop > 10000000) throw new Error('Invalid sidebar state.');
    const result = { format: state.format, openDatabaseIds: [...state.openDatabaseIds], systemExpanded: state.systemExpanded, scrollTop: state.scrollTop };
    if (state.format === 1) {
        if (state.sidebarWidth !== undefined && state.sidebarWidth !== null || state.sidebarCollapsed !== undefined && state.sidebarCollapsed !== null) throw new Error('Layout fields require sidebar format 2.');
    } else {
        if (!Number.isFinite(state.sidebarWidth) || state.sidebarWidth < 200 || state.sidebarWidth > 600 || typeof state.sidebarCollapsed !== 'boolean') throw new Error('Invalid sidebar layout.');
        result.sidebarWidth = state.sidebarWidth; result.sidebarCollapsed = state.sidebarCollapsed;
    }
    if (state.format < 3) {
        if (state.databaseOrder !== undefined && state.databaseOrder !== null) throw new Error('Display order requires sidebar format 3.');
    } else {
        if (!validDatabaseList(state.databaseOrder)) throw new Error('Invalid database display order.');
        result.databaseOrder = [...state.databaseOrder];
    }
    if (state.format < 4) {
        if (state.documents != null || state.selectedDocument != null) throw new Error('Documents require sidebar format 4.');
    } else {
        if (!Array.isArray(state.documents) || state.documents.length > 32 || state.selectedDocument != null && (!Number.isInteger(state.selectedDocument) || state.selectedDocument < 0 || state.selectedDocument >= state.documents.length)) throw new Error('Invalid saved document list.');
        result.documents = state.documents.map(doc => validateDocument(doc, state.format >= 5));
        result.selectedDocument = state.selectedDocument ?? null;
        const identities = result.documents.map(doc => JSON.stringify([doc.databaseId,doc.definitionId,doc.kind,doc.objectId,doc.schema]));
        if (new Set(identities).size !== identities.length) throw new Error('Duplicate saved documents.');
    }
    return result;
}

const queryViews = ['データ','構造','C#','実行計画','実行履歴'];
const optimizationViews = [...queryViews,'最適化'];
const documentViews = new Map([
    ['Database',['DB情報']], ['Schema',['DB情報']],
    ['Table',['データ','構造','C#','アクセス履歴']],
    ['Set',['データ']], ['SystemView',['データ']], ['SystemProperty',['データ']],
    ['Property',['データ','C#','実行計画','実行履歴']], ['RegisteredFunction',queryViews],
    ['View',optimizationViews], ['ScalarFunction',optimizationViews], ['TableFunction',optimizationViews]
]);

function validateDocument(doc, allowPublished) {
    if (!doc || typeof doc !== 'object') throw new Error('Invalid saved document.');
    if (!validDatabaseId(doc.databaseId)) throw new Error('Invalid saved database.');
    const hash = value => typeof value === 'string' && /^[0-9A-Fa-f]{64}$/u.test(value);
    const text = (value, maximum, empty) => typeof value === 'string' && value.length <= maximum && !/[\u0000-\u001f\u007f-\u009f]/u.test(value) && (empty || value.trim().length > 0);
    if (!Number.isSafeInteger(doc.databaseVersion) || doc.databaseVersion < 1 || !Number.isSafeInteger(doc.version) || doc.version < 1 || !hash(doc.databaseArtifactHash) || !hash(doc.artifactHash) || !text(doc.definitionId,128,false) || !text(doc.objectId,4096,true) || !text(doc.schema,4096,true)) throw new Error('Invalid saved document identity.');
    if (doc.publishedOnly === true) { if (!allowPublished || doc.definitionHash !== '' || !['データ','DB情報'].includes(doc.view)) throw new Error('Invalid published metadata document.'); }
    else if (doc.publishedOnly != null && doc.publishedOnly !== false || !hash(doc.definitionHash)) throw new Error('Invalid saved definition hash.');
    if (doc.kind === 'Database' || doc.kind === 'Schema') {
        if (doc.objectId !== '' || doc.kind === 'Database' && doc.schema !== '' || doc.kind === 'Schema' && doc.schema === '') throw new Error('Invalid saved membership.');
    } else if (doc.objectId === '') throw new Error('Invalid saved object.');
    if (!documentViews.get(doc.kind)?.includes(doc.view)) throw new Error('Invalid saved document view.');
    const result = { databaseId: doc.databaseId, databaseVersion: doc.databaseVersion, databaseArtifactHash: doc.databaseArtifactHash, definitionId: doc.definitionId, version: doc.version, artifactHash: doc.artifactHash, definitionHash: doc.definitionHash, kind: doc.kind, objectId: doc.objectId, schema: doc.schema, view: doc.view };
    if (doc.publishedOnly === true) result.publishedOnly = true;
    return result;
}

function readState(raw) {
    if (raw === null) return null;
    if (raw.length > maximumLength) throw new Error('Sidebar state exceeds its limit.');
    return validate(JSON.parse(raw));
}

const defaultLayout = { sidebarWidth: 320, sidebarCollapsed: false };
const emptyState = { ...defaultLayout, openDatabaseIds: [], systemExpanded: false, scrollTop: 0 };

function formatOf(state) {
    if (state.documents) return state.documents.some(doc => doc.publishedOnly) ? 5 : 4;
    if (state.databaseOrder) return 3;
    return state.sidebarWidth === undefined ? 1 : 2;
}

function listChanged(before, after) {
    if (after === undefined || before === after) return false;
    if (before === undefined) return after.length !== 0;
    if (before.length !== after.length) return true;
    for (let i = 0; i < after.length; i++) {
        const a = before[i], b = after[i];
        if (a === b) continue;
        if (typeof a === 'string') return true;
        // validateDocument で正規化した平坦な参照。省略可能な publishedOnly も両方向で比較する。
        if (a.publishedOnly !== b.publishedOnly) return true;
        for (const field in a) if (a[field] !== b[field]) return true;
    }
    return false;
}

// 別のタブが更新した項目は、このタブで変更したときだけ置き換える。
// 復元中に省略された一覧を削除とみなさず、文書と選択位置は一緒に扱う。
function mergeChanges(previous, next, latest) {
    const merged = { ...latest };
    for (const name of ['scrollTop','sidebarWidth','sidebarCollapsed','systemExpanded']) {
        if (next[name] !== undefined && next[name] !== (previous[name] ?? emptyState[name])) merged[name] = next[name];
    }
    if (listChanged(previous.openDatabaseIds, next.openDatabaseIds)) merged.openDatabaseIds = next.openDatabaseIds;
    if (listChanged(previous.databaseOrder, next.databaseOrder)) merged.databaseOrder = next.databaseOrder;
    if (next.documents && (next.selectedDocument !== (previous.selectedDocument ?? null) || listChanged(previous.documents, next.documents))) {
        merged.documents = next.documents;
        merged.selectedDocument = next.selectedDocument;
        merged.databaseOrder ??= [];
    }
    if (merged.databaseOrder || merged.sidebarWidth !== undefined || merged.sidebarCollapsed !== undefined) {
        merged.sidebarWidth ??= next.sidebarWidth;
        merged.sidebarCollapsed ??= next.sidebarCollapsed;
    }
    merged.format = formatOf(merged);
    return merged;
}

export function initialize(root, key, bridge) {
    if (typeof key !== 'string' || !/^Seamless\.Manager\.Sidebar\.v1\.[0-9a-f]{32}\.[A-Za-z0-9+/]+=*$/u.test(key)) throw new Error('Authenticated sidebar key is required.');
    const sidebar = root.querySelector('.ナビゲーション');
    if (!sidebar) throw new Error('Sidebar is unavailable.');
    let raw = localStorage.getItem(key);
    let state = readState(raw);
    let stored = state;
    // 幅を持たない保存状態で、初期表示の幅や開閉状態を変えない。
    if (state?.format >= 2) {
        root.dispatchEvent(new CustomEvent('seamless-sidebar-restore', {
            detail: { width: state.sidebarWidth, collapsed: state.sidebarCollapsed }
        }));
    }
    let disposed = false, restoring = state !== null, failed = false;
    const write = (next, source) => {
        const previous = state;
        state = next;
        const current = localStorage.getItem(key);
        // 保存領域を消した後、残っている画面のスクロールや幅変更で文書を復活させない。
        if (current === null && source === 'layout') return;
        // 消去後の DB 開閉などは空の保存状態に対する差分だけを反映する。
        const latest = current === raw ? stored : current === null ? emptyState : readState(current);
        const value = latest && previous !== latest ? mergeChanges(previous ?? emptyState, next, latest) : next;
        const text = JSON.stringify(value);
        if (text.length > maximumLength) throw new Error('Sidebar state exceeds its limit.');
        localStorage.setItem(key, text);
        raw = text;
        stored = value;
    };
    const scroll = () => {
        if (disposed || restoring || !state || failed || root.dataset.sidebarCollapsed === 'true') return;
        const scrollTop = sidebar.scrollTop;
        if (state.scrollTop === scrollTop) return;
        try { write({ ...state, scrollTop }, 'layout'); }
        catch { failed = true; bridge.invokeMethodAsync('表示状態保存失敗Async').catch(() => {}); }
    };
    const currentLayout = () => {
        const width = Number(root.dataset.sidebarWidth), collapsed = root.dataset.sidebarCollapsed === 'true';
        if (!Number.isFinite(width) || width < 200 || width > 600) {
            return { sidebarWidth: state?.sidebarWidth ?? defaultLayout.sidebarWidth, sidebarCollapsed: state?.sidebarCollapsed ?? defaultLayout.sidebarCollapsed };
        }
        return { sidebarWidth: width, sidebarCollapsed: collapsed };
    };
    const restoreScroll = () => {
        if (!restoring || disposed || !state || root.dataset.sidebarCollapsed === 'true') return;
        sidebar.scrollTop = state.scrollTop; restoring = false;
    };
    const layoutChanged = () => {
        if (disposed || failed || !state) return;
        try { write({ ...state, format: Math.max(2, state.format), ...currentLayout() }, 'layout'); restoreScroll(); }
        catch { failed = true; bridge.invokeMethodAsync('表示状態保存失敗Async').catch(() => {}); }
    };
    sidebar.addEventListener('scroll', scroll, { passive: true });
    root.addEventListener('seamless-sidebar-change', layoutChanged);
    return {
        read() { return state; },
        save(value, databaseOrder = null, documentState = null) {
            if (disposed || failed) return;
            let position = sidebar.scrollTop;
            if ((restoring || root.dataset.sidebarCollapsed === 'true') && state) position = state.scrollTop;
            validate(value);
            let order = databaseOrder;
            if (order === null && state?.format >= 3) order = state.databaseOrder;
            let documents = documentState;
            if (documents === null && state?.format >= 4) documents = state;
            const next = { ...value, scrollTop: position, ...currentLayout() };
            if (order !== null) next.databaseOrder = order;
            if (documents !== null) {
                if (!Array.isArray(documents.documents)) throw new Error('Invalid saved document list.');
                next.databaseOrder ??= [];
                next.documents = documents.documents;
                next.selectedDocument = documents.selectedDocument;
            }
            next.format = formatOf(next);
            const checked = validate(next);
            try { write(checked, 'workspace'); } catch (error) { failed = true; throw error; }
        },
        restoreScroll,
        dispose() { disposed = true; sidebar.removeEventListener('scroll', scroll); root.removeEventListener('seamless-sidebar-change', layoutChanged); }
    };
}

'use strict';
const crypto = require('node:crypto');
const { ManagementBridgeClient } = require('./managementBridge');

// TableRowChangeKind の数値は .NET 管理 API の JSON 契約。
function rowChangeKind(kind) {
    switch (kind) {
        case 'Insert': return 0;
        case 'Replace': return 1;
        case 'Delete': return 2;
        default: throw new Error('不明な行操作です。');
    }
}

function escapeHtml(text) {
    return String(text ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

function parseCellValue(text) {
    const trimmed = String(text ?? '').trim();
    if (trimmed === '' || trimmed.toLowerCase() === 'null') {
        return null;
    }
    try {
        return JSON.parse(trimmed);
    } catch {
        return String(text);
    }
}

function formatCellValue(val) {
    if (val === null || val === undefined) {
        return 'null';
    }
    return typeof val === 'string' ? val : JSON.stringify(val);
}

/** TSV テキストを行オブジェクト配列へ変換する（貼付・一括追加用）。 */
function parseTsvRows(text, columnNames) {
    if (!text || !Array.isArray(columnNames) || columnNames.length === 0) {
        return [];
    }
    const lines = String(text).replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n').filter(line => line.length > 0);
    return lines.map(line => {
        const cells = line.split('\t');
        const row = {};
        for (let i = 0; i < columnNames.length; i++) {
            row[columnNames[i]] = i < cells.length ? parseCellValue(cells[i]) : null;
        }
        return row;
    });
}

/** 現在ページ内の行をフィルター・ソートし、元のインデックスを保持した配列を返す。 */
function filterAndSortRows(rows, columnNames, filterText, sortColumn, sortDir) {
    const needle = String(filterText ?? '').trim().toLowerCase();
    const entries = rows.map((row, rowIndex) => ({ row, rowIndex }));
    const filtered = needle.length === 0 ? entries : entries.filter(({ row }) => {
        const values = row && row.values && typeof row.values === 'object' ? row.values : {};
        return columnNames.some(name => formatCellValue(values[name]).toLowerCase().includes(needle));
    });
    if (!sortColumn) {
        return filtered;
    }
    const factor = sortDir === 'desc' ? -1 : 1;
    return filtered.slice().sort((a, b) => {
        const av = a.row && a.row.values ? a.row.values[sortColumn] : undefined;
        const bv = b.row && b.row.values ? b.row.values[sortColumn] : undefined;
        if (av === bv) {
            return a.rowIndex - b.rowIndex;
        }
        if (av === null || av === undefined) {
            return -1 * factor;
        }
        if (bv === null || bv === undefined) {
            return 1 * factor;
        }
        if (typeof av === 'number' && typeof bv === 'number') {
            return (av < bv ? -1 : 1) * factor;
        }
        return formatCellValue(av).localeCompare(formatCellValue(bv)) * factor;
    });
}

/**
 * VS Code 内部 Webview パネル用の結果グリッド HTML を生成する（D10）。
 * 外部ブラウザーは使わず、ページ分割・直接編集・追加・削除・NULL・コピー／TSV 貼付・ソート・フィルター・競合検出付き確定保存を提供する。
 */
function renderGridHtml(database, table, nonce) {
    const title = escapeHtml(`${database} / ${table}`);
    const safeNonce = escapeHtml(nonce);
    return `<!DOCTYPE html>
<html lang="ja">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'nonce-${safeNonce}';">
<title>${title}</title>
<style>
  body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); background: var(--vscode-editor-background); margin: 0; padding: 8px; }
  .toolbar { display: flex; gap: 6px; align-items: center; margin-bottom: 8px; flex-wrap: wrap; }
  button { background: var(--vscode-button-background); color: var(--vscode-button-foreground); border: none; padding: 4px 10px; cursor: pointer; }
  button:disabled { opacity: 0.5; cursor: default; }
  input.filter { background: var(--vscode-input-background); color: var(--vscode-input-foreground); border: 1px solid var(--vscode-input-border); padding: 3px 6px; min-width: 160px; }
  .status { font-size: 12px; opacity: 0.85; margin-left: 4px; }
  .error { color: var(--vscode-errorForeground); margin-bottom: 6px; font-size: 12px; white-space: pre-wrap; }
  table { border-collapse: collapse; width: 100%; font-size: 12px; }
  th, td { border: 1px solid var(--vscode-panel-border); padding: 4px 6px; text-align: left; vertical-align: top; }
  th { background: var(--vscode-editorGroupHeader-tabsBackground); position: sticky; top: 0; cursor: pointer; user-select: none; }
  tr.deleted td { opacity: 0.5; text-decoration: line-through; }
  tr.inserted td { background: var(--vscode-diffEditor-insertedLineBackground); }
  td input { width: 100%; box-sizing: border-box; background: var(--vscode-input-background); color: var(--vscode-input-foreground); border: 1px solid transparent; padding: 2px 4px; }
  td input.dirty { border-color: var(--vscode-inputValidation-warningBorder); }
  .paste-box { margin-bottom: 8px; display: none; }
  .paste-box textarea { width: 100%; height: 80px; background: var(--vscode-input-background); color: var(--vscode-input-foreground); border: 1px solid var(--vscode-input-border); }
</style>
</head>
<body>
<div class="toolbar">
  <strong>${title}</strong>
  <button id="refreshBtn">更新</button>
  <button id="addBtn">行追加</button>
  <button id="copyBtn">TSVコピー</button>
  <button id="pasteToggleBtn">TSV貼付</button>
  <button id="saveBtn" disabled>変更を確定</button>
  <button id="nextBtn" disabled>次ページ</button>
  <input id="filterInput" class="filter" type="text" placeholder="現在ページを絞り込み…">
  <span class="status" id="status">読込中…</span>
</div>
<div class="paste-box" id="pasteBox">
  <textarea id="pasteText" placeholder="タブ区切り (TSV) の行を貼り付けてください"></textarea>
  <div><button id="pasteApplyBtn">追加行として取り込み</button> <button id="pasteCancelBtn">閉じる</button></div>
</div>
<div class="error" id="error"></div>
<table id="grid"><thead id="head"></thead><tbody id="body"></tbody></table>
<script nonce="${safeNonce}">
const vscode = acquireVsCodeApi();
let state = { version: null, columns: [], rows: [], hasMore: false, nextCursor: null, changes: [], inserts: [], filter: '', sortCol: null, sortDir: 'asc' };
function setError(msg) { document.getElementById('error').textContent = msg || ''; }
function setStatus(msg) { document.getElementById('status').textContent = msg || ''; }
function parseCell(text) {
  const trimmed = String(text ?? '').trim();
  if (trimmed === '' || trimmed.toLowerCase() === 'null') { return null; }
  try { return JSON.parse(trimmed); } catch { return String(text); }
}
function formatCell(val) {
  if (val === null || val === undefined) { return 'null'; }
  return typeof val === 'string' ? val : JSON.stringify(val);
}
function colNames() { return state.columns.map(c => c.name || c); }
function visibleEntries() {
  const cols = colNames();
  const needle = state.filter.trim().toLowerCase();
  const entries = state.rows.map((row, rowIndex) => ({ row, rowIndex }));
  const filtered = !needle ? entries : entries.filter(({ row }) => {
    const values = row && row.values && typeof row.values === 'object' ? row.values : {};
    return cols.some(name => formatCell(values[name]).toLowerCase().includes(needle));
  });
  if (!state.sortCol) { return filtered; }
  const factor = state.sortDir === 'desc' ? -1 : 1;
  return filtered.slice().sort((a, b) => {
    const av = a.row && a.row.values ? a.row.values[state.sortCol] : undefined;
    const bv = b.row && b.row.values ? b.row.values[state.sortCol] : undefined;
    if (av === bv) { return a.rowIndex - b.rowIndex; }
    if (av === null || av === undefined) { return -1 * factor; }
    if (bv === null || bv === undefined) { return 1 * factor; }
    if (typeof av === 'number' && typeof bv === 'number') { return (av < bv ? -1 : 1) * factor; }
    return formatCell(av).localeCompare(formatCell(bv)) * factor;
  });
}
function updateSaveButton() {
  document.getElementById('saveBtn').disabled = (state.changes.length === 0 && state.inserts.length === 0);
}
function render() {
  const head = document.getElementById('head');
  const body = document.getElementById('body');
  head.innerHTML = '';
  body.innerHTML = '';
  const hr = document.createElement('tr');
  const cols = colNames();
  for (const name of cols) {
    const th = document.createElement('th');
    th.textContent = name + (state.sortCol === name ? (state.sortDir === 'asc' ? ' ▲' : ' ▼') : '');
    th.addEventListener('click', () => {
      if (state.sortCol === name) { state.sortDir = state.sortDir === 'asc' ? 'desc' : 'asc'; }
      else { state.sortCol = name; state.sortDir = 'asc'; }
      render();
    });
    hr.appendChild(th);
  }
  const opTh = document.createElement('th');
  opTh.textContent = '操作';
  hr.appendChild(opTh);
  head.appendChild(hr);
  const shown = visibleEntries();
  for (const { row, rowIndex } of shown) {
    const tr = document.createElement('tr');
    const delIdx = state.changes.findIndex(c => c.kind === 'Delete' && c.rowIndex === rowIndex);
    if (delIdx >= 0) { tr.classList.add('deleted'); }
    const values = row.values && typeof row.values === 'object' ? row.values : {};
    for (const name of cols) {
      const td = document.createElement('td');
      const input = document.createElement('input');
      input.value = formatCell(values[name]);
      input.disabled = delIdx >= 0;
      input.addEventListener('change', () => {
        input.classList.add('dirty');
        const nextValues = { ...row.values, [name]: parseCell(input.value) };
        row.values = nextValues;
        state.changes = state.changes.filter(c => !(c.kind === 'Replace' && c.rowIndex === rowIndex));
        state.changes.push({ rowIndex, kind: 'Replace', key: row.key, expectedStamp: row.stamp, values: nextValues });
        updateSaveButton();
      });
      td.appendChild(input);
      tr.appendChild(td);
    }
    const opTd = document.createElement('td');
    const delBtn = document.createElement('button');
    delBtn.textContent = delIdx >= 0 ? '戻す' : '削除';
    delBtn.addEventListener('click', () => {
      const pending = state.changes.find(c => c.rowIndex === rowIndex);
      state.changes = state.changes.filter(c => c.rowIndex !== rowIndex);
      if (pending?.kind === 'Delete') {
        if (pending.previous) { state.changes.push(pending.previous); }
      } else {
        state.changes.push({ rowIndex, kind: 'Delete', key: row.key, expectedStamp: row.stamp, previous: pending });
      }
      updateSaveButton();
      render();
    });
    opTd.appendChild(delBtn);
    tr.appendChild(opTd);
    body.appendChild(tr);
  }
  for (let j = 0; j < state.inserts.length; j++) {
    const ins = state.inserts[j];
    const tr = document.createElement('tr');
    tr.classList.add('inserted');
    for (const name of cols) {
      const td = document.createElement('td');
      const input = document.createElement('input');
      input.value = formatCell(ins[name]);
      input.addEventListener('change', () => { ins[name] = parseCell(input.value); });
      td.appendChild(input);
      tr.appendChild(td);
    }
    const opTd = document.createElement('td');
    const rmBtn = document.createElement('button');
    rmBtn.textContent = '取消';
    rmBtn.addEventListener('click', () => { state.inserts.splice(j, 1); updateSaveButton(); render(); });
    opTd.appendChild(rmBtn);
    tr.appendChild(opTd);
    body.appendChild(tr);
  }
  document.getElementById('nextBtn').disabled = !state.hasMore;
  setStatus('版 ' + (state.version ?? '-') + ' / ' + shown.length + '/' + state.rows.length + ' 行' + (state.hasMore ? '（続きあり）' : ''));
  updateSaveButton();
}
document.getElementById('refreshBtn').addEventListener('click', () => { setError(''); vscode.postMessage({ type: 'load', cursor: null }); });
document.getElementById('nextBtn').addEventListener('click', () => { if (state.nextCursor) { setError(''); vscode.postMessage({ type: 'load', cursor: state.nextCursor, expectedVersion: state.version }); } });
document.getElementById('filterInput').addEventListener('input', e => { state.filter = e.target.value; render(); });
document.getElementById('addBtn').addEventListener('click', () => {
  const row = {};
  for (const name of colNames()) { row[name] = null; }
  state.inserts.push(row);
  render();
});
document.getElementById('copyBtn').addEventListener('click', () => {
  const cols = colNames();
  const lines = [cols.join('\t')];
  for (const { row } of visibleEntries()) {
    const values = row && row.values ? row.values : {};
    lines.push(cols.map(name => formatCell(values[name])).join('\t'));
  }
  vscode.postMessage({ type: 'copy', text: lines.join('\\n') });
});
document.getElementById('pasteToggleBtn').addEventListener('click', () => {
  const box = document.getElementById('pasteBox');
  box.style.display = box.style.display === 'block' ? 'none' : 'block';
});
document.getElementById('pasteCancelBtn').addEventListener('click', () => { document.getElementById('pasteBox').style.display = 'none'; });
document.getElementById('pasteApplyBtn').addEventListener('click', () => {
  const text = document.getElementById('pasteText').value;
  const cols = colNames();
  const lines = text.replace(/\\r\\n/g, '\\n').replace(/\\r/g, '\\n').split('\\n').filter(l => l.length > 0);
  for (const line of lines) {
    const cells = line.split('\\t');
    const row = {};
    for (let i = 0; i < cols.length; i++) { row[cols[i]] = i < cells.length ? parseCell(cells[i]) : null; }
    state.inserts.push(row);
  }
  document.getElementById('pasteText').value = '';
  document.getElementById('pasteBox').style.display = 'none';
  render();
});
document.getElementById('saveBtn').addEventListener('click', () => {
  setError('');
  const changes = state.changes.map(c => ({ kind: c.kind, key: c.key, expectedStamp: c.expectedStamp, values: c.values }))
    .concat(state.inserts.map(values => ({ kind: 'Insert', values })));
  for (const column of state.columns) {
    if (column.isNullable === false && changes.some(c => c.values && c.values[column.name] === null)) {
      setError('列「' + column.name + '」には NULL を保存できません。値を入力してください。');
      return;
    }
  }
  vscode.postMessage({ type: 'commit', expectedVersion: state.version, changes });
});
window.addEventListener('message', event => {
  const msg = event.data;
  if (msg.type === 'rows') {
    const data = msg.data || {};
    state.version = data.version;
    state.columns = Array.isArray(data.columns) ? data.columns : [];
    state.rows = Array.isArray(data.rows) ? data.rows : [];
    state.hasMore = !!data.hasMore;
    state.nextCursor = data.nextCursor || null;
    state.changes = [];
    state.inserts = [];
    render();
  } else if (msg.type === 'error') {
    setError(msg.message);
  } else if (msg.type === 'committed') {
    setError('');
    setStatus('確定しました (' + (msg.data?.changedRows ?? 0) + ' 行)');
    vscode.postMessage({ type: 'load', cursor: null });
  }
});
vscode.postMessage({ type: 'load', cursor: null });
</script>
</body>
</html>`;
}

async function handleGridMessage(client, target, message, postMessage, uuidFn = crypto.randomUUID, copyFn = null) {
    if (!message || !message.type) {
        return;
    }
    try {
        if (message.type === 'copy') {
            if (copyFn) {
                await copyFn(String(message.text ?? ''));
            }
            return;
        }
        if (message.type === 'load') {
            const request = {
                database: target.database,
                table: target.table,
                limit: target.limit || 100
            };
            if (message.cursor) {
                request.cursor = message.cursor;
                request.expectedVersion = message.expectedVersion;
            }
            const data = await client.request('readRows', request);
            await postMessage({ type: 'rows', data });
            return;
        }
        if (message.type === 'commit') {
            const changes = (Array.isArray(message.changes) ? message.changes : []).map(c => ({
                table: target.table,
                kind: rowChangeKind(c.kind),
                key: c.key,
                expectedStamp: c.expectedStamp,
                values: c.values
            }));
            const batch = {
                database: target.database,
                expectedVersion: message.expectedVersion,
                operationId: uuidFn(),
                changes
            };
            const data = await client.request('commitRows', batch);
            await postMessage({ type: 'committed', data });
        }
    } catch (error) {
        await postMessage({ type: 'error', message: error && error.message ? error.message : String(error) });
    }
}

function openDataGridPanel(vscode, serverDll, target) {
    const panel = vscode.window.createWebviewPanel(
        'seamlessDataGrid',
        `${target.database} / ${target.table}`,
        vscode.ViewColumn.Active,
        { enableScripts: true, retainContextWhenHidden: true }
    );
    const client = new ManagementBridgeClient(serverDll, target.solutionRoot);
    const nonce = crypto.randomBytes(16).toString('base64');
    panel.webview.html = renderGridHtml(target.database, target.table, nonce);
    const copyFn = vscode.env && vscode.env.clipboard
        ? text => vscode.env.clipboard.writeText(text)
        : null;
    const listener = panel.webview.onDidReceiveMessage(message =>
        handleGridMessage(client, target, message, data => panel.webview.postMessage(data), crypto.randomUUID, copyFn)
    );
    panel.onDidDispose(() => {
        listener.dispose();
        client.dispose();
    });
    return panel;
}

module.exports = { renderGridHtml, handleGridMessage, openDataGridPanel, parseTsvRows, filterAndSortRows };

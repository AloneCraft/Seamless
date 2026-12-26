import '../guide-kit.js';
// 左右は同じ利用操作の比較。ファイル読み取りはキャッシュにない場合を示す。
const nodes = {
  external: {app:'アプリ', driver:'DB ドライバー', sql:'SQL 解析・実行', store:'共有バッファ', wal:'WAL ファイル（pg_wal）', file:'データファイル（テーブル）'},
  typed: {app:'アプリ', gap:'', api:'生成された型付き API', store:'Tsavorite ストア', wal:'WAL ファイル', file:'ストアファイル'}
};
const routes = {
  read: [
    ['主キーを指定', ['app','driver','SELECT Id, Stock と主キー 1'], ['app','api','scope.Products[1]']],
    ['検索を開始', ['driver','sql','Parse で SQL、Bind で引数、Execute で実行を要求'], ['api','store','符号化した主キー 1 を渡す']],
    ['保存先を参照', ['sql','store','実行計画から主キーで検索'], ['store','store','キーに対応する履歴の候補を探す']],
    ['ファイルへ読み取りを要求', ['store','file','必要なページの位置を指定して読み取りを要求'], ['store','file','対象ログレコードの位置を指定して読み取りを要求']],
    ['ファイルからストアへ戻す', ['file','store','共有バッファにないページをテーブルファイルから読む'], ['file','store','必要ならログのレコードを読み込む']],
    ['候補から行を取り出す', ['store','sql','検索で得た行から Stock 列を選ぶ'], ['store','store','Reader がキーと履歴値を別配列に複製'], 'capture'],
    ['返す範囲を選ぶ', ['sql','sql','結果列 Stock = 3 を通信形式に変換'], ['store','store','AsSpan(21) でヘッダーの後ろを参照'], 'view'],
    ['読み取り結果を渡す', ['sql','driver','DataRow の Stock 列をドライバーが読み取る'], ['store','api','行本体を ToArray() で複製。可視版を選んで Product に復号'], 'copy'],
    ['アプリで値を使う', ['driver','app','結果列の値：在庫 3'], ['api','app','Product の Stock：在庫 3']]
  ],
  write: [
    ['更新を指定', ['app','driver','UPDATE と主キー 1、在庫 5'], ['app','api','tx.Products[1] に Product を代入']],
    ['変更を準備', ['driver','sql','Parse / Bind / Execute。準備済みの文は再利用できる'], ['api','api','型付き取引に在庫 5 の変更を保留']],
    ['確定を開始', ['sql','store','対象行を特定して更新'], ['api','api','CommitAsync で保留中の変更を確定へ進める']],
    ['ログを同期', ['store','wal','同期コミットの例。必要な WAL を pg_wal に書いて同期'], ['api','wal','取引フレームを書き込み、同期を待つ']],
    ['ストアの入口に渡す', ['wal','store','ログ同期の完了'], ['api','entry','符号化した行本体を ReadOnlySpan で渡す'], 'view'],
    ['履歴レコードを設置', ['store','sql','更新の成否が決まる'], ['entry','record','CopyTo で行本体を別配列に複製し、Tsavorite に版2を設置。版1（在庫3）を保持'], 'copy'],
    ['完了を返す', ['sql','driver','更新結果を返信'], ['store','api','新版を公開し、取引の完了を通知']],
    ['アプリに戻る', ['driver','app','更新結果（成功）'], ['api','app','CommitAsync が正常完了。別取引で読める在庫は 5']],
    ['応答後のファイルを比べる', ['store','file','変更済みバッファを書き出す一例。チェックポイントなどで実行'], ['record','file','チェックポイントに履歴版2（在庫5）を書き出す。ストアにも同じ版を保持']]
  ]
};
// 検証用 hlog.0 の版1（84バイト目）と版2（148バイト目）から取り出した行本体。
const rowBytes = {
  3:'03 01 00 00 00 FB FF FF FF 04 00 00 00 50 30 30 31 03 00 00 00',
  5:'03 01 00 00 00 FB FF FF FF 04 00 00 00 50 30 30 31 05 00 00 00'
};
const rowExcerpt = stock => '01 00 00 00 … 50 30 30 31 … 0'+stock+' 00 00 00';
const select = 'SELECT Id, Stock FROM Products WHERE Id=$1 ｜ $1=1';
const update = 'UPDATE Products SET Stock=$2 WHERE Id=$1 ｜ $1=1, $2=5';
const result = '結果列 {Id: 1, Stock: 3}';
const product = stock => 'Product {Id: 1, Code: P001, Stock: '+stock+'}';
const keyBytes = 'キー 1 ｜ 01 00 00 00';

// 各組は矢印を通る表現と、到着先で得られる表現。
const forms = {
  read: [
    [[select], ['scope.Products[1] ｜ Id=1']],
    [['Bind ｜ $1=1', select], ['Id=1', keyBytes]],
    [['検索計画 ｜ Id=1'], [keyBytes, '履歴候補 ｜ Id=1']],
    [['読み取り要求 ｜ Id=1 の行を含むページの位置'], ['読み取り要求 ｜ Id=1 の候補を含むログの位置']],
    [['データページ ｜ Id=1 の行を含む'], ['ログレコード ｜ Id=1、版1の候補']],
    [['行 {Id: 1, Stock: 3}', result], ['Id=1、版1 ｜ '+rowExcerpt(3), '別配列に複製 ｜ '+rowExcerpt(3)]],
    [[result, 'DataRow ｜ Id=1、Stock=3'], ['版1ヘッダー + 行 ｜ '+rowExcerpt(3), '同じ配列の行だけを参照 ｜ '+rowExcerpt(3)]],
    [['DataRow ｜ Id=1、Stock=3', result], ['別配列の行 ｜ '+rowExcerpt(3), product(3)]],
    [[result], [product(3)]]
  ],
  write: [
    [[update], [product(5)]],
    [['Bind ｜ $1=1, $2=5', update], [product(5), '保留中 ｜ Id=1、在庫5']],
    [['更新計画 ｜ Id=1、Stock=5', '変更後の行 {Id: 1, Stock: 5}'], ['保留中 ｜ Id=1、在庫5', '確定要求 ｜ Id=1 の更新を含む']],
    [['WAL への変更記録 ｜ Id=1、在庫5の更新'], ['WAL 取引フレーム ｜ Products、キー1、更新後の値を含む']],
    [['同期完了 ｜ Id=1 の更新', 'ストアへ同期完了を通知'], ['行バッファ ｜ '+rowExcerpt(5), 'Span が同じ範囲を指す ｜ '+rowExcerpt(5)]],
    [['Id=1 の更新結果 ｜ 成功'], ['行のバイト列 ｜ '+rowExcerpt(5), '版2 · 在庫5 ｜ 05 00 00 00']],
    [['CommandComplete ｜ UPDATE 1', 'ドライバーが更新件数 1 を取得'], ['版2を公開 ｜ Id=1、在庫5']],
    [['更新件数 1'], ['CommitAsync 完了 ｜ 次の読み取りでは在庫5']],
    [['テーブルファイル ｜ 8136: 01 00 00 00 · 8148: 05 00 00 00'], ['ストアファイル ｜ 170: 01 00 00 00 · 186: 05 00 00 00']]
  ]
};
// メッセージは種別の1バイト目から、ファイルは先頭から数えた実測位置。
const measuredFields = {
  read: {
    1: [['Bind・主キー',17,'00 00 00 01']],
    4: [['テーブル・主キー',8176,'01 00 00 00'],['テーブル・在庫3',8188,'03 00 00 00']],
    7: [['DataRow・主キー',11,'00 00 00 01'],['DataRow・在庫3',19,'00 00 00 03']]
  },
  write: {
    1: [['Bind・主キー',17,'00 00 00 01'],['Bind・在庫5',25,'00 00 00 05']],
    6: [['CommandComplete・更新件数1',12,'31']],
    8: [['テーブル・主キー',8136,'01 00 00 00'],['テーブル・在庫5',8148,'05 00 00 00'],
        ['再読取 DataRow・主キー',11,'00 00 00 01'],['再読取 DataRow・在庫5',19,'00 00 00 05']]
  }
};
const seamlessFileFields = {
  read: [['hlog.0・主キー',106,'01 00 00 00'],['hlog.0・在庫3',122,'03 00 00 00']],
  write: [['hlog.0・主キー',170,'01 00 00 00'],['hlog.0・在庫5',186,'05 00 00 00']]
};
const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)');

function el(tag, cls, value) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (value) node.textContent = value;
  return node;
}
function buffer(label, stock, header, marked, created) {
  const row = el('div', 'byte-row');
  row.append(el('strong', '', label));
  if (header) row.append(el('span', 'byte-head', 'ヘッダー'));
  const bytes = el('span', 'byte-cells' + (marked ? ' byte-view' : '') + (created ? ' byte-arrival' : ''));
  bytes.textContent = rowBytes[stock];
  row.append(bytes);
  if (marked) row.append(el('small','','↑ Span が指す範囲'));
  return row;
}
for (const figure of document.querySelectorAll('.db-flow[data-operation]')) {
  const read = figure.dataset.operation === 'read';
  const steps = routes[figure.dataset.operation];
  const details = el('details');
  details.append(el('summary','','経路を一覧で読む'), figure.querySelector('.flow-lanes'));
  const dock = el('div','dock');
  dock.setAttribute('role','group');
  dock.setAttribute('aria-label','操作');
  const nav = el('div','flow-controls');
  const back = el('button','btn btn-outline-secondary','戻る');
  const next = el('button','btn btn-outline-secondary','次へ');
  const status = el('strong');
  status.setAttribute('aria-live','polite');
  nav.append(back,status,next);
  const fileJump = el('button','btn btn-outline-secondary flow-file-jump',
    read ? 'ファイルへの読み取り要求を見る' : 'ファイルへの書き出しを見る');
  nav.append(back,next,status,fileJump);
  dock.append(nav);
  const board = el('div','flow-board');
  figure.append(board,details,dock);
  const lanes = Object.entries(nodes).map(([system, labels]) => {
    const external = system === 'external';
    const lane = el('section','flow-journey');
    lane.append(el('h3','',external?'PostgreSQL 17':'Seamless'));
    lane.append(el('small','route-context',external?'クライアント ⇄ DB サーバー':'同一プロセス · ドライバー／SQL 解析を省略'));
    const map = el('ol','route-map');
    const stations = {};
    for (const [id,label] of Object.entries(labels)) {
      if (read && id === 'wal') continue;
      const station = el('li','route-station');
      if (external && id === 'sql') station.append(el('small','route-boundary','ここから DB サーバー'));
      if (id === 'gap') {
        station.classList.add('route-gap');
        station.setAttribute('aria-hidden','true');
      } else {
        station.append(el('b','',label));
      }
      stations[id] = station;
      if (!external && id === 'api') {
        const row = el('li','route-api-row');
        const runtime = el('div','route-station route-runtime-api');
        runtime.append(...station.childNodes);
        stations[id] = runtime;
        const compile = el('div','route-build');
        compile.append(el('b','','コンパイル時の生成'),
          el('small','','型と呼び出し先を生成'));
        row.append(runtime,compile);
        map.append(row);
      } else {
        map.append(station);
      }
    }
    if (!external && !read) {
      const record = el('div','route-record');
      record.append(el('b','','履歴レコード'));
      stations.store.classList.add('route-store-with-record');
      const entry = el('div','route-entry');
      entry.append(el('b','','ストアの入口'));
      stations.store.append(entry,record);
      stations.entry = entry;
      stations.record = record;
    }
    const track = el('li','packet-track');
    track.setAttribute('aria-hidden','true');
    const arrow = el('div','packet-arrow');
    const packet = el('span','route-packet');
    track.append(arrow,packet);
    const fileRoute = el('div','pending-file-route');
    if (!read) {
      map.classList.add('route-map-with-file');
      track.prepend(fileRoute);
      stations.file.append(el('small','file-route-label',
        external ? '変更済みページを書き出す' : 'チェックポイントで書き出す'));
    }
    map.append(track);
    const payload = el('p','route-payload');
    const memory = el('div');
    payload.dataset.role = 'payload';
    memory.dataset.role = 'memory';
    lane.append(map,payload,memory);
    board.append(lane);
    return {external,stations,labels,map,arrow,packet,fileRoute,payload,memory};
  });
  let index = 0;
  function render() {
    const [title,sql,typed,kind] = steps[index];
    status.textContent = (index+1)+' / '+steps.length+'　'+title;
    back.disabled = !index;
    next.disabled = index === steps.length-1;
    fileJump.disabled = steps[index][2][1] === 'file';
    next.textContent = !read && index === steps.length-2 ? '次へ：ファイルへ' : '次へ';
    for (const {external,stations,labels,map,arrow,packet,fileRoute,payload,memory} of lanes) {
      const [from,to,data] = external ? sql : typed;
      const retained = !external && !read && index >= 6;
      const returningNotice = retained && (index === 6 || index === 7);
      arrow.classList.toggle('packet-notice', returningNotice);
      packet.classList.toggle('route-packet-notice', returningNotice);
      for (const [id,station] of Object.entries(stations)) {
        station.classList.toggle('route-source', id === from && from !== to);
        station.classList.toggle('route-current', id === to);
        station.classList.toggle('route-current-parent',
          id === 'store' && (to === 'entry' || to === 'record'));
        station.querySelector(':scope > .route-mark')?.remove();
        station.querySelector(':scope > .route-docked')?.remove();
        station.querySelector(':scope > .route-written-version')?.remove();
        if (id === 'record') {
          station.classList.toggle('route-retained', retained);
          station.querySelector('b').textContent = index >= 5
            ? '履歴版2：在庫5（版1：在庫3を保持）'
            : '履歴版1：在庫3';
        }
        if (id === 'record' && retained) {
          station.append(el('span','route-mark','ストアに保持'));
        }
        if (id === to) {
          const mark = {entry:'参照が到着',record:'履歴版2を設置'}[to]
            ?? (from === to ? '処理中' : '到着');
          station.append(el('span','route-mark',mark));
        }
        else if (id === from) station.append(el('span','route-mark','出発'));
      }
      const [sent,received = sent] = forms[figure.dataset.operation][index][external ? 0 : 1];
      const mapTop = map.getBoundingClientRect().top;
      if (!read) {
        const middle = station => {
          const box = station.getBoundingClientRect();
          return box.top - mapTop + box.height / 2;
        };
        const storePosition = middle(stations.store);
        fileRoute.style.top = storePosition+'px';
        fileRoute.style.height = (middle(stations.file)-storePosition)+'px';
        fileRoute.hidden = to === 'file';
      }
      const connectionPoint = id => {
        const bounds = stations[id].getBoundingClientRect();
        if (id === 'entry') return bounds.top - mapTop + bounds.height / 2;
        return bounds.bottom - mapTop - (id === 'record' ? 14 : 31);
      };
      const start = connectionPoint(from);
      const end = connectionPoint(to);
      packet.getAnimations().forEach(animation => animation.cancel());
      const entersStore = to === 'entry';
      arrow.classList.toggle('packet-to-entry',entersStore);
      packet.hidden = false;
      const settle = () => {
        if (retained && to === 'file') {
          stations.file.querySelector(':scope > .route-mark').textContent = '書き出し済み';
          stations.file.append(el('div','route-written-version','履歴版2：在庫5'));
          packet.hidden = true;
        }
        packet.textContent = received;
        if (entersStore) {
          packet.hidden = true;
          stations.entry.append(el('span','route-docked','Span：行バッファを参照'));
        }
      };
      packet.style.top = end+'px';
      arrow.hidden = from === to;
      arrow.classList.toggle('packet-return',start > end);
      arrow.style.top = Math.min(start,end)+'px';
      arrow.style.height = Math.abs(end-start)+'px';
      if (!reduceMotion.matches) {
        packet.textContent = sent;
        const travel = packet.animate([
          {transform:'translateY('+ (start-end) +'px)',opacity:.65},
          {transform:'translateY(0)',opacity:1}
        ],{duration:from===to ? 400 : 700,easing:'ease-in-out'});
        travel.onfinish = settle;
      } else {
        settle();
      }
      const endpoint = id => ({entry:'ストアの入口',record:'Tsavorite の履歴レコード'})[id] ?? labels[id];
      const destination = endpoint(to);
      const path = from===to ? destination+' 内' : endpoint(from)+' → '+destination;
      payload.replaceChildren(el('strong','',returningNotice ? '応答：'+path : path),el('span','',data));
      if (retained) {
        payload.append(el('span','retained-summary',to === 'file'
          ? 'データ：ストアに履歴版2を保持し、チェックポイントをファイルに書き出す'
          : 'データ：履歴版2（在庫5）は Tsavorite ストアに残る'));
      }
      if (sent !== received) {
        payload.append(el('span','route-conversion',sent+' → '+received));
      }
      memory.replaceChildren();
      const operation = figure.dataset.operation;
      const fields = external ? measuredFields[operation][index]
        : (index === (read ? 4 : 8) ? seamlessFileFields[operation] : undefined);
      if (fields) {
        const evidence = el('dl','packet-evidence');
        memory.append(el('strong','','実測したバイト'));
        for (const [field,offset,hex] of fields) {
          evidence.append(el('dt','',field+'（位置 '+offset+'）'),el('dd','',''+hex));
        }
        memory.append(evidence);
      }
      if (!external && kind) {
        memory.append(el('small','','検証時の行本体（16進、21バイト）。札の … は省略箇所です。'));
        if (kind==='capture') memory.append(buffer('ストアの値',3,true,false,false));
        memory.append(buffer(read?'読み取り用の値':'符号化した行',read ? 3 : 5,read,kind==='view'||(read&&kind==='copy'),kind==='capture'));
        if (kind==='copy') memory.append(buffer(read?'別配列の行本体':'別配列の履歴値',read ? 3 : 5,!read,false,true));
      }

    }
  }
  back.onclick = () => { index--; render(); };
  function goTo(step) {
    index = step;
    render();
    if (lanes.every(({stations}) => stations.file.classList.contains('route-current'))) {
      lanes[0].stations.file.scrollIntoView({block:'center', inline:'nearest', behavior:'instant'});
    }
  }
  next.onclick = () => goTo(index+1);
  fileJump.onclick = () => goTo(steps.findIndex(([, , typed]) => typed[1] === 'file'));
  render();
  let layoutWidth = board.clientWidth;
  new ResizeObserver(() => {
    if (board.clientWidth === layoutWidth) return;
    layoutWidth = board.clientWidth;
    render();
  }).observe(board);
}

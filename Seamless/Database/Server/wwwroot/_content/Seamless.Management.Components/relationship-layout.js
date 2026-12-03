// 外部キーの向きで層を作り、隣接する表の平均位置に向けて並べ替える。
export function 配置を計算(表一覧, 接続, 縦横比) {
    const 表 = new Map(表一覧.map(項目 => [項目.id, { ...項目, neighbors: new Set(), targets: new Set() }]));
    for (const { from, to } of 接続) {
        if (from === to || !表.has(from) || !表.has(to)) continue;
        表.get(from).targets.add(to);
        表.get(from).neighbors.add(to);
        表.get(to).neighbors.add(from);
    }
    const 層 = new Map();
    const 深さ = (id, 経路) => {
        const 項目 = 表.get(id);
        if (項目.rank !== undefined) return 項目.rank;
        経路.add(id);
        let 値 = 0;
        for (const 先 of 項目.targets) {
            if (!経路.has(先)) 値 = Math.max(値, 深さ(先, 経路) + 1);
        }
        経路.delete(id);
        項目.rank = 値;
        return 値;
    };
    const 比較 = (a, b) => a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
    for (const 項目 of [...表.values()].sort(比較)) {
        const rank = 深さ(項目.id, new Set());
        if (!層.has(rank)) 層.set(rank, []);
        層.get(rank).push(項目);
    }
    const 一覧 = [...層.keys()].sort((a, b) => a - b).map(rank => 層.get(rank));
    const 位置 = new Map();
    const 位置を記録 = グループ => グループ.forEach((項目, i) => 位置.set(項目.id, (i + .5) / グループ.length));
    一覧.forEach(位置を記録);
    for (let 回 = 0; 回 < 4; 回++) {
        const 順序 = 回 % 2 === 0 ? 一覧 : [...一覧].reverse();
        for (const グループ of 順序) {
            const 平均 = 項目 => {
                const 値 = [...項目.neighbors].filter(id => 表.get(id).rank !== 項目.rank).map(id => 位置.get(id));
                return 値.length ? 値.reduce((合計, 位置) => 合計 + 位置, 0) / 値.length : 位置.get(項目.id);
            };
            グループ.sort((a, b) => 平均(a) - 平均(b) || 比較(a, b));
            位置を記録(グループ);
        }
    }
    const 列 = [];
    const 幅 = Math.max(1, ...表一覧.map(項目 => 項目.width));
    const 高さ = 表一覧.reduce((合計, 項目) => 合計 + 項目.height, 0);
    const 行数 = Math.max(2, Math.ceil(表.size * Math.sqrt(幅 / Math.max(高さ * 縦横比, 1))));
    // 長い鎖では隣接する層を同じ列へまとめ、横一列に伸びるのを防ぐ。
    const 層数 = Math.max(1, Math.ceil(一覧.length / Math.max(1, Math.ceil(表.size / 行数))));
    for (let 層番号 = 0; 層番号 < 一覧.length; 層番号 += 層数) {
        const グループ = 一覧.slice(層番号, 層番号 + 層数).flat();
        for (let i = 0; i < グループ.length; i += 行数) 列.push(グループ.slice(i, i + 行数));
    }
    const 行高 = [];
    for (const グループ of 列) {
        グループ.forEach((項目, i) => { 行高[i] = Math.max(行高[i] ?? 0, 項目.height); });
    }
    const 横溝 = [22], 縦溝 = [36], 行開始 = [];
    let x = 72, y = 44;
    行高.forEach((高さ, i) => {
        行開始[i] = y;
        横溝.push(y + 高さ + 22);
        y += 高さ + 44;
    });
    列.forEach((グループ, column) => {
        const 列幅 = Math.max(...グループ.map(項目 => 項目.width));
        グループ.forEach((項目, row) => Object.assign(項目, { x, y: 行開始[row], column, row }));
        縦溝.push(x + 列幅 + 48);
        x += 列幅 + 96;
    });
    return { tables: 表, vertical: 縦溝, horizontal: 横溝, width: 列.length ? x - 20 : 0, height: 列.length ? y - 8 : 0 };
}

// 列の間を縦に、行の間を横に通す。接続先の列に入るまでカードを横切らない。
export function 配線を計算(配置, from, to, fromOffset, toOffset, lane) {
    const 元 = 配置.tables.get(from), 先 = 配置.tables.get(to);
    if (!元 || !先) return [];
    if (元.manual || 先.manual) {
        const ずれ = 12 + lane % 9 * 3;
        const y1 = 元.y + fromOffset, y2 = 先.y + toOffset + (from === to && fromOffset === toOffset ? 9 : 0);
        if (元.x + 元.width < 先.x || 先.x + 先.width < 元.x) {
            const 右向き = 元.x < 先.x;
            const x1 = 元.x + (右向き ? 元.width : 0), x2 = 先.x + (右向き ? 0 : 先.width);
            const 中 = (x1 + x2) / 2;
            return [[x1,y1],[中,y1],[中,y2],[x2,y2]];
        }
        const x1 = 元.x + 元.width, x2 = 先.x + 先.width, 中 = Math.max(x1,x2) + ずれ;
        return [[x1,y1],[中,y1],[中,y2],[x2,y2]];
    }
    const 元右 = 元.column <= 先.column, 先右 = 先.column <= 元.column;
    const 元溝 = 元.column + Number(元右), 先溝 = 先.column + Number(先右);
    const ずれ = (lane % 9 - 4) * 4;
    const x1 = 元.x + (元右 ? 元.width : 0), x2 = 先.x + (先右 ? 先.width : 0);
    const y1 = 元.y + fromOffset;
    const y2 = 先.y + toOffset + (from === to && fromOffset === toOffset ? 9 : 0);
    const 中1 = 配置.vertical[元溝] + ずれ, 中2 = 配置.vertical[先溝] + ずれ;
    if (元溝 === 先溝) return [[x1,y1],[中1,y1],[中1,y2],[x2,y2]];
    const 水平 = 配置.horizontal.slice(1).reduce((最適, 候補) => {
        const 距離 = y => Math.abs(y - y1) + Math.abs(y - y2) + .15 * Math.abs(y - (y1 + y2) / 2);
        return 距離(候補) < 距離(最適) ? 候補 : 最適;
    }, 配置.horizontal[0]) + ずれ;
    return [[x1,y1],[中1,y1],[中1,水平],[中2,水平],[中2,y2],[x2,y2]];
}

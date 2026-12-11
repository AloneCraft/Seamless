const 接触距離 = 24;
const 最小余白 = 12.1; // CSS の座標の丸めを含めても 12px を確保する。
const 軸 = ['x', 'y'];
const 距離 = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);

function 収める(点, 枠) {
    return { x: Math.max(枠.left, Math.min(枠.right, 点.x)), y: Math.max(枠.top, Math.min(枠.bottom, 点.y)) };
}

function 障害物(ポインター, 幅, 高さ, 余白) {
    return { left: ポインター.x - 幅 - 余白, right: ポインター.x + 余白,
        top: ポインター.y - 高さ - 余白, bottom: ポインター.y + 余白 };
}

function 内側(点, 枠) {
    return 点.x > 枠.left && 点.x < 枠.right && 点.y > 枠.top && 点.y < 枠.bottom;
}

// 左上座標の移動線が禁止領域の内部を横切るかを、進行率の区間で判定する。
function 横切る(a, b, 枠) {
    let 入口 = 0, 出口 = 1;
    for (const [方向, 最小, 最大] of [['x', 枠.left, 枠.right], ['y', 枠.top, 枠.bottom]]) {
        const 変化 = b[方向] - a[方向];
        if (!変化) {
            if (a[方向] <= 最小 || a[方向] >= 最大) return false;
            continue;
        }
        const 始 = (最小 - a[方向]) / 変化, 終 = (最大 - a[方向]) / 変化;
        入口 = Math.max(入口, Math.min(始, 終));
        出口 = Math.min(出口, Math.max(始, 終));
    }
    return 入口 < 出口;
}

function 経路(始, 終, 枠, 禁止) {
    if (!横切る(始, 終, 禁止)) return { 次: 終, 長さ: 距離(始, 終) };
    const 角 = [禁止.left, 禁止.right].flatMap(x => [禁止.top, 禁止.bottom].map(y => ({ x, y })))
        .filter(点 => 点.x >= 枠.left && 点.x <= 枠.right && 点.y >= 枠.top && 点.y <= 枠.bottom);
    let 最短;
    for (const a of 角) {
        if (横切る(始, a, 禁止)) continue;
        for (const b of [終, ...角]) {
            if (横切る(a, b, 禁止) || 横切る(b, 終, 禁止)) continue;
            const 長さ = 距離(始, a) + 距離(a, b) + 距離(b, 終);
            if (!最短 || 長さ < 最短.長さ) 最短 = { 次: 距離(始, a) > 0 ? a : b, 長さ };
        }
    }
    return 最短;
}

export function 通知の回避位置(位置, 接触, ポインター, 枠, 幅, 高さ, 動きを減らす) {
    const 現在 = 収める(位置 ?? { x: 枠.right, y: 枠.top }, 枠);
    if (!ポインター) return { 次: 現在 };
    const 禁止 = 障害物(ポインター, 幅, 高さ, 最小余白);
    const 安全 = !内側(現在, 禁止);
    if (!内側(現在, 障害物(ポインター, 幅, 高さ, 接触距離 + 4))) return { 次: 現在 };

    function 候補(余白) {
        const 接近 = 障害物(ポインター, 幅, 高さ, 余白);
        const 帯 = [
            { ...枠, right: Math.min(枠.right, 接近.left) },
            { ...枠, left: Math.max(枠.left, 接近.right) },
            { ...枠, bottom: Math.min(枠.bottom, 接近.top) },
            { ...枠, top: Math.max(枠.top, 接近.bottom) },
        ];
        return 帯.flatMap((範囲, 辺) => {
            if (範囲.left > 範囲.right || 範囲.top > 範囲.bottom) return [];
            const 平行 = 軸[辺 < 2 ? 1 : 0];
            const 差 = 接触?.辺 === 辺 ? 接触.差 : 現在[平行] - ポインター[平行];
            const 目的 = 収める({ ...現在, [平行]: ポインター[平行] + 差 }, 範囲);
            const 道 = 安全 && !動きを減らす ? 経路(現在, 目的, 枠, 禁止) : { 次: 目的, 長さ: 距離(現在, 目的) };
            return 道 ? [{ ...道, 接触: { 辺, 差 } }] : [];
        });
    }

    let 選択肢 = 候補(接触距離);
    if (!選択肢.length) 選択肢 = 候補(最小余白);
    const 選択 = 選択肢.find(案 => 案.接触.辺 === 接触?.辺) ?? 選択肢.sort((a, b) => a.長さ - b.長さ)[0];
    return 選択 ? { 次: 選択.次, 接触: 選択.接触, 急避難: !安全, 経由: 選択.長さ > 距離(現在, 選択.次) + 0.2 }
        : { 次: 安全 ? 現在 : null };
}

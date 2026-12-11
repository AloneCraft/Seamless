export function 診断位置(吹き出し, 長さ) {
    const 開始 = Number(吹き出し.dataset.diagnosticStart);
    const 終了 = Number(吹き出し.dataset.diagnosticEnd);
    if (!Number.isInteger(開始) || 開始 < 0 || 開始 > 長さ || !Number.isInteger(終了)) return null;
    return [開始, Math.max(開始, Math.min(終了, 長さ))];
}

export function 診断を結ぶ(根, 表示範囲, 文字の範囲) {
    const 接続 = 根.querySelector('.コード診断接続');
    if (!接続) return;
    const 原点 = 接続.getBoundingClientRect();
    const 図形 = [];
    const 追加 = (種類, 属性) => {
        const 要素 = 接続.ownerDocument.createElementNS('http://www.w3.org/2000/svg', 種類);
        for (const [名前, 値] of Object.entries(属性)) 要素.setAttribute(名前, 値);
        図形.push(要素);
    };
    for (const 吹き出し of 根.querySelectorAll('[data-diagnostic-start]')) {
        let 接続済み = false;
        for (const 文字 of 文字の範囲(吹き出し)) {
            const 左 = Math.max(文字.left, 表示範囲.left) - 原点.left;
            const 右 = Math.min(Math.max(文字.right, 文字.left + 5), 表示範囲.right) - 原点.left;
            if (右 <= 左 || 文字.bottom <= 表示範囲.top || 文字.top >= 表示範囲.bottom) continue;
            const 下線 = Math.min(文字.bottom + 2, 表示範囲.bottom) - 原点.top;
            if (!接続済み) {
                const 吹 = 吹き出し.getBoundingClientRect();
                const 下にある = 吹.top >= 文字.bottom;
                const x = Math.max(吹.left + 9, Math.min(文字.left, 吹.right - 9)) - 原点.left;
                const y = (下にある ? 吹.top : 吹.bottom) - 原点.top;
                const 端 = (左 + 右) / 2;
                const 端縦 = 下にある ? 下線 : Math.max(文字.top - 2, 表示範囲.top) - 原点.top;
                const 中間 = (y + 端縦) / 2;
                追加('path', { d: `M${x} ${y} C${x} ${中間} ${端} ${中間} ${端} ${端縦}` });
                接続済み = true;
            }
            if (文字.bottom < 表示範囲.bottom) 追加('line', { x1: 左, x2: 右, y1: 下線, y2: 下線 });
        }
    }
    接続.replaceChildren(...図形);
}

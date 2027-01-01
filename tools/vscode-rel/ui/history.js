// 表の値の操作とクエリ欄の入力をまとめる、画面の中の1本の取り消し履歴。VS や VS Code の履歴には入れない。
export class 画面の履歴 {
    #前 = [];
    #後 = [];
    /** 項目は { 持ち主, 戻す(), 進む(), 可能?(), 見せる?(), 後で?() }。 */
    記録(項目) {
        this.#後.length = 0;
        this.#前.push(項目);
    }
    最後() { return this.#前.at(-1); }
    /** 直前の操作にまとめるときも、やり直しは残さない。 */
    打ち直し() { this.#後.length = 0; }
    反映(やり直し) {
        const 元 = やり直し ? this.#後 : this.#前;
        const 先 = やり直し ? this.#前 : this.#後;
        const 項目 = 元.at(-1);
        if (!項目 || 項目.可能?.() === false) return false;
        元.pop();
        // 別のタブの操作は、そのタブを出してから戻す。
        項目.見せる?.();
        if (やり直し) 項目.進む();
        else 項目.戻す();
        先.push(項目);
        項目.後で?.();
        return true;
    }
    /** 閉じたタブや、読み直した表の操作は戻せない。 */
    捨てる(持ち主) {
        for (const 並び of [this.#前, this.#後]) {
            for (let i = 並び.length - 1; i >= 0; i--) {
                if (並び[i].持ち主 === 持ち主) 並び.splice(i, 1);
            }
        }
    }
}
/** キー操作が取り消しなら false、やり直しなら true。どちらでもなければ null。 */
export function 取り消しキー({ key, ctrlKey, metaKey, altKey, shiftKey }) {
    if (!(ctrlKey || metaKey) || altKey || !/^[zy]$/i.test(key)) return null;
    return shiftKey || key.toLowerCase() === 'y';
}
/**
 * クエリ欄の入力を履歴に積む。続けて打った文字、続けて消した文字、日本語の変換1回分は、1回で戻す。
 * 書く(文, 位置) は欄の文を置き換え、見せる() は欄のあるタブを出す。
 */
export function 文の履歴(全体, 持ち主, { 書く, 見せる }) {
    let 変換 = null;
    const 字の種類 = 字 => /\s/.test(字) ? '空白' : /[\p{L}\p{N}_]/u.test(字) ? '語' : '記号';
    return {
        変換(中) { 変換 = 中 ? {} : null; },
        /** changes は [{ rangeOffset, rangeLength, text }]。 */
        記録(前, 後, changes) {
            const [{ rangeOffset: 位置, rangeLength: 消した長さ, text }] = changes;
            const 一つ = changes.length === 1;
            const 打った = 一つ && 消した長さ === 0 && text.length === 1 && !/\s/.test(text);
            const 消した = 一つ && 消した長さ === 1 && text === '';
            const 新しい = {
                持ち主, 前, 後, 変換,
                戻る位置: 位置 + 消した長さ, 進む位置: 位置 + text.length,
                続き: 打った ? { 種: '打つ', 位置: 位置 + 1, 字: 字の種類(text) } : 消した ? { 種: '消す', 位置 } : null,
                見せる,
                戻す() { 書く(this.前, this.戻る位置); },
                進む() { 書く(this.後, this.進む位置); }
            };
            const 最後 = 全体.最後();
            const 同じ欄 = 最後?.持ち主 === 持ち主;
            const 変換の続き = 同じ欄 && 変換 && 最後.変換 === 変換;
            const 打ち続き = 同じ欄 && !変換 && 打った && 最後.続き?.種 === '打つ' && 最後.続き.位置 === 位置 && 最後.続き.字 === 新しい.続き.字;
            const 消し続き = 同じ欄 && !変換 && 消した && 最後.続き?.種 === '消す' && 最後.続き.位置 === 位置 + 1;
            if (変換の続き || 打ち続き || 消し続き) {
                Object.assign(最後, { 後, 進む位置: 新しい.進む位置, 続き: 新しい.続き });
                全体.打ち直し();
            } else {
                全体.記録(新しい);
            }
        }
    };
}

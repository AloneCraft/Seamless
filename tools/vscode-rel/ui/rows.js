// 表の値の読み書き。画面を使わないので、単体で試験できる。
const 文字の型 = /^(string|char|SqlString|.*(VarChar|NVarChar|FixedString|Char|Text)\b.*)$/i;
/** NULL を許す印と名前空間を外した型の名前。 */
export const 型名 = 列 => String(列?.type ?? '').replace(/^global::/, '').replace(/^System\.Nullable`1\[\[?([^,\]]+(?:\[\])?).*$/, '$1').replace(/\?$/, '').replace(/^System\./, '');
const 整数の型 = /^(S?Byte|U?Int(16|32|64|128)|s?byte|u?(short|int|long))$/;
const 小数の型 = /^(Single|Double|Decimal|Half|float|double|decimal)$/;
const 日付の型 = /^(DateOnly|DateTime|DateTimeOffset)$/;
export const 日付か = 列 => 日付の型.test(型名(列));
const 真偽の型 = /^(Boolean|bool|.*\.Bit)$/;
const 桁の決まった型 = /\.(Small)?Money$|\.FixedDecimal`1/;
export const 数の列か = 列 => 整数の型.test(型名(列)) || 小数の型.test(型名(列));
export const 同じ値か = (左, 右) => JSON.stringify(左 ?? null) === JSON.stringify(右 ?? null);
export const 文字列か = 列 => 文字の型.test(型名(列)) || /String$/.test(型名(列));
export const 数値か = 値 => typeof 値 === 'number';

export function 表示値(値) {
    if (値 === null || 値 === undefined) {
        return '';
    }
    return typeof 値 === 'string' ? 値 : JSON.stringify(値);
}
/**
 * 入力した文字を、画面での比較と表示に使う値にする。型への変換と検査は、DB に生成したコードが保存のときに行う。
 * 数・真偽・日付・入れ子の列だけを読み替え、ほかは打った文字のまま渡す。
 */
export function 入力値(文, 列) {
    if (文字列か(列)) {
        return 文;
    }
    const 値 = String(文).trim();
    if (値 === '') {
        return null;
    }
    if (日付か(列)) {
        // 2026/1/2 や、日付と時刻の間の空白も受け付ける。
        const 分けた = /^(\d{4})[-/](\d{1,2})[-/](\d{1,2})(?:[T ]+(.+))?$/.exec(値);
        return 分けた ? `${分けた[1]}-${分けた[2].padStart(2, '0')}-${分けた[3].padStart(2, '0')}` + (分けた[4] ? 'T' + 分けた[4] : '') : 値;
    }
    if (真偽の型.test(型名(列)) && /^(true|false|1|0)$/i.test(値)) {
        return 値 === '1' || 値.toLowerCase() === 'true';
    }
    // 桁数の多い整数や小数は、数値にすると値が変わるので文字のまま渡す。
    if (数の列か(列) || 桁の決まった型.test(型名(列))) {
        return /\d$/.test(値) && String(Number(値)) === 値 ? Number(値) : 値;
    }
    if (/^[[{]/.test(値)) {
        try {
            return JSON.parse(値);
        } catch {
            return 値;
        }
    }
    return 値;
}
/** 列の型に合わない値なら、理由を返す。範囲や桁数は、保存するときにサーバーが調べる。 */
export function 値の問題(値, 列) {
    if (値 === null || 値 === undefined) {
        return 列.isNullable === false ? 'NULL を保存できません。値を入力してください。' : null;
    }
    const 名 = 型名(列);
    const 文 = String(値);
    if (整数の型.test(名)) {
        return /^-?\d+$/.test(文) ? null : '整数を入力してください。';
    }
    if (小数の型.test(名)) {
        return /^-?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i.test(文) ? null : '数値を入力してください。';
    }
    if (真偽の型.test(名)) {
        return typeof 値 === 'boolean' ? null : 'true か false を入力してください。';
    }
    if (日付か(列)) {
        const 分けた = /^(\d{4})-(\d\d)-(\d\d)(T\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+-]\d\d:\d\d)?)?$/.exec(文);
        const 日 = 分けた && new Date(Date.UTC(+分けた[1], +分けた[2] - 1, +分けた[3]));
        const ある日か = 日 && 日.getUTCMonth() === 分けた[2] - 1 && 日.getUTCDate() === +分けた[3];
        return !ある日か || (名 === 'DateOnly' && 分けた[4]) ? (名 === 'DateOnly' ? '日付を 2026-01-31 の形で入力してください。' : '日時を 2026-01-31T12:30:00 の形で入力してください。') : null;
    }
    return null;
}
/** タブ区切りの文を欄に分ける。引用符の中のタブと改行は、値の一部として読む。 */
function TSVを分ける(文) {
    const 行々 = [];
    let 行 = [];
    let 位置 = 0;
    while (位置 < 文.length) {
        let 値 = '';
        const 引用か = 文[位置] === '"';
        if (引用か) {
            位置++;
            while (位置 < 文.length && (文[位置] !== '"' || 文[位置 + 1] === '"')) {
                位置 += 文[位置] === '"' ? 1 : 0;
                値 += 文[位置++];
            }
            位置++;
        }
        const 続き = /[^\t\r\n]*/y;
        続き.lastIndex = 位置;
        値 += 続き.exec(文)[0];
        位置 = 続き.lastIndex;
        行.push({ 値, 引用か });
        if (文[位置] === '\t') {
            位置++;
            if (位置 < 文.length && !/[\r\n]/.test(文[位置])) {
                continue;
            }
            行.push({ 値: '', 引用か: false });
        }
        行々.push(行);
        行 = [];
        位置 += 文.startsWith('\r\n', 位置) ? 2 : 1;
    }
    return 行々.filter(欄々 => 欄々.length > 1 || 欄々[0].値 !== '' || 欄々[0].引用か);
}
/** 1行目が見出しなら読み飛ばす。引用符のない NULL だけを NULL として読む。 */
export function TSVから行(文, 列々) {
    const 行々 = TSVを分ける(String(文 ?? ''));
    const 見出しか = 行々.length > 0 && 行々[0].length === 列々.length && 行々[0].every(({ 値 }, 番号) => 値 === (列々[番号].displayName ?? 列々[番号].name));
    return 行々.slice(見出しか ? 1 : 0).map(欄 => Object.fromEntries(列々.map((列, 位置) =>
        [列.name, 位置 >= 欄.length || (欄[位置].値 === 'NULL' && !欄[位置].引用か) ? null : 入力値(欄[位置].値, 列)])));
}
const TSVの欄 = 値 => {
    if (値 === null || 値 === undefined) {
        return 'NULL';
    }
    const 文 = 表示値(値);
    return 文 === '' || 文 === 'NULL' || /[\t\r\n]|^"/.test(文) ? '"' + 文.replaceAll('"', '""') + '"' : 文;
};
export const 行からTSV = (行々, 列々, 見出し = true) => [...見出し ? [列々.map(列 => 列.displayName ?? 列.name)] : [], ...行々.map(行 => 列々.map(列 => TSVの欄(行[列.name])))].map(欄 => 欄.join('\t')).join('\r\n');

export function 比べる(左, 右) {
    if (左 === 右) {
        return 0;
    }
    if (左 === null || 左 === undefined) {
        return -1;
    }
    if (右 === null || 右 === undefined) {
        return 1;
    }
    if (typeof 左 === 'number' && typeof 右 === 'number') {
        return 左 - 右;
    }
    return 表示値(左).localeCompare(表示値(右), 'ja', { numeric: true });
}
/** 読み込んだ行だけを絞り込んで並べる。元の位置は残す。 */
export function 絞り込み(行々, 列々, 言葉, 並び) {
    const 探す = 言葉.trim().toLowerCase();
    const 結果 = 行々.map((行, 位置) => ({ 行, 位置 })).filter(({ 行 }) => !探す || 列々.some(列 => 表示値(行[列.name]).toLowerCase().includes(探す)));
    if (並び) {
        結果.sort((左, 右) => 比べる(左.行[並び.列], 右.行[並び.列]) * (並び.降順 ? -1 : 1) || 左.位置 - 右.位置);
    }
    return 結果;
}
export const 一度に保存できる行数 = 1000;
/** 画面での変更をためて、確定用の要求にする。 */
export class 行の変更 {
    constructor(行々, 列々) {
        this.元 = [];
        this.列々 = 列々;
        this.値 = [];
        this.変えた = new Set();
        this.消す = new Set();
        this.足す = [];
        this.競合 = [];
        this.続ける(行々);
    }
    /** 続きの行を下に足す。直した内容は残る。 */
    続ける(行々) {
        this.元.push(...行々);
        this.値.push(...行々.map(行 => ({ ...行.values })));
    }
    get 件数() {
        return new Set([...this.変えた, ...this.消す]).size + this.足す.length + this.競合.filter(({ 種類 }) => 種類 !== '値').length;
    }
    違うか(位置, 列) {
        return !同じ値か(this.値[位置][列], this.元[位置].values[列]);
    }
    直す(位置, 列, 値) {
        this.値[位置][列] = 値;
        if (this.列々.some(({ name }) => this.違うか(位置, name))) {
            this.変えた.add(位置);
        } else {
            this.変えた.delete(位置);
        }
    }
    消すか切り替える(位置) {
        if (!this.消す.delete(位置)) {
            this.消す.add(位置);
        }
    }
    問題() {
        if (this.競合.length > 0) {
            return 'DB と食い違う変更があります。どちらを使うか選んでから保存してください。';
        }
        if (this.件数 > 一度に保存できる行数) {
            return `一度に保存できるのは ${一度に保存できる行数} 行までです。今は ${this.件数} 行の変更があります。`;
        }
        for (const [行, 直した列] of [...[...this.変えた].filter(位置 => !this.消す.has(位置)).map(位置 => [this.値[位置], 列 => this.違うか(位置, 列)]), ...this.足す.map(行 => [行, () => true])]) {
            const 列 = this.列々.find(列 => 直した列(列.name) && 値の問題(行[列.name], 列));
            if (列) {
                const 値 = 行[列.name];
                return `列「${列.displayName ?? 列.name}」${値 === null || 値 === undefined ? '' : `の「${表示値(値)}」`}: ${値の問題(値, 列)}`;
            }
        }
        return undefined;
    }
    /** kind の数値は .NET の TableRowChangeKind(Insert・Replace・Delete)。定義の版は、SQL で作った表だけにある。 */
    要求(table, 定義の版) {
        const 共通 = { table, ...定義の版 === undefined || 定義の版 === null ? {} : { runtimeSchemaRevision: 定義の版 } };
        return [
            ...[...this.消す].map(位置 => ({ ...共通, kind: 2, key: this.元[位置].key, expectedStamp: this.元[位置].stamp })),
            ...[...this.変えた].filter(位置 => !this.消す.has(位置)).map(位置 => ({ ...共通, kind: 1, key: this.元[位置].key, expectedStamp: this.元[位置].stamp, values: this.値[位置] })),
            ...this.足す.map(values => ({ ...共通, kind: 0, values }))
        ];
    }
    /** 直したか消す行のうち、読み直した行々に無い物の主キー。1行ずつ読んで確かめる。 */
    足りないキー(行々) {
        const ある = new Set(行々.map(行 => JSON.stringify(行.key)));
        return [...new Set([...this.変えた, ...this.消す, ...this.競合.filter(({ 種類 }) => 種類 === '消す行が変わった').map(({ 位置 }) => 位置)])].map(位置 => this.元[位置].key).filter(キー => !ある.has(JSON.stringify(キー)));
    }
    /**
     * 読み直した行々へ、保存していない入力を移す。読んだ後に DB も変わった所は 競合 に入れる。
     * 行々は、足りないキー() の行も読んだ後の物を渡す。そこに無い行は、DB で消えている。
     */
    引き継ぐ(行々, 列々) {
        const 新しい = new 行の変更(行々, 列々);
        const 場所 = new Map(行々.map((行, 位置) => [JSON.stringify(行.key), 位置]));
        const 残す = new Set(列々.map(({ name }) => name));
        for (const 元の位置 of new Set([...this.変えた, ...this.消す])) {
            const 元 = this.元[元の位置];
            const 直した列 = this.列々.map(({ name }) => name).filter(列 => this.違うか(元の位置, 列));
            const 無い列 = 直した列.find(列 => !残す.has(列));
            if (無い列) {
                throw new Error(`直した列「${無い列}」が、新しい定義にありません。入力を残して読み直せません。`);
            }
            const 位置 = 場所.get(JSON.stringify(元.key));
            if (位置 === undefined) {
                if (!this.消す.has(元の位置)) {
                    新しい.競合.push({ 種類: '行が消えた', キー: 元.key, 値: Object.fromEntries(列々.map(({ name }) => [name, this.値[元の位置][name] ?? null])) });
                }
                continue;
            }
            for (const 列 of 直した列) {
                const 自分 = this.値[元の位置][列];
                const DB = 行々[位置].values[列];
                if (同じ値か(自分, DB)) {
                    continue;
                }
                新しい.直す(位置, 列, 自分);
                // まだ選んでいない食い違いは、最初に読んだ値と比べ続ける。
                const 前の = this.競合.find(項目 => 項目.種類 === '値' && 項目.位置 === 元の位置 && 項目.列 === 列);
                const 基準 = 前の ? 前の.元 : 元.values[列];
                if (!同じ値か(基準, DB)) {
                    新しい.競合.push({ 種類: '値', キー: 元.key, 位置, 列, 元: 基準, DB });
                }
            }
            if (this.消す.has(元の位置)) {
                if (行々[位置].stamp === 元.stamp) {
                    新しい.消す.add(位置);
                } else {
                    新しい.競合.push({ 種類: '消す行が変わった', キー: 元.key, 位置 });
                }
            }
        }
        for (const 項目 of this.競合.filter(({ 種類 }) => 種類 !== '値')) {
            const 位置 = 場所.get(JSON.stringify(項目.キー));
            if (項目.種類 === '行が消えた' || 位置 !== undefined) {
                新しい.競合.push({ ...項目, 位置 });
            }
        }
        // すでに保存されていた追加行は、二重に足さない。
        const ある行 = new Set(行々.map(行 => JSON.stringify(列々.map(({ name }) => 行.values[name] ?? null))));
        新しい.足す = this.足す.filter(行 => !ある行.has(JSON.stringify(列々.map(({ name }) => 行[name] ?? null))))
            .map(行 => Object.fromEntries(列々.map(({ name }) => [name, 行[name] ?? null])));
        return 新しい;
    }
    解決(競合, 自分を使う) {
        this.競合.splice(this.競合.indexOf(競合), 1);
        if (競合.種類 === '値') {
            if (!自分を使う) {
                this.直す(競合.位置, 競合.列, 競合.DB);
            }
        } else if (自分を使う) {
            if (競合.種類 === '行が消えた') {
                this.足す.push(競合.値);
            } else {
                this.消す.add(競合.位置);
            }
        }
    }
}
export class 行の履歴 {
    #前 = [];
    #後 = [];
    constructor(変更) {
        this.変更 = 変更;
    }
    #記録(戻す, 進む, 単位) {
        this.#後.length = 0;
        const 前回 = this.#前.at(-1);
        if (単位 && 前回?.単位 === 単位) {
            if (!前回.追加) 前回.進む = 進む;
        } else {
            this.#前.push({ 戻す, 進む, 単位 });
        }
        進む();
    }
    反映(やり直し) {
        const 元 = やり直し ? this.#後 : this.#前;
        const 先 = やり直し ? this.#前 : this.#後;
        const 操作 = 元.pop();
        if (!操作) return false;
        if (やり直し) 操作.進む();
        else 操作.戻す();
        先.push(操作);
        return true;
    }
    セル(行, 列, 値, 位置, 単位) {
        const 元 = 行[列];
        const 書く = 値 => {
            if (位置 === undefined) 行[列] = 値;
            else this.変更.直す(位置, 列, 値);
        };
        this.#記録(() => 書く(元), () => 書く(値), 単位);
    }
    追加(行々) {
        const 変更 = this.変更;
        const 位置 = 変更.足す.length;
        if (行々.length) this.#記録(() => 変更.足す.splice(位置, 行々.length), () => 変更.足す.push(...行々));
    }
    新規(行, 列, 値, 単位) {
        const 変更 = this.変更;
        this.#記録(() => 変更.足す.pop(), () => 変更.足す.push(行));
        行[列] = 値;
        this.#前.at(-1).単位 = 単位;
        this.#前.at(-1).追加 = true;
    }
    削除(対象) {
        const 変更 = this.変更;
        const 位置 = [];
        変更.値.forEach((行, i) => { if (対象.has(行)) 位置.push(i); });
        const 前 = 変更.足す.slice();
        const 後 = 前.filter(行 => !対象.has(行));
        const 切替 = 行々 => {
            位置.forEach(i => 変更.消すか切り替える(i));
            変更.足す = 行々.slice();
        };
        if (位置.length || 前.length !== 後.length) this.#記録(() => 切替(前), () => 切替(後));
    }
}

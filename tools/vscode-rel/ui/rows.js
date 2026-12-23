// 表の値の読み書き。画面を使わないので、単体で試験できる。
const 文字の型 = /^(string|char|SqlString|.*(VarChar|NVarChar|FixedString|Char|Text)\b.*)$/i;
const 型名 = 列 => String(列?.type ?? '').replace(/^global::/, '').replace(/\?$/, '').replace(/^System\./, '');
export const 文字列か = 列 => 文字の型.test(型名(列)) || /String$/.test(型名(列));
export const 数値か = 値 => typeof 値 === 'number';

export function 表示値(値) {
    if (値 === null || 値 === undefined) {
        return '';
    }
    return typeof 値 === 'string' ? 値 : JSON.stringify(値);
}
/** 入力した文字を、列の型に合わせた値にする。文字の列では「123」も「true」も文字のまま扱う。 */
export function 入力値(文, 列) {
    if (文字列か(列)) {
        return 文;
    }
    const 値 = String(文).trim();
    if (値 === '') {
        return null;
    }
    if (/^(true|false)$/i.test(値)) {
        return 値.toLowerCase() === 'true';
    }
    // 桁数の多い整数や小数は、数値にすると値が変わるので文字のまま渡す。
    if (/^-?\d+(\.\d+)?$/.test(値)) {
        return String(Number(値)) === 値 ? Number(値) : 値;
    }
    try {
        return JSON.parse(値);
    } catch {
        return 値;
    }
}
export function TSVから行(文, 列々) {
    return String(文 ?? '').replace(/\r\n?/g, '\n').split('\n').filter(行 => 行.length > 0).map(行 => {
        const 欄 = 行.split('\t');
        return Object.fromEntries(列々.map((列, 位置) => [列.name, 位置 >= 欄.length || 欄[位置] === 'NULL' ? null : 入力値(欄[位置], 列)]));
    });
}
export const 行からTSV = (行々, 列々) => [列々.map(列 => 列.displayName ?? 列.name), ...行々.map(行 => 列々.map(列 =>
    行[列.name] === null || 行[列.name] === undefined ? 'NULL' : 表示値(行[列.name]).replace(/[\t\r\n]+/g, ' ')))].map(欄 => 欄.join('\t')).join('\n');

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
/** 画面での変更をためて、確定用の要求にする。 */
export class 行の変更 {
    constructor(行々, 列々) {
        this.元 = 行々;
        this.列々 = 列々;
        this.値 = 行々.map(行 => ({ ...行.values }));
        this.変えた = new Set();
        this.消す = new Set();
        this.足す = [];
    }
    get 件数() {
        return new Set([...this.変えた, ...this.消す]).size + this.足す.length;
    }
    直す(位置, 列, 値) {
        this.値[位置][列] = 値;
        const 元の値 = this.元[位置].values;
        if (this.列々.some(({ name }) => JSON.stringify(this.値[位置][name]) !== JSON.stringify(元の値[name]))) {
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
        const 対象 = [...[...this.変えた].filter(位置 => !this.消す.has(位置)).map(位置 => this.値[位置]), ...this.足す];
        const 列 = this.列々.find(({ name, isNullable }) => isNullable === false && 対象.some(行 => 行[name] === null || 行[name] === undefined));
        return 列 && `列「${列.name}」には NULL を保存できません。値を入力してください。`;
    }
    /** kind の数値は .NET の TableRowChangeKind(Insert・Replace・Delete)。 */
    要求(table) {
        return [
            ...[...this.消す].map(位置 => ({ table, kind: 2, key: this.元[位置].key, expectedStamp: this.元[位置].stamp })),
            ...[...this.変えた].filter(位置 => !this.消す.has(位置)).map(位置 => ({ table, kind: 1, key: this.元[位置].key, expectedStamp: this.元[位置].stamp, values: this.値[位置] })),
            ...this.足す.map(values => ({ table, kind: 0, values }))
        ];
    }
}

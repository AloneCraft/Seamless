// 入力と比較表示の字句分類。識別子の役割は宣言と周辺の構文から判定する。
// 設計: Document/refactoring-designs/20261126-エディターの全文送信と1キーごとの往復をなくす.md

const 予約語 = new Set(('abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event ' +
    'explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out ' +
    'override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try ' +
    'typeof uint ulong unchecked unsafe ushort using virtual void volatile while __arglist __makeref __reftype __refvalue').split(' '));
// クエリ式(from ... in ...)があるときだけ、キーワードとして読む。group や on は変数名にもよく使うため。
const クエリ語 = new Set('from where select group by into orderby join let on equals ascending descending'.split(' '));
// メンバー名(前に . が付く)ではないときだけ、後ろの形が合えばキーワードとして読む。
const 文脈 = {
    async: /\s*[\p{L}_(@]/uy, await: /\s*[\p{L}_(@]/uy, partial: /\s+[\p{L}_@]/uy, record: /\s+[\p{L}_@]/uy, required: /\s+[\p{L}_@]/uy,
    init: /\s*(?:;|\{|=>)/y, get: /\s*(?:;|\{|=>)/y, set: /\s*(?:;|\{|=>)/y, yield: /\s+(?:return|break)\b/y,
    global: /::/y, extension: /\s*[<(]/y, when: /\s*\(/y, with: /\s*\{/y,
};

const 識別子 = /@?[\p{L}\p{Nl}_][\p{L}\p{Nl}\p{Mn}\p{Mc}\p{Nd}\p{Pc}\p{Cf}]*/uy;
const 数値 = /0[xX][0-9a-fA-F_]+(?:[uU][lL]?|[lL][uU]?)?|0[bB][01_]+(?:[uU][lL]?|[lL][uU]?)?|(?:\d[\d_]*(?:\.\d[\d_]*)?|\.\d[\d_]*)(?:[eE][+-]?\d[\d_]*)?(?:[uU][lL]?|[lL][uU]?|[fFdDmM])?/y;
const 文字 = /'(?:\\[^\n]?[^'\n]*|[^'\\\n]|[\uD800-\uDBFF][\uDC00-\uDFFF])'/y;
const クエリ式 = /\bfrom\s+@?[\p{L}_][\p{L}\p{N}_]*\s+in\b/u;

/** 本文を、色の種類(なければ null)ごとの区間に分ける。区間のつなぎ合わせは本文と必ず一致する。 */
export function 色付け(本文, 言語 = "cs") {
    const 区間 = [];
    let 平文の始め = 0;
    const 出す = (始め, 終わり, 種類) => {
        if (終わり <= 始め) return;
        if (始め > 平文の始め) 区間.push({ text: 本文.slice(平文の始め, 始め), style: null });
        区間.push({ text: 本文.slice(始め, 終わり), style: 種類 });
        平文の始め = 終わり;
    };
    色範囲(本文, 言語, 出す);
    if (平文の始め < 本文.length) 区間.push({ text: 本文.slice(平文の始め), style: null });
    return 区間;
}

function 前の記号(本文, 位置) {
    let i = 位置 - 1;
    while (i >= 0 && /\s/.test(本文[i])) i--;
    return i >= 0 ? 本文[i] : '';
}

function キーワードか(本文, 語, 始め, 末, クエリあり) {
    if (予約語.has(語)) return true;
    if (前の記号(本文, 始め) === '.') return false;
    if (クエリあり && クエリ語.has(語)) return true;
    const 形 = Object.hasOwn(文脈, 語) ? 文脈[語] : null;
    if (!形) return false;
    形.lastIndex = 末;
    if (!形.test(本文)) return false;
    return 語 === 'when' ? 前の記号(本文, 始め) === ')' : true;
}

function 行の終わり(本文, 位置, 終わり) {
    const 改行 = 本文.indexOf('\n', 位置);
    return 改行 < 0 || 改行 > 終わり ? 終わり : 改行;
}

// 本文[始め..終わり) をコードとして読む。補間の穴の中(穴=true)では、対応しない } か、括弧の外の書式の : で止まり、その位置を返す。
function 走査(本文, 始め, 終わり, 出す, クエリあり, 穴) {
    let i = 始め, 行頭 = 始め === 0 || 本文[始め - 1] === '\n', 括弧 = 0, 波 = 0;
    while (i < 終わり) {
        const c = 本文[i], 次 = 本文[i + 1];
        if (c === '\n') { 行頭 = true; i++; continue; }
        if (c === ' ' || c === '\t' || c === '\r' || c === '\f' || c === '\v') { i++; continue; }
        if (行頭 && c === '#' && !穴) {
            const 行末 = 行の終わり(本文, i, 終わり);
            出す(i, 本文[行末 - 1] === '\r' ? 行末 - 1 : 行末, 'directive');
            i = 行末; continue;
        }
        行頭 = false;
        if (c === '/' && 次 === '/') {
            const 行末 = 行の終わり(本文, i, 終わり);
            出す(i, 本文[行末 - 1] === '\r' ? 行末 - 1 : 行末, 'comment');
            i = 行末; continue;
        }
        if (c === '/' && 次 === '*') {
            const 閉じ = 本文.indexOf('*/', i + 2);
            const 末 = 閉じ < 0 || 閉じ + 2 > 終わり ? 終わり : 閉じ + 2;
            出す(i, 末, 'comment');
            i = 末; continue;
        }
        if (c === '"' || c === '$' || c === '@') {
            const 始まり = 文字列の始まり(本文, i);
            if (始まり) { i = 文字列を読む(本文, i, 終わり, 始まり, 出す, クエリあり); continue; }
        }
        if (c === "'") {
            文字.lastIndex = i;
            const 一致 = 文字.exec(本文);
            if (一致 && i + 一致[0].length <= 終わり) { 出す(i, i + 一致[0].length, 'string'); i += 一致[0].length; continue; }
            i++; continue;
        }
        if (穴) {
            if (c === '}' && 括弧 === 0 && 波 === 0) return i;
            if (c === ':' && 括弧 === 0 && 波 === 0 && 次 !== ':' && 本文[i - 1] !== ':') return i;
        }
        if (c === '(' || c === '[') 括弧++;
        else if (c === ')' || c === ']') 括弧--;
        else if (c === '{') 波++;
        else if (c === '}') 波--;
        if ((c >= '0' && c <= '9') || (c === '.' && 次 >= '0' && 次 <= '9' && !/[\p{L}\p{N}_)\]]/u.test(本文[i - 1] ?? ''))) {
            数値.lastIndex = i;
            const 一致 = 数値.exec(本文);
            if (一致 && i + 一致[0].length <= 終わり) { 出す(i, i + 一致[0].length, 'number'); i += 一致[0].length; continue; }
        }
        識別子.lastIndex = i;
        const 一致 = 識別子.exec(本文);
        if (一致) {
            const 語 = 一致[0], 末 = Math.min(i + 語.length, 終わり);
            出す(i, 末, 語[0] !== '@' && キーワードか(本文, 語, i, 末, クエリあり) ? 'keyword' : 'identifier');
            i = 末; continue;
        }
        i++;
    }
    return i;
}

// " $" @" $@" @$" """ $""" $$""" の始まりを調べる。
function 文字列の始まり(本文, 位置) {
    let j = 位置, ドル = 0, 逐語 = false;
    while (j < 位置 + 6) {
        const c = 本文[j];
        if (c === '$') { ドル++; j++; }
        else if (c === '@' && !逐語) { 逐語 = true; j++; }
        else break;
    }
    if (本文[j] !== '"' || (逐語 && ドル > 1)) return null;
    let 引用 = 0;
    while (本文[j + 引用] === '"') 引用++;
    const 生 = !逐語 && 引用 >= 3;
    return { ドル, 逐語, 生, 引用: 生 ? 引用 : 1, 接頭辞: j - 位置 };
}

function 引用符が続く(本文, 位置, 個数) {
    for (let k = 0; k < 個数; k++) if (本文[位置 + k] !== '"') return false;
    return 本文[位置 + 個数] !== '"';
}

// 文字列を読み、終わりの位置を返す。補間の穴の中はコードとして読み、{ } と書式の : は色を付けない。
function 文字列を読む(本文, 始め, 終わり, 始まり, 出す, クエリあり) {
    const { ドル, 逐語, 生, 引用 } = 始まり;
    const 補間 = ドル > 0;
    let i = 始め + 始まり.接頭辞 + 引用;
    let 区間の始め = 始め;
    const 閉じる = 末 => { 出す(区間の始め, Math.min(末, 終わり), 'string'); return Math.min(末, 終わり); };
    while (i < 終わり) {
        const c = 本文[i];
        if (生) {
            if (c === '"' && 引用符が続く(本文, i, 引用)) return 閉じる(i + 引用);
        } else if (逐語) {
            if (c === '"') {
                if (本文[i + 1] === '"') { i += 2; continue; }
                return 閉じる(i + 1);
            }
        } else {
            if (c === '\\') { i += 2; continue; }
            if (c === '"') return 閉じる(i + 1);
            if (c === '\n') return 閉じる(i);
        }
        if (補間 && c === '{') {
            let 個数 = 1;
            while (本文[i + 個数] === '{') 個数++;
            if (生 ? 個数 < ドル : 個数 >= 2) { i += 生 ? 個数 : 2; continue; }
            const 穴の始め = i + 個数;
            出す(区間の始め, 生 ? 穴の始め - ドル : i, 'string');
            const 末 = 走査(本文, 穴の始め, 終わり, 出す, クエリあり, true);
            if (末 >= 終わり) return 終わり;
            let 閉じ = 末;
            if (本文[末] === ':') {
                const 波 = 本文.indexOf('}', 末 + 1);
                閉じ = 波 < 0 ? 終わり : Math.min(波, 終わり);
                出す(末 + 1, 閉じ, 'string');
            }
            i = Math.min(閉じ + (生 ? ドル : 1), 終わり);
            区間の始め = i;
            continue;
        }
        i++;
    }
    return 閉じる(終わり);
}

const REL予約語 = new Set("rec where project rename extend remove as join on matching not union intersect except divide group true false null".split(" "));
const SQL予約語 = new Set(("add all alter and any apply as asc authorization backup begin between break browse bulk by cascade case catch check checkpoint close clustered coalesce collate column commit compute constraint contains containstable continue convert create cross current current_date current_time current_timestamp current_user cursor database dbcc deallocate declare default delete deny desc distinct distributed double drop dump else end errlvl escape except exec execute exists exit external fetch file fillfactor for foreign freetext freetexttable from full function goto grant group having holdlock identity identity_insert identitycol if in index inner insert intersect into is join key kill left like lineno load merge national nocheck nonclustered not null nullif of off offsets on open opendatasource openquery openrowset openxml option or order outer over partition percent pivot plan precision primary print proc procedure public raiserror read readtext reconfigure references replication restore restrict return revert revoke right rollback rowcount rowguidcol rule save schema securityaudit select semantickeyphrasetable semanticsimilaritydetailstable semanticsimilaritytable session_user set setuser shutdown some statistics system_user table tablesample textsize then to top tran transaction trigger truncate try try_convert tsequal union unique unpivot update updatetext use user values varying view waitfor when where while with within writetext output offset rows only next first preceding following unbounded row range recursive throw returns").split(" "));
const SQL関数 = new Set("cast coalesce convert contains containstable format freetext freetexttable identity left nullif opendatasource openquery openrowset openxml right try_cast try_convert".split(" "));
const REL型 = new Set(["bool","int","long","decimal","double","string"]);
const REL対象 = new Set(["join","matching","union","intersect","except","divide","rec"]);
const SQL型 = new Set("bigint binary bit char date datetime datetime2 datetimeoffset decimal float geography geometry hierarchyid image int money nchar ntext numeric nvarchar real smalldatetime smallint smallmoney sql_variant text time timestamp tinyint uniqueidentifier varbinary varchar xml".split(" "));
const 組込型 = new Set("bool byte sbyte short ushort int uint long ulong nint nuint float double decimal char string object void".split(" "));
const 型宣言 = new Set(["class","record","struct","interface","enum","new","is","as","typeof"]);
const SQL対象 = new Set(["from","join","update","into","table","view","merge","apply","references"]);
const 宣言名 = /\s+@?[\p{L}_][\p{L}\p{N}_]*\s*(?=[=;,(\){\[])/uy;
const 次の文字 = /\s*(\S)/uy;
const 型引数付き呼出 = /<[^<>;{}()\n]{1,256}>\s*\(/uy;
const SQL識別子 = /(?:@@?|##?)?[\p{L}\p{Nl}_][\p{L}\p{N}\p{M}_@$#]*/uy;
const SQL数値 = /0[xX][\da-fA-F]*|(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?/y;
const REL識別子 = /[\p{L}\p{Nl}_][\p{L}\p{N}\p{M}_]*/uy;
function 次を読む(text, end) {
    次の文字.lastIndex = end;
    return 次の文字.exec(text)?.[1] ?? "";
}

// 同じ走査結果を通常欄の DOM と比較欄の装飾に供給する。位置はどちらも UTF-16。
export function 色範囲(text, language, emit) {
    if (language === "sql" || language === "rel") return 問い合わせを読む(text, language === "sql", emit);
    let previous = "", eventDeclaration = false, events;
    走査(text, 0, text.length, (from, to, style) => {
        if (style === "comment" || style === "directive") { emit(from,to,style); return; }
        const word = text.slice(from,to);
        if (style === "keyword" && word === "event") eventDeclaration = true;
        if (style === "identifier") {
            const next = 次を読む(text,to), before = 前の記号(text,from), member = before === ".";
            if (before === ";" || before === "{") eventDeclaration = false;
            if (eventDeclaration && (!next || ";{=,".includes(next) && before !== "<")) {
                (events ??= new Set()).add(word);
                eventDeclaration = next === ",";
                style = "event";
            } else if (events?.has(word) || (member && /^\s*[+-]=/.test(text.slice(to,to+16)))) style = "event";
            else if (!member && word === "var" && /[\p{L}_@]/u.test(next)) style = "keyword";
            else if ((型宣言.has(previous) && (previous === "typeof" ? before === "(" : /[\p{L}_]/u.test(before))) || (!member && (宣言名.lastIndex=to, 宣言名.test(text)))) style = "type";
            else if (next === "(" || (next === "<" && (型引数付き呼出.lastIndex=to, 型引数付き呼出.test(text)))) style = "function";
            else if (member) style = "member";
            else if (/^\p{Lu}/u.test(word) && next === ".") style = "type";
            else style = "variable";
        } else if (style === "keyword" && 組込型.has(word)) style = "type";
        emit(from,to,style);
        previous = word;
    }, クエリ式.test(text), false);
}

function 引用の末尾(text, i, close, sql) {
    while (i < text.length) {
        const c = text[i++];
        if (!sql && c === "\\" && i < text.length) { i++; continue; }
        if (c !== close) continue;
        if (sql && text[i] === close) { i++; continue; }
        break;
    }
    return i;
}

function 問い合わせを読む(text, sql, emit) {
    const identifier = sql ? SQL識別子 : REL識別子, number = sql ? SQL数値 : 数値;
    let previous = "", relation = false, lineStart = true, definition = false;
    for (let i = 0; i < text.length;) {
        const start = i, c = text[i], n = text[i+1];
        if (/\s/.test(c)) {
            if (c === "\n") { lineStart = true; definition = false; }
            i++; continue;
        }
        if (sql ? c === "-" && n === "-" : c === "/" && n === "/") {
            i = 行の終わり(text,i,text.length);
            emit(start,i,"comment"); continue;
        }
        if (c === "/" && n === "*") {
            let depth = 1;
            i += 2;
            while (depth && i < text.length) {
                if (sql && text[i] === "/" && text[i+1] === "*") { depth++; i += 2; }
                else if (text[i] === "*" && text[i+1] === "/") { depth--; i += 2; }
                else i++;
            }
            emit(start,i,"comment"); continue;
        }
        const first = lineStart;
        lineStart = false;
        const national = sql && (c === "n" || c === "N") && n === "'";
        if (national || (sql ? c === "'" : c === '"')) {
            i = 引用の末尾(text, i+(national ? 2 : 1), sql ? "'" : '"', sql);
            emit(start,i,"string"); previous = ""; continue;
        }
        number.lastIndex = i;
        if (number.test(text)) { i = number.lastIndex; emit(start,i,"number"); previous = ""; continue; }
        const quoted = sql ? c === "[" || c === '"' : c === "\u0060";
        identifier.lastIndex = i;
        if (quoted) i = 引用の末尾(text,i+1,c === "[" ? "]" : c,sql);
        else if (identifier.test(text)) i = identifier.lastIndex;
        else {
            if (c !== ".") relation = !sql && definition && c === "=";
            if (c === "|" || c === "=") definition = false;
            previous = c; i++; continue;
        }
        const word = quoted ? "" : sql ? text.slice(start,i).toLowerCase() : text.slice(start,i);
        const next = 次を読む(text,i);
        let style;
        if (sql && (word[0] === "@" || word[0] === "#")) style = word[0] === "#" ? "relation" : "variable";
        else if (sql && next === "(" && SQL関数.has(word)) style = "function";
        else if (previous !== "." && (sql ? SQL予約語 : REL予約語).has(word)) style = "keyword";
        else if (previous !== "." && !quoted && (sql ? SQL型 : REL型).has(word)) style = "type";
        else if (next === "(" || (sql && ["exec","execute","function","proc","procedure"].includes(previous))) style = "function";
        else if (relation || next === "." || (!sql && first && (next !== "=" || start === 0 || text[start-1] === "\n"))) style = "relation";
        else if (previous === ".") style = "member";
        else style = "variable";
        emit(start,i,style);
        if (!sql && first) definition = style === "relation" || style === "function";
        relation = sql ? SQL対象.has(word) || (relation && next === ".") : REL対象.has(word);
        previous = word;
    }
}

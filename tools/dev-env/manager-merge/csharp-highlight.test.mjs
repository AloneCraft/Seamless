import assert from "node:assert/strict";
import test from "node:test";
import { 色付け, 色範囲 } from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/csharp-highlight.js";

const 色の部分 = 本文 => 色付け(本文).filter(区間 => 区間.style).map(区間 => `${区間.style}:${区間.text}`);
const つなぐ = (本文,言語) => 色付け(本文,言語).map(区間 => 区間.text).join("");

test("キーワード・数値・文字列・コメントを区別する", () => {
    assert.deepEqual(色の部分('return q.Orders.Where(o => o.Id > 10).Select(o => new(o.Id, "x", \'c\', 1.5f));'),
        ["keyword:return", "variable:q", "member:Orders", "function:Where", "variable:o", "variable:o", "member:Id", "number:10",
         "function:Select", "variable:o", "keyword:new", "variable:o", "member:Id", 'string:"x"', "string:'c'", "number:1.5f"]);
    assert.deepEqual(色の部分("int a = 0x1F; // 注釈\n/* 複数\n行 */ var b = 1_000;"),
        ["type:int", "variable:a", "number:0x1F", "comment:// 注釈", "comment:/* 複数\n行 */", "keyword:var", "variable:b", "number:1_000"]);
});

test("メンバー名と、前に . が付く語はキーワードにしない", () => {
    assert.deepEqual(色の部分("x.get; x.where(y); q.Orders.record"), ["variable:x","member:get","variable:x","function:where","variable:y","variable:q","member:Orders","member:record"]);
    assert.deepEqual(色の部分("async Task M() { await x; yield return 1; }"),
        ["keyword:async", "type:Task", "function:M", "keyword:await", "variable:x", "keyword:yield", "keyword:return", "number:1"]);
    assert.deepEqual(色の部分("var 𠮷田 = 1;"), ["keyword:var","variable:𠮷田","number:1"]);
    assert.deepEqual(色の部分("var record = 1; foreach (var group in groups) { }"), ["keyword:var","variable:record","number:1","keyword:foreach","keyword:var","variable:group","keyword:in","variable:groups"]);
});

test("クエリ式があるときだけクエリのキーワードを色付けする", () => {
    assert.deepEqual(色の部分("from x in q.Orders where x.Id > 0 select x"),
        ["keyword:from","variable:x","keyword:in","variable:q","member:Orders","keyword:where","variable:x","member:Id","number:0","keyword:select","variable:x"]);
    assert.deepEqual(色の部分("var group = 1; var on = group;"), ["keyword:var","variable:group","number:1","keyword:var","variable:on","variable:group"]);
});

test("逐語・生・補間の文字列は、穴の中だけをコードとして読む", () => {
    assert.deepEqual(色の部分('@"a ""b"" c" + 1'), ['string:@"a ""b"" c"', "number:1"]);
    assert.deepEqual(色の部分('$"a{x + 1}b{y:N2}c"'), ['string:$"a', "variable:x", "number:1", 'string:b', "variable:y", "string:N2", 'string:c"']);
    assert.deepEqual(色の部分('$"{(a ? "p" : "q")}"'), ['string:$"', "variable:a", 'string:"p"', 'string:"q"', 'string:"']);
    assert.deepEqual(色の部分('"""\n  生 "引用" {x}\n  """ + true'), ['string:"""\n  生 "引用" {x}\n  """', "keyword:true"]);
    assert.deepEqual(色の部分('$$"""{{x}} {y}"""'), ['string:$$"""', "variable:x", "string: {y}\"\"\""]);
    assert.deepEqual(色の部分('"閉じていない\nint a;'), ['string:"閉じていない', "type:int", "variable:a"]);
    assert.deepEqual(色の部分("{{x}}$\"{{a}}\""), ["variable:x",'string:$"{{a}}"']);
});

test("行頭のディレクティブを1つの区間にする", () => {
    assert.deepEqual(色の部分("#nullable enable\nint a;\n  #if X\n"), ["directive:#nullable enable", "type:int", "variable:a", "directive:#if X"]);
    assert.deepEqual(色の部分("a #b"), ["variable:a","variable:b"]);
});

test("どんな入力でも、区間をつなぐと本文に戻る", () => {
    const 部品 = ['"', "'", "$", "@", "{", "}", "/", "*", "\\", "\n", "\r\n", " ", "#", ":", "(", ")", "x", "1", ".", "0x", "from", "in", "return", '"""', "$$", "@\"", "é", "😀"];
    let 種 = 12345;
    const 乱数 = () => { 種 = (種 * 1103515245 + 12345) & 0x7fffffff; return 種 / 0x7fffffff; };
    for (let 回 = 0; 回 < 3000; 回++) {
        let 本文 = "";
        for (let k = 0, 個数 = 1 + Math.floor(乱数() * 40); k < 個数; k++) 本文 += 部品[Math.floor(乱数() * 部品.length)];
        for (const 言語 of ["cs","sql","rel"]) assert.equal(つなぐ(本文,言語), 本文, JSON.stringify(本文));
    }
});

test("実際のビューの本文でも、つなぐと戻り、定義した分類だけを使う", () => {
    const 本文 = 'namespace A {\n    extension(IReader q) {\n        public ISet<B> V { get { return q.T.Select(r => new B(r.Id)); } }\n    }\n}\n';
    assert.equal(つなぐ(本文), 本文);
    for (const 区間 of 色付け(本文)) assert.ok([null, "keyword", "number", "string", "comment", "directive","type","variable","member","function","event"].includes(区間.style));
    assert.ok(色の部分(本文).includes("keyword:extension"));
    assert.ok(色の部分(本文).includes("keyword:get"));
});

test("C# の宣言・イベント参照・呼び出し・引数と変数",()=>{
    const source="class 画面 { event Action 更新; void 描画(int 件数){ var local = 件数; 更新?.Invoke(); this.描画(local); } }";
    const tokens=色付け(source).filter(x=>x.style).map(x=>x.style+":"+x.text);
    for(const item of ["type:画面","type:Action","event:更新","function:描画","variable:件数","variable:local","keyword:var"])assert.ok(tokens.includes(item),item);
    assert.equal(tokens.filter(x=>x==="event:更新").length,2);
});
test("REL の予約語、引用した列名、関数と集約を分ける",()=>{
    const source="売上(int 顧客ID)\n    注文 |> where 注文.番号 == 顧客ID |> project `group`, 金額\n    group `group`\n        計 = sum(金額)";
    const items=色付け(source,"rel").filter(x=>x.style).map(x=>x.style+":"+x.text);
    for(const item of ["function:売上","relation:注文","keyword:where","keyword:project","member:番号","variable:`group`","variable:顧客ID","function:sum"])assert.ok(items.includes(item),item);
});
test("REL は @ から引数名の末尾までを一つの変数として扱う",()=>{
    const source="注文 |> where 注文.番号 == @顧客ID |> project @group, @int, @𠮷田";
    const args=色付け(source,"rel").filter(x=>x.style==="variable").map(x=>x.text);
    assert.deepEqual(args,["@顧客ID","@group","@int","@𠮷田"]);
});

test("T-SQL のパラメーター、識別子、関数、エスケープと入れ子コメント",()=>{
    const source="SeLeCt @値, COALESCE(@値, 0), SUM(t.[金]]額]), N'it''s -- 1' FROM dbo.注文 t /* 中 /* 1 */ 2 */ -- 最後";
    const items=色付け(source,"sql");
    assert.equal(items.map(x=>x.text).join(""),source);
    for(const item of ["keyword:SeLeCt","variable:@値","function:COALESCE","function:SUM","member:[金]]額]","string:N'it''s -- 1'","relation:注文","comment:/* 中 /* 1 */ 2 */","comment:-- 最後"])assert.ok(items.some(x=>x.style+":"+x.text===item),item);
});

test("イベントの型引数をイベント名として記憶しない",()=>{
    const items=色付け("event Action<A, B, C> 完了, 中止; B 値; 完了?.Invoke(); 中止?.Invoke();");
    assert.deepEqual(items.filter(x=>x.style==="event").map(x=>x.text),["完了","中止","完了","中止"]);
    assert.equal(items.find(x=>x.text==="Action").style,"type");
    assert.equal(items.filter(x=>x.text==="B").at(-1).style,"type");
});

test("SQL の修飾名は末尾で表・手続き・表値関数を区別する",()=>{
    const source="CREATE TABLE dbo.注文(Id int); INSERT INTO [注文](Id) VALUES(1); EXEC dbo.[集計] @x; SELECT * FROM dbo.一覧(@x);";
    const items=色付け(source,"sql");
    assert.deepEqual(items.filter(x=>x.style==="function").map(x=>x.text),["[集計]","一覧"]);
    assert.deepEqual(items.filter(x=>x.style==="relation").map(x=>x.text),["dbo","注文","[注文]","dbo","dbo"]);
});

test("隣り合う補間や空の書式でも比較欄に空の装飾を渡さない",()=>{
    for (const source of ['$"{x}{y}"', '$"{x:}"', '$"{x}{']) {
        let end=0;
        色範囲(source,"cs",(a,b)=>{assert.ok(end<=a && a<b && b<=source.length,source);end=b;});
    }
});

test("深く入れ子になった補間と入力途中の補間のどちらでも最後まで走査する",()=>{
    const start='$"{'.repeat(8000)+"変数";
    for (const source of [start,start+'}"'.repeat(8000)+" + 42"]) {
        const parts=色付け(source);
        assert.equal(parts.map(x=>x.text).join(""),source);
        assert.ok(parts.some(x=>x.style==="variable" && x.text==="変数"));
        if(source!==start) assert.equal(parts.at(-1).style,"number");
    }
});

test("コメントを挟んでもイベント名・手続き名・関数名を見失わない",()=>{
    for(const [language,source,expected] of [
        ["cs","event Action 完了 /*通知*/; 完了?.Invoke //発火\n ();",["type:Action","event:完了","event:完了","function:Invoke"]],
        ["sql","EXEC dbo /*a /*b*/ c*/ .実行 @x; SELECT COUNT --全件\n (*) FROM 表",["relation:dbo","function:実行","function:COUNT","relation:表"]],
        ["rel","注文 | extend 金額 = ABS /*絶対値*/ (額)",["relation:注文","function:ABS"]]
    ]){
        const parts=色付け(source,language);
        assert.equal(parts.map(x=>x.text).join(""),source);
        assert.deepEqual(parts.filter(x=>["type","event","function","relation"].includes(x.style)).map(x=>x.style+":"+x.text),expected,language);
    }
});

import assert from "node:assert/strict";
import test from "node:test";
import { 色付け } from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/csharp-highlight.js";

const 色の部分 = 本文 => 色付け(本文).filter(区間 => 区間.style).map(区間 => `${区間.style}:${区間.text}`);
const つなぐ = 本文 => 色付け(本文).map(区間 => 区間.text).join("");

test("キーワード・数値・文字列・コメントを区別する", () => {
    assert.deepEqual(色の部分('return q.Orders.Where(o => o.Id > 10).Select(o => new(o.Id, "x", \'c\', 1.5f));'),
        ["keyword:return", "number:10", "keyword:new", 'string:"x"', "string:'c'", "number:1.5f"]);
    assert.deepEqual(色の部分("int a = 0x1F; // 注釈\n/* 複数\n行 */ var b = 1_000;"),
        ["keyword:int", "number:0x1F", "comment:// 注釈", "comment:/* 複数\n行 */", "number:1_000"]);
});

test("メンバー名と、前に . が付く語はキーワードにしない", () => {
    assert.deepEqual(色の部分("x.get; x.where(y); q.Orders.record"), []);
    assert.deepEqual(色の部分("async Task M() { await x; yield return 1; }"),
        ["keyword:async", "keyword:await", "keyword:yield", "keyword:return", "number:1"]);
    assert.deepEqual(色の部分("var record = 1; foreach (var group in groups) { }"), ["number:1", "keyword:foreach", "keyword:in"]);
});

test("クエリ式があるときだけクエリのキーワードを色付けする", () => {
    assert.deepEqual(色の部分("from x in q.Orders where x.Id > 0 select x"),
        ["keyword:from", "keyword:in", "keyword:where", "number:0", "keyword:select"]);
    assert.deepEqual(色の部分("var group = 1; var on = group;"), ["number:1"]);
});

test("逐語・生・補間の文字列は、穴の中だけをコードとして読む", () => {
    assert.deepEqual(色の部分('@"a ""b"" c" + 1'), ['string:@"a ""b"" c"', "number:1"]);
    assert.deepEqual(色の部分('$"a{x + 1}b{y:N2}c"'), ['string:$"a', "number:1", 'string:b', "string:N2", 'string:c"']);
    assert.deepEqual(色の部分('$"{(a ? "p" : "q")}"'), ['string:$"', 'string:"p"', 'string:"q"', 'string:"']);
    assert.deepEqual(色の部分('"""\n  生 "引用" {x}\n  """ + true'), ['string:"""\n  生 "引用" {x}\n  """', "keyword:true"]);
    assert.deepEqual(色の部分('$$"""{{x}} {y}"""'), ['string:$$"""', "string: {y}\"\"\""]);
    assert.deepEqual(色の部分('"閉じていない\nint a;'), ['string:"閉じていない', "keyword:int"]);
    assert.deepEqual(色の部分("{{x}}$\"{{a}}\""), ['string:$"{{a}}"']);
});

test("行頭のディレクティブを1つの区間にする", () => {
    assert.deepEqual(色の部分("#nullable enable\nint a;\n  #if X\n"), ["directive:#nullable enable", "keyword:int", "directive:#if X"]);
    assert.deepEqual(色の部分("a #b"), []);
});

test("どんな入力でも、区間をつなぐと本文に戻る", () => {
    const 部品 = ['"', "'", "$", "@", "{", "}", "/", "*", "\\", "\n", "\r\n", " ", "#", ":", "(", ")", "x", "1", ".", "0x", "from", "in", "return", '"""', "$$", "@\"", "é", "😀"];
    let 種 = 12345;
    const 乱数 = () => { 種 = (種 * 1103515245 + 12345) & 0x7fffffff; return 種 / 0x7fffffff; };
    for (let 回 = 0; 回 < 3000; 回++) {
        let 本文 = "";
        for (let k = 0, 個数 = 1 + Math.floor(乱数() * 40); k < 個数; k++) 本文 += 部品[Math.floor(乱数() * 部品.length)];
        assert.equal(つなぐ(本文), 本文, JSON.stringify(本文));
    }
});

test("実際のビューの本文でも、つなぐと戻り、5種類のどれかになる", () => {
    const 本文 = 'namespace A {\n    extension(IReader q) {\n        public ISet<B> V { get { return q.T.Select(r => new B(r.Id)); } }\n    }\n}\n';
    assert.equal(つなぐ(本文), 本文);
    for (const 区間 of 色付け(本文)) assert.ok([null, "keyword", "number", "string", "comment", "directive"].includes(区間.style));
    assert.ok(色の部分(本文).includes("keyword:extension"));
    assert.ok(色の部分(本文).includes("keyword:get"));
});

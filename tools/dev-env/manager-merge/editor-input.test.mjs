import assert from "node:assert/strict";
import test from "node:test";
import {
    入力上限超過か,候補の編集,名前の一致,対の入力,削除の入力,改行の入力,編集キー
} from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/editor-input.js";
import {コードをコピー} from "../../../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/code-operations.js";

test("置換後の通信容量はサロゲートの分割・再結合と改行正規化を含めてJSONと一致する",()=>{
    for (const value of ['q.表😀x', '\ud83d先\ude00', 'abc\n"\\']) {
        const input={value,textLength:value.length,maxLength:-1};
        for (let start=0;start<=value.length;start++) for(let end=start;end<=value.length;end++) {
            for (const text of ['', '表\r\n', '\ud83d', '\ude00', '\u0001\t"\\']) {
                const expected=value.slice(0,start)+text.replace(/\r\n?/g,'\n')+value.slice(end);
                const bytes=Buffer.byteLength(JSON.stringify(expected));
                assert.equal(入力上限超過か(input,text,bytes,start,end),false);
                assert.equal(入力上限超過か(input,text,bytes-1,start,end),true);
            }
        }
    }
});

test("依存宣言を取得する場合もクリック時にクリップボード書き込みを開始する",async()=>{
    let 解決;
    const 取得=new Promise(resolve=>{解決=resolve;});
    let 書き込み開始=false,コピー結果;
    const 通知={textContent:""};
    class ClipboardItem{
        constructor(items){this.items=items;}
    }
    const 枠={querySelector:()=>通知};
    const ボタン={parentElement:枠,dataset:{コピー成功:"ok",コピー失敗:"failed"},ownerDocument:Object.assign(new EventTarget(),{defaultView:{
        ClipboardItem,Blob,navigator:{clipboard:{async write([項目]){
            書き込み開始=true;
            コピー結果=await (await 項目.items["text/plain"]).text();
        }}}
    }})};
    const 処理=コードをコピー(ボタン,()=>取得);
    assert.equal(書き込み開始,true);
    assert.equal(通知.textContent,"");
    解決("namespace Schema { }");
    await 処理;
    assert.equal(コピー結果,"namespace Schema { }");
    assert.equal(通知.textContent,"ok");
});

test("遅れて届いた依存宣言で別の欄のコピーや新しい通知を上書きしない",async()=>{
    for(const useItem of [false,true]){
        let finish;
        const pending=new Promise(resolve=>{finish=resolve;});
        const writes=[];
        class ClipboardItem{constructor(items){this.items=items;}}
        const clipboard={
            async writeText(value){writes.push(value);},
            async write([item]){writes.push(await (await item.items["text/plain"]).text());}
        };
        const ownerDocument=Object.assign(new EventTarget(),{defaultView:{ClipboardItem:useItem?ClipboardItem:undefined,Blob,navigator:{clipboard}}});
        const button=status=>({ownerDocument,parentElement:{querySelector:()=>status},dataset:{コピー成功:"ok",コピー失敗:"failed"}});
        const left={textContent:"ok"},right={textContent:""};
        const old=コードをコピー(button(left),()=>pending);
        await Promise.resolve();
        const during=left.textContent;
        await コードをコピー(button(right),"新しいコード");
        finish("古いコード");
        await old;
        assert.deepEqual({writes,during,left:left.textContent,right:right.textContent},
            {writes:["新しいコード"],during:"",left:"",right:"ok"});
        for(const kind of ["copy","cut"]){
            const cancelled=コードをコピー(button(right),async()=>"前の要求");
            ownerDocument.dispatchEvent(new Event(kind));
            await cancelled;
            assert.deepEqual(writes,["新しいコード"]);
            assert.equal(right.textContent,"");
        }
    }
});

test("前回の書き込み失敗が遅着しても直近のコピー成功を保持する",async()=>{
    let fail;
    const pending=new Promise((_,reject)=>{fail=reject;});
    const status={textContent:""};
    const clipboard={writeText:value=>value==="old"?pending:Promise.resolve()};
    const button={ownerDocument:Object.assign(new EventTarget(),{defaultView:{navigator:{clipboard}}}),parentElement:{querySelector:()=>status},dataset:{コピー成功:"ok",コピー失敗:"failed"}};
    const old=コードをコピー(button,"old");
    await コードをコピー(button,"new");
    fail(new Error("denied"));
    await old;
    assert.equal(status.textContent,"ok");
});

test("クリップボードが先に拒否した場合も遅れて届く取得エラーを処理する",async()=>{
    let fail;
    const pending=new Promise((_,reject)=>{fail=reject;});
    const status={textContent:""};
    const clipboard={async write(){throw new Error("denied");}};
    const ownerDocument=Object.assign(new EventTarget(),{defaultView:{ClipboardItem:class {},Blob,navigator:{clipboard}}});
    const button={ownerDocument,parentElement:{querySelector:()=>status},dataset:{コピー成功:"ok",コピー失敗:"failed"}};
    await コードをコピー(button,()=>pending);
    fail(new Error("expired"));
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(status.textContent,"failed");
});

function 結果(本文,変更) {
    if (!変更) return null;
    return [本文.slice(0,変更.開始)+変更.挿入+本文.slice(変更.終了),変更.アンカー,変更.ヘッド];
}

test("対を挿入し、閉じ記号を再利用し、自動挿入した空の対だけを削除する",()=>{
    const 対=対の入力("",0,0,"{");
    assert.deepEqual(結果("",対),["{}",1,1]);
    assert.deepEqual(結果("{}",対の入力("{}",1,1,"}")),["{}",2,2]);
    assert.deepEqual(結果("{}",削除の入力("{}",1,対.対,true)),["",0,0]);
    assert.equal(削除の入力("{}",1,null,true),null);
    assert.deepEqual(結果("value",対の入力("value",0,5,"(")),["(value)",1,6]);
});

test("型引数、比較演算子、文字列、コメントを区別する",()=>{
    assert.deepEqual(結果("List",対の入力("List",4,4,"<","型")),["List<>",5,5]);
    assert.equal(対の入力("x ",2,2,"<"),null);
    assert.equal(対の入力("\"test\"",3,3,"{"),null);
    assert.equal(対の入力("/* test */",4,4,"{"),null);
    assert.equal(対の入力('"""\ntext\n"""',7,7,"{"),null);
});

test("空欄と通常の文末では一度だけ改行し、字下げを引き継ぐ",()=>{
    assert.deepEqual(結果("",改行の入力("",0,0)),["\n",1,1]);
    assert.deepEqual(結果("    x;",改行の入力("    x;",6,6)),["    x;\n    ",11,11]);
    assert.deepEqual(結果("a\r\nb",改行の入力("a\r\nb",3,4)),["a\r\n\r\n",5,5]);
    assert.deepEqual(結果("(",改行の入力("(",1,1)),["(\n    ",6,6]);
});
test("コメントの前にある字下げの位置を維持し、記号の中なら解除後の本文先頭に置く",()=>{
    for (const [text,pos,expected,next] of [
        ["    x",1,"    // x",1],["    // x",1,"    x",1],["    // x",5,"    x",4],
        ["\t//x",3,"\tx",1],["a\n  x",3,"a\n  // x",3],["    // x",8,"    x",5]
    ]) assert.deepEqual(結果(text,編集キー(text,pos,pos,"Ctrl+/")),[expected,next,next]);
});
test("複数行の行末空白だけを削り、行内の空白・改行形式・全角空白を保つ",()=>{
    const text="x  \r\n\t \n　 z\t　\t ";
    const expected="x\r\n\n　 z\t　";
    assert.deepEqual(結果(text,編集キー(text,0,text.length,"Ctrl+Shift+F")),[expected,0,expected.length]);
    const unchanged=' '.repeat(8192)+'x';
    assert.equal(編集キー(unchanged,0,0,"Ctrl+Shift+F"),null);
});

test("行末空白の削除では本文中のカーソルを維持し、削除範囲内なら行末に置く",()=>{
    assert.deepEqual(結果("abc   ",編集キー("abc   ",2,2,"Ctrl+Shift+F")),["abc",2,2]);
    assert.deepEqual(結果("abc   ",編集キー("abc   ",4,4,"Ctrl+Shift+F")),["abc",3,3]);
});
test("改行と字下げに改行形式を使い、行単位の編集も範囲を返す",()=>{
    assert.deepEqual(結果("{}",改行の入力("{}",1,1)),["{\n    \n}",6,6]);
    assert.deepEqual(結果("{}\r\n",改行の入力("{}\r\n",1,1)),["{\r\n    \r\n}\r\n",7,7]);
    assert.deepEqual(結果("  value",編集キー("  value",2,2,"Ctrl+/")),["  // value",5,5]);
});

test("明示的な候補を句読点で確定し、既存の括弧を保持する",()=>{
    const メソッド={名前:"Equals",種類:"Method",開始:2,終了:2,位置:2};
    const プロパティ={...メソッド,名前:"Database",種類:"Property"};
    assert.deepEqual(結果("q.",候補の編集("q.",メソッド,"(",true)),["q.Equals()",9,9]);
    assert.deepEqual(結果("q.()",候補の編集("q.()",メソッド,"(",true)),["q.Equals()",9,9]);
    assert.deepEqual(結果("q.",候補の編集("q.",プロパティ,".",true)),["q.Database.",11,11]);
    assert.deepEqual(結果("q.",候補の編集("q.",プロパティ,".",false)),["q.Database.",11,11]);
    assert.equal(候補の編集("q.",メソッド,".",true),null);
    assert.equal(候補の編集("q.",プロパティ,"(",true),null);
    assert.equal(名前の一致("DataLoadSimulation","DLS"),3);
    assert.equal(名前の一致("DataLoadSimulation","ds"),3);
    assert.equal(名前の一致("DataLoadSimulation","SL"),Infinity);
    assert.equal(名前の一致("在庫_商品","在商"),3);
    assert.equal(名前の一致("在庫_商品","在庫"),1);
    assert.equal(名前の一致("Data","data"),2);
    assert.equal(名前の一致("Data","Data"),0);
});

test("混在する字下げでは直近のタブ位置を越えて削除しない",()=>{
    for (const [左,前] of [["\t  ","\t"],["  \t   ","  \t"],["\t    ","\t"],["\t     ","\t    "],["  \t","  "],["     ","    "]]){
        const 本文="前\n"+左+"本文";
        assert.deepEqual(結果(本文,削除の入力(本文,2+左.length,null,true)),["前\n"+前+"本文",2+前.length,2+前.length]);
    }
});

test("通常の文字入力では比較文書を展開せず、対や補完を適用するときは本文を照合する",()=>{
    let reads=0;
    const doc={toString(){reads++;return "obj.Na)";}};
    const choice={開始:4,終了:6,位置:6,名前:"Name",種類:"Property"};
    for(const text of ["a","1","名"," "]){
        assert.equal(対の入力(doc,6,6,text),null);
        assert.equal(候補の編集(doc,choice,text,true),null);
    }
    assert.equal(reads,0);
    assert.deepEqual(対の入力(doc,6,6,")"),対の入力("obj.Na)",6,6,")"));
    assert.deepEqual(候補の編集(doc,choice,")",true),候補の編集("obj.Na)",choice,")",true));
});

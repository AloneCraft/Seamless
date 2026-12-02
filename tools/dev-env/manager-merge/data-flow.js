import {StateEffect, StateField} from "@codemirror/state";
import {Decoration, EditorView} from "@codemirror/view";

const SVG="http://www.w3.org/2000/svg";
const 設定キー="seamless.editor.data-flow";
const 点番号=点=>点.パス+":"+(点.元位置??点.開始)+":"+点.長さ;
const 有効な点=(点,文書)=>点.開始>=0&&点.開始+点.長さ<=文書.length;
const 接続行=Decoration.line({attributes:{style:"padding-block:6px"}});
const 接続行を設定=StateEffect.define();
export const 接続行余白=StateField.define({
    create:()=>Decoration.none,
    update(余白,変更){
        if(変更.docChanged)余白=Decoration.none;
        for(const 効果 of 変更.effects){
            if(効果.is(接続行を設定))余白=効果.value;
        }
        return 余白;
    },
    provide:項目=>EditorView.decorations.from(項目)
});

function 接続行を更新(側,行一覧){
    const 文書=側.ビュー.state.doc;
    const 前回=側.余白行;
    if(側.余白文書===文書&&前回.size===行一覧.size&&[...行一覧].every(行=>前回.has(行)))return false;
    側.余白文書=文書;
    側.余白行=行一覧;
    側.ビュー.dispatch({effects:接続行を設定.of(Decoration.set(
        [...行一覧].map(行=>接続行.range(文書.line(行).from)),true))});
    return true;
}

function 同じ行の余白を加える(元,先,接続行一覧,余白行一覧,差分){
    const 元文書=元.ビュー.state.doc;
    const 先文書=先.ビュー.state.doc;
    let 差分位置=0,ずれ=0;
    for(const 行 of [...接続行一覧].sort((左,右)=>左-右)){
        const 位置=元文書.line(行).from;
        let 変更行か=false;
        while(差分位置<差分.length){
            const 変更=差分[差分位置];
            const 開始=元.下書き?変更.fromB:変更.fromA;
            const 終了=元.下書き?変更.toB:変更.toA;
            if(位置<開始)break;
            if(位置<終了){
                変更行か=true;
                break;
            }
            ずれ=(元.下書き?変更.toA:変更.toB)-終了;
            差分位置++;
        }
        const 先の位置=位置+ずれ;
        if(変更行か||先の位置<0||先の位置>先文書.length)continue;
        const 先の行=先文書.lineAt(先の位置);
        if(先の行.from===先の位置)余白行一覧.add(先の行.number);
    }
}

function 枠の接続(点,相手){
    const x=相手.x-点.x,y=相手.y-点.y;
    let dx=0,dy=0,番号;
    if(Math.abs(y)*点.幅>=Math.abs(x)*点.高さ){
        dy=y<0?-1:1;番号=dy<0?0:1;
    }else{
        dx=x<0?-1:1;番号=dx<0?2:3;
    }
    const 接続={点,相手,dx,dy};
    点.辺[番号].push(接続);
    点.本数++;
    return 接続;
}

function 枠との交点(点,相手){
    const dx=相手.x-点.x,dy=相手.y-点.y;
    const 倍率=Math.min(点.幅/(2*Math.abs(dx)),点.高さ/(2*Math.abs(dy)));
    if(!Number.isFinite(倍率))return {x:点.x,y:点.y};
    return {x:点.x+dx*倍率,y:点.y+dy*倍率};
}

function 図形(親,名前,属性){
    const 要素=document.createElementNS(SVG,名前);
    for(const [キー,値] of Object.entries(属性))要素.setAttribute(キー,値);
    親.append(要素);
    return 要素;
}

function 経路(線一覧,点){
    if(!点)return new Set();
    const 到着=new Map(),出発=new Map();
    for(const 線 of 線一覧){
        const 元=点番号(線.元),先=点番号(線.先);
        if(!出発.has(元))出発.set(元,[]);
        if(!到着.has(先))到着.set(先,[]);
        出発.get(元).push(線);
        到着.get(先).push(線);
    }
    const 結果=new Set(),起点=[[点番号(点),[]]];
    function たどる(逆か,待ち){
        const 接続=逆か?到着:出発,済み=new Set();
        while(待ち.length){
            const [ID,呼出し]=待ち.pop();
            const キー=JSON.stringify([ID,呼出し]);
            if(済み.has(キー))continue;
            済み.add(キー);
            if(逆か)起点.push([ID,呼出し]);
            for(const 線 of 接続.get(ID)??[]){
                let 次=呼出し;
                if(線.呼出しID){
                    if(線.呼出し入口か!==逆か){
                        if(呼出し.includes(線.呼出しID))continue;
                        次=[...呼出し,線.呼出しID];
                    }else if(呼出し.length){
                        if(呼出し.at(-1)!==線.呼出しID)continue;
                        次=呼出し.slice(0,-1);
                    }
                }
                結果.add(線);
                待ち.push([点番号(逆か?線.元:線.先),次]);
            }
        }
    }
    たどる(true,[...起点]);
    たどる(false,起点);
    return 結果;
}

function 接続点を探す(線一覧,位置,文書){
    let 対象;
    for(const 線 of 線一覧){
        for(const 点 of [線.元,線.先]){
            if(点.配列要素か&&位置>=0&&位置<文書.length&&!/[[\]]/.test(文書.sliceString(位置,位置+1)))continue;
            if(点.開始>=0&&点.開始<=位置&&位置<点.開始+点.長さ&&(!対象||点.長さ<対象.長さ))対象=点;
        }
    }
    return 対象;
}

// 版を得る: ブラウザーの未送信の編集を送ったうえで、サーバーと合わせた版番号を返す。
export function データフロー表示(根,ホスト,参照,版を得る){
    const 操作=document.createElement("div");
    操作.className="コード見出し";
    操作.innerHTML='<label>データフロー <select><option value="all">すべて表示</option><option value="focus">注目した経路だけ表示</option><option value="off">非表示</option></select></label> <label><input type="checkbox" checked> 破線の理由を表示</label>';
    ホスト.before(操作);
    const モード=操作.querySelector("select");
    const 理由表示=操作.querySelector("input");
    try{
        const 保存=JSON.parse(localStorage.getItem(設定キー));
        if(["all","focus","off"].includes(保存?.mode))モード.value=保存.mode;
        if(typeof 保存?.reason==="boolean")理由表示.checked=保存.reason;
    }catch{/* 設定を保存できないブラウザーではこの画面中の設定を使う。 */}
    let 側一覧=[],比較ビュー,現在ファイル,ホバー,フレーム=0;
    const 縮小動画=matchMedia("(prefers-reduced-motion: reduce)");
    const サイズ=new ResizeObserver(予約);
    サイズ.observe(ホスト);
    根.addEventListener("scroll",予約,true);
    縮小動画.addEventListener("change",予約);
    操作.addEventListener("change",()=>{
        try{localStorage.setItem(設定キー,JSON.stringify({mode:モード.value,reason:理由表示.checked}));}catch{}
        for(const 側 of 側一覧)解析を予約(側);
        予約();
    });
    function 予約(){
        if(!フレーム)フレーム=requestAnimationFrame(描画);
    }
    function 側を準備(ビュー,下書き){
        const 画像=図形(ビュー.dom,"svg",{"aria-hidden":"true"});
        Object.assign(画像.style,{position:"absolute",inset:"0",width:"100%",height:"100%",overflow:"hidden",pointerEvents:"none",zIndex:"3"});
        const 詳細=document.createElement("output");
        詳細.hidden=true;
        詳細.setAttribute("role","status");
        ビュー.dom.append(詳細);
        const 行先=document.createElement("div");
        行先.className="コード見出し";
        ビュー.dom.append(行先);
        const 側={ビュー,下書き,画像,詳細,行先,線一覧:[],空応答:0,世代:0,イベント:new AbortController()};
        const イベント={signal:側.イベント.signal};
        ビュー.contentDOM.addEventListener("pointermove",イベント値=>{
            const 位置=ビュー.posAtCoords({x:イベント値.clientX,y:イベント値.clientY},false);
            const 文書=ビュー.state.doc;
            const 点=位置==null?undefined:接続点を探す(側.線一覧,位置,文書)??接続点を探す(側.線一覧,位置-1,文書);
            if(ホバー?.側===側&&ホバー?.点===点)return;
            ホバー=点?{側,点}:undefined;
            予約();
        },イベント);
        ビュー.dom.addEventListener("pointerleave",()=>{
            if(ホバー?.側===側){ホバー=undefined;予約();}
        },イベント);
        ビュー.dom.addEventListener("input",()=>{側.空応答=0;解析を予約(側);},イベント);
        ビュー.dom.addEventListener("focusin",予約,イベント);
        ビュー.dom.addEventListener("focusout",予約,イベント);
        ビュー.dom.addEventListener("keyup",予約,イベント);
        ビュー.dom.addEventListener("pointerup",予約,イベント);
        return 側;
    }
    function 解析を予約(側){
        const 文書=側.ビュー.state.doc;
        if(側.解析文書===文書||モード.value==="off")return;
        側.解析文書=文書;
        側.線一覧=[];
        if(ホバー?.側===側)ホバー=undefined;
        const 世代=++側.世代;
        const パス=現在ファイル;
        clearTimeout(側.時計);
        側.時計=setTimeout(async()=>{
            try{
                const 線=await 参照.invokeMethodAsync("FlowV",パス,版を得る(),側.下書き);
                if(側.世代!==世代||側.ビュー.state.doc!==文書)return;
                if(線===null){
                    // サーバーがまだ対応する本文を持っていないだけのことがある。数回だけ間を空けて再試行し、
                    // それでも答えがなければ、文書や選択が変わるまで再び問い合わせない(待機中の通信を増やさない)。
                    if(++側.空応答<=3){
                        側.時計=setTimeout(()=>{
                            if(側.世代!==世代||側.ビュー.state.doc!==文書)return;
                            側.解析文書=undefined;解析を予約(側);
                        },側.空応答*1000);
                    }
                    return;
                }
                側.空応答=0;
                側.線一覧=線;
                予約();
            }catch(error){
                if(側.世代!==世代)return;
                側.詳細.textContent="データフローを解析できませんでした。";
                側.詳細.hidden=false;
                console.error(error);
            }
        },220);
        予約();
    }
    function 切断(){
        for(const 側 of 側一覧){
            側.世代++;
            clearTimeout(側.時計);
            側.イベント.abort();
        }
        ホバー=undefined;
        側一覧=[];
        比較ビュー=undefined;
    }
    function 対応点(対象,側){
        const 元文書=対象.側.ビュー.state.doc;
        const 行=元文書.lineAt(対象.点.開始);
        const 列=対象.点.開始-行.from;
        const 前=行.text.slice(0,列);
        const 後=行.text.slice(列+対象.点.長さ);
        if(!前.trim()&&!後.trim())return undefined;
        const 候補=new Map();
        for(const 線 of 側.線一覧){
            for(const 点 of [線.元,線.先]){
                const 文書=側.ビュー.state.doc;
                if(!有効な点(点,文書)||文書.lineAt(点.開始).number!==文書.lineAt(点.開始+点.長さ-1).number)continue;
                const 行=文書.lineAt(点.開始);
                const 位置=点.開始-行.from;
                if(行.text.slice(0,位置)===前&&行.text.slice(位置+点.長さ)===後){
                    候補.set(点番号(点),点);
                }
            }
        }
        if(候補.size===1)return 候補.values().next().value;
    }
    function 描画(){
        フレーム=0;
        if(!比較ビュー)return;
        const 編集側=側一覧.find(側=>側.ビュー.hasFocus);
        const 編集点=編集側&&接続点を探す(編集側.線一覧,編集側.ビュー.state.selection.main.head,編集側.ビュー.state.doc);
        const 対象=ホバー??(編集点?{側:編集側,点:編集点}:undefined);
        const [左接続,右接続]=側一覧.map(側=>{
            解析を予約(側);
            const 点=対象&&(対象.側===側?対象.点:対応点(対象,側));
            return 側を描く(側,経路(側.線一覧,点));
        });
        const [左,右]=側一覧;
        const 左余白=new Set(左接続),右余白=new Set(右接続);
        同じ行の余白を加える(左,右,左接続,右余白,比較ビュー.chunks);
        同じ行の余白を加える(右,左,右接続,左余白,比較ビュー.chunks);
        const 左余白変更か=接続行を更新(左,左余白);
        const 右余白変更か=接続行を更新(右,右余白);
        if(左余白変更か||右余白変更か){
            左.画像.replaceChildren();
            右.画像.replaceChildren();
            予約();
        }
    }
    function 移動(側,点){
        側.ビュー.dispatch({selection:{anchor:点.開始},effects:EditorView.scrollIntoView(点.開始,{y:"center"})});
        側.ビュー.focus();
        予約();
    }
    function 側を描く(側,注目){
        const {ビュー,画像,詳細,行先}=側;
        const 文書=ビュー.state.doc;
        const 線一覧=モード.value==="focus"?[...注目]:側.線一覧;
        画像.replaceChildren();
        行先.replaceChildren();
        if(モード.value==="off"||線一覧.length===0){
            return new Set();
        }
        const 画面=ビュー.dom.getBoundingClientRect();
        const 余白端=ビュー.scrollDOM.querySelector(".cm-gutters")?.getBoundingClientRect().right??画面.left;
        画像.style.clipPath="inset(0 0 0 "+Math.max(0,余白端-画面.left)+"px)";
        const ボタン=(文言,処理)=>{
            const 要素=document.createElement("button");
            要素.type="button";
            要素.className="控えめボタン";
            要素.textContent=文言;
            要素.onclick=処理;
            行先.append(要素);
        };
        const 続き=new Map();
        for(const 線 of 注目){
            for(const 点 of [線.元,線.先]){
                if(点.開始<0)続き.set(点番号(点),点);
            }
        }
        for(const 点 of 続き.values()){
            ボタン(点.元行>0?点.元行+"行目へ":点.パス+"へ",()=>{
                void 参照.invokeMethodAsync("FlowNavigate",点.パス,点.元位置,側.下書き).catch(console.error);
            });
        }
        const 余白行=new Set();
        const 枠一覧=new Map();
        const 図形用の線=[];
        const 枠=(点,始点か)=>{
            const 行=文書.lineAt(点.開始+(始点か?点.長さ-1:0));
            余白行.add(行.number);
            const キー=点番号(点)+":"+行.number;
            if(枠一覧.has(キー))return 枠一覧.get(キー);
            let 開始=Math.max(行.from,点.開始);
            let 末尾=Math.min(行.to,点.開始+点.長さ);
            if(点.配列要素か){
                const 括弧=文書.sliceString(開始,末尾).lastIndexOf("]");
                if(括弧>=0){開始+=括弧;末尾=開始+1;}
            }
            const 左=ビュー.coordsAtPos(開始,1),右=ビュー.coordsAtPos(末尾,-1);
            let 結果=null;
            if(左&&右){
                const X=左.left-画面.left-2,Y=左.top-画面.top-1;
                const 幅=Math.max(4,右.right-左.left+4),高さ=左.bottom-左.top+2;
                結果={X,Y,幅,高さ,x:X+幅/2,y:Y+高さ/2,辺:[[],[],[],[]],本数:0};
            }
            枠一覧.set(キー,結果);
            return 結果;
        };
        for(const 線 of 線一覧){
            if(!有効な点(線.元,文書)||!有効な点(線.先,文書))continue;
            const 元=枠(線.元,true),先=枠(線.先,false),強調=注目.has(線);
            if(強調&&Boolean(元)!==Boolean(先)){
                const 外=元?線.先:線.元;
                ボタン(外.元行+"行目へ",()=>移動(側,外));
            }
            if(!元||!先||元===先)continue;
            if(強調&&(元.y<0||元.y>画面.height||先.y<0||先.y>画面.height)){
                const 外=元.y<0||元.y>画面.height?線.元:線.先;
                ボタン(外.元行+"行目へ",()=>移動(側,外));
            }
            const 出発=枠の接続(元,先),到着=枠の接続(先,元);
            図形用の線.push({線,出発,到着,強調});
        }
        for(const 点 of 枠一覧.values()){
            if(!点?.本数)continue;
            for(const [番号,辺] of 点.辺.entries()){
                const 横辺=番号<2;
                辺.sort((左,右)=>横辺?左.相手.x-右.相手.x:左.相手.y-右.相手.y);
                const 長さ=横辺?点.幅:点.高さ;
                for(const [位置,接続] of 辺.entries()){
                    接続.間隔=長さ/(辺.length+1);
                    const ずれ=接続.間隔*(位置+1)-長さ/2;
                    接続.x=点.x+接続.dx*点.幅/2+(横辺?ずれ:0);
                    接続.y=点.y+接続.dy*点.高さ/2+(横辺?0:ずれ);
                }
            }
        }
        for(const {線,出発,到着,強調} of 図形用の線){
            const 曲線か=出発.点.本数>1||到着.点.本数>1;
            const 元=曲線か?出発:枠との交点(出発.点,到着.点);
            const 先=曲線か?到着:枠との交点(到着.点,出発.点);
            const 距離=Math.hypot(先.x-元.x,先.y-元.y);
            if(距離<3)continue;
            let 道="M"+元.x+" "+元.y+" L"+先.x+" "+先.y;
            let 接線={x:先.x-元.x,y:先.y-元.y};
            if(曲線か){
                const 曲げ=Math.min(28,距離*.4);
                const A={x:元.x+出発.dx*曲げ,y:元.y+出発.dy*曲げ};
                const B={x:先.x+到着.dx*曲げ,y:先.y+到着.dy*曲げ};
                道="M"+元.x+" "+元.y+" C"+A.x+" "+A.y+" "+B.x+" "+B.y+" "+先.x+" "+先.y;
                接線={x:先.x-B.x,y:先.y-B.y};
            }
            const 色=線.参照か?"#70509a":"#247c70";
            const 属性={fill:"none",stroke:色,"stroke-width":強調?1.9:1.2,opacity:強調?1:.8,"data-flow-link":曲線か?"curved":"straight"};
            if(線.候補か)属性["stroke-dasharray"]="4 3";
            if(線.参照か){
                const 横=(先.y-元.y)/距離,縦=(元.x-先.x)/距離;
                図形(画像,"path",{d:道,...属性,transform:"translate("+横+" "+縦+")"});
                const {"data-flow-link":経路種別,...二重線}=属性;
                図形(画像,"path",{d:道,...二重線,transform:"translate("+(-横)+" "+(-縦)+")"});
            }else{
                図形(画像,"path",{d:道,...属性});
            }
            const 接線長=Math.hypot(接線.x,接線.y);
            const dx=接線.x/接線長,dy=接線.y/接線長;
            const 長さ=Math.min(5,距離/2),幅=Math.min(3,到着.間隔*.38);
            const X=先.x-dx*長さ,Y=先.y-dy*長さ;
            図形(画像,"path",{d:"M"+(X-dy*幅)+" "+(Y+dx*幅)+" L"+先.x+" "+先.y+" L"+(X+dy*幅)+" "+(Y-dx*幅)+" Z",fill:色});
            if(強調&&!縮小動画.matches){
                const 光=図形(画像,"circle",{r:2.8,fill:色});
                図形(光,"animateMotion",{path:道,dur:"2.6s",repeatCount:"indefinite",keyTimes:"0;0.72;1",keyPoints:"0;1;1",calcMode:"linear"});
                図形(光,"animate",{attributeName:"opacity",values:"1;1;0;0",keyTimes:"0;0.71;0.72;1",dur:"2.6s",repeatCount:"indefinite"});
            }
            if(線.候補か&&理由表示.checked){
                const 当たり=図形(画像,"path",{d:道,fill:"none",stroke:"transparent","stroke-width":5});
                当たり.style.pointerEvents="stroke";
                当たり.addEventListener("pointerenter",()=>{
                    詳細.textContent=線.理由??"条件や実行経路により、この値が届く場合があります。";
                    詳細.hidden=false;
                });
                当たり.addEventListener("pointerleave",()=>{詳細.hidden=true;});
            }
        }
        for(const 点 of 枠一覧.values()){
            if(!点?.本数)continue;
            図形(画像,"rect",{x:点.X,y:点.Y,width:点.幅,height:点.高さ,rx:2,fill:"none",stroke:"#597B72","stroke-width":.85,"data-flow-node":""});
        }
        return 余白行;
    }
    return {
        更新(比較,ファイル){
            if(側一覧[0]?.ビュー!==比較.a){
                切断();
                比較ビュー=比較;
                現在ファイル=ファイル;
                側一覧=[側を準備(比較.a,false),側を準備(比較.b,true)];
            }
            for(const 側 of 側一覧)解析を予約(側);
            予約();
        },
        切断,
        破棄(){
            切断();
            cancelAnimationFrame(フレーム);
            サイズ.disconnect();
            根.removeEventListener("scroll",予約,true);
            縮小動画.removeEventListener("change",予約);
            操作.remove();
        }
    };
}

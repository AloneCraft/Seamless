const SVG="http://www.w3.org/2000/svg";
const 設定キー="seamless.editor.data-flow";
const 点番号=点=>点.パス+":"+(点.元位置??点.開始)+":"+点.長さ;
const 有効な点=(点,文書)=>点.開始>=0&&点.開始+点.長さ<=文書.length;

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
export function データフロー表示(根,ホスト,参照,EditorView,版を得る){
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
    let 側一覧=[],現在ファイル,ホバー,フレーム=0;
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
        const 側={ビュー,下書き,画像,詳細,行先,線一覧:[],空応答:0,世代:0,幅:0,拡張:false,イベント:new AbortController()};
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
        const 編集側=側一覧.find(側=>側.ビュー.hasFocus);
        const 編集点=編集側&&接続点を探す(編集側.線一覧,編集側.ビュー.state.selection.main.head,編集側.ビュー.state.doc);
        const 対象=ホバー??(編集点?{側:編集側,点:編集点}:undefined);
        for(const 側 of 側一覧){
            解析を予約(側);
            const 点=対象&&(対象.側===側?対象.点:対応点(対象,側));
            側を描く(側,経路(側.線一覧,点));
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
            if(側.幅){側.幅=0;ビュー.contentDOM.style.paddingLeft="";}
            if(側.行余白){側.行余白=0;ビュー.contentDOM.style.removeProperty("--データフロー行余白");ビュー.requestMeasure();}
            return;
        }
        const 画面=ビュー.dom.getBoundingClientRect();
        const 余白端=ビュー.scrollDOM.querySelector(".cm-gutters")?.getBoundingClientRect().right??画面.left;
        const 収まる数=Math.max(1,Math.floor((画面.width-148)/8));
        const 最大列数=側.拡張?Math.max(収まる数,Math.floor((画面.width-24)/8)):Math.min(5,収まる数);
        const 表示線=線一覧.filter(線=>有効な点(線.元,文書)&&有効な点(線.先,文書));
        const 列終端=[];
        const 配置=new Map();
        const 近い線=[],離れた線=[];
        for(const 線 of 表示線){
            const 元行=文書.lineAt(線.元.開始+線.元.長さ-1).number;
            const 先行=文書.lineAt(線.先.開始).number;
            const 項目={線,元行,先行,上:Math.min(元行,先行),下:Math.max(元行,先行)};
            (先行===元行&&線.代入か||先行===元行+1&&!線.代入か?近い線:離れた線).push(項目);
        }
        離れた線.sort((a,b)=>a.上-b.上||a.下-b.下);
        for(const 項目 of 離れた線){
            let 列=列終端.findIndex(下=>下<項目.上);
            if(列<0)列=列終端.length;
            列終端[列]=項目.下;
            配置.set(項目,列);
        }
        const 注目列=new Set(離れた線.filter(項目=>注目.has(項目.線)).map(項目=>配置.get(項目)));
        const 列順=[...注目列,...列終端.keys()].filter((列,位置,一覧)=>一覧.indexOf(列)===位置);
        const 列位置=new Map(列順.map((列,位置)=>[列,位置]));
        const 出発数=new Map(),到着数=new Map();
        for(const 項目 of [...近い線,...離れた線]){
            const 列=列位置.get(配置.get(項目));
            if(列>=最大列数)continue;
            項目.出発段=出発数.get(項目.元行)??0;
            出発数.set(項目.元行,項目.出発段+1);
            if(列!==undefined){
                項目.到着段=到着数.get(項目.先行)??0;
                到着数.set(項目.先行,項目.到着段+1);
            }
        }
        let 行余白=0;
        for(const 行 of new Set([...出発数.keys(),...到着数.keys()])){
            行余白=Math.max(行余白,((出発数.get(行)??0)+(到着数.get(行)??0)-1)*5);
        }
        const 幅=Math.min(最大列数,列終端.length)*8;
        if(幅!==側.幅||行余白!==(側.行余白??0)){
            側.幅=幅;
            側.行余白=行余白;
            ビュー.contentDOM.style.paddingLeft=幅?幅+"px":"";
            ビュー.contentDOM.style.setProperty("--データフロー行余白",行余白+"px");
            ビュー.requestMeasure();
            予約();
            return;
        }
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
        let 超過=0;
        const 接続数=new Map();
        const 点座標=(点,元,段)=>{
            const 行=文書.lineAt(点.開始+(元?点.長さ-1:0));
            let 開始=Math.max(行.from,点.開始);
            let 末尾=Math.min(行.to,点.開始+点.長さ);
            if(点.配列要素か){
                const 括弧=文書.sliceString(開始,末尾).lastIndexOf("]");
                if(括弧>=0){開始+=括弧;末尾=開始+1;}
            }
            const 左=ビュー.coordsAtPos(開始,1),右=ビュー.coordsAtPos(末尾,-1);
            if(!左||!右)return null;
            const キー=点番号(点)+":"+段;
            const 番号=接続数.get(キー)??0;
            接続数.set(キー,番号+1);
            const ずれ=番号===0?0:(番号%2===1?1:-1)*Math.ceil(番号/2)*5;
            return {x:(左.left+右.right)/2-画面.left+ずれ,y:(段==="下"?左.bottom+1:左.top-1)-画面.top};
        };
        for(const 項目 of [...近い線,...離れた線]){
            const {線,元行,先行}=項目;
            const 強調=注目.has(線);
            const 列=列位置.get(配置.get(項目));
            if(列>=最大列数){超過++;continue;}
            const 下から受ける=線.代入か===true;
            const 元=点座標(線.元,true,"下"),先=点座標(線.先,false,下から受ける?"下":"上");
            if(!元||!先){
                const 外=元?線.先:線.元;
                if(強調&&(元||先))ボタン(外.元行+"行目へ",()=>移動(側,外));
                continue;
            }
            if((元.y<0||元.y>画面.height||先.y<0||先.y>画面.height)&&強調){
                const 外=元.y<0||元.y>画面.height?線.元:線.先;
                ボタン(外.元行+"行目へ",()=>移動(側,外));
            }
            const 元の折れ=元.y+3+項目.出発段*5;
            const 到着段=(項目.到着段??0)+(下から受ける?(出発数.get(先行)??0):0);
            const 先の折れ=先.y+(下から受ける?1:-1)*(3+到着段*5);
            const 色=線.参照か?"#70509a":"#247c70";
            const 道=ずれ=>{
                const x=元.x+ずれ,先x=先.x+ずれ;
                const 元折=元の折れ+ずれ,先折=先の折れ+ずれ;
                if(列===undefined)return "M"+x+" "+元.y+" V"+元折+" H"+先x+" V"+先.y;
                const 通路=余白端-画面.left+4+列*8+ずれ;
                return "M"+x+" "+元.y+" V"+元折+" H"+通路+" V"+先折+" H"+先x+" V"+先.y;
            };
            const 属性={fill:"none",stroke:色,"stroke-width":強調?1.9:1.2,opacity:強調?1:.8};
            if(線.候補か)属性["stroke-dasharray"]="4 3";
            for(const ずれ of 線.参照か?[-1.8,1.8]:[0]){
                図形(画像,"path",{d:道(ずれ),...属性});
            }
            const 根元=先.y+(下から受ける?5:-5);
            図形(画像,"path",{d:"M"+(先.x-3.4)+" "+根元+" H"+(先.x+3.4)+" L"+先.x+" "+先.y+" Z",fill:色});
            if(強調&&!縮小動画.matches){
                const 光=図形(画像,"circle",{r:2.8,fill:色});
                図形(光,"animateMotion",{path:道(0),dur:"2.6s",repeatCount:"indefinite",keyTimes:"0;0.72;1",keyPoints:"0;1;1",calcMode:"linear"});
                図形(光,"animate",{attributeName:"opacity",values:"1;1;0;0",keyTimes:"0;0.71;0.72;1",dur:"2.6s",repeatCount:"indefinite"});
            }
            if(線.候補か&&理由表示.checked){
                const 当たり=図形(画像,"path",{d:道(0),fill:"none",stroke:"transparent","stroke-width":5});
                当たり.style.pointerEvents="stroke";
                当たり.addEventListener("pointerenter",()=>{
                    詳細.textContent=線.理由??"条件や実行経路により、この値が届く場合があります。";
                    詳細.hidden=false;
                });
                当たり.addEventListener("pointerleave",()=>{詳細.hidden=true;});
            }
        }
        if(超過||側.拡張)ボタン(側.拡張?"余白を戻す":"ほか"+超過+"本",()=>{側.拡張=!側.拡張;予約();});
    }
    return {
        更新(比較,ファイル){
            if(側一覧[0]?.ビュー!==比較.a){
                切断();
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

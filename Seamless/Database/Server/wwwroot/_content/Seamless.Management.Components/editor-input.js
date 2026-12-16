const 対 = new Map([['{','}'],['(',')'],['[',']'],['"','"'],["'","'"],['<','>']]);
const 閉じ記号 = new Set(対.values());
const 編集 = (開始,終了,挿入,アンカー,ヘッド=アンカー) => ({開始,終了,挿入,アンカー,ヘッド});
const 行の先頭=(本文,位置)=>位置>0?本文.lastIndexOf('\n',位置-1)+1:0;

const 大文字=/\p{Lu}/u;
export function 名前の一致(名前,接頭辞) {
    if (名前===接頭辞) return 0;
    if (名前.startsWith(接頭辞)) return 1;
    const 小文字の接頭辞=接頭辞.toLowerCase();
    if (名前.toLowerCase().startsWith(小文字の接頭辞)) return 2;
    let 頭='',前='';
    for (const 文字 of 名前) {
        if (!前||前==='_'||大文字.test(文字)) 頭+=文字;
        前=文字;
    }
    let 次=0;
    for (const 文字 of 頭.toLowerCase()) {
        if (!小文字の接頭辞.startsWith(文字,次)) continue;
        次+=文字.length;
        if (次===小文字の接頭辞.length) return 3;
    }
    return Infinity;
}

export function 編集差分(元,次) {
    let 開始=0,終了=元.length,末尾=次.length;
    while (開始<終了 && 開始<末尾 && 元[開始]===次[開始]) 開始++;
    while (終了>開始 && 末尾>開始 && 元[終了-1]===次[末尾-1]) { 終了--;末尾--; }
    return {開始,終了,挿入:次.slice(開始,末尾)};
}

// 文字列やコメントでは対を増やさない。行をまたぐコメント、逐語文字列、raw文字列も追跡する。
function 字句状態(本文,位置) {
    let 状態='',raw=0;
    for (let i=0;i<位置;i++) {
        const 文字=本文[i],次=本文[i+1];
        if (状態==='//') { if (文字==='\n') 状態=''; continue; }
        if (状態==='/*') { if (文字==='*'&&次==='/') { 状態='';i++; } continue; }
        if (状態==='raw') {
            if (文字==='"'&&本文.startsWith('"'.repeat(raw),i)&&i+raw<=位置) { 状態='';i+=raw-1; }
            continue;
        }
        if (状態==='@"') {
            if (文字==='"') { if (次==='"'&&i+1<位置) i++; else 状態=''; }
            continue;
        }
        if (状態) {
            if (文字==='\\') i++;
            else if (文字===状態||文字==='\n') 状態='';
            continue;
        }
        if (文字==='/'&&(次==='/'||次==='*')&&i+1<位置) { 状態=文字+次;i++;continue; }
        if (文字==='"') {
            raw=0;
            while (i+raw<位置&&本文[i+raw]==='"') raw++;
            if (raw>=3) { 状態='raw';i+=raw-1; }
            else if (本文[i-1]==='@'||本文.slice(Math.max(0,i-2),i)==='@$') 状態='@"';
            else 状態='"';
        } else if (文字==="'") 状態="'";
    }
    return 状態;
}

export function 対の入力(文書,開始,終了,文字,種類='コード') {
    if (種類==='型'&&!['[',']','<','>','(',')'].includes(文字)) return null;
    const 閉じ=対.get(文字);
    if (!閉じ&&!閉じ記号.has(文字)) return null;
    // 通常欄は文字列、比較欄は CodeMirror の文書。識別子を打つたびに全文を作らない。
    const 本文=文書.toString();
    if (開始===終了&&本文[開始]===文字&&閉じ記号.has(文字)) {
        const 状態=字句状態(本文,開始);
        if (状態===文字||!状態&&!閉じ&&(文字!=='>'||種類==='型'||/\b(?:new|typeof|default|is|as)\s+[\w.:]+<[^<>]*$/u.test(本文.slice(0,開始))))
            return 編集(開始,開始,'',開始+1);
    }
    if (!閉じ||字句状態(本文,開始)) return null;
    if (文字==='<'&&種類!=='型'&&!/\b(?:new|typeof|default|is|as)\s+[\w.:]+$/u.test(本文.slice(0,開始))) return null;
    if (開始===終了&&/^[\p{ID_Continue}$]/u.test(本文.slice(開始))) return null;
    if (終了>開始) return 編集(開始,終了,文字+本文.slice(開始,終了)+閉じ,開始+1,終了+1);
    return {...編集(開始,終了,文字+閉じ,開始+1),対:{開き:文字,閉じ,位置:開始}};
}

export function 改行の入力(本文,開始,終了) {
    const 行頭=行の先頭(本文,開始);
    const 左=本文.slice(行頭,開始),字下げ=左.match(/^[\t ]*/u)[0];
    const 改行=本文.includes('\r\n')?'\r\n':'\n';
    const 状態=字句状態(本文,開始);
    if (状態==='raw'||状態==='@"') return null;
    const 前=左.trimEnd().at(-1);
    let 次=字下げ;
    if (!状態&&['{','(','['].includes(前)) 次+='    ';
    if (状態==='//'&&左.trimStart().startsWith('//')) 次+=左.trimStart().startsWith('///')?'/// ':'// ';
    if (状態==='/*') 次+=' * ';
    let 右=!状態&&終了<本文.length&&対.get(前)===本文[終了]?改行+字下げ:'';
    if (状態==='/*'&&!本文.slice(終了).includes('*/')) 右=改行+字下げ+' */';
    return 編集(開始,終了,改行+次+右,開始+改行.length+次.length);
}

export function 削除の入力(本文,位置,生成した対,字下げか) {
    if (生成した対&&本文[位置-1]===生成した対.開き&&本文[位置]===生成した対.閉じ)
        return 編集(位置-1,位置+1,'',位置-1);
    if (!字下げか) return null;
    const 行頭=行の先頭(本文,位置);
    const 左=本文.slice(行頭,位置);
    if (!/^[\t ]+$/u.test(左)) return null;
    const 空白数=左.length-左.lastIndexOf('\t')-1;
    const 数=空白数===0?1:(空白数%4||4);
    return 編集(位置-数,位置,'',位置-数);
}

function 行末空白を除く(値) {
    const 末尾=値.endsWith('\r')?値.length-1:値.length;
    let 開始=末尾;
    while (開始>0&&(値[開始-1]===' '||値[開始-1]==='\t')) 開始--;
    return 開始===末尾?値:値.slice(0,開始)+値.slice(末尾);
}

export function 行の操作(本文,開始,終了,種類) {
    const 左=行の先頭(本文,開始);
    const 改行位置=本文.indexOf('\n',Math.max(開始,終了-1));
    const 右=改行位置<0?本文.length:改行位置;
    const 範囲=本文.slice(左,右);
    const 行=範囲.split('\n');
    let 更新;
    switch (種類) {
        case '字下げ': 更新=行.map(値=>値.trim()?'    '+値:値);break;
        case '字下げ解除': 更新=行.map(値=>値.replace(/^(?:\t| {1,4})/u,''));break;
        case 'コメント':
            if (行.every(値=>!値.trim()||/^\s*\/\//u.test(値)))
                更新=行.map(値=>値.replace(/^(\s*)\/\/ ?/u,'$1'));
            else 更新=行.map(値=>値.trim()?値.replace(/^(\s*)/u,'$1// '):値);
            break;
        case '行末空白': 更新=行.map(行末空白を除く);break;
        default:return null;
    }
    const 挿入=更新.join('\n');
    if (挿入===範囲) return null;
    if (開始===終了) {
        const 変更位置=種類==='コメント'?左+範囲.search(/\S/u):左;
        const 位置=種類==='行末空白'?Math.min(開始,左+挿入.length)
            :開始<変更位置?開始:Math.max(変更位置,開始+挿入.length-範囲.length);
        return 編集(左,右,挿入,位置);
    }
    return 編集(左,右,挿入,左,左+挿入.length);
}

const ひな形=new Map([
    ['if',['if (条件)','条件']],['foreach',['foreach (var 行 in 集合)','集合']],
    ['while',['while (条件)','条件']],['switch',['switch (値)','値']],
    ['try',['try','']],['lambda',['項目 => 式','項目']]
]);

export function ひな形の展開(本文,開始,終了) {
    const 左=本文.slice(0,開始);
    let 位置=開始;
    let 名前=本文.slice(開始,終了);
    if (開始===終了) {
        名前=左.match(/[a-z]+$/u)?.[0]??'';
        位置-=名前.length;
    }
    const 候補=ひな形.get(名前);
    if (字句状態(本文,位置)) return null;
    if (開始===終了&&['if','foreach','return'].includes(名前)&&本文[位置-1]==='.') {
        const 式=本文.slice(行の先頭(本文,位置),位置-1).match(/^\s*((?:@?[\p{ID_Start}_][\p{ID_Continue}]*\.)*@?[\p{ID_Start}_][\p{ID_Continue}]*)$/u)?.[1];
        if (式) {
            const 式開始=位置-1-式.length;
            if (名前==='return') {
                const 文='return '+式+';';
                return 編集(式開始,終了,文,式開始+文.length);
            }
            const 置換=ひな形の展開(本文.slice(0,式開始)+名前+本文.slice(終了),式開始,式開始+名前.length);
            if (置換) {
                const 相対位置=置換.アンカー-式開始;
                const 挿入=置換.挿入.slice(0,相対位置)+式+置換.挿入.slice(置換.ヘッド-式開始);
                const カーソル=挿入.indexOf('\n')+1+本文.slice(行の先頭(本文,式開始),式開始).length+4;
                return 編集(式開始,終了,挿入,式開始+カーソル);
            }
        }
    }
    if (!候補) return null;
    const 字下げ=本文.slice(行の先頭(本文,位置),位置).match(/^[\t ]*/u)[0];
    const 改行=本文.includes('\r\n')?'\r\n':'\n';
    const [宣言,選択]=候補;
    let 挿入=宣言;
    if (名前!=='lambda') 挿入+=' {'+改行+字下げ+'    '+改行+字下げ+'}';
    if (名前==='try') 挿入+=' catch (Exception 例外) {'+改行+字下げ+'    throw;'+改行+字下げ+'}';
    if (名前==='switch') 挿入=挿入.replace(改行+字下げ+'    ',改行+字下げ+'    default:'+改行+字下げ+'        break;');
    const 選択開始=選択?位置+宣言.indexOf(選択):位置+宣言.length+2+改行.length+字下げ.length+4;
    return 編集(位置,終了,挿入,選択開始,選択開始+選択.length);
}

export function 編集キー(本文,開始,終了,キー) {
    switch (キー) {
        case 'Ctrl+]': return 行の操作(本文,開始,終了,'字下げ');
        case 'Ctrl+[': return 行の操作(本文,開始,終了,'字下げ解除');
        case 'Ctrl+/': return 行の操作(本文,開始,終了,'コメント');
        case 'Ctrl+Shift+F': return 行の操作(本文,開始,終了,'行末空白');
        case 'Ctrl+Alt+J': return ひな形の展開(本文,開始,終了);
        default: return null;
    }
}

export function 改行数(本文, 先頭 = 0, 末尾 = 本文.length) {
    let 件数 = 0;
    for (let 位置 = 本文.indexOf('\n', 先頭); 位置 >= 0 && 位置 < 末尾; 位置 = 本文.indexOf('\n', 位置 + 1)) 件数++;
    return 件数;
}

// 追跡中だけウィンドウを監視する。本文の更新や欄の破棄でも同じ手順で捕捉を解く。
export function 行ドラッグを捕捉(欄, pointerId, 終了時) {
    const 窓 = 欄.ownerDocument.defaultView;
    const 終了 = () => {
        窓.removeEventListener('blur', 終了);
        欄.removeEventListener('pointerup', 解放);
        欄.removeEventListener('pointercancel', 解放);
        欄.removeEventListener('lostpointercapture', 解放);
        終了時();
        if (欄.hasPointerCapture(pointerId)) 欄.releasePointerCapture(pointerId);
    };
    const 解放 = イベント => { if (イベント.pointerId === pointerId) 終了(); };
    欄.setPointerCapture(pointerId);
    欄.addEventListener('pointerup', 解放);
    欄.addEventListener('pointercancel', 解放);
    欄.addEventListener('lostpointercapture', 解放);
    窓.addEventListener('blur', 終了);
    return 終了;
}

export function 行選択を開始(本文, 表示行数, 起点) {
    // 起点は固定し、もう一方の端だけを前回の行から移動する。全行の位置は保持しない。
    let 現在行 = 起点 < 表示行数 / 2 ? 0 : 表示行数 - 1;
    let 位置 = 現在行 === 0 ? 0 : 本文.lastIndexOf('\n') + 1;
    const 行まで移動 = 行 => {
        while (現在行 < 行) {
            位置 = 本文.indexOf('\n', 位置) + 1;
            現在行++;
        }
        while (現在行 > 行) {
            現在行--;
            位置 = 現在行 === 0 ? 0 : 本文.lastIndexOf('\n', 位置 - 2) + 1;
        }
        return 位置;
    };
    const 先頭 = 行まで移動(起点);
    const 次行 = 起点 + 1 < 表示行数 ? 行まで移動(起点 + 1) : undefined;
    const 行頭 = 行 => {
        if (行 === 起点) return 先頭;
        if (行 === 起点 + 1) return 次行;
        return 行 < 表示行数 ? 行まで移動(行) : undefined;
    };
    return 行 => 行全体の選択(起点, 行, 行頭, 本文.length);
}

export function 行全体の選択(起点,終点,行頭,本文末尾) {
    const 開始=行頭(Math.min(起点,終点));
    const 終了=行頭(Math.max(起点,終点)+1)??本文末尾;
    return {開始,終了,逆順:終点<起点};
}

export function 候補の編集(文書,候補,文字,明示か) {
    const {開始,終了,名前,種類,位置}=候補;
    if (開始===位置&&!明示か&&文字!==')'&&文字!=='.') return null;
    if (文字==='('&&!['Method','NamedType'].includes(種類)) return null;
    if (文字==='.'&&['Method','Event'].includes(種類)) return null;
    if (!/^[+\-*/%&|^<>.,;():\[\]]$/u.test(文字)) return null;
    if (/^[+\-*/%&|^<>]$/u.test(文字)&&!['Property','Field'].includes(種類)) return null;
    if (種類==='NamedArgument') return 文字===':'?編集(開始,終了,名前,開始+名前.length):null;
    const 本文=文書.toString();
    if (文字==='>'&&本文[位置-1]==='=') return null;
    const 既存=本文[終了]===文字&&(文字==='('||文字===')'||文字===']');
    const 挿入=名前+(既存?'':文字==='('?'()':文字);
    const 結果=編集(開始,終了,挿入,開始+名前.length+1);
    if (文字==='('&&!既存) 結果.対={開き:'(',閉じ:')',位置:開始+名前.length};
    return 結果;
}

// 離脱時は未確定の本文を送らない。終了通知が欠けた場合は、復帰後の通常入力で同期と補完を再開する。
export function 入力の変換を監視(入力, 開始時, 終了時) {
    let 状態 = '通常';
    const 開始 = () => { 状態 = '変換中'; 開始時(); };
    const 終了 = event => { 状態 = '通常'; 終了時(event); };
    const 離脱 = () => { if (状態 === '変換中') 状態 = '中断'; };
    const 再入力 = event => {
        if (状態 === '中断' && !event.isComposing && event.inputType && !event.inputType.includes('Composition') &&
            入力.ownerDocument.activeElement === 入力) 状態 = '通常';
    };
    入力.addEventListener('compositionstart', 開始);
    入力.addEventListener('compositionend', 終了);
    入力.addEventListener('blur', 離脱);
    入力.addEventListener('input', 再入力, true);
    return {
        get 変換中() { return 状態 !== '通常'; },
        dispose() {
            入力.removeEventListener('compositionstart', 開始);
            入力.removeEventListener('compositionend', 終了);
            入力.removeEventListener('blur', 離脱);
            入力.removeEventListener('input', 再入力, true);
        }
    };
}

export function 入力欄の対(入力,IME,種類='コード') {
    let 生成した対=null;
    let 最終値=入力.value;
    const Undo=[],Redo=[];
    const 更新時=イベント=>{
        const 値=入力.value;
        if (イベント.inputType==='historyUndo'||イベント.inputType==='historyRedo') {
            const 戻すか=イベント.inputType==='historyUndo';
            const 履歴=戻すか?Undo:Redo;
            const 記録=履歴.at(-1);
            if (記録&&(戻すか?記録.前:記録.後)===値&&(戻すか?記録.後:記録.前)===最終値) {
                履歴.pop();(戻すか?Redo:Undo).push(記録);
                const 選択=戻すか?記録.元選択:記録.次選択;
                入力.setSelectionRange(選択.開始,選択.終了,選択.向き);
                生成した対=戻すか?記録.元の対:記録.次の対;
                最終値=値;
                return;
            }
        } else if (イベント.inputType!=='insertReplacementText') Redo.length=0;
        if (値!==最終値) 生成した対=null;
        最終値=値;
    };
    入力.addEventListener('input',更新時,true);
    const 選択=()=>({開始:入力.selectionStart,終了:入力.selectionEnd,向き:入力.selectionDirection});
    const 適用=(変更,元イベント,通知か=true)=>{
        const 前=入力.value,元選択=選択(),元の対=生成した対;
        if (!入力欄に適用(入力,変更,元イベント,通知か)) return false;
        生成した対=変更.対??null;
        if (前!==入力.value&&前.length+入力.value.length<=131072) {
            Undo.push({前,後:入力.value,元選択,次選択:選択(),元の対,次の対:生成した対});
            if (Undo.length>16) Undo.shift();
            Redo.length=0;
        }
        最終値=入力.value;
        return true;
    };
    const 入力前時=イベント=>{
        if (イベント.defaultPrevented||!イベント.cancelable||IME.変換中||イベント.isComposing) return;
        const 開始=入力.selectionStart,終了=入力.selectionEnd;
        let 変更;
        if (イベント.inputType==='insertText'&&イベント.data?.length===1)
            変更=対の入力(入力.value,開始,終了,イベント.data,種類);
        else if (開始===終了&&イベント.inputType==='deleteContentBackward')
            変更=削除の入力(入力.value,開始,生成した対?.位置===開始-1?生成した対:null,種類==='コード');
        else if (種類==='コード'&&['insertLineBreak','insertParagraph'].includes(イベント.inputType))
            変更=改行の入力(入力.value,開始,終了);
        if (変更&&適用(変更,イベント)) イベント.preventDefault();
    };
    const キー時=イベント=>{
        if (種類!=='コード'||イベント.defaultPrevented||IME.変換中||イベント.isComposing||イベント.keyCode===229||!イベント.ctrlKey||イベント.metaKey) return;
        const キー='Ctrl+'+(イベント.shiftKey?'Shift+':'')+(イベント.altKey?'Alt+':'')+イベント.key.toUpperCase();
        const 変更=編集キー(入力.value,入力.selectionStart,入力.selectionEnd,キー);
        if (変更&&適用(変更,イベント)) {イベント.preventDefault();イベント.stopPropagation();}
    };
    入力.addEventListener('beforeinput',入力前時);
    入力.addEventListener('keydown',キー時);
    return {適用,dispose(){
        入力.removeEventListener('input',更新時,true);
        入力.removeEventListener('beforeinput',入力前時);
        入力.removeEventListener('keydown',キー時);
    }};
}

// JSON文字列のUTF-8バイト数を、送信用の文字列やバイト配列を作らずに数える。
export function 文字列容量(値, 残り) {
    if (値 === null) return 4;
    let 容量 = 値.length + 2;
    for (let i = 0; i < 値.length && 容量 <= 残り; i++) {
        const 符号 = 値.charCodeAt(i);
        if (符号 === 34 || 符号 === 92) 容量++;
        else if (符号 < 32) 容量 += [8, 9, 10, 12, 13].includes(符号) ? 1 : 5;
        else if (符号 >= 0xd800 && 符号 <= 0xdfff) {
            if (値.codePointAt(i) > 0xffff) { 容量 += 2; i++; }
            else 容量 += 5;
        } else if (符号 >= 128) 容量 += 符号 < 2048 ? 1 : 2;
    }
    return 容量;
}

// 呼出名・識別子・イベント情報などの通信枠に1 KiBを確保する。
export const 本文容量上限 = 最大容量 => 最大容量 == null ? Infinity : Number(最大容量) - 1024;

export function 入力上限超過か(対象, 本文, 上限 = 本文容量上限(対象.dataset.maxBytes), 開始 = 対象.selectionStart, 終了 = 対象.selectionEnd) {
    const 文字上限 = 対象.maxLength;
    if (文字上限 < 0 && 上限 === Infinity) return false;
    const 残る長さ = 対象.textLength - 終了 + 開始;
    const 最大長 = 残る長さ + 本文.length;
    if ((文字上限 < 0 || 最大長 <= 文字上限) && 最大長 * 6 + 2 <= 上限) return false;
    const 挿入 = 本文.includes('\r') ? 本文.replace(/\r\n?/g, '\n') : 本文;
    const 長さ = 残る長さ + 挿入.length;
    if (文字上限 >= 0 && 長さ > 文字上限) return true;
    if (長さ + 2 > 上限) return true;
    const 元 = 対象.value;
    const 前 = 元.slice(0, 開始), 後 = 元.slice(終了);
    // 境界でサロゲートペアが成立し得る場合だけ、連結した文字列で判定する。
    if (/[\ud800-\udbff]$/.test(前) || /^[\udc00-\udfff]/.test(後))
        return 文字列容量(前 + 挿入 + 後, 上限) > 上限;
    // 各区間の容量に含まれる二重引用符を一組だけ数える。
    let 残り = 上限 - 文字列容量(挿入, 上限);
    if (残り < 0) return true;
    残り -= 文字列容量(前, 残り + 2) - 2;
    return 残り < 0 || 文字列容量(後, 残り + 2) - 2 > 残り;
}

// ネイティブUndoへ登録し、確定後の選択範囲を持つ入力通知を一度だけ送る。
export function 入力欄に適用(入力,変更,元イベント=null,通知か=true) {
    if (入力.disabled||入力.readOnly||入力.ownerDocument.activeElement!==入力) return false;
    const {開始,終了,挿入,アンカー,ヘッド=アンカー}=変更;
    if (開始===終了&&!挿入) { 入力.setSelectionRange(アンカー,ヘッド);return true; }
    if (入力上限超過か(入力,挿入,本文容量上限(入力.dataset.maxBytes),開始,終了)) {
        // 変換を断った後に、元のキーだけがブラウザーの既定動作で挿入されないようにする。
        元イベント?.preventDefault();
        入力.dispatchEvent(new Event('seamless-input-limit'));
        return false;
    }
    const 文書=入力.ownerDocument;
    const 選択開始=入力.selectionStart,選択終了=入力.selectionEnd,向き=入力.selectionDirection;
    const 通知を保留=イベント=>イベント.stopImmediatePropagation();
    入力.addEventListener('input',通知を保留,true);
    try {
        入力.setSelectionRange(開始,終了);
        if (!文書.execCommand(挿入?'insertText':'delete',false,挿入)) {
            入力.setSelectionRange(選択開始,選択終了,向き);
            return false;
        }
    } finally {
        入力.removeEventListener('input',通知を保留,true);
    }
    入力.setSelectionRange(アンカー,ヘッド);
    if (通知か) 入力.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertReplacementText',data:元イベント?.data??null}));
    return true;
}

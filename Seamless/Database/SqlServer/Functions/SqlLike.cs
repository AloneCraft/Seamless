using System.Globalization;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// LIKE の型合わせ。% は任意の長さ、_ は1文字、[abc] [a-c] [^abc] は文字の集まり、ESCAPE の文字の直後は普通の文字。
/// 文字の一致は照合順序に従う。LIKE 演算子と PATINDEX が使う。
/// 絵文字など、符号の単位を2つ使う文字は、_SC の付く照合順序と版140の照合順序では1文字、ほかでは2文字と数える(SQL Server 2025 で確かめた)。
/// 別の文字として書いた濁点やアクセントは、番号で比べる照合順序のほかでは、前の文字と合わせて1文字と数える。
/// そのため e とアクセントの2文字は、_ に合い、e_ と %e% に合わない。e% には、版100からの照合順序でだけ合う(SQL Server 2025 で確かめた)。
/// </summary>
/// <remarks>
/// 本物は、版ごとの表に無い文字を、無い文字と同じに扱う。SQL_ で始まる物など、番号の付かない版では絵文字も無い文字になる。ここでは、どの文字も無い文字にはしない。
/// タイ語、アラビア語、インドの文字に付く記号は、本物では別の1文字と数える物が多い。ここでは前の文字に付ける。
/// PATINDEX の位置は、本物の _SC では絵文字を1と数える。ここでは LEN や SUBSTRING と同じく、いつも2と数える。
/// </remarks>
public static class SqlLike{
    private readonly record struct Token(char Kind,string Value,bool Negated);
    /// <summary>varchar と char の LIKE。value 全体が pattern に合うか。どちらかが NULL なら NULL。合った後ろに余った value の空白は無視する。</summary>
    public static bool? IsMatch(string? value,string? pattern,SqlCollation collation,char? escape=null){
        if(value is null||pattern is null){
            return null;
        }
        var tokens=Parse(pattern,escape,collation);
        var elements=TextElements(value,collation);
        return Matches(elements,0,tokens,collation,allowsTrailingSpaces:true)||escape is null&&MatchesPrefixBeforeMarks(elements,tokens,collation);
    }
    /// <summary>Unicode の LIKE。値の末尾空白も照合し、値やパターンが NULL なら NULL を返す。</summary>
    public static bool? IsUnicodeMatch(string? value,string? pattern,SqlCollation collation,char? escape=null){
        if(value is null||pattern is null){return null;}
        var tokens=Parse(pattern,escape,collation);
        var elements=TextElements(value,collation);
        return Matches(elements,0,tokens,collation)||escape is null&&MatchesPrefixBeforeMarks(elements,tokens,collation);
    }
    /// <summary>pattern が value の中で最初に合う位置(1始まり)。合わなければ 0。PATINDEX の本体。</summary>
    internal static int FirstMatch(string value,string pattern,SqlCollation collation){
        var tokens=Parse(pattern,null,collation);
        var elements=TextElements(value,collation);
        // 先頭の % は「どこから始まってもよい」の意味なので外し、始まりの位置を1つずつ試す。
        var leading=0;
        while(leading<tokens.Count&&tokens[leading].Kind=='%'){
            leading++;
        }
        if(leading==0){
            if(Matches(elements,0,tokens,collation)||MatchesPrefixBeforeMarks(elements,tokens,collation)){
                return 1;
            }
            return 0;
        }
        var rest=tokens.GetRange(leading,tokens.Count-leading);
        if(rest.Count==0){
            return 1;
        }
        var position=1;
        for(var start=0;start<elements.Count;start++){
            if(MatchesPrefix(elements,start,rest,collation)){
                return position;
            }
            position+=elements[start].Length;
        }
        return 0;
    }
    private static List<Token> Parse(string pattern,char? escape,SqlCollation collation){
        var tokens=new List<Token>();
        for(var i=LeadingMarks(pattern,collation);i<pattern.Length;i++){
            var c=pattern[i];
            if(escape is char escaped&&c==escaped){
                if(i+1>=pattern.Length){
                    throw new SqlFunctionException("The escape character in a LIKE pattern must be followed by a character.",8179);
                }
                var literal=ElementLength(pattern,++i,collation);
                tokens.Add(new('L',pattern.Substring(i,literal),false));
                i+=literal-1;
                continue;
            }
            if(c=='%'){
                tokens.Add(new('%',"",false));
                i+=MarksLength(pattern,i+1,collation);
                continue;
            }
            if(c=='_'){
                tokens.Add(new('_',"",false));
                i+=MarksLength(pattern,i+1,collation);
                continue;
            }
            if(c=='['){
                var searchFrom=i+2;
                if(searchFrom>pattern.Length){
                    searchFrom=pattern.Length;
                }
                var close=pattern.IndexOf(']',searchFrom);
                if(close<0){
                    tokens.Add(new('L',"[",false));
                    continue;
                }
                var body=pattern.Substring(i+1,close-i-1);
                var negated=body.StartsWith('^');
                if(negated){
                    body=body[1..];
                }
                tokens.Add(new('S',body,negated));
                i=close+MarksLength(pattern,close+1,collation);
                continue;
            }
            var length=ElementLength(pattern,i,collation);
            tokens.Add(new('L',pattern.Substring(i,length),false));
            i+=length-1;
        }
        return tokens;
    }
    private static List<string> TextElements(string text,SqlCollation collation){
        var list=new List<string>();
        for(var i=LeadingMarks(text,collation);i<text.Length;i+=list[^1].Length){
            list.Add(text.Substring(i,ElementLength(text,i,collation)));
        }
        return list;
    }
    // index から始まる1文字の長さ。濁点のように前の文字に付く文字は、番号で比べる照合順序でなければ前の文字に含める。
    private static int ElementLength(string text,int index,SqlCollation collation){
        var length=BaseLength(text,index,collation);
        return length+MarksLength(text,index+length,collation);
    }
    private static int BaseLength(string text,int index,SqlCollation collation)=>
        collation.KeepsSurrogatePairs&&index+1<text.Length&&char.IsSurrogatePair(text[index],text[index+1])||collation.CountsVariationSelectors&&IsVariationSelector(text,index)?2:1;
    // index から続く、前の文字に付く文字(濁点、アクセント、半角の濁点など)の長さ。型の % _ [ ] の直後にある物も、前に付くだけで、何も探さない。
    private static int MarksLength(string text,int index,SqlCollation collation){
        if(collation.IsBinary){return 0;}
        var end=index;
        while(end<text.Length){
            if(IsVariationSelector(text,end)){
                if(collation.CountsVariationSelectors){break;}
                end+=2;
            }else if(text[end] is '\u200C' or '\u200D' or '\u302E' or '\u302F' or '\uFF9E' or '\uFF9F'
                ||char.GetUnicodeCategory(text[end]) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark){
                end++;
            }else{break;}
        }
        return end-index;
    }
    // 漢字の形を選ぶ印(U+E0100〜U+E01EF)。符号の単位を2つ使う。
    private static bool IsVariationSelector(string text,int index)=>index+1<text.Length&&text[index]=='\uDB40'&&text[index+1] is>='\uDD00' and<='\uDDEF';
    // アクセントを区別しない照合順序では、先頭にあって付く相手の無い物は、無い文字と同じ。
    private static int LeadingMarks(string text,SqlCollation collation)=>collation.Options.HasFlag(CompareOptions.IgnoreNonSpace)?MarksLength(text,0,collation):0;
    // 版100からの照合順序は、普通の文字の後ろに % を1つだけ書いた形(e% など)のとき、最後の文字に付く文字を余りとみなす。ESCAPE を書いた形は除く。
    private static bool MatchesPrefixBeforeMarks(List<string> elements,List<Token> tokens,SqlCollation collation){
        var last=tokens.Count-2;
        if(!collation.SplitsMarksAfterPrefix||last<0||elements.Count<=last||tokens[^1].Kind!='%'){return false;}
        for(var i=0;i<=last;i++){
            if(tokens[i].Kind!='L'||i<last&&!Same(elements[i],tokens[i].Value,collation)){return false;}
        }
        // 最後の文字は、照合順序が区別しない大文字と小文字、全角と半角の違いも許さない。かなの種類と幅の違いは許す。
        var letter=elements[last][..BaseLength(elements[last],0,collation)];
        var expected=tokens[last].Value;
        return letter==expected||letter[0] is>='\u3041' and<='\u30FF' or>='\uFF66' and<='\uFF9D'&&Same(letter,expected,collation);
    }
    private static bool InSet(Token token,string character,SqlCollation collation){
        var body=token.Value;
        var matched=false;
        for(var i=0;i<body.Length&&!matched;){
            var first=body.Substring(i,ElementLength(body,i,collation));
            i+=first.Length;
            if(i+1<body.Length&&body[i]=='-'){
                var last=body.Substring(i+1,ElementLength(body,i+1,collation));
                i+=1+last.Length;
                matched=collation.Compare(character,first)>=0&&collation.Compare(character,last)<=0;
            }else{
                matched=Same(character,first,collation);
            }
        }
        return matched!=token.Negated;
    }
    // 絵文字を2つに分けた片方は、照合順序の表に無いので、番号で比べる。
    private static bool Same(string element,string expected,SqlCollation collation)=>
        element.Length==1&&char.IsSurrogate(element[0])||expected.Length==1&&char.IsSurrogate(expected[0])?element==expected:collation.Compare(element,expected)==0;
    private static bool Step(Token token,string element,SqlCollation collation)=>token.Kind switch{
        '_'=>true,
        'L'=>Same(element,token.Value,collation),
        'S'=>InSet(token,element,collation),
        _=>false
    };
    // 位置ごとに「型のどこまで合ったか」の集合を進める(後戻りしない)。
    private static HashSet<int> Advance(HashSet<int> states,List<Token> tokens,string element,SqlCollation collation){
        var next=new HashSet<int>();
        foreach(var state in states){
            if(state>=tokens.Count){
                continue;
            }
            var token=tokens[state];
            if(token.Kind=='%'){
                next.Add(state);
                continue;
            }
            if(Step(token,element,collation)){
                next.Add(state+1);
            }
        }
        Expand(next,tokens);
        return next;
    }
    private static void Expand(HashSet<int> states,List<Token> tokens){
        var queue=new Queue<int>(states);
        while(queue.Count>0){
            var state=queue.Dequeue();
            if(state<tokens.Count&&tokens[state].Kind=='%'&&states.Add(state+1)){
                queue.Enqueue(state+1);
            }
        }
    }
    private static bool Matches(List<string> elements,int start,List<Token> tokens,SqlCollation collation,bool allowsTrailingSpaces=false){
        var states=new HashSet<int>{0};
        Expand(states,tokens);
        var end=elements.Count;
        while(allowsTrailingSpaces&&end>start&&elements[end-1]==" "){end--;}
        for(var i=start;i<elements.Count;i++){
            if(allowsTrailingSpaces&&i>=end&&states.Contains(tokens.Count)){return true;}
            states=Advance(states,tokens,elements[i],collation);
            if(states.Count==0){
                return false;
            }
        }
        return states.Contains(tokens.Count);
    }
    // start から始まる部分が型の全体に合う区間を持つか(末尾は自由)。
    private static bool MatchesPrefix(List<string> elements,int start,List<Token> tokens,SqlCollation collation){
        var states=new HashSet<int>{0};
        Expand(states,tokens);
        if(states.Contains(tokens.Count)){
            return true;
        }
        for(var i=start;i<elements.Count;i++){
            states=Advance(states,tokens,elements[i],collation);
            if(states.Count==0){
                return false;
            }
            if(states.Contains(tokens.Count)){
                return true;
            }
        }
        return false;
    }
}

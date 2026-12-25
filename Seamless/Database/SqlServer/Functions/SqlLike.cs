using System.Globalization;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>
/// LIKE の型合わせ。% は任意の長さ、_ は1文字、[abc] [a-c] [^abc] は文字の集まり、ESCAPE の文字の直後は普通の文字。
/// 文字の一致は照合順序に従う。LIKE 演算子と PATINDEX が使う。
/// 絵文字など、符号の単位を2つ使う文字は、_SC の付く照合順序と版140の照合順序では1文字、ほかでは2文字と数える(SQL Server 2025 で確かめた)。
/// </summary>
/// <remarks>
/// 本物は、版ごとの表に無い文字を、無い文字と同じに扱う。SQL_ で始まる物など、番号の付かない版では絵文字も無い文字になる。ここでは、どの文字も無い文字にはしない。
/// 本物は、型の % _ [ ] の直後にある、濁点などの結合文字を、無い文字とみなす。ここでは、文字として比べる。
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
        return Matches(TextElements(value,collation),0,tokens,collation,allowsTrailingSpaces:true);
    }
    /// <summary>Unicode の LIKE。値の末尾空白も照合し、値やパターンが NULL なら NULL を返す。</summary>
    public static bool? IsUnicodeMatch(string? value,string? pattern,SqlCollation collation,char? escape=null){
        if(value is null||pattern is null){return null;}
        var elements=TextElements(value,collation);
        var tokens=Parse(pattern,escape,collation);
        return Matches(elements,0,tokens,collation)||escape is null&&collation.SplitsLastCharacter&&StartsWithinCharacter(elements,tokens,collation);
    }
    // 'か%' は、か と結合文字の濁点で書いた が にも合う。'か%%' '[か]%' と、ESCAPE のある型は合わない。切れる所の文字だけは、大文字と小文字も同じでなければ合わない(SQL Server 2025 で確かめた)。
    private static bool StartsWithinCharacter(List<string> elements,List<Token> tokens,SqlCollation collation){
        var last=tokens.Count-2;
        if(last<0||elements.Count<=last||tokens[^1].Kind!='%'){return false;}
        for(var i=0;i<last;i++){
            if(tokens[i].Kind!='L'||!Same(elements[i],tokens[i].Value,collation)){return false;}
        }
        var element=elements[last];
        var length=char.IsHighSurrogate(element[0])&&element.Length>1?2:1;
        return tokens[last].Kind=='L'&&element.Length>length&&collation.SameLetter(element[..length],tokens[last].Value);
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
            if(Matches(elements,0,tokens,collation)||collation.SplitsLastCharacter&&StartsWithinCharacter(elements,tokens,collation)){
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
        for(var i=0;i<pattern.Length;i++){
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
                continue;
            }
            if(c=='_'){
                tokens.Add(new('_',"",false));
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
                i=close;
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
        for(var i=0;i<text.Length;i+=list[^1].Length){
            list.Add(text.Substring(i,ElementLength(text,i,collation)));
        }
        return list;
    }
    // index から始まる1文字の長さ。濁点のように前の文字に付く文字は、番号で比べる照合順序でなければ前の文字に含める。
    private static int ElementLength(string text,int index,SqlCollation collation){
        var paired=index+1<text.Length&&char.IsSurrogatePair(text[index],text[index+1]);
        if(paired&&!collation.KeepsSurrogatePairs){return 1;}
        if(collation.IsBinary){return paired?2:1;}
        // 改行の2文字は、.NET では1つにまとまるが、SQL Server では2文字。
        return text[index]=='\r'?1:StringInfo.GetNextTextElementLength(text,index);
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

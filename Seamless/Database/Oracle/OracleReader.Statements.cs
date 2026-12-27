using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Oracle;

/// <summary>引数か戻り値の、目録にある型。</summary>
/// <param name="Type">桁や長さを書いていなければ、その所が空。</param>
internal sealed record OracleArgument(string Name,OracleColumnType Type);
/// <summary>呼び出す側から見た関数。</summary>
/// <param name="Parameters">引数の、受け取れる値の形。</param>
internal sealed record OracleSignature(string Name,OracleValue[] Parameters,OracleValue Returns){
    /// <summary>手続きの、定義に書いた引数。</summary>
    internal OraclePlParameter[] Parts{get;init;}=[];
    /// <summary>表へ書き込む手続きか。</summary>
    internal bool Writes{get;init;}
    /// <summary>取引を確定するか、取り消す手続きか。</summary>
    internal bool Commits{get;init;}
    /// <summary>番号の無い、自分で作った例外が、外へ出ることがあるか。</summary>
    internal bool Raises{get;init;}
}

/// <summary>PL/SQL の文を、同じ動きになる T-SQL へ直す。</summary>
internal sealed partial class OracleReader{
    private const string result="@seamless_result";
    private const string found="@seamless_found";
    /// <summary>変数。</summary>
    /// <param name="Sql">T-SQL の側の名前。</param>
    /// <param name="Parameter">引数か。</param>
    private sealed record Slot(string Name,string Sql,OracleColumnType Type,bool Required=false,bool Parameter=false);
    /// <summary>実行する文の並びと、終わった後に進む所。</summary>
    /// <param name="Names">この並びから見える変数。</param>
    /// <param name="Handlers">この並びで起きた例外の受け止め。</param>
    private sealed record Frame(OraclePlStatement[] Statements,int At,ImmutableDictionary<string,Slot> Names,OracleHandler[] Handlers,Frame? Next);
    // 分かれた枝が、元の流れへ戻る所。
    private static readonly Frame join=new([],0,ImmutableDictionary<string,Slot>.Empty,[],null);
    private static readonly object nothing=new();
    private const int longest=200_000;
    private StringBuilder lines=new();
    private ImmutableDictionary<string,Slot> names=ImmutableDictionary<string,Slot>.Empty;
    // 今の所で、変数に入っている値の形。書いていない変数は NULL である。
    private ImmutableDictionary<string,OracleValue> state=ImmutableDictionary<string,OracleValue>.Empty;
    // 桁や長さを書かない変数に、どこかで入る値を全部持てる形。
    private readonly Dictionary<string,OracleValue> widest=new(StringComparer.Ordinal);
    private readonly Dictionary<object,string> given=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> taken=new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<int,Slot> declared=[];
    private readonly HashSet<string> read=new(StringComparer.Ordinal);
    // カーソルの列や、呼び出す手続きの引数を受け取る変数の形。
    private readonly Dictionary<string,OracleValue> shapes=new(StringComparer.Ordinal);
    // PL/SQL の文を訳しているか。
    private bool procedural;
    private void Line(string text)=>this.lines.Append(text).Append('\n');
    [GeneratedRegex(@"\A[\p{L}_][\p{L}\p{Nd}_$]*\z",RegexOptions.CultureInvariant)]private static partial Regex Writable();
    internal static string Variable(string name)=>Writable().IsMatch(name)&&!name.StartsWith("seamless_",StringComparison.OrdinalIgnoreCase)?"@"+name:throw Refuse($"変数の名前 {name} は、そのまま使えません。");
    private static string Key(params ReadOnlySpan<string> parts)=>string.Join('\0',parts);

    // ---- 型 ----
    /// <summary>桁や長さが決まっていない型か。入る値から決める。</summary>
    private static bool IsOpen(OracleColumnType type)=>type.Name switch{
        "NUMBER"=>type.Precision is null,
        "VARCHAR2" or "NVARCHAR2"=>type is{Bytes:0,Characters:0},
        _=>false
    };
    /// <summary>桁を書かない数。整数の数(INTEGER)でなければ、整数19桁と小数19桁を持つ。</summary>
    private static OracleValue Unsized(bool whole)=>new("",OracleKind.Number,"decimal"){Precision=38,Scale=whole?0:half,Written=38,IsUnsized=true};
    private static readonly OracleValue binary=new("",OracleKind.Number,"int"){Precision=10,Written=10,IsBinary=true};
    /// <summary>変数の型の、値の形。</summary>
    private static OracleValue Declared(OracleColumnType type)=>type.Name switch{
        "PLS_INTEGER"=>binary,
        "NUMBER" when type.Precision is null=>Unsized(type.Scale==0),
        "NUMBER" when type.Scale<0=>throw Refuse($"型 {type} の変数は、まだ変換できません。"),
        "VARCHAR2" or "NVARCHAR2" when IsOpen(type)=>new("",OracleKind.Text,"nvarchar"){National=type.Name=="NVARCHAR2",IsWide=type.Name=="VARCHAR2"},
        // 1文字だけなら、後ろに埋める空白が無い。
        "CHAR" or "NCHAR" when type.Characters==1||type is{CountsBytes:true,Bytes:1}=>new("",OracleKind.Text,"nvarchar"){Length=1,IsChar=true,National=type.Name=="NCHAR",IsWide=type.Name=="CHAR"},
        "CHAR" or "NCHAR"=>throw Refuse($"型 {type} の変数は、後ろに埋める空白の数が決まらないことがあるため、まだ変換できません。"),
        "CLOB" or "NCLOB" or "BLOB"=>throw Refuse($"型 {type} の変数は、まだ変換できません。"),
        _=>Shape(type)
    };
    /// <summary>値の形を、目録の型にする。</summary>
    internal static DatabaseType Type(OracleValue shape){
        if(shape.SqlType=="decimal"){return SqlServerTypeMapper.Map("decimal",true,(short)(shape.Precision<10?5:shape.Precision<20?9:shape.Precision<29?13:17),(byte)shape.Precision,(byte)shape.Scale);}
        var type=shape.Kind switch{
            OracleKind.Number=>new OracleColumnType("NUMBER",22,shape.SqlType switch{"smallint"=>4,"int"=>9,_=>18},0),
            OracleKind.Text=>shape.Length is >0 and <=4000 and var length?new("NVARCHAR2",0,Characters:length):new("NCLOB"),
            OracleKind.Boolean=>new("BOOLEAN"),
            OracleKind.Date=>new("DATE"),
            OracleKind.Timestamp=>new($"TIMESTAMP({Text(shape.Scale)})"),
            _=>throw Refuse("この種類の値は、引数と戻り値に使えません。")
        };
        return OracleTypes.Map(type,true,out var reason,out _)??throw Refuse($"型 {type}: {reason}");
    }

    // ---- 入口 ----
    /// <summary>関数を、CREATE から始まる T-SQL にする。</summary>
    /// <param name="returns">戻り値の型。</param>
    internal (string Definition,OracleSignature Signature) Function(string name,string text,OracleArgument[] parameters,OracleColumnType returns){
        var source=OracleSyntaxTree.Function(text);
        if(source.Parameters.Length!=parameters.Length){throw Refuse("引数の数が、目録と違います。");}
        if(source.Parameters.FirstOrDefault(static parameter=>parameter.Mode!="IN") is{} output){throw Refuse($"関数の引数 {output.Name} が、値を返します(OUT)。");}
        if(source.Parameters.Any(static parameter=>parameter.Default is not null)){this.Notes["PARAMETER_DEFAULT"]="引数の既定値を取り込みません。呼ぶときは、引数を全部渡してください。";}
        this.procedural=true;
        var start=ImmutableDictionary<string,Slot>.Empty;
        var entry=ImmutableDictionary<string,OracleValue>.Empty;
        var shapes=new List<OracleValue>();
        foreach(var parameter in parameters){
            var (slot,shape)=this.Received(parameter);
            if(!this.taken.Add(slot.Sql)){throw Refuse($"大文字と小文字だけが違う名前の引数 {parameter.Name} があります。");}
            shapes.Add(shape with{Sql="",Open=null});
            start=start.Add(Key(parameter.Name),slot).Add(Key(name,parameter.Name),slot);
            entry=entry.Add(slot.Sql,shape);
        }
        var output_=new Slot("戻り値",result,returns.Name is "VARCHAR2" or "NVARCHAR2"?returns with{Bytes=0,Characters=0}:returns);
        this.taken.Add(result);
        // 桁を書かない変数の型は、入る値を全部見てから決まる。決まった型で、もう1度訳す。
        for(var pass=0;;pass++){
            if(pass==8){throw Refuse("桁を書かない変数の桁が、決まりません。型に桁を書いてください。");}
            var before=this.widest.ToDictionary();
            (this.lines,this.state)=(new(),entry);
            this.declared.Clear();
            this.output=output_;
            this.Flow(new([source.Body with{Label=name}],0,start,[],null));
            if(before.Count==this.widest.Count&&this.widest.All(item=>before.GetValueOrDefault(item.Key)==item.Value)){break;}
        }
        var shape_=this.Final(output_);
        if(shape_.Kind==OracleKind.Null){throw Refuse("いつも NULL を返すため、戻り値の型が決まりません。");}
        var head=$"CREATE FUNCTION [dbo].{Quote(name)}({string.Join(",",parameters.Zip(shapes,static (parameter,shape)=>Variable(parameter.Name)+" "+shape.TypeText))}) RETURNS {shape_.TypeText} AS BEGIN";
        var body=this.lines.ToString();
        var only=$"SET {result}=";
        var simple=this.declared.Count==0&&body.StartsWith(only,StringComparison.Ordinal)&&body.IndexOf('\n',StringComparison.Ordinal)==body.Length-1;
        return (simple?$"{head} RETURN {body[only.Length..^2]} END":$"{head}\nDECLARE {result} {shape_.TypeText};\n{string.Concat(this.declared.Values.Select(slot=>$"DECLARE {slot.Sql} {(this.Final(slot) is{Kind:not OracleKind.Null} type?type.TypeText:"int")};\n"))}{body}RETURN {result}\nEND",
            new(name,[..shapes],shape_));
    }
    /// <summary>読むだけの引数と、その値の形。</summary>
    private (Slot Slot,OracleValue Shape) Received(OracleArgument parameter){
        var slot=new Slot(parameter.Name,Variable(parameter.Name),parameter.Type,Parameter:true);
        var shape=Declared(parameter.Type) with{Sql=slot.Sql};
        if(shape.Kind is OracleKind.Double or OracleKind.Bytes or OracleKind.Zoned){throw Refuse($"引数 {parameter.Name} の型 {parameter.Type} は、まだ変換できません。");}
        this.Digits(parameter,shape);
        // 空の文字列は、元の DB では NULL である。
        return (slot,shape.Kind==OracleKind.Text?shape with{Sql=$"NULLIF({slot.Sql},N'')",Open=$"COALESCE({slot.Sql},N'')"}:shape);
    }
    private void Digits(OracleArgument parameter,OracleValue shape){
        if(shape.IsUnsized){this.Notes["NUMBER_DIGITS"]=shape.Scale==0?"INTEGER の引数は、整数だけを渡してください。元の DB は、小数も丸めずに受け取ります。":"桁を書かない NUMBER の引数は、整数19桁、小数19桁までの数として扱います。";}
        else if(parameter.Type.Name=="NUMBER"){this.Notes["PARAMETER_DIGITS"]="引数の桁は、元の列(%TYPE)と同じとみなします。元の DB は、列に入らない桁の数も、丸めずに受け取ります。";}
    }
    private Slot? output;
    /// <summary>変数の、T-SQL の側の型。</summary>
    private OracleValue Final(Slot slot)=>this.shapes.TryGetValue(slot.Sql,out var shape)?shape:IsOpen(slot.Type)?this.widest.GetValueOrDefault(slot.Sql)??Null:Declared(slot.Type);

    // ---- 変数 ----
    private OracleValue? Local(OracleName name)=>this.names.TryGetValue(Key(name.Parts),out var slot)?this.Read(slot):null;
    private OracleValue Read(Slot slot){
        this.read.Add(slot.Sql);
        var value=this.state.GetValueOrDefault(slot.Sql)??Null;
        if(slot.Parameter||value.Kind==OracleKind.Null){return value;}
        var type=this.Final(slot);
        if(value.Kind==OracleKind.Number){
            // 広い型の変数から、今の値の桁で読む。値は変わらない。
            return value.Scale==type.Scale?value with{Sql=slot.Sql,SqlType=type.SqlType,Written=type.Written}:value with{Sql=$"CAST({slot.Sql} AS {value.TypeText})"};
        }
        return value with{Sql=slot.Sql};
    }
    /// <summary>変数へ入れる値を、変数の型にする。</summary>
    /// <param name="source">値の式。文字の長さを、式の形から調べる。</param>
    private (string Sql,OracleValue Current) Stored(Slot slot,OracleValue value,OracleExpression? source,bool fetched=false){
        value=AsValue(value);
        var type=Declared(slot.Type);
        if(slot.Required&&!value.NotNull){
            if(!this.raising||fetched||value.Kind==OracleKind.Null){throw Refuse($"NOT NULL の変数 {slot.Name} へ、NULL になりうる値を入れています。元の DB ではエラーになりますが、同じエラーを出せません。");}
            this.Line($"IF {Whole(value).Sql} IS NULL THROW {Text(errors+wrongValue)},{Literal($"NOT NULL の変数 {slot.Name} へ、NULL を入れています。")},1;");
            value=value with{NotNull=true};
        }
        if(value.Kind==OracleKind.Null){return type.IsChar==true&&!fetched&&source is not OracleLiteral{Text:""}?throw Blank():("NULL",Null);}
        OracleValue made;
        switch(type.Kind){
            case OracleKind.Number when value.Kind==OracleKind.Number:
                if(type.IsBinary){
                    made=value.IsBinary?value:Round(value,0,false) is var whole&&whole.SqlType is "int" or "smallint"?whole:whole with{Sql=$"CAST({whole.Sql} AS int)"};
                    made=binary with{Sql=made.Sql,Least=made.Least};
                }else if(!type.IsUnsized){
                    made=Narrow(value,slot.Type.Precision!.Value,slot.Type.Scale??0);
                    made=type with{Sql=made.Sql,Least=made.Least};
                }
                else{
                    made=slot.Type.Scale==0?Round(value,0,false):Whole(value);
                    made=made with{IsBinary=false};
                }
                break;
            case OracleKind.Text when value.Kind is OracleKind.Text or OracleKind.Number:{
                if(type.IsChar==true&&!value.NotNull&&!fetched){throw Blank();}
                var text=this.AsText(value);
                var bytes=value.Kind==OracleKind.Number?text.Length:Bytes(source,text);
                var limit=IsOpen(slot.Type)?null:slot.Type.CountsBytes?(int?)slot.Type.Bytes:slot.Type.Characters;
                if(limit is{} most&&!((slot.Type.CountsBytes?bytes:text.Length)<=most)){
                    if(this.raising&&!fetched){
                        // 長すぎる文字は、元の DB と同じく、入れる前に止める。
                        if(slot.Type.CountsBytes){this.Notes["VARIABLE_BYTES"]="長さをバイトで数える変数は、文字の数で確かめます。日本語などでは、元の DB のほうが先にエラーになります。";}
                        var held=this.New(longText,"@seamless_text",new("VARCHAR2"));
                        this.widest[held.Sql]=new("",OracleKind.Text,"nvarchar");
                        this.Line($"SET {held.Sql}={text.Sql};");
                        this.Line($"IF {Characters(text with{Sql=held.Sql})}>{Text(most)} THROW {Text(errors+wrongValue)},{Literal($"変数 {slot.Name} の長さを超えています。")},1;");
                        this.NoteWide(text);
                        (text,bytes)=(text with{Sql=held.Sql,Length=most,Word=null,Constant=null,Open=null},null);
                    }else throw Refuse($"変数 {slot.Name} ({slot.Type}) へ、長さを超えうる文字を入れています。元の DB ではエラーになりますが、同じエラーを出せません。長さを書かないか、%TYPE で元の列と同じ型にしてください。");
                }
                made=text with{IsChar=type.IsChar,National=type.National,Bytes=bytes,SqlType="nvarchar"};
                break;
            }
            case OracleKind.Boolean when value.Kind==OracleKind.Boolean:made=value;break;
            case OracleKind.Date when value.Kind==OracleKind.Date:made=value;break;
            case OracleKind.Timestamp when value.Kind is OracleKind.Date or OracleKind.Timestamp&&value.Scale<=type.Scale:made=type with{Sql=value.Sql,WholeDay=value.WholeDay};break;
            case OracleKind.Date when value is{Kind:OracleKind.Timestamp,Scale:0}:made=value with{Kind=OracleKind.Date};break;
            default:
                throw type.Kind==OracleKind.Number?Mixed(value):Refuse($"変数 {slot.Name} ({slot.Type}) へ、種類か桁の違う値を入れる形は、まだ変換できません。");
        }
        var current=made with{Sql="",Open=null,Word=null,Constant=null,NotNull=value.NotNull,IsCondition=false,Ratio=null};
        if(this.settled.TryGetValue(slot.Sql,out var fixedShape)&&fixedShape.Kind==current.Kind){
            // 決めた桁を超えたら、エラーになる。
            if(current.Kind==OracleKind.Number){
                if(current.Scale>fixedShape.Scale){throw Refuse($"変数 {slot.Name} の小数の桁が、繰り返すたびに増えます。型に桁を書くか、ROUND で決めてください。");}
                if(current.Whole>fixedShape.Whole){
                    made=Number($"CAST({made.Sql} AS decimal({Text(fixedShape.Precision)},{Text(fixedShape.Scale)}))",fixedShape.Precision,fixedShape.Scale) with{SqlType="decimal",Written=fixedShape.Precision,NotNull=current.NotNull};
                    current=made with{Sql=""};
                }
            }
        }else if(IsOpen(slot.Type)){
            var all=this.widest.TryGetValue(slot.Sql,out var known)?Unified([known,current]):current;
            // 目録の型にできる形にそろえる。
            this.widest[slot.Sql]=all.IsUnsized?Unsized(all.Scale==0):all with{SqlType=all.Kind==OracleKind.Number&&all is{Scale:0,SqlType:"smallint"}?"int":all.SqlType,Least=null,NotNull=false,
                // 変数から読む値の桁は、変数の型の桁になる。
                Written=all.SqlType=="decimal"?all.Precision:all.Written};
        }
        return (made.Sql,current);

        // PL/SQL の中では、空の文字列と NULL が別の値として残る。NVL(p,'') なども空白になる。
        NotSupportedException Blank()=>Refuse($"CHAR の変数 {slot.Name} へ、NULL になりうる文字を入れています。元の DB では、空の文字列なら空白になります。");
    }
    /// <summary>文字を AL32UTF8 で書いたときの、一番長いバイト数。</summary>
    private int? Bytes(OracleExpression? source,OracleValue value)=>value.Word is{} word?Encoding.UTF8.GetByteCount(word):source switch{
        OracleName=>value.Bytes??value.Length*3,
        OracleBinary{Operator:"||"} both=>this.Bytes(both.Left,this.AsText(this.Value(both.Left)))+this.Bytes(both.Right,this.AsText(this.Value(both.Right))),
        _=>value.Length*3
    };
    private void Assign(Slot slot,OracleExpression source){
        if(slot.Parameter){throw Refuse($"{slot.Name} へは代入できません。");}
        var (sql,current)=this.Stored(slot,this.Translate(source),source);
        this.Line($"SET {slot.Sql}={sql};");
        this.state=this.state.SetItem(slot.Sql,current);
    }
    private Slot Target(string[] parts)=>this.names.TryGetValue(Key(parts),out var slot)?slot:throw Refuse($"代入する変数 {string.Join('.',parts)} が見つかりません。");
    /// <summary>T-SQL の側の、新しい変数。同じ宣言には、いつも同じ名前を返す。</summary>
    private Slot New(object key,string name,OracleColumnType type,bool required=false){
        if(!this.given.TryGetValue(key,out var sql)){
            for(var number=1;!this.taken.Add(sql=number==1?name:name+"_"+Text(number));number++){}
            this.given.Add(key,sql);
        }
        var slot=new Slot(name.TrimStart('@'),sql,type,required);
        if(!this.declared.Values.Any(other=>other.Sql==sql)){this.declared.Add(this.declared.Count,slot);}
        return slot;
    }
    /// <summary>宣言に書いた型を、目録の型と同じ形にする。</summary>
    private OracleColumnType Resolved(OracleDeclaredType type){
        if(type.Anchor is{} anchor){
            if(this.names.TryGetValue(Key(anchor),out var slot)){return slot.Type;}
            var (table,column)=anchor switch{
                [var first,var second]=>(first,second),
                [var schema,var first,var second] when schema==context.Owner=>(first,second),
                _=>throw Refuse($"型 {string.Join('.',anchor)}%TYPE の元が見つかりません。")
            };
            return context.Relation(table)?.Columns.FirstOrDefault(item=>item.Name==column)?.Type??throw Refuse($"型 {string.Join('.',anchor)}%TYPE の元の列が見つかりません。");
        }
        // 長さの数え方を書かなければ、作ったときの設定に従う。
        var counted=!type.CountsCharacters&&context.CountsBytes;
        return type.Name switch{
            "NUMBER" or "NUMERIC" or "DECIMAL" or "DEC" when type.First is{} precision=>new("NUMBER",22,precision,type.Second??0),
            "NUMBER"=>new("NUMBER",22),
            "NUMERIC" or "DECIMAL" or "DEC" or "INTEGER" or "INT" or "SMALLINT"=>new("NUMBER",22,Scale:0),
            "PLS_INTEGER" or "BINARY_INTEGER"=>new("PLS_INTEGER"),
            "VARCHAR2" or "VARCHAR" or "CHAR" or "CHARACTER" when (type.First??1) is var size=>new(type.Name.StartsWith('V')?"VARCHAR2":"CHAR",size,Characters:size,CountsBytes:counted),
            "NVARCHAR2" or "NCHAR"=>new(type.Name,(type.First??1)*2,Characters:type.First??1),
            "DATE" or "BOOLEAN"=>new(type.Name),
            "TIMESTAMP"=>new($"TIMESTAMP({Text(type.First??6)})"+(type.Zoned?" WITH TIME ZONE":"")),
            _=>throw Refuse($"型 {type.Name} の変数は、まだ変換できません。")
        };
    }

    // ---- 流れ ----
    /// <summary>文の並びから、途中で抜けることがあるか。</summary>
    /// <param name="Returns">値を返す。</param>
    /// <param name="Misses">行が見つからない例外が、外へ出る。</param>
    private readonly record struct Exits(bool Returns,bool Misses){
        internal bool Any=>this.Returns||this.Misses;
        public static Exits operator|(Exits left,Exits right)=>new(left.Returns||right.Returns,left.Misses||right.Misses);
    }
    private static Exits Leaves(IEnumerable<OraclePlStatement> statements)=>statements.Aggregate(default(Exits),static (all,statement)=>all|statement switch{
        OracleReturn=>new(true,false),
        OracleFetch fetch=>new(false,!Always(fetch.Query)),
        OracleIf branch=>branch.Branches.Aggregate(Leaves(branch.Else??[]),static (exits,item)=>exits|Leaves(item.Statements)),
        OracleChoice choice=>choice.Branches.Aggregate(Leaves(choice.Else??[]),static (exits,item)=>exits|Leaves(item.Statements)),
        OracleBlock block=>block.Handlers.Aggregate(Leaves(block.Statements) is var inner&&block.Handlers.Any(Catches)?inner with{Misses=false}:inner,static (exits,handler)=>exits|Leaves(handler.Statements)),
        _=>default
    });
    private static bool Catches(OracleHandler handler)=>handler.Names.Contains("NO_DATA_FOUND");
    /// <summary>必ず1行になる問い合わせか。</summary>
    private static bool Always(OracleSelect select)=>select.GroupBy.Length==0&&select.Having is null&&(Dual(select)||select.Items.Any(static item=>Totals(item.Expression)));
    private static bool Dual(OracleSelect select)=>select.Where is null&&select.From.All(static source=>source is OracleTableSource{Schema:null or "SYS",Name:"DUAL"});
    private static bool Totals(OracleExpression? expression)=>expression switch{
        OracleCall{Over:null,Name:"COUNT" or "SUM" or "AVG" or "MIN" or "MAX"}=>true,
        OracleCall call=>call.Arguments.Any(Totals)||call.Over is{} window&&(window.Partition.Any(Totals)||window.Order.Any(static key=>Totals(key.Value))),
        OracleNot not=>Totals(not.Operand),
        OracleMinus minus=>Totals(minus.Operand),
        OracleBinary binary=>Totals(binary.Left)||Totals(binary.Right),
        OracleCase choice=>Totals(choice.Input)||Totals(choice.Else)||choice.Branches.Any(static branch=>Totals(branch.When)||Totals(branch.Then)),
        OracleCast cast=>Totals(cast.Operand),
        OracleIsNull test=>Totals(test.Operand),
        _=>false
    };
    /// <summary>主キーか一意の決まりの列を全部、決まった値と比べていて、2行にならない問い合わせか。</summary>
    private bool AtMostOne(OracleSelect select){
        if(select.From is not [OracleTableSource{} table]||table.Schema is not null&&table.Schema!=context.Owner||context.Relation(table.Name) is not{} relation){return false;}
        var fixedColumns=new HashSet<string>(StringComparer.Ordinal);
        Collect(select.Where);
        return relation.Keys.Any(key=>key.All(fixedColumns.Contains));

        void Collect(OracleExpression? condition){
            if(condition is OracleBinary{Operator:"AND"} both){
                Collect(both.Left);
                Collect(both.Right);
            }else if(condition is OracleBinary{Operator:"="} equal){
                foreach(var (column,other) in new[]{(equal.Left,equal.Right),(equal.Right,equal.Left)}){
                    if(column is OracleName name&&Column(name) is{} found&&!Names(other).Any(item=>Column(item) is not null)&&!Reads(other)){fixedColumns.Add(found);}
                }
            }
        }
        string? Column(OracleName name)=>(name.Parts.Length==1||name.Parts[^2]==table.Alias)&&relation.Columns.Any(column=>column.Name==name.Parts[^1])?name.Parts[^1]:null;
        // 中の問い合わせは、行によって違う値になることがある。
        static bool Reads(OracleExpression expression)=>expression is not(OracleLiteral or OracleName or OracleMinus{Operand:OracleLiteral} or OracleCall{Arguments:[OracleLiteral or OracleName]});
    }
    /// <summary>
    /// 文の並びを訳す。訳す部品は、最後に1つだけ RETURN のある関数を読むので、途中で抜ける枝には、その後に進む文を写す。
    /// </summary>
    /// <returns>枝の終わりまで来て、元の流れへ戻るか。</returns>
    private bool Flow(Frame? at){
        while(true){
            if(at is null){throw Refuse("RETURN に届かないで終わることがあります。元の DB ではエラーになります。");}
            if(ReferenceEquals(at,join)){return true;}
            if(at.At==at.Statements.Length){
                at=at.Next;
                continue;
            }
            if(this.lines.Length>longest){throw Refuse("途中で抜ける枝が多すぎて、1つの RETURN にまとめられません。");}
            var statement=at.Statements[at.At];
            var rest=at with{At=at.At+1};
            this.names=at.Names;
            switch(statement){
                case OracleNothing:break;
                case OracleAssignment assignment:
                    this.Assign(this.Target(assignment.Target),assignment.Value);
                    break;
                case OracleReturn exit:
                    this.Assign(this.output!,exit.Value??throw Refuse("関数が、値を書かない RETURN で終わります。"));
                    return false;
                case OracleBlock block:
                    if(Leaves([block]).Any){
                        at=this.Enter(block,rest);
                        continue;
                    }
                    this.Flow(this.Enter(block,join));
                    break;
                case OracleIf or OracleChoice:{
                    var leaves=Leaves([statement]).Any;
                    var next=leaves?rest:join;
                    var reached=this.Branch([..this.Conditions(statement).Select(branch=>(branch.Condition,this.Later(new Frame(branch.Statements,0,at.Names,[],next))))]);
                    if(leaves){return reached;}
                    break;
                }
                case OracleFetch fetch:{
                    if(Always(fetch.Query)){
                        this.Fetch(fetch,null);
                        break;
                    }
                    var catcher=rest;
                    while(catcher is not null&&!catcher.Handlers.Any(Catches)){catcher=catcher.Next;}
                    if(catcher is null){throw Refuse("SELECT … INTO で行が見つからないことがあります。元の DB では、SQL から呼ぶと NULL、PL/SQL から呼ぶとエラーになり、結果が呼び方で変わります。WHEN NO_DATA_FOUND で受け止めてください。");}
                    if(!this.AtMostOne(fetch.Query)){throw Refuse("SELECT … INTO で、行が2つ以上になることがあります。元の DB ではエラーになりますが、同じエラーを出せません。主キーか一意の決まりの列を全部、= で比べてください。");}
                    var handler=new Frame(catcher.Handlers.First(Catches).Statements,0,catcher.Names,[],catcher.Next);
                    // 受け止める所がこの並びにあり、どちらも途中で抜けないなら、2つに分かれた後で、また1つになる。
                    var together=catcher==rest&&!Leaves(rest.Statements.Skip(rest.At)).Any&&!Leaves(handler.Statements).Any;
                    var missed=this.state;
                    this.Fetch(fetch,this.New(join,found,new("PLS_INTEGER")).Sql);
                    if(!together){return this.Branch([($"{found}=1",this.Later(rest)),(null,this.Later(handler))],missed);}
                    this.Branch(rest.At==rest.Statements.Length?[($"{found}=0",this.Later(handler with{Next=join})),(null,this.Later(rest with{Next=join}))]:[($"{found}=1",this.Later(rest with{Next=join})),(null,this.Later(handler with{Next=join}))],missed,rest.At==rest.Statements.Length);
                    at=catcher!.Next;
                    continue;
                }
                case OracleLoop:throw Refuse("関数の中の繰り返しは、C# へ訳す部品が、まだ対応していません。");
                case OracleOpen or OracleFetchRow or OracleClose:throw Refuse("関数の中のカーソルは、C# へ訳す部品が、まだ対応していません。");
                default:throw Refuse("この文は、まだ変換できません。");
            }
            at=rest;
        }
    }
    private Func<bool> Later(Frame frame)=>()=>this.Flow(frame);
    private Frame Enter(OracleBlock block,Frame next){
        if(block.Handlers.SelectMany(static handler=>handler.Names).FirstOrDefault(static name=>name is not("NO_DATA_FOUND" or "TOO_MANY_ROWS")) is{} name){
            throw Refuse(name=="OTHERS"?"関数の中の、どのエラーも受け止める形(WHEN OTHERS)は、変換できません。":$"例外 {name} の受け止めは、変換できません。");
        }
        foreach(var declaration in block.Declarations){
            var slot=this.New(declaration,Variable(declaration.Name),this.Resolved(declaration.Type),declaration.Required);
            _=Declared(slot.Type);
            this.state=this.state.Remove(slot.Sql);
            // 始めの値の式は、この変数がまだ無い所で読む。
            if(declaration.Default is not null){this.Assign(slot,declaration.Default);}
            this.names=this.names.SetItem(Key(declaration.Name),slot);
            if(block.Label is{} label){this.names=this.names.SetItem(Key(label,declaration.Name),slot);}
        }
        return new(block.Statements,0,this.names,block.Handlers,next);
    }
    private IEnumerable<(string? Condition,OraclePlStatement[] Statements)> Conditions(OraclePlStatement statement){
        if(statement is OracleIf branch){return [..branch.Branches.Select(item=>((string?)this.Condition(item.Condition),item.Statements)),(null,branch.Else??[])];}
        var choice=(OracleChoice)statement;
        if(choice.Else is null&&!this.raising){throw Refuse("関数の中の、ELSE の無い CASE 文は、当てはまらないときのエラーを出せません。");}
        return [..choice.Branches.Select(item=>((string?)(choice.Input is null?this.Condition(item.When):this.Compare("=",this.Value(choice.Input),this.Value(item.When)).Sql),item.Statements)),(null,choice.Else??[new Unmatched()])];
    }
    /// <summary>枝に分ける。</summary>
    /// <param name="missed">行が見つからなかった枝の、変数の形。</param>
    /// <param name="first">見つからなかった枝が、1つ目か。</param>
    private bool Branch((string? Condition,Func<bool> Body)[] branches,ImmutableDictionary<string,OracleValue>? missed=null,bool first=false){
        var (before,output)=(this.state,this.lines);
        var (uncounted,opened)=(this.uncounted,this.opened);
        var (afterCount,afterOpen)=(false,opened);
        ImmutableDictionary<string,OracleValue>? after=null;
        var made=new List<(string? Condition,string Text)>();
        for(var index=0;index<branches.Length;index++){
            (this.state,this.lines)=(missed is not null&&index==(first?0:1)?missed:before,new());
            (this.uncounted,this.opened)=(uncounted,opened);
            if(branches[index].Body()){
                after=after is null?this.state:Joined(after,this.state);
                (afterCount,afterOpen)=(afterCount|this.uncounted,afterOpen.Union(this.opened));
            }
            made.Add((branches[index].Condition,this.lines.ToString()));
        }
        this.lines=output;
        (this.uncounted,this.opened)=(afterCount,afterOpen);
        while(made is [..,{Text.Length:0}]){made.RemoveAt(made.Count-1);}
        for(var index=0;index<made.Count;index++){
            this.Line((index==0?"":"ELSE ")+(made[index].Condition is{} condition?"IF "+condition:""));
            this.Line("BEGIN");
            // 何もしない枝にも、文が1つ要る。
            this.lines.Append(made[index].Text.Length==0?this.raising?"SET NOCOUNT ON;\n":$"SET {this.New(nothing,"@seamless_nothing",new("PLS_INTEGER")).Sql}=0;\n":made[index].Text);
            this.Line("END");
        }
        this.state=after??before;
        return after is not null;
    }
    private static ImmutableDictionary<string,OracleValue> Joined(ImmutableDictionary<string,OracleValue> left,ImmutableDictionary<string,OracleValue> right){
        var result=ImmutableDictionary<string,OracleValue>.Empty;
        foreach(var name in left.Keys.Union(right.Keys)){
            var (first,second)=(left.GetValueOrDefault(name)??Null,right.GetValueOrDefault(name)??Null);
            result=result.Add(name,first==second?first:first.Kind==OracleKind.Null?second with{NotNull=false}:second.Kind==OracleKind.Null?first with{NotNull=false}
                :Unified([first,second]) with{NotNull=first.NotNull&&second.NotNull,IsBinary=first.IsBinary&&second.IsBinary,Bytes=first.Bytes is{} one&&second.Bytes is{} other?Math.Max(one,other):null});
        }
        return result;
    }
    /// <summary>SELECT … INTO を訳す。</summary>
    /// <param name="mark">行が見つかったかを入れる変数。必ず1行になるなら null。</param>
    /// <param name="rows">読んだ行の数を入れる変数。</param>
    private void Fetch(OracleFetch fetch,string? mark,string? rows=null){
        var targets=fetch.Targets.Select(this.Target).ToArray();
        if(targets.FirstOrDefault(static slot=>slot.Parameter) is{} parameter){throw Refuse($"{parameter.Name} へは代入できません。");}
        var stored=new (string Sql,OracleValue Current)[targets.Length];
        var select=fetch.Query with{Distinct=false};
        if(select.Items.Any(static item=>item.Expression is null)){throw Refuse("SELECT * INTO は、まだ変換できません。列を書いてください。");}
        if(select.Items.Length!=targets.Length){throw Refuse("INTO の変数の数が、列の数と違います。");}
        this.read.Clear();
        var output=this.Select(select,(index,value)=>{
            stored[index]=this.Stored(targets[index],value,select.Items[index].Expression,fetched:true);
            return value with{Sql=stored[index].Sql,IsCondition=false,Ratio=null};
        },null,position=>targets[position].Sql,mark);
        if(mark is not null){this.Line($"SET {mark}=0;");}
        if(select.Items.Length==1&&Dual(select)){this.Line($"SET {targets[0].Sql}={stored[0].Sql};");}
        else if(!targets.Any(slot=>this.read.Contains(slot.Sql))){
            this.Line(output.Sql+";");
            if(rows is not null){this.Line($"SET {rows}=@@ROWCOUNT;");}
        }
        else{
            // 入れる先の変数を、同じ文の中で読んでいる。いったん別の変数で受け取る。
            var held=targets.Select((slot,index)=>this.New(fetch.Targets[index],"@seamless_value",stored[index].Current.Kind==OracleKind.Null?new("PLS_INTEGER"):slot.Type)).ToArray();
            for(var index=0;index<held.Length;index++){
                if(IsOpen(held[index].Type)&&stored[index].Current.Kind!=OracleKind.Null){this.widest[held[index].Sql]=this.widest[targets[index].Sql];}
            }
            var assigned=held.Select(static slot=>slot.Sql).ToArray();
            this.Line(this.Select(select,(index,value)=>value with{Sql=this.Stored(targets[index],value,select.Items[index].Expression,fetched:true).Sql,IsCondition=false,Ratio=null},null,position=>assigned[position],mark).Sql+";");
            if(rows is not null){this.Line($"SET {rows}=@@ROWCOUNT;");}
            for(var index=0;index<held.Length;index++){this.Line($"SET {targets[index].Sql}={held[index].Sql};");}
        }
        for(var index=0;index<targets.Length;index++){this.state=this.state.SetItem(targets[index].Sql,stored[index].Current);}
    }

    // ---- 呼び出し ----
    private OracleValue Invoke(OracleSignature routine,OracleValue[] values){
        if(values.Length!=routine.Parameters.Length){throw Refuse($"関数 {routine.Name} の引数の数が違います。既定値で省く形は、まだ変換できません。");}
        var arguments=values.Select((value,index)=>{
            var type=routine.Parameters[index];
            if(type.Kind==OracleKind.Boolean){throw Refuse($"BOOLEAN の引数のある関数 {routine.Name} を、式の中で呼ぶ形は、まだ変換できません。");}
            value=Whole(AsValue(value));
            return !Fits(type,value)?throw Refuse($"関数 {routine.Name} の {Text(index+1)} 番目の引数へ、型に入らないことのある値を渡しています。"):value.Kind==OracleKind.Null?"NULL":value.Sql;
        });
        return routine.Returns with{Sql=$"[dbo].{Quote(routine.Name)}({string.Join(",",arguments)})",NotNull=false};
    }
    // 値が、引数の型にいつも入るか。
    private static bool Fits(OracleValue type,OracleValue value)=>value.Kind==OracleKind.Null||type.Kind==value.Kind&&type.Kind switch{
        OracleKind.Number=>type.IsBinary?value.IsBinary||value.Scale==0&&value.Precision<=9:value.Scale<=type.Scale&&(value.IsUnsized?type.IsUnsized:value.Whole<=type.Whole),
        OracleKind.Text=>!value.Padded&&(type.Length is null||value.Length<=type.Length),
        _=>value.Scale<=type.Scale
    };
}

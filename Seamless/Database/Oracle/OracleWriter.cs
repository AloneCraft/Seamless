using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle(23ai 以降)の SQL を書く。意味の並びは「SqlServerWriter が書く T-SQL の意味」なので、同じ答えになる Oracle の式へ直す。
/// 型 T の式を書いた文は、いつも Oracle の対応する型で、値も T の桁に合っている。ただし、空の文字列は NULL になる(<see cref="OracleTextStates"/>)。
/// 同じ答えにできない形は、理由を付けて断る。
/// </summary>
/// <param name="source">列と関数の型。</param>
/// <param name="filled">今ある行のどれにも空の文字列が無く、これからも入れないと決めた、NULL を許さない文字の列。Oracle でも NOT NULL の列になるので、結合で相手の行が無いときの NULL と見分けられる。</param>
/// <param name="owners">スキーマの名前から、Oracle の利用者の名前を引く表。無い名前は、そのまま使う。</param>
internal sealed partial class OracleWriter(NativeTypeSource source,IReadOnlySet<(string Schema,string Table,string Column)>? filled=null,IReadOnlyDictionary<string,string>? owners=null):SqlWriter{
    // 名前の長さの上限(バイト数)。
    private const int maximumNameBytes=128;
    // 標準の設定(MAX_STRING_SIZE=STANDARD)で持てる、いちばん長い文字の数とバイト数。NVARCHAR2 は1文字2バイト。
    private const int maximumNational=2000;
    private const int maximumText=4000;
    private const int maximumRaw=2000;
    /// <summary>書き込むとトリガーが動く表。</summary>
    internal IReadOnlySet<(string Schema,string Table)> Triggered{private get;init;}=new HashSet<(string,string)>();
    private NativeExpressionTypes types=new(source);
    private OracleTextStates states=null!;
    // 引数の書き方。
    private readonly Dictionary<string,string> parameters=new(StringComparer.OrdinalIgnoreCase);
    // まとめた結果の中で、文字のキーを書き換える先。
    private Dictionary<string,string>? groupKeys;
    // 補助の関数を置くスキーマ。定義と同じ所に置く。
    private string schema="";
    // 「不明」と「偽」を区別して書くか。NOT の中では、不明のままなら行が消え、偽なら残る。
    private bool exact;
    // 表の制約と既定値の中か。補助の関数を呼べない。
    private bool constraint;
    // 制約と計算列の LIKE が、同じ答えに決まるための条件。表の制約として足す。
    private readonly List<string> unsettled=[];
    internal override string Quote(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if(name.Contains('\0',StringComparison.Ordinal)||name.Contains('"',StringComparison.Ordinal)){throw new NotSupportedException("Oracle の名前には、二重引用符を使えません。 "+name);}
        if(Encoding.UTF8.GetByteCount(name)>maximumNameBytes){throw new NotSupportedException("Oracle の名前は128バイトまでです。 "+name);}
        return "\""+name+"\"";
    }
    // 手続きの中だけの表は、スキーマの名前が空。
    internal override string Relation(string schema,string name)=>schema.Length==0?name==Recursive?this.RecursiveCteName:this.Relation(this.schema,this.WorkName(name)):this.Owner(schema)+"."+this.Quote(name);
    /// <summary>スキーマの中身を持つ、Oracle の利用者の名前。</summary>
    internal string Owner(string schema)=>this.Quote(owners?.GetValueOrDefault(schema)??schema);
    internal override IReadOnlyList<string> Prerequisites(IEnumerable<string> statements)=>OracleSupport.Statements(statements);
    private protected override bool Supports(SqlFeature feature)=>true;
    private protected override string As(string alias)=>" "+alias;
    private protected override string Parameter(string name)=>this.parameters.GetValueOrDefault(name)??throw new NotSupportedException("引数の型が決まらないため、Oracle の SQL には書けません。 "+name);
    // 数が NULL や負のとき、Oracle は0行を返す。SQL Server と同じくエラーにする。手続きの中の文では、作った関数をじかに書くと ORA-62550 になる。
    private protected override (string Before,string After) RowLimit(string count,bool percent)=>
        (""," FETCH FIRST "+(count.All(static character=>char.IsAsciiDigit(character)||character=='.')?count:"(SELECT "+this.Support("row_count",count)+" FROM dual)")+(percent?" PERCENT":"")+" ROWS ONLY");
    private protected override string NullOrder(bool descending)=>descending?" NULLS LAST":" NULLS FIRST";
    private string Support(string name,params string[] arguments)=>this.Owner(this.schema)+"."+OracleSupport.Package+"."+name+"("+string.Join(",",arguments)+")";

    // ---- 型 ----
    internal override string Type(string type,int? capacity=null)=>type switch{
        "System.String"=>Type(SqlTypeRules.NVarChar(capacity??-1,null)),
        "System.Boolean" or "Seamless.Database.SqlServer.Types.Bit"=>"BOOLEAN",
        "System.Byte"=>"NUMBER(3)",
        "System.SByte" or "System.Int16"=>"NUMBER(5)",
        "System.UInt16" or "System.Int32"=>"NUMBER(10)",
        "System.UInt32" or "System.Int64"=>"NUMBER(19)",
        "System.UInt64"=>"NUMBER(20)",
        "System.Single"=>"BINARY_FLOAT",
        "System.Double"=>"BINARY_DOUBLE",
        "System.Char"=>"NCHAR(1)",
        "System.Byte[]"=>Type(new SqlTypeDescriptor("varbinary",-1)),
        "System.Guid"=>"RAW(16)",
        "System.DateOnly"=>"DATE",
        "System.DateTime"=>"TIMESTAMP(7)",
        _=>throw new NotSupportedException("Oracle の対応する型がありません。 "+type)
    };
    /// <summary>
    /// CLOB か BLOB で持つ型か。長さの決まっていない文字は、短い文字として持つ。CLOB では、比べることも並べることもできないため。
    /// 入りきらない値のある列は、行を書く前に分かる。その列だけ、目録の型を ntext・text・image に変えて CLOB か BLOB にする。
    /// </summary>
    internal static bool IsLarge(SqlTypeDescriptor type)=>type.Name switch{
        "nvarchar" or "varchar" or "varbinary"=>type.Length>Longest(type),
        "text" or "ntext" or "image"=>true,
        _=>false
    };
    /// <summary>長さの決まっていない型の、長い値も入る形。</summary>
    internal static SqlTypeDescriptor Widened(SqlTypeDescriptor type)=>new(type.Name switch{"nvarchar"=>"ntext","varchar"=>"text",_=>type.Name},null,null,null,type.Collation);
    private static int Longest(SqlTypeDescriptor type)=>type.Name switch{"varchar"=>maximumText,"varbinary"=>maximumRaw,_=>maximumNational};
    internal static int Capacity(SqlTypeDescriptor type)=>type.Length is>0 and var length?length:Longest(type);
    /// <summary>SQL Server の型に対応する Oracle の型。</summary>
    internal static string Type(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>"BOOLEAN",
        "tinyint"=>"NUMBER(3)",
        "smallint"=>"NUMBER(5)",
        "int" or "null"=>"NUMBER(10)",
        "bigint"=>"NUMBER(19)",
        "decimal"=>FormattableString.Invariant($"NUMBER({type.Precision??18},{type.Scale??0})"),
        "money"=>"NUMBER(19,4)",
        "smallmoney"=>"NUMBER(10,4)",
        "real"=>"BINARY_FLOAT",
        "float"=>"BINARY_DOUBLE",
        "nvarchar" or "ntext"=>IsLarge(type)?"NCLOB":FormattableString.Invariant($"NVARCHAR2({Capacity(type)})"),
        "varchar" or "text"=>IsLarge(type)?"CLOB":FormattableString.Invariant($"VARCHAR2({Capacity(type)} CHAR)"),
        "nchar" when (type.Length??1)<=maximumNational/2=>FormattableString.Invariant($"NCHAR({type.Length??1})"),
        "char" when (type.Length??1)<=maximumNational=>FormattableString.Invariant($"CHAR({type.Length??1} CHAR)"),
        "varbinary" or "image"=>IsLarge(type)?"BLOB":FormattableString.Invariant($"RAW({Capacity(type)})"),
        "binary" when (type.Length??1)<=maximumRaw=>FormattableString.Invariant($"RAW({type.Length??1})"),
        "uniqueidentifier"=>"RAW(16)",
        "date"=>"DATE",
        "datetime"=>"TIMESTAMP(3)",
        "smalldatetime"=>"TIMESTAMP(0)",
        "datetime2"=>FormattableString.Invariant($"TIMESTAMP({type.Scale??7})"),
        _=>throw new NotSupportedException("同じ動きをする型が Oracle にありません。 "+type)
    };
    // 関数の引数と戻り値の型。PL/SQL では、長さと桁を書けない。TIMESTAMP だけを書くと、6桁に丸まる。
    private static string Declared(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>"BOOLEAN",
        "real"=>"BINARY_FLOAT",
        "float"=>"BINARY_DOUBLE",
        "nvarchar" or "ntext"=>"NVARCHAR2",
        "varchar" or "text"=>"VARCHAR2",
        "nchar"=>"NCHAR",
        "char"=>"CHAR",
        "varbinary" or "binary" or "image" or "uniqueidentifier"=>"RAW",
        "date"=>"DATE",
        "datetime" or "smalldatetime" or "datetime2"=>"TIMESTAMP_UNCONSTRAINED",
        _ when SqlTypeRules.IsNumeric(type)=>"NUMBER",
        _=>throw new NotSupportedException("引数の型を Oracle の型に直せません。 "+type)
    };
    private string Collation(SqlTypeDescriptor type)=>type.Collation??source.DefaultCollation;

    // ---- 定義 ----
    /// <summary>最後に書いた問い合わせの、結果の列ごとの NULL の意味。空の文字列を NULL で返す列を知らせるときに使う。</summary>
    internal IReadOnlyDictionary<string,OracleTextState> Results{get;private set;}=new Dictionary<string,OracleTextState>();
    internal override string SelectOf(NativeQueryDefinition definition){
        this.Begin(definition.Schema,definition.Parameters);
        if(!definition.ProcedurePrints.IsDefault||!definition.ProcedureStatements.IsDefault){return "";}
        if(definition.IsProcedure){this.Bind(definition.Parameters);}
        else{
            foreach(var parameter in definition.Parameters){
                // 表を返す関数は、呼んだ所に式を埋め込む形で書く。宣言の長さと桁は、使う所で直す。
                this.parameters[parameter.Name]=this.Argument(this.Quote(definition.Name)+"."+this.Quote(parameter.Name),this.types.Variables[parameter.Name]);
            }
        }
        var recursion=definition.Query.RecursiveCte is{} cte?this.Recursion(cte):"";
        this.returned=this.types.Query(definition.Query);
        this.Results=this.states.Query(definition.Query);
        foreach(var (name,state) in this.Results){
            if(state.IsAmbiguous){throw Ambiguous(name);}
        }
        return recursion+base.SelectOf(definition);
    }
    private static NotSupportedException Ambiguous(string name)=>new("空の文字列にも NULL にもなる値は、Oracle では見分けられないため書けません。 "+name);
    private Dictionary<string,SqlTypeDescriptor?> returned=[];
    // 1つの定義を書き始める。型と引数は、定義ごとに決まる。
    private void Begin(string schema,IReadOnlyList<NativeParameter> inputs){
        this.types=new(source);
        this.states=new(source,this.types,filled);
        (this.schema,this.exact,this.constraint,this.groupKeys)=(schema,false,false,null);
        this.unsettled.Clear();
        this.parameters.Clear();
        foreach(var input in inputs){
            this.types.Variables[input.Name]=ParameterType(input);
            this.states.Parameters[input.Name]=OracleTextStates.Parameter(input);
        }
    }
    internal static SqlTypeDescriptor ParameterType(NativeParameter parameter){
        if(NativeTypeSource.Declared(parameter) is{} declared){return declared;}
        return parameter.ClrType switch{
            "System.String"=>SqlTypeRules.NVarChar(-1,null),
            "System.Decimal"=>throw new NotSupportedException("引数の桁が分かりません。 "+parameter.Name),
            _=>throw new NotSupportedException("引数の型を Oracle の型に直せません。 "+parameter.Name)
        };
    }
    // 渡された値を、宣言の型の値にする。
    private string Argument(string value,SqlTypeDescriptor type)=>type.Name switch{
        "nvarchar" or "varchar" when type.Length>0&&!IsLarge(type)=>FormattableString.Invariant($"SUBSTR({value},1,{type.Length})"),
        "nvarchar" or "varchar"=>value,
        "datetime"=>this.Support("to_datetime",value),
        "date"=>"TRUNC("+value+")",
        "bit"=>value,
        _=>"CAST("+value+" AS "+Type(type)+")"
    };
    private string ParameterList(IReadOnlyList<NativeParameter> inputs)=>string.Join(",",inputs.Select(input=>{
        if(input.IsOutput){throw new NotSupportedException("関数の出力引数は書けません。 "+input.Name);}
        var type=this.types.Variables[input.Name];
        var text=this.Quote(input.Name)+" IN "+Declared(type);
        if(input.DefaultValue is{} value){
            var given=this.types.Of(value);
            // PL/SQL の CAST には、桁や長さのある型を書けない。数、文字、NULL は、使う所で宣言の型にそろえるので、そのまま渡す。
            var plain=value.Value is null||given is not null&&(SqlTypeRules.IsNumeric(given)&&SqlTypeRules.IsNumeric(type)||SqlTypeRules.IsString(given)&&SqlTypeRules.IsString(type));
            text+=" DEFAULT "+(plain?this.Literal(value.Value):this.ConvertTo(value,null,type));
        }
        return text;
    }));
    internal override IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select){
        if(definition.IsProcedure){
            var enclosing=source.WorkTables;
            source.WorkTables=IsSelectOnly(definition)?[]:[..WorkTables(definition.ProcedureStatements)];
            this.procedure=definition.Name;
            try{return this.Procedure(definition,select);}finally{(source.WorkTables,this.procedure)=(enclosing,"");}
        }
        if(!definition.IsView&&!definition.IsInlineTableFunction){throw new NotSupportedException("この定義は、Oracle の形で書けません。");}
        if(definition.Query.RecursiveCte is not null){throw new NotSupportedException("再帰の問い合わせは、まだ Oracle の形で書けません。");}
        if(definition.Query.Stages.Any(static stage=>stage is NativeOrder)){throw new NotSupportedException(definition.IsView?"ビューの行順序を保証できません。":"表を返す関数の行順序を保証できません。");}
        var name=this.Relation(definition.Schema,definition.Name);
        if(definition.IsView){return ["CREATE VIEW "+name+" AS "+select];}
        // 呼んだ所に、この文がそのまま入る(SQL マクロ。種類を書かなければ、表になる)。引数は「関数の名前.引数の名前」で読む。
        return ["CREATE FUNCTION "+name+(definition.Parameters.IsEmpty?"":"("+this.ParameterList(definition.Parameters)+")")+" RETURN VARCHAR2 SQL_MACRO IS\nBEGIN\n    RETURN "+Quoted(select)+";\nEND;"];
    }
    private static string Quoted(string text)=>"q'{"+text+"}'" is var quoted&&!text.Contains("}'",StringComparison.Ordinal)&&!text.EndsWith('}')?quoted:"'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    internal override IReadOnlyList<string> Scalar(NativeScalarFunction function){
        if(function.DiagramFlags is not null||function.NativeSnapshotLanguage is not null||function.ExecuteAsOwner){throw new NotSupportedException("SQL Server にしか無い機能を使うため、ほかの製品の SQL には書けません。");}
        this.Begin(function.Schema,function.Parameters);
        if(!function.Statements.IsEmpty){return this.Steps(function);}
        var declarations=new StringBuilder();
        var name=this.Quote(function.Name);
        for(var index=0;index<function.Parameters.Length;index++){
            var input=function.Parameters[index].Name;
            var type=this.types.Variables[input];
            var value=name+"."+this.Quote(input);
            // 長さと桁を宣言どおりにした値を、1回だけ作る。関数の名前を付けて読むので、同じ名前の列とは混ざらない。
            if(type.Name is not ("decimal" or "money" or "smallmoney" or "datetime" or "datetime2" or "smalldatetime" or "date")&&!SqlTypeRules.IsString(type)&&!SqlTypeRules.IsBinary(type)){this.parameters[input]=value;}
            else{
                var local=FormattableString.Invariant($"p{index}");
                var stored=IsLarge(type)?throw new NotSupportedException("長い文字(CLOB)の引数は書けません。 "+input):VariableType(type);
                declarations.Append("    "+local+" "+stored+":="+this.Held(this.Quote(input),type)+";\n");
                this.parameters[input]=name+"."+local;
            }
        }
        _=this.types.Of(function.Result);
        var returns=NativeTypeSource.Parse(function.ReturnSqlType);
        this.states.Row([],[function.Result]);
        var state=OracleTextStates.Held(this.states.Get(function.Result),returns);
        if(state.IsAmbiguous){throw Ambiguous(function.Schema+"."+function.Name);}
        this.Results=new Dictionary<string,OracleTextState>{["Value"]=state};
        var result=this.ConvertTo(function.Result,null,returns);
        return ["CREATE FUNCTION "+this.Relation(function.Schema,function.Name)+(function.Parameters.IsEmpty?"":"("+this.ParameterList(function.Parameters)+")")+" RETURN "+Declared(returns)+" IS\n"
            +declarations+"    result "+(IsLarge(returns)?throw new NotSupportedException("長い文字(CLOB)を返す関数は書けません。"):VariableType(returns))+";\nBEGIN\n    SELECT "+result+" INTO result FROM dual;\n    RETURN result;\nEND;"];
    }

    // ---- 選ぶ列 ----
    // 計算を通ると、桁と長さの情報が消える。同じ型の列になるように、型を書く。
    private protected override string Item(NativeExpression expression,string text){
        // 表や内側の問い合わせの列は、もう型が付いている。
        if(expression is NativeColumnExpression&&!text.EndsWith(')')){
            if(this.types.Find(expression) is{} column){_=Type(column);}
            return text;
        }
        var type=this.types.Get(expression);
        if(type==NativeExpressionTypes.Condition){throw new NotSupportedException("条件は、そのままでは結果の列にできません。");}
        // 桁の決まりの無い数に型を書くと、細かい値を丸めるか、整数の桁が多い値を止めてしまう。
        return IsOpen(type)?text:this.Typed(text,type);
    }
    private string Typed(string text,SqlTypeDescriptor type){
        var name=Type(type);
        // 真偽と長い文字は、書いた式がもうその型になる。
        if(type.Name=="bit"||IsLarge(type)){return text;}
        return text.StartsWith("CAST(",StringComparison.Ordinal)&&text.EndsWith(" AS "+name+")",StringComparison.Ordinal)&&IsWhole(text)?text:"CAST("+text+" AS "+name+")";
    }
    // 先頭の CAST( の閉じ括弧が、最後の文字か。
    private static bool IsWhole(string text){
        var depth=0;
        for(var index=0;index<text.Length;index++){
            if(text[index] is '\'' or '"'){
                index=text.IndexOf(text[index],index+1);
                if(index<0){return false;}
            }else if(text[index]=='('){depth++;}
            else if(text[index]==')'&&--depth==0){return index==text.Length-1;}
        }
        return false;
    }

    // ---- まとめる・重複を除く・並べる ----
    // 文字のキーは、後ろの空白の違いを無視してまとめる。値は、まとめた行のどれか1つから取る。
    private protected override string GroupKey(NativeExpression key)=>this.RowKey(key,this.Expression(key),"まとめる");
    private protected override string GroupValue(NativeExpression expression,NativeGroup? group){
        if(group is null){return base.GroupValue(expression,group);}
        var keys=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var key in group.Keys.Where(key=>SqlTypeRules.IsString(this.types.Get(key)))){
            var text=this.Expression(key);
            var value="ANY_VALUE("+text+")";
            keys[text]=group.Rollup?"(CASE WHEN GROUPING("+this.GroupKey(key)+")=0 THEN "+value+" END)":value;
        }
        var enclosing=this.groupKeys;
        this.groupKeys=keys;
        try{return base.GroupValue(expression,group);}finally{this.groupKeys=enclosing;}
    }
    private T Ungrouped<T>(Func<T> write){
        var enclosing=this.groupKeys;
        this.groupKeys=null;
        try{return write();}finally{this.groupKeys=enclosing;}
    }
    /// <summary>行どうしを比べるときの、1つの値。文字は後ろの空白を落とし、NULL と空の文字列を分ける。</summary>
    private string RowKey(NativeExpression expression,string text,string purpose)=>
        this.RowKey(this.types.Get(expression),this.states.Get(expression),text,expression is NativeColumnExpression?null:expression,purpose);
    private string RowKey(SqlTypeDescriptor type,OracleTextState state,string text,NativeExpression? expression,string purpose){
        if(SqlTypeRules.IsBinary(type)){throw new NotSupportedException("バイト列は、比べ方が製品で違うため、"+purpose+"ことができません。");}
        if(!SqlTypeRules.IsString(type)){return text;}
        if(state.Large){throw new NotSupportedException("長い文字(CLOB)は、Oracle では"+purpose+"ことができません。");}
        if(state.IsAmbiguous&&expression is null){throw Ambiguous(text);}
        var collation=OracleCollation.Name(this.Collation(type));
        text=this.Comparable(state,text,collation);
        if(!this.Trims(type)){return (state.IsAmbiguous?this.Marked(expression!,text):text)+" COLLATE "+collation;}
        return this.Filled(state,text,"RTRIM("+text+")",()=>expression is null?text+" IS NOT NULL":this.Present(expression),SqlTypeRules.IsUnicode(type))+" COLLATE "+collation;
    }
    // 計算した文字は、表の CHECK で長さを止められない。比べる直前に調べ、長すぎればエラーにする。
    private string Comparable(OracleTextState state,string text,string collation)=>state.Long&&collation!=OracleCollation.Binary?this.Support("comparable",text,"'"+collation+"'"):text;
    private bool Trims(SqlTypeDescriptor type)=>SqlCollation.Get(this.Collation(type)).IgnoresTrailingSpaces;
    private (SqlTypeDescriptor Type,OracleTextState State)[] Row(NativeQueryStage stage,IEnumerable<string> columns)=>Row(this.types.Before(stage),this.states.Before(stage),columns);
    private static (SqlTypeDescriptor Type,OracleTextState State)[] Row(IReadOnlyDictionary<string,SqlTypeDescriptor?> types,IReadOnlyDictionary<string,OracleTextState> states,IEnumerable<string> columns)=>
        [..columns.Select(name=>(types.GetValueOrDefault(name)??throw new NotSupportedException("列の型が決まらないため、重複を除けません。 "+name),states[name]))];
    private protected override bool SeparatesDistinct(NativeDistinct distinct)=>this.types.Before(distinct).Values.Any(static type=>type is null||SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type));
    private protected override string Distinct(NativeDistinct distinct,string sql,string[] columns)=>this.Distinct(sql,columns,this.Row(distinct,columns));
    // DISTINCT は後ろの空白を区別するので、文字の列があれば、比べる値ごとに番号を付けて1行目だけを残す。
    private string Distinct(string sql,string[] columns,(SqlTypeDescriptor Type,OracleTextState State)[] row){
        var keys=columns.Select((name,index)=>this.RowKey(row[index].Type,row[index].State,this.Quote(name),null,"重複を除く")).ToArray();
        var alias=this.RowAlias("d");
        if(!row.Any(static column=>SqlTypeRules.IsString(column.Type))){return "SELECT DISTINCT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(alias);}
        const string number="\"__seamless_row\"";
        return "SELECT "+this.ColumnList(columns)+" FROM (SELECT "+this.ColumnList(columns)+",ROW_NUMBER() OVER (PARTITION BY "+string.Join(",",keys)+" ORDER BY NULL) AS "+number+" FROM ("+sql+")"+this.As(alias)+")"+this.As(alias)+" WHERE "+number+"=1";
    }
    private protected override string SetOperation(NativeSetOperation set,string left,string right,string[] columns){
        var row=this.Row(set,columns);
        var other=Row(this.types.After(set.Right),this.states.After(set.Right),columns);
        var common=row.Zip(other,(first,second)=>(Type:SqlTypeRules.Common(first.Type,second.Type),State:OracleTextStates.Either(first.State,second.State))).ToArray();
        for(var index=0;index<columns.Length;index++){
            if(row[index].State.Large!=other[index].State.Large){throw new NotSupportedException("長い文字(CLOB)と短い文字の列は、1つにまとめられません。 "+columns[index]);}
        }
        left=Widen(left,row);
        right=Widen(right,other);
        if(set.Operator=="Concat"){return left+" UNION ALL "+right;}
        if(set.Operator=="Union"&&common.Any(static column=>SqlTypeRules.IsString(column.Type))){return this.Distinct(left+" UNION ALL "+right,columns,common);}
        // 比べ方の決まりは、列の型ごとに同じ所で確かめる。
        for(var index=0;index<columns.Length;index++){_=this.RowKey(common[index].Type,common[index].State,this.Quote(columns[index]),null,"比べる");}
        if(!common.Any(static column=>SqlTypeRules.IsString(column.Type))){return left+set.Operator switch{"Union"=>" UNION ","Intersect"=>" INTERSECT ","Except"=>" MINUS ",_=>throw new NotSupportedException("集合演算を解決できません。")}+right;}
        var (first,second)=(this.RowAlias("a"),this.RowAlias("b"));
        var same=string.Join(" AND ",columns.Select((name,index)=>Same(index,first+"."+this.Quote(name),second+"."+this.Quote(name))));
        return this.Distinct("SELECT "+this.ColumnList(columns)+" FROM ("+left+")"+this.As(first)+" WHERE "+(set.Operator=="Intersect"?"":"NOT ")
            +"EXISTS (SELECT 1 FROM ("+right+")"+this.As(second)+" WHERE "+same+")",columns,common);

        string Same(int index,string a,string b){
            var (type,state)=common[index];
            var equal=this.RowKey(type,row[index].State,a,null,"比べる")+"="+this.RowKey(type,other[index].State,b,null,"比べる");
            // NULL どうしは同じと数える。空の文字列は、比べる値の中でもう分けてある。
            return state.Null||state.Empty&&!this.Trims(type)?"("+equal+" OR "+a+" IS NULL AND "+b+" IS NULL)":equal;
        }
        // 両側の型が違えば、共通の型へそろえる。
        string Widen(string sql,(SqlTypeDescriptor Type,OracleTextState State)[] actual){
            if(actual.Zip(common).All(static pair=>Type(pair.First.Type)==Type(pair.Second.Type))){return sql;}
            var list=columns.Select((name,index)=>{
                var text=this.Quote(name);
                return Type(actual[index].Type)==Type(common[index].Type)?text:this.Typed(this.ConvertValue(this.types.Add(new NativeColumnExpression(name),actual[index].Type),text,actual[index].Type,common[index].Type,actual[index].State),common[index].Type)+" AS "+text;
            });
            return "SELECT "+string.Join(",",list)+" FROM ("+sql+")"+this.As(this.RowAlias("s"));
        }
    }
    private protected override string OrderKey(NativeExpression expression,string? qualifier=null){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        var text=this.Expression(expression,qualifier);
        var state=this.states.Get(expression);
        // 空の文字列だけが NULL になる値は、NULL のまま先頭に並べればよい。
        if(SqlTypeRules.IsString(type)&&!state.Null&&!state.Large){
            text=this.Comparable(state,text,OracleCollation.Name(this.Collation(type)));
            return (this.Trims(type)?"RTRIM("+text+")":text)+" COLLATE "+OracleCollation.Name(this.Collation(type));
        }
        return this.RowKey(expression,text,"並べる");
    }
    // 集合演算の結果は、列の名前でしか並べられない。文字の列で並べるときは、外側で並べる。
    private protected override string Ordered(string sql,string[] columns,IReadOnlyList<NativeOrdering> orders)=>
        // 結果に出さない列で並べるときは、包むとその列が見えなくなる。その形の sql は、集合演算ではない。
        orders.All(order=>order.Expression is not NativeColumnExpression column||columns.Contains(column.Name))&&orders.Any(order=>SqlTypeRules.IsString(this.types.Get(order.Expression)))?"SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("o"))+this.Order(orders):base.Ordered(sql,columns,orders);
}

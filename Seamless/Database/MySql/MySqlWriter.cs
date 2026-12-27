using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL の SQL を書く。意味の並びは「SqlServerWriter が書く T-SQL の意味」なので、同じ答えになる MySQL の式へ直す。
/// 型 T の式を書いた文は、値が T の範囲と桁に合っている。同じ答えにできない形は、理由を付けて断る。
/// </summary>
/// <param name="given">列と関数の SQL の型。無いときは、C# の列から分かる型だけを使い、照合順序の要る文字の比較は断る。</param>
internal sealed partial class MySqlWriter(NativeTypeSource? given=null):SqlWriter{
    // 名前の長さの上限(文字数)。
    private const int maximumName=64;
    // decimal の桁と小数の上限。
    private const int maximumDigits=65;
    private const int maximumScale=30;
    // C# の型だけから列を作るときの、文字の照合順序。
    private const string byNumber="Latin1_General_BIN2";
    private readonly NativeTypeSource source=given??new(null,new("","",[],[]));
    private NativeExpressionTypes types=new(given??new(null,new("","",[],[])));
    // 引数の書き方。
    private readonly Dictionary<string,string> parameters=new(StringComparer.OrdinalIgnoreCase);
    // 引数の、宣言での名前。
    private readonly Dictionary<string,string> names=new(StringComparer.OrdinalIgnoreCase);
    // まとめた結果の中で、キーを書き換える先。
    private Dictionary<string,string>? groupKeys;
    // まとめた結果の中で、元の行の列に付ける表の別名。MySQL は、別名と同じ名前の結果の列があると、そちらを読むことがある。
    private string? groupRow;
    internal override string Quote(string name){
        var text=Raw(name);
        // 手続きと関数の中では、同じ名前の列より引数の方が読まれる。
        return this.names.ContainsValue(text.ToLowerInvariant())||name.StartsWith("@@",StringComparison.Ordinal)?throw new NotSupportedException("引数の書き方と同じ名前の列や表があるため、MySQL では区別できません。 "+name):text;
    }
    private static string Raw(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if(name.Length>maximumName){throw new NotSupportedException("MySQL の名前は64文字までです。 "+name);}
        return "`"+name.Replace("`","``",StringComparison.Ordinal)+"`";
    }
    internal override string Relation(string schema,string name){
        if(schema.Length==0){return name==recursion?this.RecursiveCteName:this.WorkRelation(name);}
        var full=schema=="dbo"?name:schema+"__"+name;
        return full.StartsWith(MySqlSupport.Prefix,StringComparison.OrdinalIgnoreCase)?throw new NotSupportedException("seamless__ で始まる名前は、補助の関数に使います。 "+full):this.Quote(full);
    }
    // 補助の関数は、作ったときの設定で動きが決まるので、設定の文を前に置く。
    internal override IReadOnlyList<string> Prerequisites(IEnumerable<string> statements)=>MySqlSupport.Statements(statements) is{Count:not 0} functions?[MySqlSupport.Session,..functions]:[];
    private protected override bool Supports(SqlFeature feature)=>true;
    private protected override string Parameter(string name)=>this.parameters.GetValueOrDefault(name)??throw new NotSupportedException("引数の型が決まらないため、MySQL の SQL には書けません。 "+name);
    private protected override (string Before,string After) RowLimit(string count,bool percent)=>
        percent?throw new NotSupportedException("割合で先頭の行を取る指定は、MySQL では書けません。")
        // 式は書けない。引数は、負の数だと全部の行、NULL だと0行になり、SQL Server のようにエラーにならない。
        // 手続きの文の先頭の行の数だけは、文の前で調べて変数に入れてある。
        :count.Length!=0&&count.All(char.IsAsciiDigit)||this.limits.ContainsValue(count)?this.First(" LIMIT "+count):throw new NotSupportedException("副問い合わせとビューの中の先頭の行の数は、MySQL では定数でしか書けません。");

    // ---- 型 ----
    internal override string Type(string type,int? capacity=null)=>capacity is not null?Text(capacity.Value,byNumber):type switch{
        "System.Boolean" or "Seamless.Database.SqlServer.Types.Bit"=>"bit",
        "System.Byte"=>"tinyint unsigned",
        "System.SByte"=>"tinyint",
        "System.Int16"=>"smallint",
        "System.UInt16"=>"smallint unsigned",
        "System.Int32"=>"int",
        "System.UInt32"=>"int unsigned",
        "System.Int64"=>"bigint",
        "System.UInt64"=>"bigint unsigned",
        "System.String"=>Text(-1,byNumber),
        "System.Char"=>Text(1,byNumber),
        "System.Byte[]"=>"longblob",
        "System.Guid"=>"binary(16)",
        _=>throw new NotSupportedException("MySQL の対応する型がありません。 "+type)
    };
    private static string Text(int length,string? collation){
        var type=length>0?FormattableString.Invariant($"varchar({length})"):"longtext";
        var rule=collation is null?null:MySqlSupport.Nearest(collation);
        // 後ろの空白だけが違うキーを2つ入れられないように、番号順の列は空白を無視する方を使う。
        return type+" CHARACTER SET utf8mb4"+(rule is null?"":" COLLATE "+(rule=="utf8mb4_0900_bin"&&collation!=SqlCollation.Ordinal.Name?"utf8mb4_bin":rule));
    }
    /// <summary>SQL Server の型に対応する MySQL の型。</summary>
    internal static string Type(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>"bit(1)",
        "tinyint"=>"tinyint unsigned",
        "smallint"=>"smallint",
        "int" or "null"=>"int",
        "bigint"=>"bigint",
        "decimal" when (type.Scale??0)>maximumScale=>throw new NotSupportedException("MySQL の小数は30桁までです。 "+type),
        "decimal"=>FormattableString.Invariant($"decimal({type.Precision??18},{type.Scale??0})"),
        "money"=>"decimal(19,4)",
        "smallmoney"=>"decimal(10,4)",
        "real"=>"float",
        "float"=>"double",
        "varchar" or "nvarchar" or "text" or "ntext"=>Text(type.Length??-1,type.Collation),
        // 読むと後ろの空白が消えるので、値として使う所で足す。
        "char" or "nchar" when (type.Length??1)<=255=>Text(type.Length??1,type.Collation)[3..],
        "binary" when type.Length is>0 and<=255 and var length=>FormattableString.Invariant($"binary({length})"),
        "varbinary" when type.Length is>0 and var length=>FormattableString.Invariant($"varbinary({length})"),
        "varbinary" or "image"=>"longblob",
        "uniqueidentifier"=>"binary(16)",
        "date"=>"date",
        "datetime"=>"datetime(3)",
        "smalldatetime"=>"datetime",
        // 7桁目は MySQL に無い。0でない行は、行を書き出すときに止める。
        // 時差の付いた日時は、世界標準時に直して入れる。MySQL の timestamp は、1970年から2038年までしか入らない。
        "datetime2" or "datetimeoffset"=>FormattableString.Invariant($"datetime({Digits(type)})"),
        _=>throw new NotSupportedException("同じ動きをする型が MySQL にありません。 "+type)
    };
    private static int Digits(SqlTypeDescriptor type)=>Math.Min(type.Scale??7,(byte)6);
    private string Collation(SqlTypeDescriptor type)=>type.Collation??this.DefaultCollation;
    // 書き出す DB の既定の照合順序。型の情報が渡されていなければ分からない。
    private string DefaultCollation=>given is null?throw new NotSupportedException("照合順序が分からないため、文字を比べる SQL は書けません。"):this.source.DefaultCollation;

    // ---- 定義 ----
    internal override string SelectOf(NativeQueryDefinition definition){
        if(!definition.ProcedureStatements.IsDefault){return "";}
        this.Begin(definition.Parameters);
        _=this.types.Query(definition.Query);
        return base.SelectOf(definition);
    }
    // 1つの定義を書き始める。型と引数は、定義ごとに決まる。
    /// <param name="assigns">引数を、初めに宣言の長さと桁へ直して使うか。値を入れられる引数は、この形にする。</param>
    private void Begin(IReadOnlyList<NativeParameter> inputs,bool assigns=false){
        this.types=new(this.source);
        this.groupKeys=null;
        this.groupRow=null;
        this.parameters.Clear();
        this.names.Clear();
        foreach(var input in inputs){
            // 表の形の引数は、必ず READONLY が付く。
            if(input.SqlServerType?.EndsWith(" READONLY",StringComparison.Ordinal)==true){
                throw new NotSupportedException("引数 "+input.Name+" は、表を丸ごと受け取ります。MySQL の手続きには、表を渡す引数がありません。たとえば、3行の表を1回の呼び出しで渡す使い方が、MySQL ではできません。行を普通の表に入れておき、手続きの中でその表を読む形に直してください。");
            }
            var type=this.ParameterType(input);
            this.types.Variables[input.Name]=type;
            this.names[input.Name]=Raw("p_"+input.Name).ToLowerInvariant();
            if(input.IsOutput&&!assigns){throw new NotSupportedException("行を1回だけ返す手続きの出力引数は、まだ MySQL の形で書けません。 "+input.Name);}
            this.parameters[input.Name]=assigns?this.names[input.Name]:this.Declared(this.names[input.Name],type);
        }
    }
    // SQL Server は、引数の宣言より長い文字を切り、datetime を 1/300 秒へ丸める。MySQL はエラーにしたり、別の丸め方をしたりするので、広い型で受けて中で直す。
    private string Declared(string name,SqlTypeDescriptor type)=>type.Name switch{
        "varchar" or "nvarchar" when type.Length>0=>this.CountsUtf16(type)?Head(name,type.Length.Value):FormattableString.Invariant($"LEFT({name},{type.Length})"),
        "char" or "nchar"=>throw new NotSupportedException("長さの決まった文字の引数は、まだ MySQL の形で書けません。 "+name),
        "datetime"=>Support("datetime",name),
        _=>name
    };
    private static string Wide(SqlTypeDescriptor type)=>type.Name is "varchar" or "nvarchar"?Text(-1,type.Collation):type.Name=="datetime"?"datetime(6)":Type(type);
    private SqlTypeDescriptor ParameterType(NativeParameter parameter){
        if(NativeTypeSource.Declared(parameter) is{} declared){return declared;}
        return parameter.ClrType switch{
            "System.String"=>SqlTypeRules.NVarChar(-1,null),
            "System.Decimal"=>throw new NotSupportedException("引数の桁が分かりません。 "+parameter.Name),
            _=>throw new NotSupportedException("引数の型を MySQL の型に直せません。 "+parameter.Name)
        };
    }
    private string ParameterList(IEnumerable<NativeParameter> inputs,string direction="")=>string.Join(",",inputs.Select(parameter=>direction+this.names[parameter.Name]+" "+Wide(this.types.Variables[parameter.Name])));
    internal override IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select){
        if(!definition.ProcedureStatements.IsDefault){
            return definition.ProcedureOptions==SqlServerProcedureOptions.None?this.Procedure(definition):throw new NotSupportedException("書き込み手続きの SQL 方言または設定を復元できません。");
        }
        if(definition.Query.RecursiveCte is not null){throw new NotSupportedException("この再帰 CTE 手続きの SQL 方言または実行設定を復元できません。");}
        if(!definition.ProcedurePrints.IsDefault){throw new NotSupportedException("PRINT 手続きは SQL Server でのみ復元できます。");}
        if(definition.IsInlineTableFunction){throw new NotSupportedException("表を返す関数は、MySQL にはありません。");}
        var name=this.Relation(definition.Schema,definition.Name);
        if(definition.IsView){return [this.View(name,definition,select)];}
        if(definition.EmptyResultCheck is not null){throw new NotSupportedException("0行時の通知と THROW は SQL Server でのみ復元できます。");}
        return ["CREATE PROCEDURE "+name+"("+this.ParameterList(definition.Parameters,"IN ")+") READS SQL DATA"+Defaults(definition.Parameters,this)+" BEGIN "+select+"; END"];
    }
    internal override IReadOnlyList<string> Scalar(NativeScalarFunction function){
        if(function.DiagramFlags is not null||function.NativeSnapshotLanguage is not null||function.ExecuteAsOwner){throw new NotSupportedException("SQL Server にしか無い機能を使うため、ほかの製品の SQL には書けません。");}
        this.noted=MySqlNotes.None;
        if(function.Parameters.FirstOrDefault(static parameter=>parameter.IsOutput||parameter.DefaultValue is not null) is{} special){throw new NotSupportedException("関数の出力引数と、既定値のある引数は、MySQL の形で書けません。 "+special.Name);}
        var type=NativeTypeSource.Parse(function.ReturnSqlType);
        string text;
        if(function.Statements.IsEmpty){
            this.Begin(function.Parameters);
            _=this.types.Of(function.Result);
            text="RETURN "+this.ConvertTo(function.Result,null,type);
        }else{text=this.FunctionBody(function);}
        this.Report(CompatibilityObjectKind.ScalarFunction,function.Schema,function.Name,function.Parameters);
        return ["CREATE FUNCTION "+this.Relation(function.Schema,function.Name)+"("+this.ParameterList(function.Parameters)+") RETURNS "+Type(type)+" READS SQL DATA "+text];
    }

    // ---- 選ぶ列 ----
    // MySQL の計算は、整数を bigint、小数を桁の多い decimal で返す。同じ型の列になるように、型を書く。
    private protected override string Item(NativeExpression expression,string text){
        if(expression is NativeColumnExpression&&this.types.Find(expression) is null){return text;}
        var type=this.types.Get(expression);
        if(type==NativeExpressionTypes.Condition){throw new NotSupportedException("条件は、そのままでは結果の列にできません。");}
        if(SqlTypeRules.IsString(type)){
            var value=this.Text(expression,text);
            return expression is NativeColumnExpression&&value==text||MySqlSupport.Collation(type.Collation??given?.DefaultCollation??"") is not{} rule?value:value+" COLLATE "+rule;
        }
        // 表や内側の問い合わせの列と、書き出した関数の結果は、もう型が付いている。ANY_VALUE は、関数の結果の int を bigint にするので、型を書く。
        return expression is NativeColumnExpression||expression is NativeScalarCall&&text.StartsWith('`')?text:Typed(type,text);
    }
    /// <summary>文字のほかの値を、その型の列になる形にする。</summary>
    private static string Typed(SqlTypeDescriptor type,string text){
        var name=Type(type);
        return type.Name switch{
            "bit" or "tinyint" or "smallint" or "int" or "bigint" or "null"=>Checked(type,text),
            "binary" or "varbinary" or "image" or "uniqueidentifier"=>text,
            // 値はもう型の範囲に入っている。
            "decimal" when text.StartsWith(FormattableString.Invariant($"{MySqlSupport.Prefix}decimal_{type.Precision}_{type.Scale}("),StringComparison.Ordinal)&&IsCall(text)=>text,
            _=>Cast(text,name=="datetime"?"datetime(0)":name)
        };
    }
    private static string Cast(string text,string type){
        type=type.ToUpperInvariant();
        return text.StartsWith("CAST(",StringComparison.Ordinal)&&text.EndsWith(" AS "+type+")",StringComparison.Ordinal)&&IsCall(text)?text:"CAST("+text+" AS "+type+")";
    }
    /// <summary>範囲を確かめて、その型にする。入らない値はエラーになる。</summary>
    private static string Checked(SqlTypeDescriptor type,string text){
        var name=type.Name switch{
            "decimal"=>FormattableString.Invariant($"decimal_{type.Precision??18}_{type.Scale??0}"),
            "null"=>"int",
            "datetime2" or "datetimeoffset"=>FormattableString.Invariant($"datetime2_{Digits(type)}"),
            _=>type.Name
        };
        _=Type(type);
        return text.StartsWith(MySqlSupport.Prefix+name+"(",StringComparison.Ordinal)&&IsCall(text)?text:Support(name,text);
    }
    private static string Support(string name,params string[] arguments)=>MySqlSupport.Prefix+name+"("+string.Join(",",arguments)+")";
    // 全体が1つの呼び出しか。最初の ( に対応する ) が、いちばん後ろにあること。
    private static bool IsCall(string text){
        var depth=0;
        var quote='\0';
        for(var index=0;index<text.Length;index++){
            var letter=text[index];
            if(quote!='\0'){if(letter==quote){quote='\0';}}
            else if(letter is '\'' or '`'){quote=letter;}
            else if(letter=='('){depth++;}
            else if(letter==')'&&--depth==0){return index==text.Length-1;}
        }
        return false;
    }

    // ---- まとめる・重複を除く・並べる ----
    // 文字のキーは、大文字と小文字や、後ろの空白の違いを無視してまとめる。値は、まとめた行のどれか1つから取る。
    private protected override string GroupKey(NativeExpression key)=>this.RowKey(key,this.Expression(key,this.appliedColumns is null?this.RowAlias("q"):null),"まとめる");
    private protected override string GroupValue(NativeExpression expression,NativeGroup? group){
        if(group is null){return base.GroupValue(expression,group);}
        var (keys,row)=(this.groupKeys,this.groupRow);
        this.groupKeys=null;
        this.groupRow=this.appliedColumns is null?this.RowAlias("q"):null;
        try{
            var values=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var key in group.Keys.Where(static key=>key is not NativeColumnExpression).Concat(group.Keys.Where(key=>SqlTypeRules.IsString(this.types.Get(key))))){
                var text=this.Expression(key);
                var value="ANY_VALUE("+text+")";
                values[text]=group.Rollup?"(CASE WHEN GROUPING("+this.GroupKey(key)+")=0 THEN "+value+" END)":value;
            }
            this.groupKeys=values;
            return base.GroupValue(expression,group);
        }finally{(this.groupKeys,this.groupRow)=(keys,row);}
    }
    private T Ungrouped<T>(Func<T> write,bool keepsRow){
        var (keys,row)=(this.groupKeys,this.groupRow);
        this.groupKeys=null;
        if(!keepsRow){this.groupRow=null;}
        try{return write();}finally{(this.groupKeys,this.groupRow)=(keys,row);}
    }
    /// <summary>行どうしが等しいかを比べるときの、1つの値。文字は後ろの空白を落とし、照合順序を付ける。</summary>
    private string RowKey(NativeExpression expression,string text,string purpose)=>this.RowKey(this.types.Get(expression),text,purpose);
    private string RowKey(SqlTypeDescriptor type,string text,string purpose){
        if(SqlTypeRules.IsBinary(type)){throw new NotSupportedException("バイト列は、比べ方が製品で違うため、"+purpose+"ことができません。");}
        if(!SqlTypeRules.IsString(type)){return text;}
        var name=this.Collation(type);
        return "("+(SqlCollation.Get(name).IgnoresTrailingSpaces?"RTRIM("+text+")":text)+" COLLATE "+Rule(name)+")";
    }
    private string Rule(string collation){
        if(MySqlSupport.IsJapanese(collation)){this.noted|=MySqlNotes.Japanese;}
        return MySqlSupport.Collation(collation)??throw new NotSupportedException("同じ比べ方の照合順序が MySQL にありません。 "+collation);
    }
    /// <summary>大小を、文字の番号でなく UTF-16 の順で決める型か。補助文字の並ぶ位置が違う。</summary>
    private bool IsUtf16Order(SqlTypeDescriptor type)=>SqlTypeRules.IsUnicode(type)&&SqlCollation.Get(this.Collation(type)).IsBinary;
    private static string Utf16Order(string text)=>"CAST(CONVERT("+text+" USING utf16) AS BINARY)";
    private static SqlTypeDescriptor[] Row(IReadOnlyDictionary<string,SqlTypeDescriptor?> row,IEnumerable<string> columns)=>
        [..columns.Select(name=>row.GetValueOrDefault(name)??throw new NotSupportedException("列の型が決まらないため、行を比べられません。 "+name))];
    private protected override bool SeparatesDistinct(NativeDistinct distinct)=>this.types.Before(distinct).Values.Any(static type=>type is null||SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type));
    private protected override string Distinct(NativeDistinct distinct,string sql,string[] columns)=>this.Distinct(sql,columns,Row(this.types.Before(distinct),columns));
    // DISTINCT は、列の照合順序でしか比べられない。文字の列があれば、比べる値でまとめる。
    private string Distinct(string sql,string[] columns,SqlTypeDescriptor[] row){
        var alias=this.RowAlias("d");
        if(!row.Any(SqlTypeRules.IsString)){
            foreach(var type in row){_=this.RowKey(type,"","重複を除く");}
            return "SELECT DISTINCT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(alias);
        }
        var names=columns.Select(name=>alias+"."+this.Quote(name)).ToArray();
        return "SELECT "+string.Join(",",names.Select((name,index)=>SqlTypeRules.IsString(row[index])?"ANY_VALUE("+name+") AS "+this.Quote(columns[index]):name))
            +" FROM ("+sql+")"+this.As(alias)+" GROUP BY "+string.Join(",",names.Select((name,index)=>this.RowKey(row[index],name,"重複を除く")));
    }
    private protected override string SetOperation(NativeSetOperation set,string left,string right,string[] columns){
        var (row,other)=(Row(this.types.Before(set),columns),Row(this.types.After(set.Right),columns));
        var common=row.Zip(other,SqlTypeRules.Common).ToArray();
        left=Widen(left,row);
        right=Widen(right,other);
        if(set.Operator=="Concat"){return left+" UNION ALL "+right;}
        // 比べ方の決まりは、列の型ごとに同じ所で確かめる。
        foreach(var type in common){_=this.RowKey(type,"","比べる");}
        if(!common.Any(SqlTypeRules.IsString)){return base.SetOperation(set,left,right,columns);}
        if(set.Operator=="Union"){return this.Distinct(left+" UNION ALL "+right,columns,common);}
        var (first,second)=(this.RowAlias("a"),this.RowAlias("b"));
        var same=string.Join(" AND ",columns.Select((name,index)=>this.RowKey(common[index],first+"."+this.Quote(name),"比べる")+" <=> "+this.RowKey(common[index],second+"."+this.Quote(name),"比べる")));
        return this.Distinct("SELECT "+this.ColumnList(columns)+" FROM ("+left+")"+this.As(first)+" WHERE "+(set.Operator=="Intersect"?"":"NOT ")
            +"EXISTS (SELECT 1 FROM ("+right+")"+this.As(second)+" WHERE "+same+")",columns,common);

        // 両側の型が違えば、共通の型へそろえる。
        string Widen(string sql,SqlTypeDescriptor[] actual){
            if(actual.Zip(common).All(static pair=>pair.First with{Collation=null}==pair.Second with{Collation=null})){return sql;}
            var list=columns.Select((name,index)=>{
                var (text,column)=(this.Quote(name),new NativeColumnExpression(name));
                if(actual[index] with{Collation=null}==common[index] with{Collation=null}){return text;}
                var converted=this.types.Add(new NativeSqlConversion(common[index].ToString(),column),common[index]);
                return this.Item(converted,this.ConvertValue(this.types.Add(column,actual[index]),text,actual[index],common[index]))+" AS "+text;
            });
            return "SELECT "+string.Join(",",list)+" FROM ("+sql+")"+this.As(this.RowAlias("s"));
        }
    }
    private protected override string OrderKey(NativeExpression expression,string? qualifier=null){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        this.NoteOrder(type);
        var text=this.Expression(expression,qualifier);
        if(this.IsUtf16Order(type)){return Utf16Order(SqlCollation.Get(this.Collation(type)).IgnoresTrailingSpaces?"RTRIM("+text+")":text);}
        return this.RowKey(type,text,"並べる");
    }
    // 並べ替えのキーは結果の列を指す。式の中では元の表の列も読まれるので、列の名前だけのとき以外は、外側で並べる。
    // 結果に出ない列で並べるときは、直前の SELECT が列を選ぶだけの形になっているので、そこで並べる(外側からは見えない)。
    private protected override string Ordered(string sql,string[] columns,IReadOnlyList<NativeOrdering> orders)=>
        orders.All(order=>order.Expression is not NativeColumnExpression{OuterDepth:0} key||columns.Contains(key.Name,StringComparer.Ordinal))
            &&orders.Any(order=>order.Expression is not NativeColumnExpression||SqlTypeRules.IsString(this.types.Get(order.Expression)))
            ?"SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("o"))+this.Order(orders):base.Ordered(sql,columns,orders);
}

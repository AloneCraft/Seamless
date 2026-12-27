using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// PostgreSQL の SQL を書く。意味の並びは「SqlServerWriter が書く T-SQL の意味」なので、同じ答えになる PostgreSQL の式へ直す。
/// 型 T の式を書いた文は、いつも PostgreSQL の対応する型で、値も T の桁に合っている。同じ答えにできない形は、理由を付けて断る。
/// </summary>
internal sealed partial class PostgreSqlWriter(NativeTypeSource source):SqlWriter{
    // 名前の長さの上限(バイト数)。PostgreSQL は、超えた分を黙って切る。
    private const int maximumNameBytes=63;
    private NativeExpressionTypes types=new(source);
    // PostgreSQL から取り込んだ DB では、decimal(38,20) は桁の決まりが無い小数。
    private readonly bool? fromPostgreSql=source.FromPostgreSql??=source.Catalog is{} known&&PostgreSqlTypes.UsesOwnText(known)!=false;
    /// <summary>書き込むとトリガーが動く表。</summary>
    internal IReadOnlySet<(string Schema,string Table)> Triggered{get;init;}=new HashSet<(string Schema,string Table)>();
    /// <summary>利用者が書き出しから外した、ビューや手続きの名前。</summary>
    internal IReadOnlySet<string> Excluded{get;init;}=new HashSet<string>();
    // 引数の書き方。
    private readonly Dictionary<string,string> parameters=new(StringComparer.OrdinalIgnoreCase);
    // まとめた結果の中で、文字のキーを書き換える先。
    private Dictionary<string,string>? groupKeys;
    internal override string Quote(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if(name.Contains('\0',StringComparison.Ordinal)||Encoding.UTF8.GetByteCount(name)>maximumNameBytes){
            throw new NotSupportedException("PostgreSQL の名前は63バイトまでです。 "+name);
        }
        return "\""+name.Replace("\"","\"\"",StringComparison.Ordinal)+"\"";
    }
    // スキーマの名前が空なら、手続きの中だけの表。
    internal override string Relation(string schema,string name)=>schema.Length==0?this.WorkRelation(name):this.Quote(schema)+"."+this.Quote(name);
    internal override IReadOnlyList<string> Prerequisites(IEnumerable<string> statements)=>PostgreSqlSupport.Statements(statements);
    internal override IEnumerable<string> Schemas(IEnumerable<string> names)=>names.Select(name=>"CREATE SCHEMA IF NOT EXISTS "+this.Quote(name)+";");
    private protected override bool Supports(SqlFeature feature)=>true;
    private protected override string Parameter(string name)=>this.parameters.GetValueOrDefault(name)??throw new NotSupportedException("引数の型が決まらないため、PostgreSQL の SQL には書けません。 "+name);
    private protected override (string Before,string After) RowLimit(string count,bool percent)=>percent
        ?throw new NotSupportedException("割合で先頭の行を取る指定は、PostgreSQL にはありません。")
        // 数が NULL のとき、PostgreSQL は全部の行を返す。SQL Server と同じくエラーにする。
        :(""," LIMIT "+(count.All(char.IsAsciiDigit)?count:"COALESCE("+count+",-1)"));
    private protected override string NullOrder(bool descending)=>descending?" NULLS LAST":" NULLS FIRST";
    private protected override string CountFunction(bool big)=>big?"COUNT_BIG":"COUNT";

    // ---- 型 ----
    internal override string Type(string type,int? capacity=null){
        if(capacity is not null){return "varchar("+capacity.Value.ToString(CultureInfo.InvariantCulture)+")";}
        return type switch{
            "System.Boolean" or "Seamless.Database.SqlServer.Types.Bit"=>"boolean",
            "System.Byte"=>TinyInt,
            "System.SByte" or "System.Int16"=>"smallint",
            "System.UInt16" or "System.Int32"=>"integer",
            "System.UInt32" or "System.Int64"=>"bigint",
            "System.UInt64"=>"numeric(20,0)",
            "System.String"=>"text",
            "System.Char"=>"character(1)",
            "System.Byte[]"=>"bytea",
            "System.Guid"=>"uuid",
            _=>throw new NotSupportedException("PostgreSQL の対応する型がありません。 "+type)
        };
    }
    private const string TinyInt=PostgreSqlSupport.Schema+".tinyint";
    /// <summary>文字として比べ、変換できる型か。xml は、そのまま渡すことだけができる。</summary>
    private static bool IsCharacters(SqlTypeDescriptor type)=>type.Name!="xml"&&SqlTypeRules.IsString(type);
    /// <summary>SQL Server の型に対応する PostgreSQL の型。</summary>
    internal static string Type(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>"boolean",
        "tinyint"=>TinyInt,
        "smallint"=>"smallint",
        "int" or "null"=>"integer",
        "bigint"=>"bigint",
        "decimal" when type==NativeTypeSource.OpenDecimal=>"numeric",
        "decimal"=>FormattableString.Invariant($"numeric({type.Precision??18},{type.Scale??0})"),
        "money"=>"numeric(19,4)",
        "smallmoney"=>"numeric(10,4)",
        "real"=>"real",
        "float"=>"double precision",
        "varchar" or "nvarchar" when type.Length is>0 and var length=>FormattableString.Invariant($"varchar({length})"),
        "varchar" or "nvarchar" or "text" or "ntext"=>"text",
        "char" or "nchar"=>FormattableString.Invariant($"character({type.Length??1})"),
        "binary" or "varbinary" or "image"=>"bytea",
        "uniqueidentifier"=>"uuid",
        "xml"=>"xml",
        "date"=>"date",
        "datetime"=>"timestamp(3)",
        "smalldatetime"=>"timestamp(0)",
        // 7桁目は PostgreSQL に無い。0でない行は、行を書き出すときに止める。
        "datetime2"=>FormattableString.Invariant($"timestamp({Math.Min(type.Scale??7,(byte)6)})"),
        "time"=>FormattableString.Invariant($"time({Math.Min(type.Scale??7,(byte)6)})"),
        _=>throw new NotSupportedException("同じ動きをする型が PostgreSQL にありません。 "+type)
    };
    private string Collation(SqlTypeDescriptor type)=>type.Collation??source.DefaultCollation;

    // ---- 定義 ----
    internal override string SelectOf(NativeQueryDefinition definition){
        this.Begin(definition.Parameters);
        return this.Program(definition.Plpgsql) is null?this.Select(definition):"";
    }
    private string Select(NativeQueryDefinition definition){
        var recursion=definition.Query.RecursiveCte is{} cte?this.Recursion(cte):"";
        this.returned=this.types.Query(definition.Query);
        return recursion+base.SelectOf(definition);
    }
    // 結果の列の型。表を返す関数の宣言に使う。
    private Dictionary<string,SqlTypeDescriptor?> returned=[];
    // 1つの定義を書き始める。型と引数は、定義ごとに決まる。
    private void Begin(IReadOnlyList<NativeParameter> inputs)=>this.Begin(inputs,null);
    // named があれば、引数はその名前の変数で読む。
    private void Begin(IReadOnlyList<NativeParameter> inputs,Func<string,string>? named){
        this.types=new(source);
        this.groupKeys=null;
        this.parameters.Clear();
        for(var index=0;index<inputs.Count;index++){
            var type=this.ParameterType(inputs[index]);
            this.types.Variables[inputs[index].Name]=type;
            // PostgreSQL は、引数の長さと桁を無視する。使う所で宣言の型へ直す。
            this.parameters[inputs[index].Name]=named?.Invoke(inputs[index].Name)??Declared("$"+(index+1).ToString(CultureInfo.InvariantCulture),type,this.CountsUtf16(type));
        }
    }
    private static string Declared(string value,SqlTypeDescriptor type,bool utf16)=>type.Name switch{
        "decimal" when type==NativeTypeSource.OpenDecimal=>value,
        "decimal" or "char" or "nchar" or "datetime2"=>value+"::"+Type(type),
        "money" or "smallmoney"=>Money(value,type),
        "datetime"=>PostgreSqlSupport.Schema+".to_datetime("+value+")",
        "varchar" or "nvarchar" when type.Length>0=>utf16?Head(value,type.Length.Value):value+"::"+Type(type),
        _=>value
    };
    private SqlTypeDescriptor ParameterType(NativeParameter parameter){
        if(NativeTypeSource.Declared(parameter) is{} declared){return source.Settle(declared);}
        return parameter.ClrType switch{
            "System.String"=>SqlTypeRules.NVarChar(-1,null),
            "System.Decimal"=>throw new NotSupportedException("引数の桁が分かりません。 "+parameter.Name),
            _=>throw new NotSupportedException("引数の型を PostgreSQL の型に直せません。 "+parameter.Name)
        };
    }
    // PostgreSQL では、結果の列と同じ名前の引数を作れない。そのときだけ、引数の名前に元と同じ @ を付ける。
    private string ParameterName(string name,IEnumerable<string> columns)=>this.Quote((columns.Contains(name)?"@":"")+name);
    private string ParameterList(IReadOnlyList<NativeParameter> inputs,IReadOnlyList<(string Name,string Type)> row){
        var items=new List<string>();
        for(var index=0;index<inputs.Count;index++){
            var parameter=inputs[index];
            var type=this.types.Variables[parameter.Name];
            var text=(parameter.IsOutput?"INOUT ":"")+this.ParameterName(parameter.Name,row.Select(static column=>column.Name))+" "+Type(type);
            if(parameter.DefaultValue is{} value){
                _=this.types.Of(value);
                text+=" DEFAULT "+this.ConvertTo(value,null,type);
            }else if(inputs.Take(index).Any(static earlier=>earlier.DefaultValue is not null)){
                // PostgreSQL では、既定値のある引数の後ろの引数にも、既定値が要る。出力だけは、省略しても答えが変わらない。
                if(!parameter.IsOutput){throw new NotSupportedException("既定値のある引数の後ろに、既定値の無い引数があるため、PostgreSQL の形で書けません。 "+parameter.Name);}
                text+=" DEFAULT NULL";
            }
            items.Add(text);
        }
        return string.Join(",",items);
    }
    internal override IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select){
        if(definition.IsProcedure){
            // 呼び出す手続きを途中で書くことがある。書き終えたら、元の手続きの表へ戻す。
            var enclosing=source.WorkTables;
            source.WorkTables=definition.ProcedureStatements.IsDefault||this.Program(definition.Plpgsql) is not null?[]:[..WorkTables(definition.ProcedureStatements)];
            try{return this.Procedure(definition,select);}finally{source.WorkTables=enclosing;}
        }
        if(this.Program(definition.Plpgsql) is{} program){return [this.RowFunction(definition,program)];}
        if(!definition.IsView&&!definition.IsInlineTableFunction){throw new NotSupportedException("この定義は、PostgreSQL の形で書けません。");}
        var name=this.Relation(definition.Schema,definition.Name);
        if(definition.IsView){return [this.View(name,definition,select)];}
        if(definition.Query.Stages.Any(static stage=>stage is NativeOrder)){throw new NotSupportedException("表を返す関数の行順序を保証できません。");}
        var row=this.returned.Select(static column=>(column.Key,Type(column.Value??throw new NotSupportedException("結果の列の型が決まりません。 "+column.Key)))).ToArray();
        return ["CREATE FUNCTION "+name+"("+this.ParameterList(definition.Parameters,row)+") RETURNS TABLE("+this.ColumnTypes(row)+") LANGUAGE sql STABLE BEGIN ATOMIC "+select+"; END;"];
    }
    internal override IReadOnlyList<string> Scalar(NativeScalarFunction function){
        if(function.DiagramFlags is not null){throw new NotSupportedException("SQL Server の図の機能があるかを数で返す関数です。PostgreSQL には、図の機能がありません。");}
        if(function.NativeSnapshotLanguage is not null||function.ExecuteAsOwner){throw new NotSupportedException("SQL Server にしか無い機能を使うため、ほかの製品の SQL には書けません。");}
        var type=source.Settle(NativeTypeSource.Parse(function.ReturnSqlType));
        var stability=this.rule==TableRule.Function?" IMMUTABLE":" STABLE";
        if(this.Program(function.Plpgsql) is{} program){
            this.WriteFlow(function.Parameters,program,type,[]);
            // 元の関数と同じく、問い合わせを組み立てるときに先に計算されないようにする。
            return [Head()+" LANGUAGE plpgsql"+(this.rule==TableRule.Function?" IMMUTABLE":"")+" AS "+this.Body()];
        }
        if(!function.Statements.IsEmpty){
            this.BeginBody(function.Parameters);
            this.indent=0;
            this.Statements([..function.Statements.SelectMany(Steps)]);
            this.indent=1;
            _=this.types.Of(function.Result);
            this.Line("RETURN "+Exact(this.ConvertTo(function.Result,null,type),type)+";");
            return [Head()+" LANGUAGE plpgsql"+stability+" AS "+this.Body()];
        }
        this.Begin(function.Parameters);
        _=this.types.Of(function.Result);
        var result=Exact(this.ConvertTo(function.Result,null,type),type);
        return [Head()+" LANGUAGE sql"+stability+" RETURN "+result+";"];

        string Head()=>"CREATE FUNCTION "+this.Relation(function.Schema,function.Name)+"("+this.ParameterList(function.Parameters,[])+") RETURNS "+Type(type);
        // 関数の文を、手続きの文と同じ並びに直す。
        static IEnumerable<NativeScalarStatement> Steps(NativeScalarStatement statement)=>statement switch{
            NativeScalarDeclare declaration=>[new NativeProcedureDeclare(declaration.Name,declaration.SqlType),new NativeScalarSet(declaration.Name,declaration.Initial)],
            NativeScalarSelectAssignment{Query.Stages:[..,NativeSelect select]} assignment=>[new NativeProcedureAssignment(
                new(assignment.Query,[..select.Columns.Select(static column=>new NativeColumnExpression(column.Name))]),assignment.Targets)],
            NativeScalarIf branch=>[branch with{WhenTrue=[..branch.WhenTrue.SelectMany(Steps)],WhenFalse=[..branch.WhenFalse.SelectMany(Steps)]}],
            _=>[statement]
        };
    }

    // ---- 選ぶ列 ----
    // 集約や演算を通ると、桁と長さの情報が消える。同じ型の列になるように、型を書く。
    private protected override string Item(NativeExpression expression,string text){
        // 表や内側の問い合わせの列は、もう型が付いている。
        if(expression is NativeColumnExpression&&!text.EndsWith(')')){
            if(this.types.Find(expression) is{} column){_=Type(column);}
            return text;
        }
        var type=this.types.Get(expression);
        if(type==NativeExpressionTypes.Condition){throw new NotSupportedException("条件は、そのままでは結果の列にできません。");}
        text=Exact(text,type);
        return IsCharacters(type)?text+" COLLATE "+PostgreSqlSupport.Collation(this.Collation(type)):text;
    }
    // 桁や長さを持つ型と、型の決まらない定数にだけ、型を書く。
    private static string Exact(string text,SqlTypeDescriptor type){
        var name=Type(type);
        if(type==NativeTypeSource.OpenDecimal){return text;}
        return type.Name is "decimal" or "money" or "smallmoney" or "datetime" or "datetime2" or "smalldatetime" or "time" or "null"||IsCharacters(type)?Cast(text,name):text;
    }
    private static string Cast(string text,string type)=>text.EndsWith("::"+type,StringComparison.Ordinal)?text:text+"::"+type;

    // ---- まとめる・重複を除く・並べる ----
    // 文字のキーは、後ろの空白の違いを無視してまとめる。値は、まとめた行のどれか1つから取る。
    private protected override string GroupKey(NativeExpression key)=>this.RowKey(key,this.Expression(key),"まとめる");
    private protected override string GroupValue(NativeExpression expression,NativeGroup? group){
        if(group is null){return base.GroupValue(expression,group);}
        var keys=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var key in group.Keys.Where(key=>IsCharacters(this.types.Get(key)))){
            var text=this.Expression(key);
            var value="any_value("+text+")";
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
    /// <summary>行どうしを比べるときの、1つの値。文字は後ろの空白を落とす。</summary>
    private string RowKey(NativeExpression expression,string text,string purpose){
        var type=this.types.Get(expression);
        var key=this.RowKey(type,text,purpose);
        // 列の照合順序は、列に付いている。ほかの式は、ここで付ける。
        return IsCharacters(type)&&(expression is not NativeColumnExpression||source.Catalog is null)?"("+key+" COLLATE "+PostgreSqlSupport.Collation(this.Collation(type))+")":key;
    }
    private string RowKey(SqlTypeDescriptor type,string text,string purpose){
        if(type.Name=="xml"){throw new NotSupportedException("xml は、値を比べられないため、"+purpose+"ことができません。");}
        if(SqlTypeRules.IsBinary(type)){throw new NotSupportedException("バイト列は、比べ方が製品で違うため、"+purpose+"ことができません。");}
        return IsCharacters(type)&&!this.IsOrdinal(type)?"rtrim("+text+")":text;
    }
    /// <summary>大小を、文字の番号でなく UTF-16 の順で決める型か。補助文字の並ぶ位置が違う。</summary>
    private bool IsUtf16Order(SqlTypeDescriptor type)=>SqlTypeRules.IsUnicode(type)&&SqlCollation.Get(this.Collation(type)).IsBinary;
    private static string Utf16Order(string text)=>Support+"utf16_order("+text+")";
    private bool IsOrdinal(SqlTypeDescriptor type)=>!SqlCollation.Get(this.Collation(type)).IgnoresTrailingSpaces;
    private SqlTypeDescriptor[] RowTypes(NativeQueryStage stage,IEnumerable<string> columns){
        var row=this.types.Before(stage);
        return [..columns.Select(name=>row.GetValueOrDefault(name)??throw new NotSupportedException("列の型が決まらないため、重複を除けません。 "+name))];
    }
    private protected override bool SeparatesDistinct(NativeDistinct distinct)=>this.types.Before(distinct).Values.Any(static type=>type is null||SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type));
    private protected override string Distinct(NativeDistinct distinct,string sql,string[] columns)=>this.Distinct(sql,columns,this.RowTypes(distinct,columns));
    // DISTINCT は後ろの空白を区別するので、文字の列があれば DISTINCT ON で、比べる値を書く。
    private string Distinct(string sql,string[] columns,SqlTypeDescriptor[] row){
        var keys=columns.Select((name,index)=>this.RowKey(row[index],this.Quote(name),"重複を除く")).ToArray();
        return "SELECT DISTINCT "+(row.Any(SqlTypeRules.IsString)?"ON ("+string.Join(",",keys)+") ":"")+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("d"));
    }
    private protected override string SetOperation(NativeSetOperation set,string left,string right,string[] columns){
        var row=this.RowTypes(set,columns);
        var other=this.types.After(set.Right);
        var common=columns.Select((name,index)=>NativeTypeSource.Common(row[index],other.GetValueOrDefault(name)??throw new NotSupportedException("列の型が決まらないため、集合演算を書けません。 "+name))).ToArray();
        left=Widen(left,row);
        right=Widen(right,[..columns.Select(name=>other[name]!)]);
        if(set.Operator=="Concat"){return left+" UNION ALL "+right;}
        if(set.Operator=="Union"&&common.Any(SqlTypeRules.IsString)){return this.Distinct(left+" UNION ALL "+right,columns,common);}
        // 比べ方の決まりは、列の型ごとに同じ所で確かめる。
        foreach(var type in common){_=this.RowKey(type,"","比べる");}
        if(!common.Any(SqlTypeRules.IsString)){return base.SetOperation(set,left,right,columns);}
        var (first,second)=(this.RowAlias("a"),this.RowAlias("b"));
        var same=string.Join(" AND ",columns.Select((name,index)=>this.RowKey(common[index],first+"."+this.Quote(name),"比べる")+" IS NOT DISTINCT FROM "+this.RowKey(common[index],second+"."+this.Quote(name),"比べる")));
        return this.Distinct("SELECT "+this.ColumnList(columns)+" FROM ("+left+")"+this.As(first)+" WHERE "+(set.Operator=="Intersect"?"":"NOT ")
            +"EXISTS (SELECT 1 FROM ("+right+")"+this.As(second)+" WHERE "+same+")",columns,common);

        // 両側の型が違えば、共通の型へそろえる。
        string Widen(string sql,SqlTypeDescriptor[] actual){
            if(actual.Select(static (type,_)=>type).Zip(common).All(static pair=>Type(pair.First)==Type(pair.Second))){return sql;}
            var list=columns.Select((name,index)=>{
                var text=this.Quote(name);
                return Type(actual[index])==Type(common[index])?text:Exact(this.ConvertValue(this.types.Add(new NativeColumnExpression(name),actual[index]),text,actual[index],common[index]),common[index])+" AS "+text;
            });
            return "SELECT "+string.Join(",",list)+" FROM ("+sql+")"+this.As(this.RowAlias("s"));
        }
    }
    private protected override string OrderKey(NativeExpression expression,string? qualifier=null){
        var type=this.types.Get(expression);
        if(type.Name=="uniqueidentifier"){throw new NotSupportedException("uniqueidentifier の並び順は、製品で違います。");}
        var text=this.Expression(expression,qualifier);
        return this.IsUtf16Order(type)?Utf16Order(this.RowKey(type,text,"並べる")):this.RowKey(expression,text,"並べる");
    }
    // PostgreSQL の ORDER BY では、結果の列の名前を式の中で使えない。文字の列で並べるときは、外側で並べる。
    // 結果に出ない列で並べるときは、直前の SELECT が列を選ぶだけの形になっているので、そこで並べる(外側からは見えない)。
    private protected override string Ordered(string sql,string[] columns,IReadOnlyList<NativeOrdering> orders)=>
        orders.All(order=>order.Expression is not NativeColumnExpression{OuterDepth:0} key||columns.Contains(key.Name,StringComparer.Ordinal))
            &&orders.Any(order=>IsCharacters(this.types.Get(order.Expression)))?"SELECT "+this.ColumnList(columns)+" FROM ("+sql+")"+this.As(this.RowAlias("o"))+this.Order(orders):base.Ordered(sql,columns,orders);
}

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Compilation;

/// <summary>書き出す DB の、列・関数の SQL の型。目録があれば、そこに記録した型を使う。</summary>
internal sealed class NativeTypeSource(DatabaseCatalog? catalog,NativeDatabaseDefinition database){
    private readonly Dictionary<(string Schema,string Table,string Column),DatabaseType> columns=(from schema in catalog?.Schemas??[]
        from relation in schema.Tables.Select(static table=>(table.Name,table.Columns)).Concat(schema.Views.Select(static view=>(view.Name,view.Columns)))
        from column in relation.Columns
        select ((schema.Name,relation.Name,column.Name),column.Type)).ToDictionary();
    internal static string BaseCollation{get;}=SqlServer.Functions.SqlCollation.Default.Name;
    internal string DefaultCollation{get;}=catalog?.DefaultCollation??BaseCollation;
    internal DatabaseCatalog? Catalog=>catalog;
    /// <summary>桁の決まりが無い小数。値ごとに桁が違い、型を変えずにそのまま使う。</summary>
    internal static SqlTypeDescriptor OpenDecimal{get;}=SqlTypeRules.Decimal(38,20) with{Length=0};
    /// <summary>PostgreSQL から取り込んだ物を、PostgreSQL へ書くか。小数の桁と文字の長さに、SQL Server の上限が無い。</summary>
    internal bool? FromPostgreSql{get;set;}
    /// <summary>目録や署名では、桁の決まりが無い小数を decimal(38,20) と書いてある。</summary>
    internal SqlTypeDescriptor Settle(SqlTypeDescriptor type)=>this.FromPostgreSql==true&&type is{Name:"decimal",Precision:38,Scale:20}?OpenDecimal:type;
    /// <summary>2つの型の、共通の型。</summary>
    internal static SqlTypeDescriptor Common(SqlTypeDescriptor left,SqlTypeDescriptor right)=>
        left==OpenDecimal&&SqlTypeRules.IsExactNumeric(right)||right==OpenDecimal&&SqlTypeRules.IsExactNumeric(left)?OpenDecimal:SqlTypeRules.Common(left,right);
    /// <summary>書いている手続きの中だけの表。スキーマの名前は空で、DB の表の一覧には無い。</summary>
    internal ImmutableArray<NativeProcedureWorkTable> WorkTables{get;set;}=[];
    private SqlTypeDescriptor? WorkColumn(string table,string column)=>this.WorkTables.FirstOrDefault(item=>item.Name==table)?.Columns.FirstOrDefault(item=>item.Name==column) is{} found
        ?Parse(found.SqlType,found.Collation??this.DefaultCollation):null;
    internal NativeScalarFunction? Function(string schema,string name)=>database.ScalarFunctions.FirstOrDefault(item=>
        item.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
    internal NativeQueryDefinition? Procedure(string schema,string name)=>database.Queries.FirstOrDefault(item=>item.IsProcedure
        &&item.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
    internal NativeTable? Table(string schema,string name)=>database.Tables.FirstOrDefault(item=>item.Schema==schema&&item.Name==name);
    /// <summary>主キーか一意の決まりに入る列か。目録が無く、決まりを読み取れない表では、入ると見なす。</summary>
    internal bool IsUnique(string schema,string table,string column){
        if(schema.Length==0){return this.WorkTables.Any(item=>item.Name==table&&item.Keys.Any(key=>key.Columns.Contains(column)));}
        if(this.Table(schema,table)?.PrimaryKey.Contains(column)==true){return true;}
        if(catalog?.Schemas.FirstOrDefault(item=>item.Name==schema)?.Tables.FirstOrDefault(item=>item.Name==table) is not{} known){return this.Table(schema,table) is not{SourceFeatures:null};}
        return known.UniqueKeys.Any(key=>key.Columns.Any(item=>item.Name==column))
            ||(known.AdditionalIndexes??[]).Any(index=>index.Definition is null or{IsUnique:true}&&index.Definition?.Keys.All(item=>item.Name!=column)!=true);
    }
    internal SqlTypeDescriptor? Column(string schema,string table,NativeColumn column)=>
        this.Settled(schema.Length==0?this.WorkColumn(table,column.Name):this.columns.TryGetValue((schema,table,column.Name),out var type)?Describe(type,this.DefaultCollation):Describe(column));
    internal SqlTypeDescriptor? Column(string schema,string table,string column)=>
        this.Settled(schema.Length==0?this.WorkColumn(table,column):this.columns.TryGetValue((schema,table,column),out var type)?Describe(type,this.DefaultCollation)
            :database.Tables.FirstOrDefault(item=>item.Schema==schema&&item.Name==table)?.Columns.FirstOrDefault(item=>item.Name==column) is{} native?Describe(native):null);
    private SqlTypeDescriptor? Settled(SqlTypeDescriptor? type)=>type is null?null:this.Settle(type);
    internal static SqlTypeDescriptor? Describe(DatabaseType type,string collation){
        if(type.SqlTypeName is not{} name){return null;}
        var length=type.MaximumLength;
        if(length is null&&name is "varchar" or "nvarchar" or "varbinary" or "char" or "nchar" or "binary"){length=-1;}
        var result=SqlTypeDescriptor.Of(name,length,type.Precision,type.Scale,type.Collation);
        return SqlTypeRules.IsString(result)?result with{Collation=result.Collation??collation}:Plain(result);
    }
    private static SqlTypeDescriptor? Describe(NativeColumn column)=>column.FixedDecimalPrecision is{} precision&&column.FixedDecimalScale is{} scale?SqlTypeRules.Decimal(precision,scale)
        :column.SourceSqlTypeName switch{
            "money" or "smallmoney" or "bit" or "datetime" or "smalldatetime" or "date" or "uniqueidentifier"=>Parse(column.SourceSqlTypeName),
            "varchar"=>SqlTypeRules.VarChar(column.LogicalMaximumLength??-1,column.SourceCollation??BaseCollation),
            null or "nvarchar"=>column.ClrType switch{
                "System.String"=>SqlTypeRules.NVarChar(column.LogicalMaximumLength??-1,column.SourceCollation??BaseCollation),
                "System.Boolean" or "Seamless.Database.SqlServer.Types.Bit"=>SqlTypeRules.Bit,
                "System.Byte"=>new("tinyint"),"System.Int16"=>new("smallint"),"System.Int32"=>SqlTypeRules.Int,"System.Int64"=>SqlTypeRules.BigInt,
                "System.Double"=>SqlTypeRules.Float,"System.Single"=>new("real"),"System.DateOnly"=>SqlTypeRules.Date,"System.Guid"=>SqlTypeRules.UniqueIdentifier,
                "System.Byte[]"=>new("varbinary",-1),
                _=>null
            },
            _=>null
        };
    /// <summary>引数に書いてある SQL の型。書いてなければ null。表の形の引数は断る。</summary>
    internal static SqlTypeDescriptor? Declared(NativeParameter parameter){
        if(parameter.TableType is{} table){throw new NotSupportedException($"表の形の引数は、この製品の形で書けません。 {parameter.Name} {table.SqlName}");}
        return (parameter.SqlServerType??SqlRoutineSignatures.ScalarSqlType(parameter.ClrType)) is{} type?Parse(type):null;
    }
    /// <summary>「decimal(9,2)」のような型の書き方を読む。</summary>
    internal static SqlTypeDescriptor Parse(string text,string? collation=null){
        var match=Regex.Match(text,@"\A(\w+)(?:\((max|\d+)(?:,(\d+))?\))?\z",RegexOptions.CultureInvariant);
        if(!match.Success){throw new NotSupportedException("SQL の型を読み取れません。 "+text);}
        var name=match.Groups[1].Value;
        int? first=match.Groups[2].Value switch{""=>null,"max"=>-1,var number=>int.Parse(number,CultureInfo.InvariantCulture)};
        byte? second=match.Groups[3].Success?byte.Parse(match.Groups[3].Value,CultureInfo.InvariantCulture):null;
        return name.ToLowerInvariant() switch{
            "decimal" or "numeric"=>SqlTypeRules.Decimal(first??18,second??0),
            "datetime2" or "time" or "datetimeoffset"=>new(name,null,null,(byte)(first??7)),
            "char" or "nchar" or "varchar" or "nvarchar"=>new(name,first??1,null,null,collation),
            "sysname"=>SqlTypeRules.NVarChar(128,collation),
            "binary" or "varbinary"=>new(name,first??1),
            _=>Plain(new(name))
        };
    }
    // money・整数・日付の精度は名前で決まる。目録の数字が付いていると、同じ型が違う型に見える。
    private static SqlTypeDescriptor Plain(SqlTypeDescriptor type)=>type.Name switch{
        "decimal" or "datetime2" or "time" or "datetimeoffset"=>type with{Length=null,Precision=type.Name=="decimal"?type.Precision:null},
        "money"=>new("money",null,19,4),"smallmoney"=>new("smallmoney",null,10,4),
        "binary" or "varbinary"=>new(type.Name,type.Length),
        _=>new(type.Name)
    };
}

/// <summary>
/// 意味の並びの式ごとに、SQL Server で計算したときの型を求める。計算の途中の型で答えが変わるので、ほかの製品の SQL を書くときに使う。
/// 分からない式には型を付けない。型が要る所で型が無ければ、書く側が断る。
/// 文字の照合順序は、列から決まるものだけに付ける。定数・引数・関数で作った文字には付けない(比べる相手の照合順序に従う)。
/// </summary>
internal sealed class NativeExpressionTypes(NativeTypeSource source){
    /// <summary>条件(真・偽・不明)の型。SQL Server では値にできない。</summary>
    internal static SqlTypeDescriptor Condition{get;}=new("condition");
    private readonly Dictionary<NativeExpression,SqlTypeDescriptor?> types=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object,Dictionary<string,SqlTypeDescriptor?>> rows=new(ReferenceEqualityComparer.Instance);
    private readonly List<Dictionary<string,SqlTypeDescriptor?>> outer=[];
    private Dictionary<string,SqlTypeDescriptor?> row=[];
    private Dictionary<string,SqlTypeDescriptor?>? recursive;
    /// <summary>引数と変数の型。</summary>
    internal Dictionary<string,SqlTypeDescriptor> Variables{get;}=new(StringComparer.OrdinalIgnoreCase);

    internal SqlTypeDescriptor? Find(NativeExpression expression)=>this.types.GetValueOrDefault(expression)??expression switch{
        NativeConstantExpression or NativeParameterExpression=>this.Of(expression),
        _=>null
    };
    internal SqlTypeDescriptor Get(NativeExpression expression)=>this.Find(expression)??throw new NotSupportedException("式の型が決まらないため、ほかの製品の SQL には書けません。 "+Name(expression));
    /// <summary>問い合わせの段(射影や並べ替えなど)の前にある行の、列の型。</summary>
    internal IReadOnlyDictionary<string,SqlTypeDescriptor?> Before(NativeQueryStage stage)=>this.rows.GetValueOrDefault(stage)??[];
    /// <summary>問い合わせの結果の、列の型。</summary>
    internal IReadOnlyDictionary<string,SqlTypeDescriptor?> After(NativeQuery query)=>this.rows.GetValueOrDefault(query)??[];
    /// <summary>書く側で作った式に、型を付ける。</summary>
    internal T Add<T>(T expression,SqlTypeDescriptor? type) where T:NativeExpression{
        this.types[expression]=type;
        return expression;
    }
    private static string Name(NativeExpression expression)=>expression switch{
        NativeColumnExpression column=>column.Name,
        NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression name,..]}=>name.Value+"()",
        NativeSqlOperator operation=>operation.Operator,
        NativeSqlConversion conversion=>conversion.Type,
        _=>expression.GetType().Name
    };

    // ---- 問い合わせ ----
    internal Dictionary<string,SqlTypeDescriptor?> Query(NativeQuery query){
        if(query.RecursiveCte is{} cte){
            this.recursive=this.Query(cte.Anchor);
            _=this.Query(cte.Step);
        }
        var enclosing=this.row;
        try{
            this.row=query.Singleton is not null?new(StringComparer.Ordinal){["Value"]=SqlTypeRules.Int}
                :!query.RecursiveSourceColumns.IsDefault?new(this.recursive??[],StringComparer.Ordinal)
                :query.Table is{} table?table.Columns.ToDictionary(static column=>column.Name,column=>source.Column(table.Schema,table.Name,column),StringComparer.Ordinal):[];
            if(query.SystemTimeAsOf is{} time){_=this.Of(time);}
            foreach(var stage in query.Stages){this.Stage(stage);}
            return this.rows[query]=query.VisibleResultColumns is{} count&&count<this.row.Count?this.row.Take(count).ToDictionary(StringComparer.Ordinal):this.row;
        }finally{this.row=enclosing;}
    }
    /// <summary>問い合わせの行を1行ずつ使う式。</summary>
    internal void Rows(NativeQuery query,IEnumerable<NativeExpression> items){
        var enclosing=this.row;
        this.row=this.Query(query);
        try{foreach(var item in items){_=this.Of(item);}}finally{this.row=enclosing;}
    }
    /// <summary>表の1行を使う式。</summary>
    internal void Table(string schema,string table,IEnumerable<string> columns,IEnumerable<NativeExpression> items){
        var enclosing=this.row;
        this.row=columns.ToDictionary(static name=>name,name=>source.Column(schema,table,name),StringComparer.Ordinal);
        try{foreach(var item in items){_=this.Of(item);}}finally{this.row=enclosing;}
    }
    private void Stage(NativeQueryStage stage){
        this.rows[stage]=this.rows.TryGetValue(stage,out var known)
            ?this.row.ToDictionary(static pair=>pair.Key,pair=>known.GetValueOrDefault(pair.Key)==pair.Value?pair.Value:null,StringComparer.Ordinal):this.row;
        switch(stage){
            case NativeFilter filter:_=this.Of(filter.Predicate);break;
            case NativeSelect select:{
                var result=new Dictionary<string,SqlTypeDescriptor?>(StringComparer.Ordinal);
                foreach(var column in select.Columns){result[column.Name]=this.Of(column.Expression);}
                this.row=result;
                break;
            }
            case NativeOrder order:_=this.Of(order.Ordering.Expression);break;
            case NativeLimit limit:
                _=this.Of(limit.Count);
                foreach(var key in limit.Order){_=this.Of(key.Expression);}
                break;
            case NativeGroup group:foreach(var key in group.Keys){_=this.Of(key);}break;
            case NativeAggregate aggregate:{
                var operand=aggregate.Expression is{} value?this.Of(value):null;
                this.row=new(StringComparer.Ordinal){["Value"]=Aggregate(aggregate.Operator.ToUpperInvariant().Replace("SQL","",StringComparison.Ordinal),operand)};
                break;
            }
            case NativeJoin join:{
                var left=this.row;
                foreach(var key in join.Keys){_=this.Of(key.Left);}
                var right=this.Query(join.Right);
                this.row=right;
                foreach(var key in join.Keys){_=this.Of(key.Right);}
                this.row=left.Select(static pair=>KeyValuePair.Create("Item1."+pair.Key,pair.Value))
                    .Concat(right.Select(static pair=>KeyValuePair.Create("Item2."+pair.Key,pair.Value))).ToDictionary(StringComparer.Ordinal);
                if(join.On is{} on){_=this.Of(on);}
                break;
            }
            case NativeSetOperation set:{
                var right=this.Query(set.Right);
                this.row=this.row.ToDictionary(static pair=>pair.Key,pair=>pair.Value is{} type&&right.GetValueOrDefault(pair.Key) is{} other?NativeTypeSource.Common(type,other):null,StringComparer.Ordinal);
                break;
            }
            case NativeXmlApply:this.row=[];break;
        }
    }

    // ---- 式 ----
    internal SqlTypeDescriptor? Of(NativeExpression expression){
        var type=this.Compute(expression);
        // 同じ式の実体が2か所にあり、型が違えば、どちらとも決めない。
        if(this.types.TryGetValue(expression,out var known)&&known!=type){type=null;}
        this.types[expression]=type;
        return type;
    }
    private SqlTypeDescriptor? Compute(NativeExpression expression){
        switch(expression){
            case NativeColumnExpression column:
                return (column.OuterDepth==0?this.row:column.OuterDepth<=this.outer.Count?this.outer[^column.OuterDepth]:[]).GetValueOrDefault(column.Name);
            case NativeParameterExpression parameter:return this.Variables.GetValueOrDefault(parameter.Name);
            case NativeConstantExpression constant:return Constant(constant.Value);
            case NativeUnaryExpression unary:{
                var type=this.Of(unary.Operand);
                return unary.Operator=="!"?Condition:type?.Name=="tinyint"?new("smallint"):type;
            }
            case NativeBinaryExpression binary:
                _=this.Of(binary.Left);
                _=this.Of(binary.Right);
                return binary.Operator is "+" or "-" or "*" or "/"?null:Condition;
            case NativeGroupedAggregate aggregate:return Aggregate(aggregate.Function,aggregate.Operand is{} operand?this.Of(operand):null);
            case NativeWindowFunction window:{
                var operands=window.Operands.Select(this.Of).ToArray();
                foreach(var key in window.Partition){_=this.Of(key);}
                foreach(var key in window.Order){_=this.Of(key.Expression);}
                return window.Function is "ROW_NUMBER" or "RANK" or "DENSE_RANK"?SqlTypeRules.BigInt:window.Function is "LAG" or "LEAD"?operands[0]:Aggregate(window.Function,operands.FirstOrDefault());
            }
            case NativeSqlConversion conversion:
                var from=this.Of(conversion.Operand);
                return NativeTypeSource.Parse(conversion.Type,from?.Collation);
            case NativeScalarQuery scalar:{
                this.outer.Add(this.row);
                try{return this.Query(scalar.Query).Values.FirstOrDefault();}finally{this.outer.RemoveAt(this.outer.Count-1);}
            }
            case NativeScalarCall call:
                foreach(var argument in call.Arguments){_=this.Of(argument);}
                return source.Function(call.Schema,call.Name) is{} function?source.Settle(NativeTypeSource.Parse(function.ReturnSqlType,source.DefaultCollation)):null;
            case NativeSqlOperator operation:return this.Operator(operation);
            case NativeLocalExpression local:return this.Of(local.Expression);
            default:return null;
        }
    }
    internal static SqlTypeDescriptor? Constant(object? value){
        switch(value){
            case null:return SqlTypeRules.Null;
            case string text:return SqlTypeRules.NVarChar(text.Length>4000?-1:Math.Max(1,text.Length),null);
            case char:return new("nchar",1);
            case bool:return SqlTypeRules.Bit;
            case byte or sbyte or short or ushort or int:return SqlTypeRules.Int;
            case uint or long:{
                var number=Convert.ToInt64(value,CultureInfo.InvariantCulture);
                return number is >=int.MinValue and <=int.MaxValue?SqlTypeRules.Int:Digits(number.ToString(CultureInfo.InvariantCulture));
            }
            case ulong number:return Digits(number.ToString(CultureInfo.InvariantCulture));
            case decimal number:{
                var text=number.ToString(CultureInfo.InvariantCulture);
                return !text.Contains('.',StringComparison.Ordinal)&&number is >=int.MinValue and <=int.MaxValue?SqlTypeRules.Int:Digits(text);
            }
            case float:return new("real");
            case double:return SqlTypeRules.Float;
            default:return null;
        }
        static SqlTypeDescriptor Digits(string text){
            var digits=text.TrimStart('-');
            var point=digits.IndexOf('.',StringComparison.Ordinal);
            var scale=point<0?0:digits.Length-point-1;
            var whole=(point<0?digits:digits[..point]).TrimStart('0').Length;
            return SqlTypeRules.Decimal(Math.Max(1,whole+scale),scale);
        }
    }
    internal static SqlTypeDescriptor? Aggregate(string function,SqlTypeDescriptor? operand)=>function switch{
        "COUNT"=>SqlTypeRules.Int,
        "COUNT_BIG" or "LONGCOUNT"=>SqlTypeRules.BigInt,
        "MIN" or "MAX"=>operand,
        "SUM" or "AVG"=>operand?.Name switch{
            "tinyint" or "smallint" or "int"=>SqlTypeRules.Int,
            "bigint"=>SqlTypeRules.BigInt,
            "decimal"=>SqlTypeRules.Decimal(38,function=="AVG"?Math.Max(6,(int)(operand.Scale??0)):operand.Scale??0),
            "money" or "smallmoney"=>new("money",null,19,4),
            "float" or "real"=>SqlTypeRules.Float,
            _=>null
        },
        _=>null
    };
    private SqlTypeDescriptor? Operator(NativeSqlOperator operation){
        if(operation.Operator=="Function"){return this.Function(operation);}
        var operands=operation.Operands.Select(this.Of).ToArray();
        // 整数の定数は、decimal と一緒に使うと、書いた桁数の decimal として数える(3 は decimal(1,0))。
        if(operation.Operator is "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo" or "Case" or "IntegerSwitch" or "Coalesce"&&operands.Any(static type=>type?.Name=="decimal")){
            for(var index=0;index<operands.Length;index++){
                if(operands[index]?.Name=="int"&&operation.Operands[index] is NativeConstantExpression{Value:not null and not bool and var value}){
                    operands[index]=SqlTypeRules.Decimal(Convert.ToString(value,CultureInfo.InvariantCulture)!.TrimStart('-').Length,0);
                }
            }
        }
        var first=operands.Length>0?operands[0]:null;
        if(operation.Operator.StartsWith(NativeSqlOperator.PostgreSql,StringComparison.Ordinal)){return PostgreSqlOperator(operation,operands);}
        switch(operation.Operator){
            case "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo" when operands is [{} left,{} right]:
                if((left==NativeTypeSource.OpenDecimal||right==NativeTypeSource.OpenDecimal)&&operation.Operator is "Add" or "Subtract" or "Multiply"&&SqlTypeRules.IsExactNumeric(left)&&SqlTypeRules.IsExactNumeric(right)){return NativeTypeSource.OpenDecimal;}
                return SqlTypeRules.IsTemporal(left)||SqlTypeRules.IsTemporal(right)||SqlTypeRules.IsString(left)&&SqlTypeRules.IsString(right)?null
                    :SqlTypeRules.Arithmetic(left,right,operation.Operator switch{"Add"=>'+',"Subtract"=>'-',"Multiply"=>'*',"Divide"=>'/',_=>'%'});
            case NativeSqlOperator.OpenMultiply:return SqlTypeRules.Decimal(38,19);
            case "Concat" when operands is [{} left,{} right]:return source.FromPostgreSql==true?Joined([left,right]) with{Length=-1}:Joined([left,right]);
            case "ConcatStrings" when operands.All(static type=>type is not null):return Joined(operands!);
            case "Round":return first is{Name:"tinyint" or "smallint" or "bit"}?SqlTypeRules.Int:first?.Name=="real"?SqlTypeRules.Float:first;
            case "Substring" or "LTrim" or "RTrim" or "Left" or "Right":return first is null?null:Varying(first);
            case "Replicate" or "Replace":return first is null?null:Varying(first) with{Length=-1};
            // C# の文字の列は、長さを決めていないと max と区別できない。長さを数える関数は、C# と同じ int とする。
            case "Len" or "DataLength":return SqlTypeRules.Int;
            case "Collate" or "GroupCollation" or "CollateUnicodeBinary":
                return first is not null&&operation.Operands[1] is NativeConstantExpression{Value:string collation}?first with{Collation=collation=="DATABASE_DEFAULT"?source.DefaultCollation:collation}:null;
            case "IsNull" or "Exists" or "Like" or "AnsiLike" or "InQuery" or "VariantUnicodeEqual":return Condition;
            case "BooleanValue" or "XmlExist":return SqlTypeRules.Bit;
            case "Case":return Common(operands.Skip(1));
            case "IntegerSwitch":return Common(operands.Where((_,index)=>index%2==1||index==operands.Length-1));
            case "Coalesce":return Common(operands);
            case "IsNullValue" or "NonNullLiteral":return first is null||!SqlTypeRules.IsNull(first)?first:operands[1];
            case "Grouping":return new("tinyint");
            case "DateNameYear" or "DateNameMonth" or "DateNameDay" or "DateNameIsoWeek":return SqlTypeRules.NVarChar(30,null);
            case "DatePartYear" or "DatePartMonth" or "DatePartDay" or "DatePartIsoWeek" or "Year" or "Month" or "Day" or "DateDiffYear":return SqlTypeRules.Int;
            case "GetDate":return SqlTypeRules.DateTime;
            case "DateAddMillisecond" or "DateAddMonth":return operands[1] is{} date&&SqlTypeRules.IsTemporal(date)?date:null;
            case "UserName" or "CurrentUser" or "OriginalLogin" or "ErrorProcedure":return SqlTypeRules.NVarChar(128,null);
            case "ErrorMessage":return SqlTypeRules.NVarChar(4000,null);
            case "ErrorNumber" or "ErrorSeverity" or "ErrorState" or "ErrorLine" or "TransactionState":return SqlTypeRules.Int;
            case "GlobalVariable":return operation.Operands is [NativeConstantExpression{Value:"IDENTITY"}]?SqlTypeRules.Decimal(38,0):SqlTypeRules.Int;
            case "DecimalLiteral" when operation.Operands is [NativeConstantExpression{Value:decimal number}]:
                return SqlTypeRules.Decimal(Math.Max(1,decimal.Truncate(Math.Abs(number)).ToString(CultureInfo.InvariantCulture).Length),0);
            case "BinaryLiteral" when operation.Operands is [NativeConstantExpression{Value:string digits}]:return new("varbinary",Math.Max(1,digits.Length/2));
            default:return null;
        }
        static SqlTypeDescriptor? Common(IEnumerable<SqlTypeDescriptor?> items){
            var result=SqlTypeRules.Null;
            foreach(var item in items){
                if(item is null){return null;}
                result=NativeTypeSource.Common(result,item);
            }
            return result;
        }
    }
    // PostgreSQL の決まりで計算する関数の、答えの型。小数の桁は、値ごとに決まる。
    private static SqlTypeDescriptor? PostgreSqlOperator(NativeSqlOperator operation,SqlTypeDescriptor?[] operands){
        var name=operation.Operator[NativeSqlOperator.PostgreSql.Length..];
        if(operands.Any(static type=>type is null)){return null;}
        switch(name){
            case "Read":return operands[2];
            case "Add" or "Subtract" or "Multiply" or "Divide" or "Negate" or "Truncate":
                var numbers=operands.Take(name is "Negate" or "Truncate"?1:2).Where(static type=>!SqlTypeRules.IsNull(type!)).ToArray();
                return numbers.Any(static type=>type!.Name=="float")?SqlTypeRules.Float:numbers.Any(static type=>type!.Name=="real")?new("real"):NativeTypeSource.OpenDecimal;
            case "Round" or "Sign":return NativeTypeSource.OpenDecimal;
            case "ToNumeric" when operation.Operands is [_,NativeConstantExpression{Value:int precision},NativeConstantExpression{Value:int scale}]:return SqlTypeRules.Decimal(precision,scale);
            case "RoundEven" or "SquareRoot" or "ToDouble":return SqlTypeRules.Float;
            case "ToSingle":return new("real");
            case "ToInteger" when operation.Operands is [_,NativeConstantExpression{Value:long minimum},_]:return minimum switch{short.MinValue=>new("smallint"),int.MinValue=>SqlTypeRules.Int,_=>SqlTypeRules.BigInt};
            case "Modulo" or "Greatest" or "Least":
                var common=NativeTypeSource.Common(operands[0]!,operands[1]!);
                return common.Name=="decimal"?NativeTypeSource.OpenDecimal:common;
            case "Length" or "OctetLength" or "Position" or "CompareCodePoints" or "DaysBetween" or "DatePart":return SqlTypeRules.Int;
            case "StartsWith":return SqlTypeRules.Bit;
            case "Seconds":return SqlTypeRules.Decimal(8,6);
            case "AddDays":return SqlTypeRules.Date;
            case "DateTruncate":return new("datetime2",null,null,6);
            case "Fit" when operation.Operands is [_,NativeConstantExpression{Value:int length}]:return SqlTypeRules.NVarChar(length,operands[0]!.Collation);
            case "ToText" or "Concat" or "ConcatWithSeparator":return SqlTypeRules.NVarChar(-1,null);
            case "Substring" or "Left" or "Right" or "Trim" or "TrimStart" or "TrimEnd" or "Replace" or "PadLeft" or "PadRight" or "Repeat" or "Reverse" or "SplitPart" or "LikePattern":
                return SqlTypeRules.NVarChar(-1,operands[0]!.Collation);
            default:return null;
        }
    }
    private static SqlTypeDescriptor Varying(SqlTypeDescriptor type)=>SqlTypeRules.IsString(type)
        ?new(SqlTypeRules.IsUnicode(type)?"nvarchar":"varchar",type.Length,null,null,type.Collation):SqlTypeRules.VarChar(-1,null);
    // 文字をつないだ結果。長さは、分かるときだけ足す。
    private static SqlTypeDescriptor Joined(IEnumerable<SqlTypeDescriptor> parts){
        var (unicode,length,collation)=(false,0,default(string));
        foreach(var part in parts){
            unicode|=SqlTypeRules.IsUnicode(part);
            length=length<0||part.Length is null or -1?-1:length+part.Length.Value;
            collation??=part.Collation;
        }
        return new(unicode?"nvarchar":"varchar",length<0?-1:Math.Min(length,unicode?4000:8000),null,null,collation);
    }
    private SqlTypeDescriptor? Function(NativeSqlOperator operation){
        if(operation.Operands[0] is not NativeConstantExpression{Value:string name}){return null;}
        var operands=operation.Operands.Skip(1).Select(this.Of).ToArray();
        var first=operands.Length>0?operands[0]:null;
        var text=operands.FirstOrDefault(static type=>type is not null&&SqlTypeRules.IsString(type));
        switch(name){
            case "CHAR":return SqlTypeRules.VarChar(1,null);
            case "NCHAR":return SqlTypeRules.NVarChar(1,null);
            case "SPACE":return SqlTypeRules.VarChar(-1,null);
            case "UPPER" or "LOWER" or "LTRIM" or "RTRIM" or "TRIM" or "SUBSTRING" or "LEFT" or "RIGHT" or "REVERSE":return first is null?null:Varying(first);
            case "REPLACE" or "REPLICATE" or "STUFF" or "STRING_AGG":return first is null?null:Varying(first) with{Length=-1};
            case "CONCAT" or "CONCAT_WS":return new(operands.Any(static type=>type is not null&&SqlTypeRules.IsUnicode(type))?"nvarchar":"varchar",-1,null,null,text?.Collation);
            case "DATENAME":return SqlTypeRules.NVarChar(30,null);
            case "USER_NAME" or "CURRENT_USER" or "SESSION_USER" or "USER" or "ORIGINAL_LOGIN" or "SUSER_SNAME" or "SYSTEM_USER" or "DB_NAME" or "HOST_NAME" or "APP_NAME":return SqlTypeRules.NVarChar(128,null);
            case "LEN" or "DATALENGTH" or "CHARINDEX":return SqlTypeRules.Int;
            case "ASCII" or "UNICODE" or "PATINDEX" or "DATEPART" or "DATEDIFF" or "YEAR" or "MONTH" or "DAY":return SqlTypeRules.Int;
            case "DATEDIFF_BIG":return SqlTypeRules.BigInt;
            case "DATEADD":return operands[^1] is{} date&&(SqlTypeRules.IsTemporal(date)||date.Name=="datetimeoffset")?date:SqlTypeRules.DateTime;
            case "GETDATE" or "GETUTCDATE" or "CURRENT_TIMESTAMP" or "DATETIMEFROMPARTS":return SqlTypeRules.DateTime;
            case "SYSDATETIME" or "SYSUTCDATETIME" or "TRY_ISO_DATETIME2":return SqlTypeRules.DateTime2;
            case "EOMONTH" or "DATEFROMPARTS":return SqlTypeRules.Date;
            case "ISJSON":return SqlTypeRules.Int;
            case "JSON_VALUE":return SqlTypeRules.NVarChar(4000,first?.Collation);
            case "JSON_QUERY":return SqlTypeRules.NVarChar(-1,first?.Collation);
            case "NEWID":return SqlTypeRules.UniqueIdentifier;
            case "SCOPE_IDENTITY":return SqlTypeRules.Decimal(38,0);
            case "RAND" or "PI" or "SQRT" or "SQUARE" or "EXP" or "LOG" or "LOG10" or "SIN" or "COS" or "TAN" or "ASIN" or "ACOS" or "ATAN" or "ATN2" or "COT":return SqlTypeRules.Float;
            case "ABS" or "CEILING" or "FLOOR" or "ROUND" or "SIGN":
                return first?.Name switch{
                    "bit"=>SqlTypeRules.Float,
                    "tinyint" or "smallint"=>SqlTypeRules.Int,
                    "smallmoney"=>new("money",null,19,4),
                    "real"=>SqlTypeRules.Float,
                    "decimal" when name is "CEILING" or "FLOOR"=>SqlTypeRules.Decimal(first.Precision??18,0),
                    "decimal" when name=="SIGN"=>SqlTypeRules.Decimal(Math.Max(first.Precision??18,(first.Scale??0)+1),first.Scale??0),
                    _=>first is not null&&SqlTypeRules.IsString(first)?SqlTypeRules.Float:first
                };
            default:return null;
        }
    }
}

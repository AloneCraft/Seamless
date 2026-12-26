using System.Reflection;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.SqlServer.Functions;
namespace Seamless.Database.SqlTranslation;
internal sealed partial class SqlBinder{
    private const string FunctionsNamespace="global::Seamless.Database.SqlServer.Functions";
    private static readonly HashSet<string> datePartFunctions=new(StringComparer.OrdinalIgnoreCase){"DATEPART","DATENAME","DATEADD","DATEDIFF","DATEDIFF_BIG"};
    private static readonly HashSet<string> aggregates=new(StringComparer.OrdinalIgnoreCase){"COUNT","COUNT_BIG","SUM","AVG","MIN","MAX","STRING_AGG"};
    private static readonly HashSet<string> mathematical=new(StringComparer.Ordinal){"ABS","SIGN","ROUND","CEILING","FLOOR","POWER","RADIANS","DEGREES"};
    // ---- 関数 ----
    private BoundExpression BindFunction(FunctionCall call,BoundScope scope,bool aggregateAllowed){
        var name=call.FunctionName.Value.ToUpperInvariant();
        if(call.CallTarget is MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var functionSchema]}
            &&call.OverClause is null&&call.WithinGroupClause is null&&call.UniqueRowFilter==UniqueRowFilter.NotSpecified){
            var routine=this.catalog.ScalarRoutines.FirstOrDefault(item=>
                item.Schema.Equals(functionSchema.Value,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
            if(routine is not null){
                if(routine.Parameters.Length!=call.Parameters.Count){throw Unsupported(call,"SQLT090","スカラー関数の引数の個数");}
                var arguments=call.Parameters.Select((parameter,index)=>new BoundArgument(
                    this.Convert(this.BindScalar(parameter,scope,aggregateAllowed),routine.Parameters[index],parameter),null,null)).ToArray();
                return new BoundCall(routine.Access,arguments,routine.ReturnType);
            }
        }
        if(call.CallTarget is MultiPartIdentifierCallTarget spatial&&name=="STDISTANCE"){
            var source=this.ResolveColumn(new ColumnReferenceExpression{MultiPartIdentifier=spatial.MultiPartIdentifier},scope);
            if(source.Type.Name!="geography"||call.Parameters.Count!=1||call.OverClause is not null||call.WithinGroupClause is not null||call.UniqueRowFilter!=UniqueRowFilter.NotSpecified){
                throw Unsupported(call,"SQLT090","STDistance の対象または引数");
            }
            var other=this.BindScalar(call.Parameters[0],scope,aggregateAllowed);
            if(other.Type.Name!="geography"&&!SqlTypeRules.IsNull(other.Type)){throw Unsupported(call,"SQLT090","STDistance の引数型");}
            return new BoundCall($"{FunctionsNamespace}.SqlGeographyFunctions.STDistance",[new(source,null,null),new(this.Convert(other,source.Type,call),null,null)],SqlTypeRules.Float);
        }
        if(call.CallTarget is MultiPartIdentifierCallTarget target&&name is "VALUE" or "QUERY" or "EXIST"&&this.XmlMethod(name,target,call,scope) is{} xml){
            return xml;
        }
        if(call.CallTarget is MultiPartIdentifierCallTarget hierarchy&&name is "GETANCESTOR" or "TOSTRING"&&this.HierarchyMethod(name,hierarchy,call,scope) is{} node){
            return node;
        }
        if(call.CallTarget is not null){
            throw Unsupported(call,"SQLT090",$"{call.FunctionName.Value} の呼び出し(C# に変換できていない関数か、まだ扱えないメソッドです)");
        }
        if(call.OverClause is not null){
            return this.BindWindow(name,call,call.OverClause,scope,aggregateAllowed);
        }
        if(call.WithinGroupClause is not null){
            throw Unsupported(call,"SQLT092","WITHIN GROUP(段階3)");
        }
        if(name=="GROUPING"){
            if(aggregateAllowed&&call.UniqueRowFilter==UniqueRowFilter.NotSpecified&&scope.RollupKeys is{} keys&&call.Parameters is [var parameter]){
                var key=this.BindScalar(parameter,scope,false);
                for(var index=0;index<keys.Count;index++){
                    if(keys[index]==key){return new BoundGrouping(scope,index);}
                }
            }
            throw Unsupported(call,"SQLT037","GROUPING の引数は ROLLUP のキー列を指定してください。");
        }
        if(aggregates.Contains(name)){
            if(!aggregateAllowed){
                throw Unsupported(call,"SQLT093","ここでは使えない集約(本物ではエラー 147)");
            }
            return this.BindAggregate(name,call,scope);
        }
        if(call.UniqueRowFilter==UniqueRowFilter.Distinct){
            throw Unsupported(call,"SQLT094",$"{name} の DISTINCT");
        }
        if(name=="ISNULL"){
            if(call.Parameters.Count!=2){
                throw Unsupported(call,"SQLT095","引数が2つでない ISNULL");
            }
            var first=this.BindScalar(call.Parameters[0],scope,aggregateAllowed);
            var second=this.BindScalar(call.Parameters[1],scope,aggregateAllowed);
            var type=first.Type;
            if(SqlTypeRules.IsNull(type)){
                type=second.Type;
            }
            return new BoundCoalesce([this.Convert(first,type,call),this.Convert(second,type,call)],type,IsSqlServerIsNull:true);
        }
        return this.BindNamedFunction(name,call.Parameters,call,scope,aggregateAllowed);
    }
    private BoundExpression BindNamedFunction(string name,IList<ScalarExpression> parameters,TSqlFragment at,BoundScope scope,bool aggregateAllowed){
        if(parameters.Count==0&&procedureFunctions?.TryGetValue(name,out var expression)==true){return expression;}
        if(this.useAuthenticatedRoutineSession){
            if(parameters.Count==0&&name is "USER_NAME" or "CURRENT_USER" or "SESSION_USER" or "USER"){
                return new BoundCall($"{FunctionsNamespace}.SecurityFunctions.GeneratedRoutineUserName",[],SqlTypeRules.NVarChar(128,this.catalog.DatabaseCollation));
            }
            if(parameters.Count==0&&name=="ORIGINAL_LOGIN"){
                return new BoundCall($"{FunctionsNamespace}.SecurityFunctions.GeneratedRoutineOriginalLogin",[],SqlTypeRules.NVarChar(128,this.catalog.DatabaseCollation));
            }
            if(name is "IS_MEMBER" or "IS_ROLEMEMBER"&&parameters.Count==1){
                var argument=this.BindScalar(parameters[0],scope,aggregateAllowed);
                if(!SqlTypeRules.IsString(argument.Type)&&!SqlTypeRules.IsNull(argument.Type)){throw Unsupported(at,"SQLT098","DB ロール名の型");}
                var role=this.Convert(argument,SqlTypeRules.NVarChar(-1,this.catalog.DatabaseCollation),at);
                var method=name=="IS_MEMBER"?"GeneratedRoutineIsMember":"GeneratedRoutineRole";
                return new BoundCall($"{FunctionsNamespace}.SecurityFunctions.{method}",[new(role,null,null)],SqlTypeRules.Int);
            }
            if(name=="SESSION_CONTEXT"&&parameters.Count==1){
                var key=this.BindScalar(parameters[0],scope,aggregateAllowed);
                if(!SqlTypeRules.IsString(key.Type)&&!SqlTypeRules.IsNull(key.Type)){throw Unsupported(at,"SQLT098","SESSION_CONTEXT のキーの型");}
                var text=this.Convert(key,SqlTypeRules.NVarChar(-1,this.catalog.DatabaseCollation),at);
                return new BoundCall($"{FunctionsNamespace}.SecurityFunctions.GeneratedRoutineSessionValue",[new(text,null,null)],new("sql_variant"));
            }
        }
        if(name=="RAND"){
            // 本物の乱数は1つの文で1回だけ決まる。行ごとに計算する場所では、同じ動きにならない。
            for(var outer=scope;outer is not null;outer=outer.Outer){
                if(this.StatementSession is null||outer.Rows.Count!=0){throw Unsupported(at,"SQLT096","行を読む文の中の RAND");}
            }
        }
        var methods=SqlFunctionCatalog.Find(name).Where(static method=>!method.GetParameters().Any(static parameter=>parameter.ParameterType.IsGenericType&&parameter.ParameterType.GetGenericTypeDefinition()==typeof(IEnumerable<>))).ToArray();
        if(methods.Length==0){
            throw Unsupported(at,"SQLT096",$"関数 {name}");
        }
        string? datePart=null;
        SqlDatePart? unit=null;
        var start=0;
        if(datePartFunctions.Contains(name)){
            if(parameters.Count==0){
                throw Unsupported(at,"SQLT097",$"{name} の日付の単位");
            }
            // 日付の単位(day・month など)は、構文木では列の参照や別の種類の式として読まれるので、元の文字列で読む。
            var part=parameters[0];
            SqlDatePart parsed;
            try{
                parsed=SqlDateParts.Parse(Text(part));
            }catch(SqlFunctionException error){
                throw new TranslationUnsupportedException("SQLT097",error.Message,part.StartLine,part.StartColumn);
            }
            unit=parsed;
            datePart=$"{FunctionsNamespace}.SqlDatePart.{parsed}";
            start=1;
        }
        var arguments=parameters.Skip(start).Select(parameter=>this.BindScalar(parameter,scope,aggregateAllowed)).ToList();
        if(arguments.Count>0&&mathematical.Contains(name)&&(arguments[0].Type.Name=="bit"||SqlTypeRules.IsString(arguments[0].Type)||SqlTypeRules.IsNull(arguments[0].Type))){
            // 数でない1つ目の引数は、float として計算する。
            arguments[0]=this.Convert(arguments[0],SqlTypeRules.Float,at,0,true);
        }
        this.AlignDates(name,unit,arguments,at);
        // CONCAT はつなぐだけなので、照合順序が決まらなくてもよい。
        var collation=name is "CONCAT" or "CONCAT_WS"?this.ResultCollation(arguments):this.ArgumentCollation(at,arguments);
        if(name=="CHAR"){
            // CHAR はデータベースの既定の照合順序の文字コードを使う(本物で確かめた)。
            collation=this.catalog.DatabaseCollation;
        }
        (MethodInfo Method,List<BoundArgument> Arguments,int Cost)? best=null;
        foreach(var method in methods){
            if(this.Match(method,arguments,datePart,collation,at) is not{} match){
                continue;
            }
            if(best is null||match.Cost<best.Value.Cost){
                best=(method,match.Arguments,match.Cost);
            }
        }
        if(best is not{} chosen){
            throw Unsupported(at,"SQLT098",$"{name}({string.Join(",",arguments.Select(static argument=>argument.Type.ToString()))}) に合う実装");
        }
        var result=this.FunctionResultType(name,chosen.Method,arguments,collation,at);
        var target=$"{FunctionsNamespace}.{chosen.Method.DeclaringType!.Name}.{chosen.Method.Name}";
        if(name is "POWER" or "RADIANS" or "DEGREES"&&SqlTypeRules.IsDecimal(result)){
            // 倍精度で計算した値を、結果の型の桁へ丸める。
            return this.Convert(new BoundCall(target,chosen.Arguments,SqlTypeRules.Decimal(38,28)),result,at,0,true);
        }
        return new BoundCall(target,chosen.Arguments,result);
    }
    // 日付の関数の引数を、本物が計算に使う型へそろえる。単位が型に合わないものは断る。
    private void AlignDates(string name,SqlDatePart? unit,List<BoundExpression> arguments,TSqlFragment at){
        if(name is "YEAR" or "MONTH" or "DAY" or "EOMONTH" or "DATEPART" or "DATENAME" or "DATEDIFF" or "DATEDIFF_BIG"){
            // 文字は datetime ではなく、範囲の広い datetime2 として読む(DATEADD だけは datetime)。
            for(var index=0;index<arguments.Count&&!(name=="EOMONTH"&&index>0);index++){
                if(SqlTypeRules.IsString(arguments[index].Type)){arguments[index]=this.Convert(arguments[index],SqlTypeRules.DateTime2,at,0,true);}
            }
        }
        if(unit is not{} part){return;}
        if(name is "DATEDIFF" or "DATEDIFF_BIG" or "DATEADD"&&part is SqlDatePart.IsoWeek or SqlDatePart.TzOffset){
            throw Unsupported(at,"SQLT097",$"{name} の単位 {part}(本物ではエラー {(name=="DATEADD"?9810:9806)})");
        }
        var fraction=part is SqlDatePart.Millisecond or SqlDatePart.Microsecond or SqlDatePart.Nanosecond;
        for(var index=0;index<arguments.Count;index++){
            var type=arguments[index].Type;
            if(name=="DATEADD"&&index==1&&SqlTypeRules.IsString(type)){type=SqlTypeRules.DateTime;}
            if(!SqlTypeRules.IsTemporal(type)){continue;}
            if(name is not("DATEDIFF" or "DATEDIFF_BIG")
                &&(type.Name=="date"&&(fraction||part is SqlDatePart.Hour or SqlDatePart.Minute or SqlDatePart.Second)
                    ||type.Name!="datetime2"&&part==SqlDatePart.TzOffset
                    ||name=="DATEADD"&&type.Name is "datetime" or "smalldatetime"&&part is SqlDatePart.Microsecond or SqlDatePart.Nanosecond)){
                throw Unsupported(at,"SQLT097",$"{type.Name} の値への {name} の単位 {part}(本物ではエラー 9810)");
            }
            if(type.Name!="datetime"||!fraction||name=="DATEADD"){continue;}
            if(part==SqlDatePart.Nanosecond){
                throw Unsupported(at,"SQLT097",$"datetime の値への {name} の単位 {part}。datetime の 1/300 秒の端数を、ナノ秒の桁まで持っていない");
            }
            // datetime は 1/300 秒刻みで、.997 は 996.666… ミリ秒として数える。
            arguments[index]=this.Convert(arguments[index],SqlTypeRules.DateTime2,at);
        }
    }
    private (List<BoundArgument> Arguments,int Cost)? Match(MethodInfo method,List<BoundExpression> arguments,string? datePart,string collation,TSqlFragment at){
        var bound=new List<BoundArgument>();
        var index=0;
        var cost=0;
        foreach(var parameter in method.GetParameters()){
            var type=parameter.ParameterType;
            if(type==typeof(SqlSession)){
                if(this.StatementSession is{} session&&method.DeclaringType==typeof(DateAndTimeFunctions)){
                    bound.Add(new(null,session,null));
                    continue;
                }
                if(!this.useDefaultSession&&!(this.useDefaultCalendarSettings&&datePart is not null)){return null;}
                bound.Add(new(null,$"{FunctionsNamespace}.SqlSession.Default",null));
                continue;
            }
            if(type==typeof(SqlCollation)){
                bound.Add(new(null,$"{FunctionsNamespace}.SqlCollation.Get({CSharpNames.String(Supported(collation,at))})",null));
                continue;
            }
            if(type==typeof(SqlDatePart)){
                if(datePart is null){
                    return null;
                }
                bound.Add(new(null,datePart,null));
                continue;
            }
            if(type==typeof(bool)&&parameter.Name=="unicode"){
                var unicode=arguments.Count>0&&SqlTypeRules.IsUnicode(arguments[0].Type);
                bound.Add(new(null,unicode.ToString().ToLowerInvariant(),null));
                continue;
            }
            if(parameter.GetCustomAttribute<ParamArrayAttribute>() is not null){
                for(;index<arguments.Count;index++){
                    var argument=arguments[index];
                    var text=SqlTypeRules.NVarChar(-1,argument.Type.Collation??collation);
                    if(SqlTypeRules.IsString(argument.Type)){
                        text=argument.Type with{Length=-1};
                    }
                    bound.Add(new(this.Convert(argument,text,at,0,true),null,null));
                }
                continue;
            }
            if(index<arguments.Count){
                if(type==typeof(byte[])&&SqlTypeRules.IsString(arguments[index].Type)&&method.Name==nameof(SystemFunctions.HashBytes)){
                    // 文字は、その種類の文字コードのままのバイト列にして計算する。
                    bound.Add(new(this.Convert(arguments[index],new("varbinary",Length:-1),at,0,true),null,null));
                    index++;
                    continue;
                }
                if(ParameterType(type,arguments[index].Type) is not{} target){
                    return null;
                }
                cost+=target.Cost;
                string? cast=null;
                if(type==typeof(IFormattable)){
                    cast="global::System.IFormattable?";
                }
                bound.Add(new(this.Convert(arguments[index],target.Type,at,0,true),null,cast));
                index++;
                continue;
            }
            if(parameter.HasDefaultValue){
                break;
            }
            return null;
        }
        if(index!=arguments.Count){
            return null;
        }
        return (bound,cost);
    }
    // 関数の引数の C# の型に、SQL の引数をそろえる型と、その手間(小さいほど優先)。
    private static (SqlTypeDescriptor Type,int Cost)? ParameterType(Type parameter,SqlTypeDescriptor argument){
        var isNull=SqlTypeRules.IsNull(argument);
        if(parameter==typeof(string)){
            if(SqlTypeRules.IsString(argument)){
                return (argument,0);
            }
            if(isNull){
                return (SqlTypeRules.NVarChar(-1,null),0);
            }
            if(SqlTypeRules.IsNumeric(argument)||SqlTypeRules.IsTemporal(argument)){
                return (SqlTypeRules.VarChar(30,null),5);
            }
            return null;
        }
        if(parameter==typeof(int?)||parameter==typeof(int)){
            return Numeric(argument,SqlTypeRules.Int,isNull);
        }
        if(parameter==typeof(long?)||parameter==typeof(long)){
            var numeric=Numeric(argument,SqlTypeRules.BigInt,isNull);
            if(numeric is{} value&&argument.Name!="bigint"&&value.Cost==0){
                return (value.Type,1);
            }
            return numeric;
        }
        if(parameter==typeof(decimal?)){
            if(SqlTypeRules.IsDecimal(argument)){
                return (argument,0);
            }
            if(SqlTypeRules.IsInteger(argument)||argument.Name=="bit"){
                var (precision,_)=SqlTypeRules.Shape(argument);
                return (SqlTypeRules.Decimal(precision,0),2);
            }
            if(isNull){
                return (SqlTypeRules.Decimal(18,0),2);
            }
            return null;
        }
        if(parameter==typeof(double?)){
            if(argument.Name is "float" or "real"){
                return (SqlTypeRules.Float,0);
            }
            if(SqlTypeRules.IsNumeric(argument)||isNull){
                return (SqlTypeRules.Float,3);
            }
            if(SqlTypeRules.IsString(argument)){
                return (SqlTypeRules.Float,6);
            }
            return null;
        }
        if(parameter==typeof(DateTime?)){
            if(SqlTypeRules.IsTemporal(argument)){
                return (argument,0);
            }
            if(SqlTypeRules.IsString(argument)||isNull){
                return (SqlTypeRules.DateTime,4);
            }
            return null;
        }
        if(parameter==typeof(DateTimeOffset?)){
            if(argument.Name=="datetimeoffset"){
                return (argument,0);
            }
            return null;
        }
        if(parameter==typeof(byte[])){
            if(SqlTypeRules.IsBinary(argument)){
                return (argument,0);
            }
            if(isNull){
                return (new("varbinary",-1),0);
            }
            return null;
        }
        if(parameter==typeof(Guid?)){
            if(argument.Name=="uniqueidentifier"||isNull){
                return (SqlTypeRules.UniqueIdentifier,0);
            }
            return null;
        }
        if(parameter==typeof(bool?)){
            if(argument.Name=="bit"||isNull){
                return (SqlTypeRules.Bit,0);
            }
            return null;
        }
        if(parameter==typeof(IFormattable)){
            if(SqlTypeRules.IsNumeric(argument)||SqlTypeRules.IsTemporal(argument)){
                return (argument,1);
            }
            return null;
        }
        return null;
    }
    private static (SqlTypeDescriptor Type,int Cost)? Numeric(SqlTypeDescriptor argument,SqlTypeDescriptor target,bool isNull){
        if(argument.Name==target.Name||isNull){
            return (target,0);
        }
        if(SqlTypeRules.IsInteger(argument)||argument.Name=="bit"){
            return (target,1);
        }
        if(SqlTypeRules.IsNumeric(argument)){
            return (target,3);
        }
        if(SqlTypeRules.IsString(argument)){
            return (target,6);
        }
        return null;
    }
    // 関数の結果の SQL の型。文字列の長さと照合順序、日付の型は関数ごとの規則で決める。
    private SqlTypeDescriptor FunctionResultType(string name,MethodInfo method,List<BoundExpression> arguments,string collation,TSqlFragment at){
        var firstString=arguments.FirstOrDefault(static argument=>SqlTypeRules.IsString(argument.Type))?.Type;
        if(firstString is not null&&firstString.Name!="xml"){firstString=firstString with{Collation=collation};}
        switch(name){
            case "CHAR":
                return SqlTypeRules.VarChar(1,collation);
            case "NCHAR":
                return SqlTypeRules.NVarChar(1,collation);
            case "SPACE":
                return SqlTypeRules.VarChar(-1,collation);
            case "SOUNDEX":
                return SqlTypeRules.VarChar(4,collation);
            case "STR":
                return SqlTypeRules.VarChar(-1,collation);
            case "QUOTENAME":
                return SqlTypeRules.NVarChar(258,collation);
            case "DATENAME":
                return SqlTypeRules.NVarChar(30,collation);
            case "FORMAT":
                return SqlTypeRules.NVarChar(4000,collation);
            case "USER_NAME" or "CURRENT_USER" or "SESSION_USER" or "USER" or "ORIGINAL_LOGIN" or "SUSER_SNAME" or "SYSTEM_USER":
                return SqlTypeRules.NVarChar(128,collation);
            case "CONCAT" or "CONCAT_WS":{
                if(arguments.Any(static argument=>SqlTypeRules.IsUnicode(argument.Type))){
                    return SqlTypeRules.NVarChar(-1,collation);
                }
                return SqlTypeRules.VarChar(-1,collation);
            }
            case "REPLACE" or "REPLICATE" or "STUFF":
                return (firstString??SqlTypeRules.VarChar(-1,collation)) with{Length=-1};
            case "DATEADD":{
                var target=arguments[^1].Type;
                if(SqlTypeRules.IsTemporal(target)||target.Name=="datetimeoffset"){
                    return target;
                }
                return SqlTypeRules.DateTime;
            }
            case "GETDATE" or "GETUTCDATE" or "CURRENT_TIMESTAMP" or "DATETIMEFROMPARTS":
                return SqlTypeRules.DateTime;
            case "SYSDATETIME" or "SYSUTCDATETIME":
                return SqlTypeRules.DateTime2;
            case "EOMONTH" or "DATEFROMPARTS":
                return SqlTypeRules.Date;
            case "ABS" or "CEILING" or "FLOOR" or "ROUND" or "SIGN" or "POWER" or "RADIANS" or "DEGREES":{
                var type=arguments[0].Type;
                if(!SqlTypeRules.IsDecimal(type)||method.ReturnType!=typeof(decimal?)){break;}
                if(SqlTypeRules.IsMoney(type)){return new("money",null,19,4);}
                return name switch{
                    "CEILING" or "FLOOR"=>SqlTypeRules.Decimal(type.Precision??18,0),
                    "POWER"=>SqlTypeRules.Decimal(38,type.Scale??0),
                    "RADIANS" or "DEGREES"=>SqlTypeRules.Decimal(38,Math.Max(18,(int)(type.Scale??0))),
                    // -1 と 1 を持てるよう、整数部を1桁は残す。
                    "SIGN"=>SqlTypeRules.Decimal(Math.Max(type.Precision??18,(type.Scale??0)+1),type.Scale??0),
                    _=>type
                };
            }
        }
        if(method.ReturnType==typeof(string)&&firstString is not null){
            return firstString;
        }
        var returnType=method.ReturnType;
        if(returnType==typeof(int?)||returnType==typeof(int)){
            return SqlTypeRules.Int;
        }
        if(returnType==typeof(long?)){
            return SqlTypeRules.BigInt;
        }
        if(returnType==typeof(double?)||returnType==typeof(double)){
            return SqlTypeRules.Float;
        }
        if(returnType==typeof(decimal?)){
            return SqlTypeRules.Decimal(38,arguments.Select(static argument=>(int)(argument.Type.Scale??0)).DefaultIfEmpty(0).Max());
        }
        if(returnType==typeof(string)){
            return SqlTypeRules.NVarChar(-1,collation);
        }
        if(returnType==typeof(bool?)){
            return SqlTypeRules.Bit;
        }
        if(returnType==typeof(byte[])){
            return new("varbinary",-1);
        }
        if(returnType==typeof(Guid)||returnType==typeof(Guid?)){
            return SqlTypeRules.UniqueIdentifier;
        }
        if(returnType==typeof(DateTime?)||returnType==typeof(DateTime)){
            return SqlTypeRules.DateTime2;
        }
        if(returnType==typeof(DateTimeOffset)||returnType==typeof(DateTimeOffset?)){
            return new("datetimeoffset",null,null,7);
        }
        throw Unsupported(at,"SQLT099",$"{name} の結果の型({returnType.Name})");
    }
    internal static string Text(TSqlFragment fragment){
        var builder=new global::System.Text.StringBuilder();
        for(var index=fragment.FirstTokenIndex;index<=fragment.LastTokenIndex;index++){
            builder.Append(fragment.ScriptTokenStream[index].Text);
        }
        return builder.ToString();
    }
    // ---- xml のメソッド ----
    /// <summary>
    /// 列.value(XQuery,型)・列.query(XQuery)・列.exist(XQuery)。呼び出し先が xml の列(または nodes() の節)でなければ null(ユーザー定義関数など)。
    /// value() は XQuery の結果の文字列を、CONVERT と同じ変換で指定の型にする。
    /// </summary>
    private BoundExpression? XmlMethod(string name,MultiPartIdentifierCallTarget target,FunctionCall call,BoundScope scope){
        BoundExpression source;
        try{
            source=this.ResolveColumn(new ColumnReferenceExpression{MultiPartIdentifier=target.MultiPartIdentifier},scope);
        }catch(TranslationUnsupportedException){
            return null;
        }
        if(source.Type.Name is not("xml" or "xmlnode")){
            return null;
        }
        if(call.Parameters.Count==0||call.Parameters[0] is not StringLiteral query){
            throw Unsupported(call,"SQLT111",$"リテラルでない {name.ToLowerInvariant()}() の XQuery");
        }
        var text=new BoundLiteral(CSharpNames.String(this.xmlNamespaces+query.Value),SqlTypeRules.NVarChar(-1,null));
        BoundArgument[] arguments=[new(source,null,null),new(null,text.Code,null)];
        switch(name){
            case "VALUE":{
                if(call.Parameters.Count!=2||call.Parameters[1] is not StringLiteral typeName){
                    throw Unsupported(call,"SQLT111","value() の型");
                }
                var type=this.ParseDataType(typeName.Value,call);
                switch(type.Name){
                    case "nvarchar" when type.Length is{} length:
                        return new BoundCall($"{FunctionsNamespace}.XmlFunctions.UnicodeValue",
                            [..arguments,new(null,length.ToString(global::System.Globalization.CultureInfo.InvariantCulture),null)],type);
                    case "int":return new BoundCall($"{FunctionsNamespace}.XmlFunctions.IntegerValue",arguments,type);
                    case "money":return new BoundCall($"{FunctionsNamespace}.XmlFunctions.MoneyValue",arguments,type);
                    case "bit":return new BoundCall($"{FunctionsNamespace}.XmlFunctions.BitValue",arguments,type);
                    case "decimal":
                        var (precision,scale)=SqlTypeRules.Shape(type);
                        return new BoundCall($"{FunctionsNamespace}.XmlFunctions.DecimalValue",[..arguments,
                            new(null,FormattableString.Invariant($"(byte){precision}"),null),new(null,FormattableString.Invariant($"(byte){scale}"),null)],type);
                }
                var value=new BoundCall($"{FunctionsNamespace}.XmlFunctions.Value",arguments,SqlTypeRules.NVarChar(-1,this.catalog.DatabaseCollation));
                return this.Convert(value,type,call,0,true);
            }
            case "QUERY":
                return new BoundCall($"{FunctionsNamespace}.XmlFunctions.Query",arguments,new("xml",-1));
            default:
                return new BoundCall($"{FunctionsNamespace}.XmlFunctions.Exist",arguments,SqlTypeRules.Bit);
        }
    }
    private BoundExpression? HierarchyMethod(string name,MultiPartIdentifierCallTarget target,FunctionCall call,BoundScope scope){
        BoundExpression source;
        try{
            source=this.ResolveColumn(new ColumnReferenceExpression{MultiPartIdentifier=target.MultiPartIdentifier},scope);
        }catch(TranslationUnsupportedException){
            return null;
        }
        if(source.Type.Name!="hierarchyid"){return null;}
        if(call.OverClause is not null||call.WithinGroupClause is not null||call.UniqueRowFilter!=UniqueRowFilter.NotSpecified){
            throw Unsupported(call,"SQLT090",name);
        }
        var receiver=new BoundArgument(source,null,null);
        if(name=="TOSTRING"&&call.Parameters.Count==0){
            return new BoundCall($"{FunctionsNamespace}.SqlHierarchyFunctions.ToPath",[receiver],SqlTypeRules.NVarChar(4000,this.catalog.DatabaseCollation));
        }
        if(name=="GETANCESTOR"&&call.Parameters.Count==1){
            var levels=this.Convert(this.BindScalar(call.Parameters[0],scope,false),SqlTypeRules.Int,call);
            return new BoundCall($"{FunctionsNamespace}.SqlHierarchyFunctions.GetAncestor",[receiver,new(levels,null,null)],source.Type);
        }
        throw Unsupported(call,"SQLT090",$"{name} の引数");
    }
    // value() の第2引数の型名(文字列)を、CAST の型として読む。
    private SqlTypeDescriptor ParseDataType(string text,TSqlFragment at){
        var fragment=new TSql170Parser(true).Parse(new StringReader($"SELECT CAST(NULL AS {text})"),out var errors);
        if(errors.Count>0||fragment is not TSqlScript script||script.Batches[0].Statements[0] is not SelectStatement{QueryExpression:QuerySpecification specification}
            ||specification.SelectElements[0] is not SelectScalarExpression{Expression:CastCall cast}){
            throw Unsupported(at,"SQLT111",$"value() の型 {text}");
        }
        return this.DataType(cast.DataType);
    }
    // ---- 集約 ----
    private BoundAggregate BindAggregate(string name,FunctionCall call,BoundScope scope,bool nested=false){
        var distinct=call.UniqueRowFilter==UniqueRowFilter.Distinct;
        if(name is "COUNT" or "COUNT_BIG"){
            var countType=SqlTypeRules.Int;
            if(name=="COUNT_BIG"){
                countType=SqlTypeRules.BigInt;
            }
            if(call.Parameters.Count==1&&call.Parameters[0] is ColumnReferenceExpression{ColumnType:ColumnType.Wildcard}){
                return new BoundAggregate("COUNT",null,false,null,countType);
            }
            var counted=this.BindScalar(call.Parameters[0],scope,nested);
            if(distinct){this.CollationOf(call,counted);}
            return new BoundAggregate("COUNT",counted,distinct,null,countType);
        }
        if(name=="STRING_AGG"){
            if(distinct){
                throw Unsupported(call,"SQLT094","STRING_AGG の DISTINCT");
            }
            var value=this.BindScalar(call.Parameters[0],scope,nested);
            var separator=this.BindScalar(call.Parameters[1],scope,nested);
            this.ArgumentCollation(call,[value]);
            var name2="varchar";
            if(SqlTypeRules.IsUnicode(value.Type)){
                name2="nvarchar";
            }
            var text=new SqlTypeDescriptor(name2,-1,null,null,value.Type.Collation??this.catalog.DatabaseCollation);
            return new BoundAggregate("STRING_AGG",this.Convert(value,text,call,0,true),false,this.Convert(separator,text,call,0,true),text);
        }
        return this.Aggregate(name,this.BindScalar(call.Parameters[0],scope,nested),distinct,call);
    }
    /// <summary>SUM・AVG・MIN・MAX の結果の型を決めて、集約を作る。</summary>
    private BoundAggregate Aggregate(string name,BoundExpression argument,bool distinct,TSqlFragment call){
        var type=argument.Type;
        if(distinct||name is "MIN" or "MAX"){this.CollationOf(call,argument);}
        if(name is "COUNT" or "COUNT_BIG"){
            var countType=SqlTypeRules.Int;
            if(name=="COUNT_BIG"){
                countType=SqlTypeRules.BigInt;
            }
            return new BoundAggregate("COUNT",argument,distinct,null,countType);
        }
        if(name is "MIN" or "MAX"){
            if(type.Name=="bit"){
                throw Unsupported(call,"SQLT100",$"bit の {name}(本物ではエラー 8117)");
            }
            return new BoundAggregate(name,argument,distinct,null,type);
        }
        if(!SqlTypeRules.IsNumeric(type)){
            throw Unsupported(call,"SQLT100",$"{type.Name} の {name}(本物ではエラー 8117)");
        }
        SqlTypeDescriptor result;
        switch(type.Name){
            case "tinyint" or "smallint" or "int":
                result=SqlTypeRules.Int;
                break;
            case "bigint":
                result=SqlTypeRules.BigInt;
                break;
            case "money" or "smallmoney":
                result=new("money",null,19,4);
                break;
            case "float" or "real":
                result=SqlTypeRules.Float;
                break;
            default:{
                int scale=type.Scale??0;
                if(name=="AVG"){
                    scale=Math.Max(scale,6);
                }
                result=SqlTypeRules.Decimal(38,scale);
                break;
            }
        }
        var operand=argument;
        if(!SqlTypeRules.IsDecimal(result)){
            operand=this.Convert(argument,result,call);
        }
        return new BoundAggregate(name,operand,distinct,null,result);
    }
    // ---- 変換 ----
    /// <summary>式を型へそろえる。同じ型ならそのまま。文字列どうしでは元の照合順序を残す。</summary>
    internal BoundExpression Convert(BoundExpression expression,SqlTypeDescriptor target,TSqlFragment at,int style=0,bool explicitConversion=false){
        if(SqlTypeRules.IsNull(target)){
            return expression;
        }
        var source=expression.Type;
        if(SqlTypeRules.IsString(source)&&SqlTypeRules.IsString(target)&&source.Collation is not null){
            target=target with{Collation=source.Collation};
        }
        if(source==target){
            return expression;
        }
        if(!SqlTypeRules.IsNull(source)&&!CanConvert(source,target)){
            throw Unsupported(at,"SQLT110",$"{source} から {target} への変換");
        }
        if(target.Name=="time"&&SqlTypeRules.IsString(source)&&style!=-1&&!ConversionFunctions.IsTimeStyle(style)){
            // 130 と 131 はイスラム暦の日付を読む。ほかの番号は、本物でもエラー 9809 になる。
            throw Unsupported(at,"SQLT110",$"書式の番号 {style} を付けた、文字から {target} への変換");
        }
        if(source.Name=="uniqueidentifier"&&SqlTypeRules.IsString(target)&&target.Length is >=0 and <36){
            throw Unsupported(at,"SQLT110",$"36文字より短い {target} への uniqueidentifier の変換(本物ではエラー 8170・8115)");
        }
        if(style==0&&source.Name is "date" or "datetime2"&&SqlTypeRules.IsString(target)){
            // 書式を書かないときの date と datetime2 は、yyyy-mm-dd の形になる(datetime は Jan  1 2020 の形)。
            style=121;
        }
        if(source.Name=="datetime"&&target.Name=="datetime2"&&(target.Scale??7)>3){
            // datetime の実際の値は 1/300 秒刻み。桁の多い型へ移すと .123 は .1233333 になる。
            return new BoundCall($"{FunctionsNamespace}.SqlTemporal.ToDateTime2",[new(expression,null,null),
                new(null,(target.Scale??7).ToString(global::System.Globalization.CultureInfo.InvariantCulture),null),new(null,$"{FunctionsNamespace}.SqlTemporalType.DateTime",null)],target);
        }
        if(!explicitConversion&&!SqlTypeRules.IsNull(source)&&SqlTypeRules.ClrType(source)==SqlTypeRules.ClrType(target)&&!SqlTypeRules.IsTemporal(target)&&target.Name is not("char" or "nchar")&&!Shortens(source,target)){
            // C# の型が同じで値が変わらない暗黙の変換(varchar→nvarchar、int の別名など)は、型だけを付け替える。
            if(!SqlTypeRules.IsDecimal(target)||SqlTypeRules.IsDecimal(source)&&source.Scale==target.Scale){
                return new BoundConvert(expression,target,-1);
            }
        }
        return new BoundConvert(expression,target,style);
    }
    // ISNULL は、2つ目の値を1つ目の型の長さや桁へ合わせる。
    private static bool Shortens(SqlTypeDescriptor source,SqlTypeDescriptor target)=>SqlTypeRules.IsString(target)||SqlTypeRules.IsBinary(target)
        ?target.Length is >=0 and var length&&(source.Length is -1||source.Length>length):target.Name=="time"?(source.Scale??7)>(target.Scale??7):SqlTypeRules.IsDecimal(target)&&SqlTypeRules.Shape(source).Precision>SqlTypeRules.Shape(target).Precision;
    private static bool CanConvert(SqlTypeDescriptor source,SqlTypeDescriptor target){
        if(SqlTypeRules.IsString(target)){
            return SqlTypeRules.IsString(source)||SqlTypeRules.IsNumeric(source)||source.Name is "bit" or "uniqueidentifier"||SqlTypeRules.IsTemporal(source)||SqlTypeRules.IsBinary(source);
        }
        if(SqlTypeRules.IsNumeric(target)||target.Name=="bit"){
            return SqlTypeRules.IsNumeric(source)||source.Name=="bit"||SqlTypeRules.IsString(source);
        }
        if(SqlTypeRules.IsTemporal(target)){
            return SqlTypeRules.IsTemporal(source)||SqlTypeRules.IsString(source);
        }
        if(target.Name is "uniqueidentifier" or "time"){
            return source.Name==target.Name||SqlTypeRules.IsString(source);
        }
        if(SqlTypeRules.IsBinary(target)){
            return SqlTypeRules.IsBinary(source)||SqlTypeRules.IsString(source);
        }
        return source.Name==target.Name;
    }
}

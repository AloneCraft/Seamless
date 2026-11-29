using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

internal static class PublishedViewSql{
    internal static NativeAnalysisResult Analyze(Type database,IEnumerable<NativeSourceFile> files,CancellationToken cancellationToken)=>
        new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create(database.Assembly.ManifestModule.ModuleVersionId.ToString(),files),database.FullName!,cancellationToken);

    internal static IEnumerable<(string Schema,string Name,string Sql)> ReadSelects(NativeAnalysisResult analysis,IReadOnlySet<(string Schema,string Name)> views){
        foreach(var definition in analysis.Database.Queries){
            if(!views.Contains((definition.Schema,definition.Name))||ReadGatewayQueryColumns(definition.Query) is null){continue;}
            string sql;
            try{sql=VendorSqlGenerator.SelectGatewayView(definition.Query);}
            catch(NotSupportedException){continue;}
            yield return (definition.Schema,definition.Name,sql);
        }
    }

    private static (Dictionary<string,bool> Columns,string[] UniqueKey)? ReadGatewayQueryColumns(NativeQuery query){
        var table=query.Table;
        var columns=new Dictionary<string,bool>(StringComparer.Ordinal);
        foreach(var column in table.Columns){
            var integer=column.ClrType is "System.Int16" or "System.Int32" or "System.Int64";
            if(!integer&&column.ClrType is not ("System.String" or "System.Boolean" or "System.Byte" or "System.Decimal" or "System.Guid")){return null;}
            if(!columns.TryAdd(column.Name,integer&&!column.IsNullable)){return null;}
        }
        var uniqueKey=table.PrimaryKey.All(name=>columns.TryGetValue(name,out var comparable)&&comparable)
            ?table.PrimaryKey.ToArray():[];
        foreach(var stage in query.Stages){
            switch(stage){
                case NativeFilter filter when IsIntegerPredicate(filter.Predicate,columns):
                case NativeDistinct when uniqueKey.Length!=0||columns.Values.All(static comparable=>comparable):
                    break;
                case NativeSelect select:
                    var selected=new Dictionary<string,bool>(StringComparer.Ordinal);
                    var projectedNames=new Dictionary<string,string>(StringComparer.Ordinal);
                    foreach(var projection in select.Columns){
                        if(!TryReadProjectedColumn(projection.Expression,columns,out var comparable)
                            ||!selected.TryAdd(projection.Name,comparable)){return null;}
                        if(projection.Expression is NativeColumnExpression column){projectedNames.TryAdd(column.Name,projection.Name);}
                    }
                    uniqueKey=uniqueKey.All(projectedNames.ContainsKey)?uniqueKey.Select(key=>projectedNames[key]).ToArray():[];
                    columns=selected;
                    break;
                case NativeInnerJoin join when ReadGatewayQueryColumns(join.Right) is{} right
                    &&IsIntegerOperand(join.LeftKey,columns)&&IsIntegerOperand(join.RightKey,right.Columns):
                    uniqueKey=uniqueKey.Length!=0&&right.UniqueKey.Length!=0
                        ?uniqueKey.Select(key=>"Item1."+key).Concat(right.UniqueKey.Select(key=>"Item2."+key)).ToArray():[];
                    columns=columns.Select(column=>("Item1."+column.Key,column.Value))
                        .Concat(right.Columns.Select(column=>("Item2."+column.Key,column.Value)))
                        .ToDictionary(column=>column.Item1,column=>column.Value,StringComparer.Ordinal);
                    break;
                default:return null;
            }
        }
        return (columns,uniqueKey);
    }

    private static bool TryReadProjectedColumn(NativeExpression expression,Dictionary<string,bool> columns,out bool comparable){
        if(expression is NativeColumnExpression column){return columns.TryGetValue(column.Name,out comparable);}
        comparable=expression is NativeConstantExpression{Value:short or int or long};
        return comparable;
    }
    private static bool IsIntegerOperand(NativeExpression expression,Dictionary<string,bool> columns)=>
        TryReadProjectedColumn(expression,columns,out var comparable)&&comparable;

    private static bool IsIntegerPredicate(NativeExpression expression,Dictionary<string,bool> columns)=>expression switch{
        NativeBinaryExpression{Operator:"&&" or "||"} binary=>IsIntegerPredicate(binary.Left,columns)&&IsIntegerPredicate(binary.Right,columns),
        NativeBinaryExpression{Operator:"==" or "!=" or "<" or "<=" or ">" or ">="} binary=>IsIntegerOperand(binary.Left,columns)&&IsIntegerOperand(binary.Right,columns),
        NativeUnaryExpression{Operator:"!"} unary=>IsIntegerPredicate(unary.Operand,columns),
        _=>false
    };
}

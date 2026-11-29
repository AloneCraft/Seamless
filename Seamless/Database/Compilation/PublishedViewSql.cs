using Microsoft.CodeAnalysis;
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
    internal static IEnumerable<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax> AssemblyAttributes(SyntaxNode root)=>
        root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeListSyntax>()
            .Where(list=>list.Target?.Identifier.ValueText=="assembly").SelectMany(list=>list.Attributes);

    internal static string ViewSignature(Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property){
        var text=string.Concat(property.DescendantTokens().Select(token=>token.Text.Length+":"+token.Text));
        return Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(text)));
    }

    internal static string RemoveGatewayViews(string source,IReadOnlyList<NativeViewDependencies> views,CancellationToken cancellationToken){
        var options=new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp14);
        var tree=Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source,options,cancellationToken:cancellationToken);
        var root=tree.GetRoot(cancellationToken);
        var properties=root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax>().ToArray();
        var attributes=AssemblyAttributes(root).ToArray();
        var removals=new HashSet<SyntaxNode>();
        var removedAttributes=new HashSet<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax>();
        foreach(var view in views){
            if(view.Declaration is not{} declaration||declaration.PropertyOrdinal>=properties.Length
                ||ViewSignature(properties[declaration.PropertyOrdinal])!=declaration.Sha256
                ||declaration.AssemblyAttributeOrdinals.Any(index=>index>=attributes.Length)){
                throw new InvalidDataException("The published C# declaration does not match "+view.Schema+"."+view.Name+".");
            }
            removals.Add(properties[declaration.PropertyOrdinal]);
            foreach(var index in declaration.AssemblyAttributeOrdinals){removedAttributes.Add(attributes[index]);}
        }
        foreach(var group in removedAttributes.GroupBy(attribute=>(Microsoft.CodeAnalysis.CSharp.Syntax.AttributeListSyntax)attribute.Parent!)){
            if(group.Key.Attributes.All(removedAttributes.Contains)){removals.Add(group.Key);}
            else{removals.UnionWith(group);}
        }
        return root.RemoveNodes(removals,SyntaxRemoveOptions.KeepExteriorTrivia|SyntaxRemoveOptions.KeepUnbalancedDirectives)!.ToFullString();
    }

}

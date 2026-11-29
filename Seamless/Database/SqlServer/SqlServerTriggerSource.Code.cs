using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

internal sealed partial record AuthoredSqlTrigger(string Method,TriggerActionType[] Events,bool NotForReplication){
    private sealed record SourceIndex(PublishedSqlObjects? Sources){
        internal Dictionary<string,MethodDeclarationSyntax[]>? Methods;
    }
    private static readonly ConditionalWeakTable<Assembly,SourceIndex> sourceCache=new();
    private static readonly Dictionary<string,MethodInfo> operations=typeof(SqlServerTriggerSource)
        .GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly)
        .ToDictionary(method=>method.Name,StringComparer.Ordinal);
    private static readonly Regex xmlPath=new(
        """\A\s*declare\s+default\s+element\s+namespace\s+"(?<ns>[^"]+)"\s*;\s*(?<path>(?:/[A-Za-z_][\w.-]*)+)\s*\z""",
        RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    internal static string? Render(SqlServerTriggerProgram program,string method,DatabaseCatalog catalog,string schema,TableCatalog table){
        try{
            return new ImperativeWriter(catalog,schema,table).Render(program,method);
        }catch(NotSupportedException){return null;}
    }

    internal SqlServerTriggerProgram Read(Type database,string name,string schema,string table,bool insteadOf,
        out Action<SqlServerTriggerContext>? compiledBody){
        compiledBody=null;
        var index=sourceCache.GetValue(database.Assembly,static assembly=>{
            using var stream=assembly.GetManifestResourceStream(PublishedSqlObjects.Resource);
            return new(stream is null?null:JsonSerializer.Deserialize<PublishedSqlObjects>(stream));
        });
        lock(index){
            var parse=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:index.Sources?.Defines??[]);
            index.Methods??=(index.Sources?.Files??[]).Where(file=>file.Content.Contains(".TableRules.",StringComparison.Ordinal))
                .SelectMany(file=>CSharpSyntaxTree.ParseText(file.Content,parse,path:file.Path).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                .GroupBy(QualifiedMethod,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.ToArray(),StringComparer.Ordinal);
        }
        var site="";
        try{
            if(!index.Methods.TryGetValue(this.Method,out var methods)||methods is not [var method]){throw Unsupported();}
            var position=method.GetLocation().GetLineSpan();
            site=$" ({position.Path}:{position.StartLinePosition.Line+1})";
            if(!method.Modifiers.Any(SyntaxKind.StaticKeyword)){throw Unsupported();}
            if(method.ReturnType is PredefinedTypeSyntax returnType&&returnType.Keyword.IsKind(SyntaxKind.VoidKeyword)
                &&method.ParameterList.Parameters is [{Type:{} parameterType,Identifier.ValueText:"context"}]
                &&parameterType.ToString()=="global::Seamless.Database.SqlServer.SqlServerTriggerContext"&&method.Body is{} imperative){
                var separator=this.Method.LastIndexOf('.');
                var owner=database.Assembly.GetType(this.Method[..separator]);
                var entry=owner?.GetMethod(this.Method[(separator+1)..],BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,
                    binder:null,[typeof(SqlServerTriggerContext)],modifiers:null);
                if(entry is null||entry.ReturnType!=typeof(void)){throw Unsupported();}
                compiledBody=entry.CreateDelegate<Action<SqlServerTriggerContext>>();
                return Validate(new ImperativeReader().Read(imperative));
            }
            if(method.ParameterList.Parameters.Count!=0){throw Unsupported();}
            var locals=new Dictionary<string,object?>(StringComparer.Ordinal);
            var body=method.ExpressionBody?.Expression;
            if(body is null&&method.Body is{} block&&block.Statements.Count>0&&block.Statements[^1] is ReturnStatementSyntax returned){
                foreach(var statement in block.Statements.Take(block.Statements.Count-1)){
                    if(statement is not LocalDeclarationStatementSyntax local||!local.Modifiers.Any(SyntaxKind.ConstKeyword)){throw Unsupported();}
                    var type=local.Declaration.Type is PredefinedTypeSyntax predefined?predefined.Keyword.Kind() switch{
                        SyntaxKind.IntKeyword=>typeof(int),SyntaxKind.StringKeyword=>typeof(string),_=>throw Unsupported()
                    }:throw Unsupported();
                    foreach(var variable in local.Declaration.Variables){
                        if(variable.Initializer?.Value is not{} initial||!locals.TryAdd(variable.Identifier.ValueText,ReadExpression(initial,type,locals))){
                            throw Unsupported();
                        }
                    }
                }
                body=returned.Expression;
            }
            if(body is null||ReadExpression(body,typeof(SqlServerTriggerSource.Instruction),locals) is not SqlServerTriggerSource.Instruction{
                Statement:{Kind:StatementKind.Block,Steps:{} statements}}){throw Unsupported();}
            return Validate(statements);
        }catch(Exception error) when(error is NotSupportedException or ArgumentException or TargetInvocationException or InvalidDataException or Query.SqlQueryException){
            throw new InvalidDataException($"{schema}.{table}.{name} — 公開 C# のトリガー本体を変換できません。{site}",error);
        }

        SqlServerTriggerProgram Validate(Statement[] statements){
            var program=new SqlServerTriggerProgram(this.Events,this.NotForReplication,statements);
            _=program.ToSql(schema,table,name,insteadOf);
            return program;
        }
    }

    private static string QualifiedMethod(MethodDeclarationSyntax method)=>string.Join(".",method.Ancestors().Reverse().Select(node=>node switch{
        BaseNamespaceDeclarationSyntax space=>space.Name.ToString().Replace("@","",StringComparison.Ordinal),
        TypeDeclarationSyntax type=>type.Identifier.ValueText,
        _=>null
    }).OfType<string>().Append(method.Identifier.ValueText));

    // 公開コードを実行せず、C# の呼び出しを許可済みの文・式の構築にだけ結び付ける。
    private static object? ReadExpression(ExpressionSyntax expression,Type expected,IReadOnlyDictionary<string,object?> locals){
        if(expression is ParenthesizedExpressionSyntax grouped){return ReadExpression(grouped.Expression,expected,locals);}
        if(expression is IdentifierNameSyntax reference&&locals.TryGetValue(reference.Identifier.ValueText,out var local)
            &&(local is null?!expected.IsValueType:expected.IsInstanceOfType(local))){return local;}
        if(expression.IsKind(SyntaxKind.NullLiteralExpression)&&!expected.IsValueType){return null;}
        if(expected==typeof(string)&&expression is LiteralExpressionSyntax {Token.Value:string text}){return text;}
        if(expected==typeof(int)){
            if(expression is LiteralExpressionSyntax{Token.Value:int number}){return number;}
            if(expression is PrefixUnaryExpressionSyntax{Operand:LiteralExpressionSyntax{Token.Value:int magnitude}} negative
                &&negative.IsKind(SyntaxKind.UnaryMinusExpression)){return -magnitude;}
        }
        if(expected.IsArray&&expression is CollectionExpressionSyntax collection){
            var elementType=expected.GetElementType()!;
            var values=Array.CreateInstance(elementType,collection.Elements.Count);
            for(var index=0;index<collection.Elements.Count;index++){
                if(collection.Elements[index] is not ExpressionElementSyntax element){throw Unsupported();}
                values.SetValue(ReadExpression(element.Expression,elementType,locals),index);
            }
            return values;
        }
        if(expression is not InvocationExpressionSyntax{Expression:IdentifierNameSyntax identifier} call
            ||!operations.TryGetValue(identifier.Identifier.ValueText,out var operation)||operation.ReturnType!=expected){throw Unsupported();}
        var arguments=call.ArgumentList.Arguments;
        var parameters=operation.GetParameters();
        var assigned=new object?[parameters.Length];
        var argument=0;
        for(var parameter=0;parameter<parameters.Length;parameter++){
            var target=parameters[parameter];
            if(target.IsDefined(typeof(ParamArrayAttribute),false)){
                var elementType=target.ParameterType.GetElementType()!;
                var values=Array.CreateInstance(elementType,arguments.Count-argument);
                for(var index=0;argument<arguments.Count;index++,argument++){
                    values.SetValue(ReadArgument(arguments[argument],elementType),index);
                }
                assigned[parameter]=values;
            }else if(argument<arguments.Count){
                assigned[parameter]=ReadArgument(arguments[argument++],target.ParameterType);
            }else if(target.HasDefaultValue){assigned[parameter]=target.DefaultValue;}
            else{throw Unsupported();}
        }
        if(argument!=arguments.Count){throw Unsupported();}
        return operation.Invoke(null,assigned);

        object? ReadArgument(ArgumentSyntax argument,Type type){
            if(argument.NameColon is not null||argument.RefKindKeyword.RawKind!=0){throw Unsupported();}
            return ReadExpression(argument.Expression,type,locals);
        }
    }

    private static string Optional(string? first,string? second)=>second is not null?","+(first is null?"null":Q(first))+","+Q(second):first is null?"":","+Q(first);
    private static string List(IEnumerable<string> values)=>"["+string.Join(",",values)+"]";
    private static string Q(string value)=>SymbolDisplay.FormatLiteral(value,true);
    private static string Number(int value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Indent(int depth)=>new(' ',depth*4);
    private static NotSupportedException Unsupported()=>new("Unsupported C# source operation for an imported SQL trigger.");
}

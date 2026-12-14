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

namespace Seamless.Database.SqlServer;

internal sealed partial record AuthoredSqlTrigger(string Method,TriggerActionType[] Events,bool NotForReplication){
    private sealed record SourceIndex(PublishedSqlObjects? Sources){
        internal Dictionary<string,MethodDeclarationSyntax[]>? Methods;
    }
    private static readonly ConditionalWeakTable<Assembly,SourceIndex> sourceCache=new();
    private static readonly Regex xmlPath=new(
        """\A\s*declare\s+default\s+element\s+namespace\s+"(?<ns>[^"]+)"\s*;\s*(?<path>(?:/[A-Za-z_][\w.-]*)+)\s*\z""",
        RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    internal static string? Render(SqlServerTriggerProgram program,string method,DatabaseCatalog catalog,string schema,TableCatalog table){
        try{
            return new ImperativeWriter(catalog,schema,table).Render(program,method);
        }catch(NotSupportedException){return null;}
    }

    internal SqlServerTriggerProgram Read(Type database,string name,string schema,string table,bool insteadOf){
        var index=sourceCache.GetValue(database.Assembly,static assembly=>{
            using var stream=assembly.GetManifestResourceStream(PublishedSqlObjects.Resource);
            return new(stream is null?null:JsonSerializer.Deserialize<PublishedSqlObjects>(stream));
        });
        lock(index){
            var parse=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:index.Sources?.Defines??[]);
            index.Methods??=(index.Sources?.Files??[]).Where(file=>file.Content.Contains(nameof(SqlServerTriggerContext),StringComparison.Ordinal))
                .SelectMany(file=>CSharpSyntaxTree.ParseText(file.Content,parse,path:file.Path).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                .GroupBy(QualifiedMethod,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.ToArray(),StringComparer.Ordinal);
        }
        var site="";
        try{
            if(!index.Methods.TryGetValue(this.Method,out var methods)||methods is not [var method]){throw Unsupported();}
            var position=method.GetLocation().GetLineSpan();
            site=$" ({position.Path}:{position.StartLinePosition.Line+1})";
            if(method.Modifiers.Any(SyntaxKind.StaticKeyword)&&method.ReturnType is PredefinedTypeSyntax returnType&&returnType.Keyword.IsKind(SyntaxKind.VoidKeyword)
                &&method.ParameterList.Parameters is [{Type:{} parameterType,Identifier.ValueText:"context"}]
                &&parameterType.ToString()=="global::Seamless.Database.SqlServer.SqlServerTriggerContext"&&method.Body is{} imperative){
                var program=new SqlServerTriggerProgram(this.Events,this.NotForReplication,new ImperativeReader().Read(imperative));
                _=program.ToSql(schema,table,name,insteadOf);
                return program;
            }
            throw Unsupported();
        }catch(Exception error) when(error is NotSupportedException or ArgumentException or InvalidDataException or Query.SqlQueryException){
            throw new InvalidDataException($"{schema}.{table}.{name} — 公開 C# のトリガー本体を変換できません。{site}",error);
        }
    }

    private static string QualifiedMethod(MethodDeclarationSyntax method)=>string.Join(".",method.Ancestors().Reverse().Select(node=>node switch{
        BaseNamespaceDeclarationSyntax space=>space.Name.ToString().Replace("@","",StringComparison.Ordinal),
        TypeDeclarationSyntax type=>type.Identifier.ValueText,
        _=>null
    }).OfType<string>().Append(method.Identifier.ValueText));

    private static string Optional(string? first,string? second)=>second is not null?","+(first is null?"null":Q(first))+","+Q(second):first is null?"":","+Q(first);
    private static string List(IEnumerable<string> values)=>"["+string.Join(",",values)+"]";
    private static string Q(string value)=>SymbolDisplay.FormatLiteral(value,true);
    private static string Number(int value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Indent(int depth)=>new(' ',depth*4);
    private static NotSupportedException Unsupported()=>new("Unsupported C# source operation for an imported SQL trigger.");
}

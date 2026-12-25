using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL のビューと関数を C# へ訳す。答えが変わる物は訳さず、理由を返す。</summary>
public sealed class PostgreSqlViewTranslator:IViewTranslator{
    /// <inheritdoc/>
    // 訳の規則を変えたら上げる(生成物の指紋に入る)。
    public string Version=>"PostgreSqlViewTranslator-1";
    SqlDialect IViewTranslator.Dialect=>SqlDialect.PostgreSql;

    /// <inheritdoc/>
    public ViewTranslationResult Translate(ViewTranslationRequest request){
        ArgumentNullException.ThrowIfNull(request);
        var catalog=new TranslationCatalog(request.RootNamespace,request.ContainerType,request.DatabaseCollation,request.Relations.Select(SqlServerViewTranslator.Relation)){
            // 目録の定義は、必ずスキーマ付きの名前で書かれている。付いていない名前は、PostgreSQL 自身の物。
            DefaultSchema="pg_catalog",
            SchemaIdentifiers=request.SchemaIdentifiers,
            ScalarRoutines=request.ScalarRoutines,
            UseNamespaceReaders=request.UseNamespaceReaders
        };
        var writer=new ViewWriter(catalog);
        var translations=new List<ViewTranslation>();
        var translated=new List<ViewTranslationTarget>();
        var issues=new List<CompatibilityIssue>();
        foreach(var target in request.Views){
            var translation=Translate(catalog,writer,target,request.PreserveDuplicateRows,request.UseClrResultTypes);
            issues.AddRange(translation.Diagnostics.Select(diagnostic=>new CompatibilityIssue(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,diagnostic.Code,
                diagnostic.Severity==TranslationSeverity.Warning?diagnostic.Message:$"{diagnostic.Message}({diagnostic.Line}行 {diagnostic.Column}文字目)このビューは取り込みません。",[])));
            if(!translation.Succeeded){continue;}
            translations.Add(translation);
            translated.Add(target);
        }
        return new(translated,translations.Count==0?null:new("Queries/Views.cs",writer.SourceFile(translations)),issues);
    }
    private static ViewTranslation Translate(TranslationCatalog catalog,ViewWriter writer,ViewTranslationTarget target,bool preserveDuplicateRows,bool useClrResultTypes){
        var (schema,view)=(target.Schema,target.View);
        try{
            var syntax=new PgSyntax(view.Definition??throw new TranslationUnsupportedException("PGT003","ビューの定義を読めません。",1,1));
            var binder=new PgBinder(catalog,syntax);
            var columns=catalog.Find(schema,view.Name)!.Columns;
            var bound=binder.Query(syntax.Query(),[..columns.Select(static column=>PgType.Of(column.Type)!)],preserveDuplicateRows);
            var known=binder.Types(bound);
            bound=Declare(bound,[..columns.Select((column,index)=>column.Type.Precision==PgType.OpenPrecision?known[index].Descriptor with{Precision=PgType.OpenPrecision}:column.Type)]);
            var shape=writer.Shape(schema,view.Name,bound,[..columns.Select(static column=>column.Name)],useClrResultTypes);
            var expression=new CSharpEmitter(offerImportedLeftPrimaryKey:catalog.UseNamespaceReaders){TextRules=catalog.TextRules}
                .Query(bound,shape.RowType,[..shape.Columns.Select(static column=>column.Type)],preserveDuplicateRows,useClrResultTypes);
            return writer.Write(shape,expression,binder.Warnings.Distinct().ToArray());
        }catch(TranslationUnsupportedException error){
            return new(schema,view.Name,null,null,null,[],[error.Diagnostic]);
        }
    }
    // 値は変えずに、目録と同じ長さと桁を付ける。
    private static SqlTranslation.BoundQuery Declare(SqlTranslation.BoundQuery query,SqlTypeDescriptor[] types){
        if(query is BoundSetQuery set){return new BoundSetQuery(Declare(set.Left,types),Declare(set.Right,types),set.Operation,set.All);}
        var select=(BoundSelect)query;
        for(var index=0;index<types.Length;index++){
            var item=select.SelectItems[index];
            if(item.Expression.Type!=types[index]){select.SelectItems[index]=item with{Expression=new BoundConvert(item.Expression,types[index],-1)};}
        }
        return select;
    }

    private const string NoRoutine="手続きの変換は、まだできません。";
    TranslatedScalarFunction IViewTranslator.ScalarFunction(RoutineCatalog routine,TranslationCatalog catalog)=>PgRoutineTranslator.Scalar(routine,catalog);
    TranslatedTableFunction IViewTranslator.TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> parameterNames,string rowType)=>PgRoutineTranslator.Table(routine,columns,catalog,parameterNames,rowType);
    TranslatedProcedure? IViewTranslator.Procedure(RoutineCatalog routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,bool observed,out string reason){
        reason=NoRoutine;
        return null;
    }
    string IViewTranslator.OmittedProcedureReason(RoutineCatalog routine,string reason)=>reason;
    HashSet<(string Schema,string Name)> IViewTranslator.ObservedProcedures(DatabaseCatalog catalog)=>[];
    IEnumerable<(string Code,string Difference)> IViewTranslator.ProcedureDifferences(RoutineCatalog routine)=>[];
}

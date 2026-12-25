using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL のビューと関数と手続きを C# へ訳す。答えが変わる物は訳さず、理由を返す。</summary>
public sealed class PostgreSqlViewTranslator:IViewTranslator{
    /// <inheritdoc/>
    // 訳の規則を変えたら上げる(生成物の指紋に入る)。
    public string Version=>"PostgreSqlViewTranslator-2";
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

    private const string NoPublish="手続きの変換はできていますが、取り込んだ後の公開の部分が SQL Server の手続きしか読めないため、まだ取り込みません。";
    /// <summary>手続きも訳すか。公開の部分が PostgreSQL の手続きを読めるようになるまでは、試験だけが使う。</summary>
    internal bool TranslatesProcedures{get;init;}
    private DatabaseCatalog? database;
    private Procedures? procedures;
    // 目録の全部の手続きの訳。訳せない手続きを呼ぶ手続きも、訳せない。
    private sealed class Procedures{
        internal Dictionary<(string Schema,string Name),(TranslatedProcedure Result,PlpgsqlTranslator Translator)> Translated{get;}=[];
        internal Dictionary<(string Schema,string Name),string> Refused{get;}=[];

        internal Procedures(DatabaseCatalog database,TranslationCatalog catalog){
            var routines=database.Schemas.SelectMany(static schema=>schema.Routines).Where(static routine=>routine.Kind==RoutineKind.StoredProcedure).ToArray();
            for(var count=-1;count!=this.Refused.Count;){
                count=this.Refused.Count;
                foreach(var routine in routines.Where(routine=>!this.Refused.ContainsKey((routine.SchemaName,routine.Name)))){
                    var key=(routine.SchemaName,routine.Name);
                    try{
                        this.Translated[key]=PlpgsqlTranslator.Procedure(routine,catalog,database,PgRoutineTranslator.Header(routine),CSharpDatabaseGenerator.RoutineParameterNames(routine,hasReceiver:true),
                            this.Refused.Keys.ToHashSet());
                    }catch(TranslationUnsupportedException error){this.Refused.Add(key,PgRoutineTranslator.Reason(error));}
                }
                foreach(var key in this.Refused.Keys){this.Translated.Remove(key);}
                foreach(var (key,item) in this.Translated.ToArray()){
                    var called=this.Called(key);
                    var reason=called.Any(name=>this.Translated.GetValueOrDefault(name).Translator is{EndsTransaction:true})?"呼ぶ手続きの中に、COMMIT か ROLLBACK があるため、変換できません。"
                        :called.Any(name=>this.Translated.GetValueOrDefault(name).Translator is{UsesClock:true})?"呼ぶ手続きの中で、取引の始まりの日時を読むため、変換できません。日時を引数で渡すと、変換できます。":null;
                    if(reason is not null){this.Refused.Add(key,reason);}
                }
            }
        }
        // 直接と間接に呼ぶ手続き。自分を呼ぶときだけ、自分も入る。
        private HashSet<(string Schema,string Name)> Called((string Schema,string Name) key){
            var called=new HashSet<(string Schema,string Name)>();
            var waiting=new Queue<(string Schema,string Name)>([key]);
            while(waiting.TryDequeue(out var next)){
                foreach(var name in this.Translated.TryGetValue(next,out var item)?item.Translator.Calls:[]){
                    if(called.Add(name)){waiting.Enqueue(name);}
                }
            }
            return called;
        }
    }
    TranslatedScalarFunction IViewTranslator.ScalarFunction(RoutineCatalog routine,TranslationCatalog catalog)=>PgRoutineTranslator.Scalar(routine,catalog);
    TranslatedTableFunction IViewTranslator.TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> parameterNames,string rowType)=>PgRoutineTranslator.Table(routine,columns,catalog,parameterNames,rowType);
    TranslatedProcedure? IViewTranslator.Procedure(RoutineCatalog routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,bool observed,out string reason){
        reason=NoPublish;
        this.procedures??=new(this.database!,catalog);
        var key=(routine.SchemaName,routine.Name);
        if(this.procedures.Refused.TryGetValue(key,out var refused)){
            reason=refused;
            return null;
        }
        return this.TranslatesProcedures?this.procedures.Translated[key].Result:null;
    }
    string IViewTranslator.OmittedProcedureReason(RoutineCatalog routine,string reason)=>reason;
    HashSet<(string Schema,string Name)> IViewTranslator.ObservedProcedures(DatabaseCatalog catalog){
        this.database=catalog;
        this.procedures=null;
        return [];
    }
    IEnumerable<(string Code,string Difference)> IViewTranslator.ProcedureDifferences(RoutineCatalog routine)=>
        this.procedures?.Translated.GetValueOrDefault((routine.SchemaName,routine.Name)).Translator is{UsesClock:true}
            ?[("POSTGRESQL_PROCEDURE_CLOCK","今の日時は、元の DB では取引の始まりの時刻です。取り込んだ後は、手続きの始まりの時刻になります。時差の無い型の日時は、動かすコンピューターの時差で決まります。")]:[];
}

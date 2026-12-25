using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

/// <summary>
/// MySQL のビュー、関数、手続きを C# へ訳す。目録を読むときに、同じ値になる T-SQL へ直してあるので、その後は SQL Server と同じ部品を使う。
/// </summary>
internal sealed class MySqlViewTranslator:IViewTranslator{
    private readonly SqlServerViewTranslator translator=new();
    private IViewTranslator Translator=>this.translator;
    // 直し方を変えたら上げる。
    public string Version=>"MySqlReader-2|"+this.translator.Version;
    public ViewTranslationResult Translate(ViewTranslationRequest request)=>this.translator.Translate(request);
    public Query.SqlDialect Dialect=>Query.SqlDialect.MySql;
    public TranslatedScalarFunction ScalarFunction(RoutineCatalog routine,TranslationCatalog catalog)=>this.Translator.ScalarFunction(routine,catalog);
    public string? StandaloneScalarBody(RoutineCatalog routine,string collation)=>this.Translator.StandaloneScalarBody(routine,collation);
    public TranslatedTableFunction TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,string rowType)=>
        this.Translator.TableFunction(routine,columns,catalog,parameterNames,rowType);
    public TranslatedProcedure? Procedure(RoutineCatalog routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,bool observed,out string reason)=>
        this.Translator.Procedure(routine,catalog,parameterNames,observed,out reason);
    public string OmittedProcedureReason(RoutineCatalog routine,string reason)=>"C# に変換できない処理があるため、取り込みません。理由: "+reason;
    public HashSet<(string Schema,string Name)> ObservedProcedures(DatabaseCatalog catalog)=>this.Translator.ObservedProcedures(catalog);
    // MySQL の手続きは、エラーの所で止まる。計算の失敗は、直すときに、元と同じ NULL かエラーに分けてある。
    public IEnumerable<(string Code,string Difference)> ProcedureDifferences(RoutineCatalog routine)=>[];
}

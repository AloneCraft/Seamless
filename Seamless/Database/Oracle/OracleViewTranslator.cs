using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

/// <summary>
/// Oracle のビューを C# へ訳す。目録を読むときに、同じ値になる T-SQL へ直してあるので、その後は SQL Server と同じ部品を使う。
/// </summary>
internal sealed class OracleViewTranslator:IViewTranslator{
    private readonly SqlServerViewTranslator translator=new();
    private IViewTranslator Translator=>this.translator;
    // 直し方を変えたら上げる。
    public string Version=>"OracleReader-2|"+this.translator.Version;
    public ViewTranslationResult Translate(ViewTranslationRequest request)=>this.translator.Translate(request with{KeepsDecimals=true});
    public Query.SqlDialect Dialect=>Query.SqlDialect.Oracle;
    public TranslatedScalarFunction ScalarFunction(RoutineCatalog routine,TranslationCatalog catalog)=>this.Translator.ScalarFunction(routine,Keeping(catalog));
    public string? StandaloneScalarBody(RoutineCatalog routine,string collation)=>null;
    public TranslatedTableFunction TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,string rowType)=>
        this.Translator.TableFunction(routine,columns,Keeping(catalog),parameterNames,rowType);
    public TranslatedProcedure? Procedure(RoutineCatalog routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,bool observed,out string reason)=>
        this.Translator.Procedure(routine,Keeping(catalog),parameterNames,observed,out reason);
    private static TranslationCatalog Keeping(TranslationCatalog catalog){
        catalog.KeepsDecimals=true;
        return catalog;
    }
    public string OmittedProcedureReason(RoutineCatalog routine,string reason)=>"C# に変換できない処理があるため、取り込みません。理由: "+reason;
    public HashSet<(string Schema,string Name)> ObservedProcedures(DatabaseCatalog catalog)=>this.Translator.ObservedProcedures(catalog);
    public IEnumerable<(string Code,string Difference)> ProcedureDifferences(RoutineCatalog routine)=>[];
}

namespace Seamless.Database.Rdbms;

/// <summary>訳に渡す列。名前は生成器が付けた C# の名前。</summary>
public sealed record ViewTranslationColumn(string Name,string CSharpName,DatabaseType Type){
    /// <summary>番号が自動で付く列か。</summary>
    public bool IsIdentity{get;init;}
    /// <summary>ほかの列から計算する列か。</summary>
    public bool IsComputed{get;init;}
}

/// <summary>
/// 訳の中で FROM に書ける表やビュー。<paramref name="Access"/> は読み取りの入口 q からたどる式(q を除く)、
/// <paramref name="RowType"/> は行の型の完全な名前(global:: から)。どちらも生成器が出すコードの名前に合わせる。
/// </summary>
public sealed record ViewTranslationRelation(string Schema,string Name,string Access,string RowType,IReadOnlyList<ViewTranslationColumn> Columns,bool IsView){
    internal (string Column,string KeyType)? IntegralPrimaryKey{get;init;}
    internal IReadOnlyList<string> PrimaryKey{get;init;}=[];
}

/// <summary>訳すビュー1つ。</summary>
public sealed record ViewTranslationTarget(string Schema,ViewCatalog View);

/// <summary>
/// ビューの訳の頼み。生成器が自分の名前の付け方で作って、<see cref="IViewTranslator"/> に渡す。
/// </summary>
/// <param name="RootNamespace">生成されるコードのルートの名前空間。</param>
/// <param name="ContainerType">コンテナの型の完全な名前(global:: から)。</param>
/// <param name="DatabaseCollation">DB の既定の照合順序。</param>
/// <param name="SchemaIdentifiers">SQL 上のスキーマ名から、生成器が付けた C# の名前への対応。</param>
/// <param name="Relations">FROM に書ける表とビュー。</param>
/// <param name="Views">訳すビュー。</param>
public sealed record ViewTranslationRequest(
    string RootNamespace,
    string ContainerType,
    string DatabaseCollation,
    IReadOnlyDictionary<string,string> SchemaIdentifiers,
    IReadOnlyList<ViewTranslationRelation> Relations,
    IReadOnlyList<ViewTranslationTarget> Views){
    internal IReadOnlyList<SqlTranslation.CatalogScalarRoutine> ScalarRoutines{get;init;}=[];
    internal bool UseNamespaceReaders{get;init;}
    internal bool PreserveDuplicateRows{get;init;}
    internal bool UseClrResultTypes{get;init;}
}

/// <summary>
/// ビューの訳の結果。<paramref name="Translated"/> に入ったビューだけが <paramref name="Source"/> に含まれる。
/// 訳せなかったビューは <paramref name="Issues"/> に理由と回避策を持つ。
/// </summary>
public sealed record ViewTranslationResult(
    IReadOnlyList<ViewTranslationTarget> Translated,
    GeneratedSourceFile? Source,
    IReadOnlyList<CompatibilityIssue> Issues);

/// <summary>
/// SQL のビューの定義を、生成されるコンテナの読み取りの入口への拡張プロパティ(C#)へ訳す部品。
/// 製品ごとに作る(SQL Server は Seamless.Database.SqlServer の SqlServerViewTranslator)。
/// </summary>
public interface IViewTranslator{
    /// <summary>訳の規則の版。生成物の指紋に混ぜる(版が変われば生成物を作り直す)。</summary>
    string Version{get;}
    /// <summary>ビューを訳す。訳せないビューは例外にせず、結果の Issues に入れる。</summary>
    ViewTranslationResult Translate(ViewTranslationRequest request);
    /// <summary>目録の元の製品に合う、訳の部品。元の製品の記録が無い目録は SQL Server のもの。部品の無い製品は、表だけを取り込める。</summary>
    internal static IViewTranslator For(DatabaseCatalog catalog)=>(catalog.SqlOrigin?.Dialect??Query.SqlDialect.SqlServer) switch{
        Query.SqlDialect.SqlServer=>new SqlServer.SqlServerViewTranslator(),
        Query.SqlDialect.MySql=>new MySql.MySqlViewTranslator(),
        Query.SqlDialect.Oracle=>new Oracle.OracleViewTranslator(),
        Query.SqlDialect.PostgreSql=>new PostgreSql.PostgreSqlViewTranslator(),
        var dialect=>new MissingTranslator(dialect)
    };
    /// <summary>元の定義が書かれている SQL の製品。</summary>
    internal Query.SqlDialect Dialect{get;}
    /// <summary>1つの値を返す関数を、C# の本体へ訳す。訳せなければ理由を返す。</summary>
    internal TranslatedScalarFunction ScalarFunction(RoutineCatalog routine,SqlTranslation.TranslationCatalog catalog);
    /// <summary>表を読まない関数の、取り込みの時に作っておいた C# の本体。無ければ null。</summary>
    internal string? StandaloneScalarBody(RoutineCatalog routine,string collation)=>null;
    /// <summary>行の集まりを返す関数を、C# の本体へ訳す。訳せなければ理由を返す。</summary>
    internal TranslatedTableFunction TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,SqlTranslation.TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> parameterNames,string rowType);
    /// <summary>手続きを、文を1つずつ C# へ訳す。訳せなければ null と理由を返す。</summary>
    /// <param name="observed">ほかの手続きが、この手続きの結果や戻り値を使うか。</param>
    internal SqlTranslation.TranslatedProcedure? Procedure(RoutineCatalog routine,SqlTranslation.TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,
        bool observed,out string reason);
    /// <summary>訳せなかった手続きを取り込まない理由。何が含まれているかを、利用者が読める言葉で書く。</summary>
    internal string OmittedProcedureReason(RoutineCatalog routine,string reason);
    /// <summary>結果や戻り値を、ほかの手続きが使う手続き。名前はどちらも大文字。</summary>
    internal HashSet<(string Schema,string Name)> ObservedProcedures(DatabaseCatalog catalog);
    /// <summary>訳せた手続きのうち、元の製品と動きが変わる所。取り込みは止めない。</summary>
    internal IEnumerable<(string Code,string Difference)> ProcedureDifferences(RoutineCatalog routine);
}

/// <summary>訳の部品がまだ無い製品のための、何も訳さない部品。ビュー、関数、手続きを、理由を付けて外す。</summary>
internal sealed class MissingTranslator(Query.SqlDialect dialect):IViewTranslator{
    private string Reason=>dialect switch{
        Query.SqlDialect.PostgreSql=>"PostgreSQL",
        Query.SqlDialect.MySql=>"MySQL",
        _=>dialect.ToString()
    }+" の SQL を C# へ変換する部品がまだ無いため、取り込みません。";
    public string Version=>dialect+"-Missing";
    public ViewTranslationResult Translate(ViewTranslationRequest request)=>new([],null,[..request.Views.Select(target=>
        new CompatibilityIssue(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,"TRANSLATOR_MISSING",this.Reason,[]))]);
    public Query.SqlDialect Dialect=>dialect;
    public TranslatedScalarFunction ScalarFunction(RoutineCatalog routine,SqlTranslation.TranslationCatalog catalog)=>new(null,this.Reason,false);
    public TranslatedTableFunction TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,SqlTranslation.TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> parameterNames,string rowType)=>new(null,this.Reason);
    public SqlTranslation.TranslatedProcedure? Procedure(RoutineCatalog routine,SqlTranslation.TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,
        bool observed,out string reason){
        reason=this.Reason;
        return null;
    }
    public string OmittedProcedureReason(RoutineCatalog routine,string reason)=>reason;
    public HashSet<(string Schema,string Name)> ObservedProcedures(DatabaseCatalog catalog)=>[];
    public IEnumerable<(string Code,string Difference)> ProcedureDifferences(RoutineCatalog routine)=>[];
}

/// <summary>1つの値を返す関数の訳。Body は波括弧を除いた中身。</summary>
internal sealed record TranslatedScalarFunction(string? Body,string? Diagnostic,bool RunsAsOwner);
/// <summary>行の集まりを返す関数の訳。</summary>
internal sealed record TranslatedTableFunction(string? Body,string? Diagnostic){
    /// <summary>訳した後に列の型が変わったときの、新しい型。</summary>
    internal IReadOnlyList<DatabaseType>? ColumnTypes{get;init;}
    /// <summary>行が重ならないと証明できて、ISet を返す形。</summary>
    internal bool ReturnsUniqueRows{get;init;}
    /// <summary>1つの SELECT ではなく、文を順に実行して行を作る形。</summary>
    internal bool HasStatements{get;init;}
    /// <summary>SQL Server の指定。1つの SELECT の関数だけが持つ。</summary>
    internal bool? SchemaBinding{get;init;}
    internal bool IsNative{get;init;}
}

/// <summary>
/// 取り込むビューを C# に変換する設定。訳せないビューは理由を報告する。
/// </summary>
public sealed record ViewImportOptions(IViewTranslator Translator){
    internal bool PreserveDuplicateRows{get;init;}
}

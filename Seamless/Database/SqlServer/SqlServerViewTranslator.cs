using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.SqlServer;

/// <summary>
/// SQL Server のビューを、T-SQL 翻訳器(Seamless.Database.SqlTranslation)で C# のビューへ訳す。
/// 訳せないビューは、翻訳器の診断を「何が同じにならないか」と回避策の候補にして返す。
/// </summary>
public sealed class SqlServerViewTranslator:IViewTranslator{
    /// <inheritdoc/>
    // 訳の規則を変えたら上げる(生成物の指紋に入る)。
    public string Version{
        get{
            var version="SqlViewTranslator-22";
            if(Enabled(SqlViewTranslator.ExpandViewPredicateSwitch)){version+="|ExpandedViewPredicate";}
            if(Enabled(SqlViewTranslator.EarlyIntegerJoinPredicateSwitch)){version+="|EarlyIntegerJoinPredicate";}
            if(Enabled(SqlViewTranslator.ImportedLeftPrimaryKeySwitch)){version+="|ImportedLeftPrimaryKey";}
            if(Enabled(SqlViewTranslator.CorrelatedIntegerCountSwitch)){version+="|CorrelatedIntegerCount";}
            return version;
        }
    }
    private static bool Enabled(string name)=>AppContext.TryGetSwitch(name,out var value)&&value;

    /// <inheritdoc/>
    public ViewTranslationResult Translate(ViewTranslationRequest request){
        ArgumentNullException.ThrowIfNull(request);
        var catalog=new TranslationCatalog(request.RootNamespace,request.ContainerType,request.DatabaseCollation,request.Relations.Select(Relation)){
            SchemaIdentifiers=request.SchemaIdentifiers,
            ScalarRoutines=request.ScalarRoutines,
            UseNamespaceReaders=request.UseNamespaceReaders,
            KeepsDecimals=request.KeepsDecimals,
        };
        var translator=new SqlViewTranslator(catalog){
            ViewDefinition=(schema,name)=>request.Views.FirstOrDefault(target=>
                string.Equals(target.Schema,schema,StringComparison.OrdinalIgnoreCase)
                &&string.Equals(target.View.Name,name,StringComparison.OrdinalIgnoreCase))?.View.Definition
        };
        var translations=new List<ViewTranslation>();
        var translated=new List<ViewTranslationTarget>();
        var issues=new List<CompatibilityIssue>();
        foreach(var target in request.Views){
            var schemaReader=catalog.ReaderType(target.Schema);var schemaIdentifier=catalog.SchemaIdentifier(target.Schema);
            if(target.View.Definition is not{} definition){
                issues.Add(new(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,"NO_DEFINITION",
                    "ビューの定義を読めない(暗号化されているか、権限が無い)ため、訳せない。",
                    [new("ReadDefinition","定義を読める権限(VIEW DEFINITION)で接続し直すか、暗号化を外した定義を用意すると訳せる。")]));
                continue;
            }
            var translation=translator.Translate(target.Schema,target.View.Name,definition,request.PreserveDuplicateRows,request.UseClrResultTypes);
            if(translation.Succeeded){
                translations.Add(translation);
                translated.Add(target);
                // 訳せても、本物と同じにならない所(再現できない動きの模擬)は残った差として報告する。
                foreach(var warning in translation.Diagnostics.Where(static diagnostic=>diagnostic.Severity==TranslationSeverity.Warning)){
                    issues.Add(new(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,warning.Code,warning.Message,[]));
                }
                continue;
            }
            var unsupported=translation.Diagnostics.First(static diagnostic=>diagnostic.Severity==TranslationSeverity.Unsupported);
            issues.Add(new(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,unsupported.Code,
                $"{unsupported.Message}({unsupported.Line}行 {unsupported.Column}文字目)。このビューは訳せないため、取り込まない。",
                Workarounds(unsupported.Code,schemaReader,schemaIdentifier,target,definition)));
        }
        GeneratedSourceFile? source=null;
        if(translations.Count>0){
            source=new("Queries/Views.cs",translator.SourceFile(translations));
        }
        return new(translated,source,issues);
    }

    Query.SqlDialect IViewTranslator.Dialect=>Query.SqlDialect.SqlServer;
    TranslatedScalarFunction IViewTranslator.ScalarFunction(RoutineCatalog routine,TranslationCatalog catalog){
        SqlServerRoutineCompiler.TryCompileWithReader(routine,catalog,out var body,out var reason,out var owner);
        return new(body,reason,owner);
    }
    string? IViewTranslator.StandaloneScalarBody(RoutineCatalog routine,string collation){
        SqlServerRoutineCompiler.TryCompile(routine,collation,out var implementation,out _);
        return implementation?.CSharpBody;
    }
    TranslatedTableFunction IViewTranslator.TableFunction(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> parameterNames,string rowType)=>SqlServerTableFunctionTranslator.Translate(routine,columns,catalog,parameterNames,rowType);
    TranslatedProcedure? IViewTranslator.Procedure(RoutineCatalog routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> parameterNames,
        bool observed,out string reason)=>ProcedureTranslator.Translate(routine,catalog,this.source,parameterNames,observed,out reason);
    // 手続きの変換が、主キーと、文が読む表・書く表を調べる目録。生成器は、手続きを訳す前に必ず ObservedProcedures を呼ぶ。
    private SourceDatabase? source;
    HashSet<(string Schema,string Name)> IViewTranslator.ObservedProcedures(DatabaseCatalog catalog){
        this.source=new(catalog);
        return ProcedureTranslator.ObservedProcedures(catalog);
    }
    IEnumerable<(string Code,string Difference)> IViewTranslator.ProcedureDifferences(RoutineCatalog routine){
        var differences=ProcedureTranslator.Differences(routine.Definition!);
        if(differences.StopsOnError){yield return ("PROCEDURE_STOPS_ON_ERROR","元の手続きは、エラーの後も次の文へ進みます。変換後は、エラーが起きた所で止まります。");}
        if(differences.FailsOnComputationError){yield return ("PROCEDURE_FAILS_ON_COMPUTATION_ERROR","元の手続きは、失敗した計算を NULL にして続けます。変換後は、エラーになります。");}
        if(differences.DroppedLockHints){yield return ("PROCEDURE_DROPPED_LOCK_HINTS","ロックの指定は、結果に影響しないため外しました。");}
        if(differences.UnorderedCursor){yield return ("PROCEDURE_UNORDERED_CURSOR","並べ替えの無いカーソルがあります。行を読む順番は、元の手続きでも変換後でも決まっていません。");}
    }
    // 対象外の手続きに何が含まれているかを、利用者が読める言葉で並べる。
    string IViewTranslator.OmittedProcedureReason(RoutineCatalog routine,string reason){
        using var reader=new StringReader(routine.Definition!);
        var features=new ProcedureFeatures();
        new TSql180Parser(true).Parse(reader,out _).Accept(features);
        return features.FullText
            ?"SQL Server の全文検索を使う手続きです。SeamlessDB にはこの検索が無いため、取り込みません。"
            :"C# に変換できない処理があるため、取り込みません。"+(reason.Length==0?"":"理由: "+reason)+
                (features.Names.Count==0?"":" 含まれる処理: "+string.Join("、",features.Names)+"。");
    }

    private sealed class ProcedureFeatures:TSqlFragmentVisitor{
        public List<string> Names{get;}=[];
        public bool FullText{get;private set;}
        private void Add(string name){if(!this.Names.Contains(name)){this.Names.Add(name);}}
        public override void Visit(FullTextTableReference node)=>this.FullText=true;
        public override void Visit(FullTextPredicate node)=>this.FullText=true;
        public override void Visit(DataModificationStatement node)=>this.Add("行の変更");
        public override void Visit(TryCatchStatement node)=>this.Add("失敗したときの処理 (TRY…CATCH)");
        public override void Visit(BeginTransactionStatement node)=>this.Add("取引の開始と確定");
        public override void Visit(ExecutableStringList node)=>this.Add("文字列で組み立てた SQL の実行");
        public override void Visit(DeclareCursorStatement node)=>this.Add("カーソル");
        public override void Visit(AlterTableStatement node)=>this.Add("表の定義の変更");
        public override void Visit(IndexStatement node)=>this.Add("索引の定義の変更");
    }

    internal static CatalogRelation Relation(ViewTranslationRelation relation)=>
        new(relation.Schema,relation.Name,relation.Access,relation.RowType,
            relation.Columns.Select(column=>new CatalogColumn(column.Name,column.CSharpName,Type(column.Type),column.Type.IsNullable){
                IsTypedSqlServerValue=column.Type.RuntimeType is{} type&&Functions.SqlServerUdtBinary.IsUdt(type)
                    ||relation.IsView&&Functions.SqlServerUdtBinary.ClrType(column.Type.SqlTypeName) is not null,
                IsXmlValue=column.Type.RuntimeType==typeof(SqlXmlValue),
                IsIdentity=column.IsIdentity,
                IsComputed=column.IsComputed
            }).ToArray(),relation.IsView){
                IntegralPrimaryKey=relation.IntegralPrimaryKey,PrimaryKey=relation.PrimaryKey
            };

    // 取込の目録の型(SQL Server の型名は SqlTypeName、文字列の長さは文字数、max は長さ無し)を翻訳器の型にする。
    private static SqlTypeDescriptor Type(DatabaseType type){
        var name=type.SqlTypeName??throw new InvalidOperationException("SQL Server の型名の無い列は訳せない。");
        int? length=type.MaximumLength;
        if(length is null&&name is "varchar" or "nvarchar" or "varbinary" or "char" or "nchar" or "binary"){length=-1;}
        return SqlTypeDescriptor.Of(name,length,type.Precision,type.Scale,type.Collation);
    }

    // 訳せない構文ごとの書き直し方。どれも「同じ結果になる別の書き方」で、黙って当てはしない。
    private static IReadOnlyList<CompatibilityWorkaround> Workarounds(string code,string readerType,string schemaIdentifier,ViewTranslationTarget target,string definition){
        var list=new List<CompatibilityWorkaround>();
        var rewrite=code switch{
            "SQLT004"=>"共通テーブル式(WITH)を別のビューに分け、そのビューを FROM で使う形に書き直すと訳せる。",
            "SQLT030" or "SQLT033"=>"ビューの ORDER BY は SQL Server でも結果の順を保証しない。ORDER BY・TOP を外したビューにし、並べ替えと件数の制限は呼び出し側(OrderBy・Take)で書く。",
            "SQLT034"=>"FOR XML・FOR JSON を外したビューにし、XML や JSON は呼び出し側で組み立てる。",
            "SQLT037"=>"ROLLUP・CUBE は、集計の単位ごとのビューを UNION ALL でつなぐ形に書き直すと訳せる。",
            "SQLT050"=>"別の DB の表は訳せない。その表も同じ DB へ取り込んでから、同じ DB の表を使う形に書き直す。",
            "SQLT051"=>"使っている表かビューが取り込み元に無い。先にそれを取り込むか、定義を直す。",
            "SQLT063"=>"全文検索は再現しない。LIKE などの比較に書き直すと訳せるが、結果(順位や語の切り方)は変わる。",
            "SQLT069"=>"日付の足し引きを DATEADD・DATEDIFF に書き直すと訳せる。",
            "SQLT090"=>"ユーザー定義関数か XML のメソッドを呼んでいる。関数の中身を先に C# で書けば(関数の回避策)、それを使う形で手で書ける。",
            "SQLT091"=>"この形の OVER は訳せない。行の順番が1つに決まらないときは、主キーの列を OVER の ORDER BY に足すと訳せるが、同じ値の行に付く番号が今と変わることがある。",
            "SQLT092"=>"WITHIN GROUP はまだ訳せない。GroupBy と並べ替えを使う C# で手で書く。",
            "SQLT096" or "SQLT097" or "SQLT098" or "SQLT099"=>"この関数(またはこの使い方)の部品がまだ無い。Seamless.Database.SqlServer.Functions に部品を足すか、C# で手で書く。",
            "SQLT010" or "SQLT110" or "SQLT111"=>"この型(または型の変換)は扱えない。列を扱える型へ CAST したビューにすると訳せるが、値の範囲や精度が変わることがある。",
            _=>null,
        };
        if(rewrite is not null){list.Add(new("Rewrite",rewrite));}
        list.Add(new("ManualCSharp","C# のビューを手で書く。下書きの中身を、元の定義と同じ結果になるように書く。",
            $"// 元の定義(T-SQL)\n// {definition.Replace("\r\n","\n").Replace("\n","\n// ")}\npublic static partial class {schemaIdentifier}ManualViews{{\n    extension({readerType} q){{\n        public global::System.Collections.Generic.IEnumerable<行の型> {target.View.Name}=>throw new global::System.NotImplementedException();\n    }}\n}}"));
        return list;
    }
}

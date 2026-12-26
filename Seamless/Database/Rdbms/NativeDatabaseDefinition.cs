using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Seamless.Database.Compilation;

namespace Seamless.Database.Rdbms;

public enum NativeDiagnosticSeverity{Warning,Unsupported,CompilationError}
public sealed record NativeSourceLocation(string Path,int Start,int Length,int Line,int Column);
public sealed record NativeDiagnostic(string Code,string Message,NativeDiagnosticSeverity Severity,string?ObjectName,NativeSourceLocation?Location);
public sealed record NativeColumn(string Name,string ClrType,bool IsNullable){
    public string MemberName{get;init;}=Name;
    public int?LogicalMaximumLength{get;init;}
    public string?SourceSqlTypeName{get;init;}
    public string?SourceCollation{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal byte? FixedDecimalPrecision{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal byte? FixedDecimalScale{get;init;}
}
public sealed record NativeTable(string Schema,string Name,string PropertyName,ImmutableArray<NativeColumn>Columns,ImmutableArray<string>PrimaryKey){
    public string?SourceFeatures{get;init;}
}
public sealed record NativeParameter(string Name,string ClrType,bool IsNullable){
    [JsonInclude]internal string? SqlServerType{get;init;}
    [JsonInclude]internal string? SqlServerName{get;init;}
    [JsonInclude]internal NativeConstantExpression? DefaultValue{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal bool IsOutput{get;init;}
    /// <summary>表の形の引数なら、その表の型。</summary>
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal NativeTableType? TableType{get;init;}
}
/// <summary>手続きが使う表の型。列とキーは、C# の行の型に書いてある物。</summary>
internal sealed record NativeTableType(string Schema,string Name,ImmutableArray<NativeProcedureWorkColumn> Columns,ImmutableArray<NativeProcedureWorkKey> Keys){
    /// <summary>角かっこで囲んだ名前。</summary>
    [JsonIgnore]internal string SqlName=>$"[{this.Schema.Replace("]","]]",StringComparison.Ordinal)}].[{this.Name.Replace("]","]]",StringComparison.Ordinal)}]";
}
public sealed record NativeDatabaseDefinition(string Name,string SourceFingerprint,ImmutableArray<NativeTable>Tables,ImmutableArray<NativeQueryDefinition>Queries){
    [JsonInclude]internal ImmutableArray<NativeScalarFunction> ScalarFunctions{get;init;}=[];
}
internal sealed record NativeScalarFunction(string Schema,string Name,ImmutableArray<NativeParameter> Parameters,string ReturnClrType,string ReturnSqlType,
    NativeExpression Result,NativeSourceLocation Source){
    public ImmutableArray<NativeScalarStatement> Statements{get;init;}=[];
    public bool ExecuteAsOwner{get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool IsSchemaBound{get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? NativeSnapshotLanguage{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerDiagramObjectFlags? DiagramFlags{get;init;}
    /// <summary>PostgreSQL から取り込んだ関数の、文の流れ。</summary>
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativePlpgsql? Plpgsql{get;init;}
}
[JsonPolymorphic(TypeDiscriminatorPropertyName="Kind")]
[JsonDerivedType(typeof(NativeScalarDeclare),"Declare")]
[JsonDerivedType(typeof(NativeScalarSet),"Set")]
[JsonDerivedType(typeof(NativeScalarIf),"If")]
[JsonDerivedType(typeof(NativeScalarSelectAssignment),"SelectAssignment")]
[JsonDerivedType(typeof(NativeProcedureReturn),"Return")]
[JsonDerivedType(typeof(NativeProcedurePrint),"Print")]
[JsonDerivedType(typeof(NativeProcedureExecute),"Execute")]
[JsonDerivedType(typeof(NativeProcedureInsert),"Insert")]
[JsonDerivedType(typeof(NativeProcedureTry),"Try")]
[JsonDerivedType(typeof(NativeTableFunctionInsert),"InsertResultRows")]
[JsonDerivedType(typeof(NativeProcedurePosition),"ProcedurePosition")]
[JsonDerivedType(typeof(NativeProcedureDeclare),"ProcedureDeclare")]
[JsonDerivedType(typeof(NativeProcedureOption),"ProcedureOption")]
[JsonDerivedType(typeof(NativeProcedureWhile),"ProcedureWhile")]
[JsonDerivedType(typeof(NativeProcedureLoopExit),"ProcedureLoopExit")]
[JsonDerivedType(typeof(NativeProcedureExit),"ProcedureExit")]
[JsonDerivedType(typeof(NativeProcedureCatch),"ProcedureCatch")]
[JsonDerivedType(typeof(NativeProcedureTransaction),"ProcedureTransaction")]
[JsonDerivedType(typeof(NativeProcedureThrow),"ProcedureThrow")]
[JsonDerivedType(typeof(NativeProcedureRaise),"ProcedureRaise")]
[JsonDerivedType(typeof(NativeProcedureResult),"ProcedureResult")]
[JsonDerivedType(typeof(NativeProcedureAssignment),"ProcedureAssignment")]
[JsonDerivedType(typeof(NativeProcedureInsertRows),"ProcedureInsertRows")]
[JsonDerivedType(typeof(NativeProcedureUpdate),"ProcedureUpdate")]
[JsonDerivedType(typeof(NativeProcedureDelete),"ProcedureDelete")]
[JsonDerivedType(typeof(NativeProcedureCall),"ProcedureCall")]
[JsonDerivedType(typeof(NativePlpgsqlRead),"PlpgsqlRead")]
[JsonDerivedType(typeof(NativePlpgsqlPerform),"PlpgsqlPerform")]
[JsonDerivedType(typeof(NativePlpgsqlReturnRows),"PlpgsqlReturnRows")]
[JsonDerivedType(typeof(NativePlpgsqlCount),"PlpgsqlCount")]
[JsonDerivedType(typeof(NativePlpgsqlForRows),"PlpgsqlForRows")]
[JsonDerivedType(typeof(NativePlpgsqlForRange),"PlpgsqlForRange")]
[JsonDerivedType(typeof(NativePlpgsqlLabel),"PlpgsqlLabel")]
[JsonDerivedType(typeof(NativePlpgsqlLeave),"PlpgsqlLeave")]
[JsonDerivedType(typeof(NativePlpgsqlReturn),"PlpgsqlReturn")]
[JsonDerivedType(typeof(NativePlpgsqlTry),"PlpgsqlTry")]
[JsonDerivedType(typeof(NativePlpgsqlRaise),"PlpgsqlRaise")]
[JsonDerivedType(typeof(NativePlpgsqlNotice),"PlpgsqlNotice")]
[JsonDerivedType(typeof(NativePlpgsqlEndTransaction),"PlpgsqlEndTransaction")]
internal abstract record NativeScalarStatement{
    /// <summary>この文の中にある文。</summary>
    internal virtual IEnumerable<NativeScalarStatement> InnerStatements()=>[];
    /// <summary>この文がじかに持つ式。</summary>
    internal virtual IEnumerable<NativeExpression> OwnExpressions()=>[];
    private protected static IEnumerable<NativeExpression> Expressions(NativeProcedureRows rows)=>rows.Items.Prepend(new NativeScalarQuery(rows.Source));
}
internal sealed record NativeTableFunctionInsert(NativeQuery Query):NativeScalarStatement;
internal sealed record NativeTableFunctionColumn(string Name,string ClrType,string SqlType,bool IsNullable);
internal sealed record NativeTableFunction(ImmutableArray<NativeTableFunctionColumn> Columns,ImmutableArray<NativeScalarStatement> Statements);
internal sealed record NativeScalarDeclare(string Name,string SqlType,NativeExpression Initial):NativeScalarStatement;
internal sealed record NativeScalarSet(string Name,NativeExpression Value):NativeScalarStatement;
internal sealed record NativeScalarIf(NativeExpression Condition,ImmutableArray<NativeScalarStatement> WhenTrue,ImmutableArray<NativeScalarStatement> WhenFalse):NativeScalarStatement;
internal sealed record NativeScalarSelectAssignment(NativeQuery Query,ImmutableArray<string> Targets):NativeScalarStatement;
internal sealed record NativeProcedureReturn(int Value):NativeScalarStatement;
internal sealed record NativeProcedurePrint(NativeExpression Value):NativeScalarStatement;
internal sealed record NativeProcedureExecute(string Schema,string Name):NativeScalarStatement;
internal sealed record NativeProcedureInsert(string Schema,string Table,ImmutableArray<string> Columns,ImmutableArray<NativeExpression> Values):NativeScalarStatement;
internal sealed record NativeProcedureLine(int Line,NativeScalarStatement Statement);
internal sealed record NativeProcedureTry(ImmutableArray<NativeProcedureLine> Body,ImmutableArray<NativeScalarStatement> Catch):NativeScalarStatement;
internal sealed record NativeViewReference(string Schema,string Name);
internal sealed record NativeViewColumnReference(string Schema,string Name,string Column);
internal sealed record NativeViewDependencies(string Schema,string Name,IReadOnlyList<NativeViewReference> References){
    [JsonInclude]internal NativeViewDeclaration? Declaration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativeViewColumnReference[]? Columns{get;init;}
}
internal sealed record NativeViewDeclaration(int PropertyOrdinal,string Sha256);
public sealed record NativeAnalysisResult(NativeDatabaseDefinition Database,ImmutableArray<NativeDiagnostic>Diagnostics){
    internal IReadOnlyList<Compilation.PublishedTableRule> TableRules{get;init;}=[];
    internal IReadOnlyList<NativeViewDependencies> ViewDependencies{get;init;}=[];
}
public sealed record NativeQueryDefinition(string Name,string Schema,ImmutableArray<NativeParameter>Parameters,NativeQuery Query,NativeSourceLocation Source){
    [JsonInclude]internal bool IsView{get;init;}
    [JsonInclude]internal bool IsProcedure{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal bool IsInlineTableFunction{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal bool IsNativeTableFunction{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal NativeTableFunction? TableFunction{get;init;}
    /// <summary>PostgreSQL から取り込んだ関数か手続きの、文の流れ。</summary>
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal NativePlpgsql? Plpgsql{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal bool IsSchemaBound{get;init;}
    [JsonInclude]internal int? SqlRowCount{get;init;}
    [JsonInclude]internal NativeConditionalAssignment? Assignment{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal bool ExecuteAsOwner{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal SqlServerProcedureOptions ProcedureOptions{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerTemporalChangeProgram? TemporalChanges{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerSequenceMaintenance? SequenceMaintenance{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativeEmptyResultCheck? EmptyResultCheck{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerDateDimensionPopulation? DateDimensionPopulation{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerStagedDimensionMigration? StagedDimensionMigration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerStagedFactMigration? StagedFactMigration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerLineageAllocation? LineageAllocation{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerEtlReseed? EtlReseed{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerPolybaseConfiguration? PolybaseConfiguration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerPartitionedColumnstoreConfiguration? PartitionedColumnstoreConfiguration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerTransactionPartitionMaintenance? TransactionPartitionMaintenance{get;init;}
    internal SqlServer.SqlServerProcedureSequence? ProcedureSequence{get;init;}
    internal SqlServer.SqlServerInMemoryConfiguration? InMemoryConfiguration{get;init;}
    internal SqlServer.SqlServerLargeSalePopulation? LargeSalePopulation{get;init;}
    internal SqlServer.SqlServerStockLevel? StockLevel{get;init;}
    internal SqlServer.SqlServerTransactionalProcedure? TransactionalProcedure{get;init;}
    internal SqlServer.SqlServerRoleMaintenance? RoleMaintenance{get;init;}
    internal SqlServer.SqlServerPolicyRemoval? PolicyRemoval{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerPolicyApplication? PolicyApplication{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerAuditMaintenance? AuditMaintenance{get;init;}
    internal SqlServer.SqlServerSimulationInstallation? SimulationInstallation{get;init;}
    internal SqlServer.SqlServerWarehouseInMemoryConfiguration? WarehouseInMemoryConfiguration{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerFullTextConfiguration? FullTextConfiguration{get;init;}
    internal SqlServer.SqlServerTemporalReactivation? TemporalReactivation{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal SqlServer.SqlServerTemporalDeactivation? TemporalDeactivation{get;init;}
    internal SqlServer.SqlServerSimulationCleanup? SimulationCleanup{get;init;}
    internal SqlServer.SqlServerColumnstoreMaintenance? ColumnstoreMaintenance{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    internal ImmutableArray<NativeExpression> ProcedurePrints{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    internal ImmutableArray<NativeScalarStatement> ProcedureStatements{get;init;}
}
internal sealed record NativeConditionalAssignment(string Parameter,NativeExpression Predicate,NativeExpression Value);
internal sealed record NativeEmptyResultCheck(string Notice,int Number,string Message,int State);

[JsonPolymorphic(TypeDiscriminatorPropertyName="Kind")]
[JsonDerivedType(typeof(NativeColumnExpression),"Column")]
[JsonDerivedType(typeof(NativeParameterExpression),"Parameter")]
[JsonDerivedType(typeof(NativeConstantExpression),"Constant")]
[JsonDerivedType(typeof(NativeBinaryExpression),"Binary")]
[JsonDerivedType(typeof(NativeUnaryExpression),"Unary")]
[JsonDerivedType(typeof(NativeGroupedAggregate),"GroupedAggregate")]
[JsonDerivedType(typeof(NativeWindowFunction),"WindowFunction")]
[JsonDerivedType(typeof(NativeSqlOperator),"SqlOperator")]
[JsonDerivedType(typeof(NativeSqlConversion),"SqlConversion")]
[JsonDerivedType(typeof(NativeScalarQuery),"ScalarQuery")]
[JsonDerivedType(typeof(NativeScalarCall),"ScalarCall")]
public abstract record NativeExpression;
public sealed record NativeColumnExpression(string Name):NativeExpression{
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]internal int OuterDepth{get;init;}
}
public sealed record NativeParameterExpression(string Name):NativeExpression;
public sealed record NativeConstantExpression(object?Value):NativeExpression;
public sealed record NativeBinaryExpression(string Operator,NativeExpression Left,NativeExpression Right):NativeExpression{
    public bool OrdinalText{get;init;}
    [JsonInclude]internal string? SqlCollation{get;init;}
    [JsonInclude]internal bool UsesSqlNullSemantics{get;init;}
    /// <summary>文字の並びの決まりで比べるときの、比べ方。</summary>
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]internal NativeTextComparison? Text{get;init;}
}
/// <summary>文字の比べ方。Collation は、列に決まっている照合順序と違うときだけ入れる。</summary>
internal sealed record NativeTextComparison(string? Collation,bool IgnoresTrailingSpaces);
public sealed record NativeUnaryExpression(string Operator,NativeExpression Operand):NativeExpression;
internal sealed record NativeGroupedAggregate(string Function,NativeExpression? Operand,bool IsDistinct):NativeExpression;
/// <summary>
/// OVER を使う関数。Partition が同じ行を Order の順に並べた組の中で計算する。
/// Frame は集計する範囲で、null なら組の全部の行か、範囲の無い関数。Offset は LAG と LEAD で、何行離れた行を読むか。
/// </summary>
internal sealed record NativeWindowFunction(string Function,ImmutableArray<NativeExpression> Operands,ImmutableArray<NativeExpression> Partition,
    ImmutableArray<NativeOrdering> Order,NativeWindowFrame? Frame,int Offset):NativeExpression;
/// <summary>OVER の範囲。Rows なら行の数、そうでなければ同じ順位の行のまとまりで数える。0 は今の行、null は組の端。</summary>
internal sealed record NativeWindowFrame(bool Rows,int? First,int? Last);
internal sealed record NativeSqlOperator(string Operator,ImmutableArray<NativeExpression> Operands):NativeExpression{
    /// <summary>PostgreSQL の関数か演算の、名前の頭。後ろは、取り込んだ C# が呼ぶ関数の名前。</summary>
    internal const string PostgreSql="PostgreSql.";
    /// <summary>桁の決まりの無い数(decimal(38,19))の、途中で小数の桁を減らさない掛け算。</summary>
    internal const string OpenMultiply="OpenMultiply";
}
internal sealed record NativeSqlConversion(string Type,NativeExpression Operand,int? Style=null):NativeExpression;
internal sealed record NativeScalarQuery(NativeQuery Query):NativeExpression;
internal sealed record NativeScalarCall(string Schema,string Name,ImmutableArray<NativeExpression> Arguments):NativeExpression;
public sealed record NativeProjection(string Name,NativeExpression Expression);
public sealed record NativeOrdering(NativeExpression Expression,bool Descending);
public sealed record NativeQuery(NativeTable? Table,ImmutableArray<NativeQueryStage>Stages){
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal int? Singleton{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativeExpression? SystemTimeAsOf{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal int? VisibleResultColumns{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    internal ImmutableArray<string> RecursiveSourceColumns{get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativeRecursiveCte? RecursiveCte{get;init;}
}
internal sealed record NativeRecursiveCte(NativeQuery Anchor,NativeQuery Step,ImmutableArray<string> Columns,int MaxRecursion);
[JsonPolymorphic(TypeDiscriminatorPropertyName="Kind")]
[JsonDerivedType(typeof(NativeFilter),"Filter")]
[JsonDerivedType(typeof(NativeSelect),"Select")]
[JsonDerivedType(typeof(NativeOrder),"Order")]
[JsonDerivedType(typeof(NativeTake),"Take")]
[JsonDerivedType(typeof(NativeLimit),"Limit")]
[JsonDerivedType(typeof(NativeDistinct),"Distinct")]
[JsonDerivedType(typeof(NativeAggregate),"Aggregate")]
[JsonDerivedType(typeof(NativeJoin),"Join")]
[JsonDerivedType(typeof(NativeXmlApply),"XmlApply")]
[JsonDerivedType(typeof(NativeSetOperation),"SetOperation")]
[JsonDerivedType(typeof(NativeGroup),"Group")]
public abstract record NativeQueryStage;
public sealed record NativeFilter(NativeExpression Predicate):NativeQueryStage;
public sealed record NativeSelect(ImmutableArray<NativeProjection>Columns):NativeQueryStage;
public sealed record NativeOrder(NativeOrdering Ordering,bool ThenBy):NativeQueryStage;
public sealed record NativeTake(int Count):NativeQueryStage;
/// <summary>並べ替えて先頭の行だけを残す。並べ替えの指定は無くてもよい。Percent なら Count は割合。</summary>
internal sealed record NativeLimit(NativeExpression Count,bool Percent,ImmutableArray<NativeOrdering> Order):NativeQueryStage;
public sealed record NativeDistinct:NativeQueryStage;
public sealed record NativeAggregate(string Operator,NativeExpression?Expression):NativeQueryStage;
internal sealed record NativeJoinKey(NativeExpression Left,NativeExpression Right);
internal sealed record NativeJoin(NativeQuery Right,ImmutableArray<NativeJoinKey> Keys,bool IsLeft):NativeQueryStage{
    /// <summary>キーの等号のほかの条件。列の名前は、結合した後の名前(Item1.… と Item2.…)で書く。</summary>
    internal NativeExpression? On{get;init;}
}
internal sealed record NativeXmlApply(string Column,string Query,bool IsOuter):NativeQueryStage;
internal sealed record NativeSetOperation(NativeQuery Right,string Operator):NativeQueryStage;
internal sealed record NativeGroup(ImmutableArray<NativeExpression> Keys,bool Rollup=false):NativeQueryStage;
public enum SqlVendor{SqlServer,MySql,PostgreSql,Oracle}
public sealed record GeneratedVendorQuery(string Name,string Sql,ImmutableArray<NativeParameter>Parameters);
public sealed record GeneratedVendorDatabase(SqlVendor Vendor,string SourceFingerprint,string SchemaSql,ImmutableArray<GeneratedVendorQuery>Queries,ImmutableArray<NativeDiagnostic>Diagnostics){
    public ImmutableArray<string>Statements{get;init;}=[];
}

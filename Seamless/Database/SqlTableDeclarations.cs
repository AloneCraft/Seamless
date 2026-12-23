using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Seamless.Database;

/// <summary>行型のプロパティに対する採番の定義。</summary>
public sealed record TableIdentity{
    public required string Column{get;init;}
    public decimal Seed{get;init;}=1;
    public decimal Increment{get;init;}=1;
    public bool NotForReplication{get;init;}
}

/// <summary>参照行の変更を子の行へどう反映するかを指定する。</summary>
public enum ForeignKeyAction{NoAction,Cascade,SetNull,SetDefault}

/// <summary>複合外部キーの子列と参照先の列。</summary>
public sealed record TableForeignKeyColumn(string Column,string ReferencedColumn);

/// <summary>連鎖操作や検証状態を明示した外部キーの宣言。</summary>
public abstract record TableForeignKey{
    public required string Name{get;init;}
    internal abstract Type ReferencedRow{get;}
    public required TableForeignKeyColumn[] Columns{get;init;}
    public ForeignKeyAction Delete{get;init;}
    public ForeignKeyAction Update{get;init;}
    public bool IsSystemNamed{get;init;}
    public bool IsDisabled{get;init;}
    public bool IsNotTrusted{get;init;}

    /// <summary>列の属性で書いた外部キーと、同じ参照か。同じなら1つの外部キーとして扱い、この規則の設定に従う。</summary>
    internal bool IsSameReference(DatabaseForeignKey key)=>key.Referenced==this.ReferencedRow&&
        this.Columns.Select(static pair=>(pair.Column,pair.ReferencedColumn)).ToHashSet()
            .SetEquals(key.Columns.Zip(key.ReferencedColumns,static (child,parent)=>(child.Name,parent.Name)));

    internal static string ActionName(ForeignKeyAction action)=>action switch{
        ForeignKeyAction.NoAction=>"NO_ACTION",ForeignKeyAction.Cascade=>"CASCADE",
        ForeignKeyAction.SetNull=>"SET_NULL",ForeignKeyAction.SetDefault=>"SET_DEFAULT",
        _=>throw new ArgumentOutOfRangeException(nameof(action))
    };
}

/// <summary>C# の行型で参照先を指定する外部キー。</summary>
public sealed record TableForeignKey<TReferencedRow>:TableForeignKey where TReferencedRow:struct{
    internal override Type ReferencedRow=>typeof(TReferencedRow);
}

/// <summary>主キーを支える索引の配置。</summary>
public enum TableKeyLayout:byte{Default=0,Clustered=1,NonClustered=2,Hash=7}

/// <summary>主キーを支える索引の圧縮方式。</summary>
public enum TableKeyCompression:byte{None=0,Row=1,Page=2}

/// <summary>主キーの列と並び順。</summary>
public sealed record TableKeyColumn(string Name,bool IsDescending=false);

/// <summary>行型のキーに付随する並び順や索引設定を明示する宣言。</summary>
public sealed record TablePrimaryKey{
    public required string Name{get;init;}
    public TableKeyColumn[]? Columns{get;init;}
    public TableKeyLayout Layout{get;init;}
    public TableKeyCompression Compression{get;init;}
    public bool IsSystemNamed{get;init;}
}

/// <summary>行型の列に対する一意制約。</summary>
public sealed record TableUniqueKey{
    public required string Name{get;init;}
    public required TableKeyColumn[] Columns{get;init;}
    public bool IsSystemNamed{get;init;}
}

/// <summary>表の追加索引の種類。行ストア索引のキー列は同名の Index 宣言から取得する。</summary>
public enum TableIndexKind{Nonclustered,Clustered,Xml,ClusteredColumnstore}

/// <summary>プライマリ XML 索引を参照する二次索引の種類。</summary>
public enum TableXmlIndexKind{Path,Value,Property}

/// <summary>Index 宣言に必要な追加列・設定、または XML・列ストア索引の定義。</summary>
public sealed record TableIndexRule(string Name,TableIndexKind Kind=TableIndexKind.Nonclustered){
    public string[] IncludedColumns{get;init;}=[];
    public byte FillFactor{get;init;}
    public bool PadIndex{get;init;}
    public bool IgnoreDuplicateKeys{get;init;}
    public bool AllowRowLocks{get;init;}=true;
    public bool AllowPageLocks{get;init;}=true;
    public string? XmlColumn{get;init;}
    public TableXmlIndexKind? SecondaryXmlKind{get;init;}
    public string? PrimaryXmlIndex{get;init;}
}

/// <summary>行の既定値プロパティを SQL の DEFAULT に結び付ける。</summary>
public sealed record TableDefaultRule(string Column,string? Name=null,bool IsSystemNamed=false);

/// <summary>行の検査メソッドを SQL の CHECK に結び付ける。</summary>
public sealed record TableCheckRule(string Name,string? Column=null,bool IsSystemNamed=false);

/// <summary>表の行変更ハンドラーを SQL のトリガーに結び付ける。</summary>
public sealed record TableAfterTriggerRule(string Name,bool IsDisabled=false);

/// <summary>SQL Server の表トリガーが受け取る行変更。</summary>
public enum TableTriggerEvent{Insert,Update,Delete}

/// <summary>C# のトリガーメソッドと、その呼び出し条件。</summary>
public sealed record TableTriggerRule(Action<SqlServer.SqlServerTriggerContext> Body,TableTriggerEvent[] Events){
    public string? Name{get;init;}
    public bool IsInsteadOf{get;init;}
    public bool IsDisabled{get;init;}
    public bool NotForReplication{get;init;}
}

/// <summary>行のシステム時刻を表す C# の2列と、履歴表の設定。</summary>
public sealed record TableTemporalPeriod(string StartColumn,string EndColumn){
    public bool StartHidden{get;init;}
    public bool EndHidden{get;init;}
    public string? HistorySchema{get;init;}
    public string? HistoryTable{get;init;}
    public int? RetentionPeriod{get;init;}
    public string? RetentionUnit{get;init;}
}

internal static class SqlTableDeclarations{
    internal const string Name="__SqlTableRules";
    internal const string IdentityName="IdentityColumns";
    internal const string ForeignKeyName="ForeignKeyRules";
    internal const string PrimaryKeyName="PrimaryKeyRule";
    internal const string UniqueKeysName="UniqueKeyRules";
    internal const string IndexesName="IndexRules";
    internal const string DefaultsName="DefaultRules";
    internal const string ChecksName="CheckRules";
    internal const string AfterTriggersName="AfterTriggerRules";
    internal const string TriggersName="TriggerRules";
    internal const string TemporalPeriodName="TemporalPeriod";
    private sealed record Rules(string? Content,bool Declared);
    private static readonly ConditionalWeakTable<Type,Rules> Cache=new();
    private const BindingFlags RuleFields=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;

    internal static string? Read(Type row)=>Cache.GetValue(row,ReadRules).Content;
    internal static bool IsDeclared(Type row)=>Cache.GetValue(row,ReadRules).Declared;
    internal static TableForeignKey[] ForeignKeys(Type row)=>
        row.GetField(ForeignKeyName,RuleFields) is{IsInitOnly:true} field&&field.GetValue(null) is TableForeignKey[] keys?keys:[];
    internal static TableTriggerRule[] AuthoredTriggers(Type row)=>
        row.GetField(TriggersName,RuleFields) is{IsInitOnly:true} field&&field.GetValue(null) is TableTriggerRule[] triggers?triggers:[];
    internal static TableIndexRule[] Indexes(Type row)=>
        row.GetField(IndexesName,RuleFields) is{IsInitOnly:true} field&&field.GetValue(null) is TableIndexRule[] indexes?indexes:[];

    private static Rules ReadRules(Type row){
        const BindingFlags flags=RuleFields;
        var field=row.GetField(Name,flags);
        var definitions=field is{IsInitOnly:true}&&field.GetValue(null) is object[] objects?objects:[];
        if(row.GetField(IdentityName,flags) is{IsInitOnly:true} identityField&&identityField.GetValue(null) is TableIdentity[] identities){
            var identityRules=identities.Select(identity=>{
                var column=row.GetProperty(identity.Column)??throw new InvalidDataException($"採番対象の C# プロパティがありません。{row.FullName}.{identity.Column}");
                if(identity.Increment==0){throw new InvalidDataException($"採番の増分には 0 を指定できません。{row.FullName}.{identity.Column}");}
                return new{Kind="Identity",Name=DatabaseNames.Of(column),IdentitySeed=identity.Seed,IdentityIncrement=identity.Increment,
                    IsIdentityNotForReplication=identity.NotForReplication};
            });
            definitions=[..definitions,..identityRules];
        }
        if(row.GetField(PrimaryKeyName,flags) is{IsInitOnly:true} primaryKeyField&&primaryKeyField.GetValue(null) is TablePrimaryKey primary){
            var columns=primary.Columns is{} declared?KeyColumns(declared):DatabaseNames.KeyColumns(row)
                .Select(static column=>new Rdbms.KeyColumnCatalog(DatabaseNames.Of(column),false)).ToArray();
            if(columns.Length==0){throw new InvalidDataException($"{row.FullName} の主キーに列がありません。");}
            var key=new Rdbms.PrimaryKeyCatalog(primary.Name,columns,
                primary.Layout==TableKeyLayout.Default?null:(byte)primary.Layout){
                IsSystemNamed=primary.IsSystemNamed,
                Compression=primary.Compression==TableKeyCompression.None?null:(Rdbms.SqlRowstoreCompression)primary.Compression
            };
            definitions=[..definitions,new{Kind="PrimaryKey",Definition=key}];
        }
        if(row.GetField(UniqueKeysName,flags) is{IsInitOnly:true} uniqueKeysField&&uniqueKeysField.GetValue(null) is TableUniqueKey[] uniqueKeys){
            var keys=uniqueKeys.Select(key=>new{Kind="UniqueKey",
                Definition=new Rdbms.UniqueKeyCatalog(key.Name,KeyColumns(key.Columns)){IsSystemNamed=key.IsSystemNamed}});
            definitions=[..definitions,..keys];
        }
        if(row.GetField(DefaultsName,flags) is{IsInitOnly:true} defaultsField&&defaultsField.GetValue(null) is TableDefaultRule[] defaults){
            definitions=[..definitions,..defaults.Select(rule=>new{Kind="Default",Name=ColumnName(rule.Column),
                DefaultConstraintName=rule.Name,IsDefaultSystemNamed=rule.IsSystemNamed,UsesPublishedDefaultRule=true})];
        }
        if(row.GetField(ChecksName,flags) is{IsInitOnly:true} checksField&&checksField.GetValue(null) is TableCheckRule[] checks){
            definitions=[..definitions,..checks.Select(rule=>new{Kind="AuthoredCheck",rule.Name,rule.IsSystemNamed,
                ParentColumn=rule.Column is null?null:ColumnName(rule.Column),UsesPublishedCheckRule=true})];
        }
        if(row.GetField(AfterTriggersName,flags) is{IsInitOnly:true} triggersField&&triggersField.GetValue(null) is TableAfterTriggerRule[] triggers){
            definitions=[..definitions,..triggers.Select(rule=>new{Kind="Trigger",Definition=new{rule.Name,rule.IsDisabled,UsesPublishedTriggerRule=true}})];
        }
        if(row.GetField(TemporalPeriodName,flags) is{IsInitOnly:true} temporalField&&temporalField.GetValue(null) is TableTemporalPeriod temporal){
            var period=new Rdbms.SqlTemporalPeriod(ColumnName(temporal.StartColumn),ColumnName(temporal.EndColumn),temporal.StartHidden,
                temporal.EndHidden,temporal.HistorySchema,temporal.HistoryTable,temporal.RetentionPeriod,temporal.RetentionUnit);
            definitions=[..definitions,new{Kind="TemporalPeriod",Definition=period}];
        }
        return new(definitions.Length==0?null:JsonSerializer.Serialize(definitions),field is not null||definitions.Length!=0||
            ForeignKeys(row).Length!=0||AuthoredTriggers(row).Length!=0||Indexes(row).Length!=0);

        Rdbms.KeyColumnCatalog[] KeyColumns(TableKeyColumn[] columns)=>columns
            .Select(column=>new Rdbms.KeyColumnCatalog(ColumnName(column.Name),column.IsDescending)).ToArray();
        string ColumnName(string name)=>DatabaseNames.Of(row.GetProperty(name,BindingFlags.Public|BindingFlags.Instance)
            ??throw new InvalidDataException($"表の規則が参照する C# プロパティがありません。{row.FullName}.{name}"));
    }
}

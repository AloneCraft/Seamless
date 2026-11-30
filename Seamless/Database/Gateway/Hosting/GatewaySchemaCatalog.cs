using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Hosting;

public sealed record GatewayColumnIdentity(long Id,int SqlColumnId,string Name);
public sealed record GatewayTableIdentity(int Id,string Schema,string Name,IReadOnlyList<GatewayColumnIdentity> Columns,int NextSqlColumnId){
    public bool CreatedBySchemaPublisher{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal Dictionary<string,int>? AuthorColumnIds{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal DatabaseTableStorageOptions? StorageSizing{get;init;}
}

internal sealed record GatewayViewSelect(string Schema,string Name,string Sql);
internal sealed record GatewayViewIdentity(string Schema,string Name,int Id);
internal sealed record RetiredAuthoredView(string Schema,string Name,string Sha256);
internal sealed record RetiredAuthoredTable(string Schema,string Name,string ClrPath,string Sha256);

/// <summary>SQL 名とは独立した永続 ID。CLR 型や delegate を保存しない。</summary>
public sealed record GatewaySchemaCatalog(DatabaseCatalog Definition,IReadOnlyList<GatewayTableIdentity> Tables,int NextTableId,long NextColumnId){
    [global::System.Text.Json.Serialization.JsonInclude]
    internal string? AuthorSource{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal GatewayViewSelect[]? ViewSelects{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal GatewayViewIdentity[]? ViewIdentities{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal NativeViewDependencies[]? ViewDependencies{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal RetiredAuthoredView[]? RetiredAuthoredViews{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    internal RetiredAuthoredTable[]? RetiredAuthoredTables{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool HasSqlHistoryReaders{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool HasDatabaseOwner{get;init;}
    [global::System.Text.Json.Serialization.JsonInclude]
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool HasDatabaseUsers{get;init;}
    public static GatewaySchemaCatalog Create(DatabaseCatalog definition){
        ArgumentNullException.ThrowIfNull(definition);var tables=new List<GatewayTableIdentity>();var nextTable=1000;long nextColumn=1;
        foreach(var schema in definition.Schemas){foreach(var table in schema.Tables){var columns=table.Columns.Select(column=>new GatewayColumnIdentity(nextColumn++,checked(column.Ordinal+1),column.Name)).ToArray();tables.Add(new(nextTable++,schema.Name,table.Name,Array.AsReadOnly(columns),columns.Length==0?1:checked(columns.Max(static column=>column.SqlColumnId)+1)));}}
        var result=new GatewaySchemaCatalog(definition,tables.AsReadOnly(),nextTable,nextColumn){HasSqlHistoryReaders=true};result.Validate();return result;
    }
    public void Validate(){
        if(this.HasDatabaseUsers&&!this.HasDatabaseOwner){throw new InvalidDataException("Database user storage requires a database owner.");}
        ArgumentException.ThrowIfNullOrWhiteSpace(this.Definition.Name);if(this.NextTableId<1000||this.NextColumnId<=0||this.Tables.Count>1024||this.Tables.Count!=this.Definition.Schemas.Sum(static schema=>schema.Tables.Count)){throw new InvalidDataException("The persistent table identity map is inconsistent.");}
        var tableIds=new HashSet<int>();var columnIds=new HashSet<long>();var names=new HashSet<(string,string)>();
        foreach(var table in this.Tables){
            var definition=this.Definition.Schemas.SingleOrDefault(schema=>schema.Name==table.Schema)?.Tables.SingleOrDefault(item=>item.Name==table.Name);
            if(table.Id<=0||table.Id>=this.NextTableId||!tableIds.Add(table.Id)||!names.Add((table.Schema.ToUpperInvariant(),table.Name.ToUpperInvariant()))||definition is null||definition.Columns.Count!=table.Columns.Count||table.Columns.Count>1024){throw new InvalidDataException("Invalid persistent table identity.");}
            if(table.StorageSizing is{ } storage&&(storage.IndexSize<=0||storage.PageSize<=0||storage.SegmentSize<=0||storage.MemorySize<=0)){
                throw new InvalidDataException("Invalid persistent table storage sizing.");
            }
            var ordinals=new HashSet<int>();foreach(var column in table.Columns){if(column.Id<=0||column.Id>=this.NextColumnId||!columnIds.Add(column.Id)||column.SqlColumnId<=0||column.SqlColumnId>=table.NextSqlColumnId||!ordinals.Add(column.SqlColumnId)||!definition.Columns.Any(item=>item.Name==column.Name)){throw new InvalidDataException("Invalid persistent column identity.");}}
            if(table.AuthorColumnIds is{} formulas){
                foreach(var (name,ordinal) in formulas){
                    if(string.IsNullOrWhiteSpace(name)||ordinal<=0||ordinal>=table.NextSqlColumnId||!ordinals.Add(ordinal)){
                        throw new InvalidDataException("Invalid C# computed column identity.");
                    }
                }
            }
        }
        var viewNames=new HashSet<(string,string)>();
        foreach(var view in this.ViewIdentities??[]){
            if(view.Id<1000||view.Id>=this.NextTableId||!tableIds.Add(view.Id)
                ||!viewNames.Add((view.Schema.ToUpperInvariant(),view.Name.ToUpperInvariant()))){
                throw new InvalidDataException("Invalid persistent view identity.");
            }
        }
        // System.Type の JSON 化や assembly-qualified name に永続互換性を依存させない。
        foreach(var column in this.Definition.Schemas.SelectMany(static schema=>schema.Tables.SelectMany(static table=>table.Columns).Concat(schema.Views.SelectMany(static view=>view.Columns)))){if(column.Type.RuntimeType is not null){throw new InvalidDataException("A persistent SQL catalog cannot contain a CLR RuntimeType.");}}
        foreach(var routine in this.Definition.Schemas.SelectMany(static schema=>schema.Routines)){if(routine.ReturnType?.RuntimeType is not null||routine.Parameters.Any(static parameter=>parameter.Type.RuntimeType is not null)||routine.ResultColumns.Any(static column=>column.Type.RuntimeType is not null)){throw new InvalidDataException("A persistent SQL routine cannot contain a CLR RuntimeType.");}}
    }

    internal GatewaySchemaCatalog BindViewIdentities(IEnumerable<(string Schema,string Name)> views){
        var existing=(this.ViewIdentities??[]).ToDictionary(view=>(view.Schema.ToUpperInvariant(),view.Name.ToUpperInvariant()));
        var identified=new List<GatewayViewIdentity>();
        var names=new HashSet<(string,string)>();
        var next=this.NextTableId;
        foreach(var (schema,name) in views){
            var key=(schema.ToUpperInvariant(),name.ToUpperInvariant());
            if(!names.Add(key)){continue;}
            var id=existing.TryGetValue(key,out var previous)?previous.Id:checked(next++);
            identified.Add(new(schema,name,id));
        }
        return this with{NextTableId=next,ViewIdentities=identified.Count==0?null:identified.ToArray()};
    }
}

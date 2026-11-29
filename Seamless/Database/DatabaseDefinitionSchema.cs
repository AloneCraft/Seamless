using System.Reflection;
using Seamless.Database.Query;
using Seamless.Database.System;

namespace Seamless.Database;

/// <summary>ネイティブC#から現在のDB定義を読み取る。</summary>
public sealed class DatabaseDefinitionSchema{
    private readonly DatabaseContainer database;

    internal DatabaseDefinitionSchema(DatabaseContainer database)=>this.database=database;

    /// <summary>現在の表・ビューのCLR行型に含まれる列。序数は1から始まる。</summary>
    public IReadOnlyList<DatabaseColumnDefinition> Columns{
        get{
            using var session=this.database.BeginReadSession();
            var columns=new List<DatabaseColumnDefinition>();
            foreach(var declaration in DatabaseTableDeclaration.ReadStoredCollections(this.database.GetType())){
                var rowType=declaration.Property.PropertyType.GetGenericArguments()[^1];
                var imported=declaration.Property.GetCustomAttribute<ImportedDatabaseObjectAttribute>()
                    ??rowType.GetCustomAttribute<ImportedDatabaseObjectAttribute>();
                var (schema,name)=SplitName(declaration.Path);
                AddColumns(columns,imported?.Schema??schema,imported?.Name??name,rowType);
            }
            if(this.database is RuntimeSqlDatabaseContainer runtime){
                var nullability=new NullabilityInfoContext();
                foreach(var table in runtime.RuntimeSql.Tables){
                    for(var index=0;index<table.Columns.Count;index++){
                        var column=table.Columns[index];
                        var member=table.RowType.GetProperty(column.Name)??throw new InvalidDataException("Runtime row property is missing: "+column.Name);
                        columns.Add(new(table.Schema,table.Name,column.Name,member.Name,index+1,member.PropertyType,RuntimeSqlRowShape.ReadNullability(member,column.IsNullable,nullability)));
                    }
                }
            }
            foreach(var view in this.ReadViews()){AddColumns(columns,view.Schema,view.Name,view.RowType);}
            return columns.AsReadOnly();
        }
    }

    /// <summary>現在のビューの名前と実行時の行型。</summary>
    public IReadOnlyList<DatabaseViewTypeDefinition> Views{
        get{
            using var session=this.database.BeginReadSession();
            return Array.AsReadOnly(this.ReadViews().ToArray());
        }
    }

    private IEnumerable<DatabaseViewTypeDefinition> ReadViews(){
        var seen=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach(var query in this.database.Queries){
            if(query.Kind!=DatabaseObjectKind.View||!seen.Add(query.Name)){continue;}
            var (schema,name)=SplitName(query.Name);
            yield return new(schema,name,query.ResultType){OriginalCSharp=query.OriginalCSharp,OptimizedCSharp=query.OptimizedCSharp};
        }
        foreach(var entry in this.database.DatabaseObjects){
            if(entry.Kind!=DatabaseObjectKind.View||!seen.Add(entry.Key.Name)){continue;}
            var (schema,name)=SplitName(entry.Key.Name);
            yield return new(schema,name,entry.RecordType);
        }
    }

    private static void AddColumns(List<DatabaseColumnDefinition> columns,string schema,string name,Type rowType)
        =>columns.AddRange(ReadRowColumns(schema,name,rowType).Select(item=>item.Column));

    internal static IEnumerable<(DatabaseColumnDefinition Column,MemberInfo Member)> ReadRowColumns(string schema,string name,Type rowType){
        var nullability=new NullabilityInfoContext();
        var ordinal=0;
        var members=rowType.GetMembers(BindingFlags.Public|BindingFlags.Instance)
            .Where(member=>member is FieldInfo||member is PropertyInfo property&&property.GetMethod is not null&&property.GetIndexParameters().Length==0)
            .OrderBy(member=>member.MetadataToken);
        foreach(var member in members){
            if(member is PropertyInfo&&member.Name=="Key"&&GeneratedRecordShape.IsDeclaredRecord(rowType)){continue;}
            var imported=member.GetCustomAttribute<ImportedDatabaseColumnAttribute>();
            if(imported?.IsSynthetic==true){continue;}
            Type clrType;
            NullabilityState state;
            if(member is PropertyInfo property){
                clrType=property.PropertyType;
                state=nullability.Create(property).ReadState;
            }else{
                var field=(FieldInfo)member;
                clrType=field.FieldType;
                state=nullability.Create(field).ReadState;
            }
            var nullable=AllowsNull(clrType,state);
            yield return (new(schema,name,imported?.Name??member.Name,member.Name,++ordinal,clrType,nullable),member);
        }
    }

    internal static bool AllowsNull(Type clrType,NullabilityState state)=>
        Nullable.GetUnderlyingType(clrType) is not null||!clrType.IsValueType&&state!=NullabilityState.NotNull;

    internal static (string Schema,string Name) SplitName(string path){
        var separator=path.LastIndexOf('.');
        if(separator<0){return ("",path);}
        return (path[..separator],path[(separator+1)..]);
    }
}

public sealed record DatabaseColumnDefinition(string Schema,string TableName,string ColumnName,string MemberName,int OrdinalPosition,Type ClrType,bool IsNullable);
public sealed record DatabaseViewTypeDefinition(string Schema,string Name,Type RowType){
    public string? OriginalCSharp{get;init;}
    public string? OptimizedCSharp{get;init;}
}

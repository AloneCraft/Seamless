using System.Reflection;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.System;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    internal IReadOnlyList<DatabaseViewDefinition> IncludeNativeViews(string databaseName,IReadOnlyList<DatabaseViewDefinition> registered,
        GatewayViewSelect[]? selects=null,IReadOnlyList<global::Seamless.Database.Rdbms.NativeViewDependencies>? dependencies=null){
        List<DatabaseViewDefinition>? views=null;
        foreach(var query in this.database.Queries){
            if(query.Kind!=DatabaseObjectKind.View||!query.SupportsSqlRead){continue;}
            var (schema,name)=DatabaseDefinitionSchema.SplitName(query.Name);
            if(SystemCatalogEmulator.IsMetadataSchema(schema)||(views??registered).Any(item=>
                item.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&item.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){
                continue;
            }
            var identity=new SqlObjectName(databaseName,schema,name);
            var members=DatabaseDefinitionSchema.ReadRowColumns(schema,name,query.ResultType).Select(entry=>{
                var column=entry.Column;
                var actual=Nullable.GetUnderlyingType(column.ClrType)??column.ClrType;
                var type=actual.FullName=="Seamless.Database.SqlServer.Types.Bit"?typeof(bool):actual;
                var nativeName=Client.NativeColumnSqlTypes.Find(type);
                if(nativeName=="bit"){type=typeof(bool);}
                if(actual==typeof(SqlXmlValue)){type=typeof(string);}
                if(SqlServer.Functions.SqlServerUdtBinary.IsUdt(actual)){type=typeof(byte[]);}
                var imported=SqlColumnDeclarations.Read(entry.Member);
                int? length=null;
                if(imported is{MaximumLength:>0}){length=imported.MaximumLength;}
                var collation=entry.Member.GetCustomAttribute<CollationAttribute>()?.Name??imported?.Collation;
                var sqlType=new SqlType(imported?.SqlTypeName??nativeName??"",type,length,Collation:collation);
                var sqlColumn=new SqlColumn(column.ColumnName,sqlType,column.IsNullable,identity,column.OrdinalPosition-1){IsSqlUnsupported=nativeName is null};
                var getter=entry.Member is PropertyInfo property?new Func<object,object?>(property.GetValue):((FieldInfo)entry.Member).GetValue;
                return (Column:sqlColumn,Getter:getter);
            }).ToArray();
            views??=[..registered];
            var sql=selects?.FirstOrDefault(item=>item.Schema==schema&&item.Name==name)?.Sql;
            var references=dependencies?.FirstOrDefault(item=>item.Schema==schema&&item.Name==name);
            views.Add(new(schema,name,sql,members.Select(member=>member.Column).ToArray()){
                NativeQuery=query,
                NativeReferences=references?.References,NativeColumnReferences=references?.Columns,
                NativeRows=scope=>this.ExecuteNativeView(query,members,scope)
            });
        }
        return views??registered;
    }

    private IEnumerable<object?[]> ExecuteNativeView(DatabaseQuery query,
        (SqlColumn Column,Func<object,object?> Getter)[] members,ExecutionScope scope){
        var session=DatabaseRegistry.CurrentSqlSession??throw new SqlQueryException("The view requires an active SQL session.",40515);
        if(this.GatewayTransactions is{} manager&&session.SnapshotTransaction?.Scope is not null){
            return manager.ExecuteNativeOperation(session,()=>SqlQueryResult.StoreRows(scope,Read()));
        }
        return Read();

        IEnumerable<object?[]> Read(){
            using var read=this.AcquireReadSession(session);
            using var readOnly=this.GatewayProfile is not null?this.database.BeginGatewayReadOnlyExecution():null;
            var rows=query.ReadInSql(this.database,session.SnapshotTransaction?.Scope);
            foreach(var row in rows){
                scope.ThrowIfUnavailable();
                var values=new object?[members.Length];
                for(var index=0;index<members.Length;index++){
                    var (column,get)=members[index];
                    if(column.IsSqlUnsupported){continue;}
                    var value=NormalizeValue(get(row!));
                    if(value is null&&!column.IsNullable){throw new SqlQueryException("View returned NULL for a non-null column: "+column.Name,515);}
                    values[index]=value;
                }
                yield return values;
            }
        }
    }
}

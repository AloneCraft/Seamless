extern alias DatabaseModel;
using System.Collections;
using System.Reflection;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.System;
using DatabaseRowCollections=DatabaseModel::Shared.Database.Generation.DatabaseRowCollections;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    internal IReadOnlyList<DatabaseRoutineDefinition> IncludeRelationalRoutines(IReadOnlyList<DatabaseRoutineDefinition> registered){
        var queries=this.database.Queries.Where(query=>query.Kind is DatabaseObjectKind.ScalarFunction or DatabaseObjectKind.TableFunction).ToArray();
        if(queries.Length==0){return registered;}
        var databaseType=this.database.GetType();
        var methods=databaseType.Assembly.GetTypes().Where(type=>type.IsAbstract&&type.IsSealed&&!type.IsNested)
            .SelectMany(type=>type.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly))
            .Where(method=>!method.ContainsGenericParameters&&method.IsDefined(typeof(RelationalDefinitionAttribute),false))
            .ToLookup(method=>method.Name,StringComparer.Ordinal);
        List<DatabaseRoutineDefinition>? routines=null;
        foreach(var query in queries){
            var (schema,name)=DatabaseDefinitionSchema.SplitName(query.Name);
            if(SystemCatalogEmulator.IsMetadataSchema(schema)||(routines??registered).Any(routine=>
                routine.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase)&&routine.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){continue;}
            Type? owner=databaseType;
            if(query.Name.Contains('.')){
                owner=databaseType.GetNestedType("Readers",BindingFlags.Public);
                foreach(var part in schema.Split('.')){owner=owner?.GetNestedType(part,BindingFlags.Public);}
            }
            var receiver=owner?.GetNestedType("IReader",BindingFlags.Public);
            if(receiver is not{IsInterface:true}){continue;}
            var method=FindRelationalMethod(methods[name],query,receiver);
            if(method is null){continue;}
            var routine=BindRelationalRoutine(schema,name,query,method);
            if(routine is null){continue;}
            routines??=[..registered];
            routines.Add(routine);
        }
        return routines??registered;
    }

    private static MethodInfo? FindRelationalMethod(IEnumerable<MethodInfo> methods,DatabaseQuery query,Type receiver){
        var arguments=query.Parameters.Select(parameter=>parameter.Type).ToArray();
        return methods.SingleOrDefault(method=>{
            var parameters=method.GetParameters();
            var result=method.ReturnType;
            if(query.Kind==DatabaseObjectKind.TableFunction){result=DatabaseRowCollections.Read(result)?.Row;}
            return result==query.ResultType&&parameters.Length>0&&parameters[0].ParameterType.IsAssignableFrom(receiver)&&
                parameters.Skip(1).Select(parameter=>parameter.ParameterType).SequenceEqual(arguments);
        });
    }

    private static DatabaseRoutineDefinition? BindRelationalRoutine(string schema,string name,DatabaseQuery query,MethodInfo method){
        var parameters=new List<ParameterCatalog>();
        foreach(var parameter in query.Parameters){
            var type=RelationalSqlType(parameter.Type);
            if(type is null){return null;}
            parameters.Add(new(parameters.Count+1,"@"+parameter.Name,type,false));
        }
        var sqlParameters=parameters.Select(parameter=>new SqlParameter(parameter.Name,ComparisonHost.ToSqlType(parameter.Type),false)).ToArray();
        if(query.Kind==DatabaseObjectKind.ScalarFunction){
            var result=RelationalSqlType(query.ResultType);
            if(result is null){return null;}
            var catalog=new RoutineCatalog(schema,name,RoutineKind.ScalarFunction,result,parameters,[],null,false,0,1);
            var (receiver,invoke)=ComparisonHost.CompileReaderInvocation(method);
            return new(schema,name,null,catalog){ScalarReader=new(receiver,sqlParameters,ComparisonHost.ToSqlType(result),false,invoke)};
        }
        var columns=new List<ColumnCatalog>();
        var members=DatabaseDefinitionSchema.ReadRowColumns(schema,name,query.ResultType).ToArray();
        foreach(var member in members){
            var type=RelationalSqlType(member.Column.ClrType);
            if(type is null||member.Column.IsNullable){return null;}
            columns.Add(new(columns.Count+1,member.Column.ColumnName,type,false));
        }
        if(columns.Count==0){return null;}
        var sqlColumns=columns.Select((column,index)=>new SqlColumn(column.Name,ComparisonHost.ToSqlType(column.Type),false,Ordinal:index)).ToArray();
        var getters=members.Select(member=>member.Member is PropertyInfo property?new Func<object,object?>(property.GetValue):((FieldInfo)member.Member).GetValue).ToArray();
        var tableCatalog=new RoutineCatalog(schema,name,RoutineKind.TableFunction,null,parameters,columns,null,false,1,0);
        var (tableReceiver,tableInvoke)=ComparisonHost.CompileReaderInvocation(method);
        return new(schema,name,null,tableCatalog){TableReader=new(tableReceiver,sqlParameters,sqlColumns,(target,args)=>Rows(target,args))};

        IEnumerable<object?[]> Rows(object? target,IReadOnlyList<object?> args){
            foreach(var row in SqlServer.Functions.SqlProjection.ReadSqlRows((IEnumerable)tableInvoke(target,args)!)){
                yield return getters.Select(get=>get(row!)??throw new SqlQueryException("The relation function returned NULL.",515)).ToArray();
            }
        }
    }

    private static DatabaseType? RelationalSqlType(Type type){
        var sqlName=Client.NativeColumnSqlTypes.Find(type);
        if(sqlName is null||type==typeof(TimeSpan)||type==typeof(byte[])){return null;}
        return AuthorProcedure.SqlTypeOf(type,nullable:false) with{SqlTypeName=sqlName};
    }
}

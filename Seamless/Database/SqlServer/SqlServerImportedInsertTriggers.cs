using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

internal static class SqlServerImportedInsertTriggers{
    internal sealed record Projection(string Schema,string Table,string[] TargetColumns,string[] SourceColumns,SqlServerConstraintExpression? Filter);

    internal static bool CanApply(DatabaseCatalog catalog,string schema,TableCatalog source,TriggerCatalog trigger)=>
        BindProjection(catalog,schema,source,trigger) is not null;

    internal static Projection? BindProjection(DatabaseCatalog catalog,string schema,TableCatalog source,TriggerCatalog trigger){
        if(trigger.IsDisabled||trigger.IsInsteadOf||trigger.CompiledBody is not null||trigger.Program is not{
            Events:[TriggerActionType.Insert],NotForReplication:false,
            Body:[{Kind:SqlServerTriggerProgram.StatementKind.InsertFromInserted,From:null,Predicate:var predicate,
                Relations:[{Schema:{} owner,Name:var table,Alias:null}],Columns:{Length:>0} columns,Arguments:{} args}]}
            ||args.Length!=columns.Length||(owner==schema&&table==source.Name)){return null;}
        var target=catalog.Schemas.SingleOrDefault(item=>item.Name==owner)?.Tables.SingleOrDefault(item=>item.Name==table);
        if(target?.PrimaryKey is null||target.Triggers.Any(static item=>!item.IsDisabled)||target.Columns.Count!=columns.Length
            ||columns.Distinct(StringComparer.Ordinal).Count()!=columns.Length){return null;}
        var inputs=new string[args.Length];
        for(var index=0;index<columns.Length;index++){
            if(args[index] is not {Kind:SqlServerTriggerProgram.ExpressionKind.Column,Qualifier:"inserted",Schema:null,Name:{} name}
                ||source.Columns.SingleOrDefault(column=>column.Name==name) is not{} from
                ||target.Columns.SingleOrDefault(column=>column.Name==columns[index]) is not{IsIdentity:false,IsSynthetic:false,ComputedDefinition:null} to
                ||from.Type!=to.Type){return null;}
            inputs[index]=name;
        }
        var filter=predicate is null?null:ReadFilter(predicate);
        if(predicate is not null&&(filter is null||!SqlServerImportedTableChecks.CanApply(filter,source.Columns))){return null;}
        return new(owner,table,columns,inputs,filter);
    }

    internal static SqlServerTriggerProgram.Expression? WriteFilter(SqlServerConstraintExpression filter){
        static SqlServerTriggerProgram.Expression? Operand(SqlServerConstraintExpression operand)=>
            operand.Operation==SqlConstraintOperation.Column&&operand.Column is{} column
                ?new(SqlServerTriggerProgram.ExpressionKind.Column,Name:column,Qualifier:"inserted")
                :SqlServerImportedDefaults.TryInteger(operand,out var number)&&number is >=0 and <=int.MaxValue
                    ?new(SqlServerTriggerProgram.ExpressionKind.Integer,Integer:(int)number):null;

        if(filter.Left is not{} left){return null;}
        if(filter.Operation is SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull){
            return Operand(left) is{Kind:SqlServerTriggerProgram.ExpressionKind.Column} column
                ?new(filter.Operation==SqlConstraintOperation.IsNull?SqlServerTriggerProgram.ExpressionKind.IsNull:SqlServerTriggerProgram.ExpressionKind.IsNotNull,
                    Operands:[column]):null;
        }
        if(filter.Right is not{} right){return null;}
        if(filter.Operation is SqlConstraintOperation.And or SqlConstraintOperation.Or){
            return WriteFilter(left) is{} first&&WriteFilter(right) is{} second
                ?new(filter.Operation==SqlConstraintOperation.And?SqlServerTriggerProgram.ExpressionKind.And:SqlServerTriggerProgram.ExpressionKind.Or,
                    Operands:[first,second]):null;
        }
        var comparison=filter.Operation switch{
            SqlConstraintOperation.Equal=>BooleanComparisonType.Equals,
            SqlConstraintOperation.NotEqual=>BooleanComparisonType.NotEqualToBrackets,
            SqlConstraintOperation.Greater=>BooleanComparisonType.GreaterThan,
            SqlConstraintOperation.GreaterOrEqual=>BooleanComparisonType.GreaterThanOrEqualTo,
            SqlConstraintOperation.Less=>BooleanComparisonType.LessThan,
            SqlConstraintOperation.LessOrEqual=>BooleanComparisonType.LessThanOrEqualTo,
            _=>(BooleanComparisonType?)null,
        };
        return comparison is{} kind&&Operand(left) is{} a&&Operand(right) is{} b
            ?new(SqlServerTriggerProgram.ExpressionKind.Compare,Comparison:kind,Operands:[a,b]):null;
    }

    private static SqlServerConstraintExpression? ReadFilter(SqlServerTriggerProgram.Expression predicate){
        static SqlServerConstraintExpression? Operand(SqlServerTriggerProgram.Expression item)=>item switch{
            {Kind:SqlServerTriggerProgram.ExpressionKind.Column,Name:{} name,Qualifier:null or "inserted",Schema:null}
                =>new(SqlConstraintOperation.Column,Column:name),
            {Kind:SqlServerTriggerProgram.ExpressionKind.Integer,Integer:>=0}=>new(SqlConstraintOperation.Int32,Integer:item.Integer),
            _=>null,
        };
        if(predicate is {Kind:SqlServerTriggerProgram.ExpressionKind.IsNull or SqlServerTriggerProgram.ExpressionKind.IsNotNull,Operands:[var operand]}){
            return Operand(operand) is{Operation:SqlConstraintOperation.Column} column
                ?new(predicate.Kind==SqlServerTriggerProgram.ExpressionKind.IsNull?SqlConstraintOperation.IsNull:SqlConstraintOperation.IsNotNull,column):null;
        }
        if(predicate.Operands is not [var left,var right]){return null;}
        if(predicate.Kind is SqlServerTriggerProgram.ExpressionKind.And or SqlServerTriggerProgram.ExpressionKind.Or){
            return ReadFilter(left) is{} first&&ReadFilter(right) is{} second
                ?new(predicate.Kind==SqlServerTriggerProgram.ExpressionKind.And?SqlConstraintOperation.And:SqlConstraintOperation.Or,first,second):null;
        }
        var comparison=predicate.Comparison switch{
            BooleanComparisonType.Equals=>SqlConstraintOperation.Equal,
            BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>SqlConstraintOperation.NotEqual,
            BooleanComparisonType.GreaterThan=>SqlConstraintOperation.Greater,
            BooleanComparisonType.GreaterThanOrEqualTo=>SqlConstraintOperation.GreaterOrEqual,
            BooleanComparisonType.LessThan=>SqlConstraintOperation.Less,
            BooleanComparisonType.LessThanOrEqualTo=>SqlConstraintOperation.LessOrEqual,
            _=>(SqlConstraintOperation?)null,
        };
        return predicate.Kind==SqlServerTriggerProgram.ExpressionKind.Compare&&comparison is{} kind&&Operand(left) is{} a&&Operand(right) is{} b
            ?new(kind,a,b):null;
    }

    internal static class For<TRow>{
        private static readonly ImportedDatabaseObjectAttribute? Source=typeof(TRow).GetCustomAttribute<ImportedDatabaseObjectAttribute>();
        internal static readonly bool HasTrigger=ContainsTrigger();
        private static readonly ConditionalWeakTable<Type,Action<DatabaseContainer,RowChanges<TRow>>[]> Triggers=new();

        internal static Action<RowChanges<TRow>>? Connect(DatabaseContainer database,Action<RowChanges<TRow>>? authored){
            if(!HasTrigger){return authored;}
            var triggers=Triggers.GetValue(database.GetType(),Bind);
            if(triggers.Length==0){return authored;}
            return changes=>{
                foreach(var trigger in triggers){trigger(database,changes);}
                authored?.Invoke(changes);
            };
        }

        private static bool ContainsTrigger(){
            if(Source?.SourceFeatures is not{} features){return false;}
            using var document=JsonDocument.Parse(features);
            return document.RootElement.EnumerateArray().Any(static item=>item.GetProperty("Kind").GetString()=="Trigger");
        }

        private static Action<DatabaseContainer,RowChanges<TRow>>[] Bind(Type database){
            if(DatabaseNames.SqlTableOf(database,typeof(TRow)) is not{} self){return [];}
            var catalog=SeamlessCatalogReader.Read(database).Catalog;
            var source=catalog.Schemas.SingleOrDefault(schema=>schema.Name==self.Schema)?.Tables.SingleOrDefault(table=>table.Name==self.Name);
            if(source is null){return [];}
            var declarations=DatabaseTableDeclaration.Read(database);
            var result=new List<Action<DatabaseContainer,RowChanges<TRow>>>();
            foreach(var trigger in source.Triggers){
                if(trigger.UsesPublishedTriggerRule||BindProjection(catalog,self.Schema,source,trigger) is not{} projection){continue;}
                var target=declarations.Single(declaration=>RowType(declaration).GetCustomAttribute<ImportedDatabaseObjectAttribute>() is not null
                    &&DatabaseNames.SqlTableOf(database,RowType(declaration))==(projection.Schema,projection.Table));
                var types=target.Property.PropertyType.GetGenericArguments();
                var builder=typeof(For<TRow>).GetMethod(nameof(Create),BindingFlags.NonPublic|BindingFlags.Static)!.MakeGenericMethod(types);
                var useGatewayStatement=SqlServerImportedAfterTriggers.CanBind(catalog,trigger);
                result.Add((Action<DatabaseContainer,RowChanges<TRow>>)builder.Invoke(null,[projection,target,useGatewayStatement,self])!);
            }
            return result.ToArray();
        }

        private static Type RowType(DatabaseTableDeclaration declaration)=>declaration.Property.PropertyType.GetGenericArguments()[^1];

        private static Action<DatabaseContainer,RowChanges<TRow>> Create<TKey,TTarget>(Projection projection,DatabaseTableDeclaration target,bool useGatewayStatement,(string Schema,string Name) self)
            where TKey:struct where TTarget:struct{
            var source=typeof(TRow).GetProperties().Where(static property=>property.GetCustomAttribute<ImportedDatabaseColumnAttribute>() is not null)
                .ToDictionary(static property=>DatabaseNames.Of(property),StringComparer.Ordinal);
            var destinations=typeof(TTarget).GetProperties().Where(static property=>property.GetCustomAttribute<ImportedDatabaseColumnAttribute>() is not null)
                .ToDictionary(static property=>property.Name,static property=>DatabaseNames.Of(property),StringComparer.Ordinal);
            var inputs=projection.TargetColumns.Select((column,index)=>(column,Property:source[projection.SourceColumns[index]]))
                .ToDictionary(static item=>item.column,static item=>item.Property,StringComparer.Ordinal);
            var key=Constructor(typeof(TKey));
            var row=Constructor(typeof(TTarget));
            var keyFields=key.GetCustomAttribute<GeneratedRecordConstructorAttribute>()!.Members.Select(member=>inputs[destinations[member]]).ToArray();
            var rowFields=row.GetCustomAttribute<GeneratedRecordConstructorAttribute>()!.Members.Skip(1).Select(member=>inputs[destinations[member]]).ToArray();
            var filter=projection.Filter is{} predicate?SqlServerImportedTableChecks.For<TRow>.Bind(predicate,source):null;
            return (database,changes)=>{
                if(useGatewayStatement&&SqlServerImportedAfterTriggers.CollectsInsertProjection(database,self.Schema,self.Name)){return;}
                var rows=changes.Inserted.Where(item=>filter is null||filter(item)==true).Select(item=>{
                    var keyValue=key.Invoke(keyFields.Select(field=>field.GetValue(item)).ToArray());
                    return (TTarget)row.Invoke([keyValue,..rowFields.Select(field=>field.GetValue(item))]);
                });
                var table=(Table<TKey,TTarget>)target.GetTable(database);
                table.InsertRange(rows);
            };
        }

        private static ConstructorInfo Constructor(Type type)=>type.GetConstructors().Single(constructor=>
            constructor.IsDefined(typeof(GeneratedRecordConstructorAttribute),inherit:false));
    }
}

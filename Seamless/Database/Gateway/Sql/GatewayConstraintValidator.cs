using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Rdbms;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Sql;

/// <summary>移行と Gateway の文確定で同じ SQL 制約を検証する。UNKNOWN は CHECK 違反にしない。</summary>
internal static class GatewayConstraintValidator{
    internal static void Validate(GatewaySchemaCatalog schema,string database,DatabaseRegistry registry,ExecutionOptions options,Func<string,string,bool>? nativePrimaryKey=null,
        Func<string,string,string,bool>? publishedCheck=null){
        var queries=new SqlQueryEngine(registry,0);
        bool Exists(string sql)=>queries.Prepare(sql,database).Execute(options:options).Rows.Any();
        foreach(var owner in schema.Definition.Schemas){foreach(var table in owner.Tables){
            var name=Quote(owner.Name)+"."+Quote(table.Name);
            void Unique(string constraint,IReadOnlyList<KeyColumnCatalog> columns){var keys=string.Join(",",columns.Select(static column=>Quote(column.Name)));if(Exists("SELECT TOP (1) 1 FROM "+name+" GROUP BY "+keys+" HAVING COUNT(*)>1")){throw new SqlQueryException("Violation of constraint '"+constraint+"': duplicate key.",2627);}}
            // 整数の非null主キーは型付き保存先の点操作とOCCが一意性を守る。全表走査を加えて別行writerを競合させない。
            if(table.PrimaryKey is{} primary&&nativePrimaryKey?.Invoke(owner.Name,table.Name)!=true){Unique(primary.Name,primary.Columns);}foreach(var unique in table.UniqueKeys){Unique(unique.Name,unique.Columns);}
            foreach(var check in table.CheckConstraints){if(!check.IsDisabled&&!check.IsNotTrusted&&publishedCheck?.Invoke(owner.Name,table.Name,check.Name)!=true&&Exists("SELECT TOP (1) 1 FROM "+name+" WHERE NOT ("+check.Definition+")")){throw new SqlQueryException("The statement conflicted with CHECK constraint '"+check.Name+"'.",547);}}
            foreach(var foreign in table.ForeignKeys){
                if(foreign.IsDisabled||foreign.IsNotTrusted){continue;}
                var parent=schema.Definition.Schemas.SingleOrDefault(item=>item.Name.Equals(foreign.ReferencedSchema,StringComparison.OrdinalIgnoreCase))?.Tables.SingleOrDefault(item=>item.Name.Equals(foreign.ReferencedTable,StringComparison.OrdinalIgnoreCase))??throw new SqlQueryException("Referenced table does not exist for '"+foreign.Name+"'.",1767);
                if(foreign.Columns.Count==0||foreign.Columns.Any(pair=>!table.Columns.Any(column=>column.Name.Equals(pair.Column,StringComparison.OrdinalIgnoreCase))||!parent.Columns.Any(column=>column.Name.Equals(pair.ReferencedColumn,StringComparison.OrdinalIgnoreCase)))){throw new SqlQueryException("Foreign key column does not exist.",1769);}
                var parentColumns=foreign.Columns.Select(static pair=>pair.ReferencedColumn).ToArray();var keys=parent.UniqueKeys.Select(static unique=>unique.Columns).ToList();if(parent.PrimaryKey is{} parentKey){keys.Add(parentKey.Columns);}if(!keys.Any(key=>key.Count==parentColumns.Length&&key.Select(static column=>column.Name).SequenceEqual(parentColumns,StringComparer.OrdinalIgnoreCase))){throw new SqlQueryException("The referenced columns do not form a primary or unique key.",1776);}
                var parentName=Quote(foreign.ReferencedSchema)+"."+Quote(foreign.ReferencedTable);
                var childKeys=PrepareKeys(queries,database,name,foreign.Columns.Select(static pair=>pair.Column));
                var parentKeys=PrepareKeys(queries,database,parentName,parentColumns);
                if(HasMissingParent(childKeys,parentKeys,options)){
                    throw new SqlQueryException("The statement conflicted with FOREIGN KEY constraint '"+foreign.Name+"'.",547);
                }
            }
        }}
    }
    private static SqlQueryPlan PrepareKeys(SqlQueryEngine queries,string database,string table,IEnumerable<string> columns){
        var keys=columns.Select(Quote).ToArray();
        var required=string.Join(" AND ",keys.Select(static key=>key+" IS NOT NULL"));
        return queries.Prepare("SELECT "+string.Join(",",keys)+" FROM "+table+" WHERE "+required,database);
    }

    private static bool HasMissingParent(SqlQueryPlan child,SqlQueryPlan parent,ExecutionOptions options){
        var types=child.Columns.Select((column,index)=>SqlValues.CommonType([column.Type,parent.Columns[index].Type])).ToArray();
        var comparer=new SqlRowComparer(types:types);
        using var scope=new ExecutionScope(options);
        var bounded=options with{ParentBudget=scope.Budget};
        var execution=new QueryExecution(scope,new Dictionary<string,object?>(),bounded);
        using var children=Sorted(child);
        if(!children.MoveNext()){return false;}
        using var parents=Sorted(parent);
        var hasParent=parents.MoveNext();
        do{
            scope.ThrowIfUnavailable();
            var key=children.Current;
            while(hasParent&&comparer.Compare(parents.Current,key)<0){hasParent=parents.MoveNext();}
            if(!hasParent||comparer.Compare(parents.Current,key)!=0){return true;}
        }while(children.MoveNext());
        return false;

        IEnumerator<object?[]> Sorted(SqlQueryPlan keys)=>
            SqlBoundedOperators.Sort(execution,keys.Execute(options:bounded).Rows,static row=>row,comparer).GetEnumerator();
    }
    private static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
}

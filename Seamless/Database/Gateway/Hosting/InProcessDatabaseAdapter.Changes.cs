using Seamless.Database.Rdbms;
using Seamless.Database.Query;
using Seamless.Database.Gateway.Sql;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    private sealed record UntrustedCheck(string Name,ColumnCatalog[] Columns,SqlQueryPlan Plan);
    private sealed record ForeignKeyCheck(string Name,ColumnCatalog[] Columns,SqlQueryPlan Parent,SqlQueryPlan? Child);
    internal void ConfigureGatewayChanges(GatewaySchemaCatalog schema,ISqlCatalog registry){
        var queries=new SqlQueryEngine(new GatewayExpressionCatalog(schema.Definition,registry,this),0);
        var relationships=schema.Definition.Schemas.SelectMany(owner=>owner.Tables.SelectMany(table=>
            table.ForeignKeys.Where(static key=>key.IsNotTrusted&&!key.IsDisabled).Select(key=>(Owner:owner.Name,Table:table,Key:key)))).ToArray();
        foreach(var owner in schema.Definition.Schemas){
            foreach(var table in owner.Tables){
                var binding=this.tables[new TableMetadata(owner.Name,table.Name,[]).IdentifierKey];
                var checks=table.CheckConstraints.Where(static check=>check.IsNotTrusted&&!check.IsDisabled).Select(check=>{
                    var expression=GatewayComputedExpressions.RewriteCheck(check.Definition,table);
                    var plan=queries.Prepare(expression.Sql,schema.Definition.Name,GatewayComputedExpressions.Parameters(expression.Inputs));
                    return new UntrustedCheck(check.Name,expression.Inputs,plan);
                }).ToArray();
                var foreignKeys=new List<ForeignKeyCheck>();
                foreach(var relationship in relationships){
                    var key=relationship.Key;
                    var childNames=key.Columns.Select(static pair=>pair.Column).ToArray();
                    var parentNames=key.Columns.Select(static pair=>pair.ReferencedColumn).ToArray();
                    if(Same(relationship.Owner,owner.Name)&&Same(relationship.Table.Name,table.Name)){
                        var input=Columns(table,childNames);
                        foreignKeys.Add(new(key.Name,input,Probe(key.ReferencedSchema,key.ReferencedTable,parentNames,input),null));
                    }
                    if(Same(key.ReferencedSchema,owner.Name)&&Same(key.ReferencedTable,table.Name)){
                        var input=Columns(table,parentNames);
                        foreignKeys.Add(new(key.Name,input,Probe(owner.Name,table.Name,parentNames,input),
                            Probe(relationship.Owner,relationship.Table.Name,childNames,input)));
                    }
                }
                var typed=(IStoredTable)binding.GetTable(this.database);
                if(typed.Accept(FullRowKey.Instance)){
                    if(table.PrimaryKey is not null){
                        throw new InvalidDataException($"全列キーの宣言と SQL の主キー定義が競合しています: {owner.Name}.{table.Name}");
                    }
                    var referenced=schema.Definition.Schemas.SelectMany(static item=>item.Tables)
                        .SelectMany(static item=>item.ForeignKeys).Any(key=>!key.IsDisabled&&
                            Same(key.ReferencedSchema,owner.Name)&&Same(key.ReferencedTable,table.Name));
                    if(foreignKeys.Count!=0||referenced||checks.Length!=0||
                        table.Columns.Any(static column=>column.IsIdentity||column.IsComputedPersisted||column.Type.SqlTypeName is "rowversion" or "timestamp")){
                        typed.Accept(new ChangeRegistration(this,binding,table,checks,foreignKeys.ToArray(),referenced));
                    }
                    continue;
                }
                typed.Accept(new ChangeRegistration(this,binding,table,checks,foreignKeys.ToArray(),false));
            }
        }
        SqlQueryPlan Probe(string owner,string name,string[] names,ColumnCatalog[] input){
            var where=string.Join(" AND ",names.Select((column,index)=>Quote(column)+"=@c"+index));
            return queries.Prepare("SELECT TOP(1) 1 FROM "+Quote(owner)+"."+Quote(name)+" WHERE "+where,schema.Definition.Name,
                GatewayComputedExpressions.Parameters(input));
        }
        static bool Same(string first,string second)=>first.Equals(second,StringComparison.OrdinalIgnoreCase);
        static ColumnCatalog[] Columns(TableCatalog table,string[] names)=>
            names.Select(name=>table.Columns.Single(column=>Same(column.Name,name))).ToArray();
        static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    }
    private sealed class FullRowKey:IStoredTableVisitor<bool>{
        internal static FullRowKey Instance{get;}=new();
        public bool Keyed<TKey,TRow>(StoredTable<TKey,TRow> table) where TKey:struct where TRow:struct=>false;
        public bool FullRow<TRow>(StoredTable<TRow> table) where TRow:struct=>true;
        public bool Reference<TRow>(StoredTable<TRow> table) where TRow:notnull=>true;
    }
    private sealed class ChangeRegistration(InProcessDatabaseAdapter adapter,TableBinding binding,TableCatalog definition,UntrustedCheck[] checks,
        ForeignKeyCheck[] foreignKeys,bool referenced):IStoredTableVisitor<bool>{
        public bool Keyed<TKey,TRow>(StoredTable<TKey,TRow> table) where TKey:struct where TRow:struct{
            RegisterChanges(adapter,table,binding,definition,checks,foreignKeys);
            return true;
        }
        public bool FullRow<TRow>(StoredTable<TRow> table) where TRow:struct{
            RegisterFullRowWrites(adapter,table,binding,definition,checks,foreignKeys,referenced);
            return true;
        }
    }
    private static void RegisterFullRowWrites<TRow>(InProcessDatabaseAdapter adapter,StoredTable<TRow> table,TableBinding binding,TableCatalog definition,
        UntrustedCheck[] checks,ForeignKeyCheck[] foreignKeys,bool referenced)
        where TRow:struct{
        table.GatewayNormalize=adapter.RowNormalizer<TRow>(binding,definition);
        binding.CapturesNormalizedWrites=table.GatewayNormalize is not null;
        if(checks.Length!=0){adapter.database.DeferGatewayUntrustedChecks(table.Name);}
        var identity=definition.Columns.SingleOrDefault(static column=>column.IsIdentity);
        var get=identity is null?null:binding.ColumnGetters[binding.Metadata.Columns.ToList().FindIndex(column=>column.Name==identity.Name)];
        if(identity is not null||checks.Length!=0||foreignKeys.Length!=0){
            table.GatewayInserted=row=>{
                adapter.ValidateUntrustedChecks<TRow>(binding,checks,null,row);
                if(identity is not null){
                    var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("An identity write needs its owning connection.");
                    var manager=adapter.GatewayTransactions??throw new InvalidOperationException("The identity has no Gateway owner.");
                    manager.RecordInsertedIdentity(session,adapter,binding.Metadata,identity,get!(row)!);
                }
                if(foreignKeys.Length!=0){ForeignChanged(null,row);}
            };
        }
        if(identity is not null||checks.Length!=0){
            table.GatewayCheckUpdate=(before,after)=>{
                if(get is not null&&!Equals(get(before),get(after))){throw new SqlQueryException("An identity column cannot be updated.",8102);}
                adapter.ValidateUntrustedChecks<TRow>(binding,checks,before,after);
            };
        }
        if(foreignKeys.Length!=0||referenced){table.GatewayUpdated=(before,after)=>ForeignChanged(before,after);}
        if(referenced){
            table.GatewayUpdateBatch=(original,updated)=>{
                ApplyReferentialUpdateBatch(adapter,binding,original,updated);
                foreach(var (before,after) in original.Zip(updated)){ForeignChanged(before,after,applyReferentialActions:false);}
            };
        }
        if(referenced){table.GatewayRemoved=before=>ForeignChanged(before,null);}

        void ForeignChanged(TRow? before,TRow? after,bool applyReferentialActions=true){
            var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("A foreign key needs its owning connection.");
            var manager=adapter.GatewayTransactions??throw new InvalidOperationException("The table has no Gateway transaction owner.");
            using var clock=session.BeginStatement();
            session.ConstraintStatementDepth++;
            try{
                if(applyReferentialActions&&referenced&&before is{} previous){manager.ApplyReferentialActions(session,adapter,binding.Metadata,previous,after);}
                adapter.CheckForeignKeyChange(session,manager,binding,foreignKeys,before,after,row=>table.Contains(row)?row:null,fullRowKey:true);
            }finally{session.ConstraintStatementDepth--;}
        }
    }

    private void ValidateUntrustedChecks<TRow>(TableBinding binding,UntrustedCheck[] checks,TRow? before,TRow after) where TRow:struct{
        if(checks.Length==0){return;}
        var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("A CHECK constraint needs its owning connection.");
        var manager=this.GatewayTransactions??throw new InvalidOperationException("The table has no Gateway transaction owner.");
        using var clock=session.BeginStatement();
        session.ConstraintStatementDepth++;
        try{
            foreach(var check in checks){
                var arguments=new Dictionary<string,object?>(check.Columns.Length);
                var mustValidate=before is null;
                for(var index=0;index<check.Columns.Length;index++){
                    var column=check.Columns[index];
                    var getter=binding.ColumnGetters[column.Ordinal];
                    var value=NormalizeValue(getter(after));
                    arguments.Add("@c"+index,value);
                    if(before is{} old&&!GatewayTransactionManager.StoredValuesEqual(value,NormalizeValue(getter(old)))||
                        IsAssigned(session,binding,column.Name)){mustValidate=true;}
                }
                if(mustValidate&&Equals(check.Plan.Execute(arguments,manager.QueryExecutionOptions(session.CancellationToken,session.StatementTimestamp)).Rows.Single()[0],1)){
                    throw new SqlQueryException("The statement conflicted with CHECK constraint '"+check.Name+"'.",547);
                }
            }
        }finally{session.ConstraintStatementDepth--;}
    }

    private bool IsAssigned(SessionContext session,TableBinding binding,string column)=>
        session.ConstraintUpdate is{} update&&ReferenceEquals(update.Adapter,this)
        &&(update.Table==binding.Metadata.IdentifierKey||update.Table==binding.Metadata.FullName)&&update.Columns.ContainsKey(column)
        ||SqlServer.SqlServerAfterTriggerTables.AssignsColumn(this.database,binding.Metadata.SchemaName,binding.Metadata.TableName,column);

    private Func<TRow,TRow>? RowNormalizer<TRow>(TableBinding binding,TableCatalog definition) where TRow:struct{
        var computed=definition.Columns.Where(static column=>column.IsComputedPersisted)
            .Select(column=>(column.Name,Get:binding.ColumnGetters[binding.Metadata.Columns.ToList().FindIndex(item=>item.Name==column.Name)]))
            .ToArray();
        var versions=definition.Columns.Where(static column=>column.Type.SqlTypeName is "rowversion" or "timestamp").ToArray();
        if(computed.Length==0&&versions.Length==0){return null;}
        return row=>{
            if(versions.Length!=0){
                var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("A rowversion needs its owning connection.");
                var manager=this.GatewayTransactions??throw new InvalidOperationException("The rowversion has no Gateway owner.");
                var values=versions.ToDictionary(column=>column.Name,column=>(object?)manager.NextRowVersion(session,this));
                row=(TRow)binding.UpdateRecord(row,binding.MapValues(values));
            }
            if(computed.Length==0){return row;}
            var fields=computed.ToDictionary(column=>column.Name,column=>column.Get(row));
            return (TRow)binding.UpdateRecord(row,binding.MapValues(fields));
        };
    }
    private static void RegisterChanges<TKey,TRow>(InProcessDatabaseAdapter adapter,StoredTable<TKey,TRow> stored,TableBinding binding,TableCatalog definition,
        UntrustedCheck[] checks,ForeignKeyCheck[] foreignKeys) where TKey:struct where TRow:struct{
        if(checks.Length!=0){
            stored.GatewayCheckWrite=(before,after)=>adapter.ValidateUntrustedChecks(binding,checks,before,after);
            adapter.database.DeferGatewayUntrustedChecks(stored.Name);
        }
        var identities=definition.Columns.Where(static column=>column.IsIdentity).ToArray();
        adapter.database.ConfigureGatewayTableChanges(stored,adapter.RowNormalizer<TRow>(binding,definition),Changed);
        stored.GatewayValidateChange=(before,after)=>ValidateChange(before,after,true);
        stored.GatewayUpdateBatch=Changes;
        void Changed(TRow? before,TRow? after){
            if(adapter.GatewayTransactions?.IsVersioned==true){stored.UpdateEqualityIndexes?.Invoke(before,after);}
            ValidateChange(before,after,true);
        }
        void Changes(IReadOnlyList<TRow> original,IReadOnlyList<TRow> updated){
            foreach(var (before,after) in original.Zip(updated)){ValidateChange(before,after,false);}
            ApplyReferentialUpdateBatch(adapter,binding,original,updated);
        }

        void ValidateChange(TRow? before,TRow? after,bool applyReferentialActions){
            var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("A Gateway mutation needs its owning connection context.");var manager=adapter.GatewayTransactions??throw new InvalidOperationException("The table has no Gateway transaction owner.");using var clock=session.BeginStatement();session.ConstraintStatementDepth++;try{
                if(after is{} inserted){foreach(var identity in identities){var value=binding.ColumnGetters[identity.Ordinal](inserted);if(before is{} old){if(!Equals(value,binding.ColumnGetters[identity.Ordinal](old))){throw new SqlQueryException("An identity column cannot be updated.",8102);}}else{manager.RecordInsertedIdentity(session,adapter,binding.Metadata,identity,value!);}}}
                if(applyReferentialActions&&before is{} previous){manager.ApplyReferentialActions(session,adapter,binding.Metadata,previous,after is{} next?next:null);}
                adapter.CheckForeignKeyChange(session,manager,binding,foreignKeys,before,after,
                    row=>stored.TryGetValue(stored.RecordKey(row),out var current)?current:null);
            }finally{session.ConstraintStatementDepth--;}
        }
    }
    private static void ApplyReferentialUpdateBatch<TRow>(InProcessDatabaseAdapter adapter,TableBinding binding,
        IReadOnlyList<TRow> original,IReadOnlyList<TRow> updated) where TRow:struct{
        if(updated.Count==0){return;}
        var session=DatabaseRegistry.CurrentSqlSession??throw new InvalidOperationException("A Gateway mutation needs its owning connection context.");
        var manager=adapter.GatewayTransactions??throw new InvalidOperationException("The table has no Gateway transaction owner.");
        manager.ApplyReferentialUpdates(session,adapter,binding.Metadata,original.Zip(updated,static (before,after)=>((object)before,(object)after)));
    }

    private void CheckForeignKeyChange<TRow>(SessionContext session,GatewayTransactionManager manager,TableBinding binding,
        ForeignKeyCheck[] foreignKeys,TRow? before,TRow? after,Func<TRow,TRow?> findCurrent,bool fullRowKey=false) where TRow:struct{
        var trackRow=fullRowKey&&session.HasDeferredForeignKeyChecks;
        foreach(var foreign in foreignKeys){
            if(foreign.Child is{} child){
                if(before is not{} parent){continue;}
                var values=ReadKey(foreign,parent);
                if(values.Any(static value=>value is null)||after is{} updated&&SameKey(values,ReadKey(foreign,updated))){continue;}
                session.CheckForeignKey(()=>{
                    if(!Exists(foreign.Parent,values)&&Exists(child,values)){ThrowForeignKey(foreign);}
                },KeyMemory(values));
            }else if(after is{} candidate){
                var values=ReadKey(foreign,candidate);
                if(values.Any(static value=>value is null)){continue;}
                if(before is{} old&&SameKey(values,ReadKey(foreign,old))&&!foreign.Columns.Any(column=>this.IsAssigned(session,binding,column.Name))){
                    // 全列キーは他の列の更新でも変わる。未検査の行だけ、新しいキーにも検査を登録する。
                    if(!trackRow||!session.HasPendingForeignKeyRow(foreign,EncodeRowKey(old))){continue;}
                }
                session.CheckForeignKey(()=>{
                    if(findCurrent(candidate) is{} current&&SameKey(values,ReadKey(foreign,current))&&!Exists(foreign.Parent,values)){
                        ThrowForeignKey(foreign);
                    }
                },KeyMemory(values)+128,trackRow?(foreign,EncodeRowKey(candidate)):null);
            }
        }
        bool Exists(SqlQueryPlan plan,object?[] values){
            var arguments=new Dictionary<string,object?>(values.Length);
            for(var index=0;index<values.Length;index++){
                arguments.Add("@c"+index,values[index]);
            }
            return plan.Execute(arguments,manager.QueryExecutionOptions(session.CancellationToken,session.StatementTimestamp)).Rows.Any();
        }
        object?[] ReadKey(ForeignKeyCheck foreign,TRow row)=>
            foreign.Columns.Select(column=>NormalizeValue(binding.ColumnGetters[column.Ordinal](row))).ToArray();
        string EncodeRowKey(TRow row)=>Convert.ToBase64String(binding.Encode(row));
        static bool SameKey(object?[] first,object?[] second){
            for(var index=0;index<first.Length;index++){if(!GatewayTransactionManager.StoredValuesEqual(first[index],second[index])){return false;}}
            return true;
        }
        static long KeyMemory(object?[] values)=>256+values.Sum(static value=>value switch{string item=>64L+2L*item.Length,byte[] item=>64L+item.Length,_=>48L});
        static void ThrowForeignKey(ForeignKeyCheck foreign)=>throw new SqlQueryException("The statement conflicted with FOREIGN KEY constraint '"+foreign.Name+"'.",547);
    }
}

using Seamless.Collections.Tsavorite;
using Tsavorite.core;
using System.Collections;
using System.Reflection;
using System.Linq;
using System.Threading;
using Seamless.Transactions;
using Seamless.Execution;
using Seamless.Transactions.Collections;

namespace Seamless.Database;

internal enum RelationValidationWork{ParentLookup,ChildScan}

/// <summary>宣言された表の経路。カタログ列挙はgetterを呼ばず、実体化は明示操作に限定する。</summary>
public sealed record DatabaseTableDeclaration(string Path,PropertyInfo[] Access){
    public PropertyInfo Property=>this.Access[^1];
    public object GetTable(DatabaseContainer database){object current=database;foreach(var property in this.Access){current=property.GetValue(current)??throw new InvalidOperationException("Null schema/table: "+this.Path);}return current is IRelationStorage relation?relation.BackingTable:current;}
    public static DatabaseTableDeclaration[] Read(Type type)=>ReadMatching(type,IsTransactionalTable);
    /// <summary>取引を通さない表(db.X、<see cref="Set{TKey,TRecord}"/>・<see cref="Set{TRecord}"/>)の宣言の経路。</summary>
    public static DatabaseTableDeclaration[] ReadDirectSets(Type type)=>ReadMatching(type,static definition=>definition==typeof(Set<,>)||definition==typeof(Set<>));
    internal static DatabaseTableDeclaration[] ReadStoredCollections(Type type)=>ReadMatching(type,static definition=>
        IsTransactionalTable(definition)||definition==typeof(Set<,>)||definition==typeof(Set<>));
    private static bool IsTransactionalTable(Type definition)=>definition==typeof(Table<,>)||definition==typeof(Table<>)||
        definition==typeof(Relation<,>)||definition==typeof(Relation<>);
    /// <summary>公開していないプロパティも含む、保存する表の宣言。</summary>
    internal static DatabaseTableDeclaration[] ReadAllStoredCollections(Type type)=>ReadMatching(type,static definition=>
        IsTransactionalTable(definition)||definition==typeof(Set<,>)||definition==typeof(Set<>),BindingFlags.NonPublic);
    private static DatabaseTableDeclaration[] ReadMatching(Type type,Func<Type,bool> matches,BindingFlags more=default){var result=new List<DatabaseTableDeclaration>();Walk(type,"",[],new global::System.Collections.Generic.HashSet<Type>());return result.ToArray();
        void Walk(Type owner,string prefix,PropertyInfo[] access,global::System.Collections.Generic.HashSet<Type> ancestors){
            if(!ancestors.Add(owner)){throw new InvalidOperationException("Recursive schema type: "+owner.FullName);}
            try{foreach(var property in owner.GetProperties(BindingFlags.Public|BindingFlags.Instance|more).Where(property=>property.GetIndexParameters().Length==0)){
                var path=prefix+property.Name;var chain=access.Append(property).ToArray();var value=property.PropertyType;
                if(typeof(DatabaseSchema).IsAssignableFrom(value)){Walk(value,path+".",chain,ancestors);}
                else if(value.IsGenericType&&matches(value.GetGenericTypeDefinition())){result.Add(new(path,chain));}
            }}finally{ancestors.Remove(owner);}
        }
    }
}

public abstract partial class DatabaseContainer{
    private static readonly global::System.Diagnostics.ActivitySource RelationAssignmentActivities=new("Seamless.Database.RelationAssignments");

    private sealed record RelationValidator(string Constraint,string Child,string Parent,bool ChecksExistingRows,Action<DatabaseContainer,TransactionScope?,DatabaseTransactionState?,Dictionary<object,ChildScan>?> Validate,
        Action<Func<string,IEnumerable>,Func<string,object,bool>,CancellationToken> ValidateProjected);
    private sealed record ChildScan(IEnumerable Rows,List<Action<object>> Checks);
    private RelationValidator[]? relationValidators;
    internal Action<RelationValidationWork>? ObserveRelationValidation{get;set;}
    private RelationValidator[] RelationValidators=>this.relationValidators??=BuildRelationValidators(this.GetType(),this.Options.GatewayProfile is null);
    public static void ValidateRelationDeclarations(Type databaseType){_ = BuildRelationValidators(databaseType);}
    // Gateway は規則の一覧(ForeignKeyRules)を自分で検査し、連鎖動作も行う。ここでは属性だけを見る。
    private static RelationValidator[] BuildRelationValidators(Type databaseType,bool includeRules=true){
        var tables=DatabaseTableDeclaration.Read(databaseType);var result=new List<RelationValidator>();var names=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        // [外部キー/宣言] 子の行型の列に付けた [ForeignKey<参照先>] から読む。参照先の表は、行型が参照先の型である表。
        foreach(var child in tables){
            var row=child.Property.PropertyType.GenericTypeArguments[^1];
            var rules=includeRules?SqlTableDeclarations.ForeignKeys(row):[];
            foreach(var relation in DatabaseNames.ForeignKeys(row)){
                if(rules.Any(rule=>rule.IsSameReference(relation))){continue;}
                var parents=tables.Where(table=>table.Property.PropertyType.GenericTypeArguments[^1]==relation.Referenced).ToArray();
                if(parents.Length!=1){throw new InvalidOperationException((parents.Length==0?"Referenced table not found: ":"Referenced table is ambiguous: ")+relation.Referenced.FullName);}
                var parent=parents[0];
                var name=relation.Name??DatabaseNames.ForeignKeyName(DatabaseNames.TableOf(child),DatabaseNames.TableOf(parent),relation.Columns.Select(DatabaseNames.Of));
                if(!names.Add(name)){throw new InvalidOperationException("Duplicate foreign key: "+name);}
                var childTypes=child.Property.PropertyType.GenericTypeArguments;var parentTypes=parent.Property.PropertyType.GenericTypeArguments;
                if(childTypes.Length!=2||parentTypes.Length!=2){throw new NotSupportedException("Foreign keys require keyed tables: "+name);}
                result.Add(Create(child,parent,name,relation.Columns.Select(static column=>column.Name).ToArray(),relation.ReferencedColumns.Select(static column=>column.Name).ToArray(),true));
            }
            // 取り込んだ外部キー。SQL Server の制約名はスキーマごとなので、同じ名前が2つあってもよい。
            foreach(var rule in rules){
                if(rule.IsDisabled){continue;}
                var parents=tables.Where(table=>table.Property.PropertyType.GenericTypeArguments[^1]==rule.ReferencedRow).ToArray();
                if(parents.Length!=1){throw new InvalidOperationException((parents.Length==0?"Referenced table not found: ":"Referenced table is ambiguous: ")+rule.ReferencedRow.FullName);}
                if(!CanCheck(child,parents[0],rule)){continue;}
                result.Add(Create(child,parents[0],rule.Name,rule.Columns.Select(static pair=>pair.Column).ToArray(),rule.Columns.Select(static pair=>pair.ReferencedColumn).ToArray(),!rule.IsNotTrusted));
            }
        }return result.ToArray();
        static RelationValidator Create(DatabaseTableDeclaration child,DatabaseTableDeclaration parent,string name,string[] columns,string[] referencedColumns,bool checksExistingRows){
            var childTypes=child.Property.PropertyType.GenericTypeArguments;
            var parentTypes=parent.Property.PropertyType.GenericTypeArguments;
            var method=typeof(DatabaseContainer).GetMethod(nameof(CreateRelationValidator),BindingFlags.NonPublic|BindingFlags.Static)!.MakeGenericMethod(childTypes[0],childTypes[1],parentTypes[0],parentTypes[1]);
            try{return (RelationValidator)method.Invoke(null,[child,parent,name,columns,referencedColumns,checksExistingRows])!;}
            catch(TargetInvocationException error)when(error.InnerException is not null){global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();throw;}
        }
    }
    /// <summary>
    /// 取り込んだ外部キーを行の変更で検査できるか。参照先の主キー全体を同じ型の列で指すものだけを検査する。
    /// できないものは、取り込みの下見が SQL_FOREIGN_KEY_WRITE_PATH として同じ条件で知らせる(CSharpDatabaseGenerator.KeyIssues)。
    /// </summary>
    private static bool CanCheck(DatabaseTableDeclaration child,DatabaseTableDeclaration parent,TableForeignKey rule){
        var childTypes=child.Property.PropertyType.GenericTypeArguments;
        var parentTypes=parent.Property.PropertyType.GenericTypeArguments;
        if(childTypes.Length!=2||parentTypes.Length!=2){return false;}
        var keys=parentTypes[0].GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(static property=>property.GetIndexParameters().Length==0)
            .ToDictionary(static property=>property.Name,static property=>property.PropertyType,StringComparer.Ordinal);
        return keys.Count==rule.Columns.Length&&rule.Columns.All(pair=>{
            var column=childTypes[1].GetProperty(pair.Column)??throw new InvalidOperationException("Foreign key column not found: "+pair.Column);
            return keys.Remove(pair.ReferencedColumn,out var type)&&(Nullable.GetUnderlyingType(column.PropertyType)??column.PropertyType)==type;
        });
    }
    // 覚える参照先の上限。超えたら忘れて覚え直すので、メモリは増え続けない。
    private const int ConfirmedReferenceLimit=1<<16;
    private static RelationValidator CreateRelationValidator<TChildKey,TChild,TParentKey,TParent>(DatabaseTableDeclaration child,DatabaseTableDeclaration parent,string relationName,string[] relationColumns,string[] referencedColumns,bool checksExistingRows)
        where TChildKey:struct where TChild:struct where TParentKey:struct where TParent:struct{
        var keyFields=typeof(TParentKey).GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(field=>field.GetIndexParameters().Length==0).ToArray();
        if(relationColumns.Length==0||relationColumns.Length!=referencedColumns.Length||relationColumns.Distinct().Count()!=relationColumns.Length||referencedColumns.Length!=keyFields.Length||referencedColumns.Distinct().Count()!=keyFields.Length||!keyFields.All(field=>referencedColumns.Contains(field.Name,StringComparer.Ordinal))){throw new InvalidOperationException("Foreign key must reference the complete primary key: "+relationName);}
        var fields=relationColumns.Select(name=>typeof(TChild).GetProperty(name)??throw new InvalidOperationException("Foreign key column not found: "+name)).ToArray();
        // 通常のビルドで生成したキーのコンストラクターは引数名が value0… なので、列名は生成器が付ける GeneratedRecordConstructorAttribute から読む。
        static IReadOnlyList<string> Members(ConstructorInfo item)=>item.GetCustomAttribute<GeneratedRecordConstructorAttribute>()?.Members??(IReadOnlyList<string>)item.GetParameters().Select(parameter=>parameter.Name??"").ToArray();
        var constructor=typeof(TParentKey).GetConstructors().SingleOrDefault(item=>item.GetParameters().Length==keyFields.Length&&Members(item).All(member=>keyFields.Any(field=>field.Name.Equals(member,StringComparison.OrdinalIgnoreCase))))??throw new NotSupportedException("Primary key constructor not found: "+parent.Path);
        var positions=Members(constructor).Select(member=>Array.FindIndex(referencedColumns,name=>name.Equals(member,StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach(var field in keyFields){var index=Array.IndexOf(referencedColumns,field.Name);if((Nullable.GetUnderlyingType(fields[index].PropertyType)??fields[index].PropertyType)!=field.PropertyType){throw new InvalidOperationException("Foreign key types differ: "+relationName);}}
        TParentKey? Reference(TChild row){
            var values=new object?[positions.Length];
            for(var i=0;i<values.Length;i++){
                values[i]=fields[positions[i]].GetValue(row);
                if(values[i] is null){return null;}
            }
            return (TParentKey)constructor.Invoke(values);
        }
        ForeignKeyViolationException Violation()=>new(relationName,$"外部キー「{relationName}」に反します。{child.Path} の行が、{parent.Path} にない行を参照しています。");
        // 子の全行を確かめる。親の表がメモリに載らないと、探すたびにディスクを読む。同じ参照先を何度も探さないよう、確かめたものを覚える。
        void CheckAll(IEnumerable<TChild> rows,Func<TParentKey,bool> contains,IEqualityComparer<TParentKey>? comparer,CancellationToken cancellation=default){
            var confirmed=new global::System.Collections.Generic.HashSet<TParentKey>(comparer);
            foreach(var row in rows){
                cancellation.ThrowIfCancellationRequested();
                if(Reference(row) is not{} key||confirmed.Contains(key)){continue;}
                if(!contains(key)){throw Violation();}
                if(confirmed.Count==ConfirmedReferenceLimit){confirmed.Clear();}
                confirmed.Add(key);
            }
        }
        return new(relationName,child.Path,parent.Path,checksExistingRows,(database,scope,legacy,scans)=>{
            var childTable=(StoredTable<TChildKey,TChild>)child.GetTable(database);var parentTable=(StoredTable<TParentKey,TParent>)parent.GetTable(database);
            var childCollection=scope is null?null:database.GetTransactionCollection(scope,childTable);
            var parentCollection=scope is null?null:database.GetTransactionCollection(scope,parentTable);
            IEnumerable<TChild> rows=childCollection is null?childTable:childCollection;
            Func<TParentKey,bool> contains=parentCollection is null?parentTable.ContainsKey:parentCollection.ContainsKey;
            var comparer=parentTable.GatewayKeyComparer??database.executionResources.Codecs.GetEqualityComparer<TParentKey>();
            if(scans is null){
                CheckAll(rows,key=>{
                    database.ObserveRelationValidation?.Invoke(RelationValidationWork.ParentLookup);
                    return contains(key);
                },comparer);
                return;
            }
            var references=new global::System.Collections.Generic.HashSet<TParentKey>(comparer);
            void VisitChild(TChildKey _,(bool Found,TChild Row) before,(bool Found,TChild Row) after){
                if(!after.Found||Reference(after.Row) is not{} target){return;}
                if(!before.Found||Reference(before.Row) is not{} original||!comparer.Equals(target,original)){references.Add(target);}
            }
            var deleted=new global::System.Collections.Generic.HashSet<TParentKey>(comparer);
            void VisitParent(TParentKey key,(bool Found,TParent Row) before,(bool Found,TParent Row) after){
                if(before.Found&&!after.Found){deleted.Add(key);}
            }
            childCollection?.VisitFinalChanges(VisitChild);
            parentCollection?.VisitFinalChanges(VisitParent);
            if(legacy is not null){
                if(legacy.Overlays.TryGetValue(childTable,out var childChanges)){((TableTransactionOverlay<TChildKey,TChild>)childChanges).VisitFinalChanges(VisitChild);}
                if(legacy.Overlays.TryGetValue(parentTable,out var parentChanges)){((TableTransactionOverlay<TParentKey,TParent>)parentChanges).VisitFinalChanges(VisitParent);}
            }
            foreach(var key in references){
                database.ObserveRelationValidation?.Invoke(RelationValidationWork.ParentLookup);
                if(!contains(key)){throw Violation();}
            }
            if(deleted.Count==0){return;}
            if(!scans.TryGetValue(childTable,out var scan)){scans.Add(childTable,scan=new(rows,[]));}
            scan.Checks.Add(row=>{if(Reference((TChild)row) is{} key&&deleted.Contains(key)){throw Violation();}});
        },(rows,contains,cancellation)=>CheckAll(rows(child.Path).Cast<TChild>(),key=>contains(parent.Path,key),null,cancellation));
    }
    internal static Action<string> ProjectedRelationValidation(Type databaseType,Func<string,IEnumerable> rows,Func<string,object,bool> contains,CancellationToken cancellation){
        var validators=BuildRelationValidators(databaseType);
        var checkedRelations=new global::System.Collections.Generic.HashSet<RelationValidator>();
        return table=>{
            foreach(var relation in validators){
                if(relation.ChecksExistingRows&&(relation.Child==table||relation.Parent==table)&&!checkedRelations.Contains(relation)){
                    relation.ValidateProjected(rows,contains,cancellation);
                    checkedRelations.Add(relation);
                }
            }
        };
    }
    /// <summary>未公開の構築結果も通常取引と同じ検査を使用する。</summary>
    public void ValidateRelations(){foreach(var relation in this.RelationValidators){if(relation.ChecksExistingRows){relation.Validate(this,null,null,null);}}}
    private void ValidateRelations(TransactionScope scope){
        if(this.ambientTransaction.Value is null){this.ValidateRelationChanges(scope,null);}
        this.ValidateDatabaseConstraintChanges(scope);
    }

    private readonly AsyncLocal<Action<Action>?> gatewayRelationAssignments=new();

    internal TResult RunWithGatewayRelationAssignments<TResult>(Action<Action> execute,Func<TResult> action){
        var previous=this.gatewayRelationAssignments.Value;
        this.gatewayRelationAssignments.Value=execute;
        try{return action();}
        finally{this.gatewayRelationAssignments.Value=previous;}
    }

    protected void ApplyGeneratedRelationAssignments(TransactionScope? scope,Action<TransactionScope,PreparedRelationAssignments> prepare){
        if(this.gatewayRelationAssignments.Value is{} execute){
            if(!ReferenceEquals(scope,this.gatewayVersionedExecution.Value?.Scope)||scope is null&&this.ambientTransaction.Value is null){
                throw new InvalidOperationException("The relation assignment requires its owning Gateway transaction.");
            }
            execute(()=>{
                using var batch=new PreparedRelationAssignments(this,scope,gateway:true);
                using(RelationAssignmentActivities.StartActivity("Prepare replacement")){prepare(scope!,batch);}
                batch.Apply();
            });
            return;
        }
        this.ApplyRelationAssignments(scope,batch=>prepare(batch.Scope!,batch));
    }

    internal void ApplyRelationAssignments(TransactionScope? scope,Action<PreparedRelationAssignments> prepare){
        ArgumentNullException.ThrowIfNull(prepare);
        if(scope is null){
            this.RunImplicitTransaction(transaction=>{
                this.ApplyRelationAssignments(transaction,prepare);
                return true;
            });
            return;
        }
        scope.ValidateOwner(this.sharedCoordinator??throw new InvalidOperationException("The database does not own a typed transaction."));
        if(scope.IsReadOnly){throw new InvalidOperationException("Relational assignments require a writable transaction.");}
        var savepoint=Guid.NewGuid().ToString("N");
        scope.CreateSavepoint(savepoint);
        try{
            using(var batch=new PreparedRelationAssignments(this,scope)){
                using(RelationAssignmentActivities.StartActivity("Prepare replacement")){prepare(batch);}
                batch.Apply();
                this.ValidateRelationChanges(scope,null,batch.Targets);
                this.ValidateDatabaseConstraints(scope);
            }
            scope.ReleaseSavepoint(savepoint);
        }catch(Exception failure){
            if(scope.CanRestoreSavepoint){
                try{
                    scope.RollbackToSavepoint(savepoint);
                    scope.ReleaseSavepoint(savepoint);
                }catch(Exception recovery){
                    if(scope.CanRestoreSavepoint){scope.MarkRollbackOnly();}
                    throw new AggregateException(failure,recovery);
                }
            }
            throw;
        }
    }

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public sealed class PreparedRelationAssignments:IDisposable{
        private readonly DatabaseContainer database;
        private readonly List<(Action Apply,IDisposable Plan)> plans=[];
        private readonly global::System.Collections.Generic.HashSet<string> targets=new(StringComparer.Ordinal);

        private readonly bool gateway;

        internal PreparedRelationAssignments(DatabaseContainer database,TransactionScope? scope,bool gateway=false){
            this.database=database;this.Scope=scope;this.gateway=gateway;
        }
        internal TransactionScope? Scope{get;}
        internal IReadOnlySet<string> Targets=>this.targets;

        public void Prepare<TKey,TRecord>(Relation<TKey,TRecord> relation,IEnumerable<TRecord> rows) where TKey:struct where TRecord:struct{
            // Relation に入る値をそろえ、NULL・NaN を拒む(RelationValues)。
            rows=RelationValues<TRecord>.AdmitAll(rows);
            var stored=(StoredTable<TKey,TRecord>)relation.Backing;
            if(this.gateway){
                this.DemandNewTarget(stored.Name);
                var plan=TableAssignment.PrepareReplacement(stored,rows,stored.GetQueryRows().CreateQueryScope());
                Action apply=this.Scope is null
                    ?()=>plan.Apply(stored.RemoveGatewayRelationRow,stored.UpdateGatewayRelationRow,stored.InsertGatewayRelationRow)
                    :plan.Apply;
                this.plans.Add((apply,plan));
                return;
            }
            this.Prepare(stored.Name,this.database.GetTransactionCollection(this.Scope!,stored),rows);
        }

        public void Prepare<TRecord>(Relation<TRecord> relation,IEnumerable<TRecord> rows) where TRecord:notnull{
            // Relation に入る値をそろえ、NULL・NaN を拒む(RelationValues)。
            rows=RelationValues<TRecord>.AdmitAll(rows);
            var stored=(StoredTable<TRecord>)relation.Backing;
            if(this.gateway){
                this.DemandNewTarget(stored.Name);
                var scope=this.database.TryGatewayVersionedCollection(stored,false,out var native)
                    ?native.CreateQueryScope():this.database.ExecutionResources.CreateChild(this.database.ValidateQueryAccess);
                var plan=TableAssignment.PrepareReplacement(stored,rows,scope);
                this.plans.Add((()=>plan.Apply(stored.RemoveGatewayRelationRow,stored.SetStorageRow,stored.Add),plan));
                return;
            }
            this.Prepare(stored.Name,this.database.GetTransactionCollection(this.Scope!,stored),rows);
        }

        private void Prepare<TKey,TRecord>(string destination,TransactionCollection<TKey,TRecord> target,IEnumerable<TRecord> rows) where TKey:notnull{
            this.DemandNewTarget(destination);
            var plan=TableAssignment.PrepareReplacement(target,rows);
            this.plans.Add((plan.Apply,plan));
        }

        private void DemandNewTarget(string destination){
            if(!this.targets.Add(destination)){throw new InvalidOperationException("The same relation cannot be assigned twice in one operation.");}
        }

        internal void Apply(){
            using var activity=RelationAssignmentActivities.StartActivity("Apply differences");
            foreach(var plan in this.plans){plan.Apply();}
        }

        void IDisposable.Dispose(){for(var index=this.plans.Count-1;index>=0;index--){this.plans[index].Plan.Dispose();}}
    }

    private void ValidateRelationChanges(TransactionScope? scope,DatabaseTransactionState? legacy,IReadOnlySet<string>? targets=null){
        var scans=new Dictionary<object,ChildScan>(global::System.Collections.Generic.ReferenceEqualityComparer.Instance);
        var planned=scope??legacy?.SharedScope;
        foreach(var relation in this.RelationValidators){
            if(targets is not null&&!targets.Contains(relation.Child)&&!targets.Contains(relation.Parent)){continue;}
            if(planned?.HasTablePlan==true&&!planned.CanWriteTable(this.ResolveParticipant(relation.Child))&&!planned.CanWriteTable(this.ResolveParticipant(relation.Parent))){continue;}
            relation.Validate(this,scope,legacy,scans);
        }
        foreach(var scan in scans.Values){
            this.ObserveRelationValidation?.Invoke(RelationValidationWork.ChildScan);
            foreach(var row in scan.Rows){foreach(var check in scan.Checks){check(row!);}}
        }
    }
    private IEnumerable<string> RelationDependencies(global::System.Collections.Generic.HashSet<string> writing){
        foreach(var relation in this.RelationValidators){
            if(writing.Contains(relation.Child)){yield return relation.Parent;}
            if(writing.Contains(relation.Parent)){yield return relation.Child;}
        }
    }

    internal void CheckTruncateReferences(string tableName){
        foreach(var relation in this.RelationValidators){
            if(relation.Parent==tableName&&relation.Child!=tableName){
                throw new ForeignKeyViolationException(relation.Constraint,$"表 {tableName} は、{relation.Child} の外部キー「{relation.Constraint}」から参照されています。");
            }
        }
    }
    // 取引の外の書き込みは暗黙の取引(確定時に外部キーを検査する)で行うので、従来の取引で包むのはそれ以外の経路だけ。
    internal bool RequiresRelationTransaction=>!this.UsesImplicitTransaction&&this.ambientTransaction.Value is null&&this.Options.GatewayProfile is null&&this.RelationValidators.Length>0;
    internal TResult RelationWrite<TResult>(Func<TResult> operation){using var transaction=this.BeginTransaction();var result=operation();transaction.Commit();return result;}
    protected DatabaseTransaction? BeginRelationImport(){if(this.Options.GatewayProfile is not null||this.RelationValidators.Length==0){return null;}return this.BeginTransaction();}
}

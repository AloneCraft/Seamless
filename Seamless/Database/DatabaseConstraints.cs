using Seamless.Transactions;

namespace Seamless.Database;

/// <summary>DB の読み取り用メソッドを、メソッド名で識別する制約として宣言する。</summary>
[AttributeUsage(AttributeTargets.Method,Inherited=false)]
public sealed class DatabaseConstraintAttribute:Attribute;

/// <summary>DB レベル制約によって操作が拒否されたことを示す。</summary>
public sealed class DatabaseConstraintViolationException(string constraint,Exception? inner=null)
    :InvalidOperationException($"DB 制約 '{constraint}' を満たせませんでした。",inner){
    public string Constraint{get;}=constraint;
}

public abstract partial class DatabaseContainer{
    private DatabaseTableDeclaration[]? constraintTables;
    private DatabaseTableDeclaration[] ConstraintTables=>this.constraintTables??=DatabaseTableDeclaration.Read(this.GetType());

    /// <summary>生成された検査を、呼び出し元と同じ取引に接続する。</summary>
    protected virtual Action<TransactionScope?>? DatabaseConstraintValidator=>null;

    /// <summary>既存形式の保存表は、取引のオーバーレイを持つ場合にそこから読む。</summary>
    protected TransactionScope? DatabaseConstraintReadScope(TransactionScope? scope,string table){
        if(!this.ConstraintTables.Any(declaration=>declaration.Path==table)){
            throw new InvalidOperationException($"表 '{table}' は DB 制約から読み取れる Relation または Table ではありません。");
        }
        if(scope is null||this.ambientTransaction.Value is not{} legacy||!this.tables.TryGetValue(table,out var stored)
            ||!legacy.Overlays.ContainsKey(stored)){return scope;}
        if(scope.HasPendingTableWrites(this.ResolveParticipant(table))){
            throw new InvalidOperationException($"表 '{table}' の変更が二つの取引ビューに分かれています。");
        }
        return null;
    }

    private IEnumerable<string> DatabaseConstraintDependencies(){
        if(this.DatabaseConstraintValidator is null){yield break;}
        foreach(var table in this.ConstraintTables){yield return table.Path;}
    }

    internal void ValidateDatabaseConstraintChanges(TransactionScope? scope){
        if(this.DatabaseConstraintValidator is null){return;}
        var legacy=this.ambientTransaction.Value;
        if(this.ConstraintTables.Any(table=>
            legacy is not null&&this.tables.TryGetValue(table.Path,out var stored)&&legacy.Overlays.ContainsKey(stored)||
            scope is not null&&scope.HasPendingTableWrites(this.ResolveParticipant(table.Path)))){
            this.ValidateDatabaseConstraints(scope);
        }
    }

    internal void ValidateGatewayDatabaseConstraintChanges()=>this.ValidateDatabaseConstraintChanges(this.gatewayVersionedExecution.Value?.Scope);

    private void ValidateDatabaseConstraints(TransactionScope? scope){
        if(this.DatabaseConstraintValidator is not{} check){return;}
        using var activity=RelationAssignmentActivities.StartActivity("Evaluate database constraints");
        check(scope);
    }

    internal void ValidatePublishedDatabaseConstraints(CancellationToken cancellationToken=default){
        if(this.DatabaseConstraintValidator is not{} check){return;}
        var scope=this.BeginReadOnlyTransactionScopeAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        try{check(scope);}
        finally{scope.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
}

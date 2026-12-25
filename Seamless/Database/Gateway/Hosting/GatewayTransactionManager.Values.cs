using System.Text.Json;
using System.Text.Json.Serialization;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Execution;
using Seamless.Transactions;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    private readonly Dictionary<ValueKey,ValueReservation> values=[];
    private readonly List<ResourceReservation> valueMemory=[];
    private readonly object valueGate=new();
    private const string ValueFormat="seamless-gateway-values-v1";
    [global::MemoryPack.MemoryPackable]
    internal sealed partial record ValueKey(int DatabaseId,string Kind,long ObjectId,long ColumnId,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] Guid Epoch=default);
    [global::MemoryPack.MemoryPackable]
    internal sealed partial record ValueReservation(ValueKey Key,decimal Last,decimal Increment,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Reset=false);
    // 初期化と同じ取引で採番した値は、行とともに確定する。それ以降の通常採番は初期化後の世代へ独立して予約する。
    private sealed record IdentityReset(Guid Epoch,decimal? Last);
    private sealed record ValueCommit(string Format,ValueReservation[] Values);
    private void ApplyValues(IEnumerable<ValueReservation> changes,bool reserveMemory=true){
        lock(this.valueGate){this.ApplyOwnedValues(changes,reserveMemory);}
    }
    private void ApplyOwnedValues(IEnumerable<ValueReservation> changes,bool reserveMemory){
        foreach(var change in changes){if(change.Key.DatabaseId<=0||change.Key.Kind is not ("identity" or "table-id" or "column-id" or "rowversion" or "sequence")||change.Increment==0){throw new InvalidDataException("Invalid durable value reservation.");}if(reserveMemory&&!this.values.ContainsKey(change.Key)){this.valueMemory.Add(this.budget.ReserveMemory(256));}this.values[change.Key]=change;}
    }
    private void PersistValues(ValueReservation[] changes,CancellationToken cancellationToken){
        if(!Monitor.IsEntered(this.valueGate)){throw new InvalidOperationException("Persisted value allocation requires the exclusive value owner.");}
        var payload=JsonSerializer.SerializeToUtf8Bytes(new ValueCommit(ValueFormat,changes));using var memory=this.budget.ReserveMemory(checked(payload.Length*3L));var reservations=new List<ResourceReservation>();try{foreach(var key in changes.Select(static change=>change.Key).Distinct().Where(key=>!this.values.ContainsKey(key))){reservations.Add(this.budget.ReserveMemory(256));}this.values.EnsureCapacity(this.values.Count+reservations.Count);this.valueMemory.EnsureCapacity(this.valueMemory.Count+reservations.Count);
            // ID/rowversionの予約は業務rollback後も残す独立取引。耐久化後の反映順だけを共通化する。
            // 呼出し側がvalueGateを保持して結果を同期的に待つ間だけ、反映をcontinuationへ委譲する。
            // WAL待ちの後は別threadになり得るため、callbackからthread所有のMonitorへ再入しない。
            void Applied(){this.ApplyOwnedValues(changes,false);this.valueMemory.AddRange(reservations);reservations.Clear();}
            if(this.versioned is not null){var parent=DatabaseRegistry.CurrentSqlSession?.SnapshotTransaction?.Scope??throw new InvalidOperationException("A versioned value reservation requires its owning writable transaction.");this.commitCoordinator.CommitIndependentMetadataAsync(parent,Guid.NewGuid(),payload,cancellationToken,_=>Applied()).AsTask().GetAwaiter().GetResult();}
            else{using var commit=new CommonCommitChanges(static()=>[],_=>Applied());this.commitCoordinator.CommitExternalAsync(Guid.NewGuid(),commit,payload,cancellationToken).AsTask().GetAwaiter().GetResult();}}
        catch(TransactionCommitException error)when(error.Outcome is TransactionOutcomeKind.Unknown or TransactionOutcomeKind.Committed){foreach(var id in changes.Select(static change=>change.Key.DatabaseId).Distinct()){if(this.databases.TryGetValue(id,out var database)){database.Adapter.Database.FaultGateway();}}throw;}
        finally{foreach(var reservation in reservations){reservation.Dispose();}}
    }
    internal GatewaySchemaCatalog DdlBaseSchema(SessionContext session,string database){
        var schema=this.TransactionSchema(session,database);var id=((InProcessDatabaseAdapter)this.generationRegistry!.Resolve(database).Adapter).Database.Options.GatewayProfile!.DatabaseId;
        lock(this.valueGate){var table=this.values.GetValueOrDefault(new(id,"table-id",0,0));var column=this.values.GetValueOrDefault(new(id,"column-id",0,0));return schema with{NextTableId=Math.Max(schema.NextTableId,table is null?schema.NextTableId:checked((int)table.Last+1)),NextColumnId=Math.Max(schema.NextColumnId,column is null?schema.NextColumnId:checked((long)column.Last+1))};}
    }
    internal void ReserveDdlIdentifiers(SessionContext session,string database,GatewaySchemaCatalog before,GatewaySchemaCatalog after){
        this.PreserveImportedRowVersion(session,database,before);
        var id=((InProcessDatabaseAdapter)this.generationRegistry!.Resolve(database).Adapter).Database.Options.GatewayProfile!.DatabaseId;var changes=new List<ValueReservation>();if(after.NextTableId>before.NextTableId){changes.Add(new(new(id,"table-id",0,0),after.NextTableId-1,1));}if(after.NextColumnId>before.NextColumnId){changes.Add(new(new(id,"column-id",0,0),after.NextColumnId-1,1));}if(changes.Count>0){lock(this.valueGate){this.PersistValues(changes.ToArray(),session.CancellationToken);}}
    }
    internal object NextIdentity(SessionContext session,string database,GatewayTableIdentity table,GatewayColumnIdentity column,ColumnCatalog definition,object? explicitValue=null,bool explicitInsert=false){
        var id=((InProcessDatabaseAdapter)this.generationRegistry!.Resolve(database).Adapter).Database.Options.GatewayProfile!.DatabaseId;
        var transaction=session.SnapshotTransaction;
        var scope=transaction?.Scope;
        var key=new ValueKey(id,"identity",table.Id,column.Id);
        var reset=this.versioned is not null&&scope is not null?this.versioned.ReadIdentityReset(scope,key):null;
        if(reset is not null){key=key with{Epoch=reset.Epoch};}
        lock(this.valueGate){
            var pending=this.versioned is null?transaction?.LegacyIdentityChanges.GetValueOrDefault(key):null;
            var current=pending??this.values.GetValueOrDefault(key);
            var last=IdentityLast(current,reset,definition);
            decimal next;
            try{next=explicitInsert?Convert.ToDecimal(explicitValue,global::System.Globalization.CultureInfo.InvariantCulture):last is{} previous?checked(previous+definition.IdentityIncrement):definition.IdentitySeed;}
            catch(OverflowException){throw new SqlQueryException("Arithmetic overflow generating an IDENTITY value.",8115);}
            var converted=SqlScalarConversion.Assign(next,ComparisonHost.ToSqlType(definition.Type))!;
            if(!explicitInsert||last is null||current is null&&reset is null||definition.IdentityIncrement>0&&next>last||definition.IdentityIncrement<0&&next<last){
                if(reset is not null&&scope is not null&&reset.Epoch==scope.Id){this.versioned!.WriteIdentityReset(scope,key,reset with{Last=next});}
                else if(pending is not null){transaction!.LegacyIdentityChanges[key]=new(key,next,definition.IdentityIncrement);}
                else{this.PersistValues([new(key,next,definition.IdentityIncrement)],session.CancellationToken);}
            }
            session.LastIdentity=next;session.CurrentIdentityScope.Value=next;return converted;
        }
    }

    private static decimal? IdentityLast(ValueReservation? current,IdentityReset? reset,ColumnCatalog definition)=>
        current is not null?current.Reset?null:current.Last:reset is not null?reset.Last:definition.InitialIdentityValue;

    internal void ResetTableIdentity(SessionContext session,int databaseId,GatewayTableIdentity table,TableCatalog definition){
        var transaction=this.Own(session);
        var columns=definition.Columns.Where(static column=>column.IsIdentity).ToArray();
        if(columns.Length==0){return;}
        if(this.versioned is{} state){
            var scope=transaction.Scope!;
            foreach(var column in columns){
                var identity=table.Columns.Single(item=>item.Name==column.Name);
                state.WriteIdentityReset(scope,new(databaseId,"identity",table.Id,identity.Id),new(scope.Id,null));
            }
            return;
        }
        var changes=new Dictionary<ValueKey,ValueReservation>(transaction.LegacyIdentityChanges);
        foreach(var column in columns){
            var identity=table.Columns.Single(item=>item.Name==column.Name);
            var key=new ValueKey(databaseId,"identity",table.Id,identity.Id);
            changes[key]=new(key,0,column.IdentityIncrement,Reset:true);
        }
        this.Resize(transaction,changes.Count);
        transaction.LegacyIdentityChanges=changes;
    }

    private ValueReservation[] CopyValueReservations(SessionContext session,GatewaySchemaCatalog schema,int sourceId,int targetId){
        if(this.versioned is null){
            lock(this.valueGate){return this.values.Values.Where(value=>value.Key.DatabaseId==sourceId)
                .Select(value=>value with{Key=value.Key with{DatabaseId=targetId}}).ToArray();}
        }
        var scope=session.SnapshotTransaction?.Scope??throw new InvalidOperationException("Copying Gateway identity values requires a source snapshot.");
        var identities=new List<(ValueKey Key,ColumnCatalog Column,IdentityReset? Reset)>();
        foreach(var table in schema.Tables){
            var definition=schema.Definition.Schemas.Single(owner=>owner.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
            foreach(var column in definition.Columns.Where(static column=>column.IsIdentity)){
                var id=table.Columns.Single(item=>item.Name==column.Name).Id;
                var key=new ValueKey(sourceId,"identity",table.Id,id);
                identities.Add((key,column,this.versioned.ReadIdentityReset(scope,key)));
            }
        }
        lock(this.valueGate){
            var copied=this.values.Values.Where(value=>value.Key.DatabaseId==sourceId&&value.Key.Kind!="identity")
                .Select(value=>value with{Key=value.Key with{DatabaseId=targetId}}).ToList();
            foreach(var (key,column,reset) in identities){
                var current=this.values.GetValueOrDefault(reset is null?key:key with{Epoch=reset.Epoch});
                if(current is null&&reset is null){continue;}
                var last=IdentityLast(current,reset,column);
                copied.Add(new(key with{DatabaseId=targetId},last??0,column.IdentityIncrement,Reset:last is null));
            }
            return copied.ToArray();
        }
    }
    internal decimal? IdentityCurrent(SessionContext session,string database,string schemaName,string tableName,bool useSeed=true){
        var registration=this.generationRegistry!.Resolve(database);if(registration.Adapter is not InProcessDatabaseAdapter adapter){return null;}
        using var read=this.AcquireRead(session,adapter);var id=adapter.Database.Options.GatewayProfile!.DatabaseId;GatewaySchemaCatalog schema;
        if(this.versioned is not null){schema=this.TransactionSchema(session,database);}else{lock(this.gate){schema=session.Transaction?.Participants.GetValueOrDefault(id)?.Candidate?.Schema??this.published[id].Prepared.Schema;}}
        var identity=schema.Tables.SingleOrDefault(table=>table.Schema.Equals(schemaName,StringComparison.OrdinalIgnoreCase)&&table.Name.Equals(tableName,StringComparison.OrdinalIgnoreCase));if(identity is null){return null;}
        var definition=schema.Definition.Schemas.Single(owner=>owner.Name==identity.Schema).Tables.Single(table=>table.Name==identity.Name).Columns.SingleOrDefault(static column=>column.IsIdentity);if(definition is null){return null;}
        var column=identity.Columns.Single(column=>column.Name==definition.Name);
        var key=new ValueKey(id,"identity",identity.Id,column.Id);
        var reset=this.versioned is not null&&session.SnapshotTransaction?.Scope is{} scope?this.versioned.ReadIdentityReset(scope,key):null;
        if(reset is not null){key=key with{Epoch=reset.Epoch};}
        var pending=this.versioned is null?session.SnapshotTransaction?.LegacyIdentityChanges.GetValueOrDefault(key):null;
        lock(this.valueGate){var value=IdentityLast(pending??this.values.GetValueOrDefault(key),reset,definition);return value is not null||!useSeed?value:definition.IdentitySeed;}
    }
    internal void RecordInsertedIdentity(SessionContext session,InProcessDatabaseAdapter adapter,TableMetadata table,ColumnCatalog definition,object value){
        var database=this.databases[adapter.Database.Options.GatewayProfile!.DatabaseId].Name;var schema=this.TransactionSchema(session,database);var identity=schema.Tables.Single(identity=>identity.Id==table.StableObjectId);var column=identity.Columns.Single(column=>column.Name==definition.Name);
        _=this.NextIdentity(session,database,identity,column,definition,value,true);
    }
    private void CommitLegacyIdentityChanges(LogicalTransaction transaction,Action<Action> commit){
        if(transaction.LegacyIdentityChanges.Count==0){commit(static()=>{});return;}
        var changes=transaction.LegacyIdentityChanges.Values.ToArray();
        var reservations=new List<ResourceReservation>();
        // 独立の採番予約と同じ順序で、WAL を待つ間に値の辞書を保護する。
        lock(this.valueGate){
            try{
                foreach(var change in changes){
                    if(!this.values.ContainsKey(change.Key)){reservations.Add(this.budget.ReserveMemory(256));}
                }
                this.values.EnsureCapacity(this.values.Count+reservations.Count);
                this.valueMemory.EnsureCapacity(this.valueMemory.Count+reservations.Count);
                commit(()=>{
                    this.ApplyOwnedValues(changes,false);
                    this.valueMemory.AddRange(reservations);
                    reservations.Clear();
                });
            }finally{foreach(var reservation in reservations){reservation.Dispose();}}
        }
    }

    private bool RestoreValueCommit(ReadOnlyMemory<byte> metadata){
        using var json=JsonDocument.Parse(metadata);if(!json.RootElement.TryGetProperty("Format",out var format)||format.GetString()!=ValueFormat){return false;}var commit=JsonSerializer.Deserialize<ValueCommit>(metadata.Span)??throw new InvalidDataException("Missing value reservation.");if(commit.Values.Length==0||commit.Values.Length>4096){throw new InvalidDataException("Invalid value reservation count.");}this.ApplyValues(commit.Values);return true;
    }
}

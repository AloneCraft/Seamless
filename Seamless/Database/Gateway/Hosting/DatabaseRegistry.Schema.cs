using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class DatabaseRegistry{
    private readonly object schemaGate=new();
    private readonly Dictionary<string,(string Stamp,long Version)>schemaVersions=new(StringComparer.OrdinalIgnoreCase);
    private long nextSchemaVersion;
    // 一時表は接続ごとに形が違い得るので、使っている接続では実行計画を共有しない。
    public bool CanCachePlans=>sqlSession.Value is not {TemporaryTables.Count:>0}&&sqlSession.Value?.Transaction?.Participants.Values.Any(static participant=>participant.Candidate is not null)!=true&&!this.databases.Values.Any(registration=>registration.Adapter is InProcessDatabaseAdapter{Database:RuntimeSqlDatabaseContainer runtime}&&runtime.RuntimeSql.HasActiveTransaction);
    public long GetGeneration(string database){
        this.RejectForeignDatabaseTransaction(database);
        // msdb などの値を持たないシステムデータベースは、登録が無くても形だけ引ける。
        if(!this.databases.ContainsKey(database)&&Sql.SqlServerSystemShape.IsSystemDatabase(database)){return this.Generation;}
        var registration=this.Resolve(database);
        if(registration.Adapter is InProcessDatabaseAdapter managed&&this.GatewayTransactions?.GenerationEpoch(managed) is{} epoch){return epoch;}
        if(registration.Adapter is not InProcessDatabaseAdapter{Database:RuntimeSqlDatabaseContainer}){return this.Generation;}
        var state=RuntimeState((InProcessDatabaseAdapter)registration.Adapter);var stamp=state.Revision.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+":"+state.Structure;
        lock(this.schemaGate){
            if(this.schemaVersions.TryGetValue(registration.Name,out var previous)&&previous.Stamp==stamp){return previous.Version;}
            var version=checked(++this.nextSchemaVersion);this.schemaVersions[registration.Name]=(stamp,version);return version;
        }
    }
    internal void ValidateStandaloneTableDrop(DatabaseRegistration target,string schema,string table){
        if(SystemCatalogEmulator.IsMetadataSchema(schema)
            ||target.Adapter is not InProcessDatabaseAdapter{Database:RuntimeSqlDatabaseContainer runtime}
            ||runtime.RuntimeSql.FindTable(schema,table) is null){return;}
        var dependents=new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownTables=target.Adapter.GetTables();
        foreach(var owner in this.databases.Values){
            foreach(var view in owner.Views){
                if(view.NativeReferences?.Any(reference=>Same(owner.Name,target.Name)&&Same(reference.Schema,schema)&&Same(reference.Name,table))==true
                    ||view.Definition is{} sql&&ReadReferences(sql,GatewayDdlCompiler.ViewRelationNames).Any(reference=>Matches(owner,reference))){
                    dependents.Add(owner.Name+"."+Qualified(view.Schema,view.Name));
                }
            }
            foreach(var routine in owner.Routines){
                if(routine.Definition is{} sql&&ReadReferences(sql,GatewayDdlCompiler.RoutineRelationNames).Any(reference=>Matches(owner,reference))){
                    dependents.Add(owner.Name+"."+Qualified(routine.Schema,routine.Name));
                }
            }
        }
        if(dependents.Count!=0){
            throw new SqlQueryException("Cannot drop "+Qualified(schema,table)+". Dependent objects: "+string.Join(", ",dependents)+".",3729);
        }

        bool Matches(DatabaseRegistration owner,SchemaObjectName reference){
            if(reference.ServerIdentifier is not null||!Same(reference.BaseIdentifier.Value,table)){return false;}
            var database=reference.DatabaseIdentifier?.Value??owner.Name;
            if(owner.SqlOrigin is{} origin&&Same(origin.Database,database)){database=owner.Name;}
            if(!Same(database,target.Name)){return false;}
            if(reference.SchemaIdentifier is{} written){return Same(written.Value,schema);}
            var resolved=this.SchemaResolution.LookupSchemas().FirstOrDefault(candidate=>
                knownTables.Any(item=>Same(item.SchemaName,candidate)&&Same(item.TableName,table))
                ||target.Views.Any(view=>Same(view.Schema,candidate)&&Same(view.Name,table)));
            return resolved is not null&&Same(resolved,schema);
        }

        static IEnumerable<SchemaObjectName> ReadReferences(string sql,Func<TSqlFragment,IEnumerable<SchemaObjectName>> read){
            var script=new TSql170Parser(true).Parse(new StringReader(sql),out var errors);
            return errors.Count==0?read(script):[];
        }
        static bool Same(string left,string right)=>left.Equals(right,StringComparison.OrdinalIgnoreCase);
        static string Qualified(string owner,string name)=>owner.Length==0?name:owner+"."+name;
    }

    private void RejectForeignDatabaseTransaction(string database){
        this.databases.TryGetValue(database,out var target);
        foreach(var registration in this.databases.Values){if(registration.Adapter is InProcessDatabaseAdapter{Database:RuntimeSqlDatabaseContainer runtime}&&runtime.Options.GatewayProfile is null&&runtime.RuntimeSql.HasActiveTransaction&&!string.Equals(registration.Name,database,StringComparison.OrdinalIgnoreCase)&&!(target?.Adapter is InProcessDatabaseAdapter destination&&ReferenceEquals(destination.Database,runtime))){throw new SqlQueryException("A SQL write transaction cannot reference another database.",40515);}}
    }
    internal static string EffectiveSchemaFingerprint(IDatabaseAdapter adapter,string original){
        if(adapter is not InProcessDatabaseAdapter{Database:RuntimeSqlDatabaseContainer}){return original;}
        var state=RuntimeState((InProcessDatabaseAdapter)adapter);if(state.Empty){return original;}
        return Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(original+"|RuntimeSqlV1|"+state.Structure)));
    }
    private static (long Revision,string Structure,bool Empty)RuntimeState(InProcessDatabaseAdapter adapter){
        var database=(RuntimeSqlDatabaseContainer)adapter.Database;using var read=ReadSqlDatabase(adapter);var revision=database.RuntimeSql.SchemaRevision;
        // Metadata is bounded at 1,024 hashes; table rows remain streamed.
        var hashes=new List<(long Id,byte[] Hash)>();
        foreach(var table in database.RuntimeSql.Tables){if(hashes.Count>=1024){throw new SqlQueryException("Runtime metadata exceeds the table limit.",40515);}hashes.Add((table.ObjectId,global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(table))));}
        hashes.Sort(static (first,second)=>first.Id.CompareTo(second.Id));using var hash=global::System.Security.Cryptography.IncrementalHash.CreateHash(global::System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach(var entry in hashes){hash.AppendData(entry.Hash);}
        return(revision,Convert.ToHexString(hash.GetHashAndReset()),hashes.Count==0);
    }
}

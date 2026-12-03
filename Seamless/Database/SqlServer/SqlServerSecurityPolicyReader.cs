using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;

namespace Seamless.Database.SqlServer;

internal static class SqlServerSecurityPolicyReader{
    private const string Query="""
        SELECT p.object_id,SCHEMA_NAME(p.schema_id),p.name,p.is_enabled,p.is_schema_bound,p.is_not_for_replication,
            OBJECT_SCHEMA_NAME(q.target_object_id),OBJECT_NAME(q.target_object_id),q.predicate_definition,q.predicate_type,q.operation_desc
        FROM sys.security_policies p LEFT JOIN sys.security_predicates q ON q.object_id=p.object_id
        ORDER BY SCHEMA_NAME(p.schema_id),p.name,q.security_predicate_id;
        """;

    internal static async Task<SqlSecurityPolicy[]> ReadAsync(SqlConnection connection,CancellationToken cancellationToken){
        await using var command=new SqlCommand(Query,connection);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var policies=new List<SqlSecurityPolicy>();
        var predicates=new List<SqlSecurityPredicate>();
        var id=-1;
        while(await reader.ReadAsync(cancellationToken).ConfigureAwait(false)){
            var objectId=reader.GetInt32(0);
            if(id!=objectId){
                if(id!=-1){policies[^1]=policies[^1] with{Predicates=predicates.ToArray()};}
                predicates.Clear();
                id=objectId;
                policies.Add(new(reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),reader.GetBoolean(4),reader.GetBoolean(5),[]));
            }
            if(reader.IsDBNull(9)){continue;}
            if(reader.IsDBNull(6)||reader.IsDBNull(7)||reader.IsDBNull(8)){
                throw new InvalidDataException($"SQL Server did not return the target or definition of security policy {policies[^1].Schema}.{policies[^1].Name}.");
            }
            var call=SqlServerSecurityPredicateBinding.ParseCall(reader.GetString(8));
            var kind=reader.GetInt32(9);
            if(kind is not (0 or 1)){throw new InvalidDataException($"SQL Server returned an unknown security predicate type {kind}.");}
            predicates.Add(new(reader.GetString(6),reader.GetString(7),call,kind==1,reader.IsDBNull(10)?null:reader.GetString(10)));
        }
        if(id!=-1){policies[^1]=policies[^1] with{Predicates=predicates.ToArray()};}
        return policies.ToArray();
    }
}

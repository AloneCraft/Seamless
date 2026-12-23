using System.Collections;
using System.Runtime.CompilerServices;
using Seamless.Database;
using DatabaseObjectKind=Seamless.Database.System.DatabaseObjectKind;
namespace Seamless.Management.Server;
public sealed partial class ManagementService{
    internal IAsyncEnumerable<ExecutionRow> StreamPublishedQueryAsync(UserAccount user,string id,PublishedQueryRequest request,CancellationToken cancellation){
        string Authorize(){
            lock(this.store.Gate){
                var actor=this.CurrentActor(user);
                var version=this.CatalogVersion(actor,"db:"+id)??throw new ManagementException("NotFound","公開 DB がありません。");
                Require(actor,version.Database,ManagementPermission.Execute);
                return version.Database;
            }
        }
        _=Authorize();
        return this.runtime.StreamPublishedQueryAsync(id,request,Authorize,cancellation);
    }
}
internal sealed partial class NativeRuntime{
    internal async IAsyncEnumerable<ExecutionRow> StreamPublishedQueryAsync(string id,PublishedQueryRequest request,Func<string> authorize,
        [EnumeratorCancellation]CancellationToken cancellation){
        if(string.IsNullOrWhiteSpace(request.ObjectId)||request.Arguments is null||request.Parameters is null||request.Columns is null||request.MaximumRows is <=0){
            throw new ManagementException("InvalidRequest","公開クエリの呼び出し内容が不正です。");
        }
        var gate=this.Gate("db:"+id);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try{
            // ゲート取得後に権限・世代・契約を確定する。引数変換と実行は確認後に限る。
            var version=this.RowEditingVersion(authorize(),null,id);
            var database=this.Open(version).Database;
            var query=database.Queries.SingleOrDefault(item=>item.Name==request.ObjectId);
            if(query is null||query.Kind is not (DatabaseObjectKind.View or DatabaseObjectKind.ScalarFunction or DatabaseObjectKind.TableFunction)
                ||query.Kind.ToString()!=request.Kind||query.Parameters.Count!=request.Arguments.Length
                ||!query.Parameters.Select(p=>new PublishedQueryField(p.Name,p.Type.ToString())).SequenceEqual(request.Parameters)
                ||!MatchesPublishedResult(query.ResultType,request)){
                throw new ManagementException("SchemaMismatch","接続先の公開クエリが Client の契約と一致しません: "+request.ObjectId);
            }
            var arguments=query.Parameters.Select((parameter,index)=>RuntimeValueJson.ReadArgument(parameter.Name,request.Arguments[index],parameter.Type)).ToArray();
            cancellation.ThrowIfCancellationRequested();
            using var result=query.Execute(database,arguments);
            if(query.Kind==DatabaseObjectKind.ScalarFunction){
                cancellation.ThrowIfCancellationRequested();
                yield return new(RuntimeValueJson.Serialize(result.Value));
                yield break;
            }
            if(result.Value is not IEnumerable rows){throw new ManagementException("Validation","問い合わせの戻り値を列挙できません。");}
            var iterator=global::Seamless.Database.SqlServer.Functions.SqlProjection.ReadSqlRows(rows).GetEnumerator();
            try{
                var remaining=request.MaximumRows??long.MaxValue;
                while(remaining-->0){
                    cancellation.ThrowIfCancellationRequested();
                    if(!iterator.MoveNext()){break;}
                    cancellation.ThrowIfCancellationRequested();
                    yield return new(RuntimeValueJson.Serialize(iterator.Current));
                }
            }finally{(iterator as IDisposable)?.Dispose();}
        }finally{gate.Release();}
    }
    private static bool MatchesPublishedResult(Type type,PublishedQueryRequest request){
        if(request.ValueType is{} value){return request.Columns.Length==0&&type.ToString()==value;}
        var columns=RuntimeValueJson.Columns(type);
        return columns.Length==request.Columns.Length&&columns.Select(c=>new PublishedQueryField(c.Name,c.Type)).OrderBy(c=>c.Name,StringComparer.Ordinal)
            .SequenceEqual(request.Columns.OrderBy(c=>c.Name,StringComparer.Ordinal));
    }
}

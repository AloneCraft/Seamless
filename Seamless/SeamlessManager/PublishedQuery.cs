using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
namespace Seamless.Management;
/// <summary>指定した件数までの読み取り結果と、同じ読み取り時点に続きがあるかを返す。</summary>
public sealed record QueryPage<T>(IReadOnlyList<T> Rows,bool HasMore);
internal sealed record PublishedQueryField(string Name,string Type);
internal sealed record PublishedQueryRequest(string ObjectId,string Kind,PublishedQueryField[] Parameters,PublishedQueryField[] Columns,
    string? ValueType,JsonElement[] Arguments,long? MaximumRows);
/// <summary>生成された Client が参照する公開ビュー・関数の通信契約。呼び出し側の DB 定義 DLL は不要。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PublishedQuery<T>{
    private readonly string name;
    private readonly string kind;
    private readonly PublishedQueryField[] parameters;
    private readonly PublishedQueryField[] columns;
    public PublishedQuery(string name,string kind,(string Name,Type Type)[] parameters,(string Name,string? JsonName,Type Type)[] columns){
        this.name=name;
        this.kind=kind;
        this.parameters=parameters.Select(item=>new PublishedQueryField(item.Name,item.Type.ToString())).ToArray();
        this.columns=columns.Select(item=>new PublishedQueryField(item.JsonName??ManagementJson.Options.PropertyNamingPolicy?.ConvertName(item.Name)??item.Name,item.Type.ToString())).ToArray();
    }
    public IAsyncEnumerable<T> StreamAsync(ManagementClient connection,string databaseId,object?[] arguments,CancellationToken cancellationToken)=>
        this.ReadAsync(connection,databaseId,arguments,null,cancellationToken);
    public async Task<QueryPage<T>> PageAsync(ManagementClient connection,string databaseId,object?[] arguments,int count,CancellationToken cancellationToken){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var rows=new List<T>();
        // 一つの読取セッションで続きの有無も確認する。表示用 Manager の件数制限を経由しない。
        var more=false;
        await foreach(var row in this.ReadAsync(connection,databaseId,arguments,(long)count+1,cancellationToken).ConfigureAwait(false)){
            if(rows.Count==count){more=true;}
            else{rows.Add(row);}
        }
        return new(rows,more);
    }
    public async Task<T> ScalarAsync(ManagementClient connection,string databaseId,object?[] arguments,CancellationToken cancellationToken){
        var found=false;
        var result=default(T)!;
        await foreach(var row in this.ReadAsync(connection,databaseId,arguments,null,cancellationToken).ConfigureAwait(false)){
            if(found){throw new ManagementException("Protocol","単一値の応答が複数あります。");}
            result=row;
            found=true;
        }
        if(!found){throw new ManagementException("Protocol","単一値の応答がありません。");}
        return result;
    }
    private async IAsyncEnumerable<T> ReadAsync(ManagementClient connection,string databaseId,object?[] arguments,long? maximumRows,
        [EnumeratorCancellation]CancellationToken cancellationToken){
        cancellationToken.ThrowIfCancellationRequested();
        var request=new PublishedQueryRequest(this.name,this.kind,this.parameters,this.columns,this.columns.Length==0?typeof(T).ToString():null,
            arguments.Select(ManagementJson.Element).ToArray(),maximumRows);
        await foreach(var row in connection.ReadExecutionRows("streamPublishedQuery",databaseId,request,cancellationToken).ConfigureAwait(false)){
            cancellationToken.ThrowIfCancellationRequested();
            yield return row.Value.Deserialize<T>(ManagementJson.Options)!;
        }
    }
}

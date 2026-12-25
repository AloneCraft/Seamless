using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Hosting;

// 1つの文で、同じ表へ追加・更新・削除を行う書き込み。
public sealed partial class InProcessDatabaseAdapter{
    internal TableMetadata BindProcedureMerge(ProcedureMerge merge)=>this.MergeBinding(merge).Metadata;

    private TableBinding MergeBinding(ProcedureMerge merge){
        var key=new TableMetadata(merge.Schema,merge.Table,[]).IdentifierKey;
        if(!this.tables.TryGetValue(key,out var binding)){throw new SqlQueryException($"Invalid object name '{key}'.",208);}
        if(binding.RecordType!=merge.RowType){throw new SqlQueryException("The procedure row type does not match the target table.",40515);}
        return binding;
    }

    /// <summary>始めた時の行で1回だけ照合し、書き込みを決める。</summary>
    internal PreparedMerge PrepareMerge(ProcedureMerge merge,SessionContext session){
        this.PrepareGatewayWrite(session);
        var binding=this.MergeBinding(merge);
        var columns=merge.UpdatedProperties.ToDictionary(static property=>property,binding.ProcedureUpdateColumn,StringComparer.Ordinal);
        string Identify(object row)=>Convert.ToBase64String(binding.Encode(row));
        var changes=merge.Match(binding.GetRows(this.database).Cast<object>(),Identify,session.CancellationToken);
        var updated=new Dictionary<string,Dictionary<string,object?>>(changes.Updated.Count,StringComparer.Ordinal);
        foreach(var (row,values) in changes.Updated){
            var assigned=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
            foreach(var (property,value) in values){
                var column=columns[property];
                if(value is null&&!column.IsNullable){throw new SqlQueryException($"Column '{column.Name}' does not allow NULL.",515);}
                if(!assigned.TryAdd(column.Name,SqlServer.Functions.SqlServerUdtBinary.Stored(value))){
                    throw new SqlQueryException($"The column name '{column.Name}' is specified more than once in the SET clause.",264);
                }
            }
            updated.Add(row,assigned);
        }
        // 決まりによって変える列が違うときは、変えない列に今の値を書く。
        var name=binding.Metadata.IdentifierKey;
        var setters=columns.Values.Select(static column=>column.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static column=>column,column=>(Func<object,object?>)(row=>updated[Identify(row)].TryGetValue(column,out var value)?value:this.GetRecordValue(name,column,row)),StringComparer.OrdinalIgnoreCase);
        return new(binding.Metadata,row=>changes.Deleted.Contains(Identify(row)),row=>updated.ContainsKey(Identify(row)),setters,
            [..changes.Inserted.Select(row=>Sql.ScriptDomParser.PreparedInsert(binding.Metadata,row.Columns,Array.ConvertAll(row.Values,SqlServer.Functions.SqlServerUdtBinary.Stored)).InsertRows[0])],
            changes.Deleted.Count!=0,updated.Count!=0);
    }
}

/// <summary>書く値まで決まった照合の文。</summary>
internal sealed record PreparedMerge(TableMetadata Table,Func<object,bool> Deletes,Func<object,bool> Updates,IReadOnlyDictionary<string,Func<object,object?>> Values,
    IReadOnlyList<IReadOnlyDictionary<string,object?>> Inserts,bool HasDeletes,bool HasUpdates);

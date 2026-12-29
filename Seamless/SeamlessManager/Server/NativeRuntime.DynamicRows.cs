using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database.Query;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private const string RuntimeTablePrefix="runtime-table:";
    internal static bool IsRuntimeTable(string table)=>table.StartsWith(RuntimeTablePrefix,StringComparison.Ordinal);
    private static string RuntimeTableId(long id)=>RuntimeTablePrefix+id.ToString(CultureInfo.InvariantCulture);
    private static RuntimeSqlTable FindRuntimeTable(RuntimeSqlCatalog catalog,string id)=>
        catalog.Tables.SingleOrDefault(table=>RuntimeTableId(table.ObjectId)==id)
        ??throw new ManagementException("SchemaMismatch","動的表の定義が変わりました: "+id);

    internal NativeCatalog.Item[] ReadRuntimeTableCatalog(DefinitionVersion version){
        var gate=this.Gate("db:"+version.Definition.Id);
        gate.Wait();
        try{
            var current=this.RowEditingVersion(version.Database,version.Version,version.Definition.Id);
            if(this.Open(current).Database is not RuntimeSqlDatabaseContainer database){return [];}
            using var read=database.BeginReadSession();
            return database.RuntimeSql.Tables.Select(table=>{
                var fields=RuntimeFields(table);
                var keys=RuntimeKeyFields(table,fields);
                return new NativeCatalog.Item(new(
                    new(RuntimeTableId(table.ObjectId),table.Name,table.Schema,"Table",table.RowType.Name,typeof(long).FullName),
                    fields,keys,[],null,new(version.Definition.Id,version.Version,version.ArtifactHash,null,0,0,false)
                ){Constraints=keys.Length==0?[]:[new("PK_"+table.Name,"PRIMARY KEY",false)]});
            }).ToArray();
        }finally{gate.Release();}
    }

    private static CatalogField[] RuntimeFields(RuntimeSqlTable table){
        var nullability=new NullabilityInfoContext();
        return table.Columns.Select(column=>{
            var member=table.RowType.GetProperty(column.Name)!;
            return new CatalogField(column.Name,member.PropertyType.ToString()){
                IsNullable=RuntimeSqlRowShape.ReadNullability(member,column.IsNullable,nullability)
            };
        }).ToArray();
    }

    private static CatalogField[] RuntimeKeyFields(RuntimeSqlTable table,CatalogField[] fields)=>
        fields.Where((_,index)=>table.Columns[index].IsPrimaryKey).ToArray();

    private static TableRows ReadRuntimeRows(RuntimeSqlCatalog catalog,TableRowsRequest request,long version,CancellationToken cancellation){
        var revision=catalog.SchemaRevision;
        if(request.RuntimeSchemaRevision is{} expected&&expected!=revision){
            throw new ManagementException("SchemaMismatch","動的表の定義が変更されました。入力を保持して読み直してください。");
        }
        var table=FindRuntimeTable(catalog,request.Table);
        var rows=catalog.ReadRows(table.Schema,table.Name,revision);
        RuntimeSqlRow[]? keyed=null;
        if(request.Key is{} key){
            var id=RuntimeRowId(key);
            keyed=rows.Where(row=>row.RowId==id).ToArray();
        }
        var fields=RuntimeFields(table);
        return ReadRows(rows,new(static row=>JsonSerializer.SerializeToElement(row.RowId),row=>RuntimeValues(table,row),row=>RuntimeStamp(table,row,revision),
            fields,RuntimeKeyFields(table,fields)),keyed,request,version,cancellation) with{RuntimeSchemaRevision=revision};
    }

    private static JsonElement RuntimeValues(RuntimeSqlTable table,RuntimeSqlRow row)=>
        RuntimeValueJson.Serialize(table.Columns.Select((column,index)=>(column.Name,Value:row.GetValue(index)))
            .ToDictionary(column=>column.Name,column=>column.Value,StringComparer.Ordinal));

    private static string RuntimeStamp(RuntimeSqlTable table,RuntimeSqlRow row,long revision)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{
            table.ObjectId,row.RowId,revision,Values=RuntimeValues(table,row)
        })));

    private static long RuntimeRowId(JsonElement key){
        if(key.ValueKind!=JsonValueKind.Number||!key.TryGetInt64(out var id)||id<=0){
            throw new ManagementException("InvalidRequest","動的表の行IDが不正です。");
        }
        return id;
    }

    private static void ApplyRuntimeRows(RuntimeSqlCatalog catalog,IEnumerable<TableRowChange> changes,CancellationToken cancellation){
        var revision=catalog.SchemaRevision;
        var selected=new HashSet<(long Table,long Row)>();
        var edits=new List<(TableRowChangeKind Kind,RuntimeSqlTable Table,long Id,string?[]? Values)>();
        foreach(var change in changes){
            cancellation.ThrowIfCancellationRequested();
            if(change.RuntimeSchemaRevision!=revision){
                throw new ManagementException("SchemaMismatch","動的表の定義が変更されました。入力を保持して読み直してください。");
            }
            var table=FindRuntimeTable(catalog,change.Table);
            switch(change.Kind){
                case TableRowChangeKind.Insert when change.Key is null&&change.ExpectedStamp is null&&change.Values is{} inserted:
                    edits.Add((change.Kind,table,0,RuntimeText(table,inserted)));
                    break;
                case TableRowChangeKind.Replace when change.Values is{} replacement:
                    edits.Add((change.Kind,table,CheckCurrent(table,change),RuntimeText(table,replacement)));
                    break;
                case TableRowChangeKind.Delete when change.Values is null:
                    edits.Add((change.Kind,table,CheckCurrent(table,change),null));
                    break;
                default:throw new ManagementException("InvalidRequest","行変更の種類と値が一致しません: "+table.Name);
            }
        }
        foreach(var edit in edits.OrderBy(edit=>edit.Kind switch{TableRowChangeKind.Delete=>0,TableRowChangeKind.Replace=>1,_=>2})){
            cancellation.ThrowIfCancellationRequested();
            var table=edit.Table;
            try{
                switch(edit.Kind){
                    case TableRowChangeKind.Delete:catalog.DeleteRow(table.Schema,table.Name,edit.Id);break;
                    case TableRowChangeKind.Replace:catalog.UpdateRowFromText(table.Schema,table.Name,edit.Id,edit.Values!);break;
                    case TableRowChangeKind.Insert:catalog.InsertRowFromText(table.Schema,table.Name,edit.Values!);break;
                }
            }catch(InvalidOperationException error){
                throw new ManagementException("Validation",table.Schema+"."+table.Name+" "+error.Message);
            }
        }

        long CheckCurrent(RuntimeSqlTable table,TableRowChange change){
            if(change.Key is not{} key||change.ExpectedStamp is not{Length:64} stamp){
                throw new ManagementException("InvalidRequest","更新・削除には取得時の行IDと行識別値が必要です。");
            }
            var id=RuntimeRowId(key);
            if(!selected.Add((table.ObjectId,id))){
                throw new ManagementException("InvalidRequest","同じ行が複数回指定されています。");
            }
            RuntimeSqlRow row;
            try{row=catalog.ReadRow(table.Schema,table.Name,id,revision);}
            catch(KeyNotFoundException){throw new ManagementException("RowConflict","取得後に行が削除されました: "+table.Name);}
            if(RuntimeStamp(table,row,revision)!=stamp){
                throw new ManagementException("RowConflict","取得後に行が変更されました: "+table.Name);
            }
            return id;
        }
    }

    private static string?[] RuntimeText(RuntimeSqlTable table,JsonElement values){
        if(values.ValueKind!=JsonValueKind.Object){throw new ManagementException("Validation","行の列と値を指定してください: "+table.Name);}
        var fields=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var field in values.EnumerateObject()){
            if(!fields.TryAdd(field.Name,field.Value)){throw new ManagementException("Validation","列の入力が重複しています: "+field.Name);}
        }
        var ordered=new string?[table.Columns.Count];
        for(var index=0;index<ordered.Length;index++){
            var column=table.Columns[index];
            if(!fields.Remove(column.Name,out var field)){
                if(!column.IsNullable){throw new ManagementException("Validation","値が必要な列です: "+column.Name);}
                continue;
            }
            ordered[index]=field.ValueKind switch{
                JsonValueKind.Null=>null,
                JsonValueKind.String=>field.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False=>field.GetRawText(),
                _=>throw new ManagementException("Validation","固定書式で入力してください: "+column.Name)
            };
        }
        if(fields.Count!=0){throw new ManagementException("SchemaMismatch","現在の定義に列がありません: "+fields.Keys.First());}
        return ordered;
    }
}

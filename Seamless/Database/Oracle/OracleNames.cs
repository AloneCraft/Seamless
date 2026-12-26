using System.Security.Cryptography;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>索引と制約の名前を決める。Oracle では、表の中ではなく、スキーマの中で1つだけ。</summary>
/// <param name="renamed">名前を変えたときに呼ぶ。スキーマ、表、元の名前、変えた名前を渡す。</param>
internal sealed class OracleNames(Action<string,string,string,string>? renamed=null){
    private const int maximumNameBytes=128;
    // スキーマごとに、もう使った名前。
    private readonly Dictionary<string,HashSet<string>> indexNames=new(StringComparer.Ordinal),constraintNames=new(StringComparer.Ordinal);

    /// <summary>重ならない名前を付けた目録。</summary>
    internal DatabaseCatalog Named(DatabaseCatalog catalog)=>
        catalog with{Schemas=[..catalog.Schemas.Select(schema=>new SchemaCatalog(schema.Name,[..schema.Tables.Select(table=>this.Named(schema.Name,table))],schema.Views,schema.Routines))]};
    // 主キーは、同じ名前の索引も作る。
    private TableCatalog Named(string schema,TableCatalog table){
        var (indexes,constraints)=(Names(this.indexNames,schema),Names(this.constraintNames,schema));
        // 同じ索引が、簡単な形と詳しい形の両方に載っていることがある。
        var additional=(table.AdditionalIndexes??[]).DistinctBy(static index=>index.Name).ToArray();
        var known=additional.Select(static index=>index.Name).ToHashSet(StringComparer.Ordinal);
        return new(table.Name,table.Columns,table.PrimaryKey is{} primary?primary with{Name=this.FreeName(schema,table,primary.Name,indexes,constraints)}:null,
            [..table.UniqueKeys.DistinctBy(static key=>key.Name).Select(key=>key with{Name=this.FreeName(schema,table,key.Name,indexes)})],
            [..table.ForeignKeys.Select(key=>key with{Name=this.FreeName(schema,table,key.Name,constraints)})],
            [..table.CheckConstraints.Select(check=>check with{Name=this.FreeName(schema,table,check.Name,constraints)})],table.Triggers){
            SecondaryIndexes=[..table.SecondaryIndexes.Where(index=>!known.Contains(index.Name)).DistinctBy(static index=>index.Name).Select(index=>index with{Name=this.FreeName(schema,table,index.Name,indexes)})],
            AdditionalIndexes=[..additional.Select(index=>index with{Name=this.FreeName(schema,table,index.Name,indexes)})],
            TemporalPeriod=table.TemporalPeriod,MemoryOptimized=table.MemoryOptimized
        };
    }
    private static HashSet<string> Names(Dictionary<string,HashSet<string>> names,string schema){
        if(!names.TryGetValue(schema,out var used)){names.Add(schema,used=new(StringComparer.Ordinal));}
        return used;
    }
    /// <summary>外部キーが指す列に足す、一意の制約の名前。</summary>
    internal string ReferencedName(string schema,TableCatalog table)=>this.FreeName(schema,table,table.Name+"_REFERENCED",Names(this.constraintNames,schema),Names(this.indexNames,schema));
    /// <summary>一意の索引の、作るときの名前。外部キーのために足す制約が、索引より先に重なりを見つけることもある。</summary>
    internal static IReadOnlyList<(string Schema,string Table,string Name)> UniqueIndexes(DatabaseCatalog catalog){
        var names=new OracleNames();
        var named=names.Named(catalog);
        var result=(from schema in named.Schemas from table in schema.Tables from index in table.AdditionalIndexes??[] where index.Definition?.IsUnique==true select (schema.Name,table.Name,index.Name)).ToList();
        var referenced=new HashSet<string>(StringComparer.Ordinal);
        foreach(var key in named.Schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.ForeignKeys.OrderBy(static key=>key.IsDisabled))){
            var parent=named.Schemas.FirstOrDefault(item=>item.Name==key.ReferencedSchema)?.Tables.FirstOrDefault(item=>item.Name==key.ReferencedTable);
            var columns=key.Columns.Select(static column=>column.ReferencedColumn).ToHashSet(StringComparer.Ordinal);
            if(parent is null||Same(parent.PrimaryKey?.Columns)||!referenced.Add(key.ReferencedSchema+"."+key.ReferencedTable+"("+string.Join(",",columns.Order(StringComparer.Ordinal)))){continue;}
            var name=names.ReferencedName(key.ReferencedSchema,parent);
            if(!parent.UniqueKeys.Any(unique=>Same(unique.Columns))){result.Add((key.ReferencedSchema,key.ReferencedTable,name));}

            bool Same(IEnumerable<KeyColumnCatalog>? key)=>key is not null&&columns.SetEquals(key.Select(static column=>column.Name));
        }
        return result;
    }
    // 重なれば、表の名前を前に付ける。それでも重なるか、長すぎれば、短くして印を足す。
    private string FreeName(string schema,TableCatalog table,string name,params HashSet<string>[] used){
        var free=name;
        for(var attempt=0;Encoding.UTF8.GetByteCount(free+OracleWriter.TextIndex)>maximumNameBytes||used.Any(names=>names.Contains(free)||names.Contains(free+OracleWriter.TextIndex));attempt++){
            var kept=table.Name+"_"+name;
            if(attempt>0||Encoding.UTF8.GetByteCount(kept+OracleWriter.TextIndex)>maximumNameBytes){
                var mark="_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{schema}.{table.Name}.{name}.{attempt}"))))[..8].ToLowerInvariant();
                while(Encoding.UTF8.GetByteCount(kept+mark+OracleWriter.TextIndex)>maximumNameBytes){kept=kept[..^(char.IsLowSurrogate(kept[^1])?2:1)];}
                kept+=mark;
            }
            free=kept;
        }
        foreach(var names in used){
            names.Add(free);
            // 文字の主キーに足す索引の名前も、取っておく。
            if(used.Length>1&&names==used[0]){names.Add(free+OracleWriter.TextIndex);}
        }
        if(free!=name){renamed?.Invoke(schema,table.Name,name,free);}
        return free;
    }
}

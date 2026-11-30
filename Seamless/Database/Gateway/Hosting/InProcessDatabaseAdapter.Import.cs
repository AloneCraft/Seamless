using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class InProcessDatabaseAdapter{
    internal GatewaySchemaCatalog CaptureImportedIdentityValues(GatewaySchemaCatalog catalog){
        var counters=this.ImportedCounters(catalog);
        foreach(var counter in counters.Values){
            foreach(var row in counter.Rows(this.database)){counter.Observe(row);}
        }
        return ApplyImportedCounters(catalog,counters);
    }

    internal (Func<string,Action<object>?> Observe,Func<GatewaySchemaCatalog> Complete) InspectImportedIdentityValues(
        GatewaySchemaCatalog catalog,IReadOnlyList<GeneratedTableBinding> tables){
        var counters=this.ImportedCounters(catalog);
        var byStorageName=new Dictionary<string,Action<object>>(StringComparer.Ordinal);
        foreach(var table in tables){
            if(counters.TryGetValue((table.SourceSchema,table.SourceTable),out var counter)){
                byStorageName.Add(table.ObjectName,counter.Observe);
            }
        }
        if(byStorageName.Count!=counters.Count){throw new InvalidDataException("An imported counter has no generated table.");}
        return (name=>byStorageName.GetValueOrDefault(name),()=>ApplyImportedCounters(catalog,counters));
    }

    private Dictionary<(string Schema,string Table),ImportedTableCounters> ImportedCounters(GatewaySchemaCatalog catalog){
        var counters=new Dictionary<(string,string),ImportedTableCounters>();
        foreach(var schema in catalog.Definition.Schemas){
            foreach(var table in schema.Tables){
                var identities=table.Columns.Where(static column=>column.IsIdentity).ToArray();
                var versions=table.Columns.Where(static column=>column.Type.SqlTypeName is "rowversion" or "timestamp").ToArray();
                if(identities.Length==0&&versions.Length==0){continue;}
                var binding=this.tables[new TableMetadata(schema.Name,table.Name,[]).IdentifierKey];
                counters.Add((schema.Name,table.Name),new(binding,identities,versions));
            }
        }
        return counters;
    }

    private static GatewaySchemaCatalog ApplyImportedCounters(GatewaySchemaCatalog catalog,Dictionary<(string Schema,string Table),ImportedTableCounters> counters){
        var schemas=catalog.Definition.Schemas.Select(schema=>new SchemaCatalog(schema.Name,schema.Tables.Select(table=>{
            if(counters.TryGetValue((schema.Name,table.Name),out var counter)){return counter.Apply(table);}
            return table;
        }).ToArray(),schema.Views,schema.Routines)).ToArray();
        return catalog with{Definition=catalog.Definition with{Schemas=schemas}};
    }

    private sealed class ImportedTableCounters(TableBinding binding,ColumnCatalog[] identities,ColumnCatalog[] versions){
        private readonly Dictionary<string,decimal?> values=identities.ToDictionary(static column=>column.Name,static column=>column.InitialIdentityValue);
        private readonly Dictionary<string,ulong?> watermarks=versions.ToDictionary(static column=>column.Name,static column=>column.InitialRowVersionValue);
        internal global::System.Collections.IEnumerable Rows(DatabaseContainer database)=>binding.GetRows(database);
        internal void Observe(object row){
            foreach(var column in identities){
                var value=Convert.ToDecimal(binding.ColumnGetters[column.Ordinal](row),global::System.Globalization.CultureInfo.InvariantCulture);
                if(this.values[column.Name] is not{} previous||column.IdentityIncrement>0&&value>previous||column.IdentityIncrement<0&&value<previous){this.values[column.Name]=value;}
            }
            foreach(var column in versions){
                if(binding.ColumnGetters[column.Ordinal](row) is not byte[] bytes){continue;}
                if(bytes.Length!=8){throw new InvalidDataException("An imported rowversion must have eight bytes.");}
                var value=global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes);
                if(this.watermarks[column.Name] is not{} previous||value>previous){this.watermarks[column.Name]=value;}
            }
        }
        internal TableCatalog Apply(TableCatalog table){
            var columns=table.Columns.Select(column=>{
                if(column.IsIdentity){return column with{InitialIdentityValue=this.values[column.Name]};}
                if(this.watermarks.TryGetValue(column.Name,out var watermark)){return column with{InitialRowVersionValue=watermark};}
                return column;
            }).ToArray();
            return new(table.Name,columns,table.PrimaryKey,table.UniqueKeys,table.ForeignKeys,table.CheckConstraints,table.Triggers){
                CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes,TemporalPeriod=table.TemporalPeriod,AdditionalIndexes=table.AdditionalIndexes,MemoryOptimized=table.MemoryOptimized
            };
        }
    }
}

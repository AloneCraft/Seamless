using System.Reflection;
using Seamless.Database.Query;
using Seamless.Security;

namespace Seamless.Database.Gateway.Hosting;

public sealed record GeneratedTableMigration(string SourceObjectName,string TargetObjectName,MigrationPlan Plan);

/// <summary>source の論理読取を保持し、新規の非公開領域へ全表を型付きで逐次移行する。</summary>
public static class TypedGenerationMigrator{
    /// <summary>SQL Server などの既存の型付き読取元から、新しい保存プロファイルを逐次構築する。</summary>
    public static long Import(LoadedDatabaseGeneration target,IDatabaseImportSource source,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(source);
        return Import(target,source,null,cancellationToken);
    }
    internal static long Import(LoadedDatabaseGeneration target,IDatabaseImportSource? source,SecuritySubjectId? owner,CancellationToken cancellationToken){
        ArgumentNullException.ThrowIfNull(target);
        owner?.Validate();
        var ownerTable=target.Database.GatewayOwner;
        if((ownerTable is null)!=(owner is null)){throw new InvalidOperationException("The private seed and its initial database owner must be supplied together.");}
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot=target.Database.BeginUnpublishedSnapshot();
        long count=0;
        if(source is not null){
            foreach(var binding in target.Generated.Tables){
                var table=TableObject(target.Database,binding.ObjectName);
                var (key,row)=TableTypes(table);
                var method=typeof(TypedGenerationMigrator).GetMethod(nameof(ImportTable),BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(key,row);
                try{count=checked(count+(long)method.Invoke(null,[table,binding.ObjectName,source,snapshot,cancellationToken])!);}
                catch(TargetInvocationException error)when(error.InnerException is not null){global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();throw;}
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if(owner is{} subject){snapshot.Insert(ownerTable!,new(subject.AuthorityId,subject.Value));}
        snapshot.Complete();
        return count;
    }
    private static long ImportTable<TKey,TRow>(object table,string name,IDatabaseImportSource source,DatabaseContainer.UnpublishedSnapshotBuilder snapshot,CancellationToken cancellationToken) where TKey:struct where TRow:struct{
        long count=0;
        foreach(var row in source.ReadTable<TRow>(new(name))){
            cancellationToken.ThrowIfCancellationRequested();
            if(table is StoredTable<TRow> fullRow){snapshot.Insert(fullRow,row);}
            else{snapshot.Insert((StoredTable<TKey,TRow>)table,row);}
            count=checked(count+1);
        }
        return count;
    }
    public static long Prepare(LoadedDatabaseGeneration source,LoadedDatabaseGeneration target,IReadOnlyList<GeneratedTableMigration> migrations,MigrationContext context,IReadOnlySet<string>? createdTables=null)=>
        PrepareCore(source,target,migrations,context,createdTables,comparisonDirect:null);

    internal static long PrepareForComparison(LoadedDatabaseGeneration source,LoadedDatabaseGeneration target,IReadOnlyList<GeneratedTableMigration> migrations,MigrationContext context,bool direct)=>
        PrepareCore(source,target,migrations,context,createdTables:null,comparisonDirect:direct);

    private static long PrepareCore(LoadedDatabaseGeneration source,LoadedDatabaseGeneration target,IReadOnlyList<GeneratedTableMigration> migrations,MigrationContext context,IReadOnlySet<string>? createdTables,bool? comparisonDirect){
        ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(target);ArgumentNullException.ThrowIfNull(migrations);ArgumentNullException.ThrowIfNull(context);
        if(ReferenceEquals(source,target)){throw new ArgumentException("A migration needs a separate target generation.",nameof(target));}
        var names=new HashSet<string>(StringComparer.Ordinal);var ids=new HashSet<long>();var copies=new List<(object Source,object Target,BindCopy Bind)>();
        foreach(var migration in migrations){
            if(!names.Add(migration.TargetObjectName)||!ids.Add(migration.Plan.TableId)){throw new InvalidDataException("A target table is mapped more than once.");}
            if(!source.Generated.Tables.Any(table=>table.ObjectName==migration.SourceObjectName)||!target.Generated.Tables.Any(table=>table.ObjectName==migration.TargetObjectName)){throw new InvalidDataException("A migration refers to an unknown generated table.");}
            var oldTable=TableObject(source.Database,migration.SourceObjectName);var newTable=TableObject(target.Database,migration.TargetObjectName);
            var (oldKey,oldRow)=TableTypes(oldTable);var (newKey,newRow)=TableTypes(newTable);
            var method=typeof(TypedGenerationMigrator).GetMethod(nameof(Bind),BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(oldKey,oldRow,newKey,newRow);
            BindCopy copy;
            try{copy=(BindCopy)method.Invoke(null,[migration.Plan])!;}
            catch(TargetInvocationException error)when(error.InnerException is not null){global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();throw;}
            copies.Add((oldTable,newTable,copy));
        }
        foreach(var table in target.Generated.Tables){if(!names.Contains(table.ObjectName)&&createdTables?.Contains(table.ObjectName)!=true){throw new InvalidDataException("A target table has no migration mapping: "+table.ObjectName);}}
        if(createdTables is not null&&createdTables.Any(name=>names.Contains(name)||!target.Generated.Tables.Any(table=>table.ObjectName==name))){throw new InvalidDataException("The set of newly created tables is inconsistent.");}
        using var read=source.Database.BeginMigrationReadSession(context.CancellationToken);
        using var snapshot=target.Database.BeginUnpublishedSnapshot();
        var count=source.Database.RunMigrationReadOperation(()=>{
            var placements=new MigrationPhysicalPlacement();
            var jobs=new List<MigrationCopyJob>(copies.Count);
            foreach(var item in copies){
                context.ThrowIfCancellationRequested();
                jobs.Add(item.Bind(item.Source,item.Target,snapshot,target.Adapter,placements,comparisonDirect==true));
            }
            var workers=comparisonDirect.HasValue?1:Math.Min(source.Database.ExecutionResources.MaximumQueryWorkers,target.Database.ExecutionResources.MaximumQueryWorkers);
            return MigrationCopyScheduler.Run(jobs,context,workers);
        });
        if(source.Database.SqlHistoryReaders is{} readers){
            var destination=target.Database.SqlHistoryReaders??throw new InvalidDataException("The target generation is missing the SQL history reader system table.");
            foreach(var reader in readers){context.ThrowIfCancellationRequested();snapshot.Insert(destination,reader);}
        }
        if(source.Database.GatewayOwner is{} owners){
            var destination=target.Database.GatewayOwner??throw new InvalidDataException("The target generation is missing the database owner system table.");
            if(!owners.TryGetValue(1,out var owner)){throw new InvalidDataException("The source generation is missing its database owner.");}
            snapshot.Insert(destination,owner);
        }else if(target.Database.GatewayOwner is not null){
            throw new InvalidDataException("The source generation has no database owner system table.");
        }
        if(source.Database.GatewayUsers is{} users){
            var destination=target.Database.GatewayUsers??throw new InvalidDataException("The target generation is missing the database user system table.");
            foreach(var user in users){context.ThrowIfCancellationRequested();snapshot.Insert(destination,user);}
        }
        context.ThrowIfCancellationRequested();snapshot.Complete();return count;
    }
    private static object TableObject(DatabaseContainer database,string path){
        object current=database;
        foreach(var part in path.Split('.')){
            var property=current.GetType().GetProperty(part,BindingFlags.Public|BindingFlags.Instance);
            if(property?.GetMethod is not{IsPublic:true}||property.GetIndexParameters().Length!=0){throw new InvalidDataException("A generated table path is unavailable: "+path);}
            current=property.GetValue(current)??throw new InvalidDataException("A generated table path returned null: "+path);
        }
        return current is IRelationStorage relation?relation.BackingTable:current;
    }
    private static (Type Key,Type Row) TableTypes(object table){
        var type=table.GetType();
        if(type.IsGenericType){
            var arguments=type.GetGenericArguments();
            var generic=type.GetGenericTypeDefinition();
            if(generic==typeof(StoredTable<,>)){return(arguments[0],arguments[1]);}
            if(generic==typeof(StoredTable<>)){return(arguments[0],arguments[0]);}
        }
        throw new InvalidDataException("A migration table must be a stored typed table.");
    }
    private delegate MigrationCopyJob BindCopy(object source,object target,DatabaseContainer.UnpublishedSnapshotBuilder snapshot,InProcessDatabaseAdapter adapter,MigrationPhysicalPlacement placement,bool direct);

    private static BindCopy Bind<TOldKey,TOld,TNewKey,TNew>(MigrationPlan plan)
        where TOldKey:struct where TOld:struct where TNewKey:struct where TNew:struct{
        var converter=RowConverterCompiler.Compile<TOld,TNew>(plan);
        return(source,target,snapshot,adapter,placement,direct)=>{
            var oldTable=source as StoredTable<TOldKey,TOld>;
            var oldFullRow=source as StoredTable<TOld>;
            var newTable=target as StoredTable<TNewKey,TNew>;
            var newFullRow=target as StoredTable<TNew>;
            var rows=direct&&oldTable is not null?null:oldTable?.BindMigrationRows()??oldFullRow!.BindMigrationRows();
            var sourceDatabase=oldTable?.Database??oldFullRow!.Database;
            var targetDatabase=newTable?.Database??newFullRow!.Database;
            var targetName=newTable?.Name??newFullRow!.Name;
            var normalize=newFullRow is null?null:adapter.FullRowMigrationNormalizer<TNew>(targetName);
            var from=sourceDatabase.MigrationStorageDirectory(oldTable?.Name??oldFullRow!.Name);
            var to=targetDatabase.MigrationStorageDirectory(targetName);
            var disks=newTable?.SeedEqualityIndexes is null&&newFullRow?.SeedEqualityIndexes is null?placement.Resolve(from,to)
                :placement.Resolve(from,to,targetDatabase.MigrationStorageDirectory(adapter.EqualityIndexStoreName??throw new InvalidOperationException("The target equality index store is unavailable.")));
            return new(targetName,disks,context=>sourceDatabase.WithMigrationReadSession(()=>{
                var copy=new ConvertAndInsert<TOld,TNew>(()=>newTable is not null?snapshot.OpenMigrationWriter(newTable):snapshot.OpenMigrationWriter(newFullRow!),converter,normalize,context);
                try{
                    if(rows is null){oldTable!.IterateForMigration(ref copy);}
                    else{foreach(var row in rows){copy.Insert(row);}}
                    return copy.Count;
                }finally{copy.Dispose();}
            }));
        };
    }

    private struct ConvertAndInsert<TOld,TNew>(Func<DatabaseContainer.UnpublishedSnapshotBuilder.MigrationWriter<TNew>> openWriter,
        RowConverter<TOld,TNew> converter,Func<TNew,TNew>? normalize,MigrationContext context):IDisposable,global::Seamless.Collections.Iteration.IStrategy<ConvertAndInsert<TOld,TNew>,TOld>
        where TOld:struct where TNew:struct{
        private DatabaseContainer.UnpublishedSnapshotBuilder.MigrationWriter<TNew>? writer;
        private readonly RowConverter<TOld,TNew> converter=converter;
        private readonly MigrationContext context=context;
        internal long Count;

        public static bool Invoke(ref ConvertAndInsert<TOld,TNew> strategy,TOld row){strategy.Insert(row);return true;}

        internal void Insert(TOld row){
            this.context.ThrowIfCancellationRequested();
            this.writer??=openWriter();
            try{
                var converted=this.converter(in row,this.context);
                this.writer.Insert(normalize is null?converted:normalize(converted));
            }catch(InvalidDataException error)when(error.Message.StartsWith("Duplicate key in the unpublished snapshot:",StringComparison.Ordinal)){
                throw new SqlQueryException("A duplicate key prevents the table migration.",2627);
            }
            this.Count=checked(this.Count+1);
        }

        public void Dispose()=>this.writer?.Dispose();
    }
}

using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;

namespace Seamless.Management.Server;

internal static partial class TypedMigration{
    private delegate void RowWriter(IEnumerable<object[]> rows,CancellationToken cancellation,Action rowCopied,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot);
    private delegate void TableCopy(object source,CancellationToken cancellation,Action rowCopied,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot);
    private static bool SameAssemblyName(Type before,Type after)=>string.Equals(before.Assembly.GetName().Name,after.Assembly.GetName().Name,StringComparison.OrdinalIgnoreCase);
    private static bool UseValueBridge(Type before,Type after,TablePlan[] tables)=>SameAssemblyName(before,after)||tables.Any(table=>table.Method is not null||table.Types.Any(type=>type.IsCollectible));
    private static CompiledMigration CompileReader(Type before,Type after,byte[] beforeBytes,TablePlan[] tables,CapturedSourceBuild? beforeBuild,byte[]? afterBytes=null,byte[]? migrationCode=null){
        var usesCode=tables.Any(table=>table.Method is not null);
        if(usesCode&&(migrationCode is null||afterBytes is null||SameAssemblyName(before,after))){
            throw new ManagementException("MigrationRequired","Migration プロジェクトの DLL を読み込めません。ソリューションをビルドし直してください。");
        }
        //同名の新旧DLLを一つのALCへ束縛できないため、旧型だけを参照する読み出し側を生成する。
        var code=new StringBuilder("extern alias previous;");
        if(usesCode){code.Append("extern alias next;");}
        code.Append("public static class Migration{");
        var converter=new MigrationValueConverter(before.Assembly,after.Assembly);
        for(var index=0;index<tables.Length;index++){
            var table=tables[index];var parameters=table.Types;
            code.Append("public static global::System.Collections.Generic.IEnumerable<object[]> Read").Append(index).Append("(object source,global::System.Threading.CancellationToken cancellation){var before=(previous::").Append(TypeName(before)).Append(")source;foreach(var row in before.").Append(Access(table.Before.Path)).Append("){cancellation.ThrowIfCancellationRequested();");
            if(table.Method is not null){AppendCall(code,table,after.Assembly);}
            code.Append("yield return new object[]{");
            for(var column=0;column<parameters.Length;column++){
                if(column>0){code.Append(',');}
                if(UsesDefault(table,column)){code.Append("null");continue;}
                if(table.IsOutput(column)){
                    code.Append("(object)").Append(table.Values[column]);
                    if(table.RequiredValues[column] is{} missing){code.Append(NullCheck(missing));}
                    continue;
                }
                var type=converter.Prepare(parameters[column]);
                if(table.RequiredValues[column] is{} message){
                    code.Append(CheckedExpression(table.Values[column],type,message,before.Assembly,"previous::"));continue;
                }
                code.Append('(').Append(ReaderTypeName(type,before.Assembly)).Append(")(").Append(table.Values[column]).Append(')');
            }
            code.Append("};}}");
        }
        code.Append('}');var references=SourceEditor.PlatformReferences().ToList();references.Add(MetadataReference.CreateFromImage(beforeBytes,new MetadataReferenceProperties(aliases:["previous"])));
        if(beforeBuild is not null){
            foreach(var dependency in beforeBuild.Build.Dependencies.Where(dependency=>!dependency.Shared)){
                references.Add(MetadataReference.CreateFromImage(beforeBuild.Bytes(dependency.Path)));
            }
        }
        if(usesCode){
            references.Add(MetadataReference.CreateFromImage(afterBytes!,new MetadataReferenceProperties(aliases:["next"])));
            references.Add(MetadataReference.CreateFromImage(migrationCode!));
        }
        return Emit(code,references);
    }
    internal static string AdHocTypeName(Type type)=>ReaderTypeName(type,null);
    private static string ReaderTypeName(Type type,Assembly? before,string alias="previous::"){
        if(type.IsArray){return ReaderTypeName(type.GetElementType()!,before,alias)+"["+new string(',',type.GetArrayRank()-1)+"]";}
        var prefix="global::";if(type.Assembly==before){prefix=alias;}
        var definition=type;if(type.IsGenericType){definition=type.GetGenericTypeDefinition();}
        var arguments=type.GetGenericArguments();var index=0;
        return prefix+string.Join(".",definition.FullName!.Split('+').Select(part=>{
            var marker=part.IndexOf('`');var name=part;if(marker>=0){name=part[..marker];}
            name=string.Join(".",name.Split('.').Select(identifier=>"@"+identifier));
            if(marker<0){return name;}
            var count=int.Parse(part[(marker+1)..],System.Globalization.CultureInfo.InvariantCulture);
            var values=arguments.Skip(index).Take(count).Select(argument=>ReaderTypeName(argument,before,alias));index+=count;
            return name+"<"+string.Join(",",values)+">";
        }));
    }
    private static bool UsesDefault(TablePlan table,int index)=>table.Values[index]=="default"&&table.RequiredValues[index] is null;
    private static Action<object,object,CancellationToken,Action<string,long>?,DatabaseContainer.UnpublishedSnapshotBuilder?> CreateSharedCopy(Assembly readerAssembly,DatabaseInstance before,DatabaseInstance after,TablePlan[] tables){
        var copies=new TableCopy[tables.Length];
        for(var index=0;index<tables.Length;index++){
            var table=tables[index];var reader=readerAssembly.GetType("Migration")!.GetMethod("Read"+index)!.CreateDelegate<Func<object,CancellationToken,IEnumerable<object[]>>>();
            var converter=new MigrationValueConverter(before.Assembly,after.Assembly);
            for(var parameter=0;parameter<table.Types.Length;parameter++){
                if(table.IsOutput(parameter)){continue;}
                if(UsesDefault(table,parameter)){converter.PrepareDefault(table.Types[parameter]);}
                else{converter.Prepare(table.Types[parameter]);}
            }
            var types=table.After.Property.PropertyType.GenericTypeArguments;var method=nameof(CreateSetWriter);if(types.Length==2){method=nameof(CreateKeyedWriter);}
            var factory=typeof(TypedMigration).GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(types).CreateDelegate<Func<object,TablePlan,RowWriter>>();
            var writer=factory(table.After.GetTable(after.Database),table);
            copies[index]=(source,cancellation,rowCopied,snapshot)=>{
                var rows=converter.ConvertRows(reader(source,cancellation),table.Types,after.Database.ExecutionResources.Budget,cancellation,table.IsOutput);
                writer(rows,cancellation,rowCopied,snapshot);
            };
        }
        return(source,_,cancellation,checkpoint,snapshot)=>RunCopies(before,after,tables,copies,source,cancellation,checkpoint,snapshot);
    }

    private static Action<object,object,CancellationToken,Action<string,long>?,DatabaseContainer.UnpublishedSnapshotBuilder?> CreateCompiledCopy(Assembly readerAssembly,DatabaseInstance before,DatabaseInstance after,TablePlan[] tables){
        var copies=new TableCopy[tables.Length];
        for(var index=0;index<tables.Length;index++){
            var table=tables[index];var types=table.After.Property.PropertyType.GenericTypeArguments;
            var method=types.Length==2?nameof(CreateCompiledKeyedCopy):nameof(CreateCompiledSetCopy);
            var factory=typeof(TypedMigration).GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(types).CreateDelegate<Func<object,MethodInfo,TableCopy>>();
            copies[index]=factory(table.After.GetTable(after.Database),readerAssembly.GetType("Migration")!.GetMethod("Read"+index)!);
        }
        return(source,_,cancellation,checkpoint,snapshot)=>RunCopies(before,after,tables,copies,source,cancellation,checkpoint,snapshot);
    }

    private static void RunCopies(DatabaseInstance before,DatabaseInstance after,TablePlan[] tables,TableCopy[] copies,object source,CancellationToken cancellation,Action<string,long>? checkpoint,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot){
        var jobs=new List<MigrationCopyJob>(tables.Length);
        var placement=new MigrationPhysicalPlacement();
        var progressGate=new object();
        long total=0;
        for(var index=0;index<tables.Length;index++){
            var table=tables[index];var copy=copies[index];
            var disks=snapshot is null?null:placement.Resolve(StorageDirectory(before,table.Before),StorageDirectory(after,table.After));
            jobs.Add(new(table.After.Path,disks,context=>before.Database.WithMigrationReadSession(()=>{
                long local=0;
                copy(source,context.CancellationToken,()=>{
                    local=checked(local+1);
                    if(checkpoint is not null){lock(progressGate){checkpoint(table.After.Path,checked(++total));}}
                },snapshot);
                return local;
            })));
        }
        MigrationCopyScheduler.Run(jobs,new MigrationContext(cancellationToken:cancellation),Math.Min(before.Database.ExecutionResources.MaximumQueryWorkers,after.Database.ExecutionResources.MaximumQueryWorkers));
    }

    private static string? StorageDirectory(DatabaseInstance instance,DatabaseTableDeclaration declaration){
        var table=declaration.GetTable(instance.Database);
        return table.GetType().GetProperty("Name")?.GetValue(table) is string name?instance.Database.MigrationStorageDirectory(name):null;
    }
    // 列の値の配列(TablePlan.Columns の順)から行を作る。生成した行は作り方に従い、手書きの行は同じ型の並びのコンストラクターを呼ぶ。
    private static Func<object[],TRecord> Constructor<TRecord>(TablePlan table){
        var values=Expression.Parameter(typeof(object[]),"values");
        Expression Value(int index)=>Expression.Convert(Expression.ArrayIndex(values,Expression.Constant(index)),table.Types[index]);
        Expression body;
        if(GeneratedRecordShape.TryCreate(typeof(TRecord)) is{} shape){body=shape.New(name=>Value(Array.IndexOf(table.Columns,name)));}
        else{
            var constructor=typeof(TRecord).GetConstructor(table.Types)??throw new ManagementException("MigrationRequired","公開された行コンストラクターが必要です。");
            body=Expression.New(constructor,table.Types.Select((_,index)=>Value(index)));
        }
        return Expression.Lambda<Func<object[],TRecord>>(body,values).Compile();
    }
    private static RowWriter CreateKeyedWriter<TKey,TRecord>(object target,TablePlan plan) where TKey:struct where TRecord:struct{
        var table=(Table<TKey,TRecord>)target;var create=Constructor<TRecord>(plan);
        return(rows,cancellation,rowCopied,snapshot)=>WriteKeyedRows(table,rows.Select(create),cancellation,rowCopied,snapshot);
    }
    private static RowWriter CreateSetWriter<TRecord>(object target,TablePlan plan) where TRecord:struct{
        var table=(Table<TRecord>)target;var create=Constructor<TRecord>(plan);
        return(rows,cancellation,rowCopied,snapshot)=>WriteSetRows(table,rows.Select(create),cancellation,rowCopied,snapshot);
    }

    private static TableCopy CreateCompiledKeyedCopy<TKey,TRecord>(object target,MethodInfo method) where TKey:struct where TRecord:struct{
        var table=(Table<TKey,TRecord>)target;
        var reader=method.CreateDelegate<Func<object,CancellationToken,IEnumerable<TRecord>>>();
        return(source,cancellation,rowCopied,snapshot)=>WriteKeyedRows(table,reader(source,cancellation),cancellation,rowCopied,snapshot);
    }

    private static TableCopy CreateCompiledSetCopy<TRecord>(object target,MethodInfo method) where TRecord:struct{
        var table=(Table<TRecord>)target;
        var reader=method.CreateDelegate<Func<object,CancellationToken,IEnumerable<TRecord>>>();
        return(source,cancellation,rowCopied,snapshot)=>WriteSetRows(table,reader(source,cancellation),cancellation,rowCopied,snapshot);
    }

    private static void WriteKeyedRows<TKey,TRecord>(Table<TKey,TRecord> table,IEnumerable<TRecord> rows,CancellationToken cancellation,Action rowCopied,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot) where TKey:struct where TRecord:struct{
        using var iterator=rows.GetEnumerator();
        if(!iterator.MoveNext()){return;}
        using var writer=snapshot?.OpenMigrationWriter(table as StoredTable<TKey,TRecord>??throw new InvalidOperationException("Only a stored table of this database can be built."));
        do{
            cancellation.ThrowIfCancellationRequested();
            if(writer is not null){writer.Insert(iterator.Current);}
            else if(!table.Add(iterator.Current)){throw new InvalidOperationException("移行先のキーが重複します。");}
            rowCopied();
        }while(iterator.MoveNext());
    }

    private static void WriteSetRows<TRecord>(Table<TRecord> table,IEnumerable<TRecord> rows,CancellationToken cancellation,Action rowCopied,DatabaseContainer.UnpublishedSnapshotBuilder? snapshot) where TRecord:struct{
        foreach(var row in rows){
            cancellation.ThrowIfCancellationRequested();
            if(snapshot is not null){throw new ManagementException("MigrationRequired","キーなし表の非公開スナップショット移行には対応していません。");}
            if(!table.Add(row)){throw new InvalidOperationException("移行先のキーが重複します。");}
            rowCopied();
        }
    }
}

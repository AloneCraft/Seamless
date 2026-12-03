using System.Reflection;
using System.Collections;
using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal static partial class TypedMigration{
    internal sealed class ReadProjection:IDisposable{
        private readonly MigrationLoadContext context;
        private readonly Dictionary<string,Func<object>> tables=new(StringComparer.Ordinal);
        private readonly ResourceReservation memory;
        private readonly DatabaseContainer schema;
        private readonly Action<string> validateRelations;

        internal ReadProjection(DatabaseInstance before,Type after,MigrationDefinition? migration,CancellationToken cancellation){
            var previous=before.Database.GetType();
            var plan=Plan(previous,after,migration);
            this.memory=before.Database.ExecutionResources.Budget.ReserveMemory(0);
            this.context=new(before.Assembly,before.Assembly);
            this.schema=null!;
            try{
                this.schema=(DatabaseContainer)Activator.CreateInstance(after,[DatabaseContainerOptions.InMemory with{
                    ParentBudget=before.Database.ExecutionResources.Budget,
                    TemporaryDirectory=before.Database.Options.TemporaryDirectory
                }])!;
                this.validateRelations=DatabaseContainer.ProjectedRelationValidation(after,
                    path=>(IEnumerable?)this.Project(path)??Array.Empty<object>(),
                    (path,key)=>this.Project(path) is IProjectedKeys keys&&keys.ContainsKey(key),cancellation);
                var bytes=CompileReader(previous,after,before.Compiled.AssemblyBytes,plan.Tables,before.Compiled.ImportedBuild);
                using var image=new MemoryStream(bytes.Assembly,false);
                var reader=this.context.LoadFromStream(image).GetType("Migration",true)!;
                var converter=new MigrationValueConverter(before.Assembly,after.Assembly);
                for(var index=0;index<plan.Tables.Length;index++){
                    var table=plan.Tables[index];
                    var read=reader.GetMethod("Read"+index)!.CreateDelegate<Func<object,CancellationToken,IEnumerable<object[]>>>();
                    for(var column=0;column<table.Types.Length;column++){
                        if(UsesDefault(table,column)){converter.PrepareDefault(table.Types[column]);}
                        else{converter.Prepare(table.Types[column]);}
                    }
                    var types=table.After.Property.PropertyType.GenericTypeArguments;
                    var method=types.Length==2?nameof(KeyedProjection):nameof(SetProjection);
                    var build=typeof(ReadProjection).GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(types)
                        .CreateDelegate<Func<DatabaseContainer,TablePlan,IEnumerable<object[]>,CancellationToken,ResourceReservation,object>>();
                    var rows=new Lazy<object>(()=>build(this.schema,table,converter.ConvertRows(read(before.Database,cancellation),table.Types,before.Database.ExecutionResources.Budget,cancellation),cancellation,this.memory));
                    this.tables.Add(table.After.Path,()=>rows.Value);
                }
            }catch{this.Dispose();throw;}
        }

        internal object? Table(string path){
            lock(this.tables){
                var rows=this.Project(path);
                this.validateRelations(path);
                return rows;
            }
        }

        private object? Project(string path){
            if(!this.tables.TryGetValue(path,out var read)){return null;}
            try{return read();}
            catch(Exception error) when(error is not OperationCanceledException and not ManagementException){
                throw new ManagementException("MigrationRequired","表 "+path+" の変換に失敗しました。"+error.Message);
            }
        }

        private interface IProjectedKeys{bool ContainsKey(object key);}
        private sealed class ReadOnlyRows<T>(HashSet<T> rows,Func<object,bool>? lookup=null):global::Seamless.Collections.ISet<T>,IProjectedKeys{
            public int Count=>rows.Count;
            public bool Contains(T value)=>rows.Contains(value);
            public IEnumerator<T> GetEnumerator()=>rows.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
            bool IProjectedKeys.ContainsKey(object key)=>lookup?.Invoke(key)==true;
        }

        private static object SetProjection<T>(DatabaseContainer schema,TablePlan table,IEnumerable<object[]> rows,CancellationToken cancellation,ResourceReservation memory) where T:struct=>
            throw new ManagementException("MigrationRequired","キーなし表の非公開スナップショット移行には対応していません: "+table.After.Path);

        private static object KeyedProjection<TKey,T>(DatabaseContainer schema,TablePlan table,IEnumerable<object[]> rows,CancellationToken cancellation,ResourceReservation memory)
            where TKey:struct where T:struct{
            var target=(StoredTable<TKey,T>)table.After.GetTable(schema);
            var keys=new HashSet<TKey>(target.GatewayKeyComparer??schema.ExecutionResources.Codecs.GetEqualityComparer<TKey>());
            var output=new HashSet<T>();
            foreach(var row in ConvertProjection<T>(table,rows,cancellation,memory)){
                var key=target.RecordKey(row);
                if(!keys.Add(key)){throw new ManagementException("MigrationRequired","移行先のキーが重複します: "+table.After.Path+" / "+key);}
                output.Add(row);
            }
            return new ReadOnlyRows<T>(output,key=>keys.Contains((TKey)key));
        }

        private static IEnumerable<T> ConvertProjection<T>(TablePlan table,IEnumerable<object[]> rows,CancellationToken cancellation,ResourceReservation memory){
            var construct=Constructor<T>(table);
            foreach(var values in rows){
                cancellation.ThrowIfCancellationRequested();
                var bytes=128L+global::System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
                foreach(var value in values){
                    if(value is string text){bytes+=text.Length*2L;}
                    if(value is byte[] data){bytes+=data.LongLength;}
                }
                memory.Resize(checked(memory.Bytes+bytes));
                yield return construct(values);
            }
        }

        public void Dispose(){try{this.schema?.Dispose();}finally{this.memory.Dispose();this.context.Unload();}}
    }
}

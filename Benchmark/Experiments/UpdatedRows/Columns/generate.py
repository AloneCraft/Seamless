import sys
D=sys.argv[1]+'/Benchmark/Experiments/UpdatedRows'
import os,glob
for f in glob.glob(D+'/*.cs'): os.remove(f)
Ns=[16,8,4,2,1]
types=[]; tables=[]; disp={'L':[], 'S':[]}
def cases(n):
    r=[('N列',list(range(n)))]
    if n==1: return r+[('0列(同じ値)',[])]
    seen={n}
    for label,k in (('N-1列',n-1),('半分の列',n//2),('2列',2)):
        if k<2 or k in seen: continue
        seen.add(k)
        start=0 if label=='N-1列' else (n-k)//2
        r.append((f'{label}・隣り合う',list(range(start,start+k))))
        r.append((f'{label}・離れる',[(i*(n-1)+(k-1)//2)//(k-1) for i in range(k)]))
    r.append(('1列',[n//2] if n>2 else [0]))
    return r
for k,ty in (('L','long'),('S','string')):
    for n in Ns:
        T=f'{k}{n}'
        cols=','.join(f'{ty} C{i}' for i in range(n))
        types.append(f'[MemoryPack.MemoryPackable]\npublic readonly partial record struct {T}(int Id,{cols}):global::Seamless.Collections.IRecord<int>{{\n    int global::Seamless.Collections.IRecord<int>.Key{{get=>this.Id;init=>this.Id=value;}}\n}}')
        tables.append(f'    public Table<int,{T}> T{T}=>this.Table<int,{T}>(static row=>row.Id);')
        if k=='L': make=','.join(f'id*31L+{i}' for i in range(n))
        else: make=','.join(f'Measure.Text(id+{i},20)' for i in range(n))
        cs=[]
        for name,idx in cases(n):
            if idx:
                sets=','.join((f'C{i}=row.C{i}+version' if k=='L' else f'C{i}=Measure.Text(row.Id+{i}+version,20)') for i in idx)
                up=f'static(row,version)=>row with{{{sets}}}'
            else: up='static(row,version)=>row'
            cs.append(f'("{name}",{up})')
        disp[k].append(f'        await Measure.Run<{T}>(root,"{k}",{n},static id=>new(id,{make}),static tx=>tx.T{T},[{",".join(cs)}]);')
open(D+'/Program.cs','w').write('''using System.Diagnostics;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;
using Seamless.FLinq;
using Seamless.Transactions.Collections;
using UpdatedRows;
[assembly:LinqIntercept(false)]
Measure.Label=args[0];
Measure.Seed=args.Length>3?int.Parse(args[3]):0;
var root=args[1];
switch(args[2]){
    case "L":
'''+'\n'.join(disp['L'])+'''
        break;
    default:
'''+'\n'.join(disp['S'])+'''
        break;
}
''')
open(D+'/Rows.cs','w').write('''using Seamless.Database;
using Seamless.Execution;
namespace UpdatedRows;
'''+'\n'.join(types)+'''
internal static partial class DatabaseGenerator;
public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
'''+'\n'.join(tables)+'''
}
''')
open(D+'/Measure.cs','w').write('''using System.Diagnostics;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
namespace UpdatedRows;
internal static class Measure{
    internal static string Label="";
    internal static int Seed;
    private static readonly JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static string Text(int seed,int length)=>new((char)('a'+(uint)seed%26),length);
    private delegate byte[] Reducer(byte[] value,ReadOnlySpan<byte> next);
    /// 製品の退避の処理そのものを呼ぶ。変更前には無いので、丸ごとになる
    private static readonly Reducer? Reduce=(Reducer?)typeof(HistoryStore).GetMethod("Reduce",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)?.CreateDelegate(typeof(Reducer));
    internal static async Task Run<T>(string root,string type,int n,Func<int,T> make,Func<Database.TypedTransaction,Table<int,T>> table,(string Name,Func<T,int,T> Next)[] cases)where T:struct,global::Seamless.Collections.IRecord<int>{
        foreach(var (_,warm) in cases){await Trial(root,4000,make,table,warm);}
        var random=new Random(Seed*97+n);
        foreach(var (name,next) in cases.OrderBy(_=>random.Next()).ToArray()){
            var result=await Trial(root,4000,make,table,next);
            Console.WriteLine(JsonSerializer.Serialize(new{type,n,name,mode=Label,round=Seed,result},Json));
        }
    }
    private static async Task<System.Collections.Generic.Dictionary<string,double>> Trial<T>(string root,int count,Func<int,T> make,Func<Database.TypedTransaction,Table<int,T>> table,Func<T,int,T> next)where T:struct,global::Seamless.Collections.IRecord<int>{
        if(Directory.Exists(root)){Directory.Delete(root,true);}
        Directory.CreateDirectory(root);
        var options=new DatabaseContainerOptions{
            TransactionConcurrency=TransactionConcurrencyMode.Optimistic,StorageMode=DatabaseStorageMode.Storage,StorageDirectory=Path.Combine(root,"database"),TemporaryDirectory=Path.Combine(root,"temporary"),
            ManagedMemoryLimitBytes=2L<<30,TransactionMemoryLimit=512L<<20,MaximumQueryWorkers=1,
            TransactionHistory=new(){MaxRetainedMemoryBytes=1L<<30,MaxRetainedStorageBytes=2L<<30,MaxMetadataBytes=128L<<20,MaintenanceReserveMemoryBytes=4L<<20,MaintenanceReserveStorageBytes=4L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(30)},
        };
        var result=new System.Collections.Generic.Dictionary<string,double>();
        var rows=Enumerable.Range(0,count).Select(make).ToArray();
        {
            var before=make(1);var after=next(before,2);
            var old=global::Seamless.Collections.Serializers.Auto<T>.Serialize(ref before).ToArray();
            var value=new byte[17+old.Length];old.CopyTo(value.AsSpan(17));
            var created=global::Seamless.Collections.Serializers.Auto<T>.Serialize(ref after).ToArray();
            result["row"]=old.Length;
            result["kept"]=Reduce is null?old.Length:Reduce(value,created).Length-17;
        }
        var singles=Math.Min(200,count/2);
        using(var db=new Database(options)){
            foreach(var part in rows.Chunk(1000)){
                await using var tx=await db.BeginTransactionAsync();
                table(tx).InsertRange(part);
                await tx.CommitAsync();
            }
            await db.CheckpointTransactionsAsync();
            await using var reader=await Task.Run(async()=>await db.BeginReadOnlyTransactionAsync());
            _=table(reader).Count();
            Collect();
            var memory=db.ResourceUsage.MemoryBytes;
            var times=new List<double>();
            for(var id=0;id<singles;id++){times.Add(await Update([id]));}
            times.Sort();
            result["single"]=times[singles/2];
            var commits=new List<double>();
            foreach(var part in Enumerable.Range(singles,count-singles).Chunk(1000)){commits.Add(await Update(part)*1000/part.Length);}
            commits.Sort();
            result["bulk"]=commits[commits.Count/2];
            Collect();
            result["memory"]=(double)(db.ResourceUsage.MemoryBytes-memory)/count;
            var view=table(reader);
            foreach(var row in view){if(!row.Equals(make(((global::Seamless.Collections.IRecord<int>)row).Key))){throw new InvalidDataException("古い行が違う");}}
            result["scan.old"]=Scan(view);
            await using var current=await db.BeginReadOnlyTransactionAsync();
            foreach(var row in table(current)){if(!row.Equals(rows[((global::Seamless.Collections.IRecord<int>)row).Key])){throw new InvalidDataException("今の行が違う");}}
            result["scan.current"]=Scan(table(current));
            async Task<double> Update(int[] ids){
                foreach(var id in ids){rows[id]=next(rows[id],2);}
                await using var tx=await db.BeginTransactionAsync();
                var target=(TransactionCollection<int,T>)table(tx);
                if(target.UpdateRange(ids,row=>rows[((global::Seamless.Collections.IRecord<int>)row).Key])!=ids.Length){throw new InvalidDataException("件数が違う");}
                var staged=Stopwatch.GetTimestamp();
                await tx.CommitAsync();
                return Stopwatch.GetElapsedTime(staged).TotalMilliseconds;
            }
        }
        Directory.Delete(root,true);
        return result;
        double Scan(Table<int,T> source){
            var scans=new List<double>();
            for(var turn=0;turn<5;turn++){
                var begin=Stopwatch.GetTimestamp();
                var number=0;
                foreach(var row in source){number++;}
                scans.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                if(number!=count){throw new InvalidDataException();}
            }
            scans.Sort();
            return scans[2];
        }
    }
    private static void Collect(){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();}
}
''')

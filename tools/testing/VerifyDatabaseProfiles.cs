#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property UseSharedCompilation=false
#:property EnableDefaultContentItems=false
#:property EnableDefaultEmbeddedResourceItems=false
#:property StaticWebAssetsEnabled=false
// dotnet run --file tools/testing/VerifyDatabaseProfiles.cs -- <RELサンプルの開発ルート絶対パス> <新規の証跡ディレクトリ絶対パス>
// ビルド済みの16組だけを検査する。DB・依存DLLは各組の出力から読み、公開中のサーバーには接続しない。
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
if(args.Length!=2||!args.All(Path.IsPathFullyQualified)){throw new ArgumentException("開発ルートと新規の証跡ディレクトリを絶対パスで指定してください。");}
if(Debugger.IsAttached){throw new InvalidOperationException("デバッガーを外して実行してください。");}
var root=Path.GetFullPath(args[0]);
var output=Path.GetFullPath(args[1]);
if(Directory.Exists(output)){throw new IOException("既存の証跡は上書きできません。");}
Directory.CreateDirectory(output);
var settings=new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
var opcodes=typeof(OpCodes).GetFields().Select(field=>(OpCode)field.GetValue(null)!).ToDictionary(code=>unchecked((ushort)code.Value));
var environment=new[]{"DOTNET_TieredCompilation","DOTNET_TieredPGO","DOTNET_ReadyToRun","COMPlus_TieredCompilation","COMPlus_TieredPGO","COMPlus_ReadyToRun"}.ToDictionary(key=>key,Environment.GetEnvironmentVariable);
File.WriteAllText(Path.Combine(output,"runtime.json"),JsonSerializer.Serialize(new{Environment.Version,Environment.ProcessorCount,environment},settings));
Dictionary<string,string>? baseline=null;
Dictionary<string,string>? inputs=null;
foreach(var flavor in new[]{"Debug","Release"}){
    for(var level=0;level<=3;level++){
        foreach(var compiler in new[]{"Off","On"}){
            var configuration=$"{flavor}-O{level}";
            var profile=$"{configuration}-{compiler}";
            Console.WriteLine(profile+" を検査中");
            var directory=Path.Combine(root,"Server","bin",configuration,compiler,"net10.0","Database");
            var path=Path.Combine(directory,"Seamless.UserDatabase.dll");
            var context=new ProfileAssemblies(directory);
            try{
                var assembly=context.LoadFromAssemblyPath(path);
                Check(assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration==configuration,profile+" の構成");
                Check(assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled==(compiler=="Off"),profile+" の C# 最適化");
                var generated=new Dictionary<string,string>();
                var sources=CheckSources(path,Path.Combine(root,"Server","Database"),generated,out var compilation);
                var optimized=compilation["optimization"] switch{
                    "debug" or "debug-plus"=>false,
                    "release" or "release-debug-plus"=>true,
                    var other=>throw new InvalidDataException("未知の C# 最適化設定 "+other)
                };
                Check(optimized==(compiler=="On"),profile+" の PDB に記録された C# 最適化");
                var defines=compilation["define"].Split(',');
                Check(defines.Contains("DEBUG")==(flavor=="Debug")&&defines.Contains(configuration.ToUpperInvariant().Replace('-','_')),profile+" の条件付きコンパイル");
                inputs??=sources;
                Check(inputs.Count==sources.Count&&inputs.All(pair=>sources.GetValueOrDefault(pair.Key)==pair.Value),profile+" の定義が Debug-O0-Off と異なります。");
                var routes=new Dictionary<string,string>();
                var samples=new Dictionary<string,object>();
                var result=Run(assembly,level,routes,samples);
                var evidence=new{configuration,compiler,compilation,sources,generated,assembly.ManifestModule.ModuleVersionId,sha256=Hash(File.ReadAllBytes(path)),routes,samples,
                    results=result.ToDictionary(item=>item.Key,item=>JsonNode.Parse(item.Value))};
                File.WriteAllText(Path.Combine(output,profile+".json"),JsonSerializer.Serialize(evidence,settings));
                baseline??=result;
                foreach(var key in baseline.Keys.Union(result.Keys)){
                    Check(baseline.GetValueOrDefault(key)==result.GetValueOrDefault(key),profile+" の実行結果が Debug-O0-Off と不一致 "+key);
                }
                Console.WriteLine($"{profile} 経路 {routes.Count} 件、結果 {result.Count} 件一致 {Hash(JsonSerializer.SerializeToUtf8Bytes(result))}");
            }finally{
                context.Unload();
            }
        }
    }
}
static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
static void Check(bool ok,string name){
    if(!ok){throw new InvalidDataException(name);}
}
static Dictionary<string,string> CheckSources(string path,string root,Dictionary<string,string> generated,out Dictionary<string,string> compilation){
    using var pe=new PEReader(File.OpenRead(path));
    using var pdb=MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(path,".pdb")));
    var symbols=pdb.GetMetadataReader();
    var id=new BlobContentId(symbols.DebugMetadataHeader!.Id);
    var entry=pe.ReadDebugDirectory().Single(item=>item.Type==DebugDirectoryEntryType.CodeView);
    Check(pe.ReadCodeViewDebugDirectoryData(entry).Guid==id.Guid&&entry.Stamp==id.Stamp,path+" の DLL と PDB が一致しません。");
    var options=symbols.CustomDebugInformation.Select(symbols.GetCustomDebugInformation)
        .Single(item=>symbols.GetGuid(item.Kind)==new Guid("b5feec05-8cd0-4a83-96da-466284bb4bd8"));
    var parts=Encoding.UTF8.GetString(symbols.GetBlobBytes(options.Value)).Split('\0');
    compilation=new Dictionary<string,string>();
    for(var i=0;i+1<parts.Length;i+=2){compilation.Add(parts[i],parts[i+1]);}
    var input=Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
        .Where(file=>Path.GetExtension(file) is ".cs" or ".rel")
        .ToDictionary(file=>file,file=>Hash(File.ReadAllBytes(file)),StringComparer.OrdinalIgnoreCase);
    var sources=new Dictionary<string,string>();
    foreach(var handle in symbols.Documents){
        var document=symbols.GetDocument(handle);
        var file=symbols.GetString(document.Name);
        var hash=Convert.ToHexString(symbols.GetBlobBytes(document.Hash));
        if(!file.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)){
            if(file.EndsWith(".g.cs",StringComparison.Ordinal)){generated.Add(file,hash);}
            continue;
        }
        Check(input.Remove(file,out var expected)&&hash==expected,file+" のソースが一致しません。");
        sources.Add(Path.GetRelativePath(root,file),hash);
    }
    Check(input.Count==0&&sources.ContainsKey("見本.rel"),"PDB に記録されていないソース "+string.Join(",",input.Keys));
    return sources;
}
// 設定名や比較用 API から段階を推測せず、通常入口に登録されたデリゲートとその IL の呼び出し先をたどる。
IEnumerable<MethodBase> Calls(MethodBase method){
    var il=method.GetMethodBody()!.GetILAsByteArray()!;
    for(var pos=0;pos<il.Length;){
        int value=il[pos++];
        if(value==0xfe){value=0xfe00|il[pos++];}
        var opcode=opcodes[(ushort)value];
        if(opcode==OpCodes.Call||opcode==OpCodes.Ldftn){
            yield return method.Module.ResolveMethod(BitConverter.ToInt32(il,pos))!;
        }
        pos+=opcode.OperandType switch{
            OperandType.InlineNone=>0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar=>1,
            OperandType.InlineVar=>2,
            OperandType.InlineI8 or OperandType.InlineR=>8,
            OperandType.InlineSwitch=>4+4*BitConverter.ToInt32(il,pos),
            _=>4
        };
    }
}
string Route(string name,object query,int level){
    var method=((Delegate)query.GetType().GetField("execute",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(query)!).Method;
    var next=Calls(method).Single(called=>called.DeclaringType==method.DeclaringType);
    var target=level switch{0=>"Read",1 or 2=>"Selected",3=>"Final",_=>throw new ArgumentOutOfRangeException(nameof(level))};
    Check(next.Name==target+method.Name,"通常入口 "+method.Name+" → "+next.Name);
    var steps=new List<string>{method.Name,next.Name};
    // 税込価格は乗算だけの値関数。変換対象がないので宣言を呼び、最終 FLinq 本体ありとは数えない。
    var scalar=name=="税込価格";
    if(level==3&&scalar){
        var read=Calls(next).Single(called=>called.Module==method.Module);
        Check(read.Name=="Read"+method.Name,read.Name+" の値関数の実装が異なります。");
        steps.Add(read.Name);
    }else if(level!=0){
        var prefix=level switch{1=>"BindLogical",2=>"BindPipeline",_=>"Optimize"};
        var stage=Calls(next).Single(called=>called.Name==prefix+method.Name);
        steps.Add(stage.Name);
        var body=Calls(stage).Single(called=>called.Module==method.Module);
        if(level is 1 or 2){
            body=Calls(body).Single(called=>called.Module==method.Module);
            var expected=prefix[4..];
            if(scalar){expected="Read";}
            Check(body.Name==expected+method.Name,body.Name+" の中間段階が異なります。");
        }else{
            Check(body.Name=="Read",body.Name+" の最終実装がありません。");
        }
        steps.Add(body.DeclaringType!.Name+"."+body.Name);
    }
    return string.Join(" → ",steps);
}
Dictionary<string,string> Run(Assembly assembly,int level,Dictionary<string,string> routes,Dictionary<string,object> samples){
    var container=assembly.GetType("RELサンプル.Database",true)!;
    var library=container.BaseType!.Assembly;
    var options=Activator.CreateInstance(library.GetType("Seamless.Database.DatabaseContainerOptions",true)!)!;
    foreach(var (name,size) in new[]{("IndexSize",128L),("PageSize",4096L),("SegmentSize",1L<<20),("MemorySize",1L<<20)}){
        options.GetType().GetProperty(name)!.SetValue(options,size);
    }
    options.GetType().GetProperty("TemporaryDirectory")!.SetValue(options,output);
    // 管理 DB は NativeRuntime と同じレコード形式を使う。MemoryPack の登録を要求しない。
    var format=options.GetType().GetProperty("RecordSerialization")!;
    format.SetValue(options,Enum.Parse(format.PropertyType,"CanonicalV1"));
    using dynamic db=Activator.CreateInstance(container,options)!;
    var queries=((IEnumerable)db.Queries).Cast<dynamic>().ToDictionary(item=>(string)item.Name);
    Check(queries.Count==23,"REL サンプルの公開定義数が異なります。");
    foreach(var (name,query) in queries){routes.Add(name,Route(name,(object)query,level));}
    var result=new Dictionary<string,string>();
    string Serialize(object? value){
        if(value is IEnumerable rows and not string){
            // サンプルの戻り値は集合で、列挙順は契約に含まれない。重複を残し、全行を比較する。
            var serialized=rows.Cast<object>().Select(row=>JsonSerializer.Serialize(row,settings)).Order(StringComparer.Ordinal);
            return "["+string.Join(",",serialized)+"]";
        }
        return JsonSerializer.Serialize(value,settings);
    }
    string Execute(string name,params object?[] arguments){
        using dynamic response=queries[name].Execute(db,arguments);
        return Serialize((object?)response.Value);
    }
    // 初期データを一度全件実行した後、JSON 変換を含めずに列挙完了までの時間と同一スレッドの割当量を記録する。
    void Measure(string name,object?[] arguments){
        var query=queries[name];
        const int iterations=3;
        var elapsedUs=new double[iterations];
        var allocatedBytes=new long[iterations];
        string? resultType=null;
        var count=0;
        for(var round=-1;round<iterations;round++){
            var allocated=GC.GetAllocatedBytesForCurrentThread();
            var start=Stopwatch.GetTimestamp();
            using(dynamic response=query.Execute(db,arguments)){
                object? value=response.Value;
                resultType=value?.GetType().FullName;
                count=1;
                if(value is IEnumerable rows and not string){
                    count=0;
                    foreach(var row in rows){count++;}
                }
            }
            if(round>=0){
                elapsedUs[round]=Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                allocatedBytes[round]=GC.GetAllocatedBytesForCurrentThread()-allocated;
            }
        }
        samples.Add(name,new{resultType,count,elapsedUs,allocatedBytes});
    }
    void Capture(string phase){
        foreach(var table in new[]{"商品","顧客","注文","注文明細","部品構成"}){
            var data=container.GetProperty(table)!.GetValue(db);
            result.Add(phase+"/表/"+table,Serialize((object)data));
        }
        foreach(var name in queries.Keys){
            object?[] arguments=name switch{"顧客の注文"=>[1],"税込価格"=>[12m],_=>[]};
            result.Add(phase+"/"+name,Execute(name,arguments));
            if(phase=="初期"){Measure(name,arguments);}
        }
    }
    void Expect<T>(string name,Action invoke) where T:Exception{
        try{invoke();}catch(T error){result.Add(name,JsonSerializer.Serialize(error.GetType().FullName));return;}
        throw new InvalidDataException(name+" で例外が発生しませんでした。");
    }
    Capture("空");
    Check(result["空/在庫切れ商品"]=="[]","初回の空入力");
    db.Published((dynamic)Activator.CreateInstance(library.GetType("Seamless.Database.DatabasePublishContext",true)!,0L,CancellationToken.None)!);
    Capture("初期");
    var first=JsonNode.Parse(result["初期/在庫切れ商品"])!.AsArray().Single()!;
    Check((int)first["商品ID"]! ==2&&(string)first["名前"]! =="みかん"&&(int)first["在庫数"]! ==0,"初期データの在庫切れ商品");
    Check(JsonNode.Parse(result["初期/含まれる部品"])!.AsArray().Count==7&&JsonNode.Parse(result["初期/商品の種類"])![0]!["件数"]!.GetValue<int>()==3,"再帰・重複排除");
    Check(JsonNode.Parse(result["初期/税込価格"])!.GetValue<decimal>()==13.2m,"スカラー関数");
    foreach(var id in new[]{int.MinValue,0,int.MaxValue}){
        var rows=Execute("顧客の注文",id);
        Check(rows=="[]","境界の顧客 ID");
        result.Add("顧客/"+id,rows);
    }
    Expect<OverflowException>("桁あふれ",()=>Execute("税込価格",decimal.MaxValue));
    Expect<ArgumentException>("引数不足",()=>Execute("顧客の注文"));
    Expect<OperationCanceledException>("取消",()=>{using var reader=db.BeginRead(new CancellationToken(true));});
    var product=assembly.GetType("RELサンプル.Relations.商品",true)!;
    var key=assembly.GetType("RELサンプル.Keys.商品",true)!;
    dynamic Append(dynamic relation,int id,string name){
        var rows=Array.CreateInstance(product,1);
        rows.SetValue(Activator.CreateInstance(product,Activator.CreateInstance(key,id),name,10,0),0);
        return relation.Union((dynamic)rows);
    }
    try{
        db.商品=Append(db.商品,2,"衝突");
        throw new InvalidDataException("主キーの重複を受け入れました。");
    }catch(InvalidOperationException error) when(error.GetType().FullName=="Seamless.Database.PrimaryKeyViolationException"){
        result.Add("主キー違反",JsonSerializer.Serialize(error.GetType().FullName));
    }
    void Unchanged(string operation){
        Check(Serialize((object)db.商品)==result["初期/表/商品"]&&Execute("在庫金額一覧")==result["初期/在庫金額一覧"],operation+"後の全行");
    }
    Unchanged("制約違反");
    using(dynamic tx=db.BeginTransaction()){
        tx.商品=Append(tx.商品,4,"追加");
        Expect<OperationCanceledException>("確定の取消",()=>tx.CommitAsync(new CancellationToken(true)).AsTask().GetAwaiter().GetResult());
    }
    Unchanged("確定の取消");
    using(dynamic tx=db.BeginTransaction()){
        tx.商品=Append(tx.商品,4,"追加");
        Check(tx.商品.Count==4,"取引内で追加した行");
        tx.Rollback();
    }
    Unchanged("ロールバック");
    using(dynamic tx=db.BeginTransaction()){
        tx.商品=Append(tx.商品,4,"追加");
        tx.Commit();
    }
    db.商品=Append(db.商品,4,"追加");
    Check(db.商品.Count==4,"同一行の重複排除");
    Capture("更新");
    Check(JsonNode.Parse(result["更新/在庫切れ商品"])!.AsArray().Count==2,"確定後の更新結果");
    return result;
}
sealed class ProfileAssemblies(string directory):AssemblyLoadContext(isCollectible:true){
    protected override Assembly? Load(AssemblyName name){
        var file=Path.Combine(directory,name.Name+".dll");
        if(File.Exists(file)){return this.LoadFromAssemblyPath(file);}
        return null;
    }
}

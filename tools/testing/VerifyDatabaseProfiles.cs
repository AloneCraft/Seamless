#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property UseSharedCompilation=false
#:property EnableDefaultContentItems=false
#:property EnableDefaultEmbeddedResourceItems=false
#:property StaticWebAssetsEnabled=false
// dotnet run --file tools/testing/VerifyDatabaseProfiles.cs -- <RELサンプルの開発ルート絶対パス> <新規の証跡ディレクトリ絶対パス>
// Invoke-DatabaseProfiles.ps1 は --solution で Server と Client も検査する。
// DB・依存 DLL は各組の出力から読み、公開中のサーバーには接続しない。
using System.Collections;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
string? selected=null;
if(args is [..,"--profile",var name]){
    selected=name;
    args=args[..^2];
}
var ordered=args is [..,"--ordered"];
if(ordered){args=args[..^1];}
var defaultsOnly=args is [_,_,"--solution",_,"--defaults-only"];
var measure=args is [_,_,"--solution",_,"--measure"];
if(defaultsOnly||measure){args=args[..^1];}
if(args is not ([_,_] or [_,_,"--solution",_])||!args.Take(2).All(Path.IsPathFullyQualified)){
    throw new ArgumentException("開発ルートと新規の証跡ディレクトリを絶対パスで指定してください。");
}
if(Debugger.IsAttached){throw new InvalidOperationException("デバッガーを外して実行してください。");}
var root=Path.GetFullPath(args[0]);
var output=Path.GetFullPath(args[1]);
var settings=new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
var opcodes=typeof(OpCodes).GetFields().Select(field=>(OpCode)field.GetValue(null)!).ToDictionary(code=>unchecked((ushort)code.Value));
if(selected is null){
    if(Directory.Exists(output)){throw new IOException("既存の証跡は上書きできません。");}
    Directory.CreateDirectory(output);
    var environment=new[]{"DOTNET_TieredCompilation","DOTNET_TieredPGO","DOTNET_ReadyToRun","COMPlus_TieredCompilation","COMPlus_TieredPGO","COMPlus_ReadyToRun"}.ToDictionary(key=>key,Environment.GetEnvironmentVariable);
    File.WriteAllText(Path.Combine(output,"runtime.json"),JsonSerializer.Serialize(new{Environment.Version,Environment.ProcessorCount,
        Debugger.IsAttached,Stopwatch.Frequency,System.Runtime.GCSettings.IsServerGC,environment},settings));
}
JsonNode? baseline=null;
var identities=new HashSet<string>();
string[] modes=["Off","On"];
var reference="Debug-O0-Off";
if(defaultsOnly){
    modes=["Default"];
    reference="Debug-O0-Default";
}else if(measure){
    modes=["On"];
    reference="Release-O0-On";
}
foreach(var flavor in new[]{"Debug","Release"}){
    if(measure&&flavor!="Release"){continue;}
    for(var level=0;level<=3;level++){
        var configuration=$"{flavor}-O{level}";
        if(defaultsOnly&&configuration is not ("Debug-O0" or "Release-O3")){continue;}
        foreach(var compiler in modes){
            var profile=$"{configuration}-{compiler}";
            var file=Path.Combine(output,profile+".json");
            if(selected is not null){
                if(selected!=profile){continue;}
                var evidence=InspectProfile(configuration,level,compiler);
                using var stream=new FileStream(file,FileMode.CreateNew);
                JsonSerializer.Serialize(stream,evidence,settings);
                return;
            }
            // 同じ名前の型が複数の構成から動的バインダーとシリアライザーに蓄積するのを防ぐ。
            Console.WriteLine(profile+" を検査中");
            var launch=new ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
            launch.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            foreach(var argument in args){launch.ArgumentList.Add(argument);}
            if(defaultsOnly){launch.ArgumentList.Add("--defaults-only");}
            if(measure){launch.ArgumentList.Add("--measure");}
            if(ordered){launch.ArgumentList.Add("--ordered");}
            launch.ArgumentList.Add("--profile");
            launch.ArgumentList.Add(profile);
            using var worker=Process.Start(launch)!;
            worker.WaitForExit();
            Check(worker.ExitCode==0,profile+" の実行に失敗しました。");
            var current=JsonNode.Parse(File.ReadAllText(file))!;
            baseline??=current;
            Check(JsonNode.DeepEquals(baseline["sources"],current["sources"]),profile+" の定義が "+reference+" と異なります。");
            foreach(var (project,app) in current["applications"]!.AsObject()){
                Check(JsonNode.DeepEquals(baseline["applications"]![project]!["inputs"],app!["inputs"]),profile+" の "+project+" の入力が異なります。");
                CheckIdentity(project,app!);
            }
            CheckIdentity("Database",current);
            void CheckIdentity(string project,JsonNode image){
                Check(identities.Add((string)image["sha256"]!)&&identities.Add((string)image["ModuleVersionId"]!),profile+" の "+project+" の DLL が重複しています。");
            }
            var results=current["results"]!.AsObject();
            foreach(var key in baseline["results"]!.AsObject().Select(pair=>pair.Key).Union(results.Select(pair=>pair.Key))){
                Check(JsonNode.DeepEquals(baseline["results"]![key],results[key]),profile+" の実行結果が "+reference+" と不一致 "+key);
            }
            Console.WriteLine($"{profile} 経路 {current["routes"]!.AsObject().Count} 件、結果 {results.Count} 件一致 {current["resultHash"]}");
        }
    }
}
if(selected is not null){throw new ArgumentException("検査できない構成 "+selected);}
object InspectProfile(string configuration,int level,string compiler){
    var server=Path.Combine(root,"Server","bin",configuration,compiler,"net10.0");
    var directory=Path.Combine(server,"Database");
    var path=Path.Combine(directory,"Seamless.UserDatabase.dll");
    var context=new ProfileAssemblies(directory);
    var assembly=context.LoadFromAssemblyPath(path);
    var generated=new Dictionary<string,string>();
    var sources=CheckSources(path,Path.Combine(root,"Server","Database"),generated,out var compilation);
    var metadata=CheckProfile(assembly,configuration,compiler,compilation);
    string? generatedSources=null;
    if(measure){
        generatedSources=Directory.CreateDirectory(Path.Combine(output,configuration+"-"+compiler+"-sources")).FullName;
        foreach(var file in generated.Keys){
            File.Copy(file,Path.Combine(generatedSources,Path.GetFileName(file)));
        }
    }
    var applications=new Dictionary<string,object>();
    if(args is [_,_,"--solution",var version]){
        foreach(var project in new[]{"Server","Client"}){
            var app=Path.Combine(root,project,"bin",configuration,compiler,"net10.0","Seamless.User"+project+".dll");
            var executable=context.LoadFromAssemblyPath(app);
            var appGenerated=new Dictionary<string,string>();
            var inputs=CheckSources(app,Path.Combine(root,project),appGenerated,out var options,application:true);
            var appMetadata=CheckProfile(executable,configuration,compiler,options);
            Check(executable.EntryPoint is not null,app+" の起動処理がありません。");
            Check(!executable.GetReferencedAssemblies().Any(item=>item.Name=="Seamless.UserDatabase"),app+" が DB 本体に実行時依存しています。");
            if(project=="Client"){Check(executable.GetType("Seamless.Generated.DatabaseClient") is not null,app+" の型付き API がありません。");}
            var dependencies=JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(app,".deps.json")))!;
            Check(dependencies["libraries"]!["Seamless/"+version] is not null,app+" のパッケージ版が異なります。");
            applications.Add(project,new{executable.ManifestModule.ModuleVersionId,sha256=Hash(File.ReadAllBytes(app)),options,metadata=appMetadata,inputs,generated=appGenerated});
        }
    }
    var routes=new Dictionary<string,string>();
    var samples=new Dictionary<string,object>();
    var locations=new Dictionary<string,object>();
    var result=Run(assembly,level,routes,samples,locations);
    Check(!Debugger.IsAttached,"測定中にデバッガーが接続されました。");
    return new{configuration,compiler,compilation,metadata,sources,generated,generatedSources,applications,assembly.ManifestModule.ModuleVersionId,
        sha256=Hash(File.ReadAllBytes(path)),routes,locations,samples,resultHash=Hash(JsonSerializer.SerializeToUtf8Bytes(result)),
        results=result.ToDictionary(item=>item.Key,item=>JsonNode.Parse(item.Value))};
}
static Dictionary<string,string?> CheckProfile(Assembly assembly,string configuration,string compiler,Dictionary<string,string> compilation){
    var profile=assembly.GetName().Name+" "+configuration+"-"+compiler;
    Check(assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration==configuration,profile+" の構成");
    var metadata=assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(item=>item.Key is "SeamlessCompilerOptimization" or "SeamlessOptimizationLevel")
        .ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);
    Check(metadata.GetValueOrDefault("SeamlessOptimizationLevel")==configuration[^1..],profile+" の DLL の DB 最適化段階");
    Check(metadata.GetValueOrDefault("SeamlessCompilerOptimization")==compiler,profile+" の DLL の C# 最適化設定");
    var expected=compiler=="On"||compiler=="Default"&&configuration.StartsWith("Release-",StringComparison.Ordinal);
    Check(assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled==!expected,profile+" の C# 最適化");
    // C# の既定の Debug では PDB の optimization キーが省略される。DLL の属性も上で独立に検査する。
    var optimized=compilation.GetValueOrDefault("optimization") switch{
        null or "debug" or "debug-plus"=>false,
        "release" or "release-debug-plus"=>true,
        var other=>throw new InvalidDataException("未知の C# 最適化設定 "+other)
    };
    Check(optimized==expected,profile+" の PDB に記録された C# 最適化");
    var defines=compilation["define"].Split(',');
    Check(defines.Contains("DEBUG")==configuration.StartsWith("Debug-",StringComparison.Ordinal)&&defines.Contains("TRACE"),profile+" の条件付きコンパイル");
    Check(!defines.Any(name=>name is "DEBUG_O0" or "DEBUG_O1" or "DEBUG_O2" or "DEBUG_O3" or "RELEASE_O0" or "RELEASE_O1" or "RELEASE_O2" or "RELEASE_O3"),
        profile+" の DB 最適化段階が暗黙のコンパイル条件に含まれています。");
    return metadata;
}
static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
static void Check(bool ok,string name){
    if(!ok){throw new InvalidDataException(name);}
}
static Dictionary<string,string> CheckSources(string path,string root,Dictionary<string,string> generated,out Dictionary<string,string> compilation,bool application=false){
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
    var search=SearchOption.AllDirectories;
    if(application){search=SearchOption.TopDirectoryOnly;}
    var input=Directory.EnumerateFiles(root,"*",search)
        .Where(file=>Path.GetExtension(file) is ".cs" or ".rel")
        .ToDictionary(file=>file,file=>Hash(File.ReadAllBytes(file)),StringComparer.OrdinalIgnoreCase);
    var sources=new Dictionary<string,string>();
    foreach(var handle in symbols.Documents){
        var document=symbols.GetDocument(handle);
        var file=symbols.GetString(document.Name);
        var hash=Convert.ToHexString(symbols.GetBlobBytes(document.Hash));
        if(application&&file.StartsWith(Path.Combine(root,"Database")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)){
            throw new InvalidDataException("アプリに DB 定義が混入しています。 "+file);
        }
        if(!file.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||application&&!input.ContainsKey(file)){
            if(file.EndsWith(".g.cs",StringComparison.Ordinal)){
                // 生成器の初期化ソースと通常の生成コードで、PDB が指定するチェックサムの方式は異なる。
                var bytes=File.ReadAllBytes(file);
                var checksum=symbols.GetGuid(document.HashAlgorithm).ToString() switch{
                    "8829d00f-11b8-4213-878b-770e8597ac16"=>Hash(bytes),
                    "ff1816ec-aa5e-4d10-87f7-6f4963833460"=>Convert.ToHexString(SHA1.HashData(bytes)),
                    var algorithm=>throw new InvalidDataException(file+" の未知のソースチェックサム "+algorithm)
                };
                Check(hash==checksum,file+" の生成 C# と PDB が一致しません。");
                var text=Encoding.UTF8.GetString(bytes);
                Check(!text.Contains("\r\n",StringComparison.Ordinal)||!text.Replace("\r\n","",StringComparison.Ordinal).Contains('\n'),file+" の改行が混在しています。");
                generated.Add(file,hash);
            }
            continue;
        }
        Check(input.Remove(file,out var expected)&&hash==expected,file+" のソースが一致しません。");
        sources.Add(Path.GetRelativePath(root,file),hash);
    }
    var required="見本.rel";
    if(application){required="Program.cs";}
    Check(input.Count==0&&sources.ContainsKey(required),"PDB に記録されていないソース "+string.Join(",",input.Keys));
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
static bool IsOrderedQuery(string name)=>name is "商品番号の降順" or "明細順の商品番号";
string Route(string name,object query,int level,MetadataReader symbols,Dictionary<string,object> locations){
    var method=((Delegate)query.GetType().GetField("execute",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(query)!).Method;
    var next=Calls(method).Single(called=>called.DeclaringType==method.DeclaringType);
    var target=level switch{0=>"Read",1 or 2=>"Selected",3=>"Final",_=>throw new ArgumentOutOfRangeException(nameof(level))};
    Check(next.Name==target+method.Name,"通常入口 "+method.Name+" → "+next.Name);
    var steps=new List<string>{method.Name,next.Name};
    // 税込価格は乗算だけの値関数。変換対象がないので宣言を呼び、最終 FLinq 本体ありとは数えない。
    var scalar=name=="税込価格";
    MethodBase entry;
    MethodBase? finalBody=null;
    if(level==0){
        entry=Calls(next).Single(called=>called.Module==method.Module);
    }else if(level==3&&scalar){
        var read=Calls(next).Single(called=>called.Module==method.Module);
        Check(read.Name=="Read"+method.Name,read.Name+" の値関数の実装が異なります。");
        steps.Add(read.Name);
        entry=Calls(read).Single(called=>called.Module==method.Module);
    }else{
        var prefix=level switch{1=>"BindLogical",2=>"BindPipeline",_=>"Optimize"};
        var stage=Calls(next).Single(called=>called.Name==prefix+method.Name);
        steps.Add(stage.Name);
        var body=Calls(stage).Single(called=>called.Module==method.Module);
        if(level is 1 or 2){
            body=Calls(body).Single(called=>called.Module==method.Module);
            var expected=prefix[4..];
            if(scalar){expected="Read";}
            Check(body.Name==expected+method.Name,body.Name+" の中間段階が異なります。");
            entry=body;
            if(scalar){entry=Calls(body).Single(called=>called.Module==method.Module);}
        }else{
            Check(body.Name=="Read",body.Name+" の最終実装がありません。");
            entry=stage;
            finalBody=body;
        }
        steps.Add(body.DeclaringType!.Name+"."+body.Name);
    }
    var csharp=IsOrderedQuery(name);
    var points=Points(entry,csharp?".cs":".rel").ToArray();
    Check(points.Length!=0&&File.Exists(points[0].File),name+" の入口のソースを追えません。");
    if(!csharp||level==0){
        Check(File.ReadLines(points[0].File).ElementAt(points[0].Line-1).Contains(name,StringComparison.Ordinal),name+" の宣言を追えません。");
    }
    if(!csharp&&level!=0&&!scalar){
        Check(points.Length==1&&points[0].Column==1,name+" の展開後の入口は REL 宣言行の先頭に1つ必要です。");
    }
    object? implementation=null;
    if(finalBody is not null){
        var body=Points(finalBody,".g.cs").First(point=>point.Column==1);
        Check(File.Exists(body.File),name+" の最終 C# ファイルが見つかりません。");
        implementation=new{body.File,body.Line,body.Column};
    }
    locations.Add(name,new{entry.Name,points[0].File,points[0].Line,points[0].Column,implementation});
    return string.Join(" → ",steps);
    IEnumerable<(string File,int Line,int Column)> Points(MethodBase target,string extension){
        var handle=(MethodDefinitionHandle)MetadataTokens.Handle(target.MetadataToken);
        foreach(var point in symbols.GetMethodDebugInformation(handle).GetSequencePoints()){
            if(point.IsHidden){continue;}
            var path=symbols.GetString(symbols.GetDocument(point.Document).Name);
            if(path.EndsWith(extension,StringComparison.OrdinalIgnoreCase)){yield return(path,point.StartLine,point.StartColumn);}
        }
    }
}
Dictionary<string,string> Run(Assembly assembly,int level,Dictionary<string,string> routes,Dictionary<string,object> samples,Dictionary<string,object> locations){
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
    Check(queries.Count==(ordered?25:23)&&queries.Keys.Count(IsOrderedQuery)==(ordered?2:0),"REL サンプルの公開定義数が異なります。");
    using var pdb=MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(assembly.Location,".pdb")));
    var symbols=pdb.GetMetadataReader();
    foreach(var (name,query) in queries){routes.Add(name,Route(name,(object)query,level,symbols,locations));}
    var result=new Dictionary<string,string>();
    string Serialize(object? value){
        if(value is IEnumerable rows and not string){
            // 集合の列挙順は契約に含まれない。重複を残し、全行を比較する。
            var serialized=rows.Cast<object>().Select(row=>JsonSerializer.Serialize(row,settings)).Order(StringComparer.Ordinal);
            return "["+string.Join(",",serialized)+"]";
        }
        return JsonSerializer.Serialize(value,settings);
    }
    string Execute(string name,params object?[] arguments){
        using dynamic response=queries[name].Execute(db,arguments);
        if(IsOrderedQuery(name)){
            // byte[] は順序を持つ値。集合の比較を経由せず、各要素をそのまま記録する。
            var bytes=(byte[])response.Value;
            return JsonSerializer.Serialize(bytes.Select(value=>(int)value));
        }
        return Serialize((object?)response.Value);
    }
    // 通常の Execute から列挙と Dispose までを測る。動的な呼び出しの解決・型名取得・JSON 化は含めない。
    void Measure(string name,object?[] arguments){
        var query=(object)queries[name];
        var method=query.GetType().GetMethod("Execute")!;
        var call=Expression.Call(Expression.Constant(query),method,Expression.Constant((object)db),Expression.Constant(arguments));
        var open=Expression.Lambda<Func<IDisposable>>(call).Compile();
        var response=Expression.Parameter(typeof(IDisposable));
        var value=Expression.Property(Expression.Convert(response,method.ReturnType),"Value");
        var read=Expression.Lambda<Func<IDisposable,object?>>(value,response).Compile();
        var warmup=1;
        var iterations=3;
        var batch=1;
        if(measure){warmup=32;iterations=11;batch=64;}
        int ExecuteBatch(int repeat){
            var count=0;
            for(var i=0;i<repeat;i++){
                using var result=open();
                if(read(result) is IEnumerable rows and not string){
                    foreach(var row in rows){count++;}
                }else{
                    count++;
                }
            }
            return count;
        }
        string? resultType;
        using(var first=open()){resultType=read(first)?.GetType().FullName;}
        var count=ExecuteBatch(1);
        Check(ExecuteBatch(warmup)==warmup*count,name+" の予備実行で件数が異なります。");
        var elapsedUs=new double[iterations];
        var allocatedBytes=new double[iterations];
        for(var round=0;round<iterations;round++){
            var allocated=GC.GetAllocatedBytesForCurrentThread();
            var start=Stopwatch.GetTimestamp();
            var total=ExecuteBatch(batch);
            elapsedUs[round]=Stopwatch.GetElapsedTime(start).TotalMicroseconds/batch;
            allocatedBytes[round]=(GC.GetAllocatedBytesForCurrentThread()-allocated)/(double)batch;
            Check(total==batch*count,name+" の反復実行で件数が異なります。");
        }
        var joins=new List<object>();
        if(measure&&level==3&&query.GetType().GetProperty("GetCalibrationSites")!.GetValue(query) is Func<(int OperatorId,string Site)[]> sites){
            // 自動選択に任せて、実際に通過した結合だけを計時外に個別観測する。
            var runtime=AssemblyLoadContext.GetLoadContext(assembly)!.LoadFromAssemblyName(new AssemblyName("Runtime"));
            var comparison=runtime.GetType("Seamless.Execution.ImportedJoinComparison",true)!;
            var begin=comparison.GetMethod("Begin")!;
            var automatic=Enum.Parse(begin.GetParameters()[1].ParameterType,"Automatic");
            foreach(var (operatorId,site) in sites()){
                using var observation=(IDisposable)begin.Invoke(null,[site,automatic])!;
                Check(Execute(name,arguments)==result["初期/"+name],name+" の結合観測で全行が異なります。");
                var actualRoute=comparison.GetProperty("ActualRoute")!.GetValue(observation)?.ToString();
                Check(actualRoute is not null,name+" の結合方式を観測できません。 "+site);
                joins.Add(new{operatorId,site,actualRoute});
            }
        }
        if(measure&&level==3&&name=="商品別売上"){
            Check(joins.Count!=0,"商品別売上の通常実行で最終段階の結合方式を確認できません。");
        }
        var medianUs=elapsedUs.Order().ElementAt(iterations/2);
        var medianAllocatedBytes=allocatedBytes.Order().ElementAt(iterations/2);
        samples.Add(name,new{resultType,count,warmup,iterations,batch,elapsedUs,allocatedBytes,medianUs,medianAllocatedBytes,joins});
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
        if(ordered){
            var products=phase switch{"空"=>"[]","初期"=>"[3,2,1]","更新"=>"[4,3,2,1]",_=>throw new ArgumentException(phase)};
            var lines=phase=="空"?"[]":"[1,1,3,2,1]";
            Check(result[phase+"/商品番号の降順"]==products,phase+" の商品番号の降順");
            Check(result[phase+"/明細順の商品番号"]==lines,phase+" の非単調な明細順と重複");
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

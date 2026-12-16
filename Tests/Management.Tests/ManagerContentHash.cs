using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Management;
using Xunit.Abstractions;

namespace Management.Tests;

public sealed class ManagerContentHash(ITestOutputHelper output){
    private static string Previous(SourceSnapshot source)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(source,ManagementJson.Options))));
    private static string Utf8<T>(T input)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input,ManagementJson.Options)));
    [Fact]public void PlanKeysPreserveStoredIdentityAcrossEditsAndRepeatedReads(){
        var plan=new Seamless.Management.ExecutionPlanDocument(1,"顧客.検索","1",new string('A',64),new string('B',64),[],default){
            CallSite=new("注文/検索.cs",12,3,"一覧")
        };
        foreach(var item in new[]{plan,plan with{CallSite=null},plan with{CallSite=plan.CallSite with{Start=13}},
            plan with{MethodKey="商品"},plan with{SourceHash=plan.GeneratedBodyHash},plan with{GeneratedBodyHash=plan.SourceHash}}){
            var json=JsonSerializer.Serialize(new{item.MethodKey,item.SourceHash,item.GeneratedBodyHash,item.CallSite});
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))),QueryVisualizationData.PlanKey(item));
        }
        string Read()=>QueryVisualizationData.PlanKey(plan);
        string Create()=>QueryVisualizationData.PlanKey(plan with{});
        for(var i=0;i<100;i++){Assert.Equal(Create(),Read());}
        if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_MANAGER_HASH")=="1"){
            for(var i=0;i<5;i++){
                ManagerMeasurement.Sample(output,"HASH","Create",1,12000,Create);
                ManagerMeasurement.Sample(output,"HASH","Read",1,12000,Read);
            }
        }
        var start=GC.GetAllocatedBytesForCurrentThread();
        for(var i=0;i<100;i++){Read();}
        var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Assert.True(bytes<1000,$"100 reads: {bytes} B");
    }
    [Fact]public void PreservesPersistedHashes(){
        var source=new SourceSnapshot("版 \"1\"",[new("表.cs","// 顧客 👩‍💻\r\n\0\t\"\\<>&\u2028"),new("空.rel","")],[new("依存.dll","abc")],Defines:["DEBUG","日本語"]);
        var definition=new Definition("db","顧客",DefinitionKind.Database,"顧客.DatabaseContainer","",source){IsSqlImport=true};
        foreach(var item in new[]{source,source with{Defines=null,Files=[]},source with{Files=[new("large.cs",new string('漢',65536))]}}){
            Assert.Equal(Previous(item),item.Hash());
            var current=definition with{Source=item};
            Assert.Equal(Utf8(current),current.Hash());
            Assert.Equal(Utf8(current),current.Freeze().Hash());
        }
        var many=source with{Files=Enumerable.Range(0,256).Select(i=>new SourceFile(i+".cs",new string('日',100)+i)).ToArray()};
        Assert.Equal(Previous(many),many.Hash());
        var before=definition.Hash();
        source.Files[0]=new("表.cs","// 変更");
        Assert.NotEqual(before,definition.Hash());
        Assert.Equal(Previous(source),source.Hash());
    }
    [Fact]public void DocumentTracksChangesToEveryArrayAndToTheDefinition(){
        var source=new SourceSnapshot("1",[new("A.cs","old")],[new("lib","1")],Defines:["A"]);
        var initial=new Definition("db","db",DefinitionKind.Database,"db.DatabaseContainer","",source);
        var doc=new Seamless.Management.Components.文書状態(new("db:db","db","db",1,"",false),new(initial,1,"owner",DateTimeOffset.UnixEpoch),null);
        void Check(){
            Assert.Equal(Utf8(doc.定義),doc.定義ハッシュ);
            Assert.Equal(Utf8(initial)!=Utf8(doc.定義),doc.未保管か);
        }
        Check();
        doc.定義.Source.Files[0]=new("A.cs","new");Check();
        doc.定義.Source.References[0]=new("lib","2");Check();
        doc.定義.Source.Defines![0]="B";Check();
        doc.定義=doc.定義 with{WritesData=true};Check();
        doc.定義=initial.Freeze();Check();
        doc.定義=initial with{Migration=new(1,[new("T","S",[new("id","key")],[])],[])};
        Check();
        doc.定義.Migration.Tables[0].Columns[0]=new("id","other");Check();
    }
    [Fact]public void HashingDoesNotAllocateAnotherFullDocument(){
        foreach(var lines in new[]{8,2048}){
            var text=string.Concat(Enumerable.Repeat("    public int 数量 { get; set; } // 売上\r\n",lines));
            var source=new SourceSnapshot("1",[new("注文.cs",text)],[]);
            var definition=new Definition("db","注文",DefinitionKind.Database,"注文.DatabaseContainer","",source);
            var document=new Seamless.Management.Components.文書状態(new("db:db","注文","db",1,"",false),new(definition,1,"owner",DateTimeOffset.UnixEpoch),null);
            var cases=new (string Name,Func<string> Hash)[]{
                ("Source",source.Hash),("Definition",definition.Hash),("Status",()=>document.状態)
            };
            foreach(var item in cases){
                var expected=item.Name switch{"Source"=>Previous(source),"Definition"=>Utf8(definition),_=>"すべての変更を公開済み"};
                for(var i=0;i<12;i++){Assert.Equal(expected,item.Hash());}
            }
            if(lines==2048){
                foreach(var item in cases){
                    var start=GC.GetAllocatedBytesForCurrentThread();
                    var result=item.Hash();
                    var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
                    Assert.NotEmpty(result);
                    Assert.True(bytes<text.Length,$"{item.Name}: {bytes} B");
                }
            }
            // GC の強制実行は、他の試験を含めない個別計測時だけに限定する。
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_MANAGER_HASH")!="1"){continue;}
            for(var pass=0;pass<5;pass++){
                foreach(var item in cases){ManagerMeasurement.Sample(output,"HASH",item.Name,lines,lines==8?12000:400,item.Hash);}
                Array.Reverse(cases);
            }
        }
    }
    [Fact]public void ExecutionPlanHashPreservesUtf8WithoutAllocatingTheWholeBody(){
        var type=typeof(global::Seamless.FLinq.Generator.FLinqIncrementalGenerator).Assembly.GetType("Seamless.FLinq.Generator.ExecutionPlanWriter",true)!;
        var hash=type.GetMethod("Hash",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<string,string>>();
        foreach(var text in new[]{"","\r\n","\n","列名😀","\ud800","\udc00",new string('列',4095)+"😀\r\n"+new string('値',4094)+"\ud800x"}){
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))),hash(text));
        }
        foreach(var lines in new[]{8,2048}){
            var text=string.Concat(Enumerable.Repeat("    total+=row.数量; // 売上😀\r\n",lines));
            var expected=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            for(var i=0;i<16;i++){Assert.Equal(expected,hash(text));}
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_MANAGER_HASH")=="1"){
                ManagerMeasurement.Sample(output,"HASH","Plan",lines,lines==8?12000:400,()=>hash(text));
            }
            var start=GC.GetAllocatedBytesForCurrentThread();
            var actual=hash(text);
            var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
            Assert.Equal(expected,actual);
            if(lines==2048){Assert.True(bytes<text.Length,$"Allocated {bytes} bytes for {text.Length} characters");}
        }
    }
}

internal static class ManagerMeasurement{
    internal static void Sample<T>(ITestOutputHelper output,string group,string name,int lines,int iterations,Func<T> action){
        using var process=Process.GetCurrentProcess();
        var clock=new Stopwatch();
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        var cpu=process.TotalProcessorTime;
        var g0=GC.CollectionCount(0);var g1=GC.CollectionCount(1);var g2=GC.CollectionCount(2);
        var pause=GC.GetTotalPauseDuration();
        var start=GC.GetAllocatedBytesForCurrentThread();
        clock.Start();
        for(var i=0;i<iterations;i++){action();}
        clock.Stop();
        var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        var stopped=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
        var time=(process.TotalProcessorTime-cpu).TotalMilliseconds;
        output.WriteLine($"{group} {name} {lines} {iterations} {bytes/iterations} {GC.CollectionCount(0)-g0} {GC.CollectionCount(1)-g1} {GC.CollectionCount(2)-g2} {stopped:F3} {clock.Elapsed.TotalMilliseconds:F3} {time:F3} {process.PeakWorkingSet64}");
    }
}

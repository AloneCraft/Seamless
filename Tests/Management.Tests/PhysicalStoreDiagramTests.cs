using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class PhysicalStoreDiagramTests{
    [Fact]
    public void UnrelatedCrossingUsesAnArcWhileAConnectedBranchGetsADot(){
        var crossing=物理配線図.経路を描く([
            new("pci",[new(10,30),new(95,30)]),
            new("disk",[new(60,10),new(60,80)]),
            new("pci",[new(24,10),new(24,80)])
        ]);
        Assert.Equal("M 55 30 Q 60 20 65 30",Assert.Single(crossing.交差一覧).パス);
        Assert.Contains(" Q ",crossing.パス[0]);
        var nearby=物理配線図.経路を描く([
            new("horizontal",[new(10,30),new(95,30)]),
            new("first",[new(60,10),new(60,80)]),
            new("second",[new(66,10),new(66,80)])
        ]);
        Assert.Equal("M 55 30 Q 63 20 71 30",Assert.Single(nearby.交差一覧).パス);

        var wiring=物理配線図.外部をつなぐ([
            new("cpu",null,155,5,240,-1),
            new("pch","cpu",155,360,410,0),
            new("cpu-pcie","cpu",415,360,410,0),
            new("memory",null,155,536,586,1),
            new("disk","pch",155,712,762,2),
            new("volume","disk",155,888,938,3),
            new("network",null,415,712,762,2)
        ]);
        Assert.Contains(wiring.線一覧,線=>線.系統=="cpu"&&線.経路[0]==new 物理配線図.点(155,240));
        Assert.Contains(wiring.接続点,item=>item.系統=="cpu");
        Assert.Contains(wiring.線一覧,item=>item.系統=="pch"&&item.接続先=="disk");
        Assert.Contains(wiring.線一覧,item=>item.系統=="disk"&&item.接続先=="volume");
        Assert.Equal(new 物理配線図.点[]{new(155,762),new(155,888)},Assert.Single(wiring.線一覧,item=>item.接続先=="volume").経路);
        Assert.DoesNotContain(wiring.線一覧,item=>item.接続先 is "memory" or "network");
        Assert.DoesNotContain(wiring.線一覧,item=>item.系統=="pch"&&item.経路.Zip(item.経路.Skip(1))
            .Any(segment=>segment.First.X==155&&segment.Second.X==155&&segment.First.Y<586&&segment.Second.Y>536));
    }

    [Fact]
    public void AdjacentOverlappingConnectionsUseSeparatedHorizontalTracks(){
        var wiring=物理配線図.外部をつなぐ([
            new("a",null,130,0,50,0),new("b",null,390,0,50,0),new("c",null,910,0,50,0),
            new("d","a",390,150,200,1),new("e","b",130,150,200,1),new("f","c",1170,150,200,1)
        ]);
        double Track(string id){
            var path=Assert.Single(wiring.線一覧,item=>item.接続先==id).経路;
            Assert.Equal(4,path.Length);
            return path[1].Y;
        }
        Assert.True(Math.Abs(Track("d")-Track("e"))>=14);
        Assert.Equal(Track("d"),Track("f"));
    }

    [Fact]
    public async Task ResourceLabelKeepsWholeCharactersAndTitleKeepsFullName(){
        var prefix=new string('資',20);
        var name=prefix+"🍊末尾";
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=new[]{new ResourceLane("core","コア 0","PhysicalCore","Host","Topology","")},
                ["資源"]=new 物理構成ビュー.資源ノード[][]{[new("device",name,"機器")]}
            }));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("<title>"+name,html);
        Assert.Contains(">"+prefix+"…</text>",html);
    }

    [Fact]
    public async Task NumaMembershipAndMemoryControllerWiringAreDrawnSeparately(){
        var core=new ResourceLane("core","コア 0","PhysicalCore","Host","Topology","",Topology:new(){["Processors"]="cpu0"});
        var cpu=new ResourceLane("cpu0","CPU 0","CPU","Host","Topology","",Topology:new(){["LogicalProcessor"]="cpu0",["NUMA"]="node0"});
        var numa=new ResourceLane("numa:0","NUMA 0","NUMA","Host","AvailableMemory","Bytes",Topology:new(){["OsMemoryDomain"]="node0"});
        var ram=new ResourceLane("host:memory","Host memory","Memory","Host","UsedMemory","Bytes",PercentBasis:new("total",32L<<30,"Bytes","OS"));
        var groups=物理構成ビュー.メモリ資源([cpu,numa,ram],[core],[numa]);
        var domain=Assert.Single(groups.NUMA);
        Assert.Equal("NUMA 0",domain.名前);
        Assert.Equal(new[]{"core"},domain.所属コア);
        Assert.Null(domain.親);
        var overview=Assert.Single(groups.概略コントローラー);
        var aggregate=Assert.Single(groups.主メモリ);
        Assert.Equal(overview.ID,aggregate.親);
        Assert.True(aggregate.推定接続);

        var known=new ResourceLane("mc","メモリコントローラー","MemoryController","Host","Topology","");
        var mapped=物理構成ビュー.メモリ資源([cpu,numa,known,ram with{ParentId="mc"}],[core],[numa]);
        Assert.Empty(mapped.概略コントローラー);
        Assert.Equal("mc",Assert.Single(mapped.主メモリ).親);
        Assert.False(Assert.Single(mapped.主メモリ).推定接続);
        Assert.Null(Assert.Single(物理構成ビュー.メモリ資源([cpu,numa,known,ram],[core],[numa]).主メモリ).親);

        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=new[]{core},["キャッシュ"]=Array.Empty<ResourceLane>(),["NUMA数"]=1,
                ["資源"]=new[]{groups.NUMA,groups.概略コントローラー,groups.主メモリ}
            }));
            return component.ToHtmlString();
        });
        Assert.Contains("data-numa-membership=\"numa:0\"",html);
        Assert.DoesNotContain("data-resource-to=\"numa:0\"",html);
        Assert.Contains("data-resource-from=\"memory:controller-overview\" data-resource-to=\"memory:host\"",html);
        Assert.Contains("stroke-dasharray=\"5 4\"",html);
    }

    [Fact]
    public async Task CacheLinksUseOppositeSidesAboveAStraightL1DataLink(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var topology=new Dictionary<string,string>{["Processors"]="0,0"};
        var core=new ResourceLane("core","コア 0","PhysicalCore","Host","Topology","",Topology:topology);
        var caches=new ResourceLane[]{
            new("l2","L2 統合","SharedCache","Host","Topology","",Topology:topology),
            new("l1i","L1 命令","SharedCache","Host","Topology","",Topology:topology),
            new("l1d","L1 データ","SharedCache","Host","Topology","",Topology:topology)
        };
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=new[]{core},["キャッシュ"]=caches,
                ["推定根拠"]=caches.ToDictionary(cache=>cache.Id,_=>new キャッシュ推定("暫定","観測",["core"])),
                ["計測キャッシュ"]="l1d",["計測キャッシュコア"]=new[]{"core"}
            }));
            return component.ToHtmlString();
        });
        Assert.Contains("data-cache-source=\"l2\" data-os-cache-link=\"core\" d=\"M 163 33 L 173 33 L 173 74 L 85 74 L 85 250 L 115 250 L 115 274\"",html);
        Assert.Contains("data-cache-source=\"l1i\" data-os-cache-link=\"core\" d=\"M 132 160 L 132 165 L 179 165 L 179 250 L 149 250 L 149 274\"",html);
        Assert.Contains("data-cache-source=\"l1d\" data-os-cache-link=\"core\" d=\"M 132 238 L 132 274\"",html);
        Assert.Contains("data-measuring-from=\"l1d\" data-measuring-to=\"core\" d=\"M 132 238 L 132 274\"",html);
    }

    [Fact]
    public async Task SharedL3LeavesTheCardFromTheSideAndKeepsBothCoreLinks(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var cores=new[]{"a","b"}.Select(id=>new ResourceLane(id,id,"PhysicalCore","Host","Topology","",Topology:new(){["Processors"]=id})).ToArray();
        var caches=new ResourceLane[]{
            new("l3","L3 統合","SharedCache","Host","Topology","",Topology:new(){["Processors"]="a;b"}),
            new("l2","L2 統合","SharedCache","Host","Topology","",Topology:new(){["Processors"]="a;b"})
        };
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=cores,["キャッシュ"]=caches
            }));
            return component.ToHtmlString();
        });
        Assert.Contains("class=\"キャッシュ節\" x=\"117\" y=\"12\" width=\"86\"",System.Net.WebUtility.HtmlDecode(html));
        Assert.Contains("d=\"M 203 33 L 213 33 L 213 68\"",html);
        Assert.Contains("data-cache-trunk=\"l3\"",html);
        Assert.Contains("data-cache-source=\"l3\" data-os-cache-link=\"a\"",html);
        Assert.Contains("data-cache-source=\"l3\" data-os-cache-link=\"b\"",html);
    }

    [Fact]
    public async Task MixedPrivateAndSharedL2CardsEachUseAClearSideExit(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var fixture=PhysicalTopologyFixture.All[2];
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=fixture.Cores,["キャッシュ"]=fixture.Caches
            }));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        var cards=System.Text.RegularExpressions.Regex.Matches(html,"<title>L2 [^<]*</title>\\s*<rect[^>]* x=\"([0-9]+)\" y=\"([0-9]+)\" width=\"([0-9]+)\" height=\"([0-9]+)\"");
        var paths=System.Text.RegularExpressions.Regex.Matches(html,"<path[^>]* d=\"([^\"]+)\"").Select(item=>item.Groups[1].Value).ToArray();
        Assert.Equal(11,cards.Count);
        foreach(System.Text.RegularExpressions.Match card in cards){
            var x=int.Parse(card.Groups[1].Value);
            var y=int.Parse(card.Groups[2].Value)+int.Parse(card.Groups[4].Value)/2;
            var right=x+int.Parse(card.Groups[3].Value);
            Assert.Contains(paths,path=>path.StartsWith($"M {x} {y} L {x-10} {y} ",StringComparison.Ordinal)||
                path.StartsWith($"M {right} {y} L {right+10} {y} ",StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task L2KeepsTheBottomExitWhenHigherTracksBlockBothSides(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var topology=new Dictionary<string,string>{["Processors"]="0,0"};
        var cores=new[]{new ResourceLane("core","コア 0","PhysicalCore","Host","Topology","",Topology:topology)};
        var caches=new[]{("l3u","L3 統合"),("l3d","L3 データ"),("l2","L2 統合"),("l1","L1 データ")}
            .Select(item=>new ResourceLane(item.Item1,item.Item2,"SharedCache","Host","Topology","",Topology:topology)).ToArray();
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=cores,["キャッシュ"]=caches
            }));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("class=\"キャッシュ節\" x=\"89\" y=\"168\" width=\"86\"",html);
        Assert.Contains("data-cache-source=\"l2\" data-os-cache-link=\"core\" d=\"M 132 210 L 132 230",html);
    }

    [Fact]
    public async Task CacheLinksUseOnlyMeasuredBandwidthAndLatency(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var cores=new[]{"a","b","c"}.Select(id=>new ResourceLane(id,id,"PhysicalCore","Host","Topology","",Topology:new(){["Processors"]=id})).ToArray();
        var cache=new ResourceLane("l2","L2 統合","SharedCache","Host","Topology","",Topology:new(){["Processors"]="a;b;c",["CacheSize"]="4096"});
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=cores,["キャッシュ"]=new[]{cache},["OS実測"]=new Dictionary<string,PhysicalCacheProbeReading[]>{["l2"]=[
                    new("a",2048,false,null,0,20,null,"Measured"){EffectiveBytesPerSecond=200},
                    new("b",2048,false,null,0,80,null,"Measured"){EffectiveBytesPerSecond=100},
                    new("c",2048,false,null,0,100,null,"Unmeasured"){EffectiveBytesPerSecond=500}
                ]}
            }));
            return component.ToHtmlString();
        });
        Assert.Matches("stroke-width:9[^>]*data-os-cache-link=\"a\"",html);
        Assert.Matches("stroke-width:5.5[^>]*data-os-cache-link=\"b\"",html);
        Assert.Matches("data-cache-motion=\"a\"[^>]*--再生秒:"+キャッシュ構成図.再生秒(20).ToString("0.####",System.Globalization.CultureInfo.InvariantCulture)+"s",WebUtility.HtmlDecode(html));
        Assert.Matches("data-cache-motion=\"b\"[^>]*--再生秒:"+キャッシュ構成図.再生秒(80).ToString("0.####",System.Globalization.CultureInfo.InvariantCulture)+"s",WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("data-cache-motion=\"c\"",html);
    }

    [Fact]
    public async Task CacheMeasurementsUseChartsAndTheToggleSharesTheCaption(){
        var operations=System.Reflection.DispatchProxy.Create<IManagementOperations,WorkspaceStartup.EmptyOperations>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var topology=new Dictionary<string,string>{["Processors"]="0,0",["CacheSize"]="4096"};
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<コア間経路図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["コア"]=new[]{new ResourceLane("core","コア 0","PhysicalCore","Host","Topology","",Topology:topology),
                    new ResourceLane("other","コア 1","PhysicalCore","Host","Topology","",Topology:new(){["Processors"]="0,1"})},
                ["キャッシュ"]=new[]{new ResourceLane("l2","L2 統合","SharedCache","Host","Topology","",Topology:topology)},
                ["許可CPU"]=new[]{"0,0"}
            }));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        var heading=System.Text.RegularExpressions.Regex.Match(html,"<header class=\"物理図見出し\">.*?</header>",System.Text.RegularExpressions.RegexOptions.Singleline).Value;
        Assert.Contains("推定構成を表示",heading);
        Assert.DoesNotContain("data-physical-active-measurement",html);
        var summary=System.Text.RegularExpressions.Regex.Match(html,"<summary>コア別のキャッシュ実測</summary>.*?</details>",System.Text.RegularExpressions.RegexOptions.Singleline).Value;
        Assert.Contains("data-cache-summary-charts",summary);
        Assert.Contains("width:100%",summary);
        Assert.Contains("未計測",summary);
        Assert.DoesNotContain("<table",summary);
    }

    [Fact]
    public async Task MeasuringPathsRenderTogetherAndLeaveAStaticCompletedPath(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var cores=new[]{"a","b","c"}.Select(id=>new ResourceLane(id,id,"PhysicalCore","Host","Topology","",Topology:new(){["Processors"]=id})).ToArray();
        var cache=new ResourceLane("l1","L1 データ","SharedCache","Host","Topology","",Topology:new(){["Processors"]="a;b;c"});
        var running=await Render([("a","b"),("b","c")],"l1",["a","c"],null);
        Assert.Equal(2,running.Split("data-measuring-path=\"core\"").Length-1);
        Assert.Equal(2,running.Split("data-measuring-path=\"cache\"").Length-1);
        Assert.Equal(4,running.Split("data-measuring-node=\"true\"").Length-1);
        var settled=await Render([],null,[],("b","c"));
        Assert.DoesNotContain("data-measuring-path=\"",settled);
        Assert.DoesNotContain("data-measuring-node=\"",settled);
        Assert.Contains("data-completed-path=\"true\"",settled);
        Assert.Equal(1,settled.Split("data-cache-trunk=\"l1\"").Length-1);
        Assert.Equal(3,settled.Split("data-cache-source=\"l1\"").Length-1);
        Assert.Contains("stroke-width=\"9\"",settled);
        Assert.True(キャッシュ構成図.再生秒(60)>キャッシュ構成図.再生秒(30));

        Task<string> Render((string,string)[] paths,string? activeCache,string[] cacheCores,(string,string)? last)=>
            renderer.Dispatcher.InvokeAsync(async()=>{
                var component=await renderer.RenderComponentAsync<キャッシュ構成図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    ["コア"]=cores,["キャッシュ"]=new[]{cache},["推定根拠"]=new Dictionary<string,キャッシュ推定>{{"l1",new("32 KiB","試験用",["a","b","c"])}},
                    ["計測経路"]=paths,["計測キャッシュ"]=activeCache,["計測キャッシュコア"]=cacheCores,["直近の自動経路"]=last,
                    ["経路"]=new[]{new キャッシュ構成図.経路測定("b","c",new("b","c",60,1000,default))}
                }));
                return WebUtility.HtmlDecode(component.ToHtmlString());
            });
    }

    [Fact]
    public async Task NumaCountHistoryKeepsRecentDecisionsAndRendersMeasuredAndUnavailableValues(){
        using var history=new NumaCountDecisionHistory();
        using var source=new ActivitySource("Seamless.NumaCount");
        for(var table=1;table<=NumaCountDecisionHistory.Capacity+1;table++){
            using var decision=source.StartActivity("NUMA count decision")!;
            decision.SetTag("numa.count.partition",2);
            decision.SetTag("numa.count.table_id",table);
            decision.SetTag("numa.count.outcome",table==1?"CandidateReady":"NoImprovement");
            decision.SetTag("numa.count.reverted",table!=1);
            decision.SetTag("numa.count.wins",0);
            decision.SetTag("numa.count.baseline_workers",2);
            if(table%2==0){
                decision.SetTag("numa.count.candidate_workers",1);
                decision.SetTag("numa.count.baseline_ms",10.0);
                decision.SetTag("numa.count.candidate_ms",12.0);
            }
        }
        var decisions=history.Read();
        Assert.Equal(NumaCountDecisionHistory.Capacity,decisions.Length);
        Assert.Equal(NumaCountDecisionHistory.Capacity+1,decisions[0].TableId);
        Assert.Equal(2,decisions[^1].TableId);
        var reading=new PhysicalHostReading(default,default,[],[],[],[],[]){NumaCountDecisions=decisions};
        var received=global::System.Text.Json.JsonSerializer.Deserialize<PhysicalHostReading>(global::System.Text.Json.JsonSerializer.Serialize(reading));
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<NumaCountDecisionTable>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{["Decisions"]=received!.NumaCountDecisions}));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Contains("通常計画に復帰",html);
        Assert.Contains("1 ワーカー · 12 ms",html);
        Assert.Contains("2 ms 延長",html);
        Assert.Contains("比較対象外",html);
        Assert.Contains("未計測",html);
    }

    [Theory,InlineData("retained"),InlineData("expired"),InlineData("during"),InlineData("clear"),InlineData("double")]
    public async Task ObservationHistoryKeepsTheChosenWindow(string scenario){
        var operations=DispatchProxy.Create<IManagementOperations,ManagerReadState.ReadOperations>();
        var index=0;
        PhysicalHostReading Next(){
            var time=DateTimeOffset.UnixEpoch.AddMinutes(index++);
            return new(time,time,[],[],[],[],[]);
        }
        TaskCompletionSource<PhysicalHostReading>? waiting=null;
        var reads=0;
        ((ManagerReadState.ReadOperations)(object)operations).InvokeRead=(name,_)=>{
            Assert.Equal(nameof(IManagementOperations.ReadPhysicalHostAsync),name);
            reads++;
            return waiting?.Task??Task.FromResult(Next());
        };
        using var view=new 物理構成ビュー();
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var type=view.GetType();
        type.GetProperty("管理",flags)!.SetValue(view,operations);
        Task Refresh()=>(Task)type.GetMethod("観測Async",flags)!.Invoke(view,null)!;
        var id=type.GetProperty("比較番号",flags)!;
        PhysicalHostReading? Selected()=>(PhysicalHostReading?)type.GetProperty("比較",flags)!.GetValue(view);
        await Refresh();
        await Refresh();
        var expired=id.GetValue(view);
        await Refresh();
        var retained=id.GetValue(view);
        var chosen=Selected();
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(1),chosen!.Started);
        for(var i=3;i<31;i++){await Refresh();}
        waiting=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=Refresh();
        var duplicate=scenario=="double"?Refresh():Task.CompletedTask;
        if(scenario=="during"){id.SetValue(view,retained);}
        if(scenario=="clear"){id.SetValue(view,-1);}
        waiting.SetResult(Next());
        await Task.WhenAll(pending,duplicate);
        if(scenario=="double"){
            Assert.Equal(32,reads);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(30),Selected()!.Started);
            return;
        }
        if(scenario=="retained"){id.SetValue(view,retained);}
        if(scenario=="expired"){id.SetValue(view,expired);}
        if(scenario is "expired" or "clear"){Assert.Null(Selected());}
        else{Assert.Same(chosen,Selected());}
    }

    [Fact]
    public async Task ObservationInFlightCannotUndoCompletedMove(){
        var store=new PhysicalStoreLocation("db","Sales","Table:dbo.Orders","/a/orders","A"){PublishedVersion=7,Dedicated=true};
        var reading=new PhysicalHostReading(default,default,[],[],[],[store],[new("A",150,200,true),new("B",100,200,true)]);
        var pending=new TaskCompletionSource<PhysicalHostReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,ManagerReadState.ReadOperations>();
        ((ManagerReadState.ReadOperations)(object)operations).InvokeRead=(name,_)=>name==nameof(IManagementOperations.ReadPhysicalHostAsync)
            ?pending.Task:throw new InvalidOperationException(name);
        using var view=new 物理構成ビュー();
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var type=view.GetType();
        type.GetProperty("管理",flags)!.SetValue(view,operations);
        var observed=type.GetField("最新",flags)!;
        observed.SetValue(view,reading);
        type.GetField("ストア番号",flags)!.SetValue(view,0);
        type.GetField("候補ルート",flags)!.SetValue(view,"B");
        type.GetField("予定表示",flags)!.SetValue(view,true);
        var refresh=(Task)type.GetMethod("観測Async",flags)!.Invoke(view,null)!;
        var move=new PhysicalStoreMoveStatus(Guid.NewGuid(),"db","dbo.Orders","/a/orders","B","Succeeded","/b/orders"){PublishedVersion=7,SourceVolume="A"};
        type.GetField("移動一覧",flags)!.SetValue(view,new[]{move});
        observed.SetValue(view,reading with{Stores=[store with{Volume="B",Path="/b/orders"}]});
        pending.SetResult(reading);
        await refresh;
        var current=Assert.Single(((PhysicalHostReading)observed.GetValue(view)!).Stores);
        Assert.Equal(("/b/orders","B"),(current.Path,current.Volume));
        Assert.Null(type.GetField("候補ルート",flags)!.GetValue(view));
        Assert.False((bool)type.GetField("予定表示",flags)!.GetValue(view)!);
        var selected=type.GetProperty("選択ストア",flags)!;
        var original=selected.GetValue(view);
        var choose=type.GetMethod("ストアを選択",flags)!;
        pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var other=store with{DatabaseId="other",DatabaseName="Other"};
        pending.SetResult(reading with{Stores=[other,current]});
        await (Task)type.GetMethod("観測Async",flags)!.Invoke(view,null)!;
        choose.Invoke(view,[original]);
        Assert.Equal(1,type.GetField("ストア番号",flags)!.GetValue(view));
        pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.SetResult(reading with{Stores=[other]});
        await (Task)type.GetMethod("観測Async",flags)!.Invoke(view,null)!;
        choose.Invoke(view,[original]);
        Assert.Equal("",selected.GetValue(view));
    }

    [Fact]
    public void PlacementUpdateHandlesConsecutiveMovesAndIgnoresEarlierPublishedVersions(){
        var older=new PhysicalStoreLocation("db","Sales","Table:dbo.Orders","/a/orders","A"){PublishedVersion=7,Dedicated=true};
        var other=older with{Role="Table:dbo.Customers",Path="/a/customers"};
        var first=new PhysicalStoreMoveStatus(Guid.NewGuid(),"db","dbo.Orders","/b/orders","C","Succeeded","/c/orders"){
            PublishedVersion=7,SourceVolume="B"
        };
        var second=new PhysicalStoreMoveStatus(Guid.NewGuid(),"db","dbo.Customers","/b/customers","C","Copying","/c/customers"){
            PublishedVersion=7,SourceVolume="B"
        };
        var actual=物理構成ビュー.移動後の配置(older,[second,first]);
        Assert.Equal(("/c/orders","C"),(actual.Path,actual.Volume));
        var copying=物理構成ビュー.移動後の配置(other,[second,first]);
        Assert.Equal(("/b/customers","B"),(copying.Path,copying.Volume));
        Assert.Equal(new PhysicalStoreCopy("C",true),copying.ActiveCopy);
        Assert.Null(物理構成ビュー.移動後の配置(copying,[]).ActiveCopy);
        Assert.Equal(older,物理構成ビュー.移動後の配置(older,[first,second],[first]));
        var observedAfterSwitch=other with{Path="/c/customers",Volume="C"};
        Assert.Equal(observedAfterSwitch,物理構成ビュー.移動後の配置(observedAfterSwitch,[second,first]));
        var nextVersion=older with{PublishedVersion=8,Path="/new/orders"};
        Assert.Equal(nextVersion,物理構成ビュー.移動後の配置(nextVersion,[second,first]));
    }

    [Theory]
    [InlineData(null,1,null)]
    [InlineData(true,2,"転送中")]
    [InlineData(false,2,"転送停止")]
    public async Task CopyStateControlsEndpointsAndAnimation(bool? transferring,int count,string? line){
        var table=new PhysicalStoreLocation("db","Sales","Table:dbo.Orders","/data/orders","C:\\"){
            ActiveCopy=transferring is bool active?new("/mnt/data",active):null
        };
        var reading=new PhysicalHostReading(default,default,[],[],[],[table,table with{Role="WAL"}],
            [new("C:\\",150,200,true),new("/mnt/data",100,200,true)]);
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<ストア配置図>(ParameterView.FromDictionary(new Dictionary<string,object?>{["観測"]=reading}));
            return WebUtility.HtmlDecode(component.ToHtmlString());
        });
        Assert.Equal(count,html.Split("role=\"tooltip\">Sales / dbo.Orders").Length-1);
        Assert.Contains("<strong>C</strong>",html);
        Assert.Contains("<strong>/mnt/data</strong>",html);
        Assert.Contains("aria-valuenow=\"75\"",html);
        Assert.Contains(">Sales.dbo.Orders</span>",html);
        Assert.DoesNotContain("WAL",html);
        if(line is null){Assert.DoesNotContain("<path class=",html);}
        else{Assert.Contains($"<path class=\"{line}\"",html);}
    }
}

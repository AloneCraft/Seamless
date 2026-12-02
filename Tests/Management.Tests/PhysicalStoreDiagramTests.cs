using System.Diagnostics;
using System.Net;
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
        Assert.Contains("data-cache-source=\"l2\" data-os-cache-link=\"core\" d=\"M 132 54 V 59 H 85 V 222 H 115 V 246\"",html);
        Assert.Contains("data-cache-source=\"l1i\" data-os-cache-link=\"core\" d=\"M 132 132 V 137 H 179 V 222 H 149 V 246\"",html);
        Assert.Contains("data-cache-source=\"l1d\" data-os-cache-link=\"core\" d=\"M 132 210 L 132 246\"",html);
        Assert.Contains("data-measuring-from=\"l1d\" data-measuring-to=\"core\" d=\"M 132 210 L 132 246\"",html);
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

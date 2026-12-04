using Seamless.Execution;
using Xunit;
using DiskSet=System.Collections.Generic.HashSet<string>;

using 検証対象=global::Seamless.Execution.QuerySpillPlacement;

namespace Seamless.Core.Tests.Execution.校正試験;

public sealed class QuerySpillPlacement{
    [Theory]
    [InlineData(検証対象.OrderBy,検証対象.MergeRuns)]
    [InlineData(検証対象.GroupBy,"distinct-prefix")]
    [InlineData(検証対象.SharedWhere,"replay")]
    public void MeasuredPlacementRequiresTheSameShapeAndAnAvailableSeparateVolume(string operation,string shape){
        var ルート=Path.GetTempPath();
        var 入力元=Path.Combine(ルート,"fixture-source");
        var 現在値=Path.Combine(ルート,"fixture-current");
        var 代替先=Path.Combine(ルート,"fixture-alternate");
        var 配置規則=new QueryPlacementRule(operation,shape,"a","b",64,true,4096){
            Calibration=new(default,6,10,8)
        };
        var スナップショット=new QueryPlacementSnapshot([
            new(入力元,"a",["disk-a"],null,0),
            new(現在値,"a",["disk-a"],null,0),
            new(代替先,"b",["disk-b"],代替先,128)
        ],[配置規則]);
        var 一致候補=スナップショット.SelectPlacement(入力元,現在値,operation,shape,64,true,4096,128);
        Assert.Equal("MatchedPlacementCalibration",一致候補.Reason);
        Assert.Equal(代替先,一致候補.Directory);
        Assert.Equal(配置規則,一致候補.Rule);
        Assert.Equal("NoMatchingPlacementCalibration",スナップショット.SelectPlacement(入力元,現在値,operation,shape,65,true,4096,128).Reason);
        Assert.Equal("NoMatchingPlacementCalibration",スナップショット.SelectPlacement(入力元,現在値,operation,shape,64,false,4096,128).Reason);
        Assert.Equal("NoMatchingPlacementCalibration",スナップショット.SelectPlacement(入力元,現在値,operation,shape,64,true,4097,128).Reason);
        Assert.Equal("CalibratedVolumeUnavailable",スナップショット.SelectPlacement(入力元,現在値,operation,shape,64,true,4096,129).Reason);
        Assert.Equal("SourcePlacementUnverified",スナップショット.SelectPlacement(入力元,代替先,operation,shape,64,true,4096,128).Reason);
    }

    [Fact]public void SpillPlacementRequiresKnownDisjointDisksAndSpace(){
        IReadOnlySet<string> 入力=new DiskSet{"disk-a","disk-b"};
        var 候補一覧=new (string Root,long Available,IReadOnlySet<string>? Disks)[]{
            ("unknown",1000,null),
            ("overlap",900,new DiskSet{"disk-b","disk-c"}),
            ("too-small",49,new DiskSet{"disk-c"}),
            ("eligible",100,new DiskSet{"disk-d"}),
            ("larger",150,new DiskSet{"disk-e"})
        };
        Assert.Equal("larger",検証対象.Select(入力,候補一覧,50));
        Assert.Null(検証対象.Select(入力,候補一覧,151));
        Assert.Null(検証対象.Select(new DiskSet(),候補一覧,50));
    }
}

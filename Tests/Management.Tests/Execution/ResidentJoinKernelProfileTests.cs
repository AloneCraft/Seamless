using System.Text.Json;
using Seamless.Execution;
using Xunit;

using 検証対象=global::Seamless.Execution.ResidentJoinKernelProfile;

namespace Test.Management.校正試験;

public sealed class ResidentJoinKernelProfile{
    [Fact]
    public void ResidentJoinModelRanksOrdinaryHashInBothScenariosAndRequiresItsMeasuredBasis(){
        var 以前の代表点=JsonSerializer.Deserialize<検証対象.Anchor>("""
            {"InnerRows":64,"BuildNanoseconds":4000,"HashHitNanoseconds":30,"HashMissNanoseconds":30,
             "PointHitNanoseconds":700,"PointMissNanoseconds":600}
            """)!;
        var 以前の値=new 検証対象(Guid.NewGuid(),ProfileEvidence.Current.LibraryVersion,1,1,[],[以前の代表点]);
        var 現在値=以前の値 with{Anchors=[以前の代表点 with{
            OrdinaryHash=new(2000,10,10),NullLiftedOrdinaryHash=new(10000,200,200)
        }]};
        var 入力=new 取り込み結合校正入力(4096,64,(ulong)QueryStorageResidency.Resident,(ulong)QueryStorageResidency.Resident,1,1,1<<20);
        var 判断=現在値.方式を選択する(入力,false);
        Assert.Equal("Hash",判断.SelectedRoute);
        Assert.Equal(false,判断.NullLiftedKey);
        Assert.True(判断.OrdinaryHashHitMilliseconds<判断.HashHitMilliseconds);
        Assert.True(判断.OrdinaryHashMissMilliseconds<判断.HashMissMilliseconds);
        Assert.Equal("ReservedHash",現在値.方式を選択する(入力,true).SelectedRoute);
        Assert.Equal("JoinKeyShapeUnavailable",現在値.方式を選択する(入力,null).Status);
        var 経路不一致=現在値 with{Anchors=[現在値.Anchors[0] with{OrdinaryHash=new(2000,10,3000)}]};
        var 判定不能=経路不一致.方式を選択する(入力,false);
        Assert.Equal("HitScenariosDisagree",判定不能.Status);
        Assert.Null(判定不能.SelectedRoute);
        var 観測した以前の値=以前の値.方式を選択する(入力,false);
        Assert.Equal("OrdinaryHashBasisUnavailable",観測した以前の値.Status);
        Assert.Null(観測した以前の値.OrdinaryHashHitMilliseconds);
        Assert.Equal("Int32HashBasisUnavailable",現在値.方式を選択する(入力,true,整数ハッシュを使用できるか:true).Status);
        var 整数用の基礎値を含む校正=現在値 with{Anchors=[現在値.Anchors[0] with{ReservedInt32Hash=new(2000,10,10)}]};
        Assert.Equal("PrimaryKey",整数用の基礎値を含む校正.方式を選択する(入力 with{OuterRows=1},true,整数ハッシュを使用できるか:true).SelectedRoute);
        Assert.Equal("HitScenariosDisagree",整数用の基礎値を含む校正.方式を選択する(入力 with{OuterRows=3},true,整数ハッシュを使用できるか:true).Status);
        Assert.Equal("ReservedHashInt32",整数用の基礎値を含む校正.方式を選択する(入力 with{OuterRows=5},true,整数ハッシュを使用できるか:true).SelectedRoute);
        Assert.Equal("ReservedHash",整数用の基礎値を含む校正.方式を選択する(入力,true).SelectedRoute);
    }
}

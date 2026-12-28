using System.Runtime.InteropServices;
using MemoryPack;
using Seamless.Collections;
using Seamless.Database;
namespace Seamless.Database.Transactions.Tests.RelationValues;

// Relation に入る値の検査とそろえ(Document/関係代数言語/RelationとManagerの設計.md の3)。
// C# で等しい値は、メモリでも保存でも同じ1行になる。NULL と NaN は入れられず、代入全体が取り消される。
internal static partial class DatabaseGenerator;
[MemoryPackable]public readonly partial record struct Measure(double Value);
[MemoryPackable]public readonly partial record struct Amount(decimal Value);
[MemoryPackable]public readonly partial record struct Stamp(DateTime Value);
[MemoryPackable]public readonly partial record struct Moment(DateTimeOffset Value);
[MemoryPackable]public readonly partial record struct Label(string Text);
[MemoryPackable]public readonly partial record struct Pair(float Low,decimal High);
[MemoryPackable]public readonly partial record struct Sample(int Id,Pair Range);
[MemoryPackable]public readonly partial record struct Reading(int Key,double Value):IRecord<int>;
// 桁まで比べる小数。Equals を自分で書いた構造体の中はそろえない。
[MemoryPackable]public readonly partial struct ExactDecimal(decimal value):IEquatable<ExactDecimal>{
    public decimal Value{get;}=value;
    public bool Equals(ExactDecimal other)=>this.Value==other.Value&&this.Value.Scale==other.Value.Scale;
    public override bool Equals(object? other)=>other is ExactDecimal exact&&this.Equals(exact);
    public override int GetHashCode()=>HashCode.Combine(this.Value,this.Value.Scale);
}
[MemoryPackable]public readonly partial record struct ExactAmount(ExactDecimal Exact,decimal Value);
[StructLayout(LayoutKind.Explicit)]public struct Overlaid{
    [FieldOffset(0)]public long Whole;
    [FieldOffset(0)]public double Rate;
}
[MemoryPackable]public readonly partial record struct OverlaidRow(int Id,Overlaid Value);
public sealed partial class ExactDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public partial Relation<ExactAmount> Amounts{get;set;}
}
public sealed partial class OverlaidDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public partial Relation<OverlaidRow> Rows{get;set;}
}
public sealed partial class ValueDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public partial Relation<Measure> Measures{get;set;}
    public partial Relation<Amount> Amounts{get;set;}
    public partial Relation<Stamp> Stamps{get;set;}
    public partial Relation<Moment> Moments{get;set;}
    public partial Relation<Label> Labels{get;set;}
    public partial Relation<Sample> Samples{get;set;}
    public partial Relation<int,Reading> Readings{get;set;}
}

public sealed class RelationValueTests{
    private static readonly double OtherNaN=BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000001UL));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualValuesBecomeOneRowInMemoryAndStorage(bool storage){
        var directory=Path.Combine(Path.GetTempPath(),"relation-values-"+Guid.NewGuid().ToString("N"));
        try{
            using(var database=new ValueDatabase(storage?DatabaseContainerOptions.OnStorage(directory):DatabaseContainerOptions.InMemory)){
                database.Measures=[new Measure(0.0)];
                database.Measures+=[new Measure(-0.0)];
                Assert.Equal(1,database.Measures.Count);
                // -0.0 だけを代入しても、そろえた 0.0 の1行。
                database.Measures=[new Measure(-0.0)];
                Assert.False(double.IsNegative(DatabaseAssertions.Single(database.Measures).Value));
                Assert.True(database.Measures.Contains(new Measure(-0.0)));

                database.Amounts=[new Amount(1.0m)];
                database.Amounts+=[new Amount(1.00m)];
                Assert.Equal(0,DatabaseAssertions.Single(database.Amounts).Value.Scale);
                database.Amounts-=[new Amount(1.000m)];
                DatabaseAssertions.Empty(database.Amounts);

                var time=new DateTime(2026,12,6,9,0,0);
                database.Stamps=[new Stamp(DateTime.SpecifyKind(time,DateTimeKind.Utc)),new Stamp(DateTime.SpecifyKind(time,DateTimeKind.Local))];
                var stamp=DatabaseAssertions.Single(database.Stamps).Value;
                Assert.Equal(DateTimeKind.Utc,stamp.Kind);
                Assert.Equal(time.Ticks,stamp.Ticks);

                // 時刻の違う値は、種類を見ずに別の行のまま(ローカル時刻を UTC へ換算しない)。
                database.Stamps+=[new Stamp(DateTime.SpecifyKind(time.AddHours(-9),DateTimeKind.Utc))];
                database.Stamps+=[new Stamp(DateTime.SpecifyKind(time.AddHours(-9),DateTimeKind.Local))];
                Assert.Equal(2,database.Stamps.Count);
                foreach(var row in database.Stamps){Assert.Equal(DateTimeKind.Utc,row.Value.Kind);}

                var moment=new DateTimeOffset(2026,12,6,9,0,0,TimeSpan.FromHours(9));
                database.Moments=[new Moment(moment)];
                database.Moments+=[new Moment(moment.ToUniversalTime())];
                var stored=DatabaseAssertions.Single(database.Moments).Value;
                Assert.Equal(TimeSpan.Zero,stored.Offset);
                Assert.Equal(moment.UtcTicks,stored.UtcTicks);

                // 列の構造体の中もそろえる。
                database.Samples=[new Sample(1,new Pair(-0f,2.50m)),new Sample(1,new Pair(0f,2.5m))];
                var range=DatabaseAssertions.Single(database.Samples).Range;
                Assert.False(float.IsNegative(range.Low));
                Assert.Equal(1,range.High.Scale);

                // キーのある Relation も同じ。
                database.Readings=[new Reading(1,-0.0)];
                Assert.False(double.IsNegative(DatabaseAssertions.Single(database.Readings).Value));
            }
            if(storage){
                using var reopened=new ValueDatabase(DatabaseContainerOptions.OnStorage(directory));
                Assert.Equal(1,reopened.Measures.Count);
                DatabaseAssertions.Empty(reopened.Amounts);
                Assert.Equal(2,reopened.Stamps.Count);
                Assert.Equal(1,reopened.Moments.Count);
                Assert.Equal(1,reopened.Samples.Count);
            }
        }finally{
            if(Directory.Exists(directory)){Directory.Delete(directory,true);}
        }
    }

    [Fact]
    public void NaNAndNullCancelTheWholeAssignment(){
        using var database=new ValueDatabase(DatabaseContainerOptions.InMemory);
        database.Measures=[new Measure(1.0)];
        DatabaseAssertions.Throws<RelationValueException>(()=>database.Measures=[new Measure(2.0),new Measure(double.NaN)]);
        DatabaseAssertions.Throws<RelationValueException>(()=>database.Measures+=[new Measure(OtherNaN)]);
        DatabaseAssertions.Throws<RelationValueException>(()=>database.Samples=[new Sample(1,new Pair(float.NaN,0m))]);
        Assert.Equal(1.0,DatabaseAssertions.Single(database.Measures).Value);
        DatabaseAssertions.Empty(database.Samples);
        // NaN の行は Relation に無いので、引くのは何もしない。
        database.Measures-=[new Measure(double.NaN)];
        database.Measures=database.Measures.Intersect([new Measure(1.0),new Measure(double.NaN)]);
        Assert.Equal(1,database.Measures.Count);

        database.Labels=[new Label("a")];
        DatabaseAssertions.Throws<RelationValueException>(()=>database.Labels=[new Label("b"),new Label(null!)]);
        DatabaseAssertions.Throws<RelationValueException>(()=>database.Labels=database.Labels.Union([new Label(null!)]));
        Assert.Equal("a",DatabaseAssertions.Single(database.Labels).Text);
    }

    [Fact]
    public void PreparedAssignmentsAdmitValuesToo(){
        using var database=new ValueDatabase(DatabaseContainerOptions.InMemory);
        database.ApplyRelationAssignments(null,batch=>batch.Prepare(database.Measures,[new Measure(-0.0),new Measure(0.0)]));
        Assert.False(double.IsNegative(DatabaseAssertions.Single(database.Measures).Value));
        DatabaseAssertions.Throws<RelationValueException>(()=>database.ApplyRelationAssignments(null,batch=>{
            batch.Prepare(database.Labels,[new Label("x")]);
            batch.Prepare(database.Measures,[new Measure(double.NaN)]);
        }));
        // まとめての代入は全部が取り消される。
        DatabaseAssertions.Empty(database.Labels);
        Assert.Equal(1,database.Measures.Count);
    }

    [Fact]
    public async Task TransactionAssignmentRejectsNaN(){
        using var database=new ValueDatabase(DatabaseContainerOptions.InMemory);
        await using(var transaction=await database.BeginTransactionAsync()){
            transaction.Measures=[new Measure(-0.0)];
            DatabaseAssertions.Throws<RelationValueException>(()=>transaction.Measures=[new Measure(double.NaN)]);
            Assert.False(double.IsNegative(DatabaseAssertions.Single(transaction.Measures).Value));
            await transaction.CommitAsync();
        }
        Assert.Equal(1,database.Measures.Count);
    }

    [Fact]
    public void StructsWithOwnEqualityAreKept(){
        using var database=new ExactDatabase(DatabaseContainerOptions.InMemory);
        database.Amounts=[new ExactAmount(new(1.0m),1.0m),new ExactAmount(new(1.00m),1.00m)];
        Assert.Equal(2,database.Amounts.Count);
        foreach(var row in database.Amounts){Assert.Equal(0,row.Value.Scale);}
        Assert.True(database.Amounts.Contains(new ExactAmount(new(1.00m),1m)));
        Assert.False(database.Amounts.Contains(new ExactAmount(new(1.000m),1m)));
    }

    [Fact]
    public void OverlappingFieldsAreRefusedWhenTheRelationIsCreated(){
        // そろえると重なった値が壊れるので、行を入れる前に理由を付けて断る。
        var error=DatabaseAssertions.Throws<NotSupportedException>(()=>{
            using var database=new OverlaidDatabase(DatabaseContainerOptions.InMemory);
            _=database.Rows;
        });
        Assert.Contains("has overlapping fields",error.Message);
    }
}

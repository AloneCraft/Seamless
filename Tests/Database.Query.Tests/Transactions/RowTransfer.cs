// SDB010 は、DB を握った処理を外部の API へ渡すのを止める規則。行の受け渡しの部品は DB を受け取る。
#pragma warning disable SDB010
using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.Types;
using Seamless.Database;
using Seamless.Database.Transfer;
using Transfer=Seamless.Database.Transfer.RowTransfer;
namespace Test.Seamless.Database.Transfers;
/// <summary>版をまたいで DB を移すための、行の受け渡し。</summary>
public sealed class RowTransfer{
    private const string Receipt="試験の DB の版 1";
    private static DatabaseContainerOptions Options(string directory)=>DatabaseContainerOptions.OnStorage(directory) with{
        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<16,MemorySize=1<<16
    };
    private static readonly Sample First=new(1,"a😀",new(2026,12,26,1,2,3,TimeSpan.FromHours(-5)),new(2026,12,26,1,2,3,DateTimeKind.Utc),new(2026,12,26),new(1,2,3),TimeSpan.FromTicks(-2),
        -1.50m,new("00112233-4455-6677-8899-aabbccddeeff"),1.5,-2f,(Half)1.5,-2,(UInt128)1<<64,true,'あ',255,-2,-2,65535,uint.MaxValue,-2,ulong.MaxValue,Level.High,[0,255],null,7,new("市",9));
    private static readonly Sample Second=new(2,null,default,default,default,default,default,0m,default,0,0,default,0,0,false,'\0',0,0,0,0,0,0,0,default,null!,5,null,new("",0));
    // 書き出しの形式 1 は、将来の版がずっと読む約束の形。ここの値を変えてはいけない。形を変えるときは形式の番号を増やし、この試験は残す。
    private const string FirstBytes="01"
        +"0101000000"+"010300000061003DD800DE"          // int、string（文字数と UTF-16）
        +"0180FF2EC31563DF08D4FE"                          // DateTimeOffset：世界標準時の時刻と、時差 -300 分
        +"0180F758DAEB62DF0801"                            // DateTime：時刻と種類
        +"01874A0B00"+"0180B714AB08000000"+"01FEFFFFFFFFFFFFFF" // DateOnly、TimeOnly、TimeSpan
        +"0196000000000000000000000000000280"              // decimal：下、中、上、符号と小数点の位置
        +"0133221100554477668899AABBCCDDEEFF"              // Guid
        +"01000000000000F83F"+"01000000C0"+"01003E"        // double、float、Half
        +"01FEFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"+"0100000000000000000100000000000000" // Int128、UInt128
        +"0101"+"014230"+"01FF"+"01FE"+"01FEFF"+"01FFFF"+"01FFFFFFFF"+"01FEFFFFFFFFFFFFFF"+"01FFFFFFFFFFFFFFFF" // bool、char、byte、sbyte、short、ushort、uint、long、ulong
        +"01012C01"+"0102000000010001FF"+"00"+"010107000000" // 列挙型（short）、byte[]、null の int?、int?
        +"01"+"0101000000025E"+"0109000000";               // 中の構造体：string、int
    private static string Hex(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(bytes);
    [Fact,Trait("Category","Unit")]public void Serializer(){
        {
            // 全部の値の型
            var first=First;
            Assert.Equal(FirstBytes,Hex(Transfer.Serializer<Sample>.Serialize(ref first)));
            var read=Transfer.Serializer<Sample>.Deserialize(Convert.FromHexString(FirstBytes));
            Assert.Equal(First.Data,read.Data);
            Assert.Equal(First.At.Offset,read.At.Offset);
            Assert.Equal(First with{Data=read.Data},read);
        }
        {
            // SQL Server 固有の型。長さと、SQL Server が決めたバイナリーの形。階層型だけは、空のルートと NULL を分ける印を先頭に置く
            var place=Places[0];
            const string expected="01"+"0101000000"+"03000000"+"015B40"+"01"+"01000000"+"01"
                +"16000000"+"00000000010C00000000000024400000000000003440"
                +"16000000"+"E6100000010C00000000008041400000000000606140";
            Assert.Equal(expected,Hex(Transfer.Serializer<Place>.Serialize(ref place)));
            foreach(var value in Places){
                var before=value;
                var bytes=Transfer.Serializer<Place>.Serialize(ref before).ToArray();
                var read=Transfer.Serializer<Place>.Deserialize(bytes);
                Assert.Equal(Describe(before),Describe(read));
                Assert.Equal(bytes,Transfer.Serializer<Place>.Serialize(ref read).ToArray());
            }
        }
    }
    [Fact,Trait("Category","Integration")]public void Export(){
        var root=TestPath.Directory<RowTransfer>(nameof(Export));
        var directory=Path.Combine(root,"out");
        {
            // 目録と、表ごとのファイル
            using var database=new SampleDatabase(Options(Path.Combine(root,"data")));
            Fill(database);
            Transfer.Export(database,directory,Receipt);
            Assert.Equal(["manifest.json","table-0001.rows","table-0002.rows"],Directory.EnumerateFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            // 表は名前の順。Others は空の表
            Assert.Equal("5345414D524F57530100000001000000"+"FFFFFFFF"+new string('0',48),Hex(File.ReadAllBytes(Path.Combine(directory,"table-0001.rows"))));
            var rows=Hex(File.ReadAllBytes(Path.Combine(directory,"table-0002.rows")));
            Assert.StartsWith("5345414D524F57530100000002000000",rows);
            // 表に入れるときに、時差は0に、小数は 1.5 にそろう
            Assert.Contains(FirstBytes.Replace("DF08D4FE","DF080000").Replace("0196000000000000000000000000000280","010F000000000000000000000000000180"),rows);
            // 行の値から別のプログラム（Python の xxhash）で求めた和
            const string sum="E028BD7B08207F1D424B907995BFE145";
            Assert.EndsWith("FFFFFFFF"+"0200000000000000"+Hex(Convert.FromHexString(sum).AsEnumerable().Reverse().ToArray()),rows);
            var manifest=JsonNode.Parse(File.ReadAllText(Path.Combine(directory,"manifest.json")))!;
            Assert.Equal(1,(int)manifest["exportFormat"]!);
            Assert.Equal(Environment.Version.Major,(int)manifest["source"]!["dotnet"]!);
            Assert.Equal(Receipt,(string)manifest["source"]!["receipt"]!);
            var table=manifest["tables"]![1]!;
            Assert.Equal(("Rows","table-0002.rows",2L,sum),((string)table["name"]!,(string)table["file"]!,(long)table["rows"]!,(string)table["check"]!));
            var at=table["columns"]![2]!;
            Assert.Equal((3,"At","System.DateTimeOffset"),((int)at["id"]!,(string)at["name"]!,(string)at["type"]!));
            Assert.Equal("0180FF2EC31563DF08D4FE",(string)at["samples"]![2]!);
            Assert.EndsWith("Address{1:City=System.String;2:Number=System.Int32}",(string)table["columns"]![27]!["type"]!);
            // すでにあるフォルダーには書かない
            DatabaseAssertions.Throws<IOException>(()=>Transfer.Export(database,directory,Receipt));
        }
        {
            // 形の決まっていない型は、何も作る前に、表と型の名前を出して断る
            using var database=new UndecidedDatabase(DatabaseContainerOptions.InMemory);
            var refused=Path.Combine(root,"refused");
            var error=DatabaseAssertions.Throws<NotSupportedException>(()=>Transfer.Export(database,refused,Receipt));
            Assert.Contains("Rows",error.Message);
            Assert.Contains("列 Value",error.Message);
            Assert.Contains("System.Numerics.Complex",error.Message);
            Assert.False(Directory.Exists(refused));
        }
    }
    [Fact,Trait("Category","Integration")]public void Import(){
        {
            // 取り込んで開き直した DB の行が、書き出した行と同じ
            var root=TestPath.Directory<RowTransfer>(nameof(Import),"same");
            var directory=ExportSamples(root);
            using var transfer=new Transfer(directory,Receipt);
            using(var target=new SampleDatabase(Options(Path.Combine(root,"target")))){
                transfer.Import(target,default);
            }
            using(var reopened=new SampleDatabase(Options(Path.Combine(root,"target")))){
                transfer.Verify(reopened,default);
                Assert.Equal(2,reopened.Rows.LongCount);
                Assert.Equal(First.Text,reopened.Rows[1].Text);
                Assert.Null(reopened.Rows[2].Text);
            }
        }
        {
            // SQL Server 固有の型を持つ表
            var root=TestPath.Directory<RowTransfer>(nameof(Import),"places");
            var directory=Path.Combine(root,"out");
            using(var source=new PlaceDatabase(Options(Path.Combine(root,"source")))){
                using(var transaction=source.BeginTransaction()){
                    foreach(var place in Places){
                        source.Rows.Insert(place);
                    }
                    transaction.Commit();
                }
                Transfer.Export(source,directory,Receipt);
            }
            // 列の型は、中の非公開の列でなく、変換の名前で表す
            var columns=JsonNode.Parse(File.ReadAllText(Path.Combine(directory,"manifest.json")))!["tables"]![0]!["columns"]!.AsArray();
            Assert.Equal(["System.Int32","Microsoft.SqlServer.Types.SqlHierarchyId|custom:sql-server-hierarchyid-binary-v1","nullable:Microsoft.SqlServer.Types.SqlHierarchyId|custom:sql-server-hierarchyid-binary-v1",
                "Microsoft.SqlServer.Types.SqlGeometry|custom:sql-server-udt-binary-v1","Microsoft.SqlServer.Types.SqlGeography|custom:sql-server-udt-binary-v1"],columns.Select(static column=>(string)column!["type"]!));
            using var transfer=new Transfer(directory,Receipt);
            using(var target=new PlaceDatabase(Options(Path.Combine(root,"target")))){
                transfer.Import(target,default);
            }
            using(var reopened=new PlaceDatabase(Options(Path.Combine(root,"target")))){
                transfer.Verify(reopened,default);
                Assert.Equal(Places.Select(Describe),reopened.Rows.OrderBy(static row=>row.Id).Select(Describe));
            }
        }
    }
    [Fact,Trait("Category","Integration")]public void Import_FieldSet(){
        // 集合の要素の型と、要素のバイトの形も、目録で比べる
        var root=TestPath.Directory<RowTransfer>(nameof(Import_FieldSet));
        var directory=Path.Combine(root,"out");
        var times=new[]{new DateTimeOffset(2026,12,26,1,2,3,TimeSpan.FromHours(-5)),default};
        using(var source=new TimesDatabase(Options(Path.Combine(root,"source")))){
            using(var transaction=source.BeginTransaction()){
                source.Rows.Insert(new(1,FieldSet.Create<DateTimeOffset>(times),FieldSet.Create<string>(["あ",""])));
                source.Rows.Insert(new(2,default,default));
                transaction.Commit();
            }
            Transfer.Export(source,directory,Receipt);
        }
        using(var transfer=new Transfer(directory,Receipt))
        using(var target=new TimesDatabase(Options(Path.Combine(root,"target")))){
            transfer.Import(target,default);
            transfer.Verify(target,default);
            Assert.Equal(2,target.Rows[1].Points.Count);
        }
        var manifest=Path.Combine(directory,"manifest.json");
        var json=JsonNode.Parse(File.ReadAllText(manifest))!;
        var column=json["tables"]![0]!["columns"]![1]!;
        Assert.Contains("FieldSet`1<System.DateTimeOffset>",(string)column["type"]!);
        // .NET が変わって、要素の並びが変わったとき。最後の要素のバイトを1つ変える
        var sample=(string)column["samples"]![3]!;
        column["samples"]![3]=sample[..^1]+(char)(sample[^1]^1);
        File.WriteAllText(manifest,json.ToJsonString());
        using(var transfer=new Transfer(directory,Receipt))
        using(var target=new TimesDatabase(Options(Path.Combine(root,"changed")))){
            Assert.Contains("列 Points の値を書く形が",DatabaseAssertions.Throws<InvalidDataException>(()=>transfer.Import(target,default)).Message);
        }
    }
    public static TheoryData<string,string> Damages=>new(){
        {"行の中身","検査用の数の和"},{"読めない値","1 行目を読めません"},{"行の長さ","長さが正しくありません"},{"途中で切れる","途中で切れています"},{"最後の1バイト","途中で切れています"},
        {"行が足りない","件数が違います"},{"終わりの件数","件数が違います"},{"終わりの和","検査用の数の和"},{"後ろに余分","余分なデータ"},
        {"先頭の印","先頭が正しくありません"},{"表のファイルの入れ替え","先頭が正しくありません"},
        {"目録の件数","件数が違います"},{"目録の和","検査用の数の和"},{"目録の列","列が違います"},{"目録の見本","列 At の値を書く形が"},{"目録の表","表が一致しません"},
        {"目録がない","目録がありません"},{"壊れた目録","目録を読めません"},{"違う番号","書き出しの形式は 2"},{"違う DB","取り込む対象と一致しません"},{"余分なファイル","目録と一致しません"}
    };
    [Theory,MemberData(nameof(Damages)),Trait("Category","Integration")]public void Import_Damaged(string damage,string message){
        var root=TestPath.Directory<RowTransfer>(nameof(Import_Damaged),damage);
        var directory=ExportSamples(root);
        Damage(directory,damage);
        var receipt=Receipt;
        if(damage=="違う DB"){
            receipt="別の DB";
        }else{
        }
        using(var target=new SampleDatabase(Options(Path.Combine(root,"target")))){
            var error=DatabaseAssertions.Throws<InvalidDataException>(()=>{
                using var transfer=new Transfer(directory,receipt);
                transfer.Import(target,default);
            });
            Assert.Contains(message,error.Message);
        }
    }
    [Fact,Trait("Category","Integration")]public void Verify(){
        var root=TestPath.Directory<RowTransfer>(nameof(Verify));
        var directory=ExportSamples(root);
        using var transfer=new Transfer(directory,Receipt);
        using var target=new SampleDatabase(Options(Path.Combine(root,"target")));
        transfer.Import(target,default);
        transfer.Verify(target,default);
        {
            // 開き直した DB に、余分な行がある
            using(var transaction=target.BeginTransaction()){
                target.Rows.Insert(Second with{Id=3});
                transaction.Commit();
            }
            Assert.Contains("行数は 3",DatabaseAssertions.Throws<InvalidDataException>(()=>transfer.Verify(target,default)).Message);
        }
        {
            // 件数は同じで、行の値が違う
            using(var transaction=target.BeginTransaction()){
                target.Rows.Delete(3);
                target.Rows[2]=Second with{Text=""};
                transaction.Commit();
            }
            Assert.Contains("一致しません",DatabaseAssertions.Throws<InvalidDataException>(()=>transfer.Verify(target,default)).Message);
        }
    }
    private static string ExportSamples(string root){
        var directory=Path.Combine(root,"out");
        using var source=new SampleDatabase(Options(Path.Combine(root,"source")));
        Fill(source);
        Transfer.Export(source,directory,Receipt);
        return directory;
    }
    private static void Fill(SampleDatabase database){
        using var transaction=database.BeginTransaction();
        database.Rows.Insert(First);
        database.Rows.Insert(Second);
        transaction.Commit();
    }
    private static void Damage(string directory,string damage){
        var rows=Path.Combine(directory,"table-0002.rows");
        var other=Path.Combine(directory,"table-0001.rows");
        var manifest=Path.Combine(directory,"manifest.json");
        var bytes=File.ReadAllBytes(rows);
        // 1行目の長さは16から、値は20から。終わりは後ろの28バイト
        var end=bytes.Length-28;
        void Change(Action<JsonNode> change){
            var json=JsonNode.Parse(File.ReadAllText(manifest))!;
            change(json);
            File.WriteAllText(manifest,json.ToJsonString());
        }
        switch(damage){
            case "行の中身":
                // Id の値。バイトとしては正しく読める
                bytes[22]^=0x40;
                break;
            case "読めない値":
                bytes[20]=9;
                break;
            case "行の長さ":
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16),-5);
                break;
            case "途中で切れる":
                bytes=bytes[..(end-3)];
                break;
            case "最後の1バイト":
                bytes=bytes[..^1];
                break;
            case "行が足りない":
                bytes=[..bytes[..16],..bytes[(20+BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)))..]];
                break;
            case "終わりの件数":
                bytes[end+4]++;
                break;
            case "終わりの和":
                bytes[^1]^=1;
                break;
            case "後ろに余分":
                bytes=[..bytes,0];
                break;
            case "先頭の印":
                bytes[0]^=1;
                break;
            case "表のファイルの入れ替え":
                bytes=File.ReadAllBytes(other);
                break;
            case "目録の件数":
                Change(static json=>json["tables"]![1]!["rows"]=1);
                break;
            case "目録の和":
                Change(static json=>json["tables"]![1]!["check"]=new string('0',32));
                break;
            case "目録の列":
                Change(static json=>json["tables"]![1]!["columns"]![0]!["type"]="System.Int64");
                break;
            case "目録の見本":
                // 版が変わって、同じ値を違うバイトで書くようになったとき
                Change(static json=>json["tables"]![1]!["columns"]![2]!["samples"]![2]="0180FF2EC31563DF080000");
                break;
            case "目録の表":
                Change(static json=>json["tables"]![1]!["name"]="Missing");
                break;
            case "目録がない":
                File.Delete(manifest);
                break;
            case "壊れた目録":
                File.WriteAllText(manifest,File.ReadAllText(manifest)[..^20]);
                break;
            case "違う番号":
                Change(static json=>json["exportFormat"]=2);
                break;
            case "違う DB":
                break;
            case "余分なファイル":
                File.WriteAllText(Path.Combine(directory,"table-0003.rows"),"");
                break;
            default:
                throw new ArgumentException(damage);
        }
        File.WriteAllBytes(rows,bytes);
    }
    private static readonly Place[] Places=[
        new(1,SqlHierarchyId.Parse("/1/2/"),SqlHierarchyId.GetRoot(),SqlGeometry.Point(10,20,0),SqlGeography.Point(35,139,4326)),
        new(2,SqlHierarchyId.Null,null,SqlGeometry.Null,SqlGeography.Null),
        new(3,SqlHierarchyId.GetRoot(),SqlHierarchyId.Parse("/3.1/-2/"),SqlGeometry.Point(-0.5,1e300,3857),SqlGeography.Point(-90,180,4326))
    ];
    private static string Describe(Place place)=>string.Join(" | ",place.Id,Text(place.Node),Text(place.Optional),Text(place.Shape),Text(place.Location));
    private static string Text(object? value)=>value switch{
        null=>"なし",
        SqlGeometry{IsNull:false} shape=>$"{shape.STSrid.Value} {shape.STX.Value:R} {shape.STY.Value:R}",
        SqlGeography{IsNull:false} location=>$"{location.STSrid.Value} {location.Lat.Value:R} {location.Long.Value:R}",
        System.Data.SqlTypes.INullable{IsNull:true}=>"NULL",
        _=>value.ToString()!
    };
    internal enum Level:short{High=300}
    internal readonly record struct Address(string City,int Number);
    internal readonly record struct Sample(int Id,string? Text,DateTimeOffset At,DateTime When,DateOnly Day,TimeOnly Time,TimeSpan Span,decimal Amount,Guid Code,double Rate,float Ratio,Half Small,
        Int128 Wide,UInt128 Unsigned,bool Flag,char Letter,byte B,sbyte Sb,short S,ushort Us,uint U,long L,ulong Ul,Level Level,byte[] Data,int? None,int? Some,Address Place);
    internal readonly record struct Place(int Id,SqlHierarchyId Node,SqlHierarchyId? Optional,SqlGeometry Shape,SqlGeography Location);
    internal readonly record struct Times(int Id,FieldSet<DateTimeOffset> Points,FieldSet<string> Tags);
    internal readonly record struct Undecided(int Id,System.Numerics.Complex Value);
    internal sealed class SampleDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Sample> Rows=>this.Table<int,Sample>(static row=>row.Id);
        public Table<int,Address> Others=>this.Table<int,Address>(static row=>row.Number);
        protected override void EnsureTransactionSchema(){
            _=this.Rows;
            _=this.Others;
        }
    }
    internal sealed class PlaceDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Place> Rows=>this.Table<int,Place>(static row=>row.Id);
        protected override void EnsureTransactionSchema()=>_=this.Rows;
    }
    internal sealed class TimesDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Times> Rows=>this.Table<int,Times>(static row=>row.Id);
        protected override void EnsureTransactionSchema()=>_=this.Rows;
    }
    internal sealed class UndecidedDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Undecided> Rows=>this.Table<int,Undecided>(static row=>row.Id);
        protected override void EnsureTransactionSchema()=>_=this.Rows;
    }
}

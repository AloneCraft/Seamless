using Seamless.Database;
using Seamless.Database.Query;
namespace Seamless.Database.Gateway.Tests.手書きのDB;
// 生成器を通さない手書きの Container(試験専用)。表のプロパティや取引の表の一覧を手で書く旧来の形を確かめる。
// DB の生成器は目印(DatabaseGenerator)のある名前空間の Container を partial 必須(SDB014)として処理するので、目印の無いこの名前空間に置く。
internal sealed class Legacy:DatabaseContainer{
    public const string GeneratedSchemaFingerprint="fingerprint";
}
/// <summary>論理カタログと可変行を、同一の既存 SharedV2 取引へ事前登録する試験専用のコンテナ。</summary>
internal sealed class RuntimeSchemaFixture(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<RuntimeSchemaKey,RuntimeSchemaRecord> Catalog=>this.Table<RuntimeSchemaKey,RuntimeSchemaRecord>(static item=>item.Key,"runtime.catalog");
    public Table<RuntimeDataKey,RuntimeDataRecord> Rows=>this.Table<RuntimeDataKey,RuntimeDataRecord>(static item=>item.Key,"runtime.rows");
    protected override void EnsureTransactionSchema(){_=this.Catalog;_=this.Rows;}
}
internal sealed class RuntimeSqlCatalogFixture(DatabaseContainerOptions options,string identity="test-schema-v1"):RuntimeSqlDatabaseContainer(options,identity){
    protected override void EnsureTransactionSchema(){}
}
internal sealed class MixedMetadataDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<RuntimeTypedKey,MixedMetadataRow> Mixed=>this.Table<RuntimeTypedKey,MixedMetadataRow>(static row=>new(row.ObjectId));
    protected override void EnsureTransactionSchema(){_=this.Mixed;}
}

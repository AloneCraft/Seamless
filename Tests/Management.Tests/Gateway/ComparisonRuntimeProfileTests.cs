using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests{

public sealed class ComparisonRuntimeProfileTests{
    [Fact]
    public void LegacyManifestRejectsRuntimeTypeAndKeepsFallback(){
        var type=typeof(手書きのDB.Legacy.DatabaseContainer);var item=new ComparisonDatabase("legacy","Legacy","fingerprint",true,new DatabaseCatalog("legacy",[]),[]){GeneratedNamespace=type.Namespace};
        ComparisonHost.ValidateRuntimeProfile(item,type,DatabaseContainerOptions.InMemory);
        Assert.Throws<InvalidDataException>(()=>ComparisonHost.ValidateRuntimeProfile(item with{RuntimeSqlEnabled=true},type,DatabaseContainerOptions.InMemory));
        Assert.Throws<InvalidDataException>(()=>ComparisonHost.ValidateRuntimeProfile(item with{Fingerprint="bad"},type,DatabaseContainerOptions.InMemory));
        Assert.Equal("legacy.DatabaseContainer",new ComparisonDatabase("legacy","legacy","f",true,new DatabaseCatalog("legacy",[]),[]).TypeFullName);
    }
    [Fact]
    // 旧方式(DatabaseTransactionMode)は 2026-11-12 に削除したので、取引の方式を確かめる検査はもう無い。
    public void RuntimeManifestRequiresRuntimeSqlAndMatchingType(){
        var type=typeof(Seamless.Generated.Profile_RuntimeSqlV1.DatabaseContainer);
        var item=new ComparisonDatabase("fixture","Profile_RuntimeSqlV1","fingerprint",false,new DatabaseCatalog("fixture",[]),[]){GeneratedNamespace=type.Namespace,RuntimeSqlEnabled=true};
        ComparisonHost.ValidateRuntimeProfile(item,type,DatabaseContainerOptions.InMemory );
        Assert.Throws<InvalidDataException>(()=>ComparisonHost.ValidateRuntimeProfile(item with{RuntimeSqlEnabled=false},type,DatabaseContainerOptions.InMemory));
        Assert.Throws<InvalidDataException>(()=>ComparisonHost.ValidateRuntimeProfile(item with{GeneratedNamespace="wrong"},type,DatabaseContainerOptions.InMemory ));
    }
}
}
namespace Seamless.Database.Gateway.Tests.手書きのDB.Legacy{
    internal sealed class DatabaseContainer:global::Seamless.Database.DatabaseContainer{
        public const string GeneratedSchemaFingerprint="fingerprint";
    }
}
namespace Seamless.Generated.Profile_RuntimeSqlV1{
    internal sealed class DatabaseContainer:RuntimeSqlDatabaseContainer{
        public const string GeneratedSchemaFingerprint="fingerprint";
        public DatabaseContainer(DatabaseContainerOptions options):base(options,"fingerprint"){}
        protected override void EnsureTransactionSchema(){}
    }
}

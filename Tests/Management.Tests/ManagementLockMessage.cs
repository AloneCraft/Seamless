using Seamless.Management.Server;

namespace Management.Tests;

// 管理領域の錠を他がつかんでいるとき、サーバーの起動は英語の例外文ではなく、
// 何が動いているかを伝える日本語の案内で失敗する。錠の場所も文に残る。
public sealed class ManagementLockMessage{
    [Fact]public void OpeningALockedStoreExplainsWhatToStop(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??throw new InvalidOperationException("A test root is required."),"lock-message-"+Guid.NewGuid().ToString("N"));
        try{
            using(ManagementStore.Initialize(root,"admin","LockMessagePassword-123")){}
            var path=Path.Combine(root,"management.lock");
            using(new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
                var failure=Assert.Throws<IOException>(()=>new ManagementStore(root));
                Assert.Contains("排他取得できません",failure.Message);
                Assert.Contains("配置処理",failure.Message);
                Assert.Contains("'"+path+"'",failure.Message);
                if(OperatingSystem.IsWindows()){Assert.Equal(unchecked((int)0x80070020),failure.HResult);}
            }
            using var reopened=new ManagementStore(root);Assert.NotEqual(Guid.Empty,reopened.InstanceId);
        }finally{try{Directory.Delete(root,true);}catch(IOException){}}
    }
}

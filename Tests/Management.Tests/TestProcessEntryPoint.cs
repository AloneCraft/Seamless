namespace Management.Tests;

internal static class TestProcessEntryPoint{
    public static Task<int> Main(string[] arguments){
        if(arguments is ["--restore-interruption",var solution,var root,var id,var phase]){
            Seamless.Management.Server.IdeRestore.Switch(solution,root,Guid.Parse(id),checkpoint:point=>{
                if(point==phase){System.Diagnostics.Process.GetCurrentProcess().Kill();}
            });
            return Task.FromResult(1);
        }
        if(arguments.Length>0&&arguments[0] is "gateway-process-kill" or "--transport-probe" or "--record-owned-tls-client" or "--record-owned-ipc-client"){
            return global::Seamless.Database.Gateway.Tests.GatewayCrashEntryPoint.Main(arguments);
        }
        if(arguments.Length>0&&arguments[0]=="runtime-row-placement-kill"){
            return Task.FromResult(global::Seamless.Database.Gateway.Tests.RuntimeRowPlacementRecovery.RunWorker(arguments));
        }
        if(arguments.Length>0&&arguments[0]=="--datagrip-view-fixture"){
            return global::Seamless.Database.Gateway.Tests.DataGripViewFixture.Run(arguments);
        }
        if(arguments.Length>0&&arguments[0]=="--join-lookup-resources"){
            return global::Test.Management.JoinLookupResourceProbe.Run(arguments[1..]);
        }
        if(arguments is ["--migration-old",var step,var migrationRoot]){
            return DatabaseMigration.RunOldStepAsync(step,migrationRoot);
        }
        return Task.FromResult(CrashProbe.Main(arguments));
    }
}

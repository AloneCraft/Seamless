namespace Seamless.Management;

internal static class ManagerProgram{
    public static Task<int> Main(string[] args){
        if(args is ["--stage-template-solution",var staging,var destination]){
            try{Directory.Move(Path.GetFullPath(staging),Path.GetFullPath(destination));}
            catch(IOException) when(File.Exists(Path.Combine(destination,"Directory.Build.props"))){
                // 別の発行が先に配置したソースを維持する。
            }
            return Task.FromResult(0);
        }
        return global::Seamless.Management.Server.Program.Main(args);
    }
}

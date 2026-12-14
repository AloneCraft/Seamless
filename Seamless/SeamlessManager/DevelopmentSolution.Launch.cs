using System.Text.Json;
namespace Seamless.Management;
internal static partial class DevelopmentSolution{
    private const string ServerProgram="""
        using System;
        using System.IO;
        using System.Linq;
        using System.Reflection;
        using System.Threading;
        using System.Threading.Tasks;
        using Seamless.Management;
        using Seamless.Management.Server;
        using var stop=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
        var server=Assembly.GetExecutingAssembly();
        var configuration=server.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var compiler=server.GetCustomAttributes<AssemblyMetadataAttribute>().Single(item=>item.Key=="SeamlessCompilerOptimization").Value!;
        if(args.Length!=2||args[0] is not ("--development" or "--root")){
            throw new ArgumentException("IDE から起動するか、--root で運用中の管理領域を明示してください。");
        }
        var root=Path.GetFullPath(args[1]);
        var development=args[0]=="--development";
        await using var host=development
            ?await ManagementApplicationHost.StartDevelopmentAsync(root,configuration,Path.Combine(AppContext.BaseDirectory,"Database","Seamless.UserDatabase.dll"),compiler,stop.Token)
            :await ManagementApplicationHost.OpenAsync(new ManagementHostOptions(root,ManagementExecutionMode.Server){Certificate=Path.Combine(root,"server.pfx")},stop.Token);
        // ここで host.Operations と stop.Token を使って独自の処理を開始できます。
        if(development){ManagerBrowserLauncher.Open(host.Manager.Sessions.CreateLaunch());}
        try{await Task.Delay(Timeout.Infinite,stop.Token);}
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        """;
    private const string ClientProgram="""
        using System;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Seamless.Management;
        const string databaseId=@database@;
        using var stop=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
        if(args.Length!=2||args[0] is not ("--development" or "--root")){
            throw new ArgumentException("IDE から起動するか、--root で接続先の管理領域を明示してください。");
        }
        var root=Path.GetFullPath(args[1]);
        if(args[0]=="--development"){root=Path.Combine(root,".seamless","test");}
        LocalServerConnection? endpoint;
        using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token)){
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            while((endpoint=LocalServerConnection.Read(root)) is null){await Task.Delay(200,deadline.Token);}
        }
        using var connection=ManagementClient.ForLocalPipe(endpoint.GetPipeEndpoint()??throw new InvalidDataException("所有者用の接続先がありません。"));
        var server=await connection.InfoAsync(stop.Token);
        if(server.InstanceId!=endpoint.InstanceId){throw new InvalidOperationException("接続先のサーバーが変わりました。");}
        var publication=await connection.GetDefinitionAsync(databaseId,stop.Token);
        Console.WriteLine($"{publication.Definition.Database} v{publication.Version}  PID {endpoint.Pid}");
        // database. の補完から、公開されたビューと関数を選べます。
        var database=new Seamless.Generated.DatabaseClient(connection,databaseId);
        """;
    private static void WriteLaunch(string root,string name){
        var json=new JsonSerializerOptions{WriteIndented=true,DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull};
        void Write(string path,object value)=>File.WriteAllText(Path.Combine(root,path),JsonSerializer.Serialize(value,json));
        string[] programs=["Server","Client"];
        const string both="Server + Manager + Client";
        const string server="Server + Manager";
        const string attach="実行中の Server にアタッチ";
        foreach(var program in programs){
            Directory.CreateDirectory(Path.Combine(root,program,"Properties"));
            var profiles=new Dictionary<string,object>{
                [program]=new{commandName="Project",workingDirectory="$(MSBuildProjectDirectory)/..",commandLineArgs="--development ."}
            };
            if(program=="Server"){profiles[attach]=new{commandName="SeamlessAttach"};}
            Write(program+"/Properties/launchSettings.json",new{profiles});
        }
        object Project(string program,string? target=null)=>new{Path=program+"\\"+program+".csproj",Action="Start",DebugTarget=target??program};
        Write(name+".slnLaunch",new[]{
            new{Name=server,Projects=new[]{Project("Server")}},
            new{Name=both,Projects=new[]{Project("Server"),Project("Client")}},
            new{Name="Client",Projects=new[]{Project("Client")}},
            new{Name=attach,Projects=new[]{Project("Server",attach)}}
        });
        // 同時起動の各プロセスと事前ビルドが、同じワークスペースの選択を読む。
        Write(".vscode/settings.json",new Dictionary<string,string>{
            ["seamless.buildConfiguration"]=DefaultConfiguration,["seamless.compilerOptimization"]="Default"
        });
        const string profile="${config:seamless.buildConfiguration}";
        const string compiler="${config:seamless.compilerOptimization}";
        const string build="Build Server + Client";
        const string serverBuild="Build Server";
        object TaskFor(string program,string label,bool primary)=>new{
            label,type="process",command="dotnet",
            args=new[]{"build",program+"/"+program+".csproj","-c",profile,"-p:SeamlessCompilerOptimization="+compiler},
            problemMatcher=new[]{"$msCompile"},group=new{kind="build",isDefault=primary}
        };
        Write(".vscode/tasks.json",new{version="2.0.0",tasks=new[]{TaskFor("Server",serverBuild,false),TaskFor("Client",build,true)}});
        object Launch(string program,string title,int order,bool group)=>new{
            name=title,type="coreclr",request="launch",cwd="${workspaceFolder}",args=new[]{"--development","."},
            program="${workspaceFolder}/"+program+"/bin/"+profile+"/"+compiler+"/net10.0/Seamless.User"+program+".dll",
            preLaunchTask=group?null:program=="Server"?serverBuild:build,console="integratedTerminal",justMyCode=false,presentation=new{order,hidden=group}
        };
        Write(".vscode/launch.json",new{
            version="0.2.0",
            configurations=new[]{
                Launch("Server",server,1,false),Launch("Client","Client",3,false),
                (object)new{name=attach,type="coreclr",request="attach",processId="${command:seamless.attachServer}",justMyCode=false,presentation=new{order=4}},
                Launch("Server","Server (同時起動)",5,true),Launch("Client","Client (同時起動)",6,true)
            },
            compounds=new[]{new{name=both,configurations=new[]{"Server (同時起動)","Client (同時起動)"},preLaunchTask=build,stopAll=true,presentation=new{order=2}}}
        });
    }
}

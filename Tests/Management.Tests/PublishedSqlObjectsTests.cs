using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Database.Compilation;
namespace Management.Tests;

/// <summary>IDE でビルドした DB の C# の本文を、Server の DLL に埋め込まれた資源から読めることを確かめる。</summary>
public sealed class PublishedSqlObjectsTests{
    [Fact]
    public void ServerSourceKeepsPathsTextAndCompilerSettings(){
        var context=new AssemblyLoadContext("PublishedSqlObjects",true);
        try{
            var database=Compile(context,"Shop.Schema",[]).GetType("Entry")!;
            var server=Compile(context,"Shop.Server",[
                ("Seamless.DatabaseSourceSettings/Shop.Schema","CheckOverflow=True;TRACE;DEBUG;;SHOP\r\n"),
                (@"Seamless.DatabaseSource/Shop.Schema/Tables\注文.cs","// 注文の表\n"),
                ("Seamless.DatabaseSource/Shop.Schema/Db.cs","// DB\n"),
                // 名前の前半が同じ別の DB の本文は混ぜない。
                ("Seamless.DatabaseSource/Shop.Schema.Old/Db.cs","// 別の DB\n")
            ]);
            var source=PublishedSqlObjects.ReadSource(database,server)!;
            Assert.Equal([("Db.cs","// DB\n"),("Tables/注文.cs","// 注文の表\n")],source.Files.Select(static file=>(file.Path,file.Content)).OrderBy(static file=>file.Path,StringComparer.Ordinal));
            Assert.Equal(["TRACE","DEBUG","SHOP"],source.Defines);
            Assert.True(source.CheckOverflow);
            // 設定に値が無いプロジェクト。
            source=PublishedSqlObjects.ReadSource(database,Compile(context,"Empty.Server",[("Seamless.DatabaseSourceSettings/Shop.Schema","CheckOverflow=")]))!;
            Assert.Empty(source.Files);
            Assert.Empty(source.Defines);
            Assert.False(source.CheckOverflow);
            // 別の DB だけを持つ Server と、Server が無い場合は「本文なし」になる。
            Assert.Null(PublishedSqlObjects.ReadSource(database,Compile(context,"Other.Server",[("Seamless.DatabaseSourceSettings/Shop.Schema.Old","CheckOverflow=")])));
            Assert.Null(PublishedSqlObjects.ReadSource(database,null));
        }finally{context.Unload();}
    }

    // 製品のビルドの定義をそのまま使い、本文が Server だけに入ることを確かめる。
    [Fact]
    public async Task BuildEmbedsTheSchemaSourceOnlyInTheServer(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"embedded-source-"+Guid.NewGuid().ToString("N"));
        var targets=Path.Combine(RepositoryRoot(),"tools","build","SingleFileCompilation.targets");
        void Write(string path,string text){
            path=Path.Combine(root,path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,text);
        }
        string Project(string properties,string items)=>$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework>{properties}</PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
              <Import Project="{targets}" />
            </Project>
            """;
        const string reference="""<ProjectReference Include="../Shop.Schema/Shop.Schema.csproj" />""";
        Write("Directory.Build.props","<Project/>");
        Write("Directory.Build.targets","<Project/>");
        Write("Shop.Schema/Shop.Schema.csproj",Project("<ImplicitUsings>enable</ImplicitUsings><CheckForOverflowUnderflow>true</CheckForOverflowUnderflow><DefineConstants>$(DefineConstants);SHOP</DefineConstants>",""));
        Write("Shop.Schema/Entry.cs","public static class Entry;\n");
        Write("Shop.Schema/Tables/Orders.cs","// 注文の表\n");
        Write("Shop.Server/Shop.Server.csproj",Project("<OutputType>Exe</OutputType><SeamlessServerProject>true</SeamlessServerProject>",reference));
        Write("Shop.Server/Program.cs","return;\n");
        Write("Shop.Client/Shop.Client.csproj",Project("",reference));
        Write("Shop.Client/Client.cs","public static class Client;\n");
        foreach(var name in new[]{"Shop.Server","Shop.Client"}){
            var start=new ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var argument in new[]{"build",Path.Combine(root,name,name+".csproj"),"-nologo","-v:q"}){start.ArgumentList.Add(argument);}
            using var process=Process.Start(start)!;
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error=process.StandardError.ReadToEndAsync(timeout.Token);
            try{await process.WaitForExitAsync(timeout.Token);}
            finally{if(!process.HasExited){process.Kill(entireProcessTree:true);}}
            Assert.True(process.ExitCode==0,await output+await error);
        }
        var context=new AssemblyLoadContext("EmbeddedSource",true);
        try{
            Assembly Load(string project,string name)=>context.LoadFromStream(new MemoryStream(File.ReadAllBytes(Path.Combine(root,project,"bin","Debug","net10.0",name+".dll"))));
            var database=Load("Shop.Schema","Shop.Schema");
            var source=PublishedSqlObjects.ReadSource(database.GetType("Entry")!,Load("Shop.Server","Shop.Server"))!;
            Assert.Equal(["Entry.cs","GlobalUsings.g.cs","Tables/Orders.cs"],source.Files.Select(static file=>file.Path).Order(StringComparer.Ordinal));
            Assert.Equal("// 注文の表\n",source.Files.Single(static file=>file.Path=="Tables/Orders.cs").Content);
            Assert.Contains("System.Linq",source.Files.Single(static file=>file.Path=="GlobalUsings.g.cs").Content,StringComparison.Ordinal);
            Assert.Contains("SHOP",source.Defines);
            Assert.Contains("NET10_0",source.Defines);
            Assert.True(source.CheckOverflow);
            Assert.Empty(database.GetManifestResourceNames());
            Assert.Empty(Load("Shop.Client","Shop.Client").GetManifestResourceNames());
        }finally{context.Unload();}
    }

    private static string RepositoryRoot(){
        // 出力先をリポジトリの外に置くビルドでも見つかるように、指定があればその場所から探す。
        for(var folder=new DirectoryInfo(Environment.GetEnvironmentVariable("SEAMLESS_SOURCE_REPOSITORY")??AppContext.BaseDirectory);folder is not null;folder=folder.Parent){
            if(File.Exists(Path.Combine(folder.FullName,"tools","build","SingleFileCompilation.targets"))){return folder.FullName;}
        }
        throw new DirectoryNotFoundException("リポジトリの場所が分かりません。");
    }

    private static Assembly Compile(AssemblyLoadContext context,string name,(string Name,string Text)[] resources){
        var compilation=CSharpCompilation.Create(name,[CSharpSyntaxTree.ParseText("public static class Entry;")],[MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],new(OutputKind.DynamicallyLinkedLibrary));
        using var image=new MemoryStream();
        var result=compilation.Emit(image,manifestResources:resources.Select(static resource=>new ResourceDescription(resource.Name,()=>new MemoryStream(Encoding.UTF8.GetBytes(resource.Text)),true)));
        Assert.True(result.Success,string.Join(Environment.NewLine,result.Diagnostics));
        image.Position=0;
        return context.LoadFromStream(image);
    }
}

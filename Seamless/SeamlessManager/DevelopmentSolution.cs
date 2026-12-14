using System.Text.Json;
using System.Xml.Linq;
namespace Seamless.Management;
internal static partial class DevelopmentSolution{
    private const string DatabaseTargets="Seamless.Database.targets";
    internal const string DefaultConfiguration="Debug-O0";
    internal static readonly string[] Profiles=["Debug-O0","Debug-O1","Debug-O2","Debug-O3","Release-O0","Release-O1","Release-O2","Release-O3"];
    internal static string? RootFor(string projectPath){
        if(!Path.GetFileName(projectPath).Equals("Server.csproj",StringComparison.OrdinalIgnoreCase)){return null;}
        var server=Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        if(!Path.GetFileName(server).Equals("Server",StringComparison.OrdinalIgnoreCase)||!File.Exists(Path.Combine(server,DatabaseTargets))){return null;}
        return Path.GetDirectoryName(server);
    }
    internal static string Create(string root,string name,string version,Definition definition){
        var server=Directory.CreateDirectory(Path.Combine(root,"Server")).FullName;
        var client=Directory.CreateDirectory(Path.Combine(root,"Client")).FullName;
        Directory.CreateDirectory(Path.Combine(server,"Database"));
        // VS の二つ目の構成セレクターを Server と Client の共通設定にする。実行アーキテクチャは全て AnyCPU。
        (string Label,string Mode)[] modes=[("C# Default (標準)","Default"),("C# On (オン)","On"),("C# Off (オフ)","Off")];
        XElement Project(string path)=>new("Project",new XAttribute("Path",path),modes.Select(mode=>
            new XElement("Platform",new XAttribute("Solution","*|"+mode.Label),new XAttribute("Project","CSharp"+mode.Mode))));
        var solution=new XElement("Solution",new XElement("Configurations",
            Profiles.Select(profile=>new XElement("BuildType",new XAttribute("Name",profile))),
            modes.Select(mode=>new XElement("Platform",new XAttribute("Name",mode.Label)))),
            Project("Server/Server.csproj"),Project("Client/Client.csproj"));
        solution.Save(Path.Combine(root,name+".slnx"));
        File.WriteAllText(Path.Combine(root,"Directory.Build.props"),Properties.Replace("@profiles@",string.Join(';',Profiles)));
        // 配布フィードは検証済みの固定版 [version] を返す。開発用の版番号だけに括弧を補う。
        var sdkVersion=version.StartsWith('[')?version:"["+version+"]";
        var targets=new XElement("Project",new XElement("ItemGroup",
            new XElement("PackageReference",new XAttribute("Include","Seamless"),new XAttribute("GeneratePathProperty","true"),new XAttribute("Version",sdkVersion)),
            new XElement("FrameworkReference",new XAttribute("Include","Microsoft.AspNetCore.App"),new XAttribute("Condition","'$(MSBuildProjectName)' == 'Client'"))),
            new XElement("Target",new XAttribute("Name","CheckSeamlessProfile"),new XAttribute("BeforeTargets","PrepareForBuild"),
                new XElement("Error",new XAttribute("Condition",string.Join(" and ",Profiles.Select(p=>"'$(Configuration)' != '"+p+"'"))),new XAttribute("Text","構成は Debug-O0 ～ Release-O3 から選択してください。")),
                new XElement("Error",new XAttribute("Condition","'$(SeamlessCompilerOptimization)' != 'Default' and '$(SeamlessCompilerOptimization)' != 'On' and '$(SeamlessCompilerOptimization)' != 'Off'"),new XAttribute("Text","SeamlessCompilerOptimization は Default、On、Off のいずれかです。")),
                new XElement("Error",new XAttribute("Condition","'$(Configuration)' != '$(SeamlessFlavor)-O$(SeamlessOptimizationLevel)'"),new XAttribute("Text","DB の最適化段階と選択中の構成が一致しません。"))));
        targets.Save(Path.Combine(root,"Directory.Build.targets"));
        var project=Path.Combine(server,"Server.csproj");
        File.WriteAllText(project,ServerProject);
        var database=XElement.Parse(DatabaseBuild);
        database.Element("PropertyGroup")!.Add(new XElement("DefineConstants","$(DefineConstants);"+string.Join(';',definition.Source.Defines??[])));
        database.Save(Path.Combine(server,DatabaseTargets));
        File.WriteAllText(Path.Combine(server,"Program.cs"),ServerProgram);
        File.WriteAllText(Path.Combine(client,"Client.csproj"),ClientProject);
        File.WriteAllText(Path.Combine(client,"Program.cs"),ClientProgram.Replace("@database@",JsonSerializer.Serialize(definition.Id)));
        WriteLaunch(root,name);
        return project;
    }
    private const string Properties="""
        <Project TreatAsLocalProperty="Configuration">
          <PropertyGroup>
            <Configurations>@profiles@</Configurations>
            <Platforms>CSharpDefault;CSharpOn;CSharpOff</Platforms>
            <PlatformTarget>AnyCPU</PlatformTarget>
            <Configuration Condition="'$(Configuration)' == 'Release' and '$(_IsPublishing)' == 'true'">Release-O3</Configuration>
            <Configuration Condition="'$(Configuration)' == ''">Debug-O0</Configuration>
            <SeamlessFlavor>$(Configuration.Split('-')[0])</SeamlessFlavor>
            <SeamlessOptimizationLevel>$([System.Text.RegularExpressions.Regex]::Match('$(Configuration)', '[0-3]$').Value)</SeamlessOptimizationLevel>
            <SeamlessCompilerOptimization Condition="'$(SeamlessCompilerOptimization)' == '' and '$(Platform)' == 'CSharpOn'">On</SeamlessCompilerOptimization>
            <SeamlessCompilerOptimization Condition="'$(SeamlessCompilerOptimization)' == '' and '$(Platform)' == 'CSharpOff'">Off</SeamlessCompilerOptimization>
            <SeamlessCompilerOptimization Condition="'$(SeamlessCompilerOptimization)' == ''">Default</SeamlessCompilerOptimization>
            <Optimize>false</Optimize>
            <Optimize Condition="'$(SeamlessCompilerOptimization)' == 'On' or ('$(SeamlessCompilerOptimization)' == 'Default' and '$(SeamlessFlavor)' == 'Release')">true</Optimize>
            <!-- DB の最適化段階だけを変えたとき、RELEASE_O3 などの暗黙の条件でソースを切り替えない。 -->
            <DisableImplicitConfigurationDefines>true</DisableImplicitConfigurationDefines>
            <DefineConstants Condition="'$(SeamlessFlavor)' == 'Debug'">$(DefineConstants);DEBUG</DefineConstants>
            <TargetFramework>net10.0</TargetFramework>
            <LangVersion>14</LangVersion>
            <Nullable>enable</Nullable>
            <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
            <InterceptorsNamespaces>$(InterceptorsNamespaces);Intercept</InterceptorsNamespaces>
            <DebugType>portable</DebugType>
            <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
            <CopyOutputSymbolsToPublishDirectory Condition="'$(SeamlessFlavor)' == 'Release'">false</CopyOutputSymbolsToPublishDirectory>
            <SeamlessProfile>$(Configuration)/$(SeamlessCompilerOptimization)</SeamlessProfile>
            <OutputPath>bin/$(SeamlessProfile)/</OutputPath>
            <IntermediateOutputPath>obj/$(SeamlessProfile)/</IntermediateOutputPath>
            <SeamlessDatabaseDirectory>$(MSBuildThisFileDirectory)Server/bin/$(SeamlessProfile)/$(TargetFramework)/Database/</SeamlessDatabaseDirectory>
            <SeamlessDatabaseSourceRoot>$(MSBuildThisFileDirectory)Server/Database/</SeamlessDatabaseSourceRoot>
          </PropertyGroup>
          <ItemGroup>
            <AssemblyMetadata Include="SeamlessCompilerOptimization" Value="$(SeamlessCompilerOptimization)" />
            <AssemblyMetadata Include="SeamlessOptimizationLevel" Value="$(SeamlessOptimizationLevel)" />
            <CompilerVisibleProperty Include="SeamlessOptimizationLevel" />
            <CompilerVisibleProperty Include="SeamlessDatabaseBuild" />
            <CompilerVisibleProperty Include="SeamlessDatabaseSourceRoot" />
          </ItemGroup>
        </Project>
        """;
    private const string ServerProject="""
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <AssemblyName>Seamless.UserServer</AssemblyName>
            <OutputType>Exe</OutputType>
            <RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>
          </PropertyGroup>
          <ItemGroup Condition="'$(SeamlessDatabaseBuild)' != 'true' and '$(PkgSeamless)' != ''">
            <_ManagerAsset Include="$(PkgSeamless)/tools/manager/wwwroot/**/*" Link="wwwroot/%(RecursiveDir)%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
          </ItemGroup>
          <Target Name="ResolveSeamlessManagerAssets" AfterTargets="ResolveProjectStaticWebAssets"
                  Condition="'$(SeamlessDatabaseBuild)' != 'true' and '$(PkgSeamless)' != ''">
            <Error Condition="'@(_ManagerAsset)' == ''" Text="Seamless パッケージに Manager の画面資産がありません。" />
            <DefineStaticWebAssets CandidateAssets="@(_ManagerAsset)" RelativePathPattern="wwwroot/**"
                                   SourceType="Discovered" SourceId="$(PackageId)"
                                   ContentRoot="$(PkgSeamless)/tools/manager/wwwroot/" BasePath="$(StaticWebAssetBasePath)">
              <Output TaskParameter="Assets" ItemName="StaticWebAsset" />
              <Output TaskParameter="Assets" ItemName="_ManagerStaticAsset" />
            </DefineStaticWebAssets>
            <DefineStaticWebAssetEndpoints CandidateAssets="@(_ManagerStaticAsset)" ContentTypeMappings="@(StaticWebAssetContentTypeMapping)">
              <Output TaskParameter="Endpoints" ItemName="StaticWebAssetEndpoint" />
            </DefineStaticWebAssetEndpoints>
          </Target>
          <Import Project="Seamless.Database.targets" />
        </Project>
        """;
    private const string DatabaseBuild="""
        <Project>
          <PropertyGroup Condition="'$(SeamlessDatabaseBuild)' == 'true'">
            <OutputType>Library</OutputType>
            <AssemblyName>Seamless.UserDatabase</AssemblyName>
            <SeamlessManagedDatabase>true</SeamlessManagedDatabase>
            <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
            <EnableDefaultContentItems>false</EnableDefaultContentItems>
            <EnableDefaultEmbeddedResourceItems>false</EnableDefaultEmbeddedResourceItems>
            <StaticWebAssetsEnabled>false</StaticWebAssetsEnabled>
            <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
            <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
            <OutputPath>$(SeamlessDatabaseDirectory)</OutputPath>
            <IntermediateOutputPath>obj/$(SeamlessProfile)/$(TargetFramework)/Database/</IntermediateOutputPath>
          </PropertyGroup>
          <ItemGroup Condition="'$(SeamlessDatabaseBuild)' == 'true' or '$(DesignTimeBuild)' == 'true'">
            <CompilerVisibleProperty Include="SeamlessManagedDatabase" />
            <AdditionalFiles Include="Database/**/*.rel" Exclude="Database/**/bin/**;Database/**/obj/**;Database/**/.seamless/**" />
          </ItemGroup>
          <ItemGroup Condition="'$(SeamlessDatabaseBuild)' == 'true'">
            <Compile Include="Database/**/*.cs" Exclude="Database/**/bin/**;Database/**/obj/**;Database/**/.seamless/**" />
          </ItemGroup>
          <ItemGroup Condition="'$(SeamlessDatabaseBuild)' != 'true' and '$(DesignTimeBuild)' != 'true'">
            <Compile Remove="Database/**/*.cs" />
          </ItemGroup>
          <Target Name="BuildSeamlessDatabase" BeforeTargets="CoreCompile"
                  Condition="'$(SeamlessDatabaseBuild)' != 'true' and '$(DesignTimeBuild)' != 'true'">
            <MSBuild Projects="$(MSBuildProjectFullPath)" Targets="Build"
                     Properties="SeamlessDatabaseBuild=true;Configuration=$(Configuration);SeamlessCompilerOptimization=$(SeamlessCompilerOptimization)"
                     RemoveProperties="OutputPath;OutDir;IntermediateOutputPath;PublishDir;PublishSingleFile;SelfContained;RuntimeIdentifier" />
          </Target>
          <Target Name="CleanSeamlessDatabase" BeforeTargets="Clean" Condition="'$(SeamlessDatabaseBuild)' != 'true'">
            <MSBuild Projects="$(MSBuildProjectFullPath)" Targets="Clean" Properties="SeamlessDatabaseBuild=true" />
          </Target>
        </Project>
        """;
    private const string ClientProject="""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <AssemblyName>Seamless.UserClient</AssemblyName>
            <OutputType>Exe</OutputType>
            <SeamlessClientBuild>true</SeamlessClientBuild>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="../Server/Server.csproj" ReferenceOutputAssembly="false" Private="false" />
            <CompilerVisibleProperty Include="SeamlessClientBuild" />
            <Reference Include="Seamless.UserDatabase" HintPath="$(SeamlessDatabaseDirectory)Seamless.UserDatabase.dll" Private="false" />
          </ItemGroup>
        </Project>
        """;
}

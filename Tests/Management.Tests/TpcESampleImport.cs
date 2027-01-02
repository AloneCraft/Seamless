using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>見本の TPC-E が、SQL Server の TPC_E を取り込んだ結果と同じ定義であることを確かめる。DB は読むだけ。</summary>
public sealed class TpcESampleImport{
    [TpcEDatabaseFact,Trait("Category","LiveSqlServer")]
    public async Task ImportingTheSqlServerDatabaseGivesTheSampleDefinition(){
        var settings=new SqlConnectionStringBuilder(TpcEDatabaseFactAttribute.Connection){InitialCatalog=TpcEDatabaseFactAttribute.Database};
        var catalog=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync(CancellationToken.None,null);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
        var imported=Describe([new(generated.Files.Single().RelativePath,generated.Files.Single().Content)],generated.TypeFullName);
        var sample=Describe([new("TpcE.cs",File.ReadAllText(SamplePath()))],"TpcE.ApplicationDatabase");
        Assert.Equal(33,imported.Rows.Length);
        Assert.Equal(imported.Rows,sample.Rows);
        Assert.Equal(imported.Catalog,sample.Catalog);
    }
    private static string SamplePath([System.Runtime.CompilerServices.CallerFilePath]string source="")=>
        Path.Combine(Path.GetDirectoryName(source)!,"..","..","Samples","SchemaBenchmarks","TpcE.cs");
    // Rows は表ごとの列の名前と C# の型。Catalog はキー、外部キー、照合順序、長さなどを含む SQL の定義。
    private static (string[] Rows,string Catalog) Describe(SourceFile[] files,string typeName){
        using var build=new RuntimeCompiler().Compile(new("tpce",files,[]));
        Assert.True(build.AssemblyBytes.Length>0,string.Join(Environment.NewLine,build.Result.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(typeName,throwOnError:true)!;
            var root=type.Namespace!+".";
            var catalog=Seamless.Database.Compilation.PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,CancellationToken.None);
            var rows=catalog.Schemas.SelectMany(schema=>schema.Tables.Select(table=>{
                var row=type.Assembly.GetType(root+"Tables."+schema.Name+"."+table.Name,throwOnError:true)!;
                return schema.Name+"."+table.Name+"("+string.Join(",",table.Columns.Select(column=>
                    column.Name+" "+row.GetProperty(column.Name)!.PropertyType.ToString().Replace(root,"",StringComparison.Ordinal)))+")";
            })).ToArray();
            return (rows,JsonSerializer.Serialize(catalog.Schemas,new JsonSerializerOptions{WriteIndented=true,Converters={new TypeNames(root)}}));
        }finally{context.Unload();}
    }
    // 両者は名前空間だけが違うので、それを除いた型の名前で比べる。
    private sealed class TypeNames(string root):System.Text.Json.Serialization.JsonConverter<Type>{
        public override Type Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer,Type value,JsonSerializerOptions options)=>
            writer.WriteStringValue(value.ToString().Replace(root,"",StringComparison.Ordinal));
    }
}

/// <summary>接続先の SQL Server に TPC_E があるときだけ流す。</summary>
internal sealed class TpcEDatabaseFactAttribute:FactAttribute{
    internal const string Database="TPC_E";
    internal static string? Connection=>Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION");
    public TpcEDatabaseFactAttribute(){
        this.Skip=new ExternalSqlServerFactAttribute().Skip;
        if(this.Skip is not null){return;}
        using var connection=new SqlConnection(new SqlConnectionStringBuilder(Connection){InitialCatalog="master"}.ConnectionString);
        connection.Open();
        using var command=new SqlCommand("SELECT DB_ID(@name)",connection);
        command.Parameters.AddWithValue("@name",Database);
        if(command.ExecuteScalar() is DBNull){this.Skip="接続先に TPC_E がないため、見本との一致は未検証です。";}
    }
}

using Microsoft.Data.SqlClient;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Tests;
using Service=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class DatabaseExport{
    private static Definition DatabaseWithComputedColumn(){
        var original=NativeWorkflow.Database();
        var source=Assert.Single(original.Source.Files);
        const string computed="""
            public partial int Value{get;}
            public int Amount=>Value*2;
            public string Label=>global::Seamless.Database.SqlServer.Functions.SqlArithmetic.Concat("SO",
                global::Seamless.Database.SqlServer.Functions.ConversionFunctions.IntegerToUnicodeString(this.Id,23))??"*** ERROR ***";
            """;
        return original with{Source=original.Source with{Files=[source with{
            Text=source.Text.Replace("public partial int Value{get;}",computed,StringComparison.Ordinal)
        }]}};
    }
    [Theory]
    [InlineData("SqlServer")]
    [InlineData("PostgreSql")]
    [InlineData("MySql")]
    [InlineData("Oracle")]
    public async Task PreviewListsViewsThatWillBeWritten(string provider){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"export-objects-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=Seamless.Management.DatabaseDesigner.CreateStarterView(DatabaseWithComputedColumn(),"Projected","",
            type=>"return q.Rows.Select(row=>new "+type+"(row.Id));");
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        var request=new DatabaseExportRequest(definition.Database,definition.Id,published.Version,published.ArtifactHash,false,null,null){Provider=provider};
        var preview=await new ExternalTransferService(null,null,new WindowsCredentialStore()).PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(item=>item.Reason)));
        // 画面へ渡す形で確かめる。
        Assert.Contains("{\"Kind\":\"View\",\"Name\":\"dbo.Projected\"}",System.Text.Json.JsonSerializer.Serialize(preview),StringComparison.Ordinal);
    }

    [Fact]
    public void HandwrittenCollationAppliesToManagedCSharpQueries(){
        var source=new SourceSnapshot("1",[new("Query.cs","""
            using System;
            using System.Linq;
            using Seamless.Database;
            namespace Model;
            public readonly record struct Row([property:Collation("Latin1_General_100_CI_AS")] string Name);
            public static class Query{
                public static int[] Run(){
                    Row[] rows=[new("alice"),new("ALICE"),new("Bob")];
                    return [
                        rows.Where(row=>row.Name=="ALICE").Count(),
                        rows.GroupBy(row=>row.Name).Count(),
                        rows.Join(new[]{new Row("ALICE")},row=>row.Name,row=>row.Name,(left,right)=>left).Count(),
                        rows.GroupBy(row=>row.Name,StringComparer.Ordinal).Count(),
                        StringComparer.Ordinal.Equals(rows.OrderBy(row=>row.Name).First().Name,"alice")?1:0
                    ];
                }
            }
            """)],[]);
        using var compiled=new RuntimeCompiler().Compile(source);
        Assert.NotEmpty(compiled.AssemblyBytes);
        Assert.Equal([2,2,2,3,1],Assert.IsType<int[]>(compiled.InvokeStatic("Model.Query","Run")));
    }

    [Fact]
    public async Task ExportPreviewWarnsWhenSqlServerWouldContinueAfterAnError(){
        const string first="UPDATE dbo.Items SET Value=1 WHERE Id=@id;";
        const string second="UPDATE dbo.Items SET Value=2 WHERE Id=@id;";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")??Path.GetTempPath(),"export-notice-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false){UseSdkBuilds=true};
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var generated=ExternalImport.ImportProcedures("ExportNotice",
            ("Continues",first+second),("Aborts","SET XACT_ABORT ON;"+first+second),("Single",first),
            ("Guarded","BEGIN TRY "+first+second+"END TRY BEGIN CATCH THROW; END CATCH;"));
        var definition=new Definition("export-notice","ExportNotice",DefinitionKind.Database,generated.TypeFullName,"",
            new("1",generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        var transfers=new ExternalTransferService(null,null,new WindowsCredentialStore());
        var request=new DatabaseExportRequest(definition.Database,definition.Id,published.Version,published.ArtifactHash,false,null,null);
        var preview=await transfers.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(item=>item.Reason)));
        // 確認や除外を求める一覧には入れない。
        Assert.Empty(preview.Notices);
        var issue=Assert.Single(preview.Issues);
        Assert.Equal(("StoredProcedure","dbo","Continues","C# ではエラーの所で止まりますが、SQL Server では次の文へ進みます。"),(issue.Kind,issue.Schema,issue.Name,issue.Difference));
        Assert.Equal("Continues",ManagementJson.Element(preview).GetProperty("issues")[0].GetProperty("name").GetString());
        var result=await transfers.ExportAsync(service,owner,request,preview.Token,false,default);
        await using var file=Assert.IsType<FileStream>(result.Script);
        using var reader=new StreamReader(file);
        var script=await reader.ReadToEndAsync();
        // 元の C# にある指定だけを書き出し、動きを合わせるための指定は足さない。
        var procedure=script[script.IndexOf("CREATE PROCEDURE [dbo].[Continues]",StringComparison.Ordinal)..];
        Assert.DoesNotContain("XACT_ABORT",procedure[..procedure.IndexOf("\nGO",StringComparison.Ordinal)],StringComparison.OrdinalIgnoreCase);
    }

    [ExternalSqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task RestoreFilesAndDirectExportsPreserveSchemaAndSelectedRows(){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sql-export-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=DatabaseWithComputedColumn();
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        var committed=await service.CommitRowsAsync(owner,new(definition.Database,published.Version,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=17,Value=45}))]));
        Assert.Equal(1,committed.ChangedRows);
        var transfers=new ExternalTransferService(null,null,new WindowsCredentialStore());
        var dbSource=new DatabaseExportRequest(definition.Database,definition.Id,published.Version,published.ArtifactHash,false,null,null);
        var password=settings.Password;
        var noPassword=new SqlConnectionStringBuilder(settings.ConnectionString){Password=""};
        var connection=new ExternalConnectionRequest("SqlServer",noPassword.ConnectionString,password.Length==0?null:password);
        foreach(var includeRows in new[]{false,true}){
            var request=dbSource with{IncludeRows=includeRows,OperationId=Guid.NewGuid()};
            var direct="Seamless_ManagerExport_"+Guid.NewGuid().ToString("N");
            var restored="Seamless_ManagerRestore_"+Guid.NewGuid().ToString("N");
            var path=Path.Combine(root,restored+".sql");
            try{
                var expected=includeRows?1L:0L;
                var external=request with{Connection=connection,Destination=direct,OperationId=Guid.NewGuid()};
                var directPreview=await transfers.PreviewExportAsync(service,owner,external,default);
                Assert.True(directPreview.CanExport);
                // 実機試験の物理ファイルは保護された検証用フォルダーに限定する。
                var sent=await transfers.ExportAsync(service,owner,external,directPreview.Token,false,default,serverDataDirectory:directory);
                AssertTimeline(sent,external.OperationId,"外部 DB への出力",expected);
                await SqlServerTestStorage.VerifyFilesAsync(master,direct,directory);
                await VerifyAsync(direct,expected);
                var collision=await transfers.PreviewExportAsync(service,owner,external,default);
                Assert.False(collision.CanExport);
                await Assert.ThrowsAsync<ManagementException>(()=>transfers.ExportAsync(service,owner,external,directPreview.Token,false,default));
                await VerifyAsync(direct,expected);

                var preview=await transfers.PreviewExportAsync(service,owner,request,default);
                var result=await transfers.ExportAsync(service,owner,request,preview.Token,false,default);
                AssertTimeline(result,request.OperationId,"SQL ファイルへの出力",expected);
                await using(var script=Assert.IsType<FileStream>(result.Script))
                await using(var output=File.Create(path)){
                    await script.CopyToAsync(output);
                }
                await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,restored,directory,path);
                await VerifyAsync(restored,expected);
            }finally{
                await SqlServerTestStorage.DropAsync(master,direct,directory);
                await SqlServerTestStorage.DropAsync(master,restored,directory);
                File.Delete(path);
            }
        }

        static void AssertTimeline(DatabaseExportResult result,Guid id,string output,long expectedRows){
            var timeline=Assert.IsType<OperationProgress>(result.Timeline);
            Assert.Equal(id,timeline.OperationId);
            Assert.Equal(["書き出しの準備",output,"書き出し結果の確定"],timeline.Steps.Select(step=>step.Name));
            Assert.Equal(expectedRows,timeline.Steps[1].DoneUnits);
            Assert.All(timeline.Steps,step=>Assert.True(step.FinishedAt>=step.StartedAt));
        }

        async Task VerifyAsync(string database,long rows){
            var targetSettings=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=database};
            await using var target=new SqlConnection(targetSettings.ConnectionString);
            await target.OpenAsync();
            await using var query=new SqlCommand("""
                SELECT COUNT_BIG(*), COALESCE(MAX(Id),0), COALESCE(MAX(Value),0), COALESCE(MAX(Amount),0), COALESCE(MAX(Label),'') FROM dbo.Rows;
                SELECT COUNT(*) FROM sys.key_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.Rows') AND type=N'PK';
                """,target);
            await using var reader=await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(rows,reader.GetInt64(0));
            Assert.Equal(rows==0?0:17,reader.GetInt32(1));
            Assert.Equal(rows==0?0:45,reader.GetInt32(2));
            Assert.Equal(rows==0?0:90,reader.GetInt32(3));
            Assert.Equal(rows==0?"":"SO17",reader.GetString(4));
            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1,reader.GetInt32(0));
        }
    }

    [Fact]
    public async Task RestorableFileUsesPublishedSchemaAndOnlyIncludesRowsWhenRequested(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"export-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=DatabaseWithComputedColumn();
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        await service.CommitRowsAsync(owner,new(definition.Database,published.Version,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=17,Value=45}))]));
        var transfers=new ExternalTransferService(null,null,new WindowsCredentialStore());
        var schema=new DatabaseExportRequest(definition.Database,definition.Id,published.Version,published.ArtifactHash,false,null,null);
        var data=schema with{IncludeRows=true};
        var schemaPreview=await transfers.PreviewExportAsync(service,owner,schema,default);
        var dataPreview=await transfers.PreviewExportAsync(service,owner,data,default);
        Assert.True(schemaPreview.CanExport,string.Join("\n",schemaPreview.Notices.Select(item=>item.Reason)));
        Assert.True(schemaPreview.Tables.SequenceEqual(["dbo.Rows"]),string.Join("\n",schemaPreview.Notices.Select(item=>item.Reason)));
        Assert.NotEqual(schemaPreview.Token,dataPreview.Token);
        var differentMode=await Assert.ThrowsAsync<ManagementException>(
            ()=>transfers.ExportAsync(service,owner,data,schemaPreview.Token,false,default));
        Assert.Equal("Conflict",differentMode.Code);

        var schemaScript=await ScriptAsync(schema,schemaPreview);
        var dataScript=await ScriptAsync(data,dataPreview);
        Assert.Contains("CREATE TABLE [dbo].[Rows]",schemaScript);
        var computedLine=schemaScript.Split('\n').Single(line=>line.Contains("[Amount]",StringComparison.Ordinal));
        Assert.Contains("[Amount]AS([Value]*(2))",string.Concat(computedLine.Where(character=>!char.IsWhiteSpace(character))),StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ISNULL((N'SO'+CONVERT(nvarchar(23),[Id])),N'*** ERROR ***')",schemaScript,StringComparison.Ordinal);
        Assert.DoesNotContain("INSERT INTO",schemaScript);
        Assert.Contains("INSERT INTO [dbo].[Rows]",dataScript);
        Assert.Contains("(17,45)",dataScript);

        service.ChangeUser(owner,new("reader","ReaderPassword-123",[new(definition.Database,ManagementPermission.View|ManagementPermission.ReadRows)]));
        var reader=service.Authenticate(service.Login(new("reader","ReaderPassword-123")).Token);
        var denied=await Assert.ThrowsAsync<ManagementException>(()=>transfers.PreviewExportAsync(service,reader,schema,default));
        Assert.Equal("Permission",denied.Code);

        NativeWorkflow.Publish(service,owner,definition with{Source=definition.Source with{Revision="2"}},1,1);
        await Assert.ThrowsAsync<ManagementException>(()=>transfers.ExportAsync(service,owner,schema,schemaPreview.Token,false,default));

        async Task<string> ScriptAsync(DatabaseExportRequest request,DatabaseExportPreview preview){
            var result=await transfers.ExportAsync(service,owner,request,preview.Token,false,default);
            await using var file=Assert.IsType<FileStream>(result.Script);
            using var reader=new StreamReader(file);
            return await reader.ReadToEndAsync();
        }
    }

    [Theory]
    [InlineData("System.TimeOnly","00:00:00.0000000","23:59:59.9999999")]
    [InlineData("System.DateTimeOffset","2024-02-29T00:01:02.1234567-03:30","2024-03-01T00:31:02.1234567+09:00")]
    [InlineData("Code","0","18446744073709551615")]
    public async Task RestoreScriptPreservesColumnValues(string type,string first,string last){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"export-values-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Service(store,null,startAuditWorker:false);
        var owner=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var original=NativeWorkflow.Database();
        var source=original.Source.Files.Single();
        var text=source.Text.Replace("public partial int Value",$"public partial {type} Value",StringComparison.Ordinal);
        if(type=="Code"){text=text.Replace("namespace Tables{","namespace Tables{public enum Code:ulong{Zero=0,Max=ulong.MaxValue}",StringComparison.Ordinal);}
        var definition=original with{Source=original.Source with{Files=[source with{Text=text}]}};
        NativeWorkflow.Publish(service,owner,definition);
        var published=service.GetDefinition(owner,definition.Id);
        object Input(string value)=>type=="Code"?ulong.Parse(value,System.Globalization.CultureInfo.InvariantCulture):value;
        await service.CommitRowsAsync(owner,new(definition.Database,published.Version,Guid.NewGuid(),[
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=Input(first)})),
            new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=2,Value=Input(last)}))]));
        var transfers=new ExternalTransferService(null,null,new WindowsCredentialStore());
        var request=new DatabaseExportRequest(definition.Database,definition.Id,published.Version,published.ArtifactHash,true,null,null);
        var preview=await transfers.PreviewExportAsync(service,owner,request,default);
        Assert.True(preview.CanExport,string.Join("\n",preview.Notices.Select(item=>item.Reason)));
        var result=await transfers.ExportAsync(service,owner,request,preview.Token,false,default);
        await using var file=Assert.IsType<FileStream>(result.Script);
        using var reader=new StreamReader(file);
        var sql=await reader.ReadToEndAsync();
        Assert.Contains("INSERT INTO [dbo].[Rows]",sql);
        if(type=="System.DateTimeOffset"){
            // 生成行の時差は保存時に UTC にそろう。出力元と復元用 SQL の双方で同じ瞬間と桁数を確認する。
            var stored=await service.ReadRowsAsync(owner,new(definition.Database,"Rows"));
            Assert.Equal(2,stored.Rows.Length);
            foreach(var row in stored.Rows){
                var input=row.Key.GetProperty("id").GetInt32()==1?first:last;
                var expected=DateTimeOffset.ParseExact(input,"O",System.Globalization.CultureInfo.InvariantCulture);
                var actual=row.Values.GetProperty("value").GetDateTimeOffset();
                Assert.Equal(expected.UtcTicks,actual.UtcTicks);
                Assert.Equal(TimeSpan.Zero,actual.Offset);
                Assert.Contains("'"+actual.ToString("O",System.Globalization.CultureInfo.InvariantCulture)+"'",sql);
            }
            return;
        }
        Assert.Contains(type=="Code"?"(1,0)":"'"+first+"'",sql);
        Assert.Contains(type=="Code"?"(2,"+last+")":"'"+last+"'",sql);
    }
}

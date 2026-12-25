using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;

namespace Management.Tests;

public sealed class RelationalGatewayTests{
    [ImportedAdventureWorksFact]
    [Trait("Category","Integration")]
    public async Task AdventureWorksRelationsCanBeReadThroughAuthenticatedSql(){
        var path=Environment.GetEnvironmentVariable("SEAMLESS_AW2016_IMPORTED_SOURCE");
        Assert.True(File.Exists(path));
        var original=new Definition("aw-import","AdventureWorks2016",DefinitionKind.Database,"AdventureWorks2016.DatabaseContainer","",
            new("aw-2016-schema",[new("AdventureWorks2016.cs",File.ReadAllText(path!))],[]));
        const string databaseName="AdventureWorks2016Rel";
        var compiler=new RuntimeCompiler();
        var converted=compiler.ConvertDatabaseRelations(original,"aw-rel",databaseName);
        using var compiled=compiler.Compile(converted.Definition.Source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(item=>item.Message)));
        var load=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var databaseType=load.LoadFromStream(image).GetType(converted.Definition.EntryType,throwOnError:true)!;
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"awsql-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            using var transactions=new GatewayTransactionManager(Path.Combine(root,"gateway"),budget:new Seamless.Execution.ResourceBudget(2L<<30,16L<<30));
            var options=DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
                GatewayProfile=transactions.Profile(1),RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,ManagedMemoryLimitBytes=2L<<30,TemporaryDirectory=Path.Combine(root,"temp")
            };
            using var database=(DatabaseContainer)Activator.CreateInstance(databaseType,options)!;
            var adapter=new InProcessDatabaseAdapter(database);
            var published=SeamlessCatalogReader.Read(databaseType);
            var schema=GatewaySchemaCatalog.Create(PersistentCatalog(published.Catalog,databaseName));
            adapter.ApplyPersistentIdentities(schema);
            var registry=new DatabaseRegistry(transactions:transactions);
            registry.Register(databaseName,adapter);
            transactions.Recover();
            var countryRows=Environment.GetEnvironmentVariable("SEAMLESS_AW2016_DATA_CONNECTION") is{Length:>0} sourceConnection
                ?await RoundTripCountryRegionAsync(sourceConnection,root,databaseName,database,adapter,published):0;
            await ManagementTransport.WithServerCertificate(certificate=>VerifySqlAsync(root,databaseName,adapter,registry,certificate,countryRows));
        }finally{load.Unload();}
    }

    // 保存する目録は C# の型を持てない。公開した C# から読んだ目録では、その型を外す。
    private static DatabaseCatalog PersistentCatalog(DatabaseCatalog source,string name)=>source with{Name=name,Schemas=source.Schemas.Select(schema=>
        new SchemaCatalog(schema.Name,
            schema.Tables.Select(table=>table with{Columns=PersistentColumns(table.Columns)}).ToArray(),
            schema.Views.Select(view=>view with{Columns=PersistentColumns(view.Columns)}).ToArray(),
            schema.Routines)).ToArray()};
    private static ColumnCatalog[] PersistentColumns(IEnumerable<ColumnCatalog> columns)=>
        columns.Select(column=>column with{Type=column.Type with{RuntimeType=null}}).ToArray();

    private static async Task<int> RoundTripCountryRegionAsync(string connection,string root,string databaseName,DatabaseContainer database,
        InProcessDatabaseAdapter adapter,SeamlessCatalog published){
        const string name="Person.CountryRegion";
        var sourceSettings=new SqlConnectionStringBuilder(connection){InitialCatalog="AdventureWorks2016",Pooling=false};
        var masterSettings=new SqlConnectionStringBuilder(sourceSettings.ConnectionString){InitialCatalog="master"};
        var sourceCatalog=await new SqlServerCatalogReader(sourceSettings.ConnectionString,analyzeRoutines:false).ReadAsync();
        var person=sourceCatalog.Schemas.Single(schema=>schema.Name=="Person");
        var country=person.Tables.Single(table=>table.Name=="CountryRegion");
        // The Relation supplies every stored field. SQL Server's automatic timestamp default is not part of its definition.
        country=country with{Columns=country.Columns.Select(column=>column with{
            DefaultDefinition=null,DefaultConstraintName=null,DefaultExpression=null,UsesPublishedDefaultRule=false
        }).ToArray()};
        var transferCatalog=new DatabaseCatalog(databaseName,[new("Person",[country])]){DefaultCollation=sourceCatalog.DefaultCollation};
        var generated=Assert.Single(CSharpDatabaseGenerator.Generate(transferCatalog).Tables);
        using var source=new SqlServerImportSource(sourceSettings.ConnectionString,[generated],consistentRead:true);
        var expected=source.ReadVerificationRows(generated).OrderBy(row=>(string)row[0]!,StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(expected);
        var exportOptions=database.Options with{GatewayProfile=null,TemporaryDirectory=Path.Combine(root,"export-temp")};
        exportOptions=exportOptions with{StorageDirectory=Path.Combine(root,"export-source")};
        using var exportDatabase=(DatabaseContainer)Activator.CreateInstance(database.GetType(),exportOptions)!;
        InsertRows(new InProcessDatabaseAdapter(exportDatabase),expected);
        await using var master=new SqlConnection(masterSettings.ConnectionString);
        await master.OpenAsync();
        var destination="Seamless_CountryRegion_"+Guid.NewGuid().ToString("N");
        var directory=await global::Seamless.Tests.SqlServerTestStorage.ResolveAsync(master);
        try{
            var subset=new SeamlessCatalog(transferCatalog,[published.Tables.Single(table=>table.Schema=="Person"&&table.Name=="CountryRegion")],[],[]);
            var exported=await SqlServerDatabaseExporter.ExportAsync(exportDatabase,subset,new(masterSettings.ConnectionString,destination){DataDirectory=directory});
            Assert.Equal(expected.Length,exported.Rows[name]);
            var restoredSettings=new SqlConnectionStringBuilder(masterSettings.ConnectionString){InitialCatalog=destination};
            using var restored=new SqlServerImportSource(restoredSettings.ConnectionString,[generated],consistentRead:true);
            var actual=restored.ReadVerificationRows(generated).OrderBy(row=>(string)row[0]!,StringComparer.Ordinal).ToArray();
            Assert.Equal(expected.Length,actual.Length);
            for(var index=0;index<actual.Length;index++){Assert.Equal(expected[index],actual[index]);}
            InsertRows(adapter,actual);
            File.WriteAllText(Path.Combine(root,"data-roundtrip.txt"),$"{name}: {actual.Length} rows; all {generated.Columns.Count} columns matched (AdventureWorks2016 → SeamlessDB → {destination}).");
        }finally{
            await global::Seamless.Tests.SqlServerTestStorage.DropAsync(master,destination,directory);
        }
        return expected.Length;

        void InsertRows(InProcessDatabaseAdapter targetAdapter,IEnumerable<object?[]> rows){
            using var session=new SessionContext(1,databaseName);
            targetAdapter.BeginTransaction(session);
            try{
                var target=targetAdapter.FindTable(name)??throw new InvalidOperationException(name);
                foreach(var row in rows){
                    var values=generated.Columns.Select((column,index)=>(column.SourceName,Value:row[index]))
                        .ToDictionary(column=>column.SourceName,column=>column.Value,StringComparer.OrdinalIgnoreCase);
                    targetAdapter.ExecuteInsert(target.IdentifierKey,values,session);
                }
                targetAdapter.CommitTransaction(session);
            }catch{
                targetAdapter.RollbackTransaction(session);
                throw;
            }
        }
    }

    private static async Task VerifySqlAsync(string root,string database,InProcessDatabaseAdapter adapter,DatabaseRegistry registry,X509Certificate2 certificate,int countryRows){
        const string view="vStateProvinceCountryRegion";
        const string scalar="ufnGetAccountingStartDate";
        var serverId=Guid.NewGuid();var databaseId=Guid.NewGuid();
        var personId=Guid.NewGuid();var dboId=Guid.NewGuid();
        var viewId=Guid.NewGuid();var scalarId=Guid.NewGuid();
        var tables=adapter.GetTables().Where(table=>table.SchemaName=="Person"&&table.TableName is "CountryRegion" or "StateProvince")
            .ToDictionary(table=>table.StableObjectId!.Value,table=>(table.TableName,Id:Guid.NewGuid()));
        Assert.Equal(2,tables.Count);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        var reader=new SecuritySubjectId(issuer.Id,"relation-reader");
        var restricted=new SecuritySubjectId(issuer.Id,"relation-restricted");
        var readRole=Guid.NewGuid();var discoverRole=Guid.NewGuid();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        using var authorization=new AuthorizationManager(new(1,
            [new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,database),
                new(personId,databaseId,SecurityResourceKind.Schema,"Person"),new(dboId,databaseId,SecurityResourceKind.Schema,"dbo"),
                new(viewId,personId,SecurityResourceKind.View,view),new(scalarId,dboId,SecurityResourceKind.ScalarFunction,scalar),
                ..tables.Values.Select(table=>new SecurityResource(table.Id,personId,SecurityResourceKind.Table,table.TableName))],
            [new(readRole,"reader",[new(databaseId,SecurityPermission.Discover),new(viewId,SecurityPermission.Read|SecurityPermission.Discover),
                new(scalarId,SecurityPermission.Execute|SecurityPermission.Discover),
                ..tables.Values.Select(table=>new PermissionRule(table.Id,SecurityPermission.Read|SecurityPermission.Discover))]),
                new(discoverRole,"discover",[new(databaseId,SecurityPermission.Discover),new(scalarId,SecurityPermission.None,SecurityPermission.Discover|SecurityPermission.Execute)])],
            [new(reader,SecurityPrincipalKind.User,readRole),new(restricted,SecurityPrincipalKind.User,discoverRole)]));
        var access=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=authorization.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },name=>name==database?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&tables.TryGetValue(id,out var table)?table.Id:null,
            (target,kind,schema,name)=>{
                if(!ReferenceEquals(target,adapter)){return null;}
                if(kind==SecurityResourceKind.View&&schema=="Person"&&name==view){return viewId;}
                if(kind==SecurityResourceKind.ScalarFunction&&schema=="dbo"&&name==scalar){return scalarId;}
                return null;
            });
        using var server=TdsServer.CreateAuthenticated(0,new SqlExecutionEngine(registry),certificate,access,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(authorization.CreateSession(identity)));
        server.Start();
        var pin=Path.Combine(root,"server.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog=database,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
        settings["Server Certificate"]=pin;
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var readerToken=Token(reader);
        await using var connection=Connect(readerToken);
        await connection.OpenAsync(deadline.Token);
        Assert.Equal(countryRows,Assert.IsType<int>(await ReadAsync(connection,"SELECT COUNT(*) FROM Person.CountryRegion")));
        Assert.Equal(0,Assert.IsType<int>(await ReadAsync(connection,"SELECT COUNT(*) FROM Person.vStateProvinceCountryRegion")));
        Assert.Equal(new DateTime(2003,7,1),Assert.IsType<DateTime>(await ReadAsync(connection,"SELECT dbo.ufnGetAccountingStartDate()")));
        const string schemaCatalog="SELECT COUNT(*) FROM sys.schemas WHERE name=N'dbo'";
        Assert.Equal(1,Assert.IsType<int>(await ReadAsync(connection,schemaCatalog)));
        const string routineCatalog="SELECT COUNT(*) FROM INFORMATION_SCHEMA.ROUTINES WHERE ROUTINE_SCHEMA=N'dbo' AND ROUTINE_NAME=N'ufnGetAccountingStartDate' AND ROUTINE_TYPE=N'FUNCTION'";
        Assert.Equal(1,Assert.IsType<int>(await ReadAsync(connection,routineCatalog)));
        await using var client=Connect(Token(restricted));
        await client.OpenAsync(deadline.Token);
        Assert.Equal(1,Assert.IsType<int>(await ReadAsync(client,schemaCatalog)));
        Assert.Equal(1,Assert.IsType<int>(await ReadAsync(client,routineCatalog)));
        Assert.Equal(new DateTime(2003,7,1),Assert.IsType<DateTime>(await ReadAsync(client,"SELECT dbo.ufnGetAccountingStartDate()")));
        Assert.Equal(0,Assert.IsType<int>(await ReadAsync(client,"SELECT COUNT(*) FROM Person.vStateProvinceCountryRegion")));
        var tableError=await Assert.ThrowsAsync<SqlException>(()=>ReadAsync(client,"SELECT COUNT(*) FROM Person.CountryRegion"));
        Assert.Equal(229,tableError.Number);
        if(Environment.GetEnvironmentVariable("SEAMLESS_REL_DATAGRIP_LAUNCHER") is{} launcher){
            await ReadFromDataGripAsync(launcher,server.Port,pin,readerToken);
        }

        string Token(SecuritySubjectId identity)=>issuer.CreateToken(OidcDevelopmentIssuer.Audience,identity.Value,scope:"seamless.database");
        SqlConnection Connect(string token)=>new(settings.ConnectionString){AccessToken=token};
        async Task<object?> ReadAsync(SqlConnection sql,string text){
            using var command=sql.CreateCommand();command.CommandText=text;
            return await command.ExecuteScalarAsync(deadline.Token);
        }
    }

    private static async Task ReadFromDataGripAsync(string launcher,int port,string certificate,string token){
        var start=new ProcessStartInfo("pwsh.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
        foreach(var argument in new[]{"-NoProfile","-NonInteractive","-File",launcher,port.ToString(System.Globalization.CultureInfo.InvariantCulture),certificate}){
            start.ArgumentList.Add(argument);
        }
        start.Environment["SEAMLESS_DATAGRIP_ACCESS_TOKEN"]=token;
        using var process=Process.Start(start)??throw new InvalidOperationException("DataGrip acceptance launcher did not start.");
        var minutes=Environment.GetEnvironmentVariable("SEAMLESS_REL_DATAGRIP_INTERACTIVE")=="1"?12:2;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors=process.StandardError.ReadToEndAsync(timeout.Token);
        try{await process.WaitForExitAsync(timeout.Token);}
        finally{if(!process.HasExited){process.Kill(entireProcessTree:true);}}
        var diagnostic=((await output)+"\n"+(await errors)).Replace(token,"[redacted]",StringComparison.Ordinal);
        Assert.True(process.ExitCode==0,diagnostic);
    }
}

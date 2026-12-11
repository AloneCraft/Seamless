using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.System;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;

namespace Management.Tests;

public sealed class AdventureWorksSchemaExportTests{
    private const string DatabaseName="AdventureWorks2016";
    private const string PublishedGeneration="SEAMLESS_AW2016_PUBLISHED_GENERATION";

    [PublishedAdventureWorksFact]
    [Trait("Category","Integration")]
    public Task AuthenticatedSqlExportsPublishedAdventureWorksSchema()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var directory=Environment.GetEnvironmentVariable(PublishedGeneration)!;
        var manifest=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(Path.Combine(directory,"manifest.json")),ManagementJson.Options)!;
        Assert.Equal(DatabaseName,manifest.Definition.Database);
        var recorded=Assert.IsType<SourceProjectBuild>(manifest.ImportedBuild);
        Assert.Equal(recorded.BundleHash,manifest.Sha256);
        Assert.Equal(recorded.DefinitionHash,manifest.ReadDefinition(directory).Hash());
        using var build=SourceBuildArtifactStore.ReadGeneration(recorded,directory,Path.ChangeExtension(manifest.SourceFile,".dll"));
        var context=new ManagedLoadContext(imported:build);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"aw-ddl-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            using var image=new MemoryStream(build.AssemblyBytes,false);
            var type=context.LoadFromStream(image).GetType(manifest.Definition.EntryType,throwOnError:true)!;
            var published=SeamlessCatalogReader.Read(type);
            var catalog=published.Catalog;
            using var transactions=new GatewayTransactionManager(Path.Combine(root,"gateway"));
            var options=DatabaseContainerOptions.OnStorage(Path.Combine(root,"db")) with{
                GatewayProfile=transactions.Profile(1),RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,ManagedMemoryLimitBytes=2L<<30,
                TemporaryDirectory=Path.Combine(root,"temp")
            };
            using var database=(DatabaseContainer)Activator.CreateInstance(type,options)!;
            var adapter=new InProcessDatabaseAdapter(database,catalog:catalog);
            adapter.ApplyPersistentIdentities(GatewaySchemaCatalog.Create(catalog));
            var views=published.Views.Select(view=>new DatabaseViewDefinition(view.Schema,view.Name,null,[])).ToArray();
            var functions=database.Queries.Where(query=>query.Kind is DatabaseObjectKind.ScalarFunction or DatabaseObjectKind.TableFunction)
                .ToDictionary(query=>query.Name,query=>query.Kind);
            var routines=published.Routines.Select(routine=>{
                var kind=functions.GetValueOrDefault(routine.Schema+"."+routine.Name) switch{
                    DatabaseObjectKind.ScalarFunction=>RoutineKind.ScalarFunction,
                    DatabaseObjectKind.TableFunction=>RoutineKind.TableFunction,
                    _=>RoutineKind.StoredProcedure
                };
                return new DatabaseRoutineDefinition(routine.Schema,routine.Name,null,new(routine.Schema,routine.Name,kind,null,[],[],null,false,0,0));
            }).ToArray();
            Assert.Equal(11,routines.Count(routine=>routine.Catalog!.Kind!=RoutineKind.StoredProcedure));
            var registry=new DatabaseRegistry(transactions:transactions);
            registry.Register(DatabaseName,adapter,views:views,routines:routines,defaultCollation:catalog.DefaultCollation);
            transactions.Recover();
            await VerifyExportAsync(root,adapter,registry,catalog,certificate);
        }finally{context.Unload();}
    });

    private static async Task VerifyExportAsync(string root,InProcessDatabaseAdapter adapter,DatabaseRegistry registry,DatabaseCatalog catalog,X509Certificate2 certificate){
        var serverId=Guid.NewGuid();
        var databaseId=Guid.NewGuid();
        var schemas=catalog.Schemas.Select(schema=>schema.Name).Concat(catalog.XmlSchemaCollections.Select(item=>item.Schema))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(name=>name,_=>Guid.NewGuid(),StringComparer.OrdinalIgnoreCase);
        var resources=new List<SecurityResource>{
            new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,DatabaseName)
        };
        resources.AddRange(schemas.Select(item=>new SecurityResource(item.Value,databaseId,SecurityResourceKind.Schema,item.Key)));
        var tables=adapter.GetTables().ToDictionary(table=>table.StableObjectId!.Value,table=>Add(table.SchemaName,table.TableName,SecurityResourceKind.Table));
        var definition=registry.Resolve(DatabaseName);
        var objects=new Dictionary<(SecurityResourceKind Kind,string Schema,string Name),Guid>();
        foreach(var view in definition.Views){Map(SecurityResourceKind.View,view.Schema,view.Name);}
        foreach(var routine in definition.Routines){
            var kind=routine.Catalog!.Kind switch{
                RoutineKind.ScalarFunction=>SecurityResourceKind.ScalarFunction,
                RoutineKind.TableFunction=>SecurityResourceKind.TableFunction,
                _=>SecurityResourceKind.Procedure
            };
            Map(kind,routine.Schema,routine.Name);
        }
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var verifier=new OidcTokenVerifier(issuer.Settings);
        var subject=new SecuritySubjectId(issuer.Id,"schema-exporter");
        var role=new SecurityRole(Guid.NewGuid(),"schema-exporter",[new(databaseId,SecurityPermission.Discover|SecurityPermission.ReadSource)]);
        using var policy=new AuthorizationManager(new(1,resources,[role],[new(subject,SecurityPrincipalKind.User,role.Id)]));
        var authorization=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
            using var session=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
        },name=>name==DatabaseName?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&tables.TryGetValue(id,out var resource)?resource:null,
            (target,kind,schema,name)=>ReferenceEquals(target,adapter)&&objects.TryGetValue((kind,schema,name),out var resource)?resource:(Guid?)null){
            PublishedDatabaseResource=target=>ReferenceEquals(target,adapter)?databaseId:null
        };
        using var server=TdsServer.CreateAuthenticated(0,new SqlExecutionEngine(registry),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        server.Start();
        var pin=Path.Combine(root,"server.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog=DatabaseName,
            Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
        settings["Server Certificate"]=pin;
        await using var connection=new SqlConnection(settings.ConnectionString){AccessToken=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")};
        await connection.OpenAsync();
        using var command=new SqlCommand("EXEC sys.sp_seamless_script_schema",connection){CommandTimeout=60};
        await using var reader=await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("before_data",reader.GetString(0));
        var beforeSql=reader.GetString(1);
        Assert.True(await reader.ReadAsync());
        Assert.Equal("after_data",reader.GetString(0));
        var afterSql=reader.GetString(1);
        await File.WriteAllTextAsync(Path.Combine(root,"AdventureWorks2016.schema.sql"),beforeSql+afterSql);
        Assert.False(await reader.ReadAsync());
        var before=Parse(beforeSql);
        var after=Parse(afterSql);
        Assert.Equal(71,before.OfType<CreateTableStatement>().Count());
        Assert.Contains("GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[Person].[CountryRegion] TO [public];",afterSql);
        Assert.Contains("GRANT EXECUTE ON OBJECT::[dbo].[ufnGetAccountingStartDate] TO [public];",afterSql);
        Assert.DoesNotContain("CREATE SECURITY POLICY",afterSql);
        Assert.Equal(20,after.OfType<CreateViewStatement>().Count());
        Assert.Equal(11,before.Concat(after).OfType<CreateFunctionStatement>().Count());
        Assert.Equal(10,after.OfType<CreateProcedureStatement>().Count());
        Assert.Equal(11,after.OfType<CreateTriggerStatement>().Count());
        Assert.Single(after.OfType<CreateFullTextCatalogStatement>());
        var fullTextIndexes=after.OfType<CreateFullTextIndexStatement>().ToArray();
        Assert.Equal(3,fullTextIndexes.Length);
        var candidateIndex=Assert.Single(fullTextIndexes,index=>index.OnName.BaseIdentifier.Value=="JobCandidate");
        var resumeSearch=Assert.Single(after.OfType<CreateProcedureStatement>(),procedure=>
            procedure.ProcedureReference.Name.BaseIdentifier.Value=="uspSearchCandidateResumes");
        Assert.True(candidateIndex.StartOffset<resumeSearch.StartOffset,"The resume search procedure requires the full-text index at creation.");
        Assert.Empty(before.Concat(after).OfType<InsertStatement>());

        Guid Add(string schema,string name,SecurityResourceKind kind){
            var id=Guid.NewGuid();
            resources.Add(new(id,schemas[schema],kind,name));
            return id;
        }
        void Map(SecurityResourceKind kind,string schema,string name)=>objects.Add((kind,schema,name),Add(schema,name,kind));
    }

    private static IEnumerable<TSqlStatement> Parse(string sql){
        var script=new TSql180Parser(true).Parse(new StringReader(sql),out var errors);
        Assert.Empty(errors.Select(error=>$"{error.Line}:{error.Column} {error.Message}"));
        return Assert.IsType<TSqlScript>(script).Batches.SelectMany(batch=>batch.Statements);
    }

    private sealed class PublishedAdventureWorksFactAttribute:FactAttribute{
        public PublishedAdventureWorksFactAttribute(){
            if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PublishedGeneration))){
                this.Skip=PublishedGeneration+" に公開済みの AdventureWorks2016 の世代ディレクトリを指定してください。";
            }
        }
    }
}

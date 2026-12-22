using System.Security.Cryptography.X509Certificates;
using SqlClient=Microsoft.Data.SqlClient;
using Seamless.Authentication;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Tds;
using Seamless.Security;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Gateway.Tests;

public sealed class SqlTransactionSemantics{
    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedDeliveryExecMutatesMatchingRowsAndRollsBackOnArithmeticError(bool versioned){
        const string database="DeliveryExecution";
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated test root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated test cache root.");
        var root=Path.Combine(data,"delivery-exec-"+Guid.NewGuid().ToString("N"));
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var tiny=new DatabaseType(DatabaseTypeKind.Byte,false,SqlTypeName:"tinyint");
        var money=new DatabaseType(DatabaseTypeKind.Decimal,true,Precision:19,Scale:4,SqlTypeName:"money");
        var smallMoney=money with{Precision=10,SqlTypeName="smallmoney"};
        var dateTime=new DatabaseType(DatabaseTypeKind.DateTime,true,SqlTypeName:"datetime");
        var timestamp=dateTime with{Scale=0,SqlTypeName="datetime2"};
        var definition=global::Seamless.Database.SqlServer.SqlServerTransactionalProcedure.Delivery().ToSql("dbo","delivery",[
            new("d_w_id","System.Int32",true){SqlServerName="@d_w_id",SqlServerType="int"},
            new("d_o_carrier_id","System.Int32",true){SqlServerName="@d_o_carrier_id",SqlServerType="int"},
            new("timestamp","System.DateTime",true){SqlServerName="@timestamp",SqlServerType="datetime2(0)"}
        ]);
        var routine=new RoutineCatalog("dbo","delivery",RoutineKind.StoredProcedure,null,[
            new(1,"@d_w_id",integer with{IsNullable=true},false),new(2,"@d_o_carrier_id",integer with{IsNullable=true},false),new(3,"@timestamp",timestamp,false)
        ],[],definition,true,1,0);
        var catalog=new DatabaseCatalog(database,[new("dbo",[
            Table("new_order",[("no_o_id",integer),("no_d_id",tiny),("no_w_id",integer)],"no_o_id","no_d_id","no_w_id"),
            Table("orders",[("o_id",integer),("o_d_id",tiny),("o_w_id",integer),("o_c_id",integer),
                ("o_carrier_id",tiny with{IsNullable=true}),("o_tag",integer)]),
            Table("order_line",[("ol_o_id",integer),("ol_d_id",tiny),("ol_w_id",integer),("ol_number",tiny),
                ("ol_delivery_d",dateTime),("ol_amount",smallMoney)]),
            Table("customer",[("c_id",integer),("c_d_id",tiny),("c_w_id",integer),("c_balance",money)],"c_id","c_d_id","c_w_id")
        ],routines:[routine])],"SQL_Latin1_General_CP1_CI_AS");
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var host=await GatewayDatabaseHost.OpenAsync(root,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var binding=Assert.Single(host.Databases.Resolve(database).Routines,item=>item.Name=="delivery");
        Assert.NotNull(binding.Author);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(930,database);
        Execute(engine,session,"""
            INSERT dbo.customer VALUES(7,1,1,100),(7,2,1,200);
            INSERT dbo.new_order VALUES(11,1,1),(10,1,1);
            INSERT dbo.orders VALUES(10,1,1,7,NULL,1),(10,1,1,7,NULL,2),(11,1,1,7,NULL,3);
            INSERT dbo.order_line VALUES(10,1,1,1,NULL,1.5),(10,1,1,2,NULL,1.5),(11,1,1,1,NULL,3);
            """);
        await global::Management.Tests.ManagementTransport.WithServerCertificate(async certificate=>{
            await using var issuer=await global::Management.Tests.OidcDevelopmentIssuer.StartAsync();
            using var verifier=new OidcTokenVerifier(issuer.Settings);
            var subject=new SecuritySubjectId(issuer.Id,"delivery-writer");
            var adapter=host.Databases.Resolve(database).Adapter;
            var serverId=Guid.NewGuid();
            var databaseId=Guid.NewGuid();
            var schemaId=Guid.NewGuid();
            var procedureId=Guid.NewGuid();
            var roleId=Guid.NewGuid();
            var tables=adapter.GetTables().ToDictionary(table=>table.StableObjectId!.Value,table=>(table.TableName,Id:Guid.NewGuid()));
            using var authorization=new AuthorizationManager(new(1,[
                new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,database),
                new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),new(procedureId,schemaId,SecurityResourceKind.Procedure,"delivery"),
                ..tables.Values.Select(table=>new SecurityResource(table.Id,schemaId,SecurityResourceKind.Table,table.TableName))
            ],[new(roleId,"writer",[new(databaseId,SecurityPermission.Discover),new(procedureId,SecurityPermission.Execute),
                ..tables.Values.Select(table=>new PermissionRule(table.Id,SecurityPermission.Read|SecurityPermission.Update|SecurityPermission.Delete))
            ])],[new(subject,SecurityPrincipalKind.User,roleId)]));
            var access=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
                using var login=authorization.CreateSession(identity);
                return ValueTask.FromResult<AuthorizationLease?>(login.BeginOperation(cancellation));
            },id=>id==database?databaseId:null,
                (target,id)=>ReferenceEquals(target,adapter)&&tables.TryGetValue(id,out var table)?table.Id:null,
                (target,kind,schema,name)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.Procedure&&schema=="dbo"&&name=="delivery"?procedureId:null);
            using var tds=TdsServer.CreateAuthenticated(0,engine,certificate,access,
                (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(authorization.CreateSession(identity)));
            tds.Start();
            var pin=Path.Combine(root,"delivery-tds.cer");
            await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
            var settings=new SqlClient.SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=database,
                Encrypt=SqlClient.SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
            settings["Server Certificate"]=pin;
            await using var connection=new SqlClient.SqlConnection(settings.ConnectionString){
                AccessToken=issuer.CreateToken(global::Management.Tests.OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
            };
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await connection.OpenAsync(timeout.Token);
            var messages=new List<string>();
            connection.InfoMessage+=(_,args)=>messages.Add(args.Message);
            await Run("SET ARITHABORT ON;");
            var row=await Invoke(5,"@d_w_id");
            Assert.Equal(new object?[]{1,5,new DateTime(2026,12,12,3,4,5)},row);
            Assert.Equal(10,messages.Count(message=>message.StartsWith("D: ",StringComparison.Ordinal)));
            Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.new_order WHERE no_o_id=10"));
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.new_order WHERE no_o_id=11"));
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.orders WHERE o_id=10 AND o_carrier_id=5"));
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.order_line WHERE ol_o_id=10 AND ol_delivery_d IS NOT NULL"));
            Assert.Equal(104m,Balance(1));
            Assert.Equal(204m,Balance(2));

            var implicitFailure=await Invoke(256,"ErrorNumber");
            Assert.Equal(new object?[]{220,16,2,"dbo.delivery",34},implicitFailure[..5]);
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.new_order WHERE no_o_id=11"));

            await Run("BEGIN TRANSACTION;");
            await Run("UPDATE dbo.customer SET c_balance=900 WHERE c_d_id=2;");
            var failure=await Invoke(256,"ErrorNumber",hasTransactionError:true);
            Assert.Equal(new object?[]{220,16,2,"dbo.delivery",34},failure[..5]);
            using(var count=new SqlClient.SqlCommand("SELECT @@TRANCOUNT",connection)){
                Assert.Equal(0,await count.ExecuteScalarAsync(timeout.Token));
            }
            Assert.Equal(204m,Balance(2));
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.new_order WHERE no_o_id=11"));
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.order_line WHERE ol_o_id=11 AND ol_delivery_d IS NULL"));

            messages.Clear();
            await Run("SET ARITHABORT OFF;");
            var withWarnings=await Invoke(256,"@d_w_id");
            Assert.Contains("Arithmetic overflow occurred.",messages);
            Assert.Equal(256,withWarnings[1]);
            Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.new_order"));
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.orders WHERE o_id=11 AND o_carrier_id IS NULL"));
            Assert.Equal(107m,Balance(1));

            async Task Run(string sql){
                using var command=new SqlClient.SqlCommand(sql,connection);
                await command.ExecuteNonQueryAsync(timeout.Token);
            }
            async Task<object?[]> Invoke(int carrier,string firstColumn,bool hasTransactionError=false){
                using var command=new SqlClient.SqlCommand($"EXEC dbo.delivery @d_w_id=1,@d_o_carrier_id={carrier},@timestamp='2026-12-12T03:04:05';",connection);
                await using var reader=await command.ExecuteReaderAsync(timeout.Token);
                Assert.Equal(firstColumn,reader.GetName(0));
                Assert.True(await reader.ReadAsync(timeout.Token));
                var result=new object[reader.FieldCount];
                reader.GetValues(result);
                if(hasTransactionError){
                    var error=await Assert.ThrowsAsync<SqlClient.SqlException>(Drain);
                    Assert.Equal(266,error.Number);
                    Assert.Equal((byte)2,error.State);
                }else{await Drain();}
                return result;

                async Task Drain(){
                    Assert.False(await reader.ReadAsync(timeout.Token));
                    Assert.False(await reader.NextResultAsync(timeout.Token));
                }
            }
        },includeLoopbackAddress:true);

        decimal Balance(int district)=>Assert.IsType<decimal>(Assert.Single(engine.Execute($"SELECT c_balance FROM dbo.customer WHERE c_d_id={district}",session).Rows)[0]);
        static TableCatalog Table(string name,(string Name,DatabaseType Type)[] columns,params string[] keys)=>new(name,
            columns.Select((column,index)=>new ColumnCatalog(index,column.Name,column.Type,false)).ToArray(),
            keys.Length==0?null:new("PK_"+name,keys.Select(key=>new KeyColumnCatalog(key,false)).ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseConstraintChecksGatewayCommitBeforeRowsArePublished(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"warehouse-gateway-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        TableCatalog Table(string name)=>new(name,[new(0,"Id",integer,false),new(1,"Quantity",integer,false)],
            new("PK_"+name,[new("Id",false)]));
        var catalog=new DatabaseCatalog("warehouse",[new("dbo",[Table("Stock"),Table("Movements")])]);
        using var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        host.Transactions.ApplyAuthorSource("warehouse",initial.Epoch,$$"""
            using Seamless.Database;
            using System.Linq;
            namespace {{initial.Generated.TypeNamespace}}{
                public sealed partial class {{GeneratedDatabase.ContainerClassName}}{
                    [DatabaseConstraint]
                    private static bool StockMatchesMovements(IReader rows)=>
                        rows.dbo.Stock.Sum(row=>(long)row.Quantity)==rows.dbo.Movements.Sum(row=>(long)row.Quantity);
                }
            }
            """,default);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(326,"warehouse");
        Execute(engine,session,"BEGIN TRANSACTION; INSERT dbo.Stock VALUES(1,9); INSERT dbo.Movements VALUES(1,10),(2,-1); COMMIT TRANSACTION;");
        Assert.Equal(9,Scalar(engine,session,"SELECT SUM(Quantity) FROM dbo.Stock;"));
        Execute(engine,session,"BEGIN TRANSACTION; INSERT dbo.Stock VALUES(2,11); INSERT dbo.Movements VALUES(3,10);");
        var error=Assert.Throws<global::Seamless.Transactions.TransactionCommitException>(()=>Execute(engine,session,"COMMIT TRANSACTION;"));
        Assert.Equal(global::Seamless.Transactions.TransactionOutcomeKind.Aborted,error.Outcome);
        Assert.Equal("StockMatchesMovements",Assert.IsType<DatabaseConstraintViolationException>(error.InnerException).Constraint);
        Assert.False(session.IsInTransaction);
        Assert.Equal(9,Scalar(engine,session,"SELECT SUM(Quantity) FROM dbo.Stock;"));
        Assert.Equal(9,Scalar(engine,session,"SELECT SUM(Quantity) FROM dbo.Movements;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedRelationKeepsRowsAndSupportsSqlWrites(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var directory=Path.Combine(data,"published-relation-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,32,SqlTypeName:"nvarchar",Collation:"Japanese_CI_AS");
        var table=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Label",text,false)],new("PK_Items",[new("Id",false)])){
            SecondaryIndexes=[new("IX_Label","Label")]
        };
        var copies=new TableCatalog("Copies",table.Columns,new("PK_Copies",[new("Id",false)])){
            CheckConstraints=[new("CK_Copies_Positive","[Id] > 0",false){
                Expression=global::Seamless.Database.SqlServer.SqlServerConstraintExpression.Parse("[Id] > 0",check:true)
            }]
        };
        var archive=new TableCatalog("Archive",table.Columns,null){SecondaryIndexes=[new("IX_Archive_Label","Label")]};
        var children=new TableCatalog("Children",table.Columns,new("PK_Children",[new("Id",false)])){
            ForeignKeys=[new("FK_Children_Items","dbo","Items",[("Id","Id")],"CASCADE","NO_ACTION")]
        };
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[table,copies,archive,children])]);
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(326,"fixture");
            Execute(engine,session,"INSERT dbo.Items VALUES(1,N'original'),(2,N'remove');");
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            var ns=initial.Generated.TypeNamespace;
            var author=$$"""
                using Seamless.Database;
                using System.Linq;
                namespace {{ns}}.Schemas{
                    public sealed partial class dbo{
                        public partial Relation<global::{{ns}}.Keys.dbo.Items,global::{{ns}}.Tables.dbo.Items> Items{get;set;}
                        public partial Relation<global::{{ns}}.Keys.dbo.Copies,global::{{ns}}.Tables.dbo.Copies> Copies{get;set;}
                        public partial Relation<global::{{ns}}.Tables.dbo.Archive> Archive{get;set;}
                    }
                }
                namespace {{ns}}.Procedures{
                    public static class Routines{
                        extension({{GeneratedDatabase.ContainerClassName}}.IdboTransaction db){
                            [Procedure,global::Seamless.FLinq.LinqIntercept(true)]
                            public void KeepPositive(bool apply){
                                if(apply){
                                    db.AssignRelations(r=>new{Items=r.Items.Where(static row=>row.Id>0)});
                                }
                            }
                            [Procedure]
                            public void DeleteChild(int id){db.Children.Delete(new(id));}
                            [Procedure,global::Seamless.FLinq.LinqIntercept(true)]
                            public int AssignBoth(bool fail){
                                try{
                                    db.AssignRelations(r=>new{
                                        Items=r.Items.Where(static row=>row.Id==1),
                                        Archive=r.Archive.Where(static row=>row.Id==1),
                                        Copies=r.Items.Select(row=>new global::{{ns}}.Tables.dbo.Copies(new global::{{ns}}.Keys.dbo.Copies(fail?-row.Id:row.Id),row.Label))
                                    });
                                    return 0;
                                }catch(global::Seamless.Database.Query.SqlQueryException error) when(error.Number==547){
                                    return error.Number;
                                }
                            }
                        }
                    }
                }
                """;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,author,default);
            if(versioned){host.Transactions.Checkpoint();}
            AssertPublishedRelation(host);
            await AssertExpandedProcedure(host);
            Execute(engine,session,"INSERT dbo.Archive VALUES(1,N'kept'),(99,N'archived'); INSERT dbo.Children VALUES(2,N'child');");
            await AssertGatewayAssignmentsOverTds(host,engine,directory);
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items WHERE Label=N'original';"));
            Execute(engine,session,"BEGIN TRANSACTION; UPDATE dbo.Items SET Label=N'rolled' WHERE Id=1; DELETE dbo.Items WHERE Id=2; INSERT dbo.Items VALUES(3,N'rolled'); ROLLBACK TRANSACTION;");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
            Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items WHERE Label=N'rolled';"));
            Execute(engine,session,"BEGIN TRANSACTION; UPDATE dbo.Items SET Id=Id+10;");
            Assert.Equal(new object?[]{11,12},engine.Execute("SELECT Id FROM dbo.Items ORDER BY Id",session).Rows.Select(static row=>row[0]));
            Assert.Equal(11,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Label=N'original';"));
            Execute(engine,session,"ROLLBACK TRANSACTION;");

            var collision=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,"UPDATE dbo.Items SET Id=99;"));
            Assert.Equal(2627,collision.Number);
            Assert.Equal(new object?[]{1,2},engine.Execute("SELECT Id FROM dbo.Items ORDER BY Id",session).Rows.Select(static row=>row[0]));
            Assert.Equal(1,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Label=N'original';"));

            Execute(engine,session,"INSERT dbo.Children VALUES(1,N'key update'); UPDATE dbo.Children SET Id=2 WHERE Id=1;");
            Assert.Equal(new object?[]{2,"key update"},Assert.Single(engine.Execute("SELECT Id,Label FROM dbo.Children",session).Rows));
            Execute(engine,session,"DELETE dbo.Children; UPDATE dbo.Items SET Id=4,Label=N'updated' WHERE Id=1; DELETE dbo.Items WHERE Id=2; INSERT dbo.Items VALUES(3,N'inserted');");
        }
        using(var reopened=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            AssertPublishedRelation(reopened);
            var engine=new SqlExecutionEngine(reopened.Databases);
            using var session=new SessionContext(327,"fixture");
            Assert.Equal(new[]{(3,"inserted"),(4,"updated")},engine.Execute("SELECT Id,Label FROM dbo.Items ORDER BY Id",session).Rows
                .Select(row=>((int)row[0]!, (string)row[1]!)).ToArray());
            Assert.Equal(4,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Label=N'updated';"));
        }

        static Task AssertGatewayAssignmentsOverTds(GatewayDatabaseHost host,SqlExecutionEngine engine,string directory)=>
            global::Management.Tests.ManagementTransport.WithServerCertificate(async certificate=>{
                const string database="fixture";
                var adapter=host.Databases.Resolve(database).Adapter;
                var serverId=Guid.NewGuid();
                var databaseId=Guid.NewGuid();
                var schemaId=Guid.NewGuid();
                var procedures=new Dictionary<string,Guid>(StringComparer.Ordinal){
                    ["AssignBoth"]=Guid.NewGuid(),["DeleteChild"]=Guid.NewGuid()
                };
                var roleId=Guid.NewGuid();
                await using var issuer=await global::Management.Tests.OidcDevelopmentIssuer.StartAsync();
                var subject=new SecuritySubjectId(issuer.Id,"relation-writer");
                var tables=adapter.GetTables().ToDictionary(table=>table.StableObjectId!.Value,table=>(table.TableName,Id:Guid.NewGuid()));
                using var verifier=new OidcTokenVerifier(issuer.Settings);
                using var authorization=new AuthorizationManager(new(1,
                    [new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,database),
                        new(schemaId,databaseId,SecurityResourceKind.Schema,"dbo"),
                        ..procedures.Select(procedure=>new SecurityResource(procedure.Value,schemaId,SecurityResourceKind.Procedure,procedure.Key)),
                        ..tables.Values.Select(table=>new SecurityResource(table.Id,schemaId,SecurityResourceKind.Table,table.TableName))],
                    [new(roleId,"writer",[new(databaseId,SecurityPermission.Discover),
                        ..procedures.Values.Select(id=>new PermissionRule(id,SecurityPermission.Execute)),
                        ..tables.Values.Select(table=>new PermissionRule(table.Id,SecurityPermission.Read|SecurityPermission.Insert|SecurityPermission.Update|SecurityPermission.Delete))])],
                    [new(subject,SecurityPrincipalKind.User,roleId)]));
                var access=new HttpGatewayAuthorization(verifier,(identity,cancellation)=>{
                    using var session=authorization.CreateSession(identity);
                    return ValueTask.FromResult<AuthorizationLease?>(session.BeginOperation(cancellation));
                },
                    id=>id==database?databaseId:null,(target,id)=>ReferenceEquals(target,adapter)&&tables.TryGetValue(id,out var table)?table.Id:null,
                    (target,kind,schema,routine)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.Procedure&&schema=="dbo"&&
                        procedures.TryGetValue(routine,out var id)?id:(Guid?)null);
                using var tds=TdsServer.CreateAuthenticated(0,engine,certificate,access,
                    (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(authorization.CreateSession(identity)));
                tds.Start();
                var pin=Path.Combine(directory,"relation-tds.cer");
                await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
                var settings=new SqlClient.SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=database,
                    Encrypt=SqlClient.SqlConnectionEncryptOption.Strict,Pooling=false,ConnectTimeout=5,ConnectRetryCount=0};
                settings["Server Certificate"]=pin;
                await using var connection=new SqlClient.SqlConnection(settings.ConnectionString){
                    AccessToken=issuer.CreateToken(global::Management.Tests.OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database")
                };
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(40));
                await connection.OpenAsync(deadline.Token);

                await ExecuteSql("BEGIN TRANSACTION;");
                await ExecuteSql("INSERT dbo.Items VALUES(8,N'prior');");
                Assert.Equal(547,await Invoke(fail:true));
                Assert.Equal(3,await Count("SELECT COUNT(*) FROM dbo.Items;"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Items WHERE Label=N'prior';"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Archive WHERE Label=N'archived';"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Children;"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Copies;"));

                Assert.Equal(0,await Invoke(fail:false));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Items;"));
                Assert.Equal(3,await Count("SELECT COUNT(*) FROM dbo.Copies;"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Copies WHERE Id=8;"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Archive WHERE Label=N'archived';"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Children;"));
                await ExecuteSql("ROLLBACK TRANSACTION;");
                Assert.Equal(2,await Count("SELECT COUNT(*) FROM dbo.Items;"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Archive WHERE Label=N'archived';"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Children;"));

                await ExecuteSql("EXEC dbo.AssignBoth @fail=0;");
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Items;"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Items WHERE Label=N'remove';"));
                Assert.Equal(2,await Count("SELECT COUNT(*) FROM dbo.Copies;"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Archive WHERE Label=N'archived';"));
                Assert.Equal(1,await Count("SELECT COUNT(*) FROM dbo.Archive WHERE Label=N'kept';"));
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Children;"));
                await ExecuteSql("INSERT dbo.Children VALUES(1,N'point');");
                await ExecuteSql("EXEC dbo.DeleteChild @id=1;");
                Assert.Equal(0,await Count("SELECT COUNT(*) FROM dbo.Children;"));
                await ExecuteSql("DELETE dbo.Copies;");
                await ExecuteSql("INSERT dbo.Items VALUES(2,N'remove');");

                async Task<int> Invoke(bool fail){
                    using var command=new SqlClient.SqlCommand("dbo.AssignBoth",connection){CommandType=global::System.Data.CommandType.StoredProcedure};
                    command.Parameters.AddWithValue("@fail",fail);
                    var result=command.Parameters.Add("@status",global::System.Data.SqlDbType.Int);
                    result.Direction=global::System.Data.ParameterDirection.ReturnValue;
                    _=await command.ExecuteNonQueryAsync(deadline.Token);
                    return Assert.IsType<int>(result.Value);
                }
                async Task<int> Count(string sql){
                    using var command=new SqlClient.SqlCommand(sql,connection);
                    return (int)(await command.ExecuteScalarAsync(deadline.Token))!;
                }
                async Task ExecuteSql(string sql){
                    using var command=new SqlClient.SqlCommand(sql,connection);
                    _=await command.ExecuteNonQueryAsync(deadline.Token);
                }
            },includeLoopbackAddress:true);

        static async Task AssertExpandedProcedure(GatewayDatabaseHost host){
            // A native owner exercises the compiled procedure body independently of the Gateway savepoint.
            var published=Assert.Single(host.Transactions.PublishedCatalog());
            var type=published.DatabaseType;
            using var instance=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            CompiledFixtureCall.Invoke(type.GetMethod("EnsureTablesCreated")!,instance,[]);
            await using var scope=await instance.BeginTransactionScopeAsync();
            var receiverType=type.GetNestedType("IdboTransaction")!;
            var open=type.GetMethod("__OpenProcedureReceiver",global::System.Reflection.BindingFlags.Instance|global::System.Reflection.BindingFlags.NonPublic)!;
            var demands=new List<(string,bool)>();
            var receiver=CompiledFixtureCall.Invoke(open,instance,[receiverType,scope,(Action<string,bool>)((path,write)=>demands.Add((path,write)))])!;
            var procedure=type.Assembly.GetType(published.Generated.TypeNamespace+".Procedures.Routines")!.GetMethod("KeepPositive")!;
            procedure.Invoke(null,[receiver,true]);
            Assert.Contains(("dbo.Items",false),demands);
            Assert.Contains(("dbo.Items",true),demands);
            await scope.RollbackAsync();
        }

        static void AssertPublishedRelation(GatewayDatabaseHost host){
            var type=Assert.Single(host.Transactions.PublishedCatalog()).DatabaseType;
            var property=type.GetProperty("dbo")!.PropertyType.GetProperty("Items")!;
            Assert.Equal(typeof(Relation<,>),property.PropertyType.GetGenericTypeDefinition());
            Assert.NotNull(property.SetMethod);
            Assert.NotNull(type.GetNestedType("IdboTransaction")!.GetMethod("AssignRelations"));
            var archive=type.GetProperty("dbo")!.PropertyType.GetProperty("Archive")!;
            Assert.Equal(typeof(Relation<>),archive.PropertyType.GetGenericTypeDefinition());
            var publishedObjects=global::Seamless.Management.Server.NativeCatalog.Read(type,null).ToArray();
            foreach(var name in new[]{"Items","Archive"}){
                Assert.True(Assert.Single(publishedObjects,item=>item.Details.Object.Name==name).Details.UsesRelation);
            }
            var catalog=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(type).Catalog;
            var table=Assert.Single(Assert.Single(catalog.Schemas,item=>item.Name=="dbo").Tables,item=>item.Name=="Items");
            Assert.Equal("PK_Items",table.PrimaryKey?.Name);
            Assert.Equal("IX_Label",Assert.Single(table.SecondaryIndexes).Name);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullRowIndexedUpdateRangeSpillsAndMaintainsIndex(bool versioned){
        const int rowCount=128;
        const int groups=8;
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var root=Path.Combine(data,"full-row-indexed-update-range-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{
            PageSize=16<<10,ManagedMemoryLimitBytes=128<<20,TransactionMemoryLimit=16<<20,TemporaryStorageLimitBytes=128<<20
        };
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        else{options=options with{TransactionHistory=options.TransactionHistory! with{
            MaxRetainedMemoryBytes=24<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=16<<20
        }};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var label=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:10,SqlTypeName:"nvarchar");
        var text=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:1024,SqlTypeName:"nvarchar");
        var items=new TableCatalog("Items",[
            new(0,"Id",integer,false),new(1,"Label",label,false),new(2,"Amount",integer,false),new(3,"Payload",text,false)
        ],null){SecondaryIndexes=[new("IX_Label","Label")]};
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[items])],"SQL_Latin1_General_CP1_CI_AS");
        using var host=await GatewayDatabaseHost.OpenAsync(root,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>();
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(320,"fixture");
        var oversized=new string('y',1024);
        var rejected=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,$"INSERT dbo.Items VALUES(129,N'Old1',129,N'{oversized}')"));
        Assert.Equal(40515,rejected.Number);
        Assert.Contains("encoded key",rejected.Message);
        var payload=new string('x',160);
        Execute(engine,session,"INSERT dbo.Items VALUES "+string.Join(",",Enumerable.Range(1,rowCount)
            .Select(id=>$"({id},N'Old{id%groups}',{id},N'{payload}')")));

        var published=Assert.Single(host.Transactions.PublishedCatalog());
        var database=published.Adapter.Database;
        var index=Assert.IsType<SqlEqualityIndex>(published.Adapter.FindEqualityIndex("[dbo].[Items]",1));
        var schema=CompiledFixtureCall.GetValue(published.DatabaseType.GetProperty("dbo")!,database)!;
        var property=schema.GetType().GetProperty("Items")!;
        var table=property.GetValue(schema)!;
        var rowType=property.PropertyType.GetGenericArguments()[0];
        var update=typeof(SqlTransactionSemantics).GetMethod(nameof(SpillIndexedUpdateRange),
            global::System.Reflection.BindingFlags.Static|global::System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(rowType);
        foreach(var commit in new[]{false,true}){
            host.Transactions.Begin(session);
            try{
                using var binding=DatabaseRegistry.EnterSqlSession(session);
                host.Transactions.EnsureWrite(session,published.Adapter);
                CheckIndex((value)=>index.Read(value,default),updated:false);
                CompiledFixtureCall.Bind(update,wrapTargetExceptions:false).Invoke(null,[table,database,rowCount]);
                CheckIndex((value)=>index.Read(value,default),updated:true);
                if(commit){host.Transactions.Commit(session);}
                else{host.Transactions.Rollback(session);}
            }catch{
                if(session.IsInTransaction){host.Transactions.Rollback(session);}
                throw;
            }
            CheckIndex(value=>engine.Execute("SELECT Id,Label,Amount,Payload FROM dbo.Items WHERE Label=@label;",session,
                [new SqlParameter("@label",new SqlType("nvarchar",typeof(string),10))],
                new Dictionary<string,object?>{{"@label",value}}).Rows,updated:commit);
        }

        void CheckIndex(Func<string,IEnumerable<object?[]>> read,bool updated){
            for(var group=0;group<groups;group++){
                var moves=updated&&group%2==0;
                AssertRows(read($"OLD{group} "),moves?[]:Expected(group,updated));
                AssertRows(read($"new{group}"),moves?Expected(group,updated):[]);
            }
        }
        (int Id,int Amount)[] Expected(int group,bool updated)=>Enumerable.Range(1,rowCount).Where(id=>id%groups==group)
            .Select(id=>(id,updated?id+1000:id)).ToArray();
        void AssertRows(IEnumerable<object?[]> source,(int Id,int Amount)[] expected){
            var rows=source.ToArray();
            Assert.Equal(expected,rows.Select(row=>((int)row[0]!, (int)row[2]!)).OrderBy(static row=>row.Item1).ToArray());
            Assert.All(rows,row=>Assert.Equal(payload,row[3]));
        }
    }

    private static void SpillIndexedUpdateRange<TRow>(Table<TRow> table,DatabaseContainer database,int count) where TRow:struct{
        var keys=table.ToArray();
        var budget=database.ExecutionResources.Budget;
        var storageBefore=budget.TemporaryStorageBytes;
        var shape=GeneratedRecordShape.TryCreate(typeof(TRow))!;
        var idProperty=typeof(TRow).GetProperty("Id")!;
        var labelProperty=typeof(TRow).GetProperty("Label")!;
        var payloadProperty=typeof(TRow).GetProperty("Payload")!;
        var calls=0;
        var spilled=false;
        global::Seamless.Execution.ResourceReservation? reservation=null;
        try{
            var updated=table.UpdateRange(keys.Concat(keys.Take(8)),row=>{
                // 読み取りを終えた後、更新計画を構築している期間に圧力をかける。
                if(calls++==0){reservation=budget.ReserveMemory(budget.AvailableMemoryBytes-(128<<10));}
                if(!spilled&&budget.TemporaryStorageBytes>storageBefore){
                    spilled=true;
                    reservation!.Dispose();
                    reservation=null;
                }
                if(calls==count){reservation?.Dispose();reservation=null;}
                var id=(int)idProperty.GetValue(row)!;
                var label=(string)labelProperty.GetValue(row)!;
                return (TRow)shape.Create(column=>column switch{
                    "Id"=>id,
                    "Label"=>id%2==0?"New"+label[3..]:label,
                    "Amount"=>id+1000,
                    "Payload"=>payloadProperty.GetValue(row),
                    _=>throw new InvalidOperationException(column)
                });
            });
            Assert.Equal((long)count,updated);
        }finally{reservation?.Dispose();}
        Assert.True(spilled);
        Assert.Equal(count,calls);
        Assert.Equal(storageBefore,budget.TemporaryStorageBytes);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task MergeRangeEnforcesForeignKeyAndMaintainsStringIndex(bool versioned,bool keyed){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var root=Path.Combine(data,"full-row-merge-index-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        else{options=options with{TransactionHistory=options.TransactionHistory! with{MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20}};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:10,SqlTypeName:"nvarchar");
        ColumnCatalog[] columns=[new(0,"Id",integer,false),new(1,"ParentId",integer,false),new(2,"Label",text,false)];
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Parents",[new(0,"Id",integer,false)],new("PK_Parents",[new("Id",false)])),
            new TableCatalog("Children",columns,keyed?new("PK_Children",[new("Id",false)]):null),
            new TableCatalog("InputRows",columns,new("PK_InputRows",[new("Id",false)])),
            new TableCatalog("AuditRows",[new(0,"Id",integer,false)],new("PK_AuditRows",[new("Id",false)]))
        ])],"SQL_Latin1_General_CP1_CI_AS");
        using var host=await GatewayDatabaseHost.OpenAsync(root,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        var childrenDeclaration=keyed?"":$$"""
            namespace {{ns}}.Schemas{
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Children> Children=>this.Table<global::{{ns}}.Tables.dbo.Children>();
                }
            }
            """;
        var createChild=keyed?"new(new(id),row.ParentId,row.Label)":"new(new(id,row.ParentId,row.Label))";
        var updateChild=keyed?"new(new(row.Label.StartsWith(\"swap\",global::System.StringComparison.Ordinal)?21-old.Id:old.Id),row.ParentId,row.Label)":"new(new(old.Id,row.ParentId,row.Label))";
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            using Seamless.Linq;
            {{childrenDeclaration}}
            namespace {{ns}}.TableRules.dbo{
                internal static partial class Children{
                    private static class AfterUpdate{
                        public static void Update(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.Children> changes){
                            if(changes.Inserted.Count==2&&changes.Deleted.Count==2&&db.dbo.Children.LongCount==2){
                                db.dbo.AuditRows.Insert(new(new(3)));
                                return;
                            }
                            if(changes.Inserted.Count!=1||changes.Deleted.Count!=1||db.dbo.Children.LongCount!=2){
                                throw new global::System.InvalidOperationException("AFTER UPDATE did not observe both MergeRange phases.");
                            }
                            db.dbo.AuditRows.Insert(new(new(1)));
                        }
                    }
                    private static class AfterInsert{
                        public static void Insert(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.Children> changes){
                            if(changes.Inserted[0].Id==11){
                                if(changes.Inserted.Count!=1||db.dbo.Children.LongCount!=2){
                                    throw new global::System.InvalidOperationException("AFTER INSERT did not observe both MergeRange phases.");
                                }
                                db.dbo.AuditRows.Insert(new(new(2)));
                            }
                        }
                    }
                }
                internal static partial class InputRows{
                    private static class AfterInsert{
                        public static void Insert(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.InputRows> changes){
                            db.dbo.Children.MergeRange(changes.Inserted,static row=>row.Id,static row=>row.Id,
                                static (id,row)=>{{createChild}},
                                static (old,row)=>{{updateChild}});
                        }
                    }
                }
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(319,"fixture");
        void Run(string sql)=>Execute(engine,session,sql);
        Run("INSERT dbo.Parents VALUES(1); INSERT dbo.Children VALUES(10,99,N'old');");
        Run("ALTER TABLE dbo.Children WITH NOCHECK ADD CONSTRAINT FK_Children FOREIGN KEY(ParentId) REFERENCES dbo.Parents(Id);");
        if(versioned){host.Transactions.Checkpoint();}
        Run("CREATE INDEX IX_Children_Label ON dbo.Children(Label);");
        if(versioned){host.Transactions.Checkpoint();}
        Assert.NotNull(Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("fixture").Adapter).FindEqualityIndex("[dbo].[Children]",2));
        int[] Find(string label)=>engine.Execute("SELECT Id FROM dbo.Children WHERE Label=@label ORDER BY Id",session,
            [new SqlParameter("@label",new SqlType("nvarchar",typeof(string),10))],
            new Dictionary<string,object?>{{"@label",label}}).Rows.Select(static row=>(int)row[0]!).ToArray();

        Assert.Equal(new[]{10},Find("OLD"));
        var error=Assert.Throws<SqlQueryException>(()=>Run("INSERT dbo.InputRows VALUES(10,99,N'new'),(11,98,N'New ');"));
        Assert.Equal(547,error.Number);
        Assert.Equal(new[]{10},Find("old"));
        Assert.Empty(Find("NEW"));
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.InputRows;"));
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.AuditRows;"));

        Run("INSERT dbo.InputRows VALUES(10,99,N'new'),(11,1,N'New ');");
        Assert.Empty(Find("old"));
        Assert.Equal(new[]{10,11},Find("NEW"));
        Assert.Equal(99,Scalar(engine,session,"SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(1,Scalar(engine,session,"SELECT ParentId FROM dbo.Children WHERE Id=11;"));
        Assert.Equal(new object?[]{1,2},engine.Execute("SELECT Id FROM dbo.AuditRows ORDER BY Id",session).Rows.Select(static row=>row[0]).ToArray());
        if(keyed){
            Run("DELETE dbo.InputRows; INSERT dbo.InputRows VALUES(10,99,N'swap-one'),(11,1,N'swap-two');");
            Assert.Empty(Find("NEW"));
            Assert.Equal(new[]{11},Find("SWAP-ONE"));
            Assert.Equal(new[]{10},Find("SWAP-TWO"));
            Assert.Equal(99,Scalar(engine,session,"SELECT ParentId FROM dbo.Children WHERE Id=11;"));
            Assert.Equal(1,Scalar(engine,session,"SELECT ParentId FROM dbo.Children WHERE Id=10;"));
            Assert.Equal(new object?[]{1,2,3},engine.Execute("SELECT Id FROM dbo.AuditRows ORDER BY Id",session).Rows.Select(static row=>row[0]).ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullRowTriggerSpillsAndPreservesTransitionRows(bool versioned){
        const int rowCount=256;
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var root=Path.Combine(data,"full-row-trigger-spill-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20,TransactionMemoryLimit=4<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        else{options=options with{TransactionHistory=options.TransactionHistory! with{
            MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=8<<20
        }};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:256,SqlTypeName:"nvarchar");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Items",[new(0,"Id",integer,false)],new("PK_Items",[new("Id",false)])),
            new TableCatalog("Audit",[new(0,"Id",integer,false),new(1,"Score",integer,false),new(2,"Payload",text,false)],null)
        ])]);
        using var host=await GatewayDatabaseHost.OpenAsync(root,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public Table<global::{{ns}}.Tables.dbo.Audit> Audit=>this.Table<global::{{ns}}.Tables.dbo.Audit>();
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(318,"fixture");
        var payload=new string('x',256);
        Execute(engine,session,"INSERT dbo.Audit VALUES "+string.Join(",",Enumerable.Range(1,rowCount)
            .Select(id=>$"({id},{id},N'{payload}')")));

        var published=Assert.Single(host.Transactions.PublishedCatalog());
        var database=published.Adapter.Database;
        var schema=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(published.DatabaseType);
        var declarations=DatabaseTableDeclaration.Read(published.DatabaseType).ToDictionary(static table=>table.Path,StringComparer.Ordinal);
        var rowType=published.DatabaseType.Assembly.GetType(ns+".Tables.dbo.Audit",true)!;
        var idProperty=rowType.GetProperty("Id")!;
        var scoreProperty=rowType.GetProperty("Score")!;
        var payloadProperty=rowType.GetProperty("Payload")!;
        var update=new global::Seamless.Database.SqlServer.SqlServerTriggerProgram.Mutation(new("Audit","dbo",null),
            ["Id","Score","Payload"],[new("Score")],
            "SELECT Id,Score,Payload,Score+1 FROM dbo.Audit UNION ALL SELECT Id,Score,Payload,Score+1 FROM dbo.Audit");
        var operation=TriggerActionType.Insert;
        var plan=new global::Seamless.Database.SqlServer.SqlServerTriggerProgram.AfterPlan([operation],[],null,[execution=>
            execution.Apply(update,update.Evaluate(execution.Resources,execution.Prepare(update.Query),execution.Variables,execution.Options))],null);
        var budget=database.ExecutionResources.Budget;
        foreach(var commit in new[]{false,true}){
            host.Transactions.Begin(session);
            try{
                using var binding=DatabaseRegistry.EnterSqlSession(session);
                host.Transactions.EnsureWrite(session,published.Adapter);
                var tables=new global::Seamless.Database.SqlServer.SqlServerAfterTriggerTables(database,session.Transaction!.Scope,
                    schema,declarations,"dbo","Items",[new object()],[],static _=>null,static ()=>{});
                var before=budget.TemporaryStorageBytes;
                long planning=0;
                var calls=0;
                tables.Run(plan,operation,null,static (_,_)=>throw new InvalidOperationException(),static (_,error)=>throw error,change=>{
                    calls++;
                    Assert.Equal(rowCount,change.Inserted.Count);
                    Assert.Equal(rowCount,change.Deleted.Count);
                    Assert.True(budget.TemporaryStorageBytes>planning);
                    var expected=Enumerable.Range(1,rowCount).Select(id=>(id,id+1,payload)).ToArray();
                    Assert.Equal(expected,Rows(change.Inserted));
                    Assert.Equal(expected,Rows(change.Inserted));
                    var original=Enumerable.Range(1,rowCount).Select(id=>(id,id,payload)).ToArray();
                    Assert.Equal(original,Rows(change.Deleted));
                    Assert.Equal(original,Rows(change.Deleted));
                },new(){MemoryLimitBytes=192<<10},_=>{
                    planning=budget.TemporaryStorageBytes;
                    Assert.True(planning>before);
                });
                Assert.Equal(1,calls);
                Assert.Equal(before,budget.TemporaryStorageBytes);
                if(commit){host.Transactions.Commit(session);}
                else{host.Transactions.Rollback(session);}
            }catch{
                if(session.IsInTransaction){host.Transactions.Rollback(session);}
                throw;
            }
            Assert.Equal(Enumerable.Range(commit?2:1,rowCount),
                engine.Execute("SELECT Score FROM dbo.Audit ORDER BY Id",session).Rows.Select(static row=>(int)row[0]!));
        }
        (int,int,string)[] Rows(IReadOnlyList<object> rows)=>rows.Select(row=>(
            (int)idProperty.GetValue(row)!,(int)scoreProperty.GetValue(row)!,(string)payloadProperty.GetValue(row)!))
            .OrderBy(static row=>row.Item1).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedTriggerPassesStoredFullRowValuesToNextTrigger(bool versioned){
        TriggerCatalog Trigger(string table,string name,string sql)=>new(name,sql,false,false){
            Program=Assert.IsType<global::Seamless.Database.SqlServer.SqlServerTriggerProgram>(
                global::Seamless.Database.SqlServer.SqlServerTriggerProgram.Parse("dbo",table,name,false,sql))
        };
        var source=Trigger("InputRows","WriteChildren","""
            CREATE TRIGGER dbo.WriteChildren ON dbo.InputRows AFTER INSERT AS
            BEGIN
                INSERT dbo.Children(Id,Amount) SELECT Id,Amount FROM inserted;
                UPDATE dbo.Children SET Amount=Amount+1 WHERE Amount=10;
            END;
            """);
        var audit=Trigger("Children","CaptureChildren","""
            CREATE TRIGGER dbo.CaptureChildren ON dbo.Children AFTER INSERT,UPDATE AS
            BEGIN
                INSERT dbo.AuditRows(Amount,Doubled,Stamp)
                    SELECT Amount,Doubled,Stamp FROM inserted;
                INSERT dbo.AuditRows(Amount,Doubled,Stamp)
                    SELECT Amount+100,Doubled,Stamp FROM deleted;
            END;
            """);
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var binary=new DatabaseType(DatabaseTypeKind.Binary,false,MaximumLength:8,SqlTypeName:"varbinary");
        ColumnCatalog[] input=[new(0,"Id",integer,false),new(1,"Amount",integer,false)];
        const string doubled="[Amount]*2";
        var computed=new ColumnCatalog(2,"Doubled",integer,false,ComputedDefinition:doubled){
            IsComputedPersisted=true,
            ComputedExpression=global::Seamless.Database.SqlServer.SqlServerConstraintExpression.ParseComputed(doubled)
        };
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("InputRows",input,new("PK_InputRows",[new("Id",false)]),triggers:[source]),
            new TableCatalog("Children",[..input,computed,new(3,"Stamp",binary with{SqlTypeName="timestamp"},false)],null,triggers:[audit]),
            new TableCatalog("AuditRows",[new(0,"Amount",integer,false),new(1,"Doubled",integer,false),new(2,"Stamp",binary,false)],
                new("PK_AuditRows",[new("Amount",false)]))
        ])]);
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"full-row-trigger-capture-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var host=await GatewayDatabaseHost.OpenAsync(directory,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public Table<global::{{ns}}.Tables.dbo.Children> Children=>this.Table<global::{{ns}}.Tables.dbo.Children>();
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(317,"fixture");
        Execute(engine,session,"INSERT dbo.InputRows VALUES(1,10);");
        var rows=engine.Execute("SELECT Amount,Doubled,Stamp FROM dbo.AuditRows ORDER BY Amount;",session).Rows.ToArray();
        Assert.Equal(3,rows.Length);
        Assert.Equal(new object?[]{10,20},rows[0][..2]);
        Assert.Equal(new object?[]{11,22},rows[1][..2]);
        var before=ReadStamp(rows[0][2]);
        var after=ReadStamp(rows[1][2]);
        Assert.NotEqual(0UL,before);
        Assert.Equal(before+1,after);
        Assert.Equal(new object?[]{110,20},rows[2][..2]);
        Assert.Equal(before,ReadStamp(rows[2][2]));
        var stored=Assert.Single(engine.Execute("SELECT Stamp FROM dbo.Children;",session).Rows);
        Assert.Equal(after,ReadStamp(stored[0]));

        static ulong ReadStamp(object? value)=>global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(Assert.IsType<byte[]>(value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedTriggerUpdatesFullRowTarget(bool versioned){
        const string sql="""
            CREATE TRIGGER dbo.WriteChildren ON dbo.InputRows AFTER INSERT AS
            BEGIN
                INSERT dbo.Children(Id,ParentId,Note)
                    SELECT Id,ParentId,Note FROM inserted WHERE Note<>9;
                UPDATE dbo.Children SET Note=7 WHERE Note=0;
                UPDATE dbo.Children SET ParentId=Children.ParentId FROM inserted
                    WHERE Children.Id=inserted.Id AND inserted.Note=9;
            END;
            """;
        var program=global::Seamless.Database.SqlServer.SqlServerTriggerProgram.Parse("dbo","InputRows","WriteChildren",false,sql);
        Assert.NotNull(program);
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"full-row-import-trigger-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        ColumnCatalog[] columns=[new(0,"Id",integer,false),new(1,"ParentId",integer with{IsNullable=true},false),new(2,"Note",integer,false)];
        var trigger=new TriggerCatalog("WriteChildren",sql,false,false){Program=program};
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Parents",[new(0,"Id",integer,false)],new PrimaryKeyCatalog("PK_Parents",[new("Id",false)])),
            new TableCatalog("Children",columns,null),
            new TableCatalog("InputRows",columns,new PrimaryKeyCatalog("PK_InputRows",[new("Id",false)]),triggers:[trigger])
        ])]);
        using var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public Table<global::{{ns}}.Tables.dbo.Children> Children=>this.Table<global::{{ns}}.Tables.dbo.Children>();
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(316,"fixture");
        void Run(string text)=>Execute(engine,session,text);
        void Reject(string text)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Run(text)).Number);
        Run("INSERT dbo.Parents VALUES(1); INSERT dbo.Children VALUES(10,99,0),(11,NULL,0);");
        Run("ALTER TABLE dbo.Children WITH NOCHECK ADD CONSTRAINT FK_Children FOREIGN KEY(ParentId) REFERENCES dbo.Parents(Id);");
        if(versioned){host.Transactions.Checkpoint();}
        Reject("INSERT dbo.InputRows VALUES(20,99,0);");
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.InputRows;"));
        Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children WHERE Note=0;"));
        Run("INSERT dbo.InputRows VALUES(21,1,0),(22,1,0);");
        Assert.Equal(4,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children WHERE Note=7;"));
        Reject("INSERT dbo.InputRows VALUES(10,1,9);");
        Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.InputRows;"));
    }

    [Theory]
    [InlineData(false,true)]
    [InlineData(true,true)]
    [InlineData(false,false)]
    [InlineData(true,false)]
    public async Task UpdateRangeCascadesThroughKeyExchanges(bool versioned,bool keyed){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var root=Path.Combine(data,"update-range-foreign-key-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var label=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:10,SqlTypeName:"nvarchar");
        var id=new ColumnCatalog(0,"Id",number,false);
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Parents",[id,new(1,"Label",label,false)],keyed?new("PK_Parents",[new("Id",false)]):null,
                keyed?[]:[new("UQ_Parents",[new("Id",false)])]),
            new TableCatalog("Children",[id,new(1,"ParentId",number,false)],new("PK_Children",[new("Id",false)])){
                ForeignKeys=[new("FK_Children_Parents","dbo","Parents",[("ParentId","Id")],"CASCADE","CASCADE")]
            },
            new TableCatalog("ChildKeys",[id,new(1,"Origin",number,false)],new("PK_ChildKeys",[new("Id",false)])){
                ForeignKeys=[new("FK_ChildKeys_Parents","dbo","Parents",[("Id","Id")],"CASCADE","CASCADE")]
            },
            new TableCatalog("Grandchildren",[id,new(1,"Origin",number,false)],new("PK_Grandchildren",[new("Id",false)])){
                ForeignKeys=[new("FK_Grandchildren_ChildKeys","dbo","ChildKeys",[("Id","Id")],"CASCADE","CASCADE")]
            },
            new TableCatalog("Audit",[id,new(1,"Operations",number,false)],new("PK_Audit",[new("Id",false)])),
            new TableCatalog("Edits",[id,new(1,"OldId",number,false),new(2,"NewId",number,false),new(3,"Label",label,false)],new("PK_Edits",[new("Id",false)]))
        ])]);
        using var host=await GatewayDatabaseHost.OpenAsync(root,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        var declaration=keyed?"":$$"""
            namespace {{ns}}.Schemas{
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Parents> Parents=>this.Table<global::{{ns}}.Tables.dbo.Parents>();
                }
            }
            """;
        var keys=keyed
            ?$$"""global::System.Linq.Enumerable.Select(changes.Inserted,static row=>new global::{{ns}}.Keys.dbo.Parents(row.OldId))"""
            :"""global::System.Linq.Enumerable.Where(db.dbo.Parents,row=>edits.ContainsKey(row.Id))""";
        var replacement=keyed?"new(new(edits[row.Id].NewId),edits[row.Id].Label)":"new(new(edits[row.Id].NewId,edits[row.Id].Label))";
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            {{declaration}}
            namespace {{ns}}.TableRules.dbo{
                internal static partial class ChildKeys{
                    private static class AfterUpdate{
                        public static void CountChanges(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.ChildKeys> changes){
                            if(changes.Inserted.Count!=2||changes.Deleted.Count!=2){
                                throw new global::System.InvalidOperationException("Expected one cascade notification for two children.");
                            }
                            db.dbo.Audit.Update(new(1),static row=>new(new(row.Id),row.Operations+1));
                        }
                    }
                }
                internal static partial class Edits{
                    private static class AfterInsert{
                        public static void EditParents(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.Edits> changes){
                            var edits=global::System.Linq.Enumerable.ToDictionary(changes.Inserted,static row=>row.OldId);
                            db.dbo.Parents.UpdateRange(
                                {{keys}},row=>{{replacement}});
                        }
                    }
                }
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(331,"fixture");
        void Run(string sql)=>Execute(engine,session,sql);
        int Read(string sql)=>Scalar(engine,session,sql);
        Run("INSERT dbo.Parents VALUES(1,N'a'),(2,N'b'); INSERT dbo.Children VALUES(10,1),(20,2); INSERT dbo.ChildKeys VALUES(1,10),(2,20); INSERT dbo.Grandchildren VALUES(1,100),(2,200); INSERT dbo.Audit VALUES(1,0);");
        Run("CREATE INDEX IX_Parents_Label ON dbo.Parents(Label);");
        if(versioned){host.Transactions.Checkpoint();}

        Run("INSERT dbo.Edits VALUES(1,1,1,N'changed');");
        Assert.Equal(1,Read("SELECT COUNT(*) FROM dbo.Children WHERE Id=10 AND ParentId=1;"));
        Assert.Equal(1,Read("SELECT Id FROM dbo.Parents WHERE Label=N'changed';"));
        Assert.Equal(0,Read("SELECT COUNT(*) FROM dbo.Parents WHERE Label=N'a';"));
        Assert.Equal(0,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
        Run("BEGIN TRANSACTION; INSERT dbo.Edits VALUES(2,1,3,N'moved'),(3,2,4,N'other');");
        Assert.Equal(3,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(3,Read("SELECT Id FROM dbo.Parents WHERE Label=N'moved';"));
        Assert.Equal(1,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
        Assert.Equal(4,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));
        Run("ROLLBACK TRANSACTION;");
        Assert.Equal(1,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(1,Read("SELECT Id FROM dbo.Parents WHERE Label=N'changed';"));
        Assert.Equal(0,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
        Assert.Equal(2,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));
        Run("INSERT dbo.Edits VALUES(2,1,3,N'moved'),(3,2,4,N'other');");
        Assert.Equal(3,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(4,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));

        Run("BEGIN TRANSACTION; INSERT dbo.Edits VALUES(4,3,4,N'moved'),(5,4,3,N'other');");
        Assert.Equal(4,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(3,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));
        Assert.Equal(4,Read("SELECT Id FROM dbo.Parents WHERE Label=N'moved';"));
        Assert.Equal(2,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
        Assert.Equal(10,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=4;"));
        Assert.Equal(20,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=3;"));
        Assert.Equal(100,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=4;"));
        Assert.Equal(200,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=3;"));
        Run("ROLLBACK TRANSACTION;");
        Assert.Equal(3,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(4,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));
        Assert.Equal(10,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=3;"));
        Assert.Equal(20,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=4;"));
        Assert.Equal(100,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=3;"));
        Assert.Equal(200,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=4;"));
        Assert.Equal(1,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
        Run("INSERT dbo.Edits VALUES(4,3,4,N'moved'),(5,4,3,N'other');");
        Assert.Equal(4,Read("SELECT ParentId FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(3,Read("SELECT ParentId FROM dbo.Children WHERE Id=20;"));
        Assert.Equal(10,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=4;"));
        Assert.Equal(20,Read("SELECT Origin FROM dbo.ChildKeys WHERE Id=3;"));
        Assert.Equal(100,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=4;"));
        Assert.Equal(200,Read("SELECT Origin FROM dbo.Grandchildren WHERE Id=3;"));
        Assert.Equal(2,Read("SELECT Operations FROM dbo.Audit WHERE Id=1;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullRowForeignKeyFollowsChildUpdatedByTrigger(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"full-row-fk-trigger-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        ColumnCatalog[] columns=[new(0,"Id",integer,false),new(1,"ParentId",integer,false),new(2,"Note",integer,false)];
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Parents",[new(0,"Id",integer,false)],new PrimaryKeyCatalog("PK_Parents",[new("Id",false)])),
            new TableCatalog("Children",columns,null),
            new TableCatalog("InputRows",columns,new PrimaryKeyCatalog("PK_InputRows",[new("Id",false)]))
        ])]);
        using var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(315,"fixture");
        void Run(string sql)=>Execute(engine,session,sql);
        Run("INSERT dbo.Parents VALUES(1); INSERT dbo.Children VALUES(10,99,0);");
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas{
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Children> Children=>this.Table<global::{{ns}}.Tables.dbo.Children>();
                }
            }
            namespace {{ns}}.TableRules.dbo{
                internal static partial class InputRows{
                    private static class AfterInsert{
                        public static void Insert(global::{{initial.DatabaseType.FullName}} db,
                            RowChanges<global::{{ns}}.Tables.dbo.InputRows> changes){
                            var children=db.dbo.Children;
                            foreach(var row in changes.Inserted){children.Insert(new(new(row.Id,row.ParentId,row.Note)));}
                            children.UpdateRange(global::System.Linq.Enumerable.Where(children,static row=>row.Note==0),
                                static row=>new(new(row.Id,row.ParentId,7)));
                            children.DeleteRange(global::System.Linq.Enumerable.Where(children,static row=>row.Note==-1));
                        }
                    }
                }
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        Run("ALTER TABLE dbo.Children WITH NOCHECK ADD CONSTRAINT FK_Children FOREIGN KEY(ParentId) REFERENCES dbo.Parents(Id);");
        if(versioned){host.Transactions.Checkpoint();}

        var error=Assert.Throws<SqlQueryException>(()=>Run("INSERT dbo.InputRows VALUES(20,99,0);"));
        Assert.Equal(547,error.Number);
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.InputRows;"));
        Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children;"));
        Assert.Equal(0,Scalar(engine,session,"SELECT Note FROM dbo.Children WHERE Id=10;"));
        Run("INSERT dbo.InputRows VALUES(21,1,0); INSERT dbo.InputRows VALUES(22,99,-1);");
        Assert.Equal(7,Scalar(engine,session,"SELECT Note FROM dbo.Children WHERE Id=10;"));
        Assert.Equal(7,Scalar(engine,session,"SELECT Note FROM dbo.Children WHERE Id=21;"));
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children WHERE Id=22;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedFullRowStringIndexTracksTransactionsAndReopen(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"full-row-index-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,true,MaximumLength:10,SqlTypeName:"nvarchar");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[new TableCatalog("Items",[
            new(0,"Id",integer,false),new(1,"Label",text,false),new(2,"Amount",integer,false)
        ],null)])],"SQL_Latin1_General_CP1_CI_AS");
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(313,"fixture");
            void Run(string sql)=>Execute(engine,session,sql);
            Run("INSERT dbo.Items VALUES (1,N'abc',10),(1,N'ABC ',20),(2,NULL,30);");
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            var ns=initial.Generated.TypeNamespace;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>();
                }
                """,default);
            if(versioned){host.Transactions.Checkpoint();}
            Run("CREATE INDEX IX_Label ON dbo.Items(Label);");
            if(versioned){host.Transactions.Checkpoint();}
            var definition=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(Assert.Single(host.Transactions.PublishedCatalog()).DatabaseType);
            Assert.Equal("IX_Label",Assert.Single(Assert.Single(Assert.Single(definition.Catalog.Schemas).Tables).SecondaryIndexes).Name);
            CheckIndex(host,engine,session,"ABC",10,20);
            Run("BEGIN TRANSACTION; UPDATE dbo.Items SET Amount=15 WHERE Amount=10; DELETE dbo.Items WHERE Amount=20;");
            CheckIndex(host,engine,session,"abc ",15);
            Run("ROLLBACK TRANSACTION");
            CheckIndex(host,engine,session,"abc",10,20);
            Run("BEGIN TRANSACTION; TRUNCATE TABLE dbo.Items;");
            CheckIndex(host,engine,session,"abc");
            Run("ROLLBACK TRANSACTION");
            CheckIndex(host,engine,session,"ABC",10,20);
            Run("UPDATE dbo.Items SET Label=N'abc' WHERE Id=2; DELETE dbo.Items WHERE Amount=20;");
            CheckIndex(host,engine,session,"ABC",10,30);
            host.Transactions.Checkpoint();
            Run("TRUNCATE TABLE dbo.Items; INSERT dbo.Items VALUES (3,N'aBc ',40);");
            CheckIndex(host,engine,session,"abc",40);
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(314,"fixture");
            CheckIndex(host,engine,session,"ABC",40);
        }

        static void CheckIndex(GatewayDatabaseHost host,SqlExecutionEngine engine,SessionContext session,string value,params object?[] expected){
            var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("fixture").Adapter);
            Assert.NotNull(adapter.FindEqualityIndex("[dbo].[Items]",1));
            Assert.Equal(expected,engine.Execute("SELECT Amount FROM dbo.Items WHERE Label=@label ORDER BY Amount",session,
                [new SqlParameter("@label",new SqlType("nvarchar",typeof(string),10))],
                new Dictionary<string,object?>{{"@label",value}}).Rows.Select(static row=>row[0]).ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedFullRowChildChecksUntrustedForeignKey(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"full-row-fk-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Parents",[new(0,"Id",integer,false)],null,[new UniqueKeyCatalog("UQ_Parents",[new("Id",false)])]),
            new TableCatalog("Children",[new(0,"Id",integer,false),new(1,"ParentId",integer with{IsNullable=true},false),new(2,"Note",integer,false)],null)
        ])]);
        using var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(312,"fixture");
        void Run(string sql)=>Execute(engine,session,sql);
        void Reject(string sql)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Run(sql)).Number);

        Run("INSERT dbo.Parents VALUES(1); INSERT dbo.Children VALUES(10,99,0),(11,1,0);");
        var initial=Assert.Single(host.Transactions.PublishedCatalog());
        var ns=initial.Generated.TypeNamespace;
        host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,$$"""
            using Seamless.Database;
            namespace {{ns}}.Schemas;
            public sealed partial class dbo{
                public Table<global::{{ns}}.Tables.dbo.Parents> Parents=>this.Table<global::{{ns}}.Tables.dbo.Parents>();
                public Table<global::{{ns}}.Tables.dbo.Children> Children=>this.Table<global::{{ns}}.Tables.dbo.Children>();
            }
            """,default);
        if(versioned){host.Transactions.Checkpoint();}
        Run("ALTER TABLE dbo.Children WITH NOCHECK ADD CONSTRAINT FK_Children FOREIGN KEY(ParentId) REFERENCES dbo.Parents(Id);");
        if(versioned){host.Transactions.Checkpoint();}
        Run("UPDATE dbo.Children SET Note=7; INSERT dbo.Children VALUES(12,NULL,0);");
        Reject("UPDATE dbo.Children SET ParentId=ParentId WHERE Id=10;");
        Reject("INSERT dbo.Children VALUES(13,1,0),(14,98,0);");
        Reject("DELETE dbo.Parents WHERE Id=1;");
        Reject("UPDATE dbo.Parents SET Id=2 WHERE Id=1;");
        Assert.Equal(3,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children;"));
        Assert.Equal(7,Scalar(engine,session,"SELECT Note FROM dbo.Children WHERE Id=10;"));
        Run("UPDATE dbo.Children SET ParentId=1 WHERE Id=10; DELETE dbo.Children WHERE ParentId=1; DELETE dbo.Parents WHERE Id=1;");
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Parents;"));
        Run("ALTER TABLE dbo.Children DROP CONSTRAINT FK_Children;");
        if(versioned){host.Transactions.Checkpoint();}
        Run("ALTER TABLE dbo.Children ADD CONSTRAINT FK_Children FOREIGN KEY(ParentId) REFERENCES dbo.Parents(Id) ON UPDATE CASCADE ON DELETE CASCADE;");
        if(versioned){host.Transactions.Checkpoint();}
        Run("INSERT dbo.Parents VALUES(2); INSERT dbo.Children VALUES(13,2,0); UPDATE dbo.Parents SET Id=3 WHERE Id=2;");
        Assert.Equal(3,Scalar(engine,session,"SELECT ParentId FROM dbo.Children WHERE Id=13;"));
        Run("DELETE dbo.Parents WHERE Id=3;");
        Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Children WHERE Id=13;"));
    }

    [Fact]
    public async Task DropAuthoredTableRebuildsDatabaseAndRejectsOldDeclaration(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"drop-authored-table-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[new TableCatalog("Items",[new(0,"Id",integer,false)],null),
            new TableCatalog("Keep",[new(0,"Id",integer,false)],null)])]);
        string author;int tableId;
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            var ns=initial.Generated.TypeNamespace;
            author=$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items{
                        [return:global::Seamless.Linq.UnorderedEnumerable] get=>this.Table<global::{{ns}}.Tables.dbo.Items>();
                    }
                    public Table<global::{{ns}}.Tables.dbo.Keep> Keep{
                        [return:global::Seamless.Linq.UnorderedEnumerable] get=>this.Table<global::{{ns}}.Tables.dbo.Keep>();
                    }
                }
                """;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,author,default);
            var published=Assert.Single(host.Transactions.PublishedCatalog());
            tableId=published.Schema.Tables.Single(table=>table.Name=="Items").Id;
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(434,"fixture");
            Execute(engine,session,"INSERT dbo.Items VALUES(1); INSERT dbo.Keep VALUES(2); BEGIN TRANSACTION; DROP TABLE dbo.Items; ROLLBACK TRANSACTION;");
            Assert.Equal(1,Scalar(engine,session,"SELECT Id FROM dbo.Items;"));
            Execute(engine,session,"DROP TABLE dbo.Items;");
            var dropped=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.NotEqual(published.Hash,dropped.Hash);
            Assert.DoesNotContain(" Items{",dropped.Schema.AuthorSource);
            Assert.Contains(" Keep{",dropped.Schema.AuthorSource);
            Assert.Equal(2,Scalar(engine,session,"SELECT Id FROM dbo.Keep;"));
            host.Transactions.Checkpoint();
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var current=Assert.Single(host.Transactions.PublishedCatalog());
            var error=Assert.Throws<SqlQueryException>(()=>host.Transactions.ApplyAuthorSource("fixture",current.Epoch,author,default));
            Assert.Equal(2714,error.Number);
            Assert.Contains("dbo.Items",error.Message);
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(435,"fixture");
            Execute(engine,session,"CREATE TABLE dbo.Items(Id int NOT NULL);");
            var reopened=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.NotEqual(tableId,reopened.Schema.Tables.Single(table=>table.Name=="Items").Id);
            Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
        }
    }

    private static RuntimeSqlGeneratedRoot Database()=>new(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
    private static void Execute(SqlExecutionEngine engine,SessionContext session,string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
    private static int Scalar(SqlExecutionEngine engine,SessionContext session,string sql)=>Convert.ToInt32(Assert.Single(engine.Execute(sql,session).Rows)[0]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedFullRowCheckValidatesNewWritesAndPreservesExistingRows(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var directory=Path.Combine(data,"full-row-check-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[new TableCatalog("Items",
            [new(0,"Id",integer,false),new(1,"Qty",integer with{IsNullable=true},false),new(2,"Note",integer,false)],null)])]);
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(310,"fixture");
            Execute(engine,session,"INSERT dbo.Items VALUES(1,-1,0);");
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            var ns=initial.Generated.TypeNamespace;
            var author=$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>();
                }
                """;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,author,default);
            if(versioned){host.Transactions.Checkpoint();}
            Execute(engine,session,"ALTER TABLE dbo.Items WITH NOCHECK ADD CONSTRAINT CK_Qty CHECK(Qty>0);");
            if(versioned){host.Transactions.Checkpoint();}
            Assert.True(Untrusted(engine,session));
            Execute(engine,session,"UPDATE dbo.Items SET Note=7 WHERE Id=1; INSERT dbo.Items VALUES(2,NULL,0);");
            Reject(engine,session,"UPDATE dbo.Items SET Qty=Qty WHERE Id=1;");
            Reject(engine,session,"INSERT dbo.Items VALUES(3,1,0),(4,-2,0);");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
            Reject(engine,session,"ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty;");
            if(versioned){host.Transactions.Checkpoint();}
            Assert.True(Untrusted(engine,session));
            Assert.Equal(-1,Scalar(engine,session,"SELECT Qty FROM dbo.Items WHERE Id=1;"));
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(311,"fixture");
            Assert.True(Untrusted(engine,session));
            Assert.Equal(7,Scalar(engine,session,"SELECT Note FROM dbo.Items WHERE Id=1;"));
            Reject(engine,session,"INSERT dbo.Items VALUES(3,-2,0);");
            Execute(engine,session,"UPDATE dbo.Items SET Qty=1 WHERE Id=1; ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty;");
            if(versioned){host.Transactions.Checkpoint();}
            Assert.False(Untrusted(engine,session));
            Reject(engine,session,"UPDATE dbo.Items SET Qty=0 WHERE Id=1;");
        }

        static bool Untrusted(SqlExecutionEngine engine,SessionContext session)=>
            Assert.IsType<bool>(Assert.Single(engine.Execute("SELECT is_not_trusted FROM sys.check_constraints WHERE name='CK_Qty';",session).Rows)[0]);
        static void Reject(SqlExecutionEngine engine,SessionContext session,string sql)=>
            Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute(engine,session,sql)).Number);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddedPublishedCheckValidatesExistingRows(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var directory=Path.Combine(data,"keyed-check-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var rate=new DatabaseType(DatabaseTypeKind.Decimal,false,Precision:5,Scale:2,SqlTypeName:"decimal");
        // 照合順序とビューを持つ DB では、CHECK を C# の規則として公開し、行の書き込み時に検査する。
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[new TableCatalog("Items",
            [new(0,"Id",integer,false),new(1,"Qty",integer,false),new(2,"Rate",rate,false)],new("PK_Items",[new("Id",false)]))],
            [new ViewCatalog("ItemIds",[new(0,"Id",integer,false)],null,"CREATE VIEW dbo.ItemIds AS SELECT Id FROM dbo.Items")])],"Japanese_CI_AS");
        using var host=await GatewayDatabaseHost.OpenAsync(directory,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[catalog]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(312,"fixture");
        Execute(engine,session,"INSERT dbo.Items VALUES(1,-1,0.4);");
        Reject("ALTER TABLE dbo.Items ADD CONSTRAINT CK_Qty CHECK(Qty>0);");
        Assert.Equal(0,Trusted());
        Run("ALTER TABLE dbo.Items WITH NOCHECK ADD CONSTRAINT CK_Qty CHECK(Qty>0);");
        Reject("ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty;");
        Assert.Equal(0,Trusted());
        Run("UPDATE dbo.Items SET Qty=1 WHERE Id=1; ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty;");
        Run("ALTER TABLE dbo.Items ADD CONSTRAINT CK_Rate CHECK(Rate>0);");
        Run("ALTER TABLE dbo.Items ADD Extra int NULL;");
        Assert.Equal(2,Trusted());
        var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("fixture").Adapter);
        Assert.True(adapter.HasPublishedCheck("dbo","Items","CK_Qty")&&adapter.HasPublishedCheck("dbo","Items","CK_Rate"));
        Reject("UPDATE dbo.Items SET Qty=0 WHERE Id=1;");
        // 型の変更で値が変わる行は、検証済みの CHECK でも検査し直す。
        Reject("ALTER TABLE dbo.Items ALTER COLUMN Rate int NOT NULL;");
        Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items WHERE Rate=0.4;"));

        void Run(string sql){Execute(engine,session,sql);if(versioned){host.Transactions.Checkpoint();}}
        void Reject(string sql)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute(engine,session,sql)).Number);
        int Trusted()=>Scalar(engine,session,"SELECT COUNT(*) FROM sys.check_constraints WHERE is_not_trusted=0;");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedFullRowIdentityTruncateFollowsTransaction(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var directory=Path.Combine(data,"full-row-identity-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var identity=new ColumnCatalog(0,"Id",integer,true){IdentitySeed=10,IdentityIncrement=2};
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[new TableCatalog("Items",[identity,new(1,"Amount",integer,false)],null)])]);
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(308,"fixture");
            Execute(engine,session,"INSERT dbo.Items(Amount) VALUES(1);");
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            var ns=initial.Generated.TypeNamespace;
            var author=$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>();
                }
                """;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,author,default);
            Execute(engine,session,"INSERT dbo.Items(Amount) VALUES(2);");
            Assert.Equal(12,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=2;"));
            Execute(engine,session,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Items; INSERT dbo.Items(Amount) VALUES(3);");
            Assert.Equal(10,Scalar(engine,session,"SELECT Id FROM dbo.Items;"));
            Execute(engine,session,"ROLLBACK TRANSACTION; INSERT dbo.Items(Amount) VALUES(4);");
            Assert.Equal(3,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
            Assert.Equal(14,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=4;"));
            Execute(engine,session,"DELETE FROM dbo.Items; INSERT dbo.Items(Amount) VALUES(5);");
            Assert.Equal(16,Scalar(engine,session,"SELECT Id FROM dbo.Items;"));
            Execute(engine,session,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Items; COMMIT TRANSACTION; INSERT dbo.Items(Amount) VALUES(6);");
            Assert.Equal(10,Scalar(engine,session,"SELECT Id FROM dbo.Items;"));
            Assert.Equal(8102,Assert.Throws<SqlQueryException>(()=>Execute(engine,session,"UPDATE dbo.Items SET Id=42;")).Number);
            Execute(engine,session,"UPDATE dbo.Items SET Amount=7;");
        }
        using(var reopened=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var engine=new SqlExecutionEngine(reopened.Databases);
            using var session=new SessionContext(309,"fixture");
            Assert.Equal(10,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=7;"));
            Execute(engine,session,"INSERT dbo.Items(Amount) VALUES(8);");
            Assert.Equal(12,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=8;"));
            var publication=Assert.Single(reopened.Transactions.PublishedCatalog());
            reopened.Transactions.Begin(session);
            try{
                using var binding=DatabaseRegistry.EnterSqlSession(session);
                reopened.Transactions.EnsureWrite(session,publication.Adapter);
                var schema=CompiledFixtureCall.GetValue(publication.DatabaseType.GetProperty("dbo")!,publication.Adapter.Database)!;
                var property=schema.GetType().GetProperty("Items")!;
                var table=property.GetValue(schema)!;
                var rowType=property.PropertyType.GetGenericArguments()[0];
                var shape=GeneratedRecordShape.TryCreate(rowType)!;
                var inserted=shape.Create(column=>column=="Id"?40:9);
                var edited=shape.Create(column=>column=="Id"?41:9);
                const global::System.Reflection.BindingFlags direct=global::System.Reflection.BindingFlags.DoNotWrapExceptions;
                property.PropertyType.GetMethod("Insert",[rowType])!.Invoke(table,direct,null,[inserted],null);
                var error=Assert.Throws<SqlQueryException>(()=>property.PropertyType.GetMethod("Replace",[rowType,rowType])!
                    .Invoke(table,direct,null,[inserted,edited],null));
                Assert.Equal(8102,error.Number);
                reopened.Transactions.Commit(session);
            }catch{
                if(session.IsInTransaction){reopened.Transactions.Rollback(session);}
                throw;
            }
            Execute(engine,session,"INSERT dbo.Items(Amount) VALUES(10);");
            Assert.Equal(40,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=9;"));
            Assert.Equal(42,Scalar(engine,session,"SELECT Id FROM dbo.Items WHERE Amount=10;"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedFullRowTableKeepsItsKeyAcrossGatewayGenerations(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var directory=Path.Combine(data,"authored-full-row-publication-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        else{options=options with{TransactionHistory=options.TransactionHistory! with{MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=8<<20}};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[
            new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Amount",integer,false)],null),
            new TableCatalog("ImportedRows",[new(0,"Value",integer,false)],null)
        ])]);
        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(305,"fixture");
            Execute(engine,session,"INSERT dbo.Items VALUES (1,10),(1,20); INSERT dbo.ImportedRows VALUES (7),(7);");
            var initial=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.Contains(initial.Generated.Tables.Single(table=>table.SourceTable=="Items").Columns,static column=>column.IsSynthetic);
            var ns=initial.Generated.TypeNamespace;
            var author=$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>();
                }
                """;
            host.Transactions.ApplyAuthorSource("fixture",initial.Epoch,author,default);
            var authored=Assert.Single(host.Transactions.PublishedCatalog());
            Assert.NotEqual(initial.Epoch,authored.Epoch);
            Assert.DoesNotContain(authored.Generated.Tables.Single(table=>table.SourceTable=="Items").Columns,static column=>column.IsSynthetic);
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.ImportedRows;"));
            Execute(engine,session,"ALTER TABLE dbo.Items ADD Memo int NULL;");
            Assert.NotEqual(authored.Epoch,Assert.Single(host.Transactions.PublishedCatalog()).Epoch);
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items WHERE Memo IS NULL;"));
            Execute(engine,session,"ALTER TABLE dbo.Items ADD Doubled AS Amount*2 PERSISTED;");
            Assert.Equal(60,Scalar(engine,session,"SELECT SUM(Doubled) FROM dbo.Items;"));
            CheckDuplicate(engine,session,"UPDATE dbo.Items SET Amount=30;");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items WHERE Amount IN (10,20);"));
            CheckDuplicate(engine,session,"INSERT dbo.Items(Id,Amount) VALUES (1,30),(1,10);");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
            Execute(engine,session,"UPDATE dbo.Items SET Amount=30 WHERE Amount=10; DELETE FROM dbo.Items WHERE Amount=20;");
        }
        using(var reopened=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var engine=new SqlExecutionEngine(reopened.Databases);
            using var session=new SessionContext(306,"fixture");
            Assert.Equal(30,Scalar(engine,session,"SELECT Amount FROM dbo.Items;"));
            Assert.Equal(60,Scalar(engine,session,"SELECT Doubled FROM dbo.Items;"));
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.ImportedRows;"));
            CheckDuplicate(engine,session,"INSERT dbo.Items(Id,Amount) VALUES (1,30);");
            Execute(engine,session,"ALTER TABLE dbo.Items ADD Stamp rowversion;");
            var stamp=Version(engine,session,"SELECT Stamp FROM dbo.Items;");
            Assert.NotEqual(0UL,stamp);
            Assert.Equal(stamp,Version(engine,session,"SELECT @@DBTS;"));
            var current=Assert.Single(reopened.Transactions.PublishedCatalog());
            var ns=current.Generated.TypeNamespace;
            var author=$$"""
                using Seamless.Database;
                namespace {{ns}}.Schemas;
                public sealed partial class dbo{
                    public Table<global::{{ns}}.Tables.dbo.Items> Items=>this.Table<global::{{ns}}.Tables.dbo.Items>()
                        .After(TriggerEvent.Insert|TriggerEvent.Update,CheckStamp);
                    internal static void CheckStamp(RowChanges<global::{{ns}}.Tables.dbo.Items> changes){
                        if(changes.Inserted.Count!=1){throw new global::System.InvalidOperationException("Unexpected transition count.");}
                        foreach(var row in changes.Inserted){
                            if(global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(row.Stamp)==0){
                                throw new global::System.InvalidOperationException("The transition has no allocated rowversion.");
                            }
                        }
                    }
                }
                """;
            reopened.Transactions.ApplyAuthorSource("fixture",current.Epoch,author,default);
            Assert.Equal(stamp,Version(engine,session,"SELECT Stamp FROM dbo.Items;"));
            Execute(engine,session,"INSERT dbo.Items(Id,Amount) VALUES (2,30);");
            Assert.Equal(stamp+1,Version(engine,session,"SELECT Stamp FROM dbo.Items WHERE Id=2;"));
            Execute(engine,session,"UPDATE dbo.Items SET Amount=Amount WHERE Id=1;");
            Assert.Equal(stamp+2,Version(engine,session,"SELECT Stamp FROM dbo.Items WHERE Id=1;"));
            Execute(engine,session,"BEGIN TRANSACTION; UPDATE dbo.Items SET Amount=31 WHERE Id=1;");
            Assert.Equal(stamp+3,Version(engine,session,"SELECT Stamp FROM dbo.Items WHERE Id=1;"));
            Execute(engine,session,"ROLLBACK TRANSACTION; ALTER TABLE dbo.Items ADD Flag int NULL;");
            Assert.Equal(stamp+2,Version(engine,session,"SELECT Stamp FROM dbo.Items WHERE Id=1;"));
            Assert.Equal(stamp+3,Version(engine,session,"SELECT @@DBTS;"));
            Execute(engine,session,"DELETE FROM dbo.Items WHERE Id=2;");
            Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.Items;"));
        }
        using(var reopened=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            var engine=new SqlExecutionEngine(reopened.Databases);
            using var session=new SessionContext(307,"fixture");
            var stored=Version(engine,session,"SELECT Stamp FROM dbo.Items;");
            Assert.Equal(stored+1,Version(engine,session,"SELECT @@DBTS;"));
        }

        static ulong Version(SqlExecutionEngine engine,SessionContext session,string sql)=>
            global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(Assert.IsType<byte[]>(Assert.Single(engine.Execute(sql,session).Rows)[0]));

        static void CheckDuplicate(SqlExecutionEngine engine,SessionContext session,string sql){
            var error=Record.Exception(()=>Execute(engine,session,sql));
            Assert.True(error is SqlQueryException{Number:2627},$"{sql}\n{error}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthoredFullRowKeySurvivesTypedGenerationCopy(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var root=Path.Combine(data,"authored-full-row-copy-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source=Build("Source",false);
        var target=Build("Target",true);
        var sourceOptions=Options("source");
        var targetOptions=Options("target");
        using(var old=source.Load(sourceOptions)){
            Assert.Equal(2,TypedGenerationMigrator.Import(old,new FullRowSeed()));
            using var next=target.Load(targetOptions);
            var mapping=new MigrationPlan(1,[new(1,"Id",SqlType.Int,false),new(2,"Amount",SqlType.Int,false)],
                [new(1,"Id",SqlType.Int,false),new(2,"Amount",SqlType.Int,false),new(3,"Memo",SqlType.Int,true)]);
            long Copy()=>TypedGenerationMigrator.Prepare(old,next,[new("FullRows","FullRows",mapping)],new());
            Assert.Equal(2,versioned?old.Database.InImplicitTransaction(Copy):Copy());
            if(versioned){Assert.Equal(new[]{(10,(int?)null),(20,(int?)null)},ReadVersioned(next));}
            else{
                var engine=new SqlExecutionEngine(next.Adapter);
                using var session=new SessionContext(201,next.Adapter.DatabaseName);
                Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM FullRows WHERE Memo IS NULL;"));
                var error=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,"UPDATE FullRows SET Amount=30;"));
                Assert.Equal(2627,error.Number);
                Assert.Equal(new[]{10,20},Amounts(engine,session));
                Execute(engine,session,"UPDATE FullRows SET Amount=30 WHERE Amount=10;");
                Execute(engine,session,"DELETE FROM FullRows WHERE Amount=20;");
                Assert.Equal(new[]{30},Amounts(engine,session));
            }
        }
        using(var reopened=target.Load(targetOptions)){
            if(versioned){Assert.Equal(new[]{(10,(int?)null),(20,(int?)null)},ReadVersioned(reopened));}
            else{
                var engine=new SqlExecutionEngine(reopened.Adapter);
                using var session=new SessionContext(202,reopened.Adapter.DatabaseName);
                Assert.Equal(new[]{30},Amounts(engine,session));
            }
        }

        DatabaseContainerOptions Options(string name)=>(versioned?GatewayVersionedTransactions.Options():DatabaseContainerOptions.InMemory) with{
            StorageMode=DatabaseStorageMode.Storage,StorageDirectory=Path.Combine(root,name),
            IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=Path.Combine(root,"work"),
        };

        GeneratedAssemblyArtifact Build(string name,bool addsColumn){
            var text=$$"""
                using Seamless.Database;
                namespace FullRowMigration;
                internal static partial class DatabaseGenerator;
                public readonly record struct Row(int Id,int Amount{{(addsColumn?",int? Memo":"")}});
                public sealed partial class {{name}}(DatabaseContainerOptions options):DatabaseContainer(options){
                    public const string GeneratedSchemaFingerprint="{{name}}";
                    public Table<Row> FullRows=>this.Table<Row>();
                }
                """;
            using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(new("1",[new("Db.cs",text)],[]));
            Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(static issue=>issue.Message)));
            var assembly=Path.Combine(root,name+".dll");
            File.WriteAllBytes(assembly,compiled.AssemblyBytes);
            var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
            GeneratedColumnBinding[] columns=[new("Id","Id",integer),new("Amount","Amount",integer)];
            if(addsColumn){columns=[..columns,new("Memo","Memo",integer with{IsNullable=true})];}
            return new(Guid.NewGuid().ToString("N"),assembly,Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(compiled.AssemblyBytes)),
                "FullRowMigration."+name,new(name,name,name,[],[new("FullRows","","FullRows",columns)]){IsCollectible=true},root);
        }

        static int[] Amounts(SqlExecutionEngine engine,SessionContext session)=>
            engine.Execute("SELECT Amount FROM FullRows ORDER BY Amount;",session).Rows.Select(static row=>(int)row[0]!).ToArray();
        static (int,int?)[] ReadVersioned(LoadedDatabaseGeneration generation)=>generation.Database.InImplicitTransaction(()=>{
            var table=(global::System.Collections.IEnumerable)CompiledFixtureCall.GetValue(generation.Database.GetType().GetProperty("FullRows")!,generation.Database)!;
            return table.Cast<object>().Select(row=>((int)row.GetType().GetProperty("Amount")!.GetValue(row)!,
                (int?)row.GetType().GetProperty("Memo")!.GetValue(row))).Order().ToArray();
        });
    }

    private sealed class FullRowSeed:IDatabaseImportSource{
        public IEnumerable<TRow> ReadTable<TRow>(global::Seamless.Database.System.Keys.DatabaseObject key){
            Assert.Equal("FullRows",key.Name);
            yield return (TRow)Activator.CreateInstance(typeof(TRow),1,10)!;
            yield return (TRow)Activator.CreateInstance(typeof(TRow),1,20)!;
        }
    }

    [Fact]
    public void AuthoredTriggersObserveWholeSqlStatementsAndRollbackWithThem(){
        const string definition="""
            using Seamless.Database;
            namespace SqlTriggerFixture {
                internal static partial class DatabaseGenerator;
                public readonly record struct FullRow(int Id,int Amount);
                public static class Writes{
                    public static int Update(ISqlProcedureWriteControl output,bool fail){
                        var evaluated=0;
                        return output.UpdateWhere("",nameof(Db.FullRows),nameof(FullRow.Amount),(FullRow row)=>row.Id==1,row=>{
                            if(fail&&++evaluated==2){throw new global::Seamless.Database.Query.SqlQueryException("test statement failure",220);}
                            return row.Amount+100;
                        });
                    }
                    public static int Delete(ISqlProcedureWriteControl output)=>output.DeleteWhere("",nameof(Db.FullRows),(FullRow row)=>row.Id==1);
                }
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<Keys.Items,Tables.Items> Items=>this.Table<Keys.Items,Tables.Items>(static row=>row.Key)
                        .After(TriggerEvent.Insert|TriggerEvent.Update|TriggerEvent.Delete,Audit);
                    public Table<Keys.AuditRows,Tables.AuditRows> AuditRows=>this.Table<Keys.AuditRows,Tables.AuditRows>(static row=>row.Key);
                    public Relation<Keys.Items,Tables.Items> RelationItems{
                        get=>this.Relation<Keys.Items,Tables.Items>(static row=>row.Key);
                        set=>AssignRelation(this.RelationItems,value);
                    }
                    public Table<FullRow> FullRows=>this.Table<FullRow>();
                    private void Audit(RowChanges<Tables.Items> changes){
                        var number=checked((int)this.AuditRows.LongCount+1);
                        var inserted=changes.Inserted.Count;
                        var deleted=changes.Deleted.Count;
                        var observed=0;
                        var reject=false;
                        foreach(var row in changes.Inserted){observed++;reject|=row.Amount<0;}
                        foreach(var row in changes.Deleted){observed++;}
                        if(observed!=inserted+deleted){throw new global::System.InvalidOperationException("transition counts differ");}
                        this.AuditRows.Insert(new(new(number),inserted,deleted));
                        if(reject){throw new global::System.InvalidOperationException("authored trigger rejected the statement");}
                    }
                }
            }
            namespace SqlTriggerFixture.Tables {
                public partial struct Items{
                    [Key] public partial int Id{get;}
                    public partial int Amount{get;}
                }
                public partial struct AuditRows{
                    [Key] public partial int Id{get;}
                    public partial int NewCount{get;}
                    public partial int OldCount{get;}
                }
            }
            """;
        var source=new global::Seamless.Management.SourceSnapshot("1",[new("Db.cs",definition)],[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(static issue=>issue.Message)));
        var context=new global::Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType("SqlTriggerFixture.Db",true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{
                RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
            }])!;
            var registry=new DatabaseRegistry();
            registry.Register("fixture",new InProcessDatabaseAdapter(database));
            var engine=new SqlExecutionEngine(registry);
            using var session=new SessionContext(124,"fixture");
            VerifyAuthoredTriggers(engine,session,"");
            Execute(engine,session,"INSERT RelationItems(Id,Amount) SELECT Id,Amount FROM Items WHERE Id<10;");
            Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM RelationItems;"));
            Execute(engine,session,"INSERT Items(Id,Amount) SELECT Id+20,Amount FROM RelationItems;");
            Assert.Equal(6,Scalar(engine,session,"SELECT COUNT(*) FROM Items;"));
            Assert.Equal(2,Scalar(engine,session,"SELECT NewCount FROM AuditRows WHERE Id=9;"));
            Execute(engine,session,"INSERT FullRows(Id,Amount) VALUES(1,10),(1,20);");
            Execute(engine,session,"UPDATE FullRows SET Amount=30 WHERE Amount=10;");
            var fullRowCollision=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,
                "UPDATE FullRows SET Amount=20 WHERE Amount=30;"));
            Assert.Equal(2627,fullRowCollision.Number);
            Assert.Equal(new[]{20,30},engine.Execute("SELECT Amount FROM FullRows ORDER BY Amount;",session).Rows
                .Select(static row=>(int)row[0]!).ToArray());

            var target=registry.Resolve("fixture");
            var writes=type.Assembly.GetType("SqlTriggerFixture.Writes",throwOnError:true)!;
            using var storage=new global::Seamless.Execution.ExecutionScope();
            using var output=new AuthorProcedureOutput(storage,default,session,"fixture",false,null,null,null,
                mutation=>engine.ExecuteProcedureMutation(target,session,mutation));
            Execute(engine,session,"BEGIN TRANSACTION;");
            Assert.Equal(2,RunMutation("Update",[output,false]));
            Assert.Equal(new[]{120,130},ReadAmounts());

            Assert.Equal(220,Assert.Throws<SqlQueryException>(()=>RunMutation("Update",[output,true])).Number);
            Assert.Equal(new[]{120,130},ReadAmounts());
            Assert.Equal(2,RunMutation("Delete",[output]));
            Assert.Empty(ReadAmounts());
            Execute(engine,session,"ROLLBACK TRANSACTION;");
            Assert.Equal(new[]{20,30},ReadAmounts());

            int[] ReadAmounts()=>engine.Execute("SELECT Amount FROM FullRows ORDER BY Amount;",session).Rows
                .Select(static row=>(int)row[0]!).ToArray();
            int RunMutation(string method,object?[] arguments)=>session.Run(()=>{
                using var context=DatabaseRegistry.EnterSqlSession(session);
                return (int)CompiledFixtureCall.Bind(writes.GetMethod(method)!,wrapTargetExceptions:false).Invoke(null,arguments)!;
            });
        }finally{context.Unload();}
    }

    internal static void VerifyAuthoredTriggers(SqlExecutionEngine engine,SessionContext session,string prefix){
        var items=prefix+"Items";
        Execute(engine,session,$"INSERT {items}(Id,Amount) VALUES(1,10),(2,20);");
        Execute(engine,session,$"UPDATE {items} SET Amount=Amount+1;");
        Assert.Equal(0,engine.Execute($"INSERT {items}(Id,Amount) SELECT Id,Amount FROM {items} WHERE Id=99;",session).RowsAffected);
        Execute(engine,session,$"UPDATE {items} SET Amount=0 WHERE Id=99;");
        Execute(engine,session,$"DELETE FROM {items} WHERE Id=99;");
        Execute(engine,session,$"DELETE FROM {items} WHERE Id=2;");
        Assert.Equal(new[]{(2,0),(2,2),(0,0),(0,0),(0,0),(0,1)},ReadAudit());
        Execute(engine,session,"BEGIN TRANSACTION;");
        var failure=Record.Exception(()=>Execute(engine,session,$"INSERT {items}(Id,Amount) VALUES(3,30),(4,-1);"));
        Assert.NotNull(failure);
        Assert.Contains("authored trigger rejected the statement",failure.ToString(),StringComparison.Ordinal);
        Assert.True(session.IsInTransaction);
        Assert.Equal(6,ReadAudit().Length);
        Assert.Equal(1,Scalar(engine,session,$"SELECT COUNT(*) FROM {items}"));
        Execute(engine,session,$"INSERT {items}(Id,Amount) VALUES(5,50); COMMIT TRANSACTION;");
        Assert.Equal((1,0),ReadAudit()[^1]);
        Assert.Equal(2,Scalar(engine,session,$"SELECT COUNT(*) FROM {items}"));

        Execute(engine,session,$"INSERT {items}(Amount,Id) SELECT Amount,Id+10 FROM {items};");
        Assert.Equal((2,0),ReadAudit()[^1]);
        Assert.Equal(11,Scalar(engine,session,$"SELECT Amount FROM {items} WHERE Id=11;"));
        Assert.Equal(4,Scalar(engine,session,$"SELECT COUNT(*) FROM {items}"));
        var wrongShape=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,
            $"INSERT {items}(Id,Amount) SELECT Id FROM {items} WHERE Id=99;"));
        Assert.Equal(213,wrongShape.Number);
        var collision=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,
            $"INSERT {items}(Id,Amount) SELECT Id+100,Amount FROM {items} WHERE Id=1 UNION ALL SELECT Id,Amount FROM {items} WHERE Id=5;"));
        Assert.Equal(2627,collision.Number);
        Assert.Equal(4,Scalar(engine,session,$"SELECT COUNT(*) FROM {items}"));
        Assert.Equal(8,ReadAudit().Length);

        var protectedSql=$"INSERT {items}(Id,Amount) SELECT Id+100,Amount FROM {items} WHERE Id=1;";
        using var input=new StringReader(protectedSql);
        var script=Assert.IsType<TSqlScript>(new TSql160Parser(true).Parse(input,out var errors));
        Assert.Empty(errors);
        var statement=Assert.Single(Assert.Single(script.Batches).Statements);
        var denied=Assert.Throws<SqlQueryException>(()=>engine.ExecuteAuthorizedStatement(protectedSql,statement,session,
            new DeniedSourceCatalog(),static (_,_,table,kind)=>{
                Assert.Equal("Items",table.TableName);
                Assert.Equal(SqlCommandKind.Insert,kind);
            }));
        Assert.Equal(229,denied.Number);
        Assert.Equal(4,Scalar(engine,session,$"SELECT COUNT(*) FROM {items}"));
        Assert.Equal(8,ReadAudit().Length);

        (int,int)[] ReadAudit()=>engine.Execute($"SELECT NewCount,OldCount FROM {prefix}AuditRows ORDER BY Id",session).Rows
            .Select(static row=>((int)row[0]!, (int)row[1]!)).ToArray();
    }

    private sealed class DeniedSourceCatalog:ISqlCatalog{
        public long Generation=>0;
        public SqlTable? FindTable(SqlObjectName name)=>throw new SqlQueryException($"SELECT denied for {name.Name}.",229);
    }

    [Fact]
    public void NestedCommitDoesNotPublishDmlOrDdl(){
        using var database=Database();var registry=new DatabaseRegistry();registry.Register("fixture",new InProcessDatabaseAdapter(database));var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(1,"fixture");
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY,n int NULL)");
        Execute(engine,session,"BEGIN TRANSACTION; INSERT dbo.t(id,n) VALUES(1,10); BEGIN TRANSACTION; ALTER TABLE dbo.t ADD note nvarchar(20) NULL; COMMIT TRANSACTION;");
        Assert.True(session.IsInTransaction);Assert.Equal(1,Scalar(engine,session,"SELECT @@TRANCOUNT"));Assert.Equal(1,Scalar(engine,session,"SELECT XACT_STATE()"));
        Execute(engine,session,"ROLLBACK TRANSACTION");
        Assert.False(session.IsInTransaction);Assert.Equal(0,Scalar(engine,session,"SELECT @@TRANCOUNT"));Assert.Equal(0,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.t"));Assert.Equal(2,database.RuntimeSql.FindTable("dbo","t")!.Columns.Count);
    }

    [Fact]
    public void SavepointRestoresDmlAndSchemaWithoutEndingTransaction(){
        using var database=Database();var registry=new DatabaseRegistry();registry.Register("fixture",new InProcessDatabaseAdapter(database));var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(2,"fixture");
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY,n int NULL)");
        Execute(engine,session,"BEGIN TRANSACTION; INSERT dbo.t(id,n) VALUES(1,10); SAVE TRANSACTION before_ddl; ALTER TABLE dbo.t ADD extra int NULL; UPDATE dbo.t SET n=20,extra=7 WHERE id=1;");
        Assert.Equal(3,engine.Execute("SELECT * FROM dbo.t",session).Columns.Count);
        Execute(engine,session,"ROLLBACK TRANSACTION before_ddl");
        Assert.True(session.IsInTransaction);Assert.Equal(1,Scalar(engine,session,"SELECT @@TRANCOUNT"));Assert.Equal(2,engine.Execute("SELECT * FROM dbo.t",session).Columns.Count);Assert.Equal(10,Scalar(engine,session,"SELECT n FROM dbo.t WHERE id=1"));
        Execute(engine,session,"UPDATE dbo.t SET n=30 WHERE id=1; COMMIT TRANSACTION;");
        Assert.Equal(30,Scalar(engine,session,"SELECT n FROM dbo.t WHERE id=1"));Assert.Equal(0,Scalar(engine,session,"SELECT XACT_STATE()"));
    }

    [Fact]
    public void SavepointNamesUseMostRecentCaseSensitiveMatch(){
        using var database=Database();var registry=new DatabaseRegistry();registry.Register("fixture",new InProcessDatabaseAdapter(database));var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(3,"fixture");
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY,n int NULL)");
        Execute(engine,session,"BEGIN TRANSACTION; INSERT dbo.t(id,n) VALUES(1,1); SAVE TRANSACTION point; UPDATE dbo.t SET n=2; SAVE TRANSACTION point; UPDATE dbo.t SET n=3;");
        Execute(engine,session,"ROLLBACK TRANSACTION point");Assert.Equal(2,Scalar(engine,session,"SELECT n FROM dbo.t"));
        var error=Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>Execute(engine,session,"ROLLBACK TRANSACTION Point"));Assert.Equal(6401,error.Number);Assert.True(session.IsInTransaction);
        Execute(engine,session,"ROLLBACK TRANSACTION point; UPDATE dbo.t SET n=4; COMMIT TRANSACTION;");Assert.Equal(4,Scalar(engine,session,"SELECT n FROM dbo.t"));
    }

    [Fact]
    public void FailedStatementRestoresItsRowsWithoutPoisoningOuterTransaction(){
        using var database=Database();var registry=new DatabaseRegistry();registry.Register("fixture",new InProcessDatabaseAdapter(database));var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(4,"fixture");
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY,n int NULL); BEGIN TRANSACTION; INSERT dbo.t(id,n) VALUES(1,10);");
        Assert.ThrowsAny<Exception>(()=>Execute(engine,session,"INSERT dbo.t(id,n) VALUES(2,20),(1,30)"));
        Assert.Equal(1,Scalar(engine,session,"SELECT XACT_STATE()"));Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.t"));
        Execute(engine,session,"INSERT dbo.t(id,n) VALUES(3,30); COMMIT TRANSACTION;");Assert.Equal(2,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.t"));
    }

    [Fact]
    public void XactAbortMakesCaughtTransactionUncommittableAndAbortsUncaughtOne(){
        using var database=Database();var registry=new DatabaseRegistry();registry.Register("fixture",new InProcessDatabaseAdapter(database));var engine=new SqlExecutionEngine(registry);using var session=new SessionContext(5,"fixture");
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY,n int NULL); INSERT dbo.t(id,n) VALUES(1,1); SET XACT_ABORT ON; BEGIN TRANSACTION;");
        var results=engine.ExecuteBatch("BEGIN TRY INSERT dbo.t(id,n) VALUES(2,2),(1,3); END TRY BEGIN CATCH SELECT XACT_STATE() AS state; BEGIN TRY COMMIT TRANSACTION; END TRY BEGIN CATCH SELECT ERROR_NUMBER() AS error; END CATCH; ROLLBACK TRANSACTION; END CATCH",session);
        Assert.Equal(2,results.Count(static result=>result.Columns.Count>0));Assert.Equal((short)-1,Assert.Single(results[0].Rows)[0]);Assert.Equal(3930,Assert.Single(results[1].Rows)[0]);Assert.False(session.IsInTransaction);
        Execute(engine,session,"BEGIN TRANSACTION");Assert.ThrowsAny<Exception>(()=>Execute(engine,session,"INSERT dbo.t(id,n) VALUES(2,2),(1,3)"));Assert.False(session.IsInTransaction);Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.t"));
    }

    [Fact]
    public void ArithmeticAbortIsRetainedByTheSqlSessionAndClearedOnReset(){
        using var database=Database();
        var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));
        using var session=new SessionContext(8,database.DatabaseName);
        using var other=new SessionContext(9,database.DatabaseName);

        Execute(engine,session,"SET ARITHABORT ON");
        Assert.True(session.ArithAbort);
        Assert.False(other.ArithAbort);
        Assert.False(session.XactAbort);
        Execute(engine,session,"SET ARITHABORT OFF");
        Assert.False(session.ArithAbort);
        Execute(engine,session,"SET XACT_ABORT, ARITHABORT ON");
        Assert.True(session.ArithAbort);
        Assert.True(session.XactAbort);
        session.Reset();
        Assert.False(session.ArithAbort);
        Assert.False(session.XactAbort);
    }

    [Fact]
    public void UncommittableTransactionRollsBackAtEndOfBatch(){
        using var database=Database();var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));using var session=new SessionContext(7,database.DatabaseName);
        Execute(engine,session,"CREATE TABLE dbo.t(id int NOT NULL PRIMARY KEY); INSERT dbo.t(id) VALUES(1); BEGIN TRANSACTION; INSERT dbo.t(id) VALUES(2); SET XACT_ABORT ON");
        var results=engine.ExecuteBatch("BEGIN TRY INSERT dbo.t(id) VALUES(3),(1); END TRY BEGIN CATCH SELECT XACT_STATE() AS state; END CATCH",session);
        Assert.Equal(2,results.Count);Assert.Equal((short)-1,Assert.Single(results[0].Rows)[0]);Assert.Equal(3998,Assert.Throws<Seamless.Database.Query.SqlQueryException>(()=>results[1].Rows.ToArray()).Number);Assert.False(session.IsInTransaction);Assert.Equal(1,Scalar(engine,session,"SELECT COUNT(*) FROM dbo.t"));
    }

    [Fact]
    public void TransactionFunctionsReturnSqlServerMetadataTypes(){
        using var database=Database();var engine=new SqlExecutionEngine(new InProcessDatabaseAdapter(database));using var session=new SessionContext(6,database.DatabaseName);
        var state=engine.Execute("SELECT XACT_STATE() AS state",session);Assert.Equal(typeof(short),Assert.Single(state.Columns).ClrType);Assert.Equal((short)0,Assert.Single(state.Rows)[0]);
        var count=engine.Execute("SELECT @@TRANCOUNT AS depth",session);Assert.Equal(typeof(int),Assert.Single(count.Columns).ClrType);Assert.Equal(0,Assert.Single(count.Rows)[0]);
    }
}

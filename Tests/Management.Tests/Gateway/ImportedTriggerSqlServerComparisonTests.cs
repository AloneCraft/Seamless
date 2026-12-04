using System.Globalization;
using System.Diagnostics.Tracing;
using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Tests;
using Xunit.Abstractions;

namespace Seamless.Database.Gateway.Tests;

public sealed class ImportedTriggerSqlServerComparisonTests(ITestOutputHelper output){
    private static readonly string[] sources=["AdventureWorks2016","AdventureWorks2016_EXT","AdventureWorks2017",
        "AdventureWorks2019","AdventureWorks2022","AdventureWorks2025","pubs"];

    private sealed class TriggerCalls:EventListener{
        internal ConcurrentDictionary<string,byte> Executed{get;}=new(StringComparer.Ordinal);
        protected override void OnEventSourceCreated(EventSource source){
            if(source.Name=="Seamless-Database-SqlServer-Triggers"){this.EnableEvents(source,EventLevel.Verbose);}
        }
        protected override void OnEventWritten(EventWrittenEventArgs entry){
            if(entry.EventId==1&&entry.Payload is [string method]){this.Executed.TryAdd(method,0);}
        }
    }

    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task CompareImportedTriggersWithOriginalSqlServerDefinitions(){
        var selection=Environment.GetEnvironmentVariable("SEAMLESS_TRIGGER_COMPARISON_SOURCE");
        Assert.True(selection is null||sources.Contains(selection,StringComparer.Ordinal));
        foreach(var name in sources.Where(name=>selection is null||name==selection)){
            var settings=SqlServerPrintFactAttribute.SourceConnection();
            settings.InitialCatalog=name;
            settings.ApplicationIntent=ApplicationIntent.ReadOnly;
            var source=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
            var supported=new HashSet<(string Schema,string Name)>();
            var count=0;
            foreach(var schema in source.Schemas){
                foreach(var table in schema.Tables){
                    foreach(var trigger in table.Triggers){
                        count++;
                        var reason=Rejection(source,schema.Name,table,trigger);
                        if(reason is null){supported.Add((schema.Name,trigger.Name));}
                        else{output.WriteLine($"UNSUPPORTED|{name}|{schema.Name}.{trigger.Name}|{reason}");}
                    }
                }
            }
            Assert.Equal(name=="pubs"?1:10,count);
            Assert.Equal(count,supported.Count);
            var observed=await Compare(name,source,supported);
            Assert.Equal(supported.Order(),observed.Order());
        }
    }

    private static string? Rejection(DatabaseCatalog catalog,string schema,TableCatalog table,TriggerCatalog trigger){
        if(trigger.IsDisabled){return "原本で無効です。";}
        if(trigger.Program is not{} program){return "型付き定義に変換できません。";}
        if(trigger.IsInsteadOf){
            return SqlServerImportedDeleteTriggers.Bind(trigger) is not null?null:
                "INSTEAD OF DELETE の直接の通知と取引取消を、現在の削除経路に結び付けられません。";
        }
        if(SqlServerImportedInsertTriggers.CanApply(catalog,schema,table,trigger)
            ||SqlServerImportedAfterTriggers.CanBind(catalog,trigger)){return null;}
        try{
            _=program.BindAfter(relation=>catalog.Schemas.FirstOrDefault(s=>s.Name==relation.Schema)
                ?.Tables.FirstOrDefault(t=>t.Name==relation.Name)?.PrimaryKey?.Columns.Select(c=>c.Name).ToArray()??[]);
            throw new InvalidOperationException("The support probe disagreed with the execution binder.");
        }catch(NotSupportedException error){
            if(program.Body.Any(statement=>statement.Kind==SqlServerTriggerProgram.StatementKind.SelectIntoVariables)){
                return "SELECT で遷移行から変数に代入し、その値で重大度16のエラーを送る実行形に対応していません。";
            }
            if(!program.Body.Any(statement=>statement.Kind==SqlServerTriggerProgram.StatementKind.TryCatch)){
                return "TRY/CATCH を持たない AFTER 本体を現在の実行計画に接続できません。"+error.Message;
            }
            return error.Message;
        }
    }

    private async Task<HashSet<(string Schema,string Name)>> Compare(string name,DatabaseCatalog source,HashSet<(string Schema,string Name)> supported){
        const string survey="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey";
        var checkedTriggers=new HashSet<(string Schema,string Name)>();
        using var calls=new TriggerCalls();
        var fixture=Fixture(source,supported,name=="pubs");
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var work=Path.Combine(data,"trigger-compare-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(work,"gateway"),GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[fixture]);
        var published=((InProcessDatabaseAdapter)host.Databases.Resolve("a").Adapter).Database;
        var restoredFile=Path.Combine(work,"published.sql");
        var publishedType=published.GetType();
        var publishedCatalog=SeamlessCatalogReader.Read(publishedType);
        var methods=new Dictionary<(string Schema,string Name),string>();
        foreach(var schema in publishedCatalog.Catalog.Schemas){
          foreach(var trigger in schema.Tables.SelectMany(table=>table.Triggers)){
            Assert.True(string.IsNullOrEmpty(trigger.Definition));
            Assert.NotNull(trigger.Program);
            Assert.True(trigger.CompiledBody is not null,$"{name}: {schema.Name}.{trigger.Name} has no published C# body.");
            methods.Add((schema.Name,trigger.Name),trigger.CompiledBody.Method.Name);
          }
        }
        Assert.Equal(supported.Order(),methods.Keys.Order());
        using(var empty=(DatabaseContainer)Activator.CreateInstance(publishedType,[DatabaseContainerOptions.InMemory])!){
            await SqlServerDatabaseExporter.WriteRestoreScriptAsync(empty,publishedCatalog,restoredFile);
        }
        using var tds=new TdsServer(0,host.Databases.Resolve("a").Adapter,new SqlExecutionEngine(host.Databases));
        tds.Start();
        var gateway=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="a",UserID="sa",Password="local-test",
            Encrypt=false,TrustServerCertificate=true,Pooling=false,ConnectTimeout=10};
        await using var seamless=new SqlConnection(gateway.ConnectionString);
        await seamless.OpenAsync();
        var settings=SqlServerPrintFactAttribute.SourceConnection();
        settings.InitialCatalog="master";
        settings.ApplicationIntent=ApplicationIntent.ReadWrite;
        var masterConnection=settings.ConnectionString;
        await using var master=new SqlConnection(masterConnection);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var oracleName="Seamless_TriggerCompare_"+Guid.NewGuid().ToString("N");
        var restoredName=oracleName+"_restored";
        var ddl=SqlServerSchemaScript.Create(fixture);
        var sqlFile=Path.Combine(work,oracleName+".sql");
        var oracleBatches=ddl.Schemas.Concat(ddl.XmlSchemaCollections).Concat(ddl.Tables)
            .Concat(fixture.Schemas.SelectMany(schema=>schema.Routines).Select(routine=>routine.Definition??throw new InvalidDataException(routine.Name)))
            .Concat(fixture.Schemas.SelectMany(schema=>schema.Tables).SelectMany(table=>table.Triggers)
                .Select(trigger=>trigger.Definition??throw new InvalidDataException(trigger.Name)));
        await File.WriteAllTextAsync(sqlFile,string.Concat(oracleBatches.Select(sql=>sql+"\nGO\n")));
        Exception? comparisonFailure=null;
        try{
            await SqlServerTestStorage.RestoreFileAsync(master,masterConnection,oracleName,directory,sqlFile,source.DefaultCollation);
            await SqlServerTestStorage.RestoreFileAsync(master,masterConnection,restoredName,directory,restoredFile,source.DefaultCollation);
            settings.InitialCatalog=oracleName;
            await using var oracle=new SqlConnection(settings.ConnectionString);
            await oracle.OpenAsync();
            settings.InitialCatalog=restoredName;
            await using var restored=new SqlConnection(settings.ConnectionString);
            await restored.OpenAsync();
            SqlConnection[] comparisons=[oracle,seamless,restored];

            async Task Both(string sql){
                foreach(var connection in comparisons){await Run(connection,sql);}
            }
            async Task Expect(string sql,params string[] rows){
                var expected=await Rows(oracle,sql);
                Assert.Equal(rows,expected);
                Assert.Equal(expected,await Rows(seamless,sql));
                Assert.Equal(expected,await Rows(restored,sql));
            }
            void Passed(string schema,string trigger){
                Assert.Contains(methods[(schema,trigger)],calls.Executed.Keys);
                output.WriteLine($"CLR_BODY|{name}|{schema}.{trigger}");
                Assert.Contains((schema,trigger),supported);
                Assert.True(checkedTriggers.Add((schema,trigger)));
                output.WriteLine($"PASSED|{name}|{schema}.{trigger}");
            }

            if(name=="pubs"){
                await Both("SET IDENTITY_INSERT dbo.jobs ON; INSERT dbo.jobs(job_id,min_lvl,max_lvl) VALUES(1,10,10),(2,20,30); SET IDENTITY_INSERT dbo.jobs OFF;");
                await Both("INSERT dbo.employee(emp_id,job_id,job_lvl) VALUES('EMP000001',1,10),('EMP000002',2,25);");
                await Both("UPDATE dbo.employee SET job_lvl=26 WHERE emp_id='EMP000002';");
                await Both("UPDATE dbo.employee SET job_lvl=1 WHERE emp_id='EMP000000';");
                foreach(var connection in comparisons){
                    await Run(connection,"BEGIN TRANSACTION; UPDATE dbo.employee SET job_lvl=27 WHERE emp_id='EMP000002';");
                    await ExpectRejection(connection,"UPDATE dbo.employee SET job_lvl=11 WHERE emp_id='EMP000001';",
                        "Job id 1 expects the default level of 10.",16);
                    await ExpectRejection(connection,"INSERT dbo.employee(emp_id,job_id,job_lvl) VALUES('EMP000003',2,31);",
                        "The level for job_id:2 should be between 20 and 30.",16);
                }
                await Expect("SELECT emp_id,job_lvl FROM dbo.employee ORDER BY emp_id;","EMP000001|10","EMP000002|26");
                await Expect("SELECT @@TRANCOUNT;","0");
                Passed("dbo","employee_insupd");
                return checkedTriggers;
            }

            foreach(var (schema,table,trigger,notice) in new[]{
                ("HumanResources","Employee","dEmployee","Employees cannot be deleted."),
                ("Purchasing","Vendor","dVendor","Vendors cannot be deleted.")
            }){
                if(!supported.Contains((schema,trigger))){continue;}
                var relation=$"{schema}.{table}";
                var flag=table=="Vendor"?"ActiveFlag":"CurrentFlag";
                await Both($"INSERT {relation}(BusinessEntityID,{flag}) VALUES(1,1),(2,1);");
                await Both($"BEGIN TRANSACTION; DELETE {relation} WHERE BusinessEntityID=0; COMMIT TRANSACTION;");
                foreach(var connection in comparisons){
                    await Run(connection,$"BEGIN TRANSACTION; INSERT {relation}(BusinessEntityID,{flag}) VALUES(3,1);");
                    await ExpectRejection(connection,$"DELETE {relation} WHERE BusinessEntityID IN(1,2);",notice);
                }
                await Expect($"SELECT BusinessEntityID FROM {relation} ORDER BY BusinessEntityID;", "1","2");
                await Expect("SELECT @@TRANCOUNT;","0");
                Passed(schema,trigger);
            }

            await Both("INSERT Person.Person(BusinessEntityID,Demographics,EmailPromotion) VALUES(1,NULL,0),(2,NULL,0);");
            if(supported.Contains(("Person","iuPerson"))){
                await VerifySurvey(1,0);
                await Both("UPDATE Person.Person SET Demographics=NULL WHERE BusinessEntityID=1;");
                await VerifySurvey(1,0);
                await Both($"UPDATE Person.Person SET Demographics=N'<IndividualSurvey xmlns=\"{survey}\"><BirthDate>1980-05-04</BirthDate></IndividualSurvey>' WHERE BusinessEntityID=2;");
                await VerifySurvey(2,0,"1980-05-04");
                await Both("UPDATE Person.Person SET EmailPromotion=1 WHERE BusinessEntityID=2;");
                await VerifySurvey(2,0,"1980-05-04");
                var fragment=$"<IndividualSurvey xmlns=\"{survey}\"><BirthDate>1980-05-04</BirthDate></IndividualSurvey>"+
                    $"<IndividualSurvey xmlns=\"{survey}\"><BirthDate>1981-06-05</BirthDate></IndividualSurvey>";
                await Both($"UPDATE Person.Person SET Demographics=N'{fragment}' WHERE BusinessEntityID=2;");
                foreach(var connection in comparisons){
                    var xml=Assert.Single(await Rows(connection,"SELECT Demographics FROM Person.Person WHERE BusinessEntityID=2;"));
                    var surveys=XElement.Parse("<rows>"+xml+"</rows>").Elements(XName.Get("IndividualSurvey",survey)).ToArray();
                    Assert.Equal(2,surveys.Length);
                    Assert.Equal(0m,decimal.Parse(surveys[0].Elements().First().Value,CultureInfo.InvariantCulture));
                    Assert.Null(surveys[1].Element(XName.Get("TotalPurchaseYTD",survey)));
                }
                Passed("Person","iuPerson");
            }
            await Both($"UPDATE Person.Person SET Demographics=N'<IndividualSurvey xmlns=\"{survey}\"><TotalPurchaseYTD>12.34</TotalPurchaseYTD></IndividualSurvey>' WHERE BusinessEntityID=1;");
            var date=(await AccountingStart(oracle)).ToString("yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture);
            await Both("SET IDENTITY_INSERT Sales.Customer ON; INSERT Sales.Customer(CustomerID,PersonID) VALUES(1,1); SET IDENTITY_INSERT Sales.Customer OFF;");
            await Both("INSERT Sales.SalesPerson(BusinessEntityID,SalesYTD) VALUES(1,0);");
            await Both("SET IDENTITY_INSERT Sales.SalesTerritory ON; INSERT Sales.SalesTerritory(TerritoryID,SalesYTD) VALUES(1,0); SET IDENTITY_INSERT Sales.SalesTerritory OFF;");
            await Both($"SET IDENTITY_INSERT Sales.SalesOrderHeader ON; INSERT Sales.SalesOrderHeader(SalesOrderID,CustomerID,RevisionNumber,OrderDate,Status,SubTotal,SalesPersonID,TerritoryID) VALUES(1,1,0,'{date}',5,0,1,1); SET IDENTITY_INSERT Sales.SalesOrderHeader OFF;");
            await Both("INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount) VALUES(1,101,2,10,0);");
            await VerifySales(32.34m,20,1);
            await Both("UPDATE Sales.SalesOrderDetail SET UnitPrice=15 WHERE SalesOrderID=1;");
            await VerifySales(42.34m,30,2);
            await Both("DELETE Sales.SalesOrderDetail WHERE SalesOrderID=1;");
            await VerifySales(12.34m,30,2);
            await Expect("SELECT ProductID,Quantity,CAST(ActualCost AS int) FROM Production.TransactionHistory WHERE TransactionType='S' ORDER BY ProductID,ActualCost;","101|2|10","101|2|15");
            await Both("UPDATE Sales.SalesOrderHeader SET SubTotal=SubTotal WHERE SalesOrderID=1;");
            await VerifySales(12.34m,30,3);
            Passed("Sales","iduSalesOrderDetail");
            Passed("Sales","uSalesOrderHeader");

            await Both("SET IDENTITY_INSERT Production.WorkOrder ON; INSERT Production.WorkOrder(WorkOrderID,ProductID,OrderQty,ScrappedQty) VALUES(1,101,5,0),(2,102,6,0); SET IDENTITY_INSERT Production.WorkOrder OFF;");
            const string workHistory="SELECT ReferenceOrderID,ProductID,Quantity,CAST(ActualCost AS int) FROM Production.TransactionHistory WHERE TransactionType='W' ORDER BY ReferenceOrderID,Quantity;";
            await Expect(workHistory,"1|101|5|0","2|102|6|0");
            Passed("Production","iWorkOrder");
            await Both("UPDATE Production.WorkOrder SET ScrappedQty=1 WHERE WorkOrderID=1;");
            await Expect(workHistory,"1|101|5|0","2|102|6|0");
            await Both("UPDATE Production.WorkOrder SET OrderQty=0 WHERE WorkOrderID=0;");
            // The original trigger omits ActualCost, a required column without a default.
            foreach(var update in new[]{"OrderQty=OrderQty","ProductID=ProductID+1"}){
                foreach(var connection in comparisons){
                    var error=await Assert.ThrowsAsync<SqlException>(()=>Run(connection,"UPDATE Production.WorkOrder SET "+update+";"));
                    Assert.Contains(error.Errors.Cast<SqlError>(),item=>item.Number==3609);
                }
            }
            await Expect(workHistory,"1|101|5|0","2|102|6|0");
            await Expect("SELECT WorkOrderID,ProductID,OrderQty FROM Production.WorkOrder ORDER BY WorkOrderID;","1|101|5","2|102|6");
            await Expect("SELECT ErrorNumber,COUNT(*) FROM dbo.ErrorLog WHERE ErrorProcedure LIKE '%uWorkOrder' GROUP BY ErrorNumber;","515|2");
            Passed("Production","uWorkOrder");

            await Both("SET IDENTITY_INSERT Purchasing.PurchaseOrderHeader ON; INSERT Purchasing.PurchaseOrderHeader(PurchaseOrderID,RevisionNumber,Status,SubTotal) VALUES(1,0,1,0); SET IDENTITY_INSERT Purchasing.PurchaseOrderHeader OFF;");
            await Both("INSERT Purchasing.PurchaseOrderDetail(PurchaseOrderID,OrderQty,ProductID,UnitPrice,ModifiedDate) VALUES(1,2,101,10,'20000101'),(1,3,102,5,'20000101');");
            const string purchaseHeader="SELECT CAST(SubTotal AS int),RevisionNumber FROM Purchasing.PurchaseOrderHeader;";
            const string purchaseHistory="SELECT ProductID,Quantity,CAST(ActualCost AS int),COUNT(*) FROM Production.TransactionHistory WHERE TransactionType='P' GROUP BY ProductID,Quantity,ActualCost ORDER BY ProductID,ActualCost;";
            await Expect(purchaseHeader,"35|1");
            await Expect(purchaseHistory,"101|2|10|1","102|3|5|1");
            Passed("Purchasing","iPurchaseOrderDetail");
            await Both("UPDATE Purchasing.PurchaseOrderDetail SET UnitPrice=15 WHERE ProductID=101;");
            await Expect(purchaseHeader,"45|2");
            await Expect(purchaseHistory,"101|2|10|1","101|2|15|2","102|3|5|1");
            await Expect("SELECT COUNT(*) FROM Purchasing.PurchaseOrderDetail WHERE ModifiedDate>'20000101';","1");
            Passed("Purchasing","uPurchaseOrderDetail");
            await Both("UPDATE Purchasing.PurchaseOrderHeader SET Status=Status;");
            await Expect(purchaseHeader,"45|2");
            await Both("UPDATE Purchasing.PurchaseOrderHeader SET SubTotal=SubTotal;");
            await Expect(purchaseHeader,"45|3");
            Passed("Purchasing","uPurchaseOrderHeader");
            await Expect("SELECT COUNT(*) FROM dbo.ErrorLog;","2");
            return checkedTriggers;

            async Task VerifySurvey(int id,decimal total,string? date=null){
                var query=$"SELECT Demographics FROM Person.Person WHERE BusinessEntityID={id};";
                foreach(var connection in comparisons){
                    XNamespace ns=survey;
                    var root=XDocument.Parse(Assert.Single(await Rows(connection,query))).Root!;
                    Assert.Equal(total,decimal.Parse(root.Element(ns+"TotalPurchaseYTD")!.Value,CultureInfo.InvariantCulture));
                    if(date is not null){Assert.Equal(date,root.Element(ns+"BirthDate")!.Value[..10]);}
                }
            }
            async Task VerifySales(decimal purchase,int subtotal,int revision){
                await VerifySurvey(1,purchase);
                await Expect("SELECT CAST(SubTotal AS int),RevisionNumber FROM Sales.SalesOrderHeader;",$"{subtotal}|{revision}");
                await Expect("SELECT CAST(SalesYTD AS int) FROM Sales.SalesPerson;",subtotal.ToString(CultureInfo.InvariantCulture));
                await Expect("SELECT CAST(SalesYTD AS int) FROM Sales.SalesTerritory;",subtotal.ToString(CultureInfo.InvariantCulture));
            }
        }catch(Exception error){
            comparisonFailure=error;
            throw;
        }finally{
            var cleanupFailures=new List<Exception>();
            foreach(var database in new[]{restoredName,oracleName}){
                try{
                    await using var cleanup=new SqlConnection(masterConnection);
                    await cleanup.OpenAsync();
                    await SqlServerTestStorage.DropAsync(cleanup,database,directory);
                    output.WriteLine($"CLEAN|{name}|{database}");
                }catch(Exception error){cleanupFailures.Add(error);}
            }
            if(cleanupFailures.Count>0){
                if(comparisonFailure is not null){cleanupFailures.Insert(0,comparisonFailure);}
                throw new AggregateException($"{name} の比較用 DB の後片付けに失敗しました。",cleanupFailures);
            }
        }
    }

    private static DatabaseCatalog Fixture(DatabaseCatalog source,HashSet<(string Schema,string Name)> supported,bool pubs){
        TableCatalog Table(string schema,string name,params string[] columns){
            var table=source.Schemas.Single(s=>s.Name==schema).Tables.Single(t=>t.Name==name);
            var selected=table.Columns.Where(c=>columns.Length==0||columns.Contains(c.Name,StringComparer.Ordinal))
                .Select(c=>c with{Type=c.Type with{RuntimeType=null}}).ToArray();
            return new(name,selected,
                table.PrimaryKey,triggers:table.Triggers.Where(t=>supported.Contains((schema,t.Name))).ToArray());
        }
        if(pubs){
            return new("a",[new("dbo",[Table("dbo","employee","emp_id","job_id","job_lvl"),Table("dbo","jobs","job_id","min_lvl","max_lvl")])],
                source.DefaultCollation);
        }
        var dbo=source.Schemas.Single(s=>s.Name=="dbo");
        return new DatabaseCatalog("a",[
            new("HumanResources",[Table("HumanResources","Employee","BusinessEntityID","CurrentFlag")]),
            new("Person",[Table("Person","Person","BusinessEntityID","Demographics","EmailPromotion")]),
            new("Production",[Table("Production","WorkOrder","WorkOrderID","ProductID","OrderQty","ScrappedQty"),Table("Production","TransactionHistory")]),
            new("Purchasing",[Table("Purchasing","Vendor","BusinessEntityID","ActiveFlag"),
                Table("Purchasing","PurchaseOrderHeader","PurchaseOrderID","RevisionNumber","Status","SubTotal"),
                Table("Purchasing","PurchaseOrderDetail","PurchaseOrderID","PurchaseOrderDetailID","OrderQty","ProductID","UnitPrice","LineTotal","ModifiedDate")]),
            new("Sales",[Table("Sales","SalesOrderHeader","SalesOrderID","CustomerID","RevisionNumber","OrderDate","Status","SubTotal","SalesPersonID","TerritoryID"),
                Table("Sales","SalesOrderDetail","SalesOrderID","SalesOrderDetailID","OrderQty","ProductID","UnitPrice","UnitPriceDiscount","LineTotal"),
                Table("Sales","Customer","CustomerID","PersonID"),Table("Sales","SalesPerson","BusinessEntityID","SalesYTD"),Table("Sales","SalesTerritory","TerritoryID","SalesYTD")]),
            new("dbo",[Table("dbo","ErrorLog")],routines:dbo.Routines.Where(r=>r.Name is
                "ufnGetAccountingStartDate" or "ufnGetAccountingEndDate" or "uspPrintError" or "uspLogError").ToArray())
        ],source.DefaultCollation){XmlSchemaCollections=source.XmlSchemaCollections.Where(c=>c.Schema=="Person"&&c.Name=="IndividualSurveySchemaCollection").ToArray()};
    }

    private static async Task Run(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<DateTime> AccountingStart(SqlConnection connection){
        await using var command=new SqlCommand("SELECT dbo.ufnGetAccountingStartDate();",connection);
        return Assert.IsType<DateTime>(await command.ExecuteScalarAsync());
    }

    private static async Task<string[]> Rows(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await using var reader=await command.ExecuteReaderAsync();
        var rows=new List<string>();
        while(await reader.ReadAsync()){
            rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(i=>Convert.ToString(reader.GetValue(i),CultureInfo.InvariantCulture))));
        }
        return rows.ToArray();
    }

    private static async Task ExpectRejection(SqlConnection connection,string command,string notice,byte severity=10){
        var errors=new List<SqlError>();
        SqlInfoMessageEventHandler handler=(_,args)=>errors.AddRange(args.Errors.Cast<SqlError>());
        connection.InfoMessage+=handler;
        connection.FireInfoMessageEventOnUserErrors=true;
        try{await Run(connection,command);}
        catch(SqlException error){errors.AddRange(error.Errors.Cast<SqlError>());}
        finally{
            connection.FireInfoMessageEventOnUserErrors=false;
            connection.InfoMessage-=handler;
        }
        Assert.Contains(errors,error=>error.Number==3609);
        Assert.Contains(errors,error=>(severity==10?error.Class==0:error.Class==severity)
            &&error.Number==50000&&error.State==1&&error.Message.Contains(notice,StringComparison.Ordinal));
    }
}

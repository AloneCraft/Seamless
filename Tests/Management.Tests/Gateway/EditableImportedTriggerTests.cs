using System.Reflection;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Tests;
using Xunit.Abstractions;

namespace Seamless.Database.Gateway.Tests;

public sealed class EditableImportedTriggerTests(ITestOutputHelper output){
    private const string Survey="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey";
    private const string EmployeeNotice="Employees cannot be deleted. They can only be marked as not current.";

    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task PublishedTriggerSourceEditsDriveNativeWritesAndSqlServerExport(){
        var settings=SqlServerPrintFactAttribute.SourceConnection();
        settings.InitialCatalog="master";
        await using var master=new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        var directory=await SqlServerTestStorage.ResolveAsync(master);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"editable-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach(var source in new[]{"AdventureWorks2016","pubs"}){
            var reader=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=source,ApplicationIntent=ApplicationIntent.ReadOnly};
            var original=await new SqlServerCatalogReader(reader.ConnectionString).ReadForTransferAsync();
            var pubs=source=="pubs";
            var fixture=CreateFixture(original,pubs);
            var generated=CSharpDatabaseGenerator.Generate(fixture,new ViewImportOptions(new SqlServerViewTranslator()));
            var bodies=generated.Files.Where(file=>file.RelativePath.EndsWith(".Triggers.cs",StringComparison.Ordinal)).ToArray();
            Assert.Equal(pubs?1:2,bodies.Length);
            Assert.All(bodies,file=>{
                Assert.Contains("if(",file.Content,StringComparison.Ordinal);
                Assert.Contains("==",file.Content,StringComparison.Ordinal);
                Assert.DoesNotContain("return Block(",file.Content,StringComparison.Ordinal);
            });
            var managerPath=Path.Combine(root,source,"manager-"+Guid.NewGuid().ToString("N"));
            using var store=ManagementStore.Initialize(managerPath,"admin","TestPassword-123");
            using var service=new ManagementService(store,null,startAuditWorker:false);
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            var account=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            long revision=0;
            long version=0;
            var editions=pubs?new[]{"original","edited"}:new[]{"original","edited","stack-probe"};
            foreach(var edition in editions){
                var edited=edition=="edited";
                var stackProbe=edition=="stack-probe";
                var directoryName=Path.Combine(root,source,edition);
                Directory.CreateDirectory(directoryName);
                var files=generated.Files.Select(file=>{
                    if(!bodies.Contains(file)){return file;}
                    var content=edited?Edit(file.Content):file.Content;
                    if(stackProbe&&file.Content.Contains("iuPerson(",StringComparison.Ordinal)){
                        content=content.Replace(">0.00</TotalPurchaseYTD>",">invalid</TotalPurchaseYTD>",StringComparison.Ordinal);
                    }
                    return file with{Content=content.Replace("    internal static void ",
                        "    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n    internal static void ",
                        StringComparison.Ordinal)};
                }).ToArray();
                foreach(var file in files.Where(file=>file.RelativePath.EndsWith(".Triggers.cs",StringComparison.Ordinal))){
                    var path=Path.Combine(directoryName,Path.GetFileName(file.RelativePath));
                    await File.WriteAllTextAsync(path,file.Content);
                    output.WriteLine(path);
                }
                var combined=CSharpDatabaseGenerator.CombineImportedSource(generated with{Files=files});
                var combinedFile=Assert.Single(combined.Files);
                await File.WriteAllTextAsync(Path.Combine(directoryName,combinedFile.RelativePath),combinedFile.Content);
                var snapshot=new SourceSnapshot(edition,combined.Files.Select(file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
                var definition=new Definition("db",fixture.Name,DefinitionKind.Database,combined.TypeFullName,"",snapshot);
                var draft=service.SaveDraft(account,new(definition,revision,version));
                var preview=service.Preview(account,new(definition.Id,draft.Revision));
                Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(diagnostic=>$"{diagnostic.Code} {diagnostic.Message}")));
                var applied=service.Apply(account,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()));
                Assert.True(applied.State==OperationState.Succeeded,applied.Error);
                var active=store.Read<DefinitionVersion>("active",definition.Id)!;
                revision=draft.Revision;
                Assert.Equal(++version,active.Version);
                using var compiled=runtime.ReadArtifact(active);
                var context=new ManagedLoadContext();
                try{
                    using var image=new MemoryStream(compiled.AssemblyBytes);
                    var assembly=context.LoadFromStream(image);
                    var type=assembly.GetType(combined.TypeFullName,true)!;
                    var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
                    using var native=(DatabaseContainer)Activator.CreateInstance(type,[options])!;
                    var catalog=SeamlessCatalogReader.Read(type);
                    Assert.All(catalog.Catalog.Schemas.SelectMany(schema=>schema.Tables).SelectMany(table=>table.Triggers),
                        trigger=>Assert.True(trigger.UsesAuthoredTriggerBody));
                    if(stackProbe){
                        var person=Table(native,"Person","Person");
                        var invalid=Record.Exception(()=>Add(person,1));
                        Assert.NotNull(invalid);
                        Assert.Contains(".iuPerson(",invalid.ToString(),StringComparison.Ordinal);
                        Assert.False((bool)CallKey(person,"ContainsKey",1)!);
                        output.WriteLine("CLR_FRAME|Person.iuPerson");
                        continue;
                    }
                    CheckNative(native,pubs,edited);
                    output.WriteLine(pubs?"CLR_FRAME|dbo.employee_insupd":"CLR_FRAME|HumanResources.dEmployee");
                    var sqlFile=Path.Combine(directoryName,"restore.sql");
                    using(var empty=(DatabaseContainer)Activator.CreateInstance(type,[options])!){
                        await SqlServerDatabaseExporter.WriteRestoreScriptAsync(empty,catalog,sqlFile);
                    }
                    var target="Seamless_TriggerEdit_"+Guid.NewGuid().ToString("N");
                    try{
                        await SqlServerTestStorage.RestoreFileAsync(master,settings.ConnectionString,target,directory,sqlFile,original.DefaultCollation);
                        var targetSettings=new SqlConnectionStringBuilder(settings.ConnectionString){InitialCatalog=target};
                        await using var sql=new SqlConnection(targetSettings.ConnectionString);
                        await sql.OpenAsync();
                        await CheckSql(sql,pubs,edited);
                    }finally{
                        await SqlServerTestStorage.DropAsync(master,target,directory);
                        output.WriteLine($"CLEAN|{target}");
                    }
                    output.WriteLine($"NATIVE_AND_SQL_MATCH|{source}|{edition}|v{active.Version}");
                }finally{context.Unload();}
            }
        }
    }

    private static string Edit(string text){
        if(text.Contains("dEmployee(",StringComparison.Ordinal)){return Replace(text,EmployeeNotice,"Employee deletion blocked by edited C#.");}
        if(text.Contains("iuPerson(",StringComparison.Ordinal)){return Replace(text,"0.00","7.50");}
        var threshold=Replace(text,"emp_lvl!=10","emp_lvl!=requiredLevel");
        threshold=Replace(threshold,"byte? min_lvl","const int requiredLevel=11;\n        byte? min_lvl");
        return Replace(threshold,"expects the default level of 10.","expects the default level of 11.");

        static string Replace(string input,string previous,string current){
            Assert.Contains(previous,input,StringComparison.Ordinal);
            return input.Replace(previous,current,StringComparison.Ordinal);
        }
    }

    private static DatabaseCatalog CreateFixture(DatabaseCatalog source,bool pubs){
        TableCatalog Table(string schema,string name,params string[] names){
            var old=source.Schemas.Single(item=>item.Name==schema).Tables.Single(item=>item.Name==name);
            return new(name,old.Columns.Where(column=>names.Contains(column.Name,StringComparer.Ordinal))
                .Select(column=>column with{Type=column.Type with{RuntimeType=null}}).ToArray(),old.PrimaryKey,triggers:old.Triggers);
        }
        if(pubs){return new("EditablePubs",[new("dbo",[Table("dbo","jobs","job_id","min_lvl","max_lvl"),Table("dbo","employee","emp_id","job_id","job_lvl")])],source.DefaultCollation);}
        return new("EditableAdventureWorks",[
            new("HumanResources",[Table("HumanResources","Employee","BusinessEntityID","CurrentFlag")]),
            new("Person",[Table("Person","Person","BusinessEntityID","Demographics","EmailPromotion")])
        ],source.DefaultCollation){XmlSchemaCollections=source.XmlSchemaCollections.Where(item=>item.Schema=="Person"&&item.Name=="IndividualSurveySchemaCollection").ToArray()};
    }

    private static void CheckNative(DatabaseContainer database,bool pubs,bool edited){
        if(pubs){
            var jobs=Table(database,"dbo","jobs");
            var employees=Table(database,"dbo","employee");
            Add(jobs,(short)1,("min_lvl",(byte)10),("max_lvl",(byte)11));
            Add(employees,"EMP000001",("job_id",(short)1),("job_lvl",(byte)(edited?11:10)));
            var rejected=Assert.Throws<SqlQueryException>(()=>Add(employees,"EMP000002",("job_id",(short)1),("job_lvl",(byte)(edited?10:11))));
            Assert.Equal(3609,rejected.Number);
            Assert.True(rejected.StackTrace?.Contains(".employee_insupd(",StringComparison.Ordinal)==true,rejected.ToString());
            Assert.Contains(edited?"11.":"10.",rejected.TriggerReportedError!.Value.Message,StringComparison.Ordinal);
            Assert.False((bool)CallKey(employees,"ContainsKey","EMP000002")!);
            return;
        }
        var employee=Table(database,"HumanResources","Employee");
        Add(employee,1);
        Assert.False((bool)CallKey(employee,"Delete",0)!);
        var rejection=Assert.Throws<SqlQueryException>(()=>CallKey(employee,"Delete",1));
        Assert.Equal(3609,rejection.Number);
        Assert.True(rejection.StackTrace?.Contains(".dEmployee(",StringComparison.Ordinal)==true,rejection.ToString());
        Assert.Equal(edited?"Employee deletion blocked by edited C#.":EmployeeNotice,rejection.TriggerRollbackNotice!.Value.Message);
        Assert.True((bool)CallKey(employee,"ContainsKey",1)!);
        var person=Table(database,"Person","Person");
        Add(person,1);
        Add(person,2,("Demographics",$"<IndividualSurvey xmlns=\"{Survey}\"><BirthDate>1980-05-04</BirthDate></IndividualSurvey>"));
        foreach(var id in new[]{1,2}){
            var row=CallKey(person,"get_Item",id)!;
            Assert.Equal(edited?7.5m:0m,Purchase(row.GetType().GetProperty("Demographics")!.GetValue(row)!.ToString()!));
        }
    }

    private static object Table(DatabaseContainer database,string schema,string table){
        var path=SeamlessCatalogReader.Read(database.GetType()).Tables.Single(item=>item.Schema==schema&&item.Name==table).ObjectName;
        object owner=database;
        foreach(var member in path.Split('.')){
            owner=CompiledFixtureCall.GetValue(owner.GetType().GetProperty(member.TrimStart('@'))!,owner)!;
        }
        return owner;
    }
    private static object Key(Type table,object value){
        var key=table.GenericTypeArguments[0];
        var constructor=key.GetConstructors().Single(item=>item.GetParameters().Length==1);
        return constructor.Invoke([Seamless.Database.SqlServer.SqlServerImportSource.ConvertValue(value,constructor.GetParameters()[0].ParameterType)]);
    }
    private static object? CallKey(object table,string name,object value){
        var type=table.GetType();
        var key=Key(type,value);
        return type.GetMethod(name,[key.GetType()])!.Invoke(table,BindingFlags.DoNotWrapExceptions,null,[key],CultureInfo.InvariantCulture);
    }
    private static void Add(object table,object id,params (string Name,object? Value)[] columns){
        var type=table.GetType();
        var row=type.GenericTypeArguments[^1];
        var constructor=row.GetConstructors().Single(item=>item.GetParameters().Length>0);
        var key=Key(type,id);
        var values=columns.ToDictionary(column=>column.Name,column=>column.Value,StringComparer.OrdinalIgnoreCase);
        var arguments=constructor.GetParameters().Select(parameter=>parameter.ParameterType==key.GetType()?key:
            values.TryGetValue(parameter.Name!,out var value)?value is null?null:Seamless.Database.SqlServer.SqlServerImportSource.ConvertValue(value,parameter.ParameterType):parameter.ParameterType.IsValueType?Activator.CreateInstance(parameter.ParameterType):null).ToArray();
        type.GetMethod("Insert",[row])!.Invoke(table,BindingFlags.DoNotWrapExceptions,null,[constructor.Invoke(arguments)],CultureInfo.InvariantCulture);
    }

    private static async Task CheckSql(SqlConnection connection,bool pubs,bool edited){
        if(pubs){
            await Run("SET IDENTITY_INSERT dbo.jobs ON; INSERT dbo.jobs(job_id,min_lvl,max_lvl) VALUES(1,10,11); SET IDENTITY_INSERT dbo.jobs OFF;");
            await Run($"INSERT dbo.employee(emp_id,job_id,job_lvl) VALUES('EMP000001',1,{(edited?11:10)});");
            var error=await Assert.ThrowsAsync<SqlException>(()=>Run($"INSERT dbo.employee(emp_id,job_id,job_lvl) VALUES('EMP000002',1,{(edited?10:11)});"));
            Assert.Contains(error.Errors.Cast<SqlError>(),item=>item.Number==50000&&item.Message.Contains(edited?"11.":"10.",StringComparison.Ordinal));
            Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM dbo.employee;"));
            return;
        }
        await Run("INSERT HumanResources.Employee(BusinessEntityID,CurrentFlag) VALUES(1,1);");
        var notices=new List<string>();
        connection.InfoMessage+=(_,args)=>notices.Add(args.Message);
        var rejected=await Assert.ThrowsAsync<SqlException>(()=>Run("DELETE HumanResources.Employee WHERE BusinessEntityID=1;"));
        Assert.Equal(3609,rejected.Number);
        Assert.Contains(notices.Concat(rejected.Errors.Cast<SqlError>().Select(error=>error.Message)),
            text=>text.Contains(edited?"Employee deletion blocked by edited C#.":EmployeeNotice,StringComparison.Ordinal));
        Assert.Equal(1,await Scalar("SELECT COUNT(*) FROM HumanResources.Employee;"));
        await Run($"INSERT Person.Person(BusinessEntityID,EmailPromotion,Demographics) VALUES(1,0,NULL),(2,0,N'<IndividualSurvey xmlns=\"{Survey}\"><BirthDate>1980-05-04</BirthDate></IndividualSurvey>');");
        foreach(var id in new[]{1,2}){
            Assert.Equal(edited?7.5m:0m,Purchase((string)(await Scalar($"SELECT Demographics FROM Person.Person WHERE BusinessEntityID={id};"))!));
        }

        async Task Run(string command){await using var sql=new SqlCommand(command,connection);await sql.ExecuteNonQueryAsync();}
        async Task<object?> Scalar(string command){await using var sql=new SqlCommand(command,connection);return await sql.ExecuteScalarAsync();}
    }
    private static decimal Purchase(string xml)=>decimal.Parse(XElement.Parse(xml).Element(XName.Get("TotalPurchaseYTD",Survey))!.Value,CultureInfo.InvariantCulture);
}

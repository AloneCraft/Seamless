using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class RelationalConversionTests{
    [Fact]
    public void ManagerSavesReviewedConversionAsSeparateDraft(){
        var original=Designer.Apply(Designer.EmptyManagedDatabase("source","SourceDb"),
            new TableDesign("Item","Sales",[new("Id","int",true),new("Notes","string?",false)],[]));
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-ui-"+Guid.NewGuid().ToString("N"));
        string targetId;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store)){
            var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            var source=service.SaveDraft(user,new(original,0,0){DatabaseChange=new(null)});
            var review=service.Preview(user,new(original.Id,source.Revision));
            Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
            var apply=service.Apply(user,new(original.Id,source.Revision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash});
            Assert.True(apply.State==OperationState.Succeeded,apply.Error);

            var preview=service.PreviewRelations(user,original.Id,1,"TargetDb");
            Assert.Equal(original.Source.Files.Select(file=>file.Text),preview.Source.Definition.Source.Files.Select(file=>file.Text));
            Assert.Equal(["Sales.Item","Sales.Item_Notes"],Assert.Single(preview.Tables).Relations);
            Assert.Empty(service.UnpublishedDatabases(user).Items);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.PreviewRelations(user,original.Id,2,"TargetDb")).Code);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.PreviewRelations(user,original.Id,1,"SourceDb")).Code);

            var target=service.SaveRelations(user,preview);
            var listed=Assert.Single(service.UnpublishedDatabases(user).Items);
            Assert.Equal(target.Definition.Id,listed.Definition.Id);
            Assert.Equal(preview.Target.Source.Hash(),service.GetDraft(user,target.Definition.Id).Definition.Source.Hash());
            Assert.Equal(new RelationalSourceVersion(original.Id,1),service.GetDraft(user,target.Definition.Id).DatabaseChange?.RelationalSource);
            Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveRelations(user,preview)).Code);
            Assert.Equal(1,service.GetDefinition(user,original.Id).Version);
            targetId=target.Definition.Id;
        }
        using var reopened=new ManagementStore(root);
        using var restarted=new Seamless.Management.Server.ManagementService(reopened);
        var actor=restarted.Authenticate(restarted.Login(new("admin","TestPassword-123")).Token);
        var stored=restarted.GetDraft(actor,targetId);
        Assert.Equal(new RelationalSourceVersion(original.Id,1),stored.DatabaseChange?.RelationalSource);
        Assert.Equal(targetId,Assert.Single(restarted.UnpublishedDatabases(actor).Items).Definition.Id);
        Assert.Equal(["Sales"],Designer.Schemas(stored.Definition));
        Assert.Equal(["Sales.Item","Sales.Item_Notes"],Designer.Objects(stored.Definition)
            .Where(item=>item.UsesRelation&&item.Kind=="Table").Select(item=>item.Id).ToArray());
    }

    [Fact]
    public void ConvertsKeyedTablesAndKeepsOptionalValuesInSeparateRelations(){
        var original=Designer.EmptyManagedDatabase("source","SourceDb");
        original=Designer.Apply(original,new TableDesign("Items","Sales",[
            new("GroupId","int",true),new("ItemId","int",true),new("Caption","string",false),
            new("Comment","string?",false),new("Score","int?",false)],[]));
        original=Designer.Apply(original,new TableDesign("Items_Comment","Sales",[new("Id","int",true)],[]));
        original=Designer.Apply(original,new TableDesign("Customer","Support",[new("Id","int",true)],[]));
        original=Designer.Apply(original,new TableDesign("Binary","Sales",[new("Id","int",true),new("Bytes","byte[]",false)],[]));
        var sourceHash=original.Source.Hash();
        var conversion=Designer.ConvertRelations(original,"target","TargetDb");

        var converted=Assert.Single(conversion.Tables,item=>item.Source=="Sales.Items");
        Assert.Null(converted.UnsupportedReason);
        Assert.Equal(["Sales.Items","Sales.Items_Comment_2","Sales.Items_Score"],converted.Relations);
        Assert.Contains("Bytes",Assert.Single(conversion.Tables,item=>item.Source=="Sales.Binary").UnsupportedReason);
        Assert.Equal(sourceHash,original.Source.Hash());
        Assert.Equal("TargetDb.DatabaseContainer",conversion.Definition.EntryType);

        var source=Assert.Single(conversion.Definition.Source.Files).Text;
        var databaseNamespace=Assert.IsType<NamespaceDeclarationSyntax>(Assert.Single(SyntaxFactory.ParseCompilationUnit(source).Members));
        Assert.Equal("TargetDb",databaseNamespace.Name.ToString());
        var relations=Assert.Single(databaseNamespace.Members.OfType<NamespaceDeclarationSyntax>());
        Assert.Equal("Relations",relations.Name.ToString());
        Assert.Equal(new[]{"Sales","Support"},relations.Members.OfType<NamespaceDeclarationSyntax>().Select(item=>item.Name.GetFirstToken().ValueText));
        Assert.DoesNotContain('\t',source);

        using var compiled=new RuntimeCompiler().Compile(conversion.Definition.Source);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join("\n",compiled.Result.Diagnostics.Select(item=>item.Message)));
        var context=new ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var catalog=Seamless.Management.Server.NativeCatalog.Read(assembly.GetType("TargetDb.DatabaseContainer",throwOnError:true)!,null).ToArray();
            var parent=Assert.Single(catalog,item=>item.Details.Object.Id=="Sales.Items").Details;
            var auxiliary=Assert.Single(catalog,item=>item.Details.Object.Id=="Sales.Items_Comment_2").Details;
            Assert.True(parent.Object.UsesRelation);
            Assert.True(auxiliary.Object.UsesRelation);
            Assert.Equal(["GroupId","ItemId","Caption"],parent.Columns.Select(column=>column.Name));
            Assert.Equal(["GroupId","ItemId","Comment"],auxiliary.Columns.Select(column=>column.Name));
            Assert.Equal(["GroupId","ItemId"],auxiliary.KeyMembers.Select(column=>column.Name));
            Assert.Equal("Sales.Items",Assert.Single(auxiliary.ForeignKeys!).ReferencedTable);
            Assert.DoesNotContain(catalog,item=>item.Details.Object.Id=="Sales.Binary");
        }finally{context.Unload();}
    }

    [ImportedAdventureWorksFact]
    [Trait("Category","Integration")]
    public async Task ConvertsAdventureWorks2016ImportedDefinition(){
        var path=Environment.GetEnvironmentVariable("SEAMLESS_AW2016_IMPORTED_SOURCE");
        Assert.True(File.Exists(path),"AdventureWorks2016 のスキーマ取り込みで作成した C# を指定してください。");
        var original=new Definition("aw-import","AdventureWorks2016",DefinitionKind.Database,"AdventureWorks2016.DatabaseContainer","",
            new("aw-2016-schema",[new("AdventureWorks2016.cs",File.ReadAllText(path!))],[]));
        var conversion=new RuntimeCompiler().ConvertDatabaseRelations(original,"aw-rel","AdventureWorks2016Rel");
        Assert.Equal(71,conversion.Tables.Tables.Length);
        Assert.Null(Assert.Single(conversion.Tables.Tables,item=>item.Source=="Person.CountryRegion").UnsupportedReason);
        Assert.Null(Assert.Single(conversion.Tables.Tables,item=>item.Source=="Person.StateProvince").UnsupportedReason);
        var view=Assert.Single(conversion.Queries,item=>item.Source=="Person.vStateProvinceCountryRegion");
        var scalar=Assert.Single(conversion.Queries,item=>item.Source=="dbo.ufnGetAccountingStartDate");
        Assert.Null(view.UnsupportedReason);
        Assert.Null(scalar.UnsupportedReason);
        var draftObjects=Designer.Objects(conversion.Definition);
        Assert.Contains(draftObjects,item=>item.Id=="HumanResources.Department"&&item.Kind=="Table"&&item.UsesRelation);
        Assert.Contains(draftObjects,item=>item.Id=="HumanResources.EmployeeDepartmentHistory_EndDate"&&item.Kind=="Table"&&item.UsesRelation);
        Assert.Contains(draftObjects,item=>item.Id==view.Source&&item.Kind=="View"&&item.UsesRelation&&item.SourceDeclaration is not null);
        Assert.Contains(draftObjects,item=>item.Id==scalar.Source&&item.Kind=="ScalarFunction"&&item.UsesRelation&&item.SourceDeclaration is not null);
        Assert.Contains("HumanResources",Designer.Schemas(conversion.Definition));
        var department=Assert.Single(conversion.Queries,item=>item.Source=="HumanResources.vEmployeeDepartment");
        Assert.Null(department.UnsupportedReason);
        Assert.Contains("not matching `HumanResources`.`EmployeeDepartmentHistory_EndDate`",department.RelationalCode);
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"awrel-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store){UseSdkBuilds=true};
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var target=conversion.Definition;
        var draft=service.SaveDraft(user,new(target,0,0){DatabaseChange=new(null)});
        var review=service.Preview(user,new(target.Id,draft.Revision));
        Assert.True(review.CanApply,string.Join("\n",review.Diagnostics.Select(item=>item.Message)));
        var applied=service.Apply(user,new(target.Id,draft.Revision,review.Token,Guid.NewGuid()){BundleHash=review.BundleHash});
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        CompareEmployeeDepartment(original,target,Path.Combine(root,"department-comparison"));
        var tables=service.Objects(user,new("db:"+target.Id,Schema:"Person",Kind:"Table"));
        Assert.Contains(tables.Items,item=>item.Id=="Person.CountryRegion"&&item.UsesRelation);
        Assert.Empty((await service.ReadRowsAsync(user,new(target.Database,"Person.CountryRegion"))).Rows);
        Assert.True(service.ObjectDetails(user,new("db:"+target.Id,ObjectId:view.Source)).Object.UsesRelation);
        Assert.True(service.ObjectDetails(user,new("db:"+target.Id,ObjectId:scalar.Source)).Object.UsesRelation);
        Assert.Empty((await service.ExecuteObjectAsync(user,new(target.Database,view.Source,[]))).Rows);
        var value=await service.ExecuteObjectAsync(user,new(target.Database,scalar.Source,[]));
        Assert.Equal(new DateTime(2003,7,1),value.Value!.Value.GetDateTime());
        var instant=new DateTime(2001,1,1);
        await service.CommitRowsAsync(user,new(target.Database,1,Guid.NewGuid(),[
            new("Person.CountryRegion",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{countryRegionCode="X01",name="Synthetic country",modifiedDate=instant})),
            Province(1,"X01"),Province(2,"X02")
        ]));
        var result=Assert.Single((await service.ExecuteObjectAsync(user,new(target.Database,view.Source,[]))).Rows);
        Assert.Equal(1,result.GetProperty("stateProvinceID").GetInt32());
        Assert.Equal("Synthetic country",result.GetProperty("countryRegionName").GetString());
        var sql=await service.ExecuteObjectAsync(user,new(target.Database,view.Source,[]){
            ReadOnlySql="SELECT StateProvinceID, CountryRegionName FROM Person.vStateProvinceCountryRegion"
        });
        var sqlRow=Assert.Single(sql.Rows);
        Assert.Equal(1,sqlRow.GetProperty("0").GetInt32());
        Assert.Equal("Synthetic country",sqlRow.GetProperty("1").GetString());
        if(Environment.GetEnvironmentVariable("SEAMLESS_AW2016_CONVERSION_OUTPUT") is{Length:>0} output){
            foreach(var source in conversion.Definition.Source.Files){File.WriteAllText(Path.Combine(output,source.Path),source.Text);}
            File.WriteAllText(Path.Combine(output,"tables.json"),System.Text.Json.JsonSerializer.Serialize(conversion.Tables.Tables,ManagementJson.Options));
            File.WriteAllText(Path.Combine(output,"queries.json"),System.Text.Json.JsonSerializer.Serialize(conversion.Queries,ManagementJson.Options));
        }

        TableRowChange Province(int id,string country)=>new("Person.StateProvince",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{
            stateProvinceID=id,stateProvinceCode="T01",countryRegionCode=country,isOnlyStateProvinceFlag=false,name="Synthetic province",territoryID=1,
            rowguid=new Guid(id,0,0,new byte[8]),modifiedDate=instant
        }));
    }

    private static void CompareEmployeeDepartment(Definition original,Definition target,string root){
        const string view="HumanResources.vEmployeeDepartment";
        var compiler=new RuntimeCompiler();
        using var before=compiler.Compile(original.Source);
        using var after=compiler.Compile(target.Source);
        Assert.DoesNotContain(before.Result.Diagnostics,item=>item.Severity=="Error");
        Assert.DoesNotContain(after.Result.Diagnostics,item=>item.Severity=="Error");
        var beforeContext=new ManagedLoadContext();
        var afterContext=new ManagedLoadContext();
        try{
            using var source=Open(before,beforeContext,original.EntryType,Path.Combine(root,"csharp"));
            using var converted=Open(after,afterContext,target.EntryType,Path.Combine(root,"relational"));
            Seed(source,false);
            Seed(converted,true);
            using var baseline=source.Queries.Single(query=>query.Name==view).Execute(source);
            var columns=source.Queries.Single(query=>query.Name==view).ResultType.GetProperties().Select(property=>property.Name).ToArray();
            var optional=new[]{"Title","MiddleName","Suffix"};
            var keyedValues=new Dictionary<string,Dictionary<string,object?>>(StringComparer.OrdinalIgnoreCase);
            foreach(var column in optional){
                var rows=Read(converted,view+"_"+column);
                keyedValues.Add(column,rows.ToDictionary(Key,row=>Value(row,column)));
            }
            var expected=((System.Collections.IEnumerable)baseline.Value!).Cast<object>().Select(row=>columns.Select(column=>Value(row,column)).ToArray()).ToArray();
            var actual=Read(converted,view).Select(row=>columns.Select(column=>keyedValues.TryGetValue(column,out var values)
                ?values.GetValueOrDefault(Key(row)):Value(row,column)).ToArray()).ToArray();
            Assert.Equal(3,expected.Length);
            Assert.Equal(3,actual.Length);
            Assert.Equal(expected.Select(Serialize).Order(StringComparer.Ordinal),actual.Select(Serialize).Order(StringComparer.Ordinal));
            Assert.Contains(actual,row=>row.Contains("Dr."));
            Assert.Contains(actual,row=>row.Contains("Jr."));
            Assert.Contains(actual,row=>row.Contains(null));
        }finally{
            beforeContext.Unload();
            afterContext.Unload();
        }

        static global::Seamless.Database.DatabaseContainer Open(CompiledSource compiled,ManagedLoadContext context,string entry,string directory){
            using var stream=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(stream).GetType(entry,throwOnError:true)!;
            var options=global::Seamless.Database.DatabaseContainerOptions.OnStorage(directory) with{
                RecordSerialization=global::Seamless.Database.DatabaseRecordSerialization.CanonicalV1,
                IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                ManagedMemoryLimitBytes=2L<<30,TemporaryDirectory=Path.Combine(directory,"temp"),MaximumQueryWorkers=1
            };
            return (global::Seamless.Database.DatabaseContainer)Activator.CreateInstance(type,[options])!;
        }
        static object[] Read(global::Seamless.Database.DatabaseContainer database,string name){
            using var rows=database.Queries.Single(query=>query.Name==name).Execute(database);
            return ((System.Collections.IEnumerable)rows.Value!).Cast<object>().ToArray();
        }
        static object? Value(object row,string column)=>row.GetType().GetProperty(column,System.Reflection.BindingFlags.Public|
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.IgnoreCase)!.GetValue(row);
        static string Serialize(object?[] values)=>System.Text.Json.JsonSerializer.Serialize(values);
        static string Key(object row)=>Serialize(row.GetType().GetProperties().Where(property=>property.Name.StartsWith("Source",StringComparison.Ordinal))
            .OrderBy(property=>property.Name,StringComparer.Ordinal).Select(property=>property.GetValue(row)).ToArray());
    }

    private static void Seed(global::Seamless.Database.DatabaseContainer database,bool relational){
        var adapter=new global::Seamless.Database.Gateway.Hosting.InProcessDatabaseAdapter(database);
        using var session=new global::Seamless.Database.Gateway.Hosting.SessionContext(1,"DepartmentTest");
        var instant=new DateTime(2014,1,1);
        var start=new DateOnly(2014,1,1);
        adapter.BeginTransaction(session);
        try{
            Insert("HumanResources.Department",("DepartmentID",(short)1),("Name","Engineering"),("GroupName","Research"),("ModifiedDate",instant));
            if(!relational){
                for(byte shift=1;shift<=2;shift++){
                    Insert("HumanResources.Shift",("ShiftID",shift),("Name","Shift "+shift),("StartTime",new TimeOnly(8,0)),("EndTime",new TimeOnly(16,0)),("ModifiedDate",instant));
                }
            }
            for(var employee=1;employee<=3;employee++){
                var id=new Guid(employee,0,0,new byte[8]);
                var title=employee==1?"Dr.":null;
                var suffix=employee==2?"Jr.":null;
                var person=new (string,object?)[]{("BusinessEntityID",employee),("PersonType","EM"),("NameStyle",false),
                    ("FirstName","First "+employee),("LastName","Last "+employee),("EmailPromotion",0),("rowguid",id),("ModifiedDate",instant)};
                if(relational){
                    Insert("Person.Person",person);
                    if(title is not null){Insert("Person.Person_6007DB63_Title",("BusinessEntityID",employee),("Title",title));}
                    if(suffix is not null){Insert("Person.Person_6007DB63_Suffix",("BusinessEntityID",employee),("Suffix",suffix));}
                    if(employee==1){Insert("Person.Person_6007DB63_MiddleName",("BusinessEntityID",employee),("MiddleName","M."));}
                    Insert("HumanResources.Employee_vEmployeeDepartment_Source",("BusinessEntityID",employee),("JobTitle","Engineer"));
                }else{
                    Insert("Person.BusinessEntity",("BusinessEntityID",employee),("rowguid",id),("ModifiedDate",instant));
                    Insert("Person.Person",[..person,("Title",title),("MiddleName",employee==1?"M.":null),("Suffix",suffix)]);
                    Insert("HumanResources.Employee",("BusinessEntityID",employee),("NationalIDNumber","1000"+employee),("LoginID","login"+employee),
                        ("JobTitle","Engineer"),("BirthDate",new DateOnly(1980,1,1)),("MaritalStatus","S"),("Gender","F"),("HireDate",start),
                        ("SalariedFlag",true),("VacationHours",(short)0),("SickLeaveHours",(short)0),("CurrentFlag",true),("rowguid",id),("ModifiedDate",instant));
                }
                if(employee<3){History(employee,1,start,null);}
                if(employee==1){History(employee,2,start.AddDays(3),null);}
                History(employee,2,start,start.AddDays(1));
            }
            adapter.CommitTransaction(session);
        }catch{
            adapter.RollbackTransaction(session);
            throw;
        }
        void History(int employee,byte shift,DateOnly begins,DateOnly? ends){
            var keys=new (string,object?)[]{("BusinessEntityID",employee),("DepartmentID",(short)1),("ShiftID",shift),("StartDate",begins)};
            if(relational){
                Insert("HumanResources.EmployeeDepartmentHistory",[..keys,("ModifiedDate",instant)]);
                if(ends is not null){Insert("HumanResources.EmployeeDepartmentHistory_EndDate",[..keys,("EndDate",ends)]);}
            }else{
                Insert("HumanResources.EmployeeDepartmentHistory",[..keys,("EndDate",ends),("ModifiedDate",instant)]);
            }
        }
        void Insert(string name,params (string Column,object? Value)[] values){
            var table=adapter.FindTable(name)??throw new InvalidOperationException(name);
            adapter.ExecuteInsert(table.IdentifierKey,values.ToDictionary(item=>item.Column,item=>item.Value),session);
        }
    }
}

internal sealed class ImportedAdventureWorksFactAttribute:FactAttribute{
    public ImportedAdventureWorksFactAttribute(){
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_AW2016_IMPORTED_SOURCE"))){
            this.Skip="AdventureWorks2016 のスキーマ取り込みで生成した C# を SEAMLESS_AW2016_IMPORTED_SOURCE に指定すると実行します。";
        }
    }
}

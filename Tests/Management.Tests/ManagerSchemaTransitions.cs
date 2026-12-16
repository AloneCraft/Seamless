using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;
using HostService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class ManagerSchemaTransitions{
    [Fact]
    public async Task ImportedIdentityDraftProtectsThePublishedSequenceAndPreservesExistingIds(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manager-identity-mode-"+Guid.NewGuid().ToString("N"));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store){UseSdkBuilds=true};
        const string database="DbIdentityMode";
        const string input="dbo.InputRows";
        const string target="dbo.Items";
        const string triggerSql="""
            CREATE TRIGGER dbo.CaptureInput ON dbo.InputRows AFTER INSERT AS
                INSERT dbo.Items(Amount) SELECT inserted.Id FROM inserted;
            """;
        var trigger=new TriggerCatalog("CaptureInput",triggerSql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","InputRows","CaptureInput",false,triggerSql))
        };
        var number=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var inputTable=new TableCatalog("InputRows",[new(0,"Id",number,false)],new("PK_InputRows",[new("Id",false)]),triggers:[trigger]);
        var targetTable=new TableCatalog("Items",[
            new(0,"Id",number,true){IdentitySeed=31,IdentityIncrement=7},new(1,"Amount",number,false)
        ],new("PK_Items",[new("Id",false)]));
        var schema=CSharpDatabaseGenerator.Generate(new DatabaseCatalog(database,[new("dbo",[inputTable,targetTable])]));
        var original=new Definition("manager-identity-mode",database,DefinitionKind.Database,schema.TypeFullName,"",
            new("import-fixture",schema.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content)).ToArray(),[]));
        var initial=service.SaveDraft(owner,new(original,0,0){DatabaseChange=new(null)});
        Publish(Preview(initial.Revision));
        await InsertInput(1);
        Assert.Equal(new[]{(31,1)},await Rows());

        var published=service.GetDefinition(owner,original.Id);
        var converted=Designer.Apply(published.Definition,Designer.Read(published.Definition,target) with{UsesRelation=true});
        var draft=service.SaveDraft(owner,new(converted,0,1));
        var rejected=Preview(draft.Revision);
        Assert.False(rejected.CanApply);
        Assert.Contains(rejected.Diagnostics,item=>item.Code=="SDB006"&&item.Message.Contains("'Id'",StringComparison.Ordinal));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(owner,Request(rejected))).Code);
        Assert.False(Designer.Read(service.GetDefinition(owner,original.Id).Definition,target).UsesRelation);
        Assert.Equal(1,service.GetDefinition(owner,original.Id).Version);
        await InsertInput(2);
        Assert.Equal(new[]{(31,1),(38,2)},await Rows());
        var conflict=await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(owner,new(database,1,Guid.NewGuid(),[
            new(input,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=3})),
            new(target,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=31,Amount=99}))])));
        Assert.Equal("Constraint",conflict.Code);
        Assert.Equal(new[]{(31,1),(38,2)},await Rows());
        var inputs=(await service.ReadRowsAsync(owner,new(database,input))).Rows;
        Assert.Equal(new[]{1,2},inputs.Select(row=>row.Values.GetProperty("id").GetInt32()).Order());

        var stored=service.GetDraft(owner,original.Id);
        var restored=Designer.Apply(stored.Definition,Designer.Read(stored.Definition,target) with{UsesRelation=false});
        var restoredDraft=service.SaveDraft(owner,new(restored,stored.Revision,1));
        var restoration=Preview(restoredDraft.Revision);
        Assert.True(restoration.CanApply,string.Join("\n",restoration.Diagnostics.Select(item=>item.Message)));

        // テーブル規則を持つ追加ファイルは外部で編集し、Manager で主ファイルを変更する。
        var updated=RemoveIdentity(restoredDraft.Definition);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.SaveDraft(owner,new(updated,restoredDraft.Revision,1))).Code);
        var extra=Assert.Single(updated.Source.Files.Except(restoredDraft.Definition.Source.Files));
        var directory=Path.GetDirectoryName(service.ManagedSourcePath(owner,original.Id))!;
        File.WriteAllText(Path.Combine(directory,extra.Path),extra.Text);
        var edited=service.GetDraft(owner,original.Id);
        Assert.True(edited.Revision>restoredDraft.Revision);
        var relation=Designer.Apply(edited.Definition,Designer.Read(edited.Definition,target) with{UsesRelation=true});
        var approved=service.SaveDraft(owner,new(relation,edited.Revision,1));
        Publish(Preview(approved.Revision));
        published=service.GetDefinition(owner,original.Id);
        Assert.Equal(2,published.Version);
        Assert.True(Designer.Read(published.Definition,target).UsesRelation);
        Assert.Equal(new[]{(31,1),(38,2)},await Rows());
        var context=new System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
        try{
            using var stream=File.OpenRead(Path.Combine(root,published.StoragePath,database+".dll"));
            var type=context.LoadFromStream(stream).GetType(published.Definition.EntryType,throwOnError:true)!;
            var catalog=SeamlessCatalogReader.Read(type).Catalog;
            var table=Assert.Single(Assert.Single(catalog.Schemas,item=>item.Name=="dbo").Tables,item=>item.Name=="Items");
            Assert.Equal("PK_Items",table.PrimaryKey?.Name);
            Assert.False(Assert.Single(table.Columns,column=>column.Name=="Id").IsIdentity);
        }finally{context.Unload();}

        Task<TableRowCommit> InsertInput(int id)=>service.CommitRowsAsync(owner,new(database,1,Guid.NewGuid(),[
            new(input,TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id}))]));
        async Task<(int,int)[]> Rows()=>(await service.ReadRowsAsync(owner,new(database,target))).Rows
            .Select(row=>(row.Values.GetProperty("id").GetInt32(),row.Values.GetProperty("amount").GetInt32())).Order().ToArray();
        ChangePreview Preview(long revision)=>service.Preview(owner,new(original.Id,revision));
        ApplyRequest Request(ChangePreview candidate)=>new(original.Id,candidate.DraftRevision,candidate.Token,Guid.NewGuid(),candidate.RequiresBackup){BundleHash=candidate.BundleHash};
        void Publish(ChangePreview candidate){
            Assert.True(candidate.CanApply,string.Join("\n",candidate.Diagnostics.Select(item=>item.Message)));
            var applied=service.Apply(owner,Request(candidate));
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        }
        static Definition RemoveIdentity(Definition definition){
            var removed=0;
            var files=definition.Source.Files.Select(file=>{
                var syntax=CSharpSyntaxTree.ParseText(file.Text).GetRoot();
                var fields=syntax.DescendantNodes().OfType<VariableDeclaratorSyntax>().SingleOrDefault(item=>
                    item.Identifier.ValueText=="__SqlTableRules"&&
                    item.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText=="Items");
                if(fields?.Initializer?.Value is not ArrayCreationExpressionSyntax {Initializer:{} rules}){return file;}
                var identity=Assert.Single(rules.Expressions.OfType<AnonymousObjectCreationExpressionSyntax>(),
                    item=>Field(item,"Kind") is LiteralExpressionSyntax {Token.Value:"Identity"});
                Assert.Equal(31,Assert.IsType<LiteralExpressionSyntax>(Field(identity,"IdentitySeed")).Token.Value);
                Assert.Equal(7,Assert.IsType<LiteralExpressionSyntax>(Field(identity,"IdentityIncrement")).Token.Value);
                removed++;
                return file with{Text=syntax.ReplaceNode(rules,rules.WithExpressions(rules.Expressions.Remove(identity))).ToFullString()};

                static ExpressionSyntax? Field(AnonymousObjectCreationExpressionSyntax rule,string name)=>
                    rule.Initializers.SingleOrDefault(item=>item.NameEquals?.Name.Identifier.ValueText==name)?.Expression;
            }).ToArray();
            Assert.Equal(1,removed);
            return definition with{Source=definition.Source with{Files=files}};
        }
    }

    [Fact]
    public async Task WriteModeDraftAndBothPublicationsPreserveAllRows(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manager-write-mode-"+Guid.NewGuid().ToString("N"));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store){UseSdkBuilds=true};
        var original=Designer.EmptyManagedDatabase("manager-write-mode","DbWriteMode");
        original=Designer.Apply(original,new("Items","",[new("Id","long",true),new("Amount","int",false)],[]));
        var initial=Save(original,0);
        Publish(initial);
        await service.CommitRowsAsync(owner,new("DbWriteMode",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=10,Amount=31})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=20,Amount=42}))]));
        await CheckPublished(1,false);

        var relation=Save(ChangeMode(true),1);
        Assert.True(Designer.Read(service.GetDraft(owner,original.Id).Definition,"Items").UsesRelation);
        await CheckPublished(1,false);
        Publish(relation);
        await CheckPublished(2,true);
        var editable=(await service.ReadRowsAsync(owner,new("DbWriteMode","Items"))).Rows;
        var first=Assert.Single(editable,row=>row.Key.GetProperty("id").GetInt64()==10);
        var second=Assert.Single(editable,row=>row.Key.GetProperty("id").GetInt64()==20);
        var relationWrite=await service.CommitRowsAsync(owner,new("DbWriteMode",2,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Replace,first.Key,first.Stamp,ManagementJson.Element(new{Id=10,Amount=31})),
            new("Items",TableRowChangeKind.Delete,second.Key,second.Stamp),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=20,Amount=45}))]));
        Assert.Equal(3,relationWrite.ChangedRows);
        await CheckPublished(2,true,45);

        var table=Save(ChangeMode(false),2);
        Assert.False(Designer.Read(service.GetDraft(owner,original.Id).Definition,"Items").UsesRelation);
        await CheckPublished(2,true,45);
        Publish(table);
        await CheckPublished(3,false,45);

        Definition ChangeMode(bool usesRelation){
            var published=service.GetDefinition(owner,original.Id).Definition with{Migration=null};
            return Designer.Apply(published,Designer.Read(published,"Items") with{UsesRelation=usesRelation});
        }
        long Save(Definition definition,long basis)=>service.SaveDraft(owner,new(definition,0,basis){DatabaseChange=basis==0?new(null):null}).Revision;
        void Publish(long revision){
            var preview=service.Preview(owner,new(original.Id,revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var applied=service.Apply(owner,new(original.Id,revision,preview.Token,Guid.NewGuid(),preview.RequiresBackup){BundleHash=preview.BundleHash});
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        }
        async Task CheckPublished(long version,bool usesRelation,int secondAmount=42){
            var published=service.GetDefinition(owner,original.Id);
            Assert.Equal(version,published.Version);
            Assert.Equal(usesRelation,Designer.Read(published.Definition,"Items").UsesRelation);
            var rows=(await service.ReadRowsAsync(owner,new("DbWriteMode","Items"))).Rows;
            Assert.Equal(new[]{(10L,31),(20L,secondAmount)},rows.Select(row=>(row.Values.GetProperty("id").GetInt64(),row.Values.GetProperty("amount").GetInt32())).Order());
        }
    }

    [Fact]
    public async Task InvalidRelationDraftKeepsThePublishedTableAndTriggerActive(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manager-trigger-mode-"+Guid.NewGuid().ToString("N"));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store){UseSdkBuilds=true};
        var original=Designer.EmptyManagedDatabase("manager-trigger-mode","DbTriggerMode");
        foreach(var table in new[]{"Items","AuditRows"}){
            original=Designer.Apply(original,new(table,"",[new("Id","long",true)],[]));
        }
        const string trigger="""
            namespace DbTriggerMode.TableRules{
                internal static partial class Items{
                    private static class AfterInsert{
                        public static void Record(DatabaseContainer db,global::Seamless.Database.RowChanges<Tables.Items> changes){
                            foreach(var row in changes.Inserted){
                                db.AuditRows.Insert(new Tables.AuditRows(new Keys.AuditRows(row.Id+100L*changes.Inserted.Count)));
                            }
                        }
                    }
                    private static class AfterUpdate{
                        public static void Record(DatabaseContainer db,global::Seamless.Database.RowChanges<Tables.Items> changes){
                            foreach(var row in changes.Deleted){db.AuditRows.Insert(new Tables.AuditRows(new Keys.AuditRows(300+row.Id)));}
                            foreach(var row in changes.Inserted){db.AuditRows.Insert(new Tables.AuditRows(new Keys.AuditRows(400+row.Id)));}
                        }
                    }
                    private static class AfterDelete{
                        public static void Record(DatabaseContainer db,global::Seamless.Database.RowChanges<Tables.Items> changes){
                            foreach(var row in changes.Deleted){db.AuditRows.Insert(new Tables.AuditRows(new Keys.AuditRows(500+row.Id)));}
                        }
                    }
                }
            }
            """;
        var file=Assert.Single(original.Source.Files);
        original=original with{Source=original.Source with{Files=[file with{Text=file.Text+trigger}]}};
        var first=service.SaveDraft(owner,new(original,0,0){DatabaseChange=new(null)});
        var preview=service.Preview(owner,new(original.Id,first.Revision));
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var applied=service.Apply(owner,Request(preview));
        Assert.True(applied.State==OperationState.Succeeded,applied.Error);

        var published=service.GetDefinition(owner,original.Id).Definition with{Migration=null};
        var changed=Designer.Apply(published,Designer.Read(published,"Items") with{UsesRelation=true});
        var draft=service.SaveDraft(owner,new(changed,0,1));
        var rejected=service.Preview(owner,new(original.Id,draft.Revision));
        Assert.False(rejected.CanApply);
        Assert.Contains(rejected.Diagnostics,item=>item.Severity=="Error"&&item.Message.Contains("DML トリガー",StringComparison.Ordinal));
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>service.Apply(owner,Request(rejected))).Code);
        var stored=service.GetDraft(owner,original.Id);
        Assert.True(Designer.Read(stored.Definition,"Items").UsesRelation);
        Assert.Contains(stored.Definition.Source.Files,item=>item.Text.Contains("private static class AfterInsert",StringComparison.Ordinal));

        var active=service.GetDefinition(owner,original.Id);
        Assert.Equal(1,active.Version);
        Assert.False(Designer.Read(active.Definition,"Items").UsesRelation);
        await service.CommitRowsAsync(owner,new("DbTriggerMode",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=50})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=51}))]));
        var rows=await service.ReadRowsAsync(owner,new("DbTriggerMode","AuditRows"));
        Assert.Equal(new[]{250L,251L},rows.Rows.Select(row=>row.Values.GetProperty("id").GetInt64()).Order());
        var error=await Assert.ThrowsAsync<ManagementException>(()=>service.CommitRowsAsync(owner,new("DbTriggerMode",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=52})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=50}))])));
        Assert.Equal("Constraint",error.Code);
        foreach(var (table,expected) in new[]{("Items",new[]{50L,51L}),("AuditRows",new[]{250L,251L})}){
            rows=await service.ReadRowsAsync(owner,new("DbTriggerMode",table));
            Assert.Equal(expected,rows.Rows.Select(row=>row.Values.GetProperty("id").GetInt64()).Order());
        }
        var items=(await service.ReadRowsAsync(owner,new("DbTriggerMode","Items"))).Rows;
        var update=Assert.Single(items,row=>row.Key.GetProperty("id").GetInt64()==50);
        var delete=Assert.Single(items,row=>row.Key.GetProperty("id").GetInt64()==51);
        await service.CommitRowsAsync(owner,new("DbTriggerMode",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Replace,update.Key,update.Stamp,ManagementJson.Element(new{Id=53})),
            new("Items",TableRowChangeKind.Delete,delete.Key,delete.Stamp)]));
        rows=await service.ReadRowsAsync(owner,new("DbTriggerMode","AuditRows"));
        Assert.Equal(new[]{250L,251L,350L,453L,551L},rows.Rows.Select(row=>row.Values.GetProperty("id").GetInt64()).Order());

        var restored=Designer.Apply(stored.Definition,Designer.Read(stored.Definition,"Items") with{UsesRelation=false});
        draft=service.SaveDraft(owner,new(restored,stored.Revision,1));
        var restoredPreview=service.Preview(owner,new(original.Id,draft.Revision));
        Assert.True(restoredPreview.CanApply,string.Join("\n",restoredPreview.Diagnostics.Select(item=>item.Message)));

        ApplyRequest Request(ChangePreview candidate)=>new(original.Id,candidate.DraftRevision,candidate.Token,Guid.NewGuid()){BundleHash=candidate.BundleHash};
    }

    [Fact]
    public void DeclaredTriggerStaysInAnInvalidRelationDraftAndCanBeRestored(){
        const string trigger=".After(global::Seamless.Database.TriggerEvent.Insert | global::Seamless.Database.TriggerEvent.Update,OrderTriggers.Audit)";
        var definition=Designer.EmptyManagedDatabase("schema-declared-trigger","DeclaredTrigger");
        definition=Designer.Apply(definition,new("Items","",[new("Id","long",true)],[]));
        var file=Assert.Single(definition.Source.Files);
        var source=file.Text.Replace("row.Key);","row.Key)"+trigger+";",StringComparison.Ordinal);
        Assert.Contains(trigger,source,StringComparison.Ordinal);
        const string handler="""
            namespace DeclaredTrigger;
            internal static class OrderTriggers{
                internal static void Audit(global::Seamless.Database.RowChanges<Tables.Items> changes){}
            }
            """;
        definition=definition with{Source=definition.Source with{Files=[file with{Text=source},new("Trigger.cs",handler)]}};
        using var authored=new RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(authored.Result.Diagnostics,static item=>item.Severity=="Error");

        var grouped=Assert.Single(Designer.ReadTableTriggers(definition,"Items"));
        Assert.Equal("Audit",grouped.Name);
        Assert.Equal(Seamless.Database.TriggerEvent.Insert|Seamless.Database.TriggerEvent.Update,grouped.Events);
        Assert.True(grouped.Enabled);
        var disabled=Designer.SetTableTriggerEnabled(definition,"Items",grouped,false);
        var disabledTrigger=Assert.Single(Designer.ReadTableTriggers(disabled,"Items"));
        Assert.Equal(grouped with{Enabled=false},disabledTrigger);
        Assert.Equal(handler,disabled.Source.Files.Single(item=>item.Path=="Trigger.cs").Text);
        Assert.Equal(definition.Migration,disabled.Migration);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>Designer.SetTableTriggerEnabled(disabled,"Items",grouped,true)).Code);
        using var disabledCompilation=new RuntimeCompiler().Compile(disabled.Source);
        Assert.DoesNotContain(disabledCompilation.Result.Diagnostics,static item=>item.Severity=="Error");
        var reenabled=Designer.SetTableTriggerEnabled(disabled,"Items",disabledTrigger,true);
        Assert.Equal(grouped,Assert.Single(Designer.ReadTableTriggers(reenabled,"Items")));

        var table=Designer.Read(definition,"Items");
        definition=Designer.Apply(definition,table with{Columns=[..table.Columns,new("Amount","int",false)]});
        Assert.Contains(definition.Source.Files,file=>file.Text.Contains(trigger,StringComparison.Ordinal));

        var relation=Designer.Apply(definition,Designer.Read(definition,"Items") with{UsesRelation=true});
        Assert.True(Designer.Read(relation,"Items").UsesRelation);
        Assert.Contains(relation.Source.Files,file=>file.Text.Contains(trigger,StringComparison.Ordinal));
        using var rejected=new RuntimeCompiler().Compile(relation.Source);
        Assert.Contains(rejected.Result.Diagnostics,static item=>item.Severity=="Error"&&item.Message.Contains("After",StringComparison.Ordinal));

        var restored=Designer.Apply(relation,Designer.Read(relation,"Items") with{UsesRelation=false});
        Assert.False(Designer.Read(restored,"Items").UsesRelation);
        Assert.Contains(restored.Source.Files,file=>file.Text.Contains(trigger,StringComparison.Ordinal));
        using var compiled=new RuntimeCompiler().Compile(restored.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,static item=>item.Severity=="Error");
    }

    [Fact]
    public async Task GroupedTriggerToggleTakesEffectOnlyAfterPublication(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manager-trigger-toggle-"+Guid.NewGuid().ToString("N"));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store){UseSdkBuilds=true};
        var original=Designer.EmptyManagedDatabase("manager-trigger-toggle","DbTriggerToggle");
        original=Designer.Apply(original,new("Items","",[new("Id","long",true),new("Amount","long",false)],[]));
        original=Designer.Apply(original,new("Audits","",[new("Id","long",true)],[]));
        var file=Assert.Single(original.Source.Files);
        var tableFactory="this.Table<global::DbTriggerToggle.Keys.Items,global::DbTriggerToggle.Tables.Items>";
        var declaration=tableFactory+"(row=>row.Key);";
        Assert.Contains(declaration,file.Text,StringComparison.Ordinal);
        var grouped=tableFactory+"(row=>row.Key).After(global::Seamless.Database.TriggerEvent.Insert|global::Seamless.Database.TriggerEvent.Update,AuditHandler.Record);";
        var text=file.Text.Replace(declaration,grouped,StringComparison.Ordinal);
        const string handler="""
            namespace DbTriggerToggle;
            internal static class AuditHandler{
                internal static void Record(DatabaseContainer db,global::Seamless.Database.RowChanges<Tables.Items> changes){
                    foreach(var row in changes.Inserted){
                        db.Audits.Insert(new Tables.Audits(new Keys.Audits(row.Amount)));
                    }
                }
            }
            """;
        original=original with{Source=original.Source with{Files=[file with{Text=text},new("AuditHandler.cs",handler)]}};
        Publish(service.SaveDraft(owner,new(original,0,0){DatabaseChange=new(null)}).Revision);
        await Write(1,1,10,11);
        var disabled=SaveToggle(1,false);
        Assert.True(Current());
        await Write(1,2,20,21);
        await CheckAudits(10,11,20,21);

        Publish(disabled);
        Assert.False(Current());
        await Write(2,3,30,31);
        await CheckAudits(10,11,20,21);

        var enabled=SaveToggle(2,true);
        Assert.False(Current());
        Publish(enabled);
        Assert.True(Current());
        await Write(3,4,40,41);
        await CheckAudits(10,11,20,21,40,41);

        bool Current()=>Assert.Single(Designer.ReadTableTriggers(service.GetDefinition(owner,original.Id).Definition,"Items")).Enabled;
        long SaveToggle(long version,bool enabled){
            var basis=service.GetDefinition(owner,original.Id).Definition with{Migration=null};
            var trigger=Assert.Single(Designer.ReadTableTriggers(basis,"Items"));
            var change=Designer.SetTableTriggerEnabled(basis,"Items",trigger,enabled);
            var revision=service.SaveDraft(owner,new(change,0,version)).Revision;
            Assert.Equal(enabled,Assert.Single(Designer.ReadTableTriggers(service.GetDraft(owner,original.Id).Definition,"Items")).Enabled);
            return revision;
        }
        void Publish(long revision){
            var preview=service.Preview(owner,new(original.Id,revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var applied=service.Apply(owner,new(original.Id,revision,preview.Token,Guid.NewGuid(),preview.RequiresBackup){BundleHash=preview.BundleHash});
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
        }
        async Task Write(long version,long id,long insertedAmount,long updatedAmount){
            await service.CommitRowsAsync(owner,new("DbTriggerToggle",version,Guid.NewGuid(),[
                new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Amount=insertedAmount}))]));
            var row=Assert.Single((await service.ReadRowsAsync(owner,new("DbTriggerToggle","Items"))).Rows,item=>item.Key.GetProperty("id").GetInt64()==id);
            await service.CommitRowsAsync(owner,new("DbTriggerToggle",version,Guid.NewGuid(),[
                new("Items",TableRowChangeKind.Replace,row.Key,row.Stamp,ManagementJson.Element(new{Id=id,Amount=updatedAmount}))]));
        }
        async Task CheckAudits(params long[] expected){
            var rows=(await service.ReadRowsAsync(owner,new("DbTriggerToggle","Audits"))).Rows;
            Assert.Equal(expected,rows.Select(row=>row.Values.GetProperty("id").GetInt64()).Order());
        }
    }

    [Fact]
    public void SuggestedColumnTypesCompileInRegularAndKeyColumns(){
        var definition=Designer.EmptyManagedDatabase("schema-column-types","ColumnTypes");
        var valueColumns=CSharpTypeCompletion.CommonTypes.Select((type,index)=>new ColumnDesign("Value"+index,type,false)).ToArray();
        definition=Designer.Apply(definition,new("Values","",[new("Id","int",true),..valueColumns],[]));
        definition=Designer.Apply(definition,new("OptionalValues","",[new("Id","int",true),..valueColumns.Select(column=>column with{Type=column.Type+"?"})],[]));
        for(var index=0;index<valueColumns.Length;index++){
            var type=valueColumns[index].Type;
            definition=Designer.Apply(definition,new("Key"+index,"",[new("Value",type,true)],[]));
        }
        definition=Designer.Apply(definition,new("MixedKey","",[new("Tenant","string",true),new("Id","long",true),new("Value","int?",false)],[]));
        using var compiled=new RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var read=Designer.Read(definition,"MixedKey");
        Assert.Equal(["Tenant","Id"],read.Columns.Where(column=>column.PrimaryKey).Select(column=>column.Name));
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.Apply(definition,new("MissingKey","",[new("Id","int",false)],[]))).Code);
        Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Designer.Apply(definition,new("NullableKey","",[new("Id","int?",true)],[]))).Code);
    }

    [Fact]
    public async Task ApplyPreservesRowsAcrossAddedColumnsAndDeletesOnlyConfirmedObjects(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"manager-transitions-"+Guid.NewGuid().ToString("N"));
        var owner=LocalOwnerIdentity.Capture().Account();
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new HostService(store){UseSdkBuilds=true};
        var original=Designer.EmptyManagedDatabase("manager-transition","DbTransitions");
        original=Designer.Apply(original,new("Items","",[new("Tenant","string",true),new("Id","long",true),new("Amount","int",false)],[]));
        original=Designer.Apply(original,new("Retired","",[new("Id","int",true)],[]));
        original=Designer.CreateStarterView(original,"Amounts","",type=>"return q.Items.Select(row=>new "+type+"(row.Amount));");
        original=Designer.ApplyQuery(original,new("CountItems","",DatabaseQueryKind.ScalarFunction,[],[],"int","return q.Items.Count();"));
        var initial=SaveAndValidate(original,0);
        Assert.Equal(OperationState.Succeeded,Apply(initial).State);
        await service.CommitRowsAsync(owner,new("DbTransitions",1,Guid.NewGuid(),[
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Tenant="A",Id=10,Amount=31})),
            new("Items",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Tenant="B",Id=10,Amount=42})),
            new("Retired",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=88}))]));
        var current=service.GetDefinition(owner,original.Id).Definition with{Migration=null};
        var table=Designer.Read(current,"Items");
        var added=Designer.Apply(current,table with{Columns=[..table.Columns,
            new("Memo","string?",false,Expression:"null"),new("Adjustment","decimal?",false,Expression:"row.Amount * 0.1m")]});
        added=Designer.Apply(added,new("NewTable","",[new("Id","Guid",true)],[]));
        var expansion=SaveAndValidate(added,1);
        Assert.Equal(OperationState.Succeeded,Apply(expansion).State);
        var rows=(await service.ReadRowsAsync(owner,new("DbTransitions","Items"))).Rows.Select(row=>row.Values).ToArray();
        Assert.Equal(new[]{31,42},rows.Select(row=>row.GetProperty("amount").GetInt32()).Order());
        Assert.All(rows,row=>Assert.Equal(System.Text.Json.JsonValueKind.Null,row.GetProperty("memo").ValueKind));
        Assert.Equal(new[]{3.1m,4.2m},rows.Select(row=>row.GetProperty("adjustment").GetDecimal()).Order());
        Assert.Empty((await service.ReadRowsAsync(owner,new("DbTransitions","NewTable"))).Rows);
        var plan=service.QueryPlans(owner,new(original.Id,"Amounts",2));
        Assert.False(plan.FromDraft);
        Assert.Contains(plan.Selection.Plans,item=>item.StandaloneView&&item.Nodes.Any(node=>node.Label=="Select"));
        var database=Assert.Single(service.Databases(owner).Items,item=>item.Name=="DbTransitions");
        var count=await service.ExecuteFunctionAsync(owner,new(
            new(FunctionOrigin.DatabaseMember,database.Id,original.Id,"CountItems"),[],ExpectedVersion:2));
        Assert.Equal(2,count.Value!.Value.GetInt32());

        var published=service.GetDefinition(owner,original.Id).Definition with{Migration=null};
        var removed=Designer.RemoveQuery(Designer.RemoveQuery(published,"Amounts"),"CountItems");
        removed=Designer.Remove(removed,"Retired");
        var changed=Designer.Read(removed,"Items");
        removed=Designer.Apply(removed,changed with{Columns=changed.Columns.Where(column=>column.Name!="Amount").ToArray()});
        var deletion=SaveAndValidate(removed,2);
        Assert.True(deletion.RequiresBackup);
        Assert.Equal("BackupRequired",Assert.Throws<ManagementException>(()=>Apply(deletion)).Code);
        Assert.Equal(2,service.GetDefinition(owner,original.Id).Version);
        Assert.Single((await service.ReadRowsAsync(owner,new("DbTransitions","Retired"))).Rows);
        var completed=Apply(deletion,true);
        Assert.True(completed.State==OperationState.Succeeded,completed.Error);
        var final=service.GetDefinition(owner,original.Id);
        Assert.Equal(3,final.Version);
        Assert.DoesNotContain("Retired",Designer.Tables(final.Definition));
        var remaining=(await service.ReadRowsAsync(owner,new("DbTransitions","Items"))).Rows.Select(row=>row.Values).ToArray();
        Assert.Equal(new[]{"A","B"},remaining.Select(row=>row.GetProperty("tenant").GetString()).Order());
        Assert.All(remaining,row=>Assert.False(row.TryGetProperty("amount",out _)));

        ChangePreview SaveAndValidate(Definition definition,long basis){
            var saved=service.SaveDraft(owner,new(definition,0,basis){DatabaseChange=basis==0?new(null):null});
            var preview=service.Preview(owner,new(definition.Id,saved.Revision));
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            return preview;
        }
        OperationInfo Apply(ChangePreview preview,bool confirm=false)=>
            service.Apply(owner,new(preview.Id,preview.DraftRevision,preview.Token,Guid.NewGuid(),confirm){BundleHash=preview.BundleHash});
    }
}

using System.Data.Common;
using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.MySql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>MySQL への書き出しを、実物の新しい DB で確かめる。作った DB は、試験の終わりに消す。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlExports(ITestOutputHelper output){
    private const string windows="Latin1_General_100_CI_AS";
    private static readonly MySqlDatabaseExporter exporter=new(static async (_,token)=>{
        var connection=MySqlServer.Administer();
        await connection.OpenAsync(token);
        return connection;
    });

    // ---- 表の文 ----
    private static ColumnCatalog Column(string name,string type,short size=0,byte precision=0,byte scale=0,bool nullable=false,string? preset=null,string? computed=null,string collation=windows)=>
        new(1,name,SqlServerTypeMapper.Map(type,nullable,size,precision,scale,collation:type.Contains("char",StringComparison.Ordinal)?collation:null),false,preset,computed){
            DefaultExpression=preset is null?null:SqlServerConstraintExpression.Parse(preset,check:false),ComputedExpression=computed is null?null:SqlServerConstraintExpression.ParseComputed(computed)};
    private static ColumnCatalog Number(string name,decimal seed=1,decimal step=1,decimal? last=null)=>Column(name,"int",4,10) with{IsIdentity=true,IdentitySeed=seed,IdentityIncrement=step,InitialIdentityValue=last};
    private static CheckConstraintCatalog Check(string name,string text,bool disabled=false)=>new(name,text,disabled){Expression=SqlServerConstraintExpression.Parse(text,check:true)};
    private static KeyColumnCatalog[] Keys(params string[] names)=>[..names.Select(static name=>new KeyColumnCatalog(name,false))];
    private static DatabaseCatalog Catalog(params TableCatalog[] tables)=>new("ExportSample",[new("dbo",tables)],windows);
    private static (MySqlSchemaScript Script,List<ExportFailure> Failures) Script(DatabaseCatalog catalog){
        var failures=new List<ExportFailure>();
        return (MySqlSchemaScript.Create(catalog,new(catalog,new("","",[],[])),failures),failures);
    }

    // SQL Server の決まりが付いた表。
    private static DatabaseCatalog Shop()=>Catalog(
        new TableCatalog("Customers",[Column("Id","nchar",10),Column("Name","nvarchar",80),Column("Mail","nvarchar",100,nullable:true),Column("Code","varchar",10,nullable:true)],new("PK_Customers",Keys("Id")),
            [new("UQ_Name",Keys("Name")),new("UQ_Mail",Keys("Mail","Code"))]){SecondaryIndexes=[new("IX_Code","Code")]},
        new TableCatalog("Orders",[Number("Id",last:41),Column("Customer","nchar",10,nullable:true),Column("Quantity","smallint",2,5,preset:"((1))"),Column("Price","money",8,19,4,preset:"((0))"),Column("Rate","real",4,24,preset:"(0.5)"),
                Column("Open","bit",1,1,preset:"((1))"),Column("Made","datetime",8,23,3,preset:"(getdate())"),Column("Seen","datetime2",8,27,7,preset:"(sysdatetime())"),Column("Mark","uniqueidentifier",16,preset:"(newid())"),
                Column("Note","nvarchar",40,nullable:true,preset:"(N'a\\b ''c''')"),Column("Before","int",4,10,nullable:true),Column("Doubled","smallint",2,5,nullable:true,computed:"([Quantity])")],
            new("PK_Orders",Keys("Id")),null,
            [new("FK_Customer","dbo","Customers",[("Customer","Id")],"SET_NULL","CASCADE"),new("FK_Before","dbo","Orders",[("Before","Id")],"NO_ACTION","NO_ACTION"),new("FK_Off","dbo","Orders",[("Quantity","Id")],"NO_ACTION","NO_ACTION"){IsDisabled=true}],
            [Check("CK_Quantity","([Quantity]>(0) AND [Price]>=(0))"),Check("CK_Note","([Note] IS NULL OR [Note]<>N'NONE' AND NOT [Note] LIKE N'x%')".Replace("NOT [Note] LIKE","[Note] NOT LIKE",StringComparison.Ordinal)),Check("CK_Off","([Quantity]<(0))",disabled:true)]));

    [Fact,Trait("Category","Unit")]public void TheScriptKeepsTheRulesOfSqlServer(){
        var (script,failures)=Script(Shop());
        output.WriteLine(string.Join("\n",[..script.Tables,..script.ForeignKeys,..script.Differences.Select(static item=>item.Code+" "+item.Difference),..failures.Select(static item=>item.ToString())]));
        Assert.Empty(failures);
        var customers=script.Tables[0];
        Assert.Contains("UNIQUE KEY `UQ_Name` (`Name`)",customers);
        Assert.Contains("UNIQUE KEY `seamless__unique_1` ((RTRIM(`Name`)))",customers);
        Assert.Contains("UNIQUE KEY `seamless__unique_2` ((IFNULL(RTRIM(`Mail`),_utf8mb4'')),(`Mail` IS NULL),(IFNULL(RTRIM(`Code`),_utf8mb4'')),(`Code` IS NULL))",customers);
        // char(n) は後ろの空白を持たないので、足さなくてよい。
        Assert.DoesNotContain("RTRIM(`Id`)",customers);
        Assert.EndsWith(" AUTO_INCREMENT=42",script.Tables[1]);
        Assert.Contains("CHECK ((`Quantity` < 0)) NOT ENFORCED",script.Tables[1]);
        Assert.Equal(["CHECK_LIKE","DISABLED_FOREIGN_KEY","SELF_REFERENCE"],script.Differences.Select(static item=>item.Code).Where(static code=>code!="MYSQL_TEXT_KEY").Order(StringComparer.Ordinal));
        Assert.Equal(["Code","Id","Mail","Name"],script.Differences.Where(static item=>item.Code=="MYSQL_TEXT_KEY").Select(static item=>item.Column).Order(StringComparer.Ordinal));
    }

    // 暗号化した列は、暗号のままの値しか読めないので、その表だけを断る。
    [Fact,Trait("Category","Unit")]public void TablesWithEncryptedColumnsAreRefused(){
        var (script,failures)=Script(Catalog(
            new TableCatalog("People",[Column("Id","int",4,10),Column("Secret","nvarchar",22,nullable:true)],null),
            new TableCatalog("Other",[Column("Id","int",4,10)],null)) with{
            ImportedSqlColumnEncryption=new([],[],[new("dbo","People","Secret","ColumnKey",1,"AEAD_AES_256_CBC_HMAC_SHA_256","nvarchar",22,0,0,windows,true)])});
        var failure=Assert.Single(failures);
        Assert.Equal("dbo.People",failure.Object);
        Assert.Contains("暗号化した列",failure.Reason);
        Assert.StartsWith("CREATE TABLE `Other` ",Assert.Single(script.Tables));
    }

    public static TheoryData<string,string> Refusals(){
        var result=new TheoryData<string,string>();
        foreach(var key in refused.Keys){result.Add(key,refused[key].Reason);}
        return result;
    }
    private static readonly Dictionary<string,(TableCatalog Table,string Reason)> refused=new(){
        ["型"]=(new("T",[Column("a","xml",-1)],null),"同じ動きをする型"),
        ["増える幅"]=(new("T",[Number("a",1,2)],new("PK",Keys("a"))),"1ずつ増えない"),
        ["負の番号"]=(new("T",[Number("a",-5)],new("PK",Keys("a"))),"0 以下"),
        ["番号の CHECK"]=(new("T",[Number("a")],new("PK",Keys("a")),null,null,[Check("CK","([a]>(0))")]),"番号の列を使う式"),
        ["今の時刻の CHECK"]=(new("T",[Column("a","datetime",8,23,3)],null,null,null,[Check("CK","([a]<getdate())")]),"読むたびに変わる"),
        ["長い式の計算列"]=(new("T",[Column("a","decimal",17,38,10),Column("b","decimal",17,38,6,computed:"("+string.Join("*",Enumerable.Repeat("[a]",12))+")")],null),"長くなりすぎます"),
        ["長いキー"]=(new("T",[Column("a","nvarchar",1600)],new("PK",Keys("a"))),"キーの長さ"),
        ["長さの無いキー"]=(new("T",[Column("a","nvarchar",-1)],new("PK",Keys("a"))),"長さの決まっていない列"),
        ["長い行"]=(new("T",[..Enumerable.Range(0,5).Select(static index=>Column("a"+index,"nvarchar",8000))],null),"1行の列の長さ"),
        ["バイト列のキー"]=(new("T",[Column("a","varbinary",10)],new("PK",Keys("a"))),"後ろの 0"),
        ["大文字だけの違い"]=(new("T",[Column("a","int",4,10),Column("A","int",4,10)],null),"大文字と小文字だけが違う"),
        ["既定値へ戻す外部キー"]=(new("T",[Column("a","int",4,10),Column("b","int",4,10)],new("PK",Keys("a")),null,[new("FK","dbo","T",[("b","a")],"SET_DEFAULT","NO_ACTION")]),"SET DEFAULT"),
        ["無い参照先"]=(new("T",[Column("a","int",4,10)],null,null,[new("FK","dbo","Gone",[("a","a")],"NO_ACTION","NO_ACTION")]),"参照先の表"),
        ["書き換わる列の CHECK"]=(new("T",[Column("a","int",4,10),Column("b","int",4,10,nullable:true)],new("PK",Keys("a")),null,[new("FK","dbo","T",[("b","a")],"SET_NULL","NO_ACTION")],[Check("CK","([b]>(0))")]),"自動で書き換える列"),
        ["長い名前"]=(new(new string('t',65),[Column("a","int",4,10)],null),"64文字"),
        ["補助の名前"]=(new("seamless__t",[Column("a","int",4,10)],null),"補助の関数")
    };
    [Theory,Trait("Category","Unit"),MemberData(nameof(Refusals))]
    public void WhatCannotBeTheSameIsRefusedWithAReason(string name,string reason){
        var (script,failures)=Script(Catalog(refused[name].Table));
        Assert.Contains(reason,Assert.Single(failures).Reason);
        Assert.Empty(script.Tables);
    }

    // ---- トリガー ----
    private static TriggerCatalog Trigger(string table,string name,string text,bool disabled=false){
        var instead=text.StartsWith("INSTEAD",StringComparison.Ordinal);
        var sql="CREATE TRIGGER [dbo].["+name+"] ON [dbo].["+table+"] "+text;
        return new(name,sql,instead,disabled){Program=disabled?null:SqlServerTriggerProgram.Parse("dbo",table,name,instead,sql)??throw new InvalidDataException("読めないトリガー "+text)};
    }
    // 書き換える表 Source、書き込み先の Log(番号あり)・Kept(1行ずつ対応)・Head(合計を持つ親)。
    private static DatabaseCatalog Watched(string[] own,Func<TableCatalog,TableCatalog>? change=null){
        var source=new TableCatalog("Source",[Column("Id","int",4,10),Column("Parent","int",4,10),Column("Amount","int",4,10),Column("Note","nvarchar",20,nullable:true),Column("Must","int",4,10),Column("Ruled","int",4,10,nullable:true),Column("Changed","datetime",8,23,3,nullable:true)],
            new("PK_Source",Keys("Id")),checkConstraints:[Check("CK_Ruled","([Ruled]>(0))")]){Triggers=[..own.Select(static (text,index)=>Trigger("Source","T"+index,text,text.Length==0))]};
        var log=new TableCatalog("Log",[Number("No"),Column("Source","int",4,10),Column("Note","nvarchar",20,nullable:true)],new("PK_Log",Keys("No")));
        var kept=new TableCatalog("Kept",[Column("Id","int",4,10),Column("N","int",4,10),Column("Copy","int",4,10)],new("PK_Kept",Keys("Id")));
        var head=new TableCatalog("Head",[Column("Id","int",4,10),Column("Total","int",4,10,nullable:true)],new("PK_Head",Keys("Id")));
        return Catalog([..new[]{source,log,kept,head}.Select(table=>change?.Invoke(table)??table)]);
    }
    private static (MySqlExportTriggers Triggers,List<ExportFailure> Failures) Triggers(string[] own,Func<TableCatalog,TableCatalog>? change=null){
        var catalog=Watched(own,change);
        var failures=new List<ExportFailure>();
        return(new(catalog,new(catalog,new("","",[],[])),catalog.Schemas.Single().Tables.Select(static table=>("dbo",table.Name)).ToHashSet(),new global::System.Collections.Generic.HashSet<(string,string)>(),failures),failures);
    }
    private const string note="INSERT INTO [dbo].[Log]([Source],[Note]) SELECT inserted.[Id],inserted.[Note] FROM inserted; ";
    private const string total="UPDATE [dbo].[Head] SET [Total]=(SELECT SUM(s.[Amount]) FROM [dbo].[Source] s WHERE s.[Parent]=[dbo].[Head].[Id]) WHERE [dbo].[Head].[Id] IN (SELECT inserted.[Parent] FROM inserted); ";
    private static readonly Dictionary<string,(string Reason,string[] Triggers)> refusedTriggers=new(){
        ["更新した列を調べる"]=("元と同じ値を書く UPDATE",["AFTER UPDATE AS BEGIN IF UPDATE([Amount]) BEGIN "+note+"END; END"]),
        ["代わりに動く"]=("INSTEAD OF",["INSTEAD OF INSERT AS BEGIN "+note+"END"]),
        ["ほかの行を読む"]=("ほかの行を読んでいます",["AFTER UPDATE AS BEGIN INSERT INTO [dbo].[Log]([Source]) SELECT s.[Id] FROM inserted INNER JOIN [dbo].[Source] s ON s.[Parent]=inserted.[Parent]; END"]),
        ["条件で絞った合計"]=("ほかの行を読んでいます",["AFTER INSERT AS BEGIN "+total.Replace("FROM inserted)","FROM inserted WHERE inserted.[Amount]>0)",StringComparison.Ordinal)+"END"]),
        ["自分の表へ足す"]=("エラー 1442",["AFTER DELETE AS BEGIN INSERT INTO [dbo].[Source]([Id],[Parent],[Amount],[Must]) SELECT deleted.[Id]+1000,1,1,1 FROM deleted; END"]),
        ["自分の表のほかの行"]=("ほかの行も書き換える",["AFTER UPDATE AS BEGIN UPDATE [dbo].[Source] SET [Note]=N'x' FROM inserted WHERE [dbo].[Source].[Parent]=inserted.[Parent]; END"]),
        ["何度も足す"]=("変わった行の数だけ足します",["AFTER INSERT AS BEGIN UPDATE [dbo].[Head] SET [Total]=[dbo].[Head].[Total]+1 WHERE [dbo].[Head].[Id] IN (SELECT inserted.[Parent] FROM inserted); END"]),
        ["どの行の値か"]=("どの行の値になるか",["AFTER INSERT AS BEGIN UPDATE [dbo].[Head] SET [Total]=inserted.[Amount] FROM inserted WHERE [dbo].[Head].[Id]=inserted.[Parent]; END"]),
        ["キーを書き換える"]=("キーの列",["AFTER INSERT AS BEGIN UPDATE [dbo].[Kept] SET [Id]=[dbo].[Kept].[Id]+1 WHERE [dbo].[Kept].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
        ["FROM の中の同じ表"]=("FROM でもう一度",["AFTER INSERT AS BEGIN UPDATE [dbo].[Kept] SET [N]=1 FROM inserted INNER JOIN [dbo].[Kept] k ON k.[Id]=inserted.[Id] WHERE k.[N]=0; END"]),
        ["代入どうし"]=("左から順に",["AFTER INSERT AS BEGIN UPDATE [dbo].[Kept] SET [N]=1,[Copy]=[dbo].[Kept].[N] WHERE [dbo].[Kept].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
        ["番号の順"]=("付く番号が変わります",["AFTER INSERT AS BEGIN "+note+"END","AFTER INSERT AS BEGIN "+note+"END"]),
        ["読む前の書き込み"]=("読む値が変わります",["AFTER INSERT AS BEGIN "+note+"UPDATE [dbo].[Kept] SET [N]=(SELECT COUNT(*) FROM [dbo].[Log]) WHERE [dbo].[Kept].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
        ["CHECK のある列"]=("決まりに合うか",["AFTER UPDATE AS BEGIN UPDATE [dbo].[Source] SET [Ruled]=1 WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
        ["書き忘れの通る列"]=("値を書き忘れた INSERT",["AFTER INSERT AS BEGIN UPDATE [dbo].[Source] SET [Must]=1 WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
        ["もう一度動く"]=("もう一度動きます",["AFTER UPDATE AS BEGIN UPDATE [dbo].[Source] SET [Changed]=GETDATE() WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END","AFTER UPDATE AS BEGIN "+note+"END"]),
        ["直した後を読む"]=("直した後の値",["AFTER UPDATE AS BEGIN "+note+"UPDATE [dbo].[Source] SET [Note]=N'x' WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),
    };
    public static TheoryData<string> RefusedTriggers(){
        var data=new TheoryData<string>();
        foreach(var name in refusedTriggers.Keys){data.Add(name);}
        return data;
    }
    /// <summary>1行ずつ動かすと結果が変わるトリガーは、理由を付けて断る。</summary>
    [Theory,MemberData(nameof(RefusedTriggers)),Trait("Category","Unit")]public void TriggersWithoutTheSameBehaviourAreRefused(string name){
        var (reason,own)=refusedTriggers[name];
        var (triggers,failures)=Triggers(own);
        output.WriteLine(string.Join("\n",failures.Select(static failure=>failure.ToString()).Concat(triggers.Statements)));
        Assert.All(failures,static failure=>Assert.Equal("dbo.Source",failure.Object));
        Assert.Contains(failures,failure=>failure.Reason.Contains(reason,StringComparison.Ordinal));
        Assert.Empty(triggers.Statements);
    }
    [Fact,Trait("Category","Unit")]public void TriggersBecomeRowByRow(){
        var (triggers,failures)=Triggers(["AFTER INSERT, UPDATE AS BEGIN "+note+total+"UPDATE [dbo].[Source] SET [Changed]=GETDATE() WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END",""]);
        output.WriteLine(string.Join("\n",failures.Select(static failure=>failure.ToString()).Concat(triggers.Statements).Concat(triggers.Differences.Select(static item=>item.Code+" "+item.Difference))));
        Assert.Empty(failures);
        Assert.Equal(["CREATE TRIGGER `T0_insert_before` BEFORE INSERT","CREATE TRIGGER `T0_insert` AFTER INSERT","CREATE TRIGGER `T0_update_before` BEFORE UPDATE","CREATE TRIGGER `T0_update` AFTER UPDATE"],triggers.Statements.Select(static text=>text[..text.IndexOf(" ON ",StringComparison.Ordinal)]));
        Assert.Equal(["MYSQL_DISABLED_TRIGGER","MYSQL_TRIGGER_KEPT_COLUMN","MYSQL_TRIGGER_ROLLBACK","MYSQL_TRIGGER_USED_TABLE"],triggers.Differences.Select(static item=>item.Code).Order(StringComparer.Ordinal));
        // 親と一緒に消える行では、MySQL のトリガーが動かない。
        var (_,cascade)=Triggers(["AFTER DELETE AS BEGIN INSERT INTO [dbo].[Log]([Source]) SELECT deleted.[Id] FROM deleted; END"],static table=>table.Name!="Source"?table:
            table with{ForeignKeys=[new("FK_Head","dbo","Head",[("Parent","Id")],"CASCADE","NO_ACTION")]});
        Assert.Contains("FK_Head",Assert.Single(cascade).Reason,StringComparison.Ordinal);
        // 書き込み先のトリガーが、元の表へ戻る。
        var (_,back)=Triggers(["AFTER INSERT AS BEGIN UPDATE [dbo].[Kept] SET [N]=1 WHERE [dbo].[Kept].[Id] IN (SELECT inserted.[Id] FROM inserted); END"],static table=>table.Name!="Kept"?table:
            table with{Triggers=[Trigger("Kept","Back","AFTER UPDATE AS BEGIN UPDATE [dbo].[Source] SET [Amount]=1 WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END")]});
        Assert.Contains(back,static failure=>failure.Reason.Contains("元の文が書いている",StringComparison.Ordinal));
    }

    /// <summary>行を入れ終わってからトリガーを作ること。作れなかったときは、DB を残さないこと。SQL のファイルから作っても同じこと。</summary>
    [MySqlFact]public async Task TriggersAreCreatedAfterTheRows(){
        var rows=new Dictionary<string,Dictionary<string,object?>[]>{["Source"]=[..Enumerable.Range(1,3).Select(static id=>Row(("Id",id),("Parent",1),("Amount",id),("Note",null),("Must",0),("Ruled",null),("Changed",null)))],["Head"]=[Row(("Id",1),("Total",null))]};
        using var sample=new Sample(Watched(["AFTER INSERT, UPDATE AS BEGIN INSERT INTO [dbo].[Log]([Source]) SELECT inserted.[Id] FROM inserted; "+total+"UPDATE [dbo].[Source] SET [Note]=N'x' WHERE [dbo].[Source].[Id] IN (SELECT inserted.[Id] FROM inserted); END"]),tables=>new Rows(tables,rows));
        var before=await Databases();
        // 先に同じ名前のトリガーを作っておくと、書き出しの最後で失敗する。
        var failing=NewName();
        // 作りかけの DB は書き出しが消すので、ここでは片付けない。
        var other=new MySqlServer(failing);
        var refused=await Fails<InvalidDataException>(Export(exporter,sample.Database,sample.Catalog,Options(failing),null,()=>Run(other,"CREATE TRIGGER T0_update AFTER DELETE ON Head FOR EACH ROW SET @x=1").GetAwaiter().GetResult(),default));
        output.WriteLine(refused.Message+" "+refused.InnerException?.Message);
        Assert.Contains("Trigger already exists",refused.InnerException!.Message);
        using(var stop=new CancellationTokenSource()){await Fails<OperationCanceledException>(Export(exporter,sample.Database,sample.Catalog,Options(NewName()),null,stop.Cancel,stop.Token));}
        Assert.Equal(before,await Databases());

        var (direct,scripted)=(NewName(),NewName());
        await using var first=new MySqlServer(direct);
        await using var second=new MySqlServer(scripted);
        await Export(exporter,sample.Database,sample.Catalog,Options(direct),null,null,default);
        var file=Path.Combine(Path.GetTempPath(),scripted+".sql");
        try{
            await WriteScript(sample.Database,sample.Catalog,file,Options(scripted),null,null,default);
            await MySqlServer.RunFile(file);
        }finally{File.Delete(file);}
        foreach(var server in new[]{first,second}){
            await using var connection=server.Connect();
            await connection.OpenAsync();
            Assert.Equal(["T0_insert","T0_insert_before","T0_update","T0_update_before"],await Texts(connection,"SELECT TRIGGER_NAME AS n FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE() ORDER BY n"));
            Assert.Equal(["0|NULL|0"],await Texts(connection,"SELECT (SELECT COUNT(*) FROM Log) AS a,(SELECT Total FROM Head) AS b,(SELECT COUNT(Note) FROM Source) AS c"));
            await Run(server,"UPDATE Source SET Amount=Amount*10 WHERE Id<3");
            Assert.Equal(["2|33|2"],await Texts(connection,"SELECT (SELECT COUNT(*) FROM Log) AS a,(SELECT Total FROM Head) AS b,(SELECT COUNT(Note) FROM Source) AS c"));
        }

        static async Task Run(MySqlServer server,string sql){
            await using var connection=server.Connect();
            await connection.OpenAsync();
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    // ---- 書き出しの全体 ----
    /// <summary>目録から C# の DB を作り、行を入れて、書き出しに渡せる形にする。</summary>
    private sealed class Sample:IDisposable{
        private readonly AssemblyLoadContext context=new(nameof(MySqlExports),isCollectible:true);
        internal DatabaseContainer Database{get;}
        internal SeamlessCatalog Catalog{get;}
        internal Sample(DatabaseCatalog catalog,Func<IReadOnlyList<GeneratedTableBinding>,IDatabaseImportSource>? source){
            var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
            var type=TranslatedViewImport.Compile(this.context,generated).GetType(generated.TypeFullName,true)!;
            // 長い文字とバイト列の行が、1つのページに入る大きさにする。
            this.Database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,PageSize=1<<20,SegmentSize=1<<22,MemorySize=1<<24}])!;
            // 定義だけを書き出すときは、行を入れない。
            if(source is null){
                this.Catalog=SeamlessCatalogReader.Read(type);
                return;
            }
            var rows=source(generated.Tables);
            // 取り込み元の接続が開いたままだと、試験の後で DB を消せない。
            try{_=GeneratedDatabaseLoader.Load(this.Database,generated.Tables,rows);}finally{(rows as IDisposable)?.Dispose();}
            this.Catalog=SeamlessCatalogReader.Read(this.Database);
        }
        public void Dispose(){
            this.Database.Dispose();
            this.context.Unload();
        }
    }
    private sealed class Rows(IReadOnlyList<GeneratedTableBinding> tables,Dictionary<string,Dictionary<string,object?>[]> values):IDatabaseImportSource{
        public IEnumerable<TRecord> ReadTable<TRecord>(global::Seamless.Database.System.Keys.DatabaseObject key){
            var shape=GeneratedRecordShape.TryCreate(typeof(TRecord))!;
            var table=tables.Single(table=>table.ObjectName==key.Name);
            // C# の名前は、列の名前と違うことがある。
            var names=table.Columns.ToDictionary(static column=>column.PropertyName,static column=>column.SourceName);
            foreach(var row in values.GetValueOrDefault(table.SourceTable)??[]){
                Assert.Empty(row.Keys.Except(names.Values));
                yield return (TRecord)shape.Create(name=>row.GetValueOrDefault(names[name]) is{} value?Seamless.Database.SqlRowValues.Convert(value,typeof(TRecord).GetProperty(name)!.PropertyType):null);
            }
        }
    }
    private static Dictionary<string,object?> Row(params (string Name,object? Value)[] values)=>values.ToDictionary(static pair=>pair.Name,static pair=>pair.Value);
    private static readonly DateTime noon=new(2024,2,29,12,30,15);
    private static Dictionary<string,Dictionary<string,object?>[]> ShopRows()=>new(){
        ["Customers"]=[Row(("Id","A    "),("Name","日本 '\\"),("Mail",null),("Code","x")),Row(("Id","B    "),("Name","second"),("Mail","b"),("Code",null))],
        ["Orders"]=[
            Row(("Id",3),("Customer","A    "),("Quantity",(short)2),("Price",1.25m),("Rate",0.1f),("Open",true),("Made",noon.AddMilliseconds(3)),("Seen",noon.AddTicks(1234560)),("Mark",Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")),("Note","😀"),("Before",7)),
            Row(("Id",7),("Customer",null),("Quantity",(short)1),("Price",922337203685477.5807m),("Rate",float.MaxValue),("Open",false),("Made",noon),("Seen",DateTime.MinValue),("Mark",Guid.Empty),("Note",null),("Before",null))]
    };
    private static DatabaseExportOptions Options(string name)=>new("",name);
    // SDB010 は、利用者のコードが DB を外部の処理へ渡すのを止める規則。書き出しの部品は、DB を受け取るのが仕事。
#pragma warning disable SDB010
    private static DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token)=>
        exporter.Prepare(catalog,options,database,failures,token);
    private static Task<IReadOnlyDictionary<string,long>> Export(MySqlDatabaseExporter target,DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>target.ExportAsync(database,catalog,options,progress,finalizing,token);
    private static Task WriteScript(DatabaseContainer database,SeamlessCatalog catalog,string file,DatabaseExportOptions options,IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>
        exporter.WriteScriptAsync(database,catalog,file,options,progress,finalizing,token);
#pragma warning restore SDB010
    private static async Task<T> Fails<T>(Task work) where T:Exception=>await Assert.ThrowsAnyAsync<T>(()=>work);
    private static string NewName()=>"seamless_export_"+Guid.NewGuid().ToString("N");
    private static async Task<string[]> Databases(){
        await using var connection=MySqlServer.Administer();
        await connection.OpenAsync();
        return await Texts(connection,"SELECT schema_name AS n FROM information_schema.schemata WHERE schema_name LIKE 'seamless\\_export\\_%' ORDER BY schema_name");
    }
    private static async Task<string[]> Texts(DbConnection connection,string sql){
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        await using var reader=await command.ExecuteReaderAsync();
        var result=new List<string>();
        while(await reader.ReadAsync()){
            result.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>reader.GetValue(index) switch{DBNull=>"NULL",byte[] bytes=>Convert.ToHexString(bytes),IFormattable value=>value.ToString(null,global::System.Globalization.CultureInfo.InvariantCulture),var value=>value.ToString()})));
        }
        return [..result];
    }

    /// <summary>行が同じまま入り、入れた後も、SQL Server と同じ行を断ること。</summary>
    [MySqlFact]public async Task TheExportedDatabaseBehavesLikeSqlServer(){
        using var sample=new Sample(Shop(),static tables=>new Rows(tables,ShopRows()));
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.Empty(failures);
        Assert.Contains(plan.Differences,static item=>item.Code=="SELF_REFERENCE");
        var counts=await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var server=new MySqlServer(name);
        Assert.Equal(new Dictionary<string,long>{["dbo.Customers"]=2,["dbo.Orders"]=2},counts);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        // C# の DB は、元が char(n) だったことを持たない。後ろの空白も値として届く。
        Assert.Equal(["A    |日本 '\\|NULL|x","B    |second|b|NULL"],await Texts(connection,"SELECT * FROM Customers ORDER BY Id LIMIT 9"));
        Assert.Equal(["3|A    |2|1.2500|0.10000000149011612|1|02/29/2024 12:30:15|3000|02/29/2024 12:30:15|123456|33221100554477668899AABBCCDDEEFF|😀|7|2","7|NULL|1|922337203685477.5807|3.4028234663852886E+38|0|02/29/2024 12:30:15|0|01/01/0001 00:00:00|0|00000000000000000000000000000000|NULL|NULL|1"],
            await Texts(connection,"SELECT Id,Customer,Quantity,Price,Rate*1e0 AS r,Open+0 AS o,Made,MICROSECOND(Made) AS m,Seen,MICROSECOND(Seen) AS s,Mark,Note,`Before`,Doubled FROM Orders ORDER BY Id LIMIT 9"));

        // どの文も、SQL Server では通るか、同じ種類の決まりで断られる。
        await Accepts("INSERT INTO Customers VALUES('C','third','b','x')");
        await Refuses("INSERT INTO Customers VALUES('D','second  ','d','d')","Duplicate entry");
        await Refuses("INSERT INTO Customers VALUES('D','SECOND','d','d')","Duplicate entry");
        await Refuses("INSERT INTO Customers VALUES('D','fourth',NULL,'x  ')","Duplicate entry");
        await Refuses("INSERT INTO Customers VALUES('D','fourth','B',NULL)","Duplicate entry");
        await Accepts("INSERT INTO Customers VALUES('D','fourth',NULL,NULL)");
        await Refuses("INSERT INTO Customers VALUES('E','fifth',NULL,NULL)","Duplicate entry");
        await Refuses("INSERT INTO Customers VALUES('a','fifth','e','e')","Duplicate entry");
        // C# の DB は、番号がどこまで進んだかを書き出しに渡さない。入れた行の後ろから始まる。
        await Accepts("INSERT INTO Orders(Customer) VALUES('C')");
        Assert.Equal(["8|1|0.0000|0.5|1|a\\b 'c'|1|1|1|1"],await Texts(connection,
            "SELECT Id,Quantity,Price,Rate,Open+0 AS o,Note,ABS(TIMESTAMPDIFF(SECOND,Made,NOW()))<60 AS near,MICROSECOND(Made) MOD 10000 IN(0,3000,7000) AS grid,ABS(TIMESTAMPDIFF(SECOND,Seen,NOW()))<60 AS seen,SUBSTR(HEX(Mark),15,1)='4' AND SUBSTR(HEX(Mark),17,1) IN('8','9','A','B') AS made FROM Orders WHERE Id=8"));
        await Refuses("INSERT INTO Orders(Quantity) VALUES(0)","Check constraint");
        await Refuses("INSERT INTO Orders(Note) VALUES('none')","Check constraint");
        await Refuses("INSERT INTO Orders(Note) VALUES('Xyz')","Check constraint");
        // 探す文字のすぐ後ろに、別の文字で付けた記号がある値だけは、多めに断る。
        await Refuses("INSERT INTO Orders(Note) VALUES('ax\u0301')","Check constraint");
        await Accepts("UPDATE Orders SET Note='e\u0301x か\u3099' WHERE Id=3");
        await Refuses("INSERT INTO Orders(Customer) VALUES('zz')","Cannot add or update a child row");
        await Refuses("DELETE FROM Orders WHERE Id=7","Cannot delete or update a parent row");
        await Accepts("UPDATE Customers SET Id='Z' WHERE Id='C'");
        await Accepts("DELETE FROM Customers WHERE Id='A    '");
        Assert.Equal(["3|NULL","7|NULL","8|Z"],await Texts(connection,"SELECT Id,Customer FROM Orders ORDER BY Id LIMIT 9"));

        async Task Accepts(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
        // 番号は、つなぐ部品によって文に入らないので、MySQL の理由の言葉で見分ける。
        async Task Refuses(string sql,string reason)=>Assert.Contains(reason,(await Assert.ThrowsAnyAsync<DbException>(()=>Accepts(sql))).Message);
    }

    /// <summary>書けない既定値は、それだけを外して、列ごとに知らせること。</summary>
    [Fact,Trait("Category","Unit")]public void DefaultsThatMySqlCannotKeepAreReported(){
        var (script,failures)=Script(Catalog(new TableCatalog("T",[Column("Range","tinyint",1,3,preset:"((300))"),Column("Long","nvarchar",4,nullable:true,preset:"(N'abc')"),
            Column("Unread","int",4,10,preset:"([dbo].[f]())") with{DefaultExpression=null},Column("Kept","int",4,10,preset:"((7))")],null)));
        Assert.Empty(failures);
        foreach(var item in script.Differences){output.WriteLine(item.Column+" "+item.Difference);}
        Assert.Contains("`Kept` int NOT NULL DEFAULT (7)",Assert.Single(script.Tables),StringComparison.Ordinal);
        Assert.Equal(1,script.Tables[0].Split(" DEFAULT (").Length-1);
        foreach(var (column,value,reason,result) in new[]{("Range","((300))","範囲に入りません","エラーになります"),("Long","(N'abc')","そのまま入りません","NULL が入ります"),("Unread","([dbo].[f]())","読み取れません","エラーになります")}){
            var issue=Assert.Single(script.Differences,item=>item.Column==column);
            Assert.Equal(("MYSQL_DEFAULT",CompatibilityObjectKind.Column,"T"),(issue.Code,issue.Kind,issue.Name));
            Assert.Contains(value,issue.Difference,StringComparison.Ordinal);
            Assert.Contains(reason,issue.Difference,StringComparison.Ordinal);
            Assert.Contains(result,issue.Difference,StringComparison.Ordinal);
        }
        Assert.Equal(3,script.Differences.Count);
    }
    /// <summary>書けない既定値のある表も、行と外部キーと、書ける既定値が残ること。</summary>
    [MySqlFact]public async Task TablesKeepTheirRowsWithoutTheLostDefaults(){
        var dated=new TableCatalog("Dated",[Column("Id","int",4,10),Column("Swapped","datetime",8,23,3,preset:"('01/02/2026')"),Column("Named","datetime2",8,27,7,nullable:true,preset:"('Jan 2 2026')"),Column("Kept","int",4,10,preset:"((7))")],new("PK_Dated",Keys("Id")));
        var child=new TableCatalog("Child",[Column("Id","int",4,10),Column("Item","int",4,10)],new("PK_Child",Keys("Id")),null,[new("FK_Child","dbo","Dated",[("Item","Id")],"NO_ACTION","NO_ACTION")]);
        using var sample=new Sample(Catalog(dated,child),static tables=>new Rows(tables,new(){["Dated"]=[Row(("Id",1),("Swapped",noon),("Named",noon),("Kept",3))],["Child"]=[Row(("Id",1),("Item",1))]}));
        var name=NewName();
        var failures=new List<ExportFailure>();
        var plan=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.Empty(failures);
        var lost=plan.Differences.Where(static item=>item.Code=="MYSQL_DEFAULT").ToArray();
        foreach(var item in lost){output.WriteLine(item.Column+" "+item.Difference);}
        Assert.Equal(["Swapped","Named"],lost.Select(static item=>item.Column));
        Assert.All(lost,static item=>Assert.Contains("2026",item.Difference,StringComparison.Ordinal));
        await using var server=new MySqlServer(name);
        await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        Assert.Equal(["1|02/29/2024 12:30:15|02/29/2024 12:30:15|3"],await Texts(connection,"SELECT * FROM Dated LIMIT 9"));
        Assert.Contains("doesn't have a default value",await Run("INSERT INTO Dated(Id) VALUES(2)"));
        Assert.Equal("",await Run("INSERT INTO Dated(Id,Swapped) VALUES(2,'2026-01-02')"));
        Assert.Equal(["7|NULL"],await Texts(connection,"SELECT Kept,Named FROM Dated WHERE Id=2"));
        Assert.Equal("",await Run("INSERT INTO Child VALUES(2,2)"));
        Assert.Contains("Cannot add or update a child row",await Run("INSERT INTO Child VALUES(3,9)"));

        async Task<string> Run(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            try{
                await command.ExecuteNonQueryAsync();
                return "";
            }catch(DbException error){return error.Message;}
        }
    }
    /// <summary>既定値を外した列を省く INSERT のあるトリガーは断り、値を書く物は書くこと。</summary>
    [Theory,Trait("Category","Unit"),InlineData("[Source]",false),InlineData("[Source],[Note]",true)]
    public void TriggersThatNeedALostDefaultAreRefused(string columns,bool kept){
        var values=columns.Replace("[Source]","inserted.[Id]",StringComparison.Ordinal).Replace("[Note]","inserted.[Note]",StringComparison.Ordinal);
        var (triggers,failures)=Triggers(["AFTER INSERT AS BEGIN INSERT INTO [dbo].[Log]("+columns+") SELECT "+values+" FROM inserted; END"],static table=>table.Name!="Log"?table:
            table with{Columns=[..table.Columns.Select(static column=>column.Name!="Note"?column:Column("Note","nvarchar",4,nullable:true,preset:"(N'abc')"))]});
        Assert.Equal(kept,failures.Count==0);
        Assert.Equal(kept,triggers.Statements.Count!=0);
        if(!kept){Assert.Contains("INSERT で Note にも値を書く",Assert.Single(failures).Reason,StringComparison.Ordinal);}
    }

    /// <summary>必ず値の要る列は、既定値があれば書く前に直せる。既定値を外したときは、無いときと同じく断ること。</summary>
    [Theory,Trait("Category","Unit"),InlineData("((7))",true),InlineData("((99999999999))",false)]
    public void TriggersThatFillALostDefaultAreRefused(string preset,bool kept){
        var (triggers,failures)=Triggers([refusedTriggers["書き忘れの通る列"].Triggers[0]],table=>table.Name!="Source"?table:
            table with{Columns=[..table.Columns.Select(column=>column.Name!="Must"?column:Column("Must","int",4,10,preset:preset))]});
        Assert.Equal(kept,failures.Count==0);
        Assert.Equal(kept,triggers.Statements.Count!=0);
        if(!kept){Assert.Contains("値を書き忘れた INSERT",Assert.Single(failures).Reason,StringComparison.Ordinal);}
    }

    // MySQL から取り込める型の全部。timestamp は、書き戻すと世界標準時の datetime になる。
    private static readonly string[] types=[
        """
        CREATE TABLE parent(id int AUTO_INCREMENT PRIMARY KEY,b bit(1),t1 tinyint,tu tinyint unsigned,su smallint unsigned,iu int unsigned,l bigint,lu bigint unsigned,y year,f float,d double,n decimal(28,10),
            dt date,tm time(6),tm0 time,at datetime(6),at3 datetime(3),at0 datetime,c char(5),v varchar(4),txt longtext,sj varchar(5) COLLATE cp932_bin,exact varchar(5) COLLATE utf8mb4_0900_bin DEFAULT 'é\\',
            upper varchar(5) COLLATE utf8mb4_0900_as_cs,ja varchar(5) COLLATE utf8mb4_ja_0900_as_cs,bin binary(3),vb varbinary(5),blo longblob,id16 binary(16),KEY words(v,dt DESC),UNIQUE both_of(iu,l)) COLLATE utf8mb4_0900_ai_ci
        """,
        """
        INSERT INTO parent VALUES
            (1,b'1',-128,255,65535,4294967295,-9223372036854775808,18446744073709551615,2155,16777216,0.1,123456789012345678.0123456789,'0001-01-01','23:59:59.999999','23:59:59','0001-01-01','0001-01-01','0001-01-01','a  ','😀ab',
                CONCAT('a\tb\n\\c ''日本 ',CHAR(0 USING utf8mb4),'NULL'),'①?','a ','A','は',X'00FF',X'00FF',X'00FF27',X'000102030405060708090A0B0C0D0E0F'),
            (2,b'0',127,0,0,0,9223372036854775807,0,0,-0e0,1.7976931348623157e308,-0.0000000001,'9999-12-31','00:00:00','00:00:00','9999-12-31 23:59:59.999999','9999-12-31 23:59:59.999','9999-12-31 23:59:59','','a  ','','','','','',X'',X'',X'',X''),
            (3,b'1',1,1,1,1,1,1,1901,1.17549435e-38,5e-324,1,'2024-02-29','12:30:15','12:30:15','2024-02-29 12:30:15.123456','2024-02-29 12:30:15.123','2024-02-29 12:30:15','日本','日本語字',REPEAT('長',3000),'日本','é','é','ば',X'010203',X'01',REPEAT(X'01',3000),X'FF'),
            (4,NULL,NULL,NULL,NULL,2,2,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)
        """,
        "ALTER TABLE parent MODIFY iu int unsigned NOT NULL,MODIFY l bigint NOT NULL",
        "CREATE TABLE child(a bigint NOT NULL,b int unsigned NOT NULL,c varchar(5) COLLATE utf8mb4_0900_bin NOT NULL,PRIMARY KEY(c,b),CONSTRAINT child_both FOREIGN KEY(b,a) REFERENCES parent(iu,l) ON DELETE CASCADE)",
        "INSERT INTO child VALUES(1,1,'x'),(1,1,'x '),(2,2,'X')",
        "CREATE TABLE many(id int PRIMARY KEY,note varchar(200) COLLATE utf8mb4_0900_bin NOT NULL)",
        "SET cte_max_recursion_depth=100000",
        "INSERT INTO many WITH RECURSIVE n(i) AS(SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<20000) SELECT i,REPEAT('日',i MOD 60) FROM n",
        "CREATE TABLE nothing(id int PRIMARY KEY)"
    ];

    /// <summary>取り込んだ DB を書き出すと、表の形も全部の値も、元の DB に戻ること。SQL ファイルを流しても同じになること。</summary>
    [MySqlFact]public async Task TheDatabaseReturnsUnchanged(){
        await using var origin=await MySqlServer.CreateAsync([],[("schema",types)]);
        Assert.Empty(origin.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        using var sample=new Sample(catalog,tables=>new MySqlImportSource(origin.Connect(),tables,false,default));
        var (first,second)=(NewName(),NewName());
        var reports=new List<GeneratedTableLoadProgress>();
        var counts=await Export(exporter,sample.Database,sample.Catalog,Options(first),new Progress(reports.Add),null,default);
        await using var exported=new MySqlServer(first);
        Assert.Equal([3,4,0,20000],[counts["dbo.child"],counts["dbo.parent"],counts["dbo.nothing"],counts["dbo.many"]]);
        Assert.Contains(new("dbo.many",10000,false),reports);
        Assert.Equal(4,reports.Count(static item=>item.Completed));
        var file=Path.Combine(Path.GetTempPath(),second+".sql");
        try{
            await WriteScript(sample.Database,sample.Catalog,file,Options(second),null,null,default);
            Assert.Equal([file],Directory.EnumerateFiles(Path.GetTempPath(),second+"*"));
            await MySqlServer.RunFile(file);
        }finally{File.Delete(file);}
        await using var written=new MySqlServer(second);
        var expected=await Shape(origin,catalog.Name);
        foreach(var server in new[]{exported,written}){
            var copy=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
            Assert.Equal(expected,await Shape(server,copy.Name));
            foreach(var table in new[]{"child","parent","many","nothing"}){Assert.Equal(await Content(origin,table),await Content(server,table));}
        }

        // 数の型は、広い方へ変わる物がある。文字の列の長さは残る。既定値は、いつも式で書く。ほかは変わらない。
        static async Task<string[]> Shape(MySqlServer server,string name){
            await using var connection=server.Connect();
            await connection.OpenAsync();
            return [
                ..await Texts(connection,"SELECT table_name AS t,column_name AS c,is_nullable AS n,REPLACE(extra,'DEFAULT_GENERATED','') AS e,datetime_precision AS p,IF(data_type LIKE '%char',character_maximum_length,NULL) AS l FROM information_schema.columns WHERE table_schema=DATABASE() ORDER BY table_name,ordinal_position LIMIT 999"),
                ..await Texts(connection,"SELECT table_name AS t,index_name AS i,seq_in_index AS s,column_name AS c,collation AS d,non_unique AS u FROM information_schema.statistics WHERE table_schema=DATABASE() ORDER BY table_name,index_name,seq_in_index LIMIT 999"),
                ..await Texts(connection,"SELECT constraint_name AS c,delete_rule AS d,update_rule AS u FROM information_schema.referential_constraints WHERE constraint_schema=DATABASE() ORDER BY constraint_name LIMIT 999")
            ];
        }
        // 列ごとに、値の文字を比べる。float は、そのままだと6桁で表示される。C# の DB は、-0 を 0 にそろえて持つ。year は、書き戻すと smallint になる。
        static async Task<string[]> Content(MySqlServer server,string table){
            await using var connection=server.Connect();
            await connection.OpenAsync();
            var columns=await Texts(connection,"SELECT CONCAT('`',column_name,CASE WHEN data_type IN('float','double') THEN '`+0e0' WHEN data_type='year' THEN '`+0' ELSE '`' END) AS c FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name='"+table+"' ORDER BY ordinal_position LIMIT 99");
            var rows=await Texts(connection,"SELECT "+string.Join(",",columns.Select(static (column,index)=>"SHA2(CONCAT(IF("+column+" IS NULL,'-','+'),IFNULL(CONVERT("+column+",CHAR),'')),256) AS c"+index))+" FROM `"+table+"` ORDER BY "+string.Join(",",Enumerable.Range(1,columns.Length))+" LIMIT 99999");
            return [..rows.SelectMany((row,number)=>row.Split('|').Select((value,index)=>number+" "+columns[index].Split('+')[0]+" "+value))];
        }
    }
    /// <summary>decimal の計算列が、SQL Server と同じ桁の列になり、同じ値を返すこと。</summary>
    [MySqlFact]public async Task ComputedDecimalsKeepTheirDigits(){
        // 型は、同じ計算列を SQL Server 2025 で作り、sys.columns を読んだ値。SqlServerExportRoundTrip と同じ。
        (string Formula,byte Precision,byte Scale,string[] Answers)[] items=[("isnull([A]-[B],(0.00))",9,2,["1000000.98","-1000000.98"]),("[A]*[I]",19,2,["2147483625525163.53","2147483625525163.53"]),("[A]+(1)",9,2,["1000000.99","-999998.99"]),
            ("[A]-(100)",9,2,["999899.99","-1000099.99"]),("[A]*(1.5)",11,3,["1499999.985","-1499999.985"]),("[I]*(2.50)",14,2,["5368709117.50","-5368709117.50"]),("isnull(([A]*(1.0))*[S],(0.0))",17,3,["32766999672.330","32766999672.330"]),
            ("[P]*[P]",38,6,["1.524158","1.524158"]),("isnull(([M]*((1.0)-[M]))*[S],(0.0))",38,6,["-9485.718830","90387.441830"])];
        var table=new TableCatalog("Line",[Column("Id","int",4,10),Column("A","decimal",9,8,2),Column("B","decimal",9,8,2),Column("I","int",4,10),Column("S","smallint",2,5),Column("P","decimal",17,30,10),Column("M","money",8,19,4),
            ..items.Select(static (item,index)=>Column("C"+index,"decimal",9,item.Precision,item.Scale,computed:"("+item.Formula+")"))],new("PK_Line",Keys("Id")));
        Dictionary<string,Dictionary<string,object?>[]> rows=new(){["Line"]=[Row(("Id",1),("A",999999.99m),("B",-0.99m),("I",int.MaxValue),("S",(short)32767),("P",1.2345678901m),("M",1.2345m)),Row(("Id",2),("A",-999999.99m),("B",0.99m),("I",-int.MaxValue),("S",(short)-32767),("P",1.2345678901m),("M",-1.2345m))]};
        const string shape="SELECT column_type AS t FROM information_schema.columns WHERE table_schema=DATABASE() AND generation_expression<>'' ORDER BY table_name,ordinal_position LIMIT 999";
        using var sample=new Sample(Catalog(table),tables=>new Rows(tables,rows));
        var name=NewName();
        var failures=new List<ExportFailure>();
        _=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await using var target=new MySqlServer(name);
        await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var connection=target.Connect();
        await connection.OpenAsync();
        Assert.Equal(items.Select(static item=>$"decimal({item.Precision},{item.Scale})"),await Texts(connection,shape));
        var answers=await Texts(connection,"SELECT "+string.Join(",",items.Select(static (_,index)=>"`C"+index+"`"))+" FROM `Line` ORDER BY `Id` LIMIT 99");
        Assert.Equal(Enumerable.Range(0,2).Select(row=>string.Join("|",items.Select(item=>item.Answers[row]))),answers);
    }
    /// <summary>計算列と CHECK の中の計算が、型の範囲を出る答えの行を、設定に関わらず断ること。</summary>
    [MySqlFact]public async Task RangesAreCheckedInsideTheTable(){
        (string Name,string Type,string Formula)[] items=[("Sum","int","[A]+[B]"),("Part","int","([A]+[B])-[B]"),("Product","int","[A]*(1)"),("Cash","money","[M]+[M]"),("Fine","decimal","[P]*[P]")];
        // C# の計算列に書けない計算は、CHECK の中で確かめる。
        (string Name,string Formula)[] checks=[("Whole","[A]+[B]<>(-7)"),("Small","[S]+[S]<>(7)"),("Tiny","[T]-[U]<>(7)")];
        var table=new TableCatalog("Line",[Column("Id","int",4,10),Column("A","int",4,10,nullable:true),Column("B","int",4,10),Column("S","smallint",2,5),Column("T","tinyint",1,3),Column("U","tinyint",1,3),Column("M","money",8,19,4),Column("P","decimal",17,30,10),
            ..items.Select(static item=>Column(item.Name,item.Type,item.Type switch{"int"=>4,"money"=>8,_=>17},item.Type switch{"int"=>10,"money"=>19,_=>38},item.Type switch{"int"=>0,"money"=>4,_=>6},nullable:true,computed:"("+item.Formula+")"))],
            new("PK_Line",Keys("Id")),checkConstraints:[..checks.Select(static item=>Check(item.Name,item.Formula))]);
        using var sample=new Sample(Catalog(table),static tables=>new Rows(tables,[]));
        var name=NewName();
        var failures=new List<ExportFailure>();
        _=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await using var target=new MySqlServer(name);
        await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var connection=target.Connect();
        await connection.OpenAsync();
        const string into="INTO `Line`(`Id`,`A`,`B`,`S`,`T`,`U`,`M`,`P`) VALUES";
        foreach(var mode in new[]{"","TRADITIONAL"}){
            await Run($"SET sql_mode='{mode}'");
            await Run("DELETE FROM `Line`");
            await Run("INSERT "+into+"(1,2147483640,7,16383,255,0,461168601842738.7903,1.2345678901),(2,-2147483647,-1,-16384,5,5,-461168601842738.7904,-9999999999999.5),(3,NULL,3,0,0,0,0,0)");
            // C# の decimal は28桁までなので、長い数は、後ろの 0 を落として読む。
            Assert.Equal(string.Join("\n",["2147483647|2147483640|2147483640|922337203685477.5806|1.524158","-2147483648|-2147483647|-2147483647|-922337203685477.5808|99999999999990000000000000.25","NULL|NULL|NULL|0.0000|0.000000"]),
                string.Join("\n",await Texts(connection,"SELECT "+string.Join(",",items.Select(static item=>"`"+item.Name+"`"))+" FROM `Line` ORDER BY `Id` LIMIT 99")));
            foreach(var (row,errors) in new[]{("(9,2147483647,1,0,0,0,0,0)","1690"),("(9,1,1,16384,0,0,0,0)","Small"),("(9,1,1,-16385,0,0,0,0)","Small"),("(9,1,1,0,0,1,0,0)","Tiny"),("(9,-2147483648,-1,0,0,0,0,0)","1690"),
                ("(9,1,1,0,0,0,461168601842738.7904,0)","1690"),("(9,1,1,0,0,0,0,99999999999999999999.5)","1690"),("(9,-8,1,0,0,0,0,0)","Whole"),("(9,1,1,0,9,2,0,0)","Tiny")}){
                var error=await Record.ExceptionAsync(()=>Run("INSERT "+into+row));
                Assert.True(error is global::System.Data.Common.DbException,mode+" "+row+" が入りました。");
                Assert.True(error!.Message.Contains(errors=="1690"?"out of range":"'"+errors+"'",StringComparison.Ordinal),mode+" "+row+": "+error.Message);
                // CHECK の中のエラーは、CHECK に合わないことになる。IGNORE は、それを警告にして、その行を入れない。計算列のエラーは、そのまま出る。
                try{await Run("INSERT IGNORE "+into+row);}catch(global::System.Data.Common.DbException){}
                Assert.Equal(["3"],await Texts(connection,"SELECT COUNT(*) FROM `Line`"));
            }
        }

        async Task Run(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
    }
    /// <summary>smallint や tinyint どうしの計算は、途中の答えが同じ型を出たら、最後の答えが列に入っても断ること。SQL Server では 8115 になる。</summary>
    [MySqlFact]public async Task SmallIntegersStopInsideTheTable(){
        (string Name,string Type,string Formula)[] items=[("Square","int","([S]*[S])*[K]"),("Bytes","int","([T]*[T])*[K]"),("Less","int","([T]-[U])*[K]"),("Mixed","int","([S]-[T])*[K]"),("Kept","int","([S]*(1))*[S]"),("Sum","smallint","[S]+[S]"),("Filled","smallint","isnull([S]+[T],(0))")];
        var table=new TableCatalog("Line",[Column("Id","int",4,10),Column("S","smallint",2,5),Column("T","tinyint",1,3),Column("U","tinyint",1,3),Column("K","int",4,10),
            ..items.Select(static item=>Column(item.Name,item.Type,item.Type=="int"?(short)4:(short)2,item.Type=="int"?(byte)10:(byte)5,computed:"("+item.Formula+")"))],new("PK_Line",Keys("Id")));
        using var sample=new Sample(Catalog(table),static tables=>new Rows(tables,[]));
        var name=NewName();
        var failures=new List<ExportFailure>();
        _=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await using var target=new MySqlServer(name);
        await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var connection=target.Connect();
        await connection.OpenAsync();
        const string into="INSERT INTO `Line`(`Id`,`S`,`T`,`U`,`K`) VALUES";
        foreach(var mode in new[]{"","TRADITIONAL"}){
            await Run($"SET sql_mode='{mode}'");
            await Run("DELETE FROM `Line`");
            await Run(into+"(1,181,15,15,1000),(2,-181,0,0,-7)");
            Assert.Equal(["32761000|225000|0|166000|32761|362|196","-229327|0|0|1267|32761|-362|-181"],await Texts(connection,"SELECT "+string.Join(",",items.Select(static item=>"`"+item.Name+"`"))+" FROM `Line` ORDER BY `Id` LIMIT 99"));
            // 300*300、16*16、1-2、182*182 は、途中の答えだけが型を出る。
            foreach(var row in new[]{"(9,300,0,0,1)","(9,1,16,0,1)","(9,1,1,2,1)","(9,182,0,0,0)"}){
                var error=await Record.ExceptionAsync(()=>Run(into+row));
                Assert.True(error is global::System.Data.Common.DbException&&error.Message.Contains("out of range",StringComparison.Ordinal),mode+" "+row+": "+error?.Message);
            }
        }

        async Task Run(string sql){
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
    }
    /// <summary>取り込んだ計算列を書き戻しても、元の桁と値のままで、もう一度取り込めること。</summary>
    [MySqlFact]public async Task ImportedComputedColumnsGoBack(){
        await using var server=await MySqlServer.CreateAsync([],[("schema",["CREATE TABLE line(id int PRIMARY KEY,a decimal(8,2),i int,w varchar(5) COLLATE utf8mb4_0900_ai_ci NOT NULL,same decimal(9,2) AS(a+1),wide decimal(20,4) AS(a+1) STORED,joined varchar(12) COLLATE utf8mb4_0900_ai_ci AS(CONCAT(w,'-',w)),n int AS(i+1),m int AS(i+2) STORED,filled bit(1) AS(a IS NOT NULL),exact varchar(11) COLLATE utf8mb4_0900_ai_ci AS(CONCAT(w,'-',w)))"])]);
        Assert.Empty(server.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        foreach(var issue in catalog.ImportIssues){output.WriteLine(issue.Code+" "+issue.Name+" "+issue.Difference);}
        Dictionary<string,Dictionary<string,object?>[]> rows=new(){["line"]=[Row(("id",1),("a",1.25m),("i",5),("w","日本"),("same",2.25m),("wide",2.25m),("joined","日本-日本"),("n",6),("m",7),("filled",true),("exact","日本-日本")),Row(("id",2),("a",null),("i",null),("w",""),("same",null),("wide",null),("joined","-"),("n",null),("m",null),("filled",false),("exact","-"))]};
        using var sample=new Sample(catalog,tables=>new Rows(tables,rows));
        var failures=new List<ExportFailure>();
        var name=NewName();
        _=Prepare(sample.Catalog,Options(name),sample.Database,failures,default);
        Assert.True(failures.Count==0,string.Join("\n",failures.Select(static failure=>failure.Object+": "+failure.Reason)));
        await using var target=new MySqlServer(name);
        await Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default);
        await using var connection=target.Connect();
        await connection.OpenAsync();
        Assert.Equal(["same decimal(9,2)","wide decimal(20,4)","joined varchar(12)","n int","m int","filled bit(1)","exact varchar(11)"],await Texts(connection,"SELECT CONCAT(column_name,' ',column_type) AS t FROM information_schema.columns WHERE table_schema=DATABASE() AND generation_expression<>'' ORDER BY ordinal_position LIMIT 99"));
        Assert.Equal(["2.25|2.2500|日本-日本|6|7|1|日本-日本","NULL|NULL|-|NULL|NULL|0|-"],await Texts(connection,"SELECT `same`,`wide`,`joined`,`n`,`m`,`filled`+0,`exact` FROM `line` ORDER BY `id` LIMIT 99"));
        // 文字の列の長さも残る。
        Assert.Equal(["varchar(5)"],await Texts(connection,"SELECT column_type AS t FROM information_schema.columns WHERE table_schema=DATABASE() AND column_name='w' LIMIT 99"));
        var again=await MySqlCatalogReader.ReadAsync((sql,_)=>target.ReadText(sql));
        Assert.Equal(["([a]+(1))","([a]+(1))","CONCAT([w],N'-',[w])","([i]+(1))","([i]+(2))","(CASE WHEN ([a] IS NULL) THEN CONVERT(bit,(0)) ELSE CONVERT(bit,(1)) END)","CONCAT([w],N'-',[w])"],Assert.Single(Assert.Single(again.Schemas).Tables).Columns.Where(static column=>column.ComputedDefinition is not null).Select(static column=>column.ComputedDefinition));
    }
    private sealed class Progress(Action<GeneratedTableLoadProgress> report):IProgress<GeneratedTableLoadProgress>{
        public void Report(GeneratedTableLoadProgress value)=>report(value);
    }

    /// <summary>見本の DB の定義を、行の無い形で書き出す。作れない物は、理由を付けて外す。</summary>
    [MySqlFact]public async Task TheSampleDatabaseIsCreatedWithoutTheRefusedObjects(){
        // 見本は古い形の C# で、外部キーの列が読めない。名前(FK_子_親_列)から補う。顧客の番号の計算列は、見本に入っていない関数を使うので、普通の列にする。
        var source=SeamlessCatalogReader.Read(typeof(AdventureWorks2017.DatabaseContainer)).Catalog;
        source=source with{DefaultCollation="SQL_Latin1_General_CP1_CI_AS",Schemas=[..source.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{
            ForeignKeys=[..table.ForeignKeys.Select(key=>key with{Columns=Pairs(table,key)})],
            Columns=[..table.Columns.Select(static column=>column.ComputedDefinition?.Contains("ufn",StringComparison.OrdinalIgnoreCase)==true?column with{ComputedDefinition=null}:column)]
        })]})]};
        using var sample=new Sample(source,null);
        var name=NewName();
        var (tables,others)=(new global::System.Collections.Generic.HashSet<string>(),new global::System.Collections.Generic.HashSet<string>());
        var options=Options(name) with{SchemaOnly=true,ExcludedTables=tables,ExcludedViews=others};
        while(true){
            var failures=new List<ExportFailure>();
            var plan=Prepare(sample.Catalog,options,sample.Database,failures,default);
            if(failures.Count==0){
                output.WriteLine($"表 {plan.Tables.Count} 違い {string.Join(" ",plan.Differences.GroupBy(static item=>item.Code).Select(static group=>group.Key+"="+group.Count()))}");
                break;
            }
            foreach(var failure in failures){output.WriteLine("外した|"+failure.Object+"|"+failure.Reason);}
            foreach(var refused in failures.Select(static failure=>failure.Object!).Distinct()){
                Assert.True((sample.Catalog.Tables.Any(table=>table.Schema+"."+table.Name==refused)?tables:others).Add(refused),"外しても断られる: "+refused);
            }
        }
        await Export(exporter,sample.Database,sample.Catalog,options,null,null,default);
        await using var target=new MySqlServer(name);
        // xml、hierarchyid、geography の列、トリガー、桁のあふれを確かめる計算列、訳せない CHECK のある表だけを外す。
        Assert.Equal(["HumanResources.Employee","HumanResources.JobCandidate","Person.Address","Person.Person","Production.Document","Production.Illustration","Production.ProductDocument","Production.ProductInventory",
            "Production.ProductModel","Production.WorkOrder","Purchasing.PurchaseOrderDetail","Purchasing.PurchaseOrderHeader","Purchasing.Vendor","Sales.SalesOrderDetail","Sales.SalesOrderHeader","Sales.Store","dbo.DatabaseLog"],
            tables.Order(StringComparer.Ordinal));
        var kept=source.Schemas.SelectMany(schema=>schema.Tables.Where(table=>!tables.Contains(schema.Name+"."+table.Name))).ToArray();
        string[] expected=[kept.Length.ToString(),kept.Sum(table=>table.ForeignKeys.Count(key=>!tables.Contains(key.ReferencedSchema+"."+key.ReferencedTable))).ToString(),kept.Sum(static table=>table.CheckConstraints.Count).ToString(),kept.Sum(static table=>table.Columns.Count(static column=>column.IsIdentity)).ToString()];
        output.WriteLine("表・外部キー・CHECK・番号の列 "+string.Join(" ",expected));
        string[] actual=[
            await target.ReadText("SELECT CAST(COUNT(*) AS char) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE'"),
            await target.ReadText("SELECT CAST(COUNT(*) AS char) FROM information_schema.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA=DATABASE() AND CONSTRAINT_TYPE='FOREIGN KEY'"),
            await target.ReadText("SELECT CAST(COUNT(*) AS char) FROM information_schema.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA=DATABASE() AND CONSTRAINT_TYPE='CHECK'"),
            await target.ReadText("SELECT CAST(COUNT(*) AS char) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND EXTRA LIKE '%auto_increment%'")];
        Assert.Equal(expected,actual);

        (string Column,string ReferencedColumn)[] Pairs(TableCatalog table,ForeignKeyCatalog key){
            var parents=source.Schemas.Single(schema=>schema.Name==key.ReferencedSchema).Tables.Single(item=>item.Name==key.ReferencedTable).PrimaryKey!.Columns;
            var rest=key.Name[$"FK_{table.Name}_{key.ReferencedTable}_".Length..];
            var children=new List<string>();
            while(rest.Length>0){
                children.Add(table.Columns.Select(static column=>column.Name).Where(name=>rest.StartsWith(name,StringComparison.Ordinal)).MaxBy(static name=>name.Length)??throw new InvalidDataException(key.Name));
                rest=rest[children[^1].Length..];
            }
            return [..children.Zip(parents,static (child,parent)=>(child,parent.Name))];
        }
    }

    /// <summary>途中のどこで止まっても、作りかけの DB が残らず、前からある DB は変わらないこと。</summary>
    [MySqlFact]public async Task AnInterruptedExportLeavesNothing(){
        using var sample=new Sample(Shop(),static tables=>new Rows(tables,ShopRows()));
        var before=await Databases();
        // 1つ目の表を入れ終わったところ、行を全部入れたところで止める。
        using(var stop=new CancellationTokenSource()){
            await Fails<OperationCanceledException>(Export(exporter,sample.Database,sample.Catalog,Options(NewName()),new Progress(_=>stop.Cancel()),null,stop.Token));
        }
        using(var stop=new CancellationTokenSource()){
            await Fails<OperationCanceledException>(Export(exporter,sample.Database,sample.Catalog,Options(NewName()),null,stop.Cancel,stop.Token));
        }
        // 接続が切れた後は、つなぎ直して消す。
        DbConnection? current=null;
        var breaking=new MySqlDatabaseExporter(async (_,token)=>{
            current=MySqlServer.Administer();
            await current.OpenAsync(token);
            return current;
        });
        await Fails<Exception>(Export(breaking,sample.Database,sample.Catalog,Options(NewName()),null,()=>current!.Dispose(),default));
        // 参照先の無い行は、外部キーを作るときに見つかる。
        var orphan=ShopRows();
        orphan["Orders"][0]["Customer"]="none ";
        var untrusted=Shop();
        untrusted=untrusted with{Schemas=[new("dbo",[..untrusted.Schemas[0].Tables.Select(static table=>table with{ForeignKeys=[..table.ForeignKeys.Select(static key=>key with{IsNotTrusted=true})]})])]};
        using(var broken=new Sample(untrusted,tables=>new Rows(tables,orphan))){
            var refused=await Fails<InvalidDataException>(Export(exporter,broken.Database,broken.Catalog,Options(NewName()),null,null,default));
            Assert.Equal("`Orders` を書き出せません。",refused.Message);
            Assert.Contains("Cannot add or update a child row",refused.InnerException!.Message);
        }
        Assert.Equal(before,await Databases());
        // 消すための接続もできないときは、残った DB の名前を知らせる。
        var opened=0;
        var vanishing=new MySqlDatabaseExporter(async (_,token)=>{
            if(++opened>1){throw new InvalidDataException("つながりません");}
            var connection=MySqlServer.Administer();
            await connection.OpenAsync(token);
            return connection;
        });
        var remaining=NewName();
        await using(new MySqlServer(remaining)){
            using var stop=new CancellationTokenSource();
            var left=await Fails<InvalidDataException>(Export(vanishing,sample.Database,sample.Catalog,Options(remaining),null,stop.Cancel,stop.Token));
            Assert.Contains($"作りかけの DB '{remaining}' を消せませんでした。手で消してください。",left.Message);
            Assert.IsAssignableFrom<OperationCanceledException>(left.InnerException);
        }
        Assert.Equal(before,await Databases());

        var name=NewName();
        await Export(exporter,sample.Database,sample.Catalog,Options(name) with{SchemaOnly=true},null,null,default);
        await using var server=new MySqlServer(name);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        Assert.Equal(["0"],await Texts(connection,"SELECT COUNT(*) AS n FROM Orders"));
        Assert.Contains("既にあります",(await Fails<InvalidOperationException>(Export(exporter,sample.Database,sample.Catalog,Options(name),null,null,default))).Message);
        Assert.Equal(["0"],await Texts(connection,"SELECT COUNT(*) AS n FROM Orders"));
    }

    /// <summary>MySQL に入れると変わる値は、書き始める前に、列と行数を示して断ること。</summary>
    [Fact,Trait("Category","Unit")]public async Task ValuesThatWouldChangeAreFoundBeforeWriting(){
        var catalog=Catalog(new TableCatalog("Fine",[Column("Id","int",4,10),Column("At","datetime2",8,27,7),Column("Time","time",5,16,7),Column("Text","nvarchar",20),Column("Real","float",8,53)],new("PK_Fine",Keys("Id"))));
        var rows=new Dictionary<string,Dictionary<string,object?>[]>{["Fine"]=[
            Row(("Id",1),("At",noon.AddTicks(10)),("Time",new TimeOnly(10)),("Text","a"),("Real",0d)),
            Row(("Id",2),("At",noon.AddTicks(1)),("Time",new TimeOnly(1)),("Text","\ud800"),("Real",0d)),
            Row(("Id",3),("At",DateTime.MaxValue),("Time",TimeOnly.MinValue),("Text",""),("Real",double.PositiveInfinity))]};
        using var sample=new Sample(catalog,tables=>new Rows(tables,rows));
        var failures=new List<ExportFailure>();
        _=Prepare(sample.Catalog,Options("x"),sample.Database,failures,default);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        Assert.All(failures,static failure=>Assert.Equal("dbo.Fine",failure.Object));
        Assert.Equal(["列 At — 2 行","列 Real — 1 行","列 Text — 1 行","列 Time — 1 行"],failures.Select(static failure=>failure.Reason[..failure.Reason.IndexOf(" — ",StringComparison.Ordinal)]+" — "+failure.Reason[(failure.Reason.LastIndexOf("。 ",StringComparison.Ordinal)+2)..]).Order(StringComparer.Ordinal));
        failures.Clear();
        _=Prepare(sample.Catalog,Options("x") with{SchemaOnly=true},sample.Database,failures,default);
        Assert.Empty(failures);
        // 確かめないで書こうとしても、変わる値は書かない。
        var file=Path.Combine(Path.GetTempPath(),NewName()+".sql");
        // 行を読む順は決まっていないので、何行目かは問わない。
        Assert.Matches("[1-3] 行目の列 At",(await Fails<InvalidDataException>(WriteScript(sample.Database,sample.Catalog,file,Options("x"),null,null,default))).Message);
        Assert.False(File.Exists(file));
        Assert.Empty(Directory.EnumerateFiles(Path.GetTempPath(),Path.GetFileName(file)+"*"));
    }

    /// <summary>ビュー、関数、手続きも、表と一緒に書き出せること。書けない物は、名前と理由が出ること。</summary>
    [MySqlFact]public async Task DefinitionsAreExportedWithTheTables(){
        var tables=CrossProductFiles.Tables();
        using var csharp=new CrossProductCSharp([..CrossProductFiles.CSharp().Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],tables);
        var catalog=SeamlessCatalogReader.Read(csharp.DatabaseType);
        var options=Options(NewName());
        var failures=new List<ExportFailure>();
        _=Prepare(catalog,options,csharp.Database,failures,default);
        foreach(var failure in failures){output.WriteLine(failure.ToString());}
        Assert.All(failures,static failure=>Assert.NotNull(failure.Object));
        // 表で断られるのは、日時の7桁目に値がある1つだけ。
        Assert.Contains("日時の小数",Assert.Single(failures,failure=>tables.Any(table=>failure.Object=="dbo."+table.Name)).Reason);
        // 断られた物を外すと、残りは書き出せる。外した物を使う定義も、次に断られる。
        while(failures.Count>0){
            var names=failures.Select(static failure=>failure.Object!).Distinct().Except(options.ExcludedTables).Except(options.ExcludedViews).ToArray();
            Assert.NotEmpty(names);
            options=options with{ExcludedTables=[..options.ExcludedTables,..names.Where(name=>tables.Any(table=>name=="dbo."+table.Name))],ExcludedViews=[..options.ExcludedViews,..names.Where(name=>tables.All(table=>name!="dbo."+table.Name))]};
            failures.Clear();
            _=Prepare(catalog,options,csharp.Database,failures,default);
        }
        var counts=await Export(exporter,csharp.Database,catalog,options,null,null,default);
        await using var server=new MySqlServer(options.DatabaseName);
        Assert.Equal(tables.Where(table=>!options.ExcludedTables.Contains("dbo."+table.Name)).ToDictionary(static table=>"dbo."+table.Name,static table=>(long)table.Rows.Length),counts);
        await using var connection=server.Connect();
        await connection.OpenAsync();
        var made=await Texts(connection,"SELECT table_name AS n FROM information_schema.views WHERE table_schema=DATABASE() UNION SELECT routine_name FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_name NOT LIKE 'seamless%'");
        var wanted=CrossProductFiles.Answers().Cases.Where(item=>item.Refused is null&&!options.ExcludedViews.Contains("dbo."+item.Name)&&!options.ExcludedViews.Contains(item.Name)).Select(static item=>item.Name).ToArray();
        output.WriteLine($"作った定義 {made.Length} 断った定義 {options.ExcludedViews.Count}");
        // サーバーの設定によっては、ビューの名前が小文字で残る。
        Assert.Equal(wanted.Order(StringComparer.OrdinalIgnoreCase),made.Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase);
    }
}

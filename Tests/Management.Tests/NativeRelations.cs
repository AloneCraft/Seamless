using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class NativeRelations{
    // 外部キーは子の行型の列に [ForeignKey<親の行型>] で書く。参照先は行型で決まるので、表ごとに行型を分ける。
    // 表の入口(db.As・db.Bs)は、行型から DB の生成器が自動で宣言する。
    internal const string Source="""
        using System;
        using Seamless.Database;
        namespace Relations{
        internal static partial class DatabaseGenerator;
        public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
        namespace Tables{
            public partial struct As{[Key] public partial int Id{get;}[ForeignKey<Bs>(Name="AB")] public partial int Other{get;}}
            public partial struct Bs{[Key] public partial int Id{get;}[ForeignKey<As>(Name="BA")] public partial int Other{get;}}
        }
        }
        """;
    // 表のプロパティを手で書いた形。行型だけで宣言した表(生成される表)は設計器で改名できないので、改名の試験はこちらを使う。
    internal static string HandWrittenSource=>Source.Replace("public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);",
        "public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options){public Table<Keys.As,Tables.As> As=>this.Table<Keys.As,Tables.As>(row=>row.Key);public Table<Keys.Bs,Tables.Bs> Bs=>this.Table<Keys.Bs,Tables.Bs>(row=>row.Key);}",
        StringComparison.Ordinal);
    /// <summary>表 <paramref name="table"/>(As・Bs)の行を作る。</summary>
    internal static object Row(System.Reflection.Assembly assembly,string table,int id,int other)=>
        Activator.CreateInstance(assembly.GetType("Relations.Tables."+table)!,Key(assembly,table,id),other)!;
    /// <summary>表 <paramref name="table"/>(As・Bs)のキーを作る。</summary>
    internal static object Key(System.Reflection.Assembly assembly,string table,int id)=>
        Activator.CreateInstance(assembly.GetType("Relations.Keys."+table)!,id)!;
    private static (System.Runtime.Loader.AssemblyLoadContext Context,System.Reflection.Assembly Assembly) Load(){
        var compiled=new RuntimeCompiler().Compile(new("1",[new("relations.cs",Source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new System.Runtime.Loader.AssemblyLoadContext("RelationTest_"+Guid.NewGuid(),true);
        return(context,context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes)));
    }
    [Fact]public void CyclesValidateAtFinalCommit(){
        var loaded=Load();try{
            dynamic a(int id,int other)=>Row(loaded.Assembly,"As",id,other);
            dynamic b(int id,int other)=>Row(loaded.Assembly,"Bs",id,other);
            dynamic ka(int id)=>Key(loaded.Assembly,"As",id);
            dynamic kb(int id)=>Key(loaded.Assembly,"Bs",id);
            using var database=(Seamless.Database.DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,Options())!;dynamic db=database;
            using(var tx=database.BeginTransaction()){db.As.Insert(a(1,2));db.Bs.Insert(b(2,1));tx.Commit();}
            DatabaseAssertions.Throws<Seamless.Database.ForeignKeyViolationException>(()=>{using var tx=database.BeginTransaction();db.As.Insert(a(3,99));tx.Commit();});
            Assert.Equal(1,(int)db.As.Count);Assert.Equal(1,(int)db.Bs.Count);
            DatabaseAssertions.Throws<Seamless.Database.ForeignKeyViolationException>(()=>db.Bs.Delete(kb(2)));
            using(var tx=database.BeginTransaction()){db.As.Delete(ka(1));db.Bs.Delete(kb(2));tx.Commit();}
            Assert.Equal(0,(int)db.As.Count+(int)db.Bs.Count);
        }finally{loaded.Context.Unload();}
    }
    [Fact]public async Task AsyncCyclesAndSavepoint(){
        var loaded=Load();try{
            dynamic a(int id,int other)=>Row(loaded.Assembly,"As",id,other);
            dynamic b(int id,int other)=>Row(loaded.Assembly,"Bs",id,other);
            dynamic kb(int id)=>Key(loaded.Assembly,"Bs",id);
            using var database=(Seamless.Database.DatabaseContainer)Activator.CreateInstance(loaded.Assembly.GetType("Relations.Db")!,Options())!;dynamic db=database;
            dynamic tx=await db.BeginTransactionAsync();try{tx.As.Insert(a(1,2));tx.Bs.Insert(b(2,1));await tx.CommitAsync();}finally{await tx.DisposeAsync();}
            dynamic invalid=await db.BeginTransactionAsync();try{invalid.Bs.Delete(kb(2));await Assert.ThrowsAsync<Seamless.Database.ForeignKeyViolationException>(async()=>{await invalid.CommitAsync();});}finally{await invalid.DisposeAsync();}
            dynamic read=await db.BeginReadOnlyTransactionAsync();try{Assert.Single(((System.Collections.IEnumerable)read.As.Rows).Cast<object>());Assert.Single(((System.Collections.IEnumerable)read.Bs.Rows).Cast<object>());}finally{await read.DisposeAsync();}
        }finally{loaded.Context.Unload();}
    }
    private static Seamless.Database.DatabaseContainerOptions Options()=>Seamless.Database.DatabaseContainerOptions.InMemory with{IndexSize=1024,PageSize=1<<20,MemorySize=1<<24,SegmentSize=1<<24,TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
    [Fact]public void EmptyDatabaseCompiles(){
        var source="using Seamless.Database;namespace Empty;internal static partial class DatabaseGenerator;public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);";
        Assert.NotEmpty(new RuntimeCompiler().Compile(new("1",[new("empty.cs",source)],[])).AssemblyBytes);
    }
}

using System.Net;
using Seamless.Management;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

/// <summary>DBツリーのテーブル・リレーション・クエリの分類。</summary>
public sealed class RelationTree{
    // 下書きの一覧は、Relation のプロパティを表として数え、印を付ける。スキーマの中の Relation は、そのスキーマの下に出る(行の型の名前で DB 直下に出ない)。
    [Fact]public void DraftCatalogKeepsRelationsInTheirSchemaAndMarksThem(){
        var definition=Designer.EmptyManagedDatabase("tree","Tree");
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true)],[]));
        definition=Designer.Apply(definition,new TableDesign("Notes","",[new("Id","int",true)],[]){UsesRelation=true});
        definition=Designer.Apply(definition,new TableDesign("Inner","dbo",[new("Id","int",true)],[]){UsesRelation=true});
        var objects=Designer.Objects(definition);
        Assert.Equal(["Items:Table:False","Notes:Table:True","dbo.Inner:Table:True"],objects.Select(item=>item.Id+":"+item.Kind+":"+item.UsesRelation).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("dbo",objects.Single(item=>item.Id=="dbo.Inner").Schema);
    }
    // 公開目録は RelationalDefinitionAttribute の付いたビュー・関数をクエリとして表示する。
    // 目印は .rel を訳した生成器が付ける(Database.Query.Tests の TranslatedMembersCarryTheRelationalDefinitionMarker)。ここでは手で付けて、目録の読み方だけを確かめる。
    [Fact]public async Task PublishedCatalogGroupsMarkedViewsAndFunctionsTogether(){
        var definition=Designer.Empty("marked","Marked");
        definition=Designer.Apply(definition,new("Items","",[new("Id","int",true),new("Value","decimal",false)],[]));
        foreach(var name in new[]{"Plain","MarkedView"}){
            definition=Designer.ApplyQuery(definition,new(name,"",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.Items.Where(row=>row.Value>0).Select(row=>new "+name+"(row.Id));"));
        }
        definition=Designer.ApplyQuery(definition,new("MarkedFind","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<MarkedFindRow>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new MarkedFindRow(row.Id));"));
        definition=definition with{Source=definition.Source with{Files=definition.Source.Files.Select(file=>file with{Text=Mark(Mark(file.Text,"@MarkedView"),"@MarkedFind")}).ToArray()}};
        Assert.Equal(2,definition.Source.Files.Sum(file=>System.Text.RegularExpressions.Regex.Count(file.Text,"RelationalDefinition")));
        using var compiled=new Seamless.Management.Server.RuntimeCompiler().Compile(definition.Source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType(definition.EntryType,throwOnError:true)!;
            var objects=Seamless.Management.Server.NativeCatalog.Read(type,null).Select(item=>item.Details.Object).ToArray();
            Assert.False(Assert.Single(objects,item=>item.Name=="Plain").UsesRelation);
            Assert.False(Assert.Single(objects,item=>item.Name=="Items").UsesRelation);
            var view=Assert.Single(objects,item=>item.Name=="MarkedView");
            var function=Assert.Single(objects,item=>item.Name=="MarkedFind");
            Assert.Equal(("View",true),(view.Kind,view.UsesRelation));
            Assert.Equal(("TableFunction",true),(function.Kind,function.UsesRelation));
        }finally{context.Unload();}

        // ビュー・関数の宣言の行(名前を含み、ISet を返す public の行)の前に目印を入れる。同じ名前の行の型の宣言には入れない。
        static string Mark(string text,string name){
            var lines=text.Split('\n').ToList();
            var index=lines.FindIndex(line=>line.Contains(name,StringComparison.Ordinal)&&line.Contains("ISet<",StringComparison.Ordinal)&&line.TrimStart().StartsWith("public ",StringComparison.Ordinal));
            if(index<0){return text;}
            var indent=lines[index][..(lines[index].Length-lines[index].TrimStart().Length)];
            lines.Insert(index,indent+"[global::Seamless.Database.RelationalDefinition]");
            return string.Join('\n',lines);
        }
    }
}

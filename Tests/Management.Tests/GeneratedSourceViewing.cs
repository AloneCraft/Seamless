using System.Globalization;
using System.Net;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class GeneratedSourceViewing{
    [Fact]
    public void GenerateSourcesReturnsUserAndGeneratorFilesWithoutRunningUserCode(){
        var definition=Designer.ApplyQuery(Designer.Apply(Designer.Empty("generated-sources","Generated sources"),new("Items","",[new("Id","int",true)],[])),
            new("Summary","",DatabaseQueryKind.View,[new("Id","int",false)],[],"","return q.Items.Select(row=>new Summary(row.Id));"));
        //静的コンストラクターで例外を出す型を足しても、生成ソースの取得は利用者コードを実行しない
        definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("Guard.cs","namespace Generated_sources;public sealed class Guard{static Guard(){throw new System.InvalidOperationException(\"DO_NOT_RUN\");}}")]}};
        var files=new RuntimeCompiler().GenerateSources(definition.Source);
        Assert.Equal(definition.Source.Files.Select(file=>file.Path),files.Where(file=>file.Kind=="User").Select(file=>file.Path));
        // ビューは IReader への拡張メンバー。DB生成器は目録と、名前で呼ぶ入口(Queries)を作る。
        var queries=Assert.Single(files,file=>file.Kind=="Database"&&file.Path.EndsWith("DatabaseContainer.Queries.g.cs",StringComparison.Ordinal));
        Assert.Contains("reader.Summary",queries.Text);
        Assert.Contains(files,file=>file.Kind=="Database"&&file.Text.Contains("DatabaseObjectKind.View,typeof(global::Generated_sources.Views.Summary)",StringComparison.Ordinal));
        Assert.All(files,file=>Assert.DoesNotContain('\\',file.Path));
    }
}

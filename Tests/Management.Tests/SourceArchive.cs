using Seamless.Management;

namespace Management.Tests;

public sealed class SourceArchive{
    [Fact]
    public void JapaneseSourceRoundTripsAtTheSnapshotLimit(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var db=NativeWorkflow.Database();
        var text=new string('表',4*1024*1024-1);
        var source=db.Source with{Files=[new("query.rel",text),new("schema.cs","x")]};
        Seamless.Management.SourceArchive.Export(directory,new(db with{Source=source},1,1));
        var manifest=Path.Combine(directory,"definition.seamless.json");
        Assert.Equal(text,Seamless.Management.SourceArchive.Import(manifest).Definition.Source.Files[0].Text);
        File.AppendAllText(Path.Combine(directory,"schema.cs"),"y");
        var error=Assert.Throws<ManagementException>(()=>Seamless.Management.SourceArchive.Import(manifest));
        Assert.Equal("InvalidRequest",error.Code);
    }
    [Theory]
    [InlineData("a/b.cs",@"a\b.cs")]
    [InlineData(@"dir\table.rel","DIR/Table.rel")]
    [InlineData("schema.cs",@"SCHEMA.cs\table.rel")]
    [InlineData("dir/query.cs/schema.rel","dir/query.cs")]
    [InlineData("schema.cs","definition.seamless.json/table.rel")]
    public void ExportRejectsConflictingDestinationsBeforeWriting(string first,string second){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var db=NativeWorkflow.Database();
        var definition=db with{Source=db.Source with{Files=[new(first,"first"),new(second,"second")]}};
        var error=Assert.Throws<ManagementException>(()=>Seamless.Management.SourceArchive.Export(directory,new(definition,1,1)));
        Assert.Equal("InvalidRequest",error.Code);
        Assert.False(Directory.Exists(directory));
    }
    [Fact]public void ExportImport(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));var definition=NativeWorkflow.Database();Seamless.Management.SourceArchive.Export(directory,new(definition,8,12));
        var path=Path.Combine(directory,"schema.cs");File.AppendAllText(path,"\n// edited externally");var imported=Seamless.Management.SourceArchive.Import(Path.Combine(directory,"definition.seamless.json"));Assert.Equal(8,imported.BaseVersion);Assert.Equal(12,imported.DraftRevision);Assert.EndsWith("// edited externally",imported.Definition.Source.Files[0].Text);Assert.Throws<IOException>(()=>Seamless.Management.SourceArchive.Export(directory,new(definition,8,12)));
        Assert.Throws<ManagementException>(()=>Seamless.Management.SourceEditor.Validate(definition.Source with{Files=[new("../outside.cs","")]}));Assert.Throws<ManagementException>(()=>Seamless.Management.SourceEditor.Validate(definition.Source with{Files=[new("C:outside.cs","")]}));
    }
}

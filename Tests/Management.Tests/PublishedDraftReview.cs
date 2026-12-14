using Seamless.Management;
using Document=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class PublishedDraftReview{
    [Theory]
    [InlineData(null)]
    [InlineData(5L)]
    [InlineData(6L)]
    public void ConfirmedPublicationUsesTheRemainingDraftInsteadOfTheAppliedRevision(long? revision){
        var (document,published)=Pending();
        var next=revision==6?Edit(published.Definition,"IDE"):published.Definition;
        var remaining=revision is{} value?new Draft(next,"owner",value,4,DateTimeOffset.UtcNow):null;
        document.公開後の下書きを照合(published,remaining);
        Assert.Null(document.未確定操作);
        Assert.Equal(4,document.基準版);
        Assert.Equal(revision??0,document.下書き版);
        Assert.Equal(next.Hash(),document.定義.Hash());
        Assert.Equal(revision==6,document.未適用か);
        Assert.False(document.未保管か);
        Assert.Equal(published.ArtifactHash,document.公開成果物ハッシュ);
    }

    [Fact]
    public void ReconciliationKeepsChangesFromBothEditorsAndRejectsMismatchedReplies(){
        var (document,published)=Pending();
        var local=Edit(published.Definition,"Manager");
        var remote=new Draft(Edit(published.Definition,"IDE"),"owner",6,4,DateTimeOffset.UtcNow);
        document.下書き定義を変更(local);
        Assert.Throws<InvalidOperationException>(()=>document.公開後の下書きを照合(published,remote with{BaseVersion=3}));
        Assert.NotNull(document.未確定操作);
        Assert.Equal(3,document.基準版);
        Assert.Equal(5,document.下書き版);
        Assert.Equal(local.Hash(),document.定義.Hash());
        document.公開後の下書きを照合(published,remote);
        Assert.Equal(local.Hash(),document.定義.Hash());
        Assert.True(document.未保管か);
        Assert.Equal(remote,document.競合した下書き);
    }

    private static (Document,DefinitionVersion) Pending(){
        var definition=Seamless.Management.DatabaseDesigner.Empty("db","Sales");
        var initial=new DefinitionVersion(definition,3,"owner",DateTimeOffset.UtcNow,"old");
        var next=Edit(definition,"applied");
        var document=new Document(new("db","Sales","db",3,"old",false),initial,new(next,"owner",5,3,DateTimeOffset.UtcNow)){
            未確定操作=new("db",5,"token",Guid.NewGuid()){Snapshot=new(next,5,3),BundleHash="new"}
        };
        return (document,new(next,4,"owner",DateTimeOffset.UtcNow,"new"){AppliedDraftRevision=5});
    }

    private static Definition Edit(Definition definition,string editor)=>definition with{
        Source=definition.Source with{Files=[..definition.Source.Files,new(editor+".cs","// "+editor)]}
    };
}

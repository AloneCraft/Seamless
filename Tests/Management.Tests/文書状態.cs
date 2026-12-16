using Seamless.Management;
using 設計器=Seamless.Management.DatabaseDesigner;
using モデル=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class 文書状態{
    private sealed class 生成確認:Seamless.Management.Components.I生成ソース取得{
        internal readonly List<(SourceSnapshot 入力,CancellationToken 取消,TaskCompletionSource<GeneratedSourceFile[]> 応答)> 要求=[];
        public Task<GeneratedSourceFile[]> 取得Async(SourceSnapshot ソース,CancellationToken 取消){
            var 応答=new TaskCompletionSource<GeneratedSourceFile[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            this.要求.Add((ソース,取消,応答));
            return 応答.Task;
        }
    }
    [Fact]public async Task 生成中の配列変更は旧入力を保ったまま新しい要求に切り替える(){
        var 定義=設計器.EmptyManagedDatabase("db","Sample");
        var 状態=new モデル(new("db","Sample","db",1,"",false),new(定義,1,"owner",DateTimeOffset.UtcNow),null);
        var 取得=new 生成確認();
        var 初回=状態.生成ソースを用意Async(取得,default);
        Assert.Same(初回,状態.生成ソースを用意Async(取得,default));
        var 元=Assert.Single(取得.要求);
        var ファイル=状態.定義.Source.Files[0];
        状態.定義.Source.Files[0]=ファイル with{Text=ファイル.Text+"\n// next"};
        var 次=状態.生成ソースを用意Async(取得,default);
        Assert.Equal(ファイル,元.入力.Files[0]);
        Assert.True(元.取消.IsCancellationRequested);
        Assert.Equal(2,取得.要求.Count);
        取得.要求[1].応答.SetResult([new("Generated","A.g.cs","new")]);
        元.応答.SetResult([new("Generated","A.g.cs","old")]);
        Assert.Equal("new",Assert.Single(await 次).Text);
        Assert.Same(次,状態.生成ソースを用意Async(取得,default));
        状態.生成ソースを解放();
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void 同じ配列の編集を構造に反映し公開版は変えない(bool 再公開){
        var 定義=設計器.EmptyManagedDatabase("db","Sample");
        var 状態=new モデル(new("db","Sample","db",1,"",false),new(定義,1,"owner",DateTimeOffset.UtcNow),null);
        if(再公開){状態.公開完了(2);}
        Assert.Same(状態.公開オブジェクト一覧,状態.オブジェクト);
        var 追加=設計器.Apply(状態.定義,new("Items","",[new("Id","int",true)],[]));
        状態.定義.Source.Files[0]=追加.Source.Files[0];
        Assert.Contains(状態.オブジェクト,item=>item.Name=="Items");
        Assert.DoesNotContain(状態.公開オブジェクト一覧,item=>item.Name=="Items");
        Assert.Equal(定義.Source.Files[0],状態.比較元ソース()!.Files[0]);
    }

    [Fact]public void 同じDBの改名前後で主ファイルを比較し保存先は変更しない(){
        var local=設計器.EmptyManagedDatabase("db","LocalDb");
        var saved=設計器.EmptyManagedDatabase("db","OtherDb");
        var state=new モデル(new("db:db","LocalDb","db",0,"",false),null,new(local,"owner",1,0,DateTimeOffset.UtcNow));
        state.競合した下書き=new(saved,"owner",2,0,DateTimeOffset.UtcNow);
        var original=Assert.Single(saved.Source.Files);
        var baseline=state.比較元ソース()!;
        Assert.Equal(new SourceFile("LocalDb.cs",original.Text),Assert.Single(baseline.Files));
        Assert.Same(baseline,state.比較元ソース());
        state.下書き定義を変更(設計器.EmptyManagedDatabase("db","RenamedDb"));
        Assert.Equal(new SourceFile("RenamedDb.cs",original.Text),Assert.Single(state.比較元ソース()!.Files));
        Assert.Equal("OtherDb.cs",Assert.Single(saved.Source.Files).Path);
        state.下書き定義を変更(local with{Source=local.Source with{Files=[..local.Source.Files,new("OtherDb.cs","// extra")]}});
        Assert.Equal("OtherDb.cs",Assert.Single(state.比較元ソース()!.Files).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 保管版の競合を確認しても編集中の定義を保持できる(bool 編集中か){
        var 基準=設計器.EmptyManagedDatabase("db","sample");
        var 初期=new Draft(基準,"owner",1,0,DateTimeOffset.UtcNow);
        var 状態=new モデル(new("db","sample","db",0,"",false),null,初期);
        var 新しい保管=初期 with{Revision=2,Definition=設計器.AddSchema(基準,"Saved")};
        var 編集=設計器.AddSchema(基準,"Editing");
        if(編集中か){状態.定義=編集;}

        Assert.True(状態.下書き版を照合(新しい保管));

        if(編集中か){
            Assert.Same(新しい保管,状態.競合した下書き);
            Assert.Same(編集,状態.定義);
            Assert.Equal(1,状態.下書き版);
            状態.競合した下書きの版を採用(新しい保管);
            Assert.Same(編集,状態.定義);
            Assert.True(状態.未保管か);
        }else{
            Assert.Equal(新しい保管.Definition.Hash(),状態.定義.Hash());
            Assert.False(状態.未保管か);
        }
        Assert.Null(状態.競合した下書き);
        Assert.Equal(2,状態.下書き版);
    }

    [Fact]public void DraftTablesBecomeReadableOnlyAfterPublication(){
        var published=設計器.Empty("db","sample");
        published=設計器.Apply(published,new("Existing","",[new("Id","int",true)],[]));
        var pending=設計器.Apply(published,new("Items","",[new("Id","int",true)],[]));
        var database=new CatalogDatabase("db","sample","db",1,"",false);
        var version=new DefinitionVersion(published,1,"owner",DateTimeOffset.UtcNow);
        var draft=new Draft(pending,"owner",1,1,DateTimeOffset.UtcNow);
        var document=new モデル(database,version,draft);
        Assert.Contains("Items",document.テーブル);
        Assert.True(document.公開済みか("Table","Existing"));
        Assert.False(document.公開済みか("Table","Items"));
        Assert.False(document.公開済みか("Table","dbo.Items"));
        var reopened=new モデル(database,version,draft);
        Assert.False(reopened.公開済みか("Table","Items"));
        document.公開完了(2);
        Assert.True(document.公開済みか("Table","Items"));
        Assert.True(document.公開済みか("Table","Existing"));
    }
    [Fact]public void 同一定義でも異なる成果物を取り込んだときだけ未適用になる(){
        var 定義=設計器.Empty("db","sample");
        var 公開=new DefinitionVersion(定義,1,"owner",DateTimeOffset.UtcNow,"old");
        var 状態=new モデル(new("db","sample","db",1,"",false),公開,new(定義,"owner",3,1,DateTimeOffset.UtcNow));
        var 成果物=new SourceProjectBuild("project","db",3,1,定義.Hash(),定義.Source.Hash(),"db.dll","pe","pdb",Guid.NewGuid(),[]){BundleHash="new"};
        Assert.False(状態.未適用か);
        Assert.Null(状態.検証キー.BundleHash);
        Assert.True(状態.成果物を選択(new(成果物 with{BundleHash=公開.ArtifactHash},DateTimeOffset.UtcNow)));
        Assert.False(状態.未適用か);
        Assert.True(状態.成果物を選択(new(成果物,DateTimeOffset.UtcNow)));
        Assert.True(状態.未適用か);
        Assert.False(状態.定義が未適用か);
        Assert.Equal("定義一致・成果物相違",状態.状態);
        Assert.Equal("old",状態.公開成果物ハッシュ);
        Assert.False(状態.未保管か);
        Assert.Equal("new",状態.検証キー.BundleHash);
        Assert.Equal(公開.Definition.Hash(),状態.定義.Hash());
        状態.公開完了(2);
        Assert.False(状態.未適用か);
        Assert.Equal("new",状態.公開成果物ハッシュ);
        Assert.Null(状態.選択成果物);
        Assert.True(状態.成果物を選択(new(成果物 with{BaseVersion=2},DateTimeOffset.UtcNow)));
        Assert.False(状態.未適用か);
    }
    [Fact]public void 成果物の下書き束縛とプレビューを編集と公開に追従させる(){
        var 定義=設計器.Empty("db","sample");
        var 状態=new モデル(new("db","sample","db",1,"",false),new(定義,1,"owner",DateTimeOffset.UtcNow),new(定義,"owner",3,1,DateTimeOffset.UtcNow));
        var 成果物=new SourceProjectBuild("project","db",3,1,状態.定義.Hash(),状態.定義.Source.Hash(),"db.dll","pe","pdb",Guid.NewGuid(),[]){BundleHash="bundle"};
        Assert.False(状態.成果物を選択(new(成果物 with{DraftRevision=2},DateTimeOffset.UtcNow)));
        Assert.Null(状態.選択成果物);
        Assert.True(状態.成果物を選択(new(成果物,DateTimeOffset.UtcNow)));
        Assert.Equal("bundle",状態.検証キー.BundleHash);
        var 確認=new ChangePreview("token","db",3,1,[],[],true,[]){BundleHash="bundle"};
        Assert.False(状態.プレビューを設定(状態.定義,確認 with{BundleHash="other"}));
        Assert.True(状態.プレビューを設定(状態.定義,確認));
        var 元=状態.定義;
        状態.定義=元 with{Source=元.Source with{Revision="changed"}};
        Assert.Null(状態.選択成果物);Assert.Null(状態.検証キー.BundleHash);
        状態.定義=元;
        Assert.Equal("bundle",状態.検証キー.BundleHash);
        状態.公開完了(2);
        Assert.Null(状態.選択成果物);Assert.Null(状態.検証キー.BundleHash);Assert.Null(状態.プレビュー);
    }
    [Fact]public void 公開済みの移行設定を次の編集へ持ち越さない(){
        var 定義=設計器.Empty("db","sample");
        定義=設計器.Apply(定義,new("Items","",[new("Id","int",true),new("Name","string",false)],[]));
        var DB=new CatalogDatabase("db","sample","db",1,"",false);
        var 公開=new DefinitionVersion(定義,1,"owner",DateTimeOffset.UtcNow);
        var 下書き=new Draft(定義,"owner",1,0,DateTimeOffset.UtcNow);
        var 状態=new モデル(DB,公開,下書き);
        Assert.Null(状態.定義.Migration);
        Assert.False(状態.未適用か);
        Assert.False(状態.未保管か);
        Assert.Equal(1,状態.基準版);
        var 設計=設計器.Read(状態.定義,"Items");
        var 列=設計.Columns.Select(列=>{if(列.Name=="Name"){return 列 with{Name="DisplayName"};}return 列;}).ToArray();
        状態.定義=設計器.Apply(状態.定義,設計 with{Columns=列});
        var 移行=Assert.Single(状態.定義.Migration!.Tables);
        Assert.Equal("Name",Assert.Single(移行.Columns,列=>列.Target=="DisplayName").Source);
        Assert.True(状態.未適用か);
        状態.公開完了(2);
        Assert.Null(状態.定義.Migration);
        Assert.False(状態.未適用か);
        Assert.False(状態.未保管か);
        Assert.Equal(2,状態.基準版);
    }
    [Fact]public void 保管中に追加された編集を保存応答で上書きしない(){
        var 定義=設計器.Empty("db","sample");
        var 公開=new DefinitionVersion(定義,1,"owner",DateTimeOffset.UtcNow);
        var 状態=new モデル(new("db","sample","db",1,"",false),公開,null);
        var 保存対象=状態.定義;
        var 編集=保存対象 with{Source=保存対象.Source with{Files=[new("Database.cs",保存対象.Source.Files[0].Text+"\n//追加の編集")]}};
        状態.定義=編集;
        状態.保管完了(保存対象,new(保存対象,"owner",2,1,DateTimeOffset.UtcNow));
        Assert.Same(編集,状態.定義);
        Assert.True(状態.未保管か);
        Assert.Equal(2,状態.下書き版);
        var 確認=new ChangePreview("token","db",2,1,[],[],true,[]);
        Assert.False(状態.プレビューを設定(保存対象,確認));
        Assert.Null(状態.プレビュー);
        Assert.True(状態.プレビューを設定(編集,確認));
    }
    [Fact]public void 未適用の下書きは移行設定と基準版を保持する(){
        var 定義=設計器.Empty("db","sample");
        var 編集=設計器.Apply(定義,new("Items","",[new("Id","int",true)],[]));
        var 状態=new モデル(new("db","sample","db",3,"",false),new(定義,3,"owner",DateTimeOffset.UtcNow),new(編集,"owner",4,2,DateTimeOffset.UtcNow));
        Assert.NotNull(状態.定義.Migration);
        Assert.True(状態.未適用か);
        Assert.False(状態.未保管か);
        Assert.Equal(2,状態.基準版);
    }
}

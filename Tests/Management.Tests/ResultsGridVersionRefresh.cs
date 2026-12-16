using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Grid=Seamless.Management.Components.結果グリッド;

namespace Management.Tests;

public sealed class ResultsGridVersionRefresh{
    [Fact]public async Task PublishedVersionChangeRefreshesColumnsAndRowsOnlyOnce(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{var grid=await fixture.Render();Assert.Equal(1,fixture.Reads);await grid.SetParametersAsync(Parameters(2));Assert.Equal(2,fixture.Reads);Assert.Equal(2L,Get(grid,"版"));Assert.Equal(3,((IList)Get(grid,"列一覧")!).Count);await grid.SetParametersAsync(Parameters(2));Assert.Equal(2,fixture.Reads);});
    }
    [Fact]public async Task NewVersionPreservesPendingInsertUpdateAndDeleteUntilExplicitDiscard(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();var row=((IList)Get(grid,"行一覧")!)[0]!;var edits=(Dictionary<string,string?>)row.GetType().GetProperty("Values")!.GetValue(row)!;edits["Value"]="99";row.GetType().GetProperty("削除予定か")!.SetValue(row,true);
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            await grid.SetParametersAsync(Parameters(2));Assert.Equal(1,fixture.Reads);Assert.Equal("99",edits["Value"]);Assert.True((bool)row.GetType().GetProperty("削除予定か")!.GetValue(row)!);Assert.Single((IList)Get(grid,"新規行")!);
            await grid.保存実行Async();await grid.再読込Async();Assert.Equal(0,fixture.Writes);Assert.Equal(1,fixture.Reads);Assert.Equal("99",edits["Value"]);
            await grid.変更取消();Assert.Equal(2,fixture.Reads);Assert.Equal(2L,Get(grid,"版"));Assert.Empty((IList)Get(grid,"新規行")!);Assert.False((bool)Get(grid,"版更新待ちか")!);
        });
    }
    [Theory][InlineData(true)][InlineData(false)]
    public async Task FailedDefinitionRefreshCannotAcceptEditsOrPagesFromDiscardedVersion(bool published){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(1) with{HasMore=true,NextCursor=new(1,new string('A',64))});
            var grid=await fixture.Render();
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            if(published){await grid.SetParametersAsync(Parameters(2));}else{grid.定義更新を通知();}
            fixture.Operations.Read=(_,_)=>Task.FromException<TableRows>(new IOException("通信切断"));
            await grid.変更取消();
            Assert.Contains("通信切断",System.Net.WebUtility.HtmlDecode(fixture.Markup));
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","3");
            Assert.False(grid.保存可能か);
            Assert.DoesNotContain("data-grid-add",fixture.Markup);
            var reads=0;
            var version=published?2L:1L;
            fixture.Operations.Read=(_,_)=>{reads++;return Task.FromResult(Page(version));};
            await grid.次ページ読込Async();
            Assert.Equal(0,reads);
            await grid.再読込Async();
            Assert.Equal(version,grid.保存する版);
            Assert.Contains("data-grid-add",fixture.Markup);
            Assert.Equal(0,grid.変更件数);
        });
    }
    [Fact]public async Task HidingDuringDefinitionRefreshKeepsEditsBlockedUntilReconciled(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            await grid.SetParametersAsync(Parameters(2));
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Operations.Read=(_,_)=>pending.Task;
            var loading=(Task)Invoke(grid,"新しい定義を読込Async")!;
            await grid.SetParametersAsync(Parameters(2,false));
            await grid.SetParametersAsync(Parameters(2));
            pending.SetResult(Page(2));
            await loading;
            Assert.False(grid.保存可能か);
            Assert.Equal(1,grid.変更件数);
            var choices=System.Net.WebUtility.HtmlDecode(fixture.Markup);
            Assert.Contains("入力を保持して新しい定義を読み込む",choices);
            Assert.Contains("未保存の変更を破棄して再読込",choices);
            Assert.DoesNotContain("data-grid-save",choices);
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(2));
            await (Task)Invoke(grid,"新しい定義を読込Async")!;
            Assert.True(grid.保存可能か);
            Assert.Equal(2L,grid.保存する版);
        });
    }
    [Fact]public async Task BatchUndoWaitsForDefinitionRefresh(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            await grid.SetParametersAsync(Parameters(2));
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Operations.Read=(_,_)=>pending.Task;
            var loading=(Task)Invoke(grid,"新しい定義を読込Async")!;
            await grid.変更取消();
            pending.SetResult(Page(2));
            await loading;
            Assert.Equal(1,grid.変更件数);
            await grid.変更取消();
            Assert.Equal(0,grid.変更件数);
        });
    }
    [Fact]public async Task RetainingEditsChecksRemovedColumnsEvenWhenDeletionIsPending(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            var row=((IList)Get(grid,"行一覧")!)[0]!;
            Invoke(grid,"行セル変更",row,"Value","99");
            row.GetType().GetProperty("削除予定か")!.SetValue(row,true);
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(2) with{Columns=[new("Id","int")]});
            await grid.SetParametersAsync(Parameters(2));
            await (Task)Invoke(grid,"新しい定義を読込Async")!;
            Assert.Contains("Value",(string)Get(grid,"案内")!);
            await grid.SetParametersAsync(Parameters(2));
            Assert.Contains("編集中の列「Value」",System.Net.WebUtility.HtmlDecode(fixture.Markup));
            Assert.False(grid.保存可能か);
            Assert.Equal(1L,grid.保存する版);
            Assert.Equal(0,fixture.Writes);
        });
    }
    [Theory][InlineData("lost")][InlineData("id")][InlineData("version")][InlineData("count")]
    public async Task UnconfirmedCommitKeepsInputAndRequiresRefreshBeforeAnotherWrite(string fault){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"行セル変更",((IList)Get(grid,"行一覧")!)[0],"Value","99");
            var sent=Guid.Empty;
            fixture.Operations.Commit=batch=>{
                fixture.Writes++;
                sent=batch.OperationId;
                if(fault=="lost"){throw new EndOfStreamException("接続が切れました");}
                return Task.FromResult(new TableRowCommit(fault=="version"?2:1,fault=="id"?Guid.NewGuid():sent,fault=="count"?0:1));
            };
            await grid.保存実行Async();
            Assert.Equal(1,grid.変更件数);
            Assert.False(grid.保存可能か);
            Assert.Contains(sent.ToString(),fixture.Markup);
            await grid.SetParametersAsync(Parameters(1,false));
            await grid.SQL更新後の再読込Async();
            await grid.SetParametersAsync(Parameters(1));
            Assert.Equal(1,fixture.Reads);
            Assert.False(grid.保存可能か);
            Assert.Contains(sent.ToString(),fixture.Markup);
            await grid.保存実行Async();
            Assert.Equal(1,fixture.Writes);
            fixture.Operations.Read=(_,_)=>Task.FromException<TableRows>(new IOException("読込失敗"));
            await grid.再読込Async();
            Assert.False(grid.保存可能か);
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(1));
            await grid.再読込Async();
            Assert.True(grid.保存可能か);
            Assert.Equal(99,Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Value").GetInt32());
            Assert.Equal(1,fixture.Writes);
        });
    }
    [Fact]public async Task RefreshAfterLostReplyRecognizesTheStoredEditWithoutSendingAgain(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"行セル変更",((IList)Get(grid,"行一覧")!)[0],"Value","99");
            fixture.Operations.Commit=batch=>{
                fixture.Writes++;
                var stored=Assert.Single(batch.Changes).Values!.Value;
                fixture.Operations.Read=(_,_)=>{
                    var page=Page(1);
                    return Task.FromResult(page with{Rows=[page.Rows[0] with{Values=stored}]});
                };
                throw new EndOfStreamException();
            };
            await grid.保存実行Async();
            Assert.False(grid.保存可能か);
            await grid.再読込Async();
            Assert.Equal(0,grid.変更件数);
            await grid.保存実行Async();
            Assert.Equal(1,fixture.Writes);
        });
    }
    [Fact]public async Task SavedRowsAreNotResentWhenRefreshingTheViewFails(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            fixture.Operations.Read=(_,_)=>Task.FromException<TableRows>(new ManagementException("Read","接続が切れました"));
            await grid.保存実行Async();
            Assert.Equal(0,grid.変更件数);
            Assert.False(grid.保存可能か);
            var message=(string)Get(grid,"案内")!;
            Assert.Contains("保存しました",message);
            Assert.Contains("接続が切れました",message);
            Assert.Contains("再読込",message);
            Assert.Equal("warning",Get(grid,"完了音"));
            await grid.保存実行Async();
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(1));
            await grid.再読込Async();
            Assert.Equal(1,fixture.Writes);
            Assert.Equal("",Get(grid,"案内"));
            Assert.False((bool)Get(grid,"エラーか")!);
        });
    }
    [Fact]public async Task BatchClearsAllCommittedEditsBeforeRefreshingAndDefersHiddenTables(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var first=await fixture.Render("First");
            var second=await fixture.Render("Second");
            Grid[] grids=[first,second];
            foreach(var grid in grids){
                Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            }
            await second.SetParametersAsync(Parameters(1,false,"Second"));
            var changes=grids.Select(grid=>grid.保存する変更()).ToArray();
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads=new List<string>();
            fixture.Operations.Read=(request,_)=>{
                reads.Add(request.Table);
                return request.Table=="First"?pending.Task:Task.FromResult(Page(1));
            };
            foreach(var grid in grids){grid.保存開始();}
            var refresh=Grid.一括保存反映Async(grids,new(1,Guid.NewGuid(),2),changes);
            Assert.False(refresh.IsCompleted);
            Assert.All(grids,grid=>Assert.Equal(0,grid.変更件数));
            pending.SetException(new ManagementException("Read","接続が切れました"));
            var result=await refresh;
            foreach(var grid in grids){grid.保存終了();}
            Assert.True(result.警告か);
            Assert.Contains("2 行の変更を保存しました",result.案内);
            Assert.Contains("First",result.案内);
            Assert.DoesNotContain("Second",result.案内);
            Assert.Equal(new[]{"First"},reads);
            await second.SetParametersAsync(Parameters(1,true,"Second"));
            await second.SetParametersAsync(Parameters(1,true,"Second"));
            Assert.Equal(new[]{"First","Second"},reads);
            Assert.Equal(0,fixture.Writes);
        });
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task SqlRowChangesRefreshEditedCellsWithoutInventingAPublication(bool conflict){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"行セル変更",((IList)Get(grid,"行一覧")!)[0],"Value","99");
            await grid.SetParametersAsync(Parameters(1,false));
            var page=Page(1);
            if(conflict){
                page=page with{Rows=[page.Rows[0] with{Values=JsonSerializer.SerializeToElement(new{Id=1,Value=22}),Stamp=new('D',64)}]};
            }
            fixture.Operations.Read=(_,_)=>{fixture.Reads++;return Task.FromResult(page);};
            await grid.SQL更新後の再読込Async();
            await grid.SQL更新後の再読込Async();
            Assert.Equal(1,fixture.Reads);
            await grid.SetParametersAsync(Parameters(1));
            await grid.SetParametersAsync(Parameters(1));
            Assert.DoesNotContain("公開版が更新されました",System.Net.WebUtility.HtmlDecode(fixture.Markup));
            Assert.Equal(2,fixture.Reads);
            Assert.Equal(1,grid.変更件数);
            Assert.Equal(!conflict,grid.保存可能か);
            Assert.Equal(conflict,fixture.Markup.Contains("aria-invalid=\"true\"",StringComparison.Ordinal));
            Assert.Contains(">99</textarea>",fixture.Markup);
        });
    }
    [Fact]public async Task HidingDuringSqlRefreshDoesNotConsumeTheRefreshRequest(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Operations.Read=(_,_)=>pending.Task;
            var loading=grid.SQL更新後の再読込Async();
            await grid.SetParametersAsync(Parameters(1,false));
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(1) with{Rows=[]});
            await grid.SetParametersAsync(Parameters(1));
            pending.SetResult(Page(1));
            await loading;
            Assert.Empty((IList)Get(grid,"行一覧")!);
        });
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task ReturningAfterAnInterruptedReadCanContinuePagingWithoutLosingEdits(bool nextPage){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var cursor=new TableRowCursor(1,new string('A',64));
            fixture.Operations.Read=(_,_)=>Task.FromResult(Page(1) with{HasMore=true,NextCursor=cursor});
            var grid=await fixture.Render();
            Invoke(grid,"行セル変更",((IList)Get(grid,"行一覧")!)[0],"Value","99");
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken interrupted=default;
            fixture.Operations.Read=(_,token)=>{interrupted=token;return pending.Task;};
            var loading=nextPage?grid.次ページ読込Async():grid.再読込Async();
            await grid.SetParametersAsync(Parameters(1,false));
            Assert.True(interrupted.IsCancellationRequested);
            await grid.SetParametersAsync(Parameters(1));
            TableRowCursor? requested=null;
            fixture.Operations.Read=(request,token)=>{
                requested=request.Cursor;
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Page(1) with{Rows=[new(JsonSerializer.SerializeToElement(new{Id=2}),
                    JsonSerializer.SerializeToElement(new{Id=2,Value=20}),new('D',64))]});
            };
            await grid.次ページ読込Async();
            pending.SetResult(Page(1) with{Rows=[]});
            await loading;
            Assert.Equal(cursor,requested);
            Assert.Contains(">20</textarea>",fixture.Markup);
            Assert.Equal(99,Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Value").GetInt32());
        });
    }
    [Fact]public async Task HiddenGridLoadsTheLatestVersionWhenItBecomesVisible(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{var grid=await fixture.Render();await grid.SetParametersAsync(Parameters(2,false));Assert.Equal(1,fixture.Reads);await grid.SetParametersAsync(Parameters(2));Assert.Equal(2,fixture.Reads);Assert.Equal(2L,Get(grid,"版"));});
    }
    [Fact]public async Task LateOldVersionResponseCannotReplaceTheNewerPublishedPage(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);CancellationToken old=default;
            fixture.Operations.Read=(request,token)=>{if(request.ExpectedVersion==2){old=token;return pending.Task;}return Task.FromResult(Page(request.ExpectedVersion??1));};
            var loading=grid.SetParametersAsync(Parameters(2));await grid.SetParametersAsync(Parameters(3));Assert.True(old.IsCancellationRequested);pending.SetResult(Page(2));await loading;Assert.Equal(3L,Get(grid,"版"));
        });
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task RefreshAfterCommitFollowsTheVisiblePublicationEvenWhenAnOldReadFinishesLast(bool reopen){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();
            Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");
            var old=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads=new List<long?>();
            fixture.Operations.Read=(request,_)=>{
                reads.Add(request.ExpectedVersion);
                return reads.Count==1?old.Task:Task.FromResult(Page(request.ExpectedVersion!.Value));
            };
            var saving=grid.保存実行Async();
            Assert.False(saving.IsCompleted);
            Assert.Equal(0,grid.変更件数);
            if(reopen){await grid.SetParametersAsync(Parameters(1,false));}
            var latest=reopen?1L:2L;
            await grid.SetParametersAsync(Parameters(latest));
            old.SetResult(Page(1) with{Rows=[]});
            await saving;
            Assert.Equal(new long?[]{1,latest},reads);
            Assert.Equal(latest,grid.保存する版);
            Assert.Contains(">10</textarea>",fixture.Markup);
            await grid.保存実行Async();
            Assert.Equal(1,fixture.Writes);
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task BatchDoesNotRestartAClosedOrAlreadyUpdatedTableWhileAnotherIsRefreshing(bool closed){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            Grid[] grids=[await fixture.Render("First"),await fixture.Render("Second")];
            foreach(var grid in grids){Invoke(grid,"新規行セル変更",Get(grid,"次の新規行"),"Id","2");}
            var changes=grids.Select(grid=>grid.保存する変更()).ToArray();
            foreach(var grid in grids){grid.保存開始();}
            var pending=new TaskCompletionSource<TableRows>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads=new List<string>();
            fixture.Operations.Read=(request,_)=>{
                reads.Add(request.Table);
                return request.Table=="First"?pending.Task:Task.FromResult(Page(request.ExpectedVersion!.Value));
            };
            var saving=Grid.一括保存反映Async(grids,new(1,Guid.NewGuid(),2),changes);
            if(closed){grids[1].Dispose();}
            else{await grids[1].SetParametersAsync(Parameters(2,true,"Second"));Assert.Equal(2L,grids[1].保存する版);}
            pending.SetResult(Page(1));
            await saving;
            foreach(var grid in grids){grid.保存終了();}
            Assert.Equal(closed?new[]{"First"}:new[]{"First","Second"},reads);
            Assert.All(grids,grid=>Assert.Equal(0,grid.変更件数));
        });
    }

    [Fact]public async Task VersionChangeDuringAConfirmedSaveFinishesTheSaveAndThenRefreshes(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            var grid=await fixture.Render();var row=((IList)Get(grid,"行一覧")!)[0]!;((Dictionary<string,string?>)row.GetType().GetProperty("Values")!.GetValue(row)!)["Value"]="99";
            var pending=new TaskCompletionSource<TableRowCommit>(TaskCreationOptions.RunContinuationsAsynchronously);TableRowBatch? batch=null;fixture.Operations.Commit=value=>{batch=value;return pending.Task;};
            var saving=grid.保存実行Async();await grid.SetParametersAsync(Parameters(2));Assert.True((bool)Get(grid,"保存中か")!);pending.SetResult(new(1,batch!.OperationId,1));await saving;Assert.False((bool)Get(grid,"保存中か")!);Assert.Equal(2L,Get(grid,"版"));Assert.False((bool)Get(grid,"版更新待ちか")!);
        });
    }
    [Fact]public async Task NullableCellsSeparateNullFromEmptyTextAndOfferADatePicker(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            fixture.Operations.Read=(request,_)=>Task.FromResult(new TableRows(request.ExpectedVersion??1,[
                new(JsonSerializer.SerializeToElement(new{Id=1}),JsonSerializer.SerializeToElement(new{Id=1,Note=(string?)null,Due=new DateOnly(2026,11,29)}),new('C',64))],false,[
                new("Id","System.Int32"),new("Note","System.String"){IsNullable=true},new("Due","System.Nullable`1[System.DateOnly]"){IsNullable=true}
            ]){KeyMembers=[new("Id","System.Int32")]});
            var grid=await fixture.Render();
            Assert.Contains("type=\"date\"",fixture.Markup,StringComparison.Ordinal);
            Assert.Contains("value=\"2026-11-29\"",fixture.Markup,StringComparison.Ordinal);
            Assert.Contains("placeholder=\"NULL\"",fixture.Markup,StringComparison.Ordinal);
            var row=((IList)Get(grid,"行一覧")!)[0]!;
            Invoke(grid,"行セル変更",row,"Note","");
            Assert.Equal("",Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Note").GetString());
            Invoke(grid,"行セル変更",row,"Due",null);
            Assert.Equal(JsonValueKind.Null,Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Due").ValueKind);
            Invoke(grid,"行セル変更",row,"Due","2026-12-01");
            Assert.Equal("2026-12-01",Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Due").GetString());
            Invoke(grid,"行セル変更",row,"Id","");
            var invalid=Assert.Throws<ManagementException>(()=>grid.保存する変更());
            Assert.Contains("Id",invalid.Message,StringComparison.Ordinal);
            Assert.Equal(0,fixture.Writes);
        });
    }
    [Fact]public async Task ANewVersionReinterpretsPendingTextUsingTheNewColumnType(){
        await using var fixture=new Fixture();await fixture.Run(async()=>{
            fixture.Operations.Read=(request,_)=>{
                if(request.ExpectedVersion!=2){return Task.FromResult(Page(1));}
                return Task.FromResult(new TableRows(2,[
                    new(JsonSerializer.SerializeToElement(new{Id=1}),JsonSerializer.SerializeToElement(new{Id=1,Value="10"}),new('D',64))],false,[
                    new("Id","System.Int32"),new("Value","System.String")
                ]){KeyMembers=[new("Id","System.Int32")]});
            };
            var grid=await fixture.Render();
            var row=((IList)Get(grid,"行一覧")!)[0]!;
            Invoke(grid,"行セル変更",row,"Value","99");
            await grid.SetParametersAsync(Parameters(2));
            Assert.False(grid.保存可能か);
            await(Task)Invoke(grid,"新しい定義を読込Async")!;
            row=((IList)Get(grid,"行一覧")!)[0]!;
            Invoke(grid,"セル競合を解決",row,"Value",true);
            Assert.True(grid.保存可能か);
            Assert.Equal("99",Assert.Single(grid.保存する変更()).Values!.Value.GetProperty("Value").GetString());
            Assert.Equal(2L,grid.保存する版);
        });
    }
    [Fact]
    public async Task RuntimeSchemaChangeRetainsTextAndSendsTheRefreshedRevision(){
        await using var fixture=new Fixture();
        await fixture.Run(async()=>{
            var revision=3L;
            fixture.Operations.Read=(request,_)=>Task.FromResult(Page(request.ExpectedVersion??1) with{RuntimeSchemaRevision=revision});
            TableRowBatch? sent=null;
            fixture.Operations.Commit=batch=>{
                sent=batch;
                if(batch.Changes[0].RuntimeSchemaRevision!=revision){
                    return Task.FromException<TableRowCommit>(new ManagementException("SchemaMismatch","動的表の定義が変わりました。"));
                }
                return Task.FromResult(new TableRowCommit(batch.ExpectedVersion,batch.OperationId,batch.Changes.Length));
            };
            var grid=await fixture.Render();
            Invoke(grid,"行セル変更",((IList)Get(grid,"行一覧")!)[0]!,"Value","0007");
            revision=4;
            await grid.保存実行Async();
            Assert.Equal(3L,Assert.Single(sent!.Changes).RuntimeSchemaRevision);
            Assert.False(grid.保存可能か);
            await (Task)Invoke(grid,"新しい定義を読込Async")!;
            Assert.True(grid.保存可能か);
            var edit=Assert.Single(grid.保存する変更());
            Assert.Equal(4L,edit.RuntimeSchemaRevision);
            Assert.Equal("0007",edit.Values!.Value.GetProperty("Value").GetString());
            await grid.保存実行Async();
            Assert.Equal(4L,Assert.Single(sent!.Changes).RuntimeSchemaRevision);
        });
    }

    private static ParameterView Parameters(long version,bool visible=true,string table="Rows")=>ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","DB"},{"テーブル名",table},{"公開版",version},{"表示中か",visible}});
    private static TableRows Page(long version){var columns=new List<CatalogField>{new("Id","int"),new("Value","int")};if(version>1){columns.Add(new("Note","string?"));}return new(version,[new(JsonSerializer.SerializeToElement(new{Id=1}),JsonSerializer.SerializeToElement(new{Id=1,Value=10,Note=(string?)null}),new('C',64))],false,columns.ToArray()){KeyMembers=[new("Id","int")]};}
    private static object? Get(Grid grid,string name)=>typeof(Grid).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(grid);
    private static object? Invoke(Grid grid,string name,params object?[] args)=>typeof(Grid).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(grid,args);
    private sealed class Fixture:IAsyncDisposable{
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private readonly Capture capture=new();
        internal readonly OperationsProxy Operations;
        internal int Reads,Writes;
        internal Fixture(){var operations=DispatchProxy.Create<IManagementOperations,OperationsProxy>();this.Operations=(OperationsProxy)(object)operations;this.Operations.Read=(request,_)=>{this.Reads++;return Task.FromResult(Page(request.ExpectedVersion??1));};this.Operations.Commit=batch=>{this.Writes++;return Task.FromResult(new TableRowCommit(batch.ExpectedVersion,batch.OperationId,batch.Changes.Length));};this.services=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(operations).AddSingleton(this.capture).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();this.renderer=new(this.services,this.services.GetRequiredService<ILoggerFactory>());}
        internal Task Run(Func<Task> action)=>this.renderer.Dispatcher.InvokeAsync(action);
        private Func<string> markup=default!;
        internal string Markup=>this.markup();
        internal async Task<Grid> Render(string table="Rows"){var component=await this.renderer.RenderComponentAsync<TestGrid>(Parameters(1,table:table));this.markup=component.ToHtmlString;return this.capture.Grid!;}
        public async ValueTask DisposeAsync(){await this.renderer.DisposeAsync();await this.services.DisposeAsync();}
    }
    public sealed class Capture{public Grid? Grid;}
    public sealed class TestGrid:Grid{[Inject]public Capture Capture{get;set;}=default!;protected override void OnInitialized(){this.Capture.Grid=this;}}
    public class OperationsProxy:DispatchProxy{
        internal Func<TableRowsRequest,CancellationToken,Task<TableRows>> Read=default!;
        internal Func<TableRowBatch,Task<TableRowCommit>> Commit=default!;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch{nameof(IManagementOperations.ReadRowsAsync)=>this.Read((TableRowsRequest)args![0]!, (CancellationToken)args[1]!),nameof(IManagementOperations.CommitRowsAsync)=>this.Commit((TableRowBatch)args![0]!),_=>throw new NotSupportedException(method.Name)};
    }
}

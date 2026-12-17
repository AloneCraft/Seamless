using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class SqlEditorCompletion{
    [Theory]
    [InlineData("select a.| from 商品 a","a","a.ID,a.名前,a.単価")]
    [InlineData("select * from 商品 a where exists(select a.| from 注文 b)","a","a.ID,a.名前,a.単価")]
    [InlineData("select * from 商品 a where exists(select a.| from 注文 a)","a","a.ID,a.数量")]
    [InlineData("select * from 商品 a where exists(select | from 注文 b)",null,"b.ID,b.数量,a.名前,a.単価")]
    [InlineData("select b.| from 商品 a where exists(select 1 from 注文 b)","b","")]
    [InlineData("select a.| from (select 名前 as 商品名 from 商品) a","a","a.商品名")]
    [InlineData("select a.| from (select s.* from [販売].[商品] s join 注文 o on s.ID=o.ID) a","a","a.ID,a.名前,a.単価")]
    [InlineData("select * from 商品 a join (select a.| from 注文 b) c on a.ID=c.ID","a","")]
    [InlineData("select * from 商品 a cross apply (select a.| from 注文 b) c","a","a.ID,a.名前,a.単価")]
    [InlineData("with c(番号) as (select ID from 商品), d as (select * from c) select d.| from d","d","d.番号")]
    [InlineData("with c as (select ID from 商品) select * from c; select c.| from 注文 b","c","")]
    [InlineData("select | from 商品 a join 注文 b on a.ID=b.ID",null,"a.ID,a.名前,a.単価,b.ID,b.数量")]
    [InlineData("select * from 商品 a join 注文 b on c.| = b.ID join 商品 c on a.ID=c.ID","c","")]
    public async Task VisibleColumnsFollowQueryScopes(string query,string? qualifier,string expected){
        var caret=query.IndexOf('|');
        var scope=SQLクエリ.補完用問い合わせ(new TSql170Parser(true),query.Remove(caret,1),caret,caret);
        Assert.NotNull(scope.本体);
        var rows=await scope.参照Async(qualifier,(schema,name)=>Task.FromResult<string[]>((schema,name) switch{
            (null or "販売","商品")=>["ID","名前","単価"],(null,"注文")=>["ID","数量"],_=>[]
        }));
        Assert.Equal(expected,string.Join(",",rows.SelectMany(item=>item.Columns.Select(column=>item.Alias+"."+column))));
    }
    [Theory]
    [InlineData("select a.| from 在庫切れ商品 a","在庫切れ商品","a")]
    [InlineData("select * from 商品 a where 在|","商品","a")]
    [InlineData("select count(| from 商品 a","商品","a")]
    public void IncompleteExpressionRetainsTheSourceAndAlias(string query,string name,string alias){
        var caret=query.IndexOf('|');
        var start=caret>0&&query[caret-1]=='在'?caret-1:caret;
        var parsed=SQLクエリ.補完用問い合わせ(new TSql170Parser(true),query.Remove(caret,1),start,caret);
        var table=Assert.IsType<NamedTableReference>(Assert.Single(parsed.本体!.FromClause.TableReferences));
        Assert.Equal(name,table.SchemaObject.BaseIdentifier.Value);
        Assert.Equal(alias,table.Alias.Value);
    }
    [Theory]
    [InlineData("select * from [販売].[在庫|","販売","在庫","[在庫")]
    [InlineData("select * from [販売]]部].[商|品]","販売]部","商","[商品]")]
    [InlineData("select * from humanresources.|","humanresources","","")]
    [InlineData("select * from dbo.X join [HumanResources].em|ployee on 1=1","HumanResources","em","employee")]
    [InlineData("select * from HumanResources.|Employee","HumanResources","","Employee")]
    public void FindsOnlyTheObjectNameAtTheCaret(string input,string schema,string prefix,string replaced){
        var index=input.IndexOf('|',StringComparison.Ordinal);
        var text=input.Remove(index,1);
        var result=SQLクエリ.補完範囲(text,index,new TSql170Parser(true),out _);
        Assert.NotNull(result);
        var (name,filter,start,end)=result.Value;
        Assert.Equal(schema,name);
        Assert.Equal(prefix,filter);
        Assert.Equal(replaced,text[start..end]);
    }

    [Theory]
    [InlineData("select 'from HumanResources.'")]
    [InlineData("select alias.Column")]
    [InlineData("select * -- from HumanResources.")]
    public void LeavesExpressionsAndCommentsAlone(string sql)=>Assert.Null(SQLクエリ.補完範囲(sql,sql.Length,new TSql170Parser(true),out _));

    [Theory]
    [InlineData("SEL|","SEL","SELECT")]
    [InlineData("select * from [dbo].[It|","[It","[Items]")]
    [InlineData("select N'from [dbo].|'","",null)]
    public async Task CompletionEntryPointPreservesTheReplacementRangeAndText(string input,string replaced,string? expected){
        await using var editor=new SQLクエリ();
        ParameterView.FromDictionary(new Dictionary<string,object?>{
            {"DBID","sample"},{"公開版",1L},{"公開構造を取得",(Func<(string[],CatalogObject[])>)(()=>(["dbo"],[new("dbo.Items","Items","dbo","Table","")]))}
        }).SetParameterProperties(editor);
        var caret=input.IndexOf('|',StringComparison.Ordinal);
        var sql=input.Remove(caret,1);
        var result=await editor.SQL補完候補Async(sql,caret);
        if(expected is null){Assert.Null(result);return;}
        var json=JsonSerializer.SerializeToElement(result);
        var start=json.GetProperty("start").GetInt32();
        var end=json.GetProperty("end").GetInt32();
        Assert.Equal(replaced,sql[start..end]);
        Assert.Contains(json.GetProperty("items").EnumerateArray(),item=>item.GetProperty("text").GetString()==expected);
    }
}

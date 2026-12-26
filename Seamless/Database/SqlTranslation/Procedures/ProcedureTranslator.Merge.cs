using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Database.SqlTranslation;

internal sealed partial class ProcedureTranslator{
    // ---- MERGE ----
    /// <summary>
    /// 照合して書く文を、窓口の1回の呼び出しにする。UPDATE と INSERT には分けない。照合が2回になり、行数とトリガーの動く順が変わるため。
    /// 相手の行だけを見る式と、書く表の行だけを見る式は、見える行だけを FROM に置いて読む。名前の探し方が SQL Server と同じになる。
    /// </summary>
    private string Merge(MergeStatement statement){
        var merge=statement.MergeSpecification;
        CheckWrite(merge);
        var work=WorkName(merge.Target) is{} name?this.MergedWork(name,merge):null;
        var (relation,written)=work is null?this.WriteTarget(merge.Target):(work.Relation,"");
        this.CheckRecursion(merge);
        TableReference target=merge.TableAlias is null?merge.Target:merge.Target is VariableTableReference{Variable:var variable}?new VariableTableReference{Variable=variable,Alias=merge.TableAlias}
            :new NamedTableReference{SchemaObject=((NamedTableReference)merge.Target).SchemaObject,Alias=merge.TableAlias};
        var (row,item)=(this.emitter.Variable("row"),this.emitter.Variable("item"));
        // 値と条件を1つの問い合わせとして読む。条件は CASE の中に置き、読んだ後で取り出す。
        var both=new List<ScalarExpression>{Tested(merge.SearchCondition)};
        var source=new List<ScalarExpression>();
        var own=new List<ScalarExpression>();
        var rules=new List<(string Method,List<ScalarExpression> Read,int Test,int Start,IReadOnlyList<CatalogColumn> Columns,IReadOnlyList<ScalarExpression> Values,MergeAction Action)>();
        foreach(var clause in merge.ActionClauses){
            var (method,read)=clause.Condition switch{
                MergeCondition.Matched=>("WhenMatched",both),
                MergeCondition.NotMatched or MergeCondition.NotMatchedByTarget=>("WhenNotMatched",source),
                MergeCondition.NotMatchedBySource=>("WhenNotMatchedBySource",own),
                _=>throw Unsupported(clause,"MERGE のこの WHEN は変換できません。")
            };
            var test=-1;
            if(clause.SearchCondition is{} condition){
                test=read.Count;
                read.Add(Tested(condition));
            }
            var (columns,values)=clause.Action switch{
                UpdateMergeAction update=>Assigned(update),
                InsertMergeAction insert=>Inserted(insert),
                DeleteMergeAction=>([],[]),
                _=>throw Unsupported(clause,"MERGE のこの書き込みは変換できません。")
            };
            rules.Add((method,read,test,read.Count,columns,values,clause.Action));
            read.AddRange(values);
        }
        var pair=this.BindTables([target,merge.TableReference],both);
        // 相手の行を作る式は、相手だけを読む問い合わせから取る。1つの値も読まなくても、相手の行は要る。
        var incoming=this.BindTables([merge.TableReference],source);
        var alone=own.Count==0?null:this.BindTables([target],own);
        var code=new StringBuilder((work is null?$"{Window}.Merge<{relation.RowType}>({written})":work.Local+".Merge()")+$".Using({this.emitter.MergeRows(incoming)},");
        var on=Test(pair,0);
        if(this.emitter.MergeKeys(pair,on,row,item) is{} keys){code.Append($"{row}=>{keys.Row},{item}=>{keys.Item},");}
        code.Append($"({row},{item})=>{this.emitter.MergeTest(on,pair,row,item)})");
        foreach(var rule in rules){
            var bound=ReferenceEquals(rule.Read,both)?pair:ReferenceEquals(rule.Read,source)?incoming:alone!;
            var (first,second)=ReferenceEquals(rule.Read,source)?(item,null):(row,ReferenceEquals(rule.Read,both)?item:null);
            var parameters=second is null?first:$"({first},{second})";
            var values=rule.Values.Select((value,index)=>{
                if(work is not null){return this.MergedValue(bound.Items[rule.Start+index].Expression,rule.Columns[index],value,code=>this.emitter.MergeValue(code,bound,first,second,true));}
                var stored=this.ForColumn(bound.Items[rule.Start+index].Expression,rule.Columns[index],value);
                var code=SqlTypeRules.IsNull(stored.Type)?"null":this.emitter.MergeValue(stored,bound,first,second);
                // 足す行は値の組なので、値の型も書く。
                return rule.Action is InsertMergeAction?CSharpEmitter.Typed(code,SqlTypeRules.IsNull(stored.Type)?"int?":CSharpEmitter.OutputType(stored.Type)):code;
            }).ToArray();
            code.Append($".{rule.Method}({(rule.Test<0?"":$"{parameters}=>{this.emitter.MergeTest(Test(bound,rule.Test),bound,first,second)}")})");
            code.Append(rule.Action switch{
                UpdateMergeAction=>$".Update({string.Join(",",rule.Columns.Select((column,index)=>$"(nameof({relation.RowType}.{column.CSharpName}),{parameters}=>{values[index]})"))})",
                InsertMergeAction=>$".Insert([{string.Join(",",rule.Columns.Select(static column=>CSharpNames.String(column.Name)))}],{parameters}=>{CSharpEmitter.RowValue(values)})",
                _=>".Delete()"
            });
        }
        return code.Append(".Execute()").ToString();

        static ScalarExpression Tested(BooleanExpression condition)=>new SearchedCaseExpression{
            WhenClauses={new SearchedWhenClause{WhenExpression=condition,ThenExpression=new IntegerLiteral{Value="1"}}}
        };
        static BoundExpression Test(BoundSelect bound,int index)=>((BoundCase)bound.Items[index].Expression).Branches[0].When;
        (IReadOnlyList<CatalogColumn>,IReadOnlyList<ScalarExpression>) Assigned(UpdateMergeAction update){
            var columns=new List<CatalogColumn>();
            var values=new List<ScalarExpression>();
            foreach(var clause in update.SetClauses){
                if(clause is not AssignmentSetClause{Variable:null,Column:{} column} assignment){throw Unsupported(clause,"MERGE のこの代入は変換できません。");}
                if(assignment.NewValue is DefaultLiteral&&work is null){throw Unsupported(clause,"DEFAULT を代入する UPDATE は、まだ変換できません。");}
                var changed=Column(relation,column,clause);
                if(work?.Columns.First(item=>item.Column==changed) is{} known){
                    if(known.Number is not null){throw Unsupported(clause,$"番号を自動で付ける列 {changed.Name} は UPDATE で変えられません (本物ではエラー 8102)。");}
                    if(columns.Contains(changed)){throw Unsupported(clause,"同じ列へ2回代入する UPDATE です。");}
                    if(assignment.NewValue is DefaultLiteral){
                        columns.Add(changed);
                        values.Add(known.Default??new NullLiteral());
                        continue;
                    }
                }
                columns.Add(changed);
                // += などの左の列は、相手に同じ名前の列があっても、書く表の列を指す。
                var current=new ColumnReferenceExpression{MultiPartIdentifier=new(){Identifiers={merge.TableAlias??(merge.Target is VariableTableReference{Variable.Name:var name}?new(){Value=name}:((NamedTableReference)merge.Target).SchemaObject.BaseIdentifier),column.MultiPartIdentifier.Identifiers[^1]}}};
                values.Add(Compound(current,assignment.AssignmentKind,assignment.NewValue,clause));
            }
            return(columns,values);
        }
        (IReadOnlyList<CatalogColumn>,IReadOnlyList<ScalarExpression>) Inserted(InsertMergeAction insert){
            if(insert.Source.IsDefaultValues){return Kept([],[]);}
            if(insert.Source is not{RowValues:[var line]}){throw Unsupported(insert,"MERGE のこの書き込みは変換できません。");}
            CatalogColumn[] columns=[..insert.Columns.Select(column=>Column(relation,column,column))];
            if(columns.Length==0){columns=work is null?Unlisted(relation):[..work.Columns.Where(static column=>column.Number is null).Select(static column=>column.Column)];}
            if(line.ColumnValues.Count!=columns.Length){throw Unsupported(line,"INSERT の列と値の数が違います。");}
            // DEFAULT と書いた列は、列を書かないのと同じ。
            var kept=Enumerable.Range(0,columns.Length).Where(index=>line.ColumnValues[index] is not DefaultLiteral).ToArray();
            return Kept([..kept.Select(index=>columns[index])],[..kept.Select(index=>line.ColumnValues[index])]);
        }
        // 作業表は既定値を持たないので、書かない列の既定値も書く。
        (IReadOnlyList<CatalogColumn>,IReadOnlyList<ScalarExpression>) Kept(CatalogColumn[] columns,ScalarExpression[] values){
            if(work is null){return(columns,values);}
            if(columns.Distinct().Count()!=columns.Length){throw Unsupported(merge,"同じ列へ2回書く INSERT です。");}
            // 番号を自分で書く形は、足す行が無くてもエラーになることがあり、その時を実行のときに見分けられない。
            if(work.Columns.Any(column=>column.Number is not null&&columns.Contains(column.Column))){throw Unsupported(merge,"番号を自動で付ける列へ値を書く、表の変数や一時表への MERGE は変換できません。");}
            var missing=work.Columns.Where(column=>column.Default is not null&&!columns.Contains(column.Column)).ToArray();
            return([..columns,..missing.Select(static column=>column.Column)],[..values,..missing.Select(static column=>column.Default!)]);
        }
    }
    private WorkTable MergedWork(string name,MergeSpecification merge){
        var work=this.FindWork(name,merge.Target);
        foreach(var column in work.Columns){CheckWritable(column,merge);}
        if(work.Columns.Any(static column=>column.Number is not null)){
            foreach(var block in this.tries){this.CheckNumbersAfterFailure(block,name,merge);}
        }
        return work;
    }
    // 作業表の行と同じ C# の型を持つ値。
    private string MergedValue(BoundExpression value,CatalogColumn column,TSqlFragment at,Func<BoundExpression,string> emit){
        var stored=this.Stored(value,column,at);
        return CSharpEmitter.Typed(SqlTypeRules.IsNull(stored.Type)?"null":emit(stored),SqlTypeRules.ClrType(column.Type));
    }
    private BoundSelect BindTables(IReadOnlyList<TableReference> tables,IReadOnlyList<ScalarExpression> values){
        var query=new QuerySpecification{FromClause=new()};
        foreach(var table in tables){query.FromClause.TableReferences.Add(table);}
        foreach(var value in values.DefaultIfEmpty(new IntegerLiteral{Value="1"})){query.SelectElements.Add(new SelectScalarExpression{Expression=value});}
        return (BoundSelect)this.binder.BindQuery(query,null);
    }
}

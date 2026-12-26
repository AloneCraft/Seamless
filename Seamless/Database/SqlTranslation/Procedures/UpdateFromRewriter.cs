using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
namespace Seamless.Database.SqlTranslation;

/// <summary>
/// FROM の付いた UPDATE・DELETE と、WITH の名前を直す UPDATE・DELETE を、直す表だけの文に書き直す。
/// 相手の行は、条件では EXISTS、値では1つの値を返す副問い合わせで読む。
/// 1つの行に相手の行が2つ以上あるときは、値が全部同じなら通り、違えば副問い合わせのエラー(512)で止まる。
/// SQL Server は、どの行の値を使うかを約束していないので、黙ってどれかを選ぶことはしない。
/// </summary>
internal sealed class UpdateFromRewriter(TranslationCatalog catalog,SourceDatabase? database,Func<SchemaObjectName,CommonTableExpression?> named,
    Func<TableReference,IReadOnlyList<string>?> workKey,Func<TableReference,CatalogRelation?> workTable){
    private const string Outer="__updated";
    private const string Key="__key";
    private static readonly HashSet<string> clocks=new(["GETDATE","GETUTCDATE","SYSDATETIME","SYSUTCDATETIME","SYSDATETIMEOFFSET","NEWID"],StringComparer.OrdinalIgnoreCase);

    /// <summary>直す表への参照と、列・値・条件。値は、書き直す前の式も一緒に返す。</summary>
    internal sealed record Result(TableReference Target,IReadOnlyList<(ColumnReferenceExpression Column,ScalarExpression Value,ScalarExpression Original)> Values,WhereClause? Where);
    private sealed record Condition(BooleanExpression Test,HashSet<TableReference>? Decides);

    // 訳している文の名前。
    private string verb="UPDATE";

    /// <summary>DELETE は、値の無い UPDATE と同じに書き直す。相手の行が1つでもあれば、1回だけ消す。</summary>
    internal Result Rewrite(UpdateDeleteSpecificationBase update){
        this.verb=update is DeleteSpecification?"DELETE":"UPDATE";
        if(update.Target is not(NamedTableReference or VariableTableReference)){throw Unsupported(update.Target,"この書き込み先は、まだ変換できません。");}
        var written=(TableReferenceWithAlias)update.Target;
        var tables=update.FromClause?.TableReferences.ToList()??[];
        var target=this.Find(written,tables);
        if(target is null){
            // FROM に書いていない表は、FROM の全部の行と組になる。
            target=written;
            if(tables.Count==0||Definition(target) is not null){tables.Add(target);}
        }
        var definition=Definition(target);
        var relation=definition is null&&workTable(target) is{} work?work:this.Table((NamedTableReference?)(definition is null?target:this.Single(definition))!);
        var inFrom=tables.Any(table=>Contains(table,target));
        List<Condition> conditions=[..Split(update.WhereClause?.SearchCondition).Select(static test=>new Condition(test,null))];
        var alias=Name(target)!;
        var originals=((update as UpdateSpecification)?.SetClauses??[]).Select(clause=>clause is AssignmentSetClause{Column:{} column,Variable:null,NewValue:not DefaultLiteral} assignment
            ?(Column:column,Value:ProcedureTranslator.Compound(Qualified(alias,column.MultiPartIdentifier.Identifiers[^1].Value),assignment.AssignmentKind,assignment.NewValue,clause))
            :throw Unsupported(clause,"FROM や WITH を使う UPDATE の中の、変数への代入と DEFAULT は、まだ変換できません。")).ToArray();

        if(definition is null&&this.Optional(tables,target,relation,alias,update.WhereClause) is{} optional){
            return new(Target(target,relation,alias),[..originals.Select(item=>(item.Column,optional(item.Value,item.Column),item.Value))],update.WhereClause);
        }
        var outer=alias;
        if(definition is null){
            List<TableReference>? others=[];
            foreach(var table in tables){
                if(!inFrom||!Contains(table,target)){others.Add(table);continue;}
                if(!this.Remove(table,target,alias,conditions,out var rest)){others=null;break;}
                if(rest is not null){others.Add(rest);}
            }
            // FROM に相手の表が無ければ、普通の UPDATE と同じ。
            if(others is{Count:0}){return new(Target(target,relation,alias),[..originals.Select(static item=>(item.Column,item.Value,item.Value))],Where(conditions.Select(static item=>item.Test)));}
            if(others is not null){
                tables=others;
            }else{
                // 直す表を外せない結合は、同じ表を主キーで結び付ける。
                conditions=[..Split(update.WhereClause?.SearchCondition).Select(static test=>new Condition(test,null))];
                outer=Outer;
            }
        }else{
            outer=Outer;
            tables=[..tables.Select(table=>Replace(table,target,this.Keyed((NamedTableReference)target,definition,relation)))];
        }
        var separate=outer==alias;
        if(!separate){
            var key=this.SingleKey(relation,target)??throw Unsupported(update,$"表 {(relation.IsWorkTable?relation.Name:relation.Schema+"."+relation.Name)} の主キー（整数1列）を確かめられないため、この形の {this.verb} は変換できません。");
            conditions.Add(new(new BooleanComparisonExpression{
                FirstExpression=Qualified(alias,definition is null?key:Key),ComparisonType=BooleanComparisonType.Equals,SecondExpression=Qualified(Outer,key)
            },null));
        }
        foreach(var table in tables){Collect(table,conditions);}
        var unique=this.AtMostOne(tables,conditions,separate?alias:Outer);
        // 直す表だけを見る条件は、外側に書ける。
        var own=separate?conditions.Where(condition=>condition.Decides is null&&OnlyUses(condition.Test,alias)).Select(static condition=>condition.Test).ToArray():[];
        var inside=conditions.Where(condition=>condition.Decides is null&&!own.Contains(condition.Test)).Select(static condition=>condition.Test).ToArray();
        var values=new List<(ColumnReferenceExpression,ScalarExpression,ScalarExpression)>();
        foreach(var (column,value) in originals){
            var stored=definition is null?column:Qualified(outer,Source(definition,column.MultiPartIdentifier.Identifiers[^1].Value,relation,column));
            var used=ColumnsOf(value);
            if(used is{Count:0}){
                if(!Safe(value)){throw Computed(value);}
                values.Add((stored,value,value));
            }else if(separate&&OnlyUses(value,alias)){
                values.Add((stored,value,value));
            }else{
                if(!unique){CheckComparable(relation,stored,value);}
                values.Add((stored,new ScalarSubquery{QueryExpression=Read(tables,inside,value,distinct:!unique)},value));
            }
        }
        var exists=new ExistsPredicate{Subquery=new(){QueryExpression=Read(tables,inside,new IntegerLiteral{Value="1"},distinct:false)}};
        return new(Target(target,relation,outer),values,Where([..own,exists]));
    }

    private static TranslationUnsupportedException Computed(ScalarExpression value)=>
        Unsupported(value,"FROM や WITH を使う UPDATE で、列を使わない計算を入れる形は変換できません。直す行が無くても計算するので、失敗するかどうかが変わります。");
    // 重なりを除いて1つになるかを調べられる型か。文字は、大文字と小文字や後ろの空白だけが違う値を、同じとみなしてしまう。
    private static void CheckComparable(CatalogRelation relation,ColumnReferenceExpression column,ScalarExpression value){
        var type=relation.Columns.FirstOrDefault(item=>Same(item.Name,column.MultiPartIdentifier.Identifiers[^1].Value))?.Type;
        if(type is not null&&!(SqlTypeRules.IsInteger(type)||SqlTypeRules.IsDecimal(type)||type.Name is "bit" or "money" or "smallmoney" or "float" or "real" or "uniqueidentifier"
            or "date" or "datetime" or "datetime2" or "smalldatetime" or "time" or "datetimeoffset")){
            throw Unsupported(value,"UPDATE の相手の行が1つに決まるか分からないときは、文字や2進の列へ値を入れられません。相手の主キーか、GROUP BY の列の全部を、結合の条件に書いてください。");
        }
    }

    private string? SingleKey(CatalogRelation relation,TableReference reference)=>relation.IsWorkTable
        ?workKey(reference) is [var own]&&SqlTypeRules.IsInteger(relation.Columns.First(column=>Same(column.Name,own)).Type)?own:null
        :database?.IntegralKey(relation) is [var key]?key:null;

    // ---- 直す表を探す ----
    private CommonTableExpression? Definition(TableReference reference)=>reference is NamedTableReference{SchemaObject:{} name}?named(name):null;
    private TableReferenceWithAlias? Find(TableReferenceWithAlias written,IReadOnlyList<TableReference> tables){
        List<TableReferenceWithAlias> all=[];
        foreach(var table in tables){Leaves(table,leaf=>{if(leaf is NamedTableReference or VariableTableReference){all.Add((TableReferenceWithAlias)leaf);}});}
        if(written is VariableTableReference{Variable.Name:var variable}){
            return all.Where(leaf=>leaf is VariableTableReference item&&Same(item.Variable.Name,variable)).ToArray() switch{
                []=>null,[var one]=>one,_=>throw Unsupported(written,"どの表を直すのかが決まりません。")
            };
        }
        var name=((NamedTableReference)written).SchemaObject;
        if(name.Identifiers.Count==1&&all.Where(leaf=>Same(leaf.Alias?.Value,name.BaseIdentifier.Value)).Take(2).ToArray() is [var aliased]){return aliased;}
        var leaves=all.OfType<NamedTableReference>();
        var same=leaves.Where(leaf=>Same(leaf.SchemaObject.BaseIdentifier.Value,name.BaseIdentifier.Value)
            &&(named(leaf.SchemaObject) is{} query?ReferenceEquals(query,named(name)):named(name) is null&&Same(leaf.SchemaObject.SchemaIdentifier?.Value??catalog.DefaultSchema,name.SchemaIdentifier?.Value??catalog.DefaultSchema))).ToArray();
        if(same.Where(static leaf=>leaf.Alias is null).ToArray() is [var plain]){return plain;}
        return same.Length switch{0=>null,1=>same[0],_=>throw Unsupported(written,"どの表を直すのかが決まりません。")};
    }
    private CatalogRelation Table(NamedTableReference reference){
        var name=reference.SchemaObject;
        if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null){throw Unsupported(reference,"別のデータベースへの書き込みは変換できません。");}
        if(name.BaseIdentifier.Value.StartsWith('#')){throw Unsupported(reference,"一時表は、まだ変換できません。");}
        if(reference.TableSampleClause is not null||reference.TemporalClause is not null){throw Unsupported(reference,"この書き込み先は、まだ変換できません。");}
        var relation=catalog.Find(name.SchemaIdentifier?.Value??catalog.DefaultSchema,name.BaseIdentifier.Value)??throw Unsupported(reference,$"表 {name.BaseIdentifier.Value} が見つかりません。");
        return relation.IsView?throw Unsupported(reference,$"ビュー {relation.Name} への書き込みは変換できません。"):relation;
    }
    private static TableReference Target(TableReference written,CatalogRelation relation,string alias)=>!relation.IsWorkTable?Target(relation,alias)
        :written is VariableTableReference{Variable:var variable}?new VariableTableReference{Variable=variable,Alias=new(){Value=alias}}
        :new NamedTableReference{SchemaObject=((NamedTableReference)written).SchemaObject,Alias=new(){Value=alias}};
    private static NamedTableReference Target(CatalogRelation relation,string alias)=>new(){
        SchemaObject=new(){Identifiers={new(){Value=relation.Schema},new(){Value=relation.Name}}},Alias=new(){Value=alias}
    };

    // ---- WITH の名前 ----
    // 直す行が分かるように、中の問い合わせへ、元の表の主キーを足す。
    private QueryDerivedTable Keyed(NamedTableReference target,CommonTableExpression definition,CatalogRelation relation){
        var key=this.SingleKey(relation,target)??throw Unsupported(target,$"表 {relation.Schema}.{relation.Name} の主キー（整数1列）を確かめられないため、WITH の名前を使う {this.verb} は変換できません。");
        var source=(QuerySpecification)definition.QueryExpression;
        var query=new QuerySpecification{
            TopRowFilter=source.TopRowFilter,WhereClause=source.WhereClause,OrderByClause=source.OrderByClause,WindowClause=source.WindowClause
        };
        // 中の表の名前が WITH の名前と同じでも、元の表を読む。
        query.FromClause=new(){TableReferences={Target(relation,Name(this.Single(definition)))}};
        foreach(var element in source.SelectElements){query.SelectElements.Add(element);}
        query.SelectElements.Add(new SelectScalarExpression{Expression=Qualified(Name(this.Single(definition)),key),ColumnName=new(){Identifier=new(){Value=Key}}});
        var result=new QueryDerivedTable{QueryExpression=query,Alias=new(){Value=Name(target)}};
        foreach(var column in definition.Columns){result.Columns.Add(column);}
        if(definition.Columns.Count!=0){result.Columns.Add(new(){Value=Key});}
        return result;
    }
    private NamedTableReference Single(CommonTableExpression definition){
        if(definition.QueryExpression is not QuerySpecification{UniqueRowFilter:not UniqueRowFilter.Distinct,GroupByClause:null,HavingClause:null,OffsetClause:null,ForClause:null,
            FromClause.TableReferences:[NamedTableReference table]}){
            throw Unsupported(definition,$"WITH の名前を使う {this.verb} は、中の問い合わせが1つの表を読むだけのときに変換できます。");
        }
        var used=new Tables();
        definition.QueryExpression.Accept(used);
        if(used.Found.Any(item=>named(item.SchemaObject) is{} query&&!(ReferenceEquals(item,table)&&ReferenceEquals(query,definition)))){
            throw Unsupported(definition,$"WITH の名前を使う {this.verb} で、中の問い合わせがほかの WITH の名前を読む形は、まだ変換できません。");
        }
        return table;
    }
    // WITH の列から、元の表の列の名前を求める。
    private static string Source(CommonTableExpression definition,string name,CatalogRelation relation,TSqlFragment at){
        var source=(QuerySpecification)definition.QueryExpression;
        if(definition.Columns.Count==0&&source.SelectElements.OfType<SelectStarExpression>().Any()&&!source.SelectElements.OfType<SelectScalarExpression>().Any(item=>Same(item.ColumnName?.Value,name))){
            return relation.Columns.FirstOrDefault(column=>Same(column.Name,name))?.Name??throw Unsupported(at,$"列 {name} がありません。");
        }
        for(var index=0;index<source.SelectElements.Count;index++){
            if(source.SelectElements[index] is not SelectScalarExpression item){throw Unsupported(at,"* と列の名前の一覧を一緒に使う WITH を直す UPDATE は、まだ変換できません。");}
            var column=(item.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers[^1].Value;
            if(Same(definition.Columns.Count==0?item.ColumnName?.Value??column:definition.Columns[index].Value,name)){
                return column??throw Unsupported(at,$"計算した列 {name} へは書き込めません。");
            }
        }
        throw Unsupported(at,$"列 {name} がありません。");
    }

    // ---- 結合から、直す表を外す ----
    private bool Remove(TableReference table,TableReference target,string alias,List<Condition> conditions,out TableReference? rest){
        rest=null;
        switch(table){
            case var same when ReferenceEquals(same,target):return true;
            case JoinParenthesisTableReference parenthesis:return this.Remove(parenthesis.Join,target,alias,conditions,out rest);
            case UnqualifiedJoin{UnqualifiedJoinType:UnqualifiedJoinType.CrossJoin} cross:{
                var left=Contains(cross.FirstTableReference,target);
                if(!this.Remove(left?cross.FirstTableReference:cross.SecondTableReference,target,alias,conditions,out var side)){return false;}
                var other=left?cross.SecondTableReference:cross.FirstTableReference;
                rest=side is null?other:left?Cross(side,other):Cross(other,side);
                return true;
            }
            case QualifiedJoin join:{
                var left=Contains(join.FirstTableReference,target);
                var (own,other)=left?(join.FirstTableReference,join.SecondTableReference):(join.SecondTableReference,join.FirstTableReference);
                if(join.QualifiedJoinType==QualifiedJoinType.Inner){
                    if(!this.Remove(own,target,alias,conditions,out var side)){return false;}
                    var tests=Split(join.SearchCondition).ToArray();
                    // 直す表を見ない条件は、結合に残す。
                    var kept=side is null?[]:tests.Where(test=>!MayUse(test,alias)).ToArray();
                    conditions.AddRange(tests.Except(kept).Select(static test=>new Condition(test,null)));
                    if(side is null){rest=other;return true;}
                    var (first,second)=left?(side,other):(other,side);
                    rest=kept.Length==0?Cross(first,second):new QualifiedJoin{QualifiedJoinType=QualifiedJoinType.Inner,FirstTableReference=first,SecondTableReference=second,SearchCondition=And(kept)};
                    return true;
                }
                // 残す側に直す表があり、結合の条件が直す表を見なければ、ほかの表だけの結合にできる。
                if(join.QualifiedJoinType==(left?QualifiedJoinType.LeftOuter:QualifiedJoinType.RightOuter)&&!MayUse(join.SearchCondition,alias)){
                    if(!this.Remove(own,target,alias,conditions,out var side)||side is null){return false;}
                    rest=new QualifiedJoin{QualifiedJoinType=join.QualifiedJoinType,FirstTableReference=left?side:other,SecondTableReference=left?other:side,SearchCondition=join.SearchCondition};
                    return true;
                }
                return false;
            }
            default:return false;
        }
        static UnqualifiedJoin Cross(TableReference first,TableReference second)=>new(){UnqualifiedJoinType=UnqualifiedJoinType.CrossJoin,FirstTableReference=first,SecondTableReference=second};
    }

    // 「直す表 LEFT JOIN 相手」で、相手の列をそのまま入れる形。相手の無い行も直し、値は NULL になる。主キーが無くても書ける。
    private Func<ScalarExpression,ColumnReferenceExpression,ScalarExpression>? Optional(IReadOnlyList<TableReference> tables,TableReference target,CatalogRelation relation,string alias,WhereClause? where){
        if(tables is not [var table]||where is not null&&!OnlyUses(where,alias)){return null;}
        List<(string Name,TableReference Table,BooleanExpression Test)> others=[];
        while(!ReferenceEquals(table,target)){
            if(table is JoinParenthesisTableReference parenthesis){table=parenthesis.Join;continue;}
            if(table is not QualifiedJoin{QualifiedJoinType:QualifiedJoinType.LeftOuter or QualifiedJoinType.RightOuter} join){return null;}
            var left=join.QualifiedJoinType==QualifiedJoinType.LeftOuter;
            var other=left?join.SecondTableReference:join.FirstTableReference;
            if(other is JoinTableReference or JoinParenthesisTableReference||Name(other) is not{} name||Same(name,alias)
                ||ColumnsOf(join.SearchCondition) is not{} columns||!columns.All(column=>Uses(column,alias)||Uses(column,name))){return null;}
            others.Add((name,other,join.SearchCondition));
            table=left?join.FirstTableReference:join.SecondTableReference;
        }
        return others.Count==0?null:(value,column)=>{
            if(OnlyUses(value,alias)){return value;}
            if(ColumnsOf(value) is{Count:0}){return Safe(value)?value:throw Computed(value);}
            if(Peel(value) is not ColumnReferenceExpression read||others.Where(other=>Uses(read,other.Name)).ToArray() is not [var source]){
                throw Unsupported(value,"相手の無い行も直す UPDATE で、相手の列を計算に使う形は、まだ変換できません。");
            }
            Condition[] tests=[..Split(source.Test).Select(static test=>new Condition(test,null))];
            var unique=this.AtMostOne([source.Table],tests,alias);
            if(!unique){CheckComparable(relation,column,value);}
            return new ScalarSubquery{QueryExpression=Read([source.Table],[..tests.Select(static test=>test.Test)],value,distinct:!unique)};
        };
        static bool Uses(ColumnReferenceExpression column,string name)=>column.MultiPartIdentifier?.Identifiers is [..,var table,_]&&Same(table.Value,name);
        static ScalarExpression Peel(ScalarExpression value)=>value is ParenthesisExpression inner?Peel(inner.Expression):value;
    }

    // ---- 相手の行が1つ以下になるか ----
    // 結合の条件を集める。Decides は、その条件で1行に絞れる表。null なら全部(WHERE と同じ)。結合に残る条件は、WHERE へは書かない。
    private static void Collect(TableReference table,List<Condition> conditions){
        if(table is JoinParenthesisTableReference parenthesis){Collect(parenthesis.Join,conditions);return;}
        if(table is not JoinTableReference both){return;}
        if(both is QualifiedJoin join){
            HashSet<TableReference> decides=[];
            // 残す側の行は、条件に合わなくても残る。
            if(join.QualifiedJoinType is QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter){Leaves(join.SecondTableReference,leaf=>decides.Add(leaf));}
            if(join.QualifiedJoinType is QualifiedJoinType.Inner or QualifiedJoinType.RightOuter){Leaves(join.FirstTableReference,leaf=>decides.Add(leaf));}
            conditions.AddRange(Split(join.SearchCondition).Select(test=>new Condition(test,decides)));
        }
        Collect(both.FirstTableReference,conditions);
        Collect(both.SecondTableReference,conditions);
    }
    private bool AtMostOne(IReadOnlyList<TableReference> tables,IReadOnlyList<Condition> conditions,string outer){
        List<TableReference> waiting=[];
        foreach(var table in tables){Leaves(table,waiting.Add);}
        var known=new HashSet<string>([outer],StringComparer.OrdinalIgnoreCase);
        for(var found=true;found&&waiting.Count!=0;){
            found=false;
            foreach(var leaf in waiting.ToArray()){
                if(this.KeyColumns(leaf) is not{} keys||Name(leaf) is not{} name
                    ||!keys.All(key=>conditions.Any(condition=>(condition.Decides is null||condition.Decides.Contains(leaf))&&Equates(condition.Test,name,key)))){continue;}
                known.Add(name);
                waiting.Remove(leaf);
                found=true;
            }
        }
        return waiting.Count==0;

        bool Equates(BooleanExpression test,string name,string key){
            if(test is not BooleanComparisonExpression{ComparisonType:BooleanComparisonType.Equals,FirstExpression:var first,SecondExpression:var second}){return false;}
            return IsKey(first)&&Decided(second)||IsKey(second)&&Decided(first);
            bool IsKey(ScalarExpression expression)=>expression is ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[..,var table,var column]}&&Same(table.Value,name)&&Same(column.Value,key);
            bool Decided(ScalarExpression expression)=>ColumnsOf(expression) is{} columns
                &&columns.All(column=>column.MultiPartIdentifier?.Identifiers is [..,var table,_]&&known.Contains(table.Value));
        }
    }
    // 値が決まれば行が1つに決まる列。分からなければ null。
    private IReadOnlyList<string>? KeyColumns(TableReference leaf)=>workKey(leaf)??leaf switch{
        NamedTableReference{TableSampleClause:null} table when named(table.SchemaObject) is{} query=>Grouped(query.QueryExpression,query.Columns),
        NamedTableReference{TemporalClause:null} table when catalog.Find(table.SchemaObject.SchemaIdentifier?.Value??catalog.DefaultSchema,table.SchemaObject.BaseIdentifier.Value) is{} relation=>database?.IntegralKey(relation),
        QueryDerivedTable derived=>Grouped(derived.QueryExpression,derived.Columns),
        _=>null
    };
    private static IReadOnlyList<string>? Grouped(QueryExpression query,IList<Identifier> names){
        if(query is not QuerySpecification source){return null;}
        if(source.TopRowFilter is{Percent:false,WithTies:false,Expression:var count}&&(count is ParenthesisExpression inner?inner.Expression:count) is IntegerLiteral{Value:"1"}){return [];}
        // 主キーを足した WITH の問い合わせ。
        if(source.SelectElements is [..,SelectScalarExpression{ColumnName.Value:Key}]){return [Key];}
        if(source is{GroupByClause:null,HavingClause:null}&&source.SelectElements.Any(static element=>
            element is SelectScalarExpression{Expression:FunctionCall{OverClause:null,FunctionName.Value:var name}}&&name.ToUpperInvariant() is "SUM" or "COUNT" or "COUNT_BIG" or "MIN" or "MAX" or "AVG")){return [];}
        if(source.GroupByClause is not{GroupByOption:GroupByOption.None} group){return null;}
        List<string> result=[];
        foreach(var item in group.GroupingSpecifications){
            if(item is not ExpressionGroupingSpecification{Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[..,var column]}}){return null;}
            var index=source.SelectElements.ToList().FindIndex(element=>element is SelectScalarExpression{Expression:ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[..,var selected]}}&&Same(selected.Value,column.Value));
            if(index<0){return null;}
            result.Add(names.Count!=0?names[index].Value:((SelectScalarExpression)source.SelectElements[index]).ColumnName?.Value??column.Value);
        }
        return result;
    }

    // ---- 小さな部品 ----
    private static QuerySpecification Read(IReadOnlyList<TableReference> tables,IReadOnlyList<BooleanExpression> conditions,ScalarExpression value,bool distinct){
        var result=new QuerySpecification{FromClause=new(),WhereClause=Where(conditions),UniqueRowFilter=distinct?UniqueRowFilter.Distinct:UniqueRowFilter.NotSpecified};
        foreach(var table in tables){result.FromClause.TableReferences.Add(table);}
        result.SelectElements.Add(new SelectScalarExpression{Expression=value});
        return result;
    }
    private static WhereClause? Where(IEnumerable<BooleanExpression> conditions)=>conditions.ToArray() is{Length:>0} tests?new(){SearchCondition=And(tests)}:null;
    private static BooleanExpression And(IReadOnlyList<BooleanExpression> tests)=>
        tests.Aggregate(static (left,right)=>new BooleanBinaryExpression{BinaryExpressionType=BooleanBinaryExpressionType.And,FirstExpression=left,SecondExpression=right});
    private static IEnumerable<BooleanExpression> Split(BooleanExpression? test)=>test switch{
        null=>[],
        BooleanParenthesisExpression{Expression:BooleanBinaryExpression{BinaryExpressionType:BooleanBinaryExpressionType.And} inner}=>Split(inner),
        BooleanBinaryExpression{BinaryExpressionType:BooleanBinaryExpressionType.And} both=>Split(both.FirstExpression).Concat(Split(both.SecondExpression)),
        _=>[test]
    };
    private static ColumnReferenceExpression Qualified(string table,string column)=>new(){
        ColumnType=ColumnType.Regular,MultiPartIdentifier=new(){Identifiers={new(){Value=table},new(){Value=column}}}
    };
    private static void Leaves(TableReference table,Action<TableReference> found){
        switch(table){
            case JoinParenthesisTableReference parenthesis:Leaves(parenthesis.Join,found);return;
            case JoinTableReference join:Leaves(join.FirstTableReference,found);Leaves(join.SecondTableReference,found);return;
            default:found(table);return;
        }
    }
    private static bool Contains(TableReference table,TableReference target){
        var result=false;
        Leaves(table,leaf=>result|=ReferenceEquals(leaf,target));
        return result;
    }
    private static TableReference Replace(TableReference table,TableReference target,TableReference value)=>table switch{
        _ when ReferenceEquals(table,target)=>value,
        JoinParenthesisTableReference parenthesis=>Replace(parenthesis.Join,target,value),
        QualifiedJoin join=>new QualifiedJoin{
            QualifiedJoinType=join.QualifiedJoinType,SearchCondition=join.SearchCondition,
            FirstTableReference=Replace(join.FirstTableReference,target,value),SecondTableReference=Replace(join.SecondTableReference,target,value)
        },
        UnqualifiedJoin join=>new UnqualifiedJoin{
            UnqualifiedJoinType=join.UnqualifiedJoinType,
            FirstTableReference=Replace(join.FirstTableReference,target,value),SecondTableReference=Replace(join.SecondTableReference,target,value)
        },
        _=>table
    };
    private static string Name(NamedTableReference table)=>table.Alias?.Value??table.SchemaObject.BaseIdentifier.Value;
    private static string? Name(TableReference table)=>table is NamedTableReference named?Name(named):(table as TableReferenceWithAlias)?.Alias?.Value??(table as VariableTableReference)?.Variable.Name;
    private static bool Same(string? left,string? right)=>left is not null&&string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
    // 式が読む列。副問い合わせがあれば、中の名前を調べきれないので null。
    private static List<ColumnReferenceExpression>? ColumnsOf(TSqlFragment fragment){
        var visitor=new Columns();
        fragment.Accept(visitor);
        return visitor.HasSubquery?null:visitor.Found;
    }
    private static bool OnlyUses(TSqlFragment fragment,string alias)=>ColumnsOf(fragment) is{Count:>0} columns
        &&columns.All(column=>column.MultiPartIdentifier?.Identifiers is [..,var table,_]&&Same(table.Value,alias));
    private static bool MayUse(TSqlFragment fragment,string alias)=>ColumnsOf(fragment) is not{} columns
        ||columns.Any(column=>column.MultiPartIdentifier?.Identifiers is not [..,var table,_]||Same(table.Value,alias));
    private static bool Safe(ScalarExpression value)=>value switch{
        ParenthesisExpression parenthesis=>Safe(parenthesis.Expression),
        Literal or VariableReference or ParameterlessCall or UnaryExpression{Expression:Literal}=>true,
        FunctionCall{Parameters.Count:0} call=>clocks.Contains(call.FunctionName.Value),
        _=>false
    };
    private sealed class Columns:TSqlFragmentVisitor{
        internal List<ColumnReferenceExpression> Found{get;}=[];
        internal bool HasSubquery{get;private set;}
        public override void Visit(ColumnReferenceExpression node)=>this.Found.Add(node);
        public override void Visit(ScalarSubquery node)=>this.HasSubquery=true;
    }
    private sealed class Tables:TSqlFragmentVisitor{
        internal List<NamedTableReference> Found{get;}=[];
        public override void Visit(NamedTableReference node)=>this.Found.Add(node);
    }
    private static TranslationUnsupportedException Unsupported(TSqlFragment at,string message)=>new("SQLT200",message,at.StartLine,at.StartColumn);
}
